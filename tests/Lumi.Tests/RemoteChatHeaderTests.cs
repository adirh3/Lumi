using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Windows.Input;
using Lumi.Localization;
using Lumi.Mobile.Localization;
using Lumi.Mobile.ViewModels;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.Remote;
using Lumi.UI;
using Lumi.ViewModels;
using Microsoft.Copilot.Rpc;
using Xunit;

namespace Lumi.Tests;

/// <summary>
/// The phone and the desktop draw a chat's header, its cards and the bars above its composer with the same controls, so
/// what those read has to be the same too. One reader reads both apps through the contracts the controls bind to.
/// </summary>
[Collection("Headless UI")]
public sealed class RemoteChatHeaderTests
{
    [Theory]
    [InlineData("en")]
    [InlineData("he")]
    public Task AnotherDeviceReadsWhatThisPcShows(string language) => RunAsync(language, () =>
    {
        var now = DateTimeOffset.UtcNow;
        var started = now.AddHours(-2).AddSeconds(-30);
        var project = new Project { Name = "Lumi" };
        var agent = new LumiAgent { Name = "Coding Lumi", IconGlyph = "⚙" };
        var chat = new Chat
        {
            Title = "Bring the phone up to the desktop", ProjectId = project.Id, AgentId = agent.Id,
            LastModelUsed = "claude-opus-5.6", LastContextWindowTierUsed = "Long",
            Messages = [new ChatMessage { Role = "user", Content = "Review it" }]
        };
        chat.WaitingSends.Add(new ChatMessage { Role = "user", Content = "Then run\nthe tests", Attachments = [@"C:\notes.md"] });
        chat.WaitingSends.Add(new ChatMessage { Role = "user", Content = "On your own", RunOptions = ChatRunOptions.Autopilot });
        var store = Store(project, agent, chat);
        using var pc = new ChatViewModel(store, TestCopilot.Shared) { CurrentChat = chat };
        pc.Messages.Add(new ChatMessageViewModel(new ChatMessage
        {
            Role = "tool", ToolName = "task", ToolCallId = "review-tool", ToolStatus = "InProgress", Timestamp = now,
            Content = """{"description":"Review session cleanup","agent_type":"code-review"}"""
        }));
        pc.IsSessionActive = true;
        pc.ApplyBackgroundActivitySnapshot(
        [
            new TaskInfoShell
            {
                Id = "preview", Description = "Local app preview", Command = "dotnet run", StartedAt = started,
                Status = Microsoft.Copilot.Rpc.TaskStatus.Running, ExecutionMode = TaskExecutionMode.Background,
                AttachmentMode = TaskShellInfoAttachmentMode.Attached
            },
            new TaskInfoAgent
            {
                Id = "reviewer", AgentType = "code-review", DisplayName = "Code reviewer", Description = "Review session cleanup",
                Prompt = "", ToolCallId = "review-tool", StartedAt = now, Status = Microsoft.Copilot.Rpc.TaskStatus.Running
            }
        ], now);
        pc.RunningSessionActivities[0].ApplyProgress(new TaskProgressShell { RecentOutput = "Restoring\nNow listening on: http://localhost:5000" });
        pc.BackgroundActivityText = HeaderWords.RunningSince(started, now);
        pc.ContextTokenLimit = 200_000;
        pc.ContextCurrentTokens = 160_000;
        pc.ContextCompactionThreshold = 170_000;
        pc.ContextDetailsModelId = chat.LastModelUsed;
        pc.SelectedContextWindowTier = pc.ContextDetailsTierDisplay = ContextWindowWords.Tier(isLong: true);
        pc.ContextLastCompactionDisplay = "Compacted: 48K tokens and 120 messages summarized";
        foreach (var share in ContextWindowWords.Breakdown(28_000, 100_000, 32_000))
            pc.ContextBreakdownItems.Add(share);

        var wire = new Wire(store, pc, chat);
        var phone = new MobileChatViewModel(wire);
        phone.Reset(chat.Id, chat.Title, isLoading: true);
        phone.ApplyTranscript(wire.Transcript());

        Assert.True(phone.Header.HasRunningSubagents);
        Assert.Equal(0, wire.Asked);
        phone.IsContextSheetOpen = true;
        phone.IsRunningSheetOpen = true;
        // Its menu asks for these as it opens.
        typeof(ChatHeaderViewModel).GetMethod("ReadFactsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(phone.Header, null);

        AssertSame<IChatFacts>(pc, phone.Header);
        AssertSame<IContextWindow>(pc, phone.Header);
        chat.SessionCost = new(0.00015m, "credits");
        phone.ApplyStatus(wire.Transcript().Status);
        Assert.Equal($"{0.00015m} credits", phone.Header.SessionCostDisplay);
        AssertSame<IContextWindow>(pc, phone.Header);
        chat.SessionCost = null;
        phone.ApplyStatus(wire.Transcript().Status);
        Assert.Null(phone.Header.SessionCostDisplay);
        AssertSame<IQueuedSends>(pc, phone);
        AssertSame<IContinuation>(pc, phone);
        // What a command wrote travels only once its row is open.
        var command = phone.Header.RunningSessionActivities[0];
        Assert.Null(command.Output);
        command.ActivateCommand.Execute(null);
        pc.RunningSessionActivities[0].ActivateCommand.Execute(null);
        AssertSame<IRunningWork>(pc, phone.Header);

        // While Lumi replies, what waits can join the reply, and only the agents show as running.
        pc.IsBusy = true;
        phone.ApplyTranscript(wire.Transcript());
        AssertSame<IQueuedSends>(pc, phone);
        Assert.Equal(pc.HeaderRunningText, phone.Header.HeaderRunningText);

        pc.IsBusy = false;
        foreach (var pending in new[] { true, false })
        {
            chat.IsPaused = true;
            chat.IsPausePending = pending;
            phone.ApplyTranscript(wire.Transcript());
            AssertSame<IContinuation>(pc, phone);
        }
        Assert.True(phone.ShowContinuationStatus);
        pc.PauseError = "The connection dropped.";
        phone.ApplyTranscript(wire.Transcript());
        AssertSame<IContinuation>(pc, phone);
    });

    /// <summary>What a message carries, what could be said next and what the empty composer says are worded once.</summary>
    [Theory]
    [InlineData("en")]
    [InlineData("he")]
    public Task AnotherDevicesComposerSaysWhatThisPcsDoes(string language) => RunAsync(language, () =>
    {
        var answer = new ChatMessage { Role = "assistant", Content = "The parser reads one token ahead.\nSo the last comment is dropped." };
        var question = new ChatMessage { Role = "user", Content = "Why is it missing?" };
        var chat = new Chat { Title = "Parser", Messages = [question, answer] };
        var store = Store(new Project { Name = "Lumi" }, new LumiAgent { Name = "Coding Lumi" }, chat);
        using var pc = new ChatViewModel(store, TestCopilot.Shared) { CurrentChat = chat };
        foreach (var message in chat.Messages)
            pc.Messages.Add(new ChatMessageViewModel(message));
        var wire = new Wire(store, pc, chat);
        var phone = new MobileChatViewModel(wire);
        phone.Reset(chat.Id, chat.Title);
        Show();

        pc.BeginReply(answer.Id, answer.Content, isSelection: false, "Lumi");
        OnPhone("BeginReply", answer.Id, answer.Content, false, "Lumi");
        AssertSame<IReplyDraft>(pc, phone);
        SamePlaceholder();
        pc.CancelReplyCommand.Execute(null);
        phone.CancelReplyCommand.Execute(null);

        // The same words again change their comment.
        foreach (var (words, comment) in new[] { ("one token ahead", "On purpose?"), ("one token ahead", "Since when?"), ("the last comment", "") })
        {
            pc.AddComment(answer.Id, words, comment, "Lumi");
            OnPhone("ApplyComment", phone.Turns.SelectMany(static turn => turn.Items).OfType<AssistantItemViewModel>().Single(),
                words, comment, null, false);
            AssertSame<ICommentDrafts>(pc, phone);
            SamePlaceholder();
        }
        Assert.Equal(2, phone.PendingComments.Count);
        pc.ClearCommentsCommand.Execute(null);
        phone.ClearCommentsCommand.Execute(null);

        pc.SuggestionA = "Fix it";
        pc.SuggestionB = "Add a test";
        Show();
        AssertSame<IFollowUps>(pc, phone);
        pc.IsBusy = true;
        Show();
        SamePlaceholder();
        pc.IsBusy = false;
        chat.IsPaused = true;
        Show();
        SamePlaceholder();
        chat.IsPaused = false;
        Show();

        pc.TranscriptTurns.SelectMany(static turn => turn.Items).OfType<UserMessageItem>().Single().BeginEditCommand.Execute(null);
        phone.Turns.SelectMany(static turn => turn.Items).OfType<UserTurnItemViewModel>().Single().BeginEditCommand!.Execute(null);
        Assert.Equal(pc.EditingMessageStatusText, ((IMessageEdit)phone).EditingMessageStatusText);
        SamePlaceholder();

        void Show() => phone.ApplyTranscript(wire.Transcript());
        void SamePlaceholder() => Assert.Equal(pc.ComposerPlaceholder, phone.ComposerPlaceholder);
        void OnPhone(string method, params object?[] arguments) =>
            typeof(MobileChatViewModel).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(phone, arguments);
    });

    /// <summary>A transcript copies its status field by field, so one that is new can be left behind.</summary>
    [Fact]
    public void EveryFieldOfAStatusTravelsWithTheTranscript()
    {
        List<RemoteChip> chips = [new() { Name = "One", Source = "Project" }];
        var status = new RemoteChatStatus
        {
            ChatId = Guid.NewGuid(), HasBrowser = true, IsPaused = true, IsBusy = true, IsStreaming = true, IsQuietJobRun = true,
            IsAwaitingInput = true, ReplyAwaitsInput = true, IsSessionActive = true, RuntimeCanPause = false,
            PauseId = Guid.NewGuid(), Continuation = RemoteContinuation.Paused, ContinuationDetail = "Reconnecting",
            Running = new(2, 1, true, [new("C", 2)]), SupportsQueuedSends = true,
            Strategy = new("Team", Guid.NewGuid(), 1, false, [new("W", 120)]), AvailableStrategies = ["Team"],
            QueuedMessages = [new() { Id = Guid.NewGuid(), Text = "Next", AttachmentCount = 1, CanEdit = true, CanSteerNow = true }],
            Approvals = [new() { Id = "session/request", Title = "Run a command", Answers = [RemoteProtocol.ApprovalAnswers.Deny] }],
            HasUnreadMessages = true, MobileUnreadMark = Guid.NewGuid(), StatusText = "Reading", Model = "gpt-6-luna",
            ModelSwitch = RemoteModelSwitchState.AfterReply, ContextCurrentTokens = 5, ContextTokenLimit = 9,
            SessionCost = new(0.045m, "USD"),
            CopilotUsage = new(1.5, true), PlanContent = "- [ ] One", IsPlanOmitted = true, Suggestions = ["Go on"], IsWritingSuggestions = true,
            Quality = "High", QualityLevels = ["Low", "High"], ContextWindowTier = "Long", ContextWindowTiers = ["Default", "Long"],
            AgentName = "Coding Lumi", AgentId = Guid.NewGuid(), AgentGlyph = "⚙", AgentSelectionVersion = new(Guid.NewGuid(), 3),
            ProjectName = "Lumi", ProjectId = Guid.NewGuid(), UsesWorktree = true, SkillNames = ["Word"], McpNames = ["GitHub"],
            RunOptions = [RemoteProtocol.RunOptions.Autopilot], AvailableAgents = chips, AvailableSkills = chips,
            AvailableMcps = chips, AvailableProjects = chips, HasComposerCatalogs = true, DetailsVersion = "7"
        };
        var sent = RemoteProjector.BuildTranscript(new Chat { Id = status.ChatId }, [], status, true, true, 1).Status;
        var blank = new RemoteChatStatus();

        Assert.All(typeof(RemoteChatStatus).GetProperties(), field =>
        {
            var value = Json(field.GetValue(status));
            Assert.True(value != Json(field.GetValue(blank)), $"Give {field.Name} a value above.");
            Assert.True(value == Json(field.GetValue(sent)), $"{field.Name} is not in RemoteProjector.BoundStatus.");
        });

        static string Json(object? value) => JsonSerializer.Serialize(value);
    }

    private static DataStore Store(Project project, LumiAgent agent, Chat chat) => new(new AppData
    {
        Settings = new UserSettings { AutoSaveChats = false, EnableMemoryAutoSave = false },
        Projects = [project], Agents = [agent], Chats = [chat]
    });

    private static async Task RunAsync(string language, Action body)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            Loc.Load(language);
            ChatSessionStrings.Load(language);
            try
            {
                body();
            }
            finally
            {
                Loc.Load("en");
                ChatSessionStrings.Load("en");
            }
        }, CancellationToken.None);
    }

    private static void AssertSame<T>(T pc, T phone) where T : class
    {
        var shown = Read(typeof(T), pc, typeof(T).Name).ToList();
        Assert.NotEmpty(shown);
        Assert.Equal(shown, Read(typeof(T), phone, typeof(T).Name));
    }

    /// <summary>Every value a contract gives, a line each. What its actions run is each app's own.</summary>
    private static IEnumerable<string> Read(Type contract, object source, string path)
    {
        foreach (var member in contract.GetInterfaces().Where(IsShared).Append(contract).SelectMany(static type => type.GetProperties()))
        {
            if (typeof(ICommand).IsAssignableFrom(member.PropertyType))
                continue;

            var value = member.GetValue(source);
            var name = $"{path}.{member.Name}";
            Type? inner = member.Name switch
            {
                nameof(IRunningWork.HeaderRunningAgents) => typeof(IAgentFace),
                nameof(IRunningWork.RunningSessionActivities) => typeof(IRunningTask),
                nameof(IRunningTask.Presented) when value is IRunningAgent => typeof(IRunningAgent),
                nameof(IContextWindow.ContextBreakdownItems) => typeof(IContextShare),
                nameof(IQueuedSends.QueuedSends) => typeof(IQueuedSend),
                nameof(ICheckout.WorkspaceGit) => typeof(IChangeTotals),
                nameof(ICommentDrafts.PendingComments) => typeof(ICommentDraft),
                _ => null
            };
            if (inner is null || value is null)
                yield return $"{name}: {(ReferenceEquals(value, source) ? "itself" : value)}";
            else if (value is IEnumerable items)
            {
                var index = 0;
                foreach (var line in items.Cast<object>().SelectMany(item => Read(inner, item, $"{name}[{index++}]")))
                    yield return line;
            }
            else
                foreach (var line in Read(inner, value, name))
                    yield return line;
        }

        static bool IsShared(Type type) => type.Assembly == typeof(IChatFacts).Assembly;
    }

    /// <summary>The PC as another device reaches it: what it sends goes through the wire's own format.</summary>
    private sealed class Wire(DataStore store, ChatViewModel pc, Chat chat)
        : IRemoteCommandSink, IRemoteChatDetailsSink, IRemoteActivityDetailSink
    {
        private long _revision;

        /// <summary>How often a card asked for more than the chat's status brings.</summary>
        public int Asked { get; private set; }

        public bool SupportsChatHeader => true;
        public bool SupportsMessageEditing => true;
        public bool SupportsRepliesAndComments => true;
        public bool ShowsLikePc => true;

        public RemoteTranscript Transcript()
        {
            var transcript = RemoteProjector.BuildTranscript(chat, [.. pc.Messages.Select(static row => row.Message)],
                RemoteProjector.BuildStatus(store, pc, chat), true, true, ++_revision, compact: true, workCards: new RemoteWorkCards(store));
            return JsonSerializer.Deserialize(
                JsonSerializer.Serialize(transcript, RemoteJsonContext.Default.RemoteTranscript), RemoteJsonContext.Default.RemoteTranscript)!;
        }

        public Task<RemoteChatDetails?> GetChatDetailsAsync(
            Guid chatId, string part, bool refresh, IReadOnlyCollection<string> openTasks, CancellationToken cancellationToken)
        {
            Asked++;
            var details = new RemoteChatDetails { ChatId = chatId };
            switch (part)
            {
                case RemoteChatDetails.FactsPart:
                    details.Facts = new(chat.CreatedAt, pc.CountChatMessages(chat), pc.Workspace.Files.TotalCount);
                    break;
                case RemoteChatDetails.ContextPart:
                    details.Context = RemoteHeaderProjector.DescribeContext(pc, chat);
                    break;
                case RemoteChatDetails.RunningPart:
                    details.Running = RemoteHeaderProjector.ListRunning(pc, openTasks);
                    details.RunningNotice = pc.BackgroundActivityNotice;
                    break;
            }
            return Task.FromResult(JsonSerializer.Deserialize(
                JsonSerializer.Serialize(details, RemoteJsonContext.Default.RemoteChatDetails), RemoteJsonContext.Default.RemoteChatDetails));
        }

        public Task<RemoteActivityDetails?> GetActivityDetailsAsync(Guid chatId, string cardId, string? stepId) => Task.FromResult<RemoteActivityDetails?>(null);
        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command) => Task.FromResult(new RemoteCommandResult { Ok = true });
        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) => throw new NotSupportedException();
    }
}