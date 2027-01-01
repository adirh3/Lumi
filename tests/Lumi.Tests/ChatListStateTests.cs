using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Localization;
using Lumi.Mobile.ViewModels;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.Remote;
using Lumi.UI;
using Lumi.ViewModels;
using Lumi.Views;
using Lumi.Views.Controls;
using StrataTheme.Animation;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class ChatListStateTests
{
    [Fact]
    public void EachChatShowsItsMostUrgentState()
    {
        var chat = new Chat();
        var raised = new List<string?>();
        chat.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        Assert.Equal(ChatListState.Idle, chat.ListState);

        chat.IsSessionActive = true;
        Assert.Equal(ChatListState.Background, chat.ListState);

        chat.HasUnreadMessages = true;
        Assert.Equal(ChatListState.Unread, chat.ListState);
        chat.ReplyAwaitsInput = true;
        Assert.Equal(ChatListState.ReplyNeedsInput, chat.ListState);

        // A new turn moves past whatever the last reply asked for.
        chat.IsRunning = true;
        Assert.Equal(ChatListState.Working, chat.ListState);
        Assert.False(chat.ReplyAwaitsInput);

        chat.IsAwaitingApproval = true;
        Assert.Equal(ChatListState.NeedsYouNow, chat.ListState);

        chat.IsAwaitingApproval = false;
        chat.IsRunning = false;
        chat.HasUnreadMessages = false;
        Assert.Equal(ChatListState.Background, chat.ListState);
        Assert.Equal(8, raised.Count(name => name == nameof(Chat.ListState)));
    }

    /// <summary>A phone, or a window that shows another computer, lists its chats as that computer's own sidebar does.</summary>
    [Fact]
    public async Task AChatsRowSaysTheSameOnAPhone()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            var project = new Project { Name = "Lumi" };
            var tag = new ChatTag { Name = "Bug", Color = "#FB7185" };
            var data = new AppData { Settings = new UserSettings { AutoSaveChats = false, EnableMemoryAutoSave = false } };
            data.Projects.Add(project);
            data.ChatTags.Add(tag);
            var at = new DateTimeOffset(DateTime.Today.AddHours(12));
            Chat Add(string title, Action<Chat>? with = null)
            {
                at = at.AddMinutes(-1);
                var chat = new Chat { Title = title, CreatedAt = at, UpdatedAt = at };
                chat.Messages.Add(new ChatMessage { Role = "user", Content = title, Timestamp = at });
                chat.MessageCount = 1;
                with?.Invoke(chat);
                data.Chats.Add(chat);
                return chat;
            }

            Add("Pinned", chat => { chat.IsPinned = true; chat.ProjectId = project.Id; });
            Add("Asks", chat => { chat.IsRunning = chat.IsAwaitingInput = true; chat.TagId = tag.Id; });
            Add("Replied with a form", chat => { chat.HasUnreadMessages = chat.ReplyAwaitsInput = true; chat.ProjectId = project.Id; });
            Add("Works", chat => chat.IsRunning = true);
            Add("Replied", chat => chat.HasUnreadMessages = true);
            Add("Works on by itself", chat => chat.IsSessionActive = true);
            Add("Paused", chat => chat.IsRunning = chat.IsPaused = true);
            Add("Idle");
            var family = Add("Family", chat => chat.ProjectId = project.Id);
            Add("First under it", chat => { chat.ParentChatId = family.Id; chat.ProjectId = project.Id; });
            Add("Last under it", chat => { chat.ParentChatId = family.Id; chat.ProjectId = project.Id; chat.IsRunning = true; });
            var folded = Add("Folded");
            Add("Hidden", chat => { chat.ParentChatId = folded.Id; chat.HasUnreadMessages = true; });

            var store = new DataStore(data);
            using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
                startBackgroundJobs: false, initializeCopilotOnStartup: false);
            using var phone = new ChatListViewModel(new NoCommands());
            phone.Apply(RemoteProjector.BuildChatPage(store, main, 0, 60, null, null).Groups);
            // Which families are folded is each device's own.
            main.ToggleSubChatsExpandedCommand.Execute(folded);
            phone.ToggleSubChatsCommand.Execute(phone.FindChat(folded.Id));

            var desktop = main.ChatGroups.SelectMany(group => group.Chats).Select(Describe).ToList();
            Assert.Contains("Asks | NeedsYouNow | unread=False | pinned=False | project= | tag=Bug #FB7185 | under=False last=False | holds 0 open=False Idle", desktop);
            Assert.Equal(string.Join('\n', desktop), string.Join('\n', phone.Rows.OfType<IChatRow>().Select(Describe)));
        }, CancellationToken.None);

        static string Describe(IChatRow row) =>
            $"{row.Title} | {row.ListState} | unread={row.HasUnreadMessages} | pinned={row.IsPinned} | project={(row.ShowProjectBadge ? row.ProjectBadgeText : "")}"
            + $" | tag={(row.HasTag ? $"{row.TagName} {row.TagColor}" : "")} | under={row.IsSubChat} last={row.IsSubChat && row.IsLastSubChat}"
            + $" | holds {row.SubChatCount} open={row.HasSubChats && row.IsSubChatsExpanded} {row.CollapsedSubChatState}";
    }

    /// <summary>By mouse, one chat after another and back: its own title and messages are on screen each time, also when every reply is the same.</summary>
    [Fact]
    public async Task ClickingThroughTheList_ShowsEachChatsOwnMessages()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var chats = Enumerable.Range(1, 4).Select(static n => new Chat
            {
                Title = $"Chat {n}",
                UpdatedAt = DateTimeOffset.Now.AddMinutes(-n),
                Messages =
                {
                    new ChatMessage { Role = "user", Content = $"Question {n}" },
                    new ChatMessage { Role = "assistant", Content = "## Left to do\n\n- The same reply in every chat" },
                },
            }).ToList();
            var data = new AppData
            {
                Settings = new UserSettings { IsOnboarded = true, AutoSaveChats = false, EnableMemoryAutoSave = false },
                Chats = [.. chats],
            };
            using var main = new MainViewModel(new DataStore(data), TestCopilot.Shared, new UpdateService(),
                startBackgroundJobs: false, initializeCopilotOnStartup: false);
            var window = new MainWindow { DataContext = main, Width = 1100, Height = 800 };
            window.Show();
            try
            {
                Pump();
                foreach (var n in new[] { 1, 3, 2, 4, 1, 3 })
                {
                    var row = window.GetVisualDescendants().OfType<ListBoxItem>()
                        .Single(item => ReferenceEquals(item.DataContext, chats[n - 1]) && item.IsEffectivelyVisible);
                    var point = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window)!.Value;
                    window.MouseMove(point);
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);

                    for (var wait = 0; wait < 600 && !OnScreen().SequenceEqual([$"Question {n}"]); wait++)
                    {
                        await Task.Delay(5);
                        Pump();
                    }
                    Assert.Equal([$"Question {n}"], OnScreen());
                    Assert.Equal($"Chat {n}", window.GetVisualDescendants().OfType<Button>()
                        .Single(static button => button.Name == "ChatTitleButton" && button.IsEffectivelyVisible)
                        .GetVisualDescendants().OfType<TextBlock>().First(static text => text.Name == "ChatTitleText").Text);
                    Assert.True(row.IsSelected);
                }
            }
            finally
            {
                window.Close();
            }

            // The questions somebody would see, whichever chat they belong to.
            string[] OnScreen() => window.GetVisualDescendants().OfType<TextBlock>()
                .Where(static text => text.IsEffectivelyVisible && text.GetSelfAndVisualAncestors().All(static part => part.Opacity > 0.5))
                .Select(static text => (text.Inlines is { Count: > 0 } inlines ? inlines.Text : text.Text)?.Trim() ?? "")
                .Where(static text => text.StartsWith("Question ", StringComparison.Ordinal))
                .Distinct().ToArray();

            void Pump()
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
            }
        }, CancellationToken.None);
    }

    private sealed class NoCommands : IRemoteCommandSink
    {
        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command) => Task.FromResult(new RemoteCommandResult());
        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) => throw new NotSupportedException();
    }

    /// <summary>One mark, the same in every list of chats: its shape and color say which state, and only what happens now blinks.</summary>
    [Fact]
    public async Task AChatsMarkShowsItsOneState()
    {
        using var session = HeadlessTestSession.Start(typeof(SkiaHeadlessTestApp));
        await session.Dispatch(() =>
        {
            Loc.Load("en");
            var mark = new ChatStateMark();
            var window = new Window { Content = mark, Width = 100, Height = 60 };
            window.Show();
            try
            {
                Assert.False(mark.IsVisible);
                (ChatListState State, string Name, string Brush, double? Blink)[] marks =
                [
                    (ChatListState.NeedsYouNow, "NeedsYouNowIndicator", "Brush.NeedsYou", 0.9),
                    (ChatListState.ReplyNeedsInput, "ReplyNeedsInputIndicator", "Brush.NeedsYou", null),
                    (ChatListState.Working, "BusyIndicator", "Brush.AccentDefault", 1.2),
                    (ChatListState.Unread, "UnreadIndicator", "Brush.AccentDefault", null),
                    (ChatListState.Background, "BackgroundChatIndicator", "Brush.TextTertiary", null),
                ];
                foreach (var (state, name, brush, blink) in marks)
                {
                    mark.State = state;
                    window.UpdateLayout();
                    var dot = Assert.IsType<Border>(Assert.Single(mark.Children));
                    Assert.True(dot.IsEffectivelyVisible);
                    Assert.Equal(name, dot.Name);
                    var ring = state == ChatListState.Background;
                    Assert.Same(window.FindResource(window.ActualThemeVariant, brush), ring ? dot.BorderBrush : dot.Background);
                    Assert.Equal(ring ? 1.5 : 0, dot.BorderThickness.Left);
                    Assert.Equal(blink is not null, LifecycleOpacityPulse.GetIsActive(dot));
                    if (blink is { } seconds)
                        Assert.Equal(TimeSpan.FromSeconds(seconds), LifecycleOpacityPulse.GetDuration(dot));
                }

                mark.State = ChatListState.Paused;
                var glyph = Assert.IsType<StrataLineIcon>(Assert.Single(mark.Children));
                Assert.Equal("Chat paused", AutomationProperties.GetName(glyph));
                mark.State = ChatListState.Idle;
                Assert.Empty(mark.Children);
                Assert.False(mark.IsVisible);
            }
            finally { window.Close(); }
            return Task.CompletedTask;
        }, CancellationToken.None);
    }

    [Fact]
    public void OnlyAFormOrAPickInAReplyWaitsOnTheUser()
    {
        Assert.Equal("Trip details", InteractiveResponseState.FindInputTitle("""
            Tell me a little more:

            ```form
            {"id":"trip","title":"Trip details","fields":[{"id":"where","label":"Where"}]}
            ```
            """));
        Assert.Equal("Next step", InteractiveResponseState.FindInputTitle("""
            ```results
            {"id":"next","title":"Next step","items":[{"id":"a","label":"Tests"}]}
            ```
            """));
        Assert.Null(InteractiveResponseState.FindInputTitle("""
            ```checklist
            {"id":"list","title":"Packing","items":[{"id":"a","label":"Passport"}]}
            ```
            """));
        Assert.Null(InteractiveResponseState.FindInputTitle("```form\n{\"id\":\"half\",\"title\":\"Still streaming\""));
        Assert.Null(InteractiveResponseState.FindInputTitle("Plain answer."));
    }
}
