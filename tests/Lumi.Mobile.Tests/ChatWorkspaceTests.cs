using System.Collections.Concurrent;
using System.Reflection;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Logging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Features.Factory;
using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Views;
using Lumi.Remote.Protocol;
using Lumi.ViewModels;
using Xunit;

namespace Lumi.Mobile.Tests;

/// <summary>A chat's Workspace away from its PC: what it asks for and when, what its rows open, and the way back.</summary>
[Collection("Headless mobile UI")]
public sealed class ChatWorkspaceTests : IDisposable
{
    private readonly TimeSpan _askAgainAfter = ChatHeaderViewModel.AskAgainAfter;

    public ChatWorkspaceTests() => ChatHeaderViewModel.AskAgainAfter = TimeSpan.FromMilliseconds(10);

    public void Dispose() => ChatHeaderViewModel.AskAgainAfter = _askAgainAfter;

    [Fact]
    public async Task ItAsksOnlyWhileItIsOpen_AndRowsThatDidNotChangeStayTheSame()
    {
        var pc = new Pc();
        var chat = Open(pc);
        Assert.Empty(pc.Asked);

        chat.ToggleWorkspaceCommand.Execute(null);
        var overview = chat.Workspace!.Overview;
        await Until(() => pc.Asked.Count >= 3);
        // Once it has something it says what, and gets nothing again that is still so.
        Assert.Equal([null, "1", "1"], pc.Asked.Take(3).Select(static asked => asked.Known));

        var (skills, edit) = (overview.Skills.All, overview.Edits.All[0]);
        pc.AddEdit("b.cs");
        await Until(() => overview.Edits.TotalCount == 2);
        Assert.Same(edit, overview.Edits.All[1]);
        Assert.Same(skills, overview.Skills.All);

        // A phone whose chat it covers hears of the plan from nothing else.
        pc.Plan = "# The plan\n\n- [x] One";
        await Until(() => overview is { PlanTitle: "The plan", PlanProgress: 100 });
        chat.OpenPlanCommand.Execute(null);
        pc.Plan = "# Another";
        await Until(() => (overview.PlanTitle, chat.Page?.Title) == ("Another", "Another"));
        pc.Plan = "";
        await Until(() => !overview.HasPlan && chat.IsOverviewShown);

        await RestsAsync(() => chat.SetAppActive(false));
        chat.SetAppActive(true);
        await Until(() => !pc.Asked.IsEmpty);
        await RestsAsync(() => chat.CloseWorkspaceCommand.Execute(null));
        Assert.Null(chat.Workspace);

        // Opened again it shows at once what it had.
        chat.ToggleWorkspaceCommand.Execute(null);
        Assert.Same(overview, chat.Workspace!.Overview);

        async Task RestsAsync(Action hide)
        {
            hide();
            pc.Asked.Clear();
            await Task.Delay(100);
            Assert.Empty(pc.Asked);
        }
    }

    [Fact]
    public async Task AFailedReadSaysSo_UntilThePcAnswers()
    {
        var pc = new Pc { IsSilent = true };
        var chat = Open(pc);
        chat.ToggleWorkspaceCommand.Execute(null);
        var workspace = chat.Workspace!;
        await Until(() => workspace.Note is not null);
        Assert.False(workspace.IsRead || workspace.IsReading);

        pc.IsSilent = false;
        await Until(() => workspace.IsRead);
        Assert.Null(workspace.Note);
    }

    [Fact]
    public void OnlyAChatThePcListsHasAWorkspace()
    {
        Assert.True(Open(new Pc()).CanOpenWorkspace);
        Assert.False(Open(new Pc { SupportsWorkspace = false }).CanOpenWorkspace);

        // On a phone a new chat has nothing to show, and My Lumi's header is a messaging app's.
        var chat = new MobileChatViewModel(new Pc());
        Assert.False(chat.CanOpenWorkspace);
        chat.Reset(Guid.NewGuid(), "Lumi");
        Assert.True(chat.CanOpenWorkspace);
        chat.ApplyTranscript(new RemoteTranscript { ChatId = chat.ChatId, Revision = 1, IsCompanion = true, Status = new() { ChatId = chat.ChatId } });
        Assert.False(chat.CanOpenWorkspace);
    }

    [Fact]
    public async Task APartialListOfChangesDoesNotClaimToKnowTheTotals()
    {
        var pc = new Pc { RowLimit = 1 };
        pc.AddEdit("latest.cs");
        pc.Git.IsTruncated = true;
        var chat = Open(pc);
        chat.ToggleWorkspaceCommand.Execute(null);
        try
        {
            var overview = chat.Workspace!.Overview;
            await Until(() => overview.HasGit);
            Assert.Equal("latest.cs", Assert.Single(overview.Edits.All).FileName);
            Assert.Equal("1+", overview.Edits.CountLabel);
            Assert.Equal("1+", overview.Categories.Single(chip => chip.Category == WorkspaceCategory.Changes).CountLabel);
            Assert.Contains("1+", overview.Git!.TotalFilesLabel);
            Assert.False(overview.Git.HasTotalStats);
            Assert.Equal("+2", Assert.Single(overview.GitFiles.Items).AddedCell);
        }
        finally
        {
            chat.CloseWorkspaceCommand.Execute(null);
        }
    }

    /// <summary>What a row opens lies on the Workspace. Back leads to it, as it was left, and its button closes all of it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatARowOpensLeadsBackToIt(bool inDesktopWindow)
    {
        var pc = new Pc { ShowsLikePc = inDesktopWindow };
        var chat = Open(pc);
        chat.PlanContent = "# The plan\n\n- [ ] One";
        chat.ToggleWorkspaceCommand.Execute(null);
        var workspace = chat.Workspace!;
        await Until(() => workspace.IsRead);
        var overview = workspace.Overview;
        overview.SelectCategoryCommand.Execute(WorkspaceCategory.Skills);

        await OpensAsync(overview.Skills.All[0].OpenCommand!, () => chat.Page is { Kind: WorkspaceCategory.Skills, Title: "Word", Text: "# How to" });
        await OpensAsync(overview.OpenPlanCommand, () => chat.Page is { Kind: WorkspaceCategory.Plan, Title: "The plan" });
        await OpensAsync(overview.Agents.All[0].OpenRunCommand!, () => chat.Page is { Kind: WorkspaceCategory.Agents, Run.Title: "Review it" });
        await OpensAsync(overview.Files.All[0].OpenCommand, () => chat.FilePreview is { FileName: "notes.txt" });
        await OpensAsync(overview.Edits.All[0].ShowDiffCommand!, () => chat.FilePreview?.DiffSource?.EditId == "a.cs");
        Assert.Equal("a.cs", Assert.Single(pc.Diffs).EditId);

        // A changed file opens at once. The others are a step back from it.
        overview.OpenGitCommand.Execute(overview.GitFiles.All[0]);
        await Until(() => chat.GitReview?.File?.RelativePath == "src/a.cs");
        Assert.True(chat.DismissTopmostSheet());
        Assert.False(chat.GitReview!.IsFileOpen);
        Assert.True(chat.DismissTopmostSheet());
        Assert.True(chat.IsOverviewShown);
        Assert.Equal(WorkspaceCategory.Skills, overview.Category);

        // No page lists every agent here. Their heading leads to all of them in place, and then has nowhere left to lead.
        Assert.True(overview.ShowAgentsHeading);
        overview.OpenAgentsCommand.Execute(null);
        Assert.Equal((WorkspaceCategory.Agents, false), (overview.Category, overview.ShowAgentsHeading));

        // From one kind to everything, and on a phone from there to the chat. In a window it stays until its button closes it.
        Assert.True(chat.DismissTopmostSheet());
        Assert.Equal((WorkspaceCategory.All, true), (overview.Category, chat.IsOverviewShown));
        Assert.Equal(!inDesktopWindow, chat.DismissTopmostSheet());
        Assert.Equal(inDesktopWindow, chat.Workspace is not null);

        if (!inDesktopWindow)
            chat.ToggleWorkspaceCommand.Execute(null);
        chat.OpenPlanCommand.Execute(null);
        chat.CloseWorkspaceCommand.Execute(null);
        Assert.False(chat.HasPreview);

        async Task OpensAsync(ICommand open, Func<bool> isOpen)
        {
            open.Execute(null);
            await Until(isOpen);
            Assert.Same(workspace, chat.Workspace);
            Assert.True(chat.DismissTopmostSheet());
            Assert.True(chat.IsOverviewShown);
            Assert.Equal(WorkspaceCategory.Skills, overview.Category);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangingADraftProjectLeavesNoChangesFromThePreviousProject(bool returnToOverview)
    {
        var chat = new MobileChatViewModel(new Pc { ShowsLikePc = true }) { HasWorkspacePlace = true };
        var first = new RemoteChatSetup { ProjectId = Guid.NewGuid(), ProjectName = "First" };
        var second = new RemoteChatSetup { ProjectId = Guid.NewGuid(), ProjectName = "Second" };
        chat.ApplyStartSetup(first);
        chat.ToggleWorkspaceCommand.Execute(null);
        await chat.OpenGitChangesCommand.ExecuteAsync(null);
        Assert.NotNull(chat.GitReview!.Changes!.FindFile("src/a.cs"));
        if (returnToOverview)
            chat.GitReview.BackCommand.Execute(null);

        chat.ApplyStartSetup(second);
        Assert.True(chat.IsOverviewShown);
        Assert.Empty(chat.Workspace!.Overview.GitFiles.All);
    }

    [Fact]
    public void ADesktopWindowKeepsItBesideEveryChatUntilItIsClosed_AndAPhoneOnlyBesideItsOwn()
    {
        var chat = Open(new Pc { ShowsLikePc = true });
        chat.ToggleWorkspaceCommand.Execute(null);
        Assert.True(chat.KeepsWorkspace);
        foreach (var next in new[] { Guid.NewGuid(), Guid.Empty })
        {
            chat.Reset(next, "Another");
            Assert.Equal(next, chat.Workspace!.ChatId);
        }
        // A new chat has nothing to wait for.
        Assert.True(chat.Workspace!.IsRead);
        chat.Reset(Guid.NewGuid(), "Another");
        chat.CloseWorkspaceCommand.Execute(null);
        chat.Reset(Guid.NewGuid(), "Another");
        Assert.False(chat.KeepsWorkspace || chat.HasPreview);

        var phone = Open(new Pc());
        phone.ToggleWorkspaceCommand.Execute(null);
        Assert.NotNull(phone.Workspace);
        phone.Reset(Guid.NewGuid(), "Another");
        Assert.False(phone.KeepsWorkspace || phone.HasPreview);
    }

    /// <summary>A window too narrow for both keeps the chat. There it is a page as on a phone, and what the user keeps open waits for room.</summary>
    [Fact]
    public void AWindowTooNarrowForBothShowsItOnlyOverTheChat()
    {
        var chat = Open(new Pc { ShowsLikePc = true });
        chat.ToggleWorkspaceCommand.Execute(null);
        chat.HasWorkspacePlace = false;
        Assert.False(chat.HasPreview);
        chat.PlanContent = "# The plan";
        chat.OpenPlanCommand.Execute(null);
        chat.LeavePaneCommand.Execute(null);
        Assert.False(chat.HasPreview);

        chat.ToggleWorkspaceCommand.Execute(null);
        Assert.True(chat.IsOverviewShown && chat.CanLeavePane);
        chat.Reset(Guid.NewGuid(), "Another");
        Assert.False(chat.HasPreview);
        chat.ToggleWorkspaceCommand.Execute(null);
        chat.LeavePaneCommand.Execute(null);
        Assert.False(chat.HasPreview);

        chat.HasWorkspacePlace = true;
        Assert.True(chat.IsOverviewShown && !chat.CanLeavePane);
        chat.CloseWorkspaceCommand.Execute(null);
    }

    [Fact]
    public async Task AFactoryStartsOnlyWhenChosenOnASupportedChat()
    {
        var pc = new Pc();
        var chat = new MobileChatViewModel(pc);
        chat.Reset(Guid.Empty, "New chat");
        chat.OpenContextPickerCommand.Execute("Strategy");
        var factory = Assert.Single(chat.ContextOptions, option => option.IsChatStrategy);
        chat.ToggleRunOptionCommand.Execute(RemoteProtocol.RunOptions.Autopilot);
        chat.PickContextOptionCommand.Execute(factory);
        Assert.True(Assert.Single(chat.RunOptions).IsChatStrategy);
        chat.ToggleRunOptionCommand.Execute(RemoteProtocol.RunOptions.Parallel);
        Assert.True(Assert.Single(chat.RunOptions).IsParallel);

        chat.PromptText = "/factory Organize the photos";
        await chat.SendCommand.ExecuteAsync(null);
        var sent = Assert.Single(pc.Commands);
        Assert.Equal("Organize the photos", sent.Get("message"));
        Assert.Equal(RemoteProtocol.RunOptions.Factory, sent.Get("runOptions"));
        Assert.True(sent.GetBool("newChat"));

        chat.Reset(Guid.NewGuid(), "A worker");
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chat.ChatId });
        Assert.DoesNotContain(chat.ComposerRunOptions, option => option.Id == factory.Name);
        chat.PromptText = "/factory Keep this draft";
        await chat.SendCommand.ExecuteAsync(null);
        Assert.Equal("/factory Keep this draft", chat.PromptText);
        Assert.NotNull(chat.ErrorText);
        Assert.Single(pc.Commands);
        Assert.DoesNotContain(new MobileChatViewModel(new Pc { SupportsWorkspace = false }).ComposerRunOptions,
            option => option.Id == factory.Name);
    }

    [Fact]
    public async Task AFactoryOnAPhoneHasTouchableWorkersAndAnOverviewOneStepBack()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(() =>
        {
            var (manager, worker) = (Guid.NewGuid(), Guid.NewGuid());
            var face = new ChatBadge("M", 210);
            var header = new RemoteStrategyHeader(RemoteProtocol.RunOptions.Factory, manager, 1, false, [face]);
            var pc = new Pc
            {
                Strategy = new(header, "1.2",
                    new(false, true, null, [new(worker, face, "Matching", "Working", "Grouping copies")]),
                    new("Find any photo", true, [new("D1", "Albums", "delivered", "Grouped by year", [], [])], [], []), false)
            };
            var chat = Open(pc);
            chat.Reset(manager, "Studio");
            chat.ApplyStatus(new RemoteChatStatus { ChatId = manager, Strategy = header });
            Guid? opened = null;
            chat.LinkedChatOpenRequested += (id, _) => opened = id;
            chat.ToggleWorkspaceCommand.Execute(null);
            var window = new Window { Width = 360, Height = 720, Content = new WorkspaceView { DataContext = chat.Workspace } };
            try
            {
                window.Show();
                window.UpdateLayout();
                var page = Assert.IsAssignableFrom<FactoryPage>(chat.Workspace!.Page);
                var buttons = window.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible);
                Assert.DoesNotContain(buttons, button => button.Name == "FactoryManagerButton");
                Tap(buttons.Single(button => button.Classes.Contains("worker")));
                Assert.Equal(worker, opened);
                Tap(buttons.Single(button => button.Classes.Contains("delivery")));
                Assert.True(Assert.Single(page.Deliveries).ShowsText);
                Tap(buttons.Single(button => button.Name == "WorkspacePauseFactoryButton"));
                var pause = Assert.Single(pc.Commands);
                Assert.Equal(manager, pause.GetGuid("workspace"));
                Assert.True(pause.GetBool("paused"));
                Assert.True(chat.DismissTopmostSheet());
                Assert.True(chat.IsOverviewShown);
                window.UpdateLayout();
                Tap(buttons.Single(button => button.Name == "WsFactoryCard"));
                Assert.Same(page, chat.Workspace.Page);
                Assert.True(Assert.Single(page.Deliveries).ShowsText);
            }
            finally
            {
                chat.CloseWorkspaceCommand.Execute(null);
                window.Close();
            }

            void Tap(Button button)
            {
                Assert.True(button.Bounds.Height >= 48, $"{button.Name}: {button.Bounds}");
                var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                var finger = window.TouchBegin(point);
                window.TouchEnd(finger, point);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AClosedSessionAsksItsPcForNothing()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            var pc = new Pc();
            var shell = new MobileShellViewModel(store: session.NewStore(), post: static action => Dispatcher.UIThread.Post(action));
            typeof(MobileChatViewModel).GetField("_sink", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(shell.Chat, pc);
            shell.Chat.Reset(Guid.NewGuid(), "Chat");
            shell.Chat.ToggleWorkspaceCommand.Execute(null);
            await Until(() => pc.Asked.Count >= 2);

            await shell.DisposeAsync();
            pc.Asked.Clear();
            await Task.Delay(100);
            Assert.Empty(pc.Asked);
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(360, false)]
    [InlineData(412, false)]
    [InlineData(1100, true)]
    public async Task ItOpensOverTheChatOnAPhoneAndBesideItWithRoom_WithTargetsAFingerFinds(double width, bool beside)
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            var previousLogger = Logger.Sink;
            var logs = new BindingLogSink();
            Logger.Sink = logs;
            await using var shell = new MobileShellViewModel(store: session.NewStore(), post: static action => Dispatcher.UIThread.Post(action));
            typeof(MobileChatViewModel).GetField("_sink", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(shell.Chat, new Pc());
            shell.IsPaired = true;
            shell.Chat.Reset(Guid.NewGuid(), "Bring the Workspace to the phone");
            shell.Chat.PlanContent = "# The plan\n\n- [ ] One";
            shell.IsDrawerOpen = false;
            var view = new MobileShellView { DataContext = shell };
            var window = new Window { Width = width, Height = 860, Content = view };
            try
            {
                window.Show();
                await SettleAsync();
                var button = Named<Button>("WorkspaceButton");
                Assert.True(button.IsEffectivelyVisible && button.Bounds.Width >= 48 && button.Bounds.Height >= 48);
                // The chat's name keeps room for a few words beside it.
                Assert.True(Named<TextBlock>("HeaderTitleText").Bounds.Width >= 96, $"{Named<TextBlock>("HeaderTitleText").Bounds.Width}");

                button.Command!.Execute(null);
                await SettleAsync(() => shell.Chat.Workspace is { IsRead: true } && !shell.IsFilePreviewMoving);
                Assert.Equal((beside, !beside), (shell.IsFilePreviewBeside, shell.IsFilePreviewCoveringChat));
                Assert.Equal((beside, !beside), (Named<Button>("WorkspaceCloseButton").IsVisible, Named<Button>("WorkspaceBackButton").IsVisible));
                var rows = view.GetVisualDescendants().OfType<Button>()
                    .Where(static row => row.IsEffectivelyVisible && row.Name?.StartsWith("Ws", StringComparison.Ordinal) == true).ToList();
                Assert.Superset(new HashSet<string?> { "WsPlanCard", "WsAgentRow", "WsGitCard", "WsGitRow", "WsFileRow", "WsEditRow", "WsSkillRow" },
                    rows.Select(static row => row.Name).ToHashSet());
                Assert.All(rows, static row => Assert.True(row.Bounds.Height >= (row.Name == "WsCategoryChip" ? 40 : 48), $"{row.Name}: {row.Bounds.Height}"));

                // A page takes its place in the same pane, and the phone's own Back leads out of both.
                shell.Chat.Workspace!.Overview.OpenPlanCommand.Execute(null);
                await SettleAsync();
                Assert.True(Named<Panel>("ChatPageHost").IsEffectivelyVisible);
                Assert.False(Named<WorkspaceView>("WorkspacePane").IsVisible);
                Assert.True(shell.CanGoBack);
                shell.GoBackCommand.Execute(null);
                await SettleAsync();
                Assert.True(Named<WorkspaceView>("WorkspacePane").IsEffectivelyVisible);
                shell.GoBackCommand.Execute(null);
                await SettleAsync(() => !Named<Panel>("FilePreviewHost").IsVisible);
                Assert.True(shell.IsChatPage);
                Assert.Empty(logs.Messages);
            }
            finally
            {
                window.Close();
                Logger.Sink = previousLogger;
            }

            T Named<T>(string name) where T : Control => view.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);

            async Task SettleAsync(Func<bool>? settled = null)
            {
                for (int still = 0, waited = 0; still < 5 && waited < 400; waited++)
                {
                    Dispatcher.UIThread.RunJobs();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    await Task.Delay(10);
                    still = settled?.Invoke() == false ? 0 : still + 1;
                }
                Assert.True(settled?.Invoke() != false);
            }
        }, CancellationToken.None);
    }

    private static MobileChatViewModel Open(Pc pc)
    {
        var chat = new MobileChatViewModel(pc) { HasWorkspacePlace = pc.ShowsLikePc };
        chat.Reset(Guid.NewGuid(), "Chat");
        return chat;
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var deadline = DateTime.UtcNow.AddSeconds(10); !condition(); await Task.Delay(5))
            Assert.True(DateTime.UtcNow < deadline, "It never happened.");
    }

    private sealed class BindingLogSink : ILogSink
    {
        public List<string> Messages { get; } = [];
        public bool IsEnabled(LogEventLevel level, string area) => area == LogArea.Binding && level >= LogEventLevel.Warning;
        public void Log(LogEventLevel level, string area, object? source, string messageTemplate) => Log(level, area, source, messageTemplate, []);
        public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues)
        {
            if (IsEnabled(level, area))
                Messages.Add($"{messageTemplate} {string.Join(' ', propertyValues)}");
        }
    }

    /// <summary>A PC with one of each in the chat's Workspace, which sends only the lists that changed.</summary>
    private sealed class Pc : IRemoteCommandSink, IRemoteChatDetailsSink, IRemoteActivityDetailSink, IRemoteGitChangesSink
    {
        public RemoteGitChanges Git { get; } = new()
        {
            IsRepository = true, ScopeId = "scope", Branch = "main",
            Files = [new() { Path = "src/a.cs", Kind = "Modified", Status = " M", LinesAdded = 2, LinesRemoved = 1 }]
        };
        private RemoteFileChange[] _edits = [Edit("a.cs")];

        public ConcurrentQueue<(string Part, string? Known)> Asked { get; } = [];
        public int RowLimit { get; init; } = RemoteProtocol.WorkspaceRowLimit;
        public List<FileDiffSource> Diffs { get; } = [];
        public string? Plan { get; set; }
        public RemoteStrategyPage? Strategy { get; init; }
        public List<RemoteCommand> Commands { get; } = [];
        public bool SupportsRunOptions => true;
        public bool IsSilent { get; set; }
        public bool ShowsLikePc { get; init; }
        public bool SupportsWorkspace { get; init; } = true;
        public bool SupportsChatHeader => true;
        public bool SupportsGitChanges => true;

        public void AddEdit(string name) => _edits = [Edit(name), .. _edits];

        private static RemoteFileChange Edit(string name) => new() { Id = name, Path = name, FileName = name, LinesAdded = 1 };

        public Task<RemoteChatDetails?> GetWorkspaceAsync(Guid chatId, string part, string? item, string? known, CancellationToken cancellationToken)
        {
            Asked.Enqueue((part, known));
            if (IsSilent)
                return Task.FromResult<RemoteChatDetails?>(null);

            var details = new RemoteChatDetails { ChatId = chatId };
            if (part == RemoteChatDetails.StrategyPart)
                details.Strategy = Strategy;
            else if (part == RemoteChatDetails.SkillPart)
                details.Skill = item == "Word" ? "# How to" : null;
            else
            {
                var version = _edits.Length.ToString();
                details.Workspace = known is null
                    ? new()
                    {
                        Agents = [new() { Id = "agent", Name = "Code review", Title = "Review it", Initial = "C", StatusText = "Done", MessageId = Guid.NewGuid() }],
                        AgentsSummary = "1 finished", Jobs = [], Git = Git, Links = [], Sources = [], Messages = [], Activity = [],
                        Files = [new() { FileName = "notes.txt", Extension = ".txt", MessageId = Guid.NewGuid(), SizeText = "1 KB" }],
                        Edits = [.. _edits], Skills = [new("Word", "Writes documents")]
                    }
                    : new() { Edits = known == version ? null : [.. _edits] };
                details.Workspace.RowLimit = RowLimit;
                details.Workspace.Strategy = Strategy?.Header;
                (details.Workspace.Version, details.Workspace.IsLive, details.Workspace.Plan) = (version, true, Plan);
            }
            return Task.FromResult<RemoteChatDetails?>(details);
        }

        public Task<RemoteFileDiff?> GetFileDiffAsync(Guid chatId, FileDiffSource source, CancellationToken cancellationToken)
        {
            Diffs.Add(source);
            return Task.FromResult<RemoteFileDiff?>(new() { Path = source.FileName, UnifiedDiff = "@@ -1 +1 @@\n-old\n+new" });
        }

        public Task<RemoteGitChanges?> GetGitChangesAsync(Guid chatId, Guid? newChatProject, CancellationToken cancellationToken) =>
            Task.FromResult<RemoteGitChanges?>(new() { ChatId = chatId, ScopeId = "scope", IsRepository = true, Files = Git.Files });

        public Task<RemoteGitDiff?> GetGitDiffAsync(Guid chatId, Guid? newChatProject, string scopeId, string path, CancellationToken cancellationToken) =>
            Task.FromResult<RemoteGitDiff?>(new() { ChatId = chatId, ScopeId = scopeId, Path = path, UnifiedDiff = "@@ -1 +1 @@\n-old\n+new" });

        public Task<RemoteChatDetails?> GetChatDetailsAsync(
            Guid chatId, string part, bool refresh, IReadOnlyCollection<string> openTasks, CancellationToken cancellationToken) =>
            Task.FromResult<RemoteChatDetails?>(null);
        public Task<RemoteActivityDetails?> GetActivityDetailsAsync(Guid chatId, string cardId, string? stepId) => Task.FromResult<RemoteActivityDetails?>(null);
        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command)
        {
            Commands.Add(command);
            return Task.FromResult(new RemoteCommandResult { Ok = true, ChatId = command.GetGuid("chatId") ?? Guid.NewGuid() });
        }
        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) => throw new NotSupportedException();
    }
}
