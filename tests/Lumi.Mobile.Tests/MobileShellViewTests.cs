using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Styling;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Behaviors;
using Lumi.Mobile.Layout;
using Lumi.Mobile.Localization;
using CommunityToolkit.Mvvm.ComponentModel;
using Lumi.Mobile.Services;
using Lumi.Mobile.Views;
using Lumi.UI;
using Lumi.Views.Controls;
using Lumi.Mobile.ViewModels;
using Lumi.Remote.Protocol;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Mobile.Tests;

/// <summary>
/// Renders the real <see cref="MobileShellView"/> against a real <see cref="MobileShellViewModel"/>.
///
/// These exist because of a bug every view-model test passed straight through: the shell reported
/// <c>Section = Chats</c> while the Library page was what actually got painted. The cause was
/// XAML-only — <c>IsVisible="{Binding IsLibrarySection}"</c> sat on the same control that set
/// <c>DataContext="{Binding Library}"</c>, so the binding resolved against LibraryViewModel, failed,
/// and left the page visible. Only a rendered-tree assertion catches that class of mistake.
/// </summary>
[Collection("Headless mobile UI")]
public sealed class MobileShellViewTests
{
    private const string Pc = "STUDIO-DESKTOP";

    private static Task Run(Action<MobileShellViewModel, Window> body) =>
        RunAsync((shell, window) =>
        {
            body(shell, window);
            return Task.CompletedTask;
        });

    private static async Task RunAsync(Func<MobileShellViewModel, Window, Task> body)
    {
        using var session = HeadlessMobileSession.Start();
        ExceptionDispatchInfo? failure = null;

        await session.Dispatch(async () =>
        {
            MobileShellViewModel? shell = null;
            Window? window = null;
            try
            {
                // post: run inline so property fan-out is observable without pumping the dispatcher.
                shell = new MobileShellViewModel(store: session.NewStore(), post: action =>
                {
                    if (Dispatcher.UIThread.CheckAccess())
                        action();
                    else
                        Dispatcher.UIThread.Post(action);
                });
                window = new Window
                {
                    Width = 412,
                    Height = 892,
                    Content = new MobileShellView { DataContext = shell },
                };
                window.Show();

                await body(shell, window);
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                window?.Close();
                if (shell is not null)
                    await shell.DisposeAsync();
            }
        }, CancellationToken.None);

        failure?.Throw();
    }

    /// <summary>Drains the dispatcher so queued measure/arrange passes actually run.</summary>
    private static void Pump(Window window)
    {
        window.InvalidateMeasure();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// Whether the overlay drawer is open. Asserting this rather than a named Border keeps the test
    /// tied to the behaviour rather than to one implementation of it — these assertions used to
    /// reach for a hand-rolled "SlidingDrawer"/"Scrim" pair that the real drawer control replaced.
    /// </summary>
    private static StrataNavigationDrawer Drawer(Window window) =>
        window.GetVisualDescendants().OfType<StrataNavigationDrawer>().Single();

    private static bool DrawerOpen(Window window) => Drawer(window).IsOpen;

    private static Control Named(Window window, string name) =>
        window.GetVisualDescendants().OfType<Control>().Single(c => c.Name == name);

    /// <summary>A real tap at the control's centre, so hit testing decides what receives it.</summary>
    private static void Tap(Window window, Control control)
    {
        var centre = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(centre, MouseButton.Left);
        window.MouseUp(centre, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class UpdateableWebHost : IMobileHostEnvironment
    {
        public bool HasFixedEndpoint => true;
        public string? FixedBaseUrl => "https://lumi.test";
        public string FixedEndpointName => "Test PC";
        public Action? ApplyWebAppUpdate => () => { };
    }

    private sealed class RecordingNativeTextInputOverlayPresenter : INativeTextInputOverlayPresenter
    {
        public List<Session> Sessions { get; } = [];

        public bool IsAvailable => true;

        public INativeTextInputOverlaySession Create(
            Action<string, int> textChanged,
            Func<Key, KeyModifiers, bool> keyPressed,
            Action<bool> focusChanged)
        {
            var session = new Session(textChanged, keyPressed, focusChanged);
            Sessions.Add(session);
            return session;
        }

        public sealed class Session(
            Action<string, int> textChanged,
            Func<Key, KeyModifiers, bool> keyPressed,
            Action<bool> focusChanged)
            : INativeTextInputOverlaySession
        {
            public bool IsShown { get; private set; }

            public int ShowCount { get; private set; }

            public int HideCount { get; private set; }

            public bool FocusRequested { get; private set; }

            public int FocusRequestCount { get; private set; }

            public Rect Bounds { get; private set; }

            public Rect ClipBounds { get; private set; }

            public string Value { get; private set; } = "";

            public NativeTextInputOverlayOptions Options { get; private set; }

            public int CaretIndex { get; private set; }

            public (int Start, int End) Selection => (CaretIndex, CaretIndex);

            public void Show(
                Rect bounds,
                Rect clipBounds,
                string value,
                NativeTextInputOverlayOptions options)
            {
                IsShown = true;
                ShowCount++;
                Bounds = bounds;
                ClipBounds = clipBounds;
                Value = value;
                Options = options;
            }

            public void Hide()
            {
                IsShown = false;
                HideCount++;
                if (FocusRequested)
                    Blur();
            }

            public void FocusAt(int caretIndex)
            {
                FocusRequested = true;
                FocusRequestCount++;
                CaretIndex = caretIndex;
                focusChanged(true);
            }

            public void Blur()
            {
                FocusRequested = false;
                focusChanged(false);
            }

            public void SimulateText(string value, int? caretIndex = null)
            {
                Value = value;
                CaretIndex = Math.Clamp(caretIndex ?? value.Length, 0, value.Length);
                textChanged(value, CaretIndex);
            }

            public bool SimulateKey(Key key, KeyModifiers modifiers = KeyModifiers.None) =>
                keyPressed(key, modifiers);

            public void Dispose()
            {
                IsShown = false;
                focusChanged(false);
            }
        }
    }

    private static void Pair(MobileShellViewModel shell)
    {
        shell.HostName = Pc;
        shell.IsPaired = true;
    }

    private static void OpenChat(MobileShellViewModel shell) =>
        shell.Chat.Reset(Guid.NewGuid(), "Hello");

    private static async Task<MobileShellViewModel> PairPhoneAsync(HubViewModel hub, MobileSettingsStore store, FakeLumiDesktop pc)
    {
        // Already answered, so the offer doesn't open over what the test does next.
        var settings = store.Load();
        settings.KeepChatsPromptAnswered = true;
        var shell = hub.StartPhone(settings);
        await ConnectAsync(shell, pc);
        return shell;
    }

    /// <summary>Pairs from the phone's setup screen.</summary>
    private static async Task ConnectAsync(MobileShellViewModel shell, FakeLumiDesktop pc)
    {
        shell.Connect.ManualAddress = pc.BaseUrl;
        await shell.Connect.ConnectManuallyCommand.ExecuteAsync(null);
        shell.Connect.PairingCode = "123456";
        await shell.Connect.SubmitCodeCommand.ExecuteAsync(null);
        await pc.SubscriberConnected.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>Pairs one more computer from the picker, and switches to it.</summary>
    private static async Task PairAnotherAsync(HubViewModel hub, FakeLumiDesktop pc)
    {
        hub.Open();
        hub.Address = pc.BaseUrl;
        await hub.ConnectCommand.ExecuteAsync(null);
        hub.Code = "123456";
        await hub.PairCommand.ExecuteAsync(null);
        Assert.Null(hub.Error);
    }

    [Fact]
    public Task HubWaitsForActionsButNotForAutomaticReadReceipts() => RunAsync(async (_, _) =>
    {
        await using var pc = new FakeLumiDesktop();
        pc.Start();
        var store = new MobileSettingsStore(Path.Combine(TestProfile.Root, Guid.NewGuid().ToString("N")));
        await using var hub = new HubViewModel(new PhoneHubDeviceStore(store));
        var shell = await PairPhoneAsync(hub, store, pc);

        foreach (var action in new[] { RemoteProtocol.Actions.OpenChat, RemoteProtocol.Actions.RenameChat })
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reply = new TaskCompletionSource<RemoteCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            pc.CommandResponseFactory = _ =>
            {
                started.TrySetResult();
                return reply.Task;
            };
            var pending = shell.SendCommandAsync(new RemoteCommand(action).With("chatId", Guid.NewGuid().ToString()));
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(action == RemoteProtocol.Actions.OpenChat, shell.CanSwitchComputer);
            }
            finally
            {
                reply.TrySetResult(new RemoteCommandResult { Ok = true });
                await pending;
            }
            Assert.True(shell.CanSwitchComputer);
        }
    });

    [Fact]
    public Task PhoneHubCanSwitchRightAfterOnboardingAndPairWithASuggestedComputer() => RunAsync(async (_, window) =>
    {
        await using var desktop = new FakeLumiDesktop { HostName = "Development workstation with a long name" };
        await using var laptop = new FakeLumiDesktop { HostName = "Laptop", PairingCode = "654321" };
        desktop.Capabilities.Add(RemoteProtocol.Capabilities.DevicesV1);
        desktop.Start();
        laptop.Start();
        desktop.Computers.Add(new(laptop.HostName, laptop.BaseUrl));
        desktop.Computers.Add(new("Other network", "http://192.168.2.4:47653"));
        desktop.Computers.Add(new("Cloud PC", "https://lumi-22222222222222222222222222222222-47653.uks1.devtunnels.ms"));

        var store = new MobileSettingsStore(Path.Combine(TestProfile.Root, Guid.NewGuid().ToString("N")));
        await using var hub = new HubViewModel(new PhoneHubDeviceStore(store));
        var view = Assert.IsType<MobileShellView>(window.Content);
        hub.SessionChanged += next => view.DataContext = next;
        var first = await PairPhoneAsync(hub, store, desktop);
        view.DataContext = first;
        first.Chat.PromptText = "Keep on desktop";
        first.ChatList.ApplyLive(new RemoteChatPage { IsPatch = true, Inbox = new(1, 1, []) { RunningCount = 2 } });
        Layout(window, first, 320, 812);
        Pump(window);
        var switcher = Named(window, "DrawerComputerButton");
        var inbox = Named(window, "DrawerInboxButton");
        Assert.True(inbox.IsEffectivelyVisible);
        Assert.True(switcher.Bounds.Width >= 48 && switcher.Bounds.Height >= 48);
        Assert.True(switcher.Bounds.Right <= inbox.Bounds.Left);
        Tap(window, switcher);
        Assert.True(hub.IsOpen);
        Assert.False(Named(window, "HubLocalButton").IsEffectivelyVisible);
        await hub.RefreshCommand.ExecuteAsync(null);
        Assert.True(hub.IsTailscale);
        var suggested = Assert.Single(hub.Rows, r => !r.IsSaved);
        await hub.ChooseCommand.ExecuteAsync(suggested);
        Assert.True(hub.PairTarget?.BaseUrl == laptop.BaseUrl, hub.Error);
        Assert.Null(laptop.IssuedToken);
        hub.Code = "654321";
        await hub.PairCommand.ExecuteAsync(null);
        Assert.Null(hub.Error);
        await laptop.SubscriberConnected.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(laptop.BaseUrl, store.Load().BaseUrl);
        Assert.False(first.Client.IsEventStreamActive);
        Assert.Empty(hub.Session!.Chat.PromptText);
        hub.Open();
        await hub.ChooseCommand.ExecuteAsync(Assert.Single(hub.Rows, r => r.Computer.BaseUrl == desktop.BaseUrl));
        Assert.Equal("Keep on desktop", hub.Session!.Chat.PromptText);
        Assert.False(hub.Session.IsNavigationOpen);
        Assert.Equal(desktop.IssuedToken, store.Load().Token);
        await WaitUntilAsync(() => hub.Session.IsConnected);
        Assert.Equal(0, hub.Session.Client.Stats.Snapshot().RequestsTo(RemoteProtocol.Routes.Hello));
        Assert.Equal(1, hub.Session.Client.Stats.Snapshot().RequestsTo(RemoteProtocol.Routes.Events));
        // It came back once: the next new chat is empty, as it would be without a switch.
        hub.Session.NewListedChatCommand.Execute(null);
        Assert.Empty(hub.Session.Chat.PromptText);
    });

    // Computers are switched from the list, so that is how the screen of the one left behind is saved.
    [Fact]
    public Task ANewChatsDraftUnderTheListIsStillThereAfterARestart() => RunAsync(async (_, _) =>
    {
        await using var pc = new FakeLumiDesktop();
        pc.Start();
        var store = new MobileSettingsStore(Path.Combine(TestProfile.Root, Guid.NewGuid().ToString("N")));
        await using (var hub = new HubViewModel(new PhoneHubDeviceStore(store)))
        {
            var shell = await PairPhoneAsync(hub, store, pc);
            shell.Chat.PromptText = "Not sent yet";
            shell.IsDrawerOpen = true;
        }

        await using var again = new HubViewModel(new PhoneHubDeviceStore(store));
        var reopened = again.StartPhone(store.Load());
        Assert.True(reopened.IsDrawerOpen);
        reopened.NewListedChatCommand.Execute(null);
        Assert.Equal("Not sent yet", reopened.Chat.PromptText);
    });

    private sealed record KeptComputer(FakeLumiDesktop Pc, RemoteChat Chat, string Answer, string Draft) : IAsyncDisposable
    {
        public string NewChatDraft => $"Something new on {Pc.HostName}";

        /// <summary>A file made for showing one of its pictures, outside the copy.</summary>
        public string? Picture { get; set; }

        public async ValueTask DisposeAsync()
        {
            if (Picture is not null)
                File.Delete(Picture);
            await Pc.DisposeAsync();
        }
    }

    private static KeptComputer StartKeptComputer(string name, string answer, string draft, Guid? projectId = null)
    {
        RemoteChat Row(string title, Guid? project) => new()
        {
            Id = Guid.NewGuid(), Title = title, ProjectId = project, MessageCount = 41, UpdatedAt = DateTimeOffset.UtcNow
        };
        var chat = Row($"{name} plan", projectId);
        var transcript = LongTranscript(chat.Id);
        transcript.Title = chat.Title;
        transcript.IsLatestWindow = true;
        transcript.WindowEndMessageIndex = transcript.TotalRawMessageCount = 41;
        transcript.Turns.Add(new RemoteTranscriptTurn
        {
            Id = "answer", Items = [new RemoteTranscriptItem { Id = "answer", Kind = RemoteProtocol.ItemKinds.Assistant, Text = answer }]
        });
        var pc = new FakeLumiDesktop
        {
            HostName = name,
            Snapshot = new RemoteSnapshot
            {
                HostName = name, IsConnected = true,
                Chats = new RemoteChatPage
                {
                    TotalCount = 2, Groups = [new RemoteChatGroup { Label = "Today", Chats = [chat, Row($"{name} ideas", null)] }]
                }
            },
            Transcript = transcript
        };
        pc.Start();
        return new KeptComputer(pc, chat, answer, draft);
    }

    /// <summary>
    /// Pairs a phone that keeps its chats with both computers, and leaves a draft in a new chat and in a chat of each. The
    /// laptop stays in use.
    /// </summary>
    private static async Task<HubViewModel> KeepChatsOfAsync(string folder, KeptComputer studio, KeptComputer laptop)
    {
        var store = new MobileSettingsStore(folder);
        var hub = new HubViewModel(new PhoneHubDeviceStore(store));
        (await PairPhoneAsync(hub, store, studio.Pc)).KeepsChats = true;
        await ReadAndDraftAsync(studio);
        hub.Session!.ActiveProjectId = studio.Chat.ProjectId;
        await PairAnotherAsync(hub, laptop.Pc);
        await ReadAndDraftAsync(laptop);
        return hub;

        async Task ReadAndDraftAsync(KeptComputer computer)
        {
            var shell = hub.Session!;
            shell.Chat.PromptText = computer.NewChatDraft;
            shell.Chat.Attachments.Add(new PendingAttachment("notes.txt", "notes.txt"));
            await WaitUntilAsync(() => shell.ChatList.FindChat(computer.Chat.Id) is not null);
            shell.ChatList.OpenChatCommand.Execute(shell.ChatList.FindChat(computer.Chat.Id));
            await WaitUntilAsync(() => shell.Chat.Turns.Count > 0 && !shell.Chat.AwaitsPc);
            shell.Chat.PromptText = computer.Draft;

            var pictures = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "LumiMobile", "markdown-images"));
            computer.Picture = Path.Combine(pictures.FullName,
                $"{PhoneCopy.PictureFilesOf(computer.Pc.IssuedToken!)}{computer.Chat.Id:N}-{Guid.NewGuid():N}-0-map.png");
            await File.WriteAllBytesAsync(computer.Picture, [1]);
        }
    }

    private static HubRow RowOf(HubViewModel hub, FakeLumiDesktop pc)
    {
        hub.Open();
        return Assert.Single(hub.Rows, row => row.Computer.BaseUrl == pc.BaseUrl);
    }

    private static Task SwitchToAsync(HubViewModel hub, KeptComputer computer) => hub.ChooseCommand.ExecuteAsync(RowOf(hub, computer.Pc));

    private static async Task ForgetAsync(HubViewModel hub, FakeLumiDesktop pc)
    {
        hub.AskForgetCommand.Execute(RowOf(hub, pc));
        await hub.ForgetCommand.ExecuteAsync(null);
        Assert.Null(hub.Error);
    }

    private static void AssertAsLeft(MobileShellViewModel shell, KeptComputer computer)
    {
        Assert.Equal(computer.Chat.Id, shell.Chat.ChatId);
        Assert.Equal(computer.Answer,
            Assert.Single(shell.Chat.Turns.SelectMany(turn => turn.Items).OfType<AssistantItemViewModel>()).SourceText);
        Assert.Equal(computer.Draft, shell.Chat.PromptText);
    }

    private static string[] ChatsKeptIn(string folder) =>
        [.. Directory.EnumerateFiles(folder, "chat.*", SearchOption.AllDirectories).Select(file => Path.GetFileName(file)!)];

    private static string NameOf(KeptComputer computer) => $"chat.{computer.Chat.Id:N}";

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The phone did not reach the expected state.");
            await Task.Delay(5);
        }
    }

    [Fact]
    public Task EachComputersChatsAndDraftsStayOnThePhoneUntilThatComputerIsForgotten() => RunAsync(async (_, _) =>
    {
        await using var studio = StartKeptComputer("Studio", "Ship on Friday", "Move it to Monday", projectId: Guid.NewGuid());
        await using var laptop = StartKeptComputer("Laptop", "Three open points", "Add a fourth");
        var folder = Path.Combine(TestProfile.Root, Guid.NewGuid().ToString("N"));
        await using (var hub = await KeepChatsOfAsync(folder, studio, laptop))
        {
            // The choice was made once, for every computer.
            Assert.True(hub.Session!.KeepsChats);
            studio.Pc.IsUnreachable = laptop.Pc.IsUnreachable = true;
            await SwitchToAsync(hub, studio);
            AssertAsLeft(hub.Session!, studio);
            // Its list is still on the project it was left on, among the chats the phone knows.
            await WaitUntilAsync(() => !hub.Session!.ChatList.IsRefreshing);
            Assert.Equal(1, hub.Session!.ChatList.VisibleChatCount);
        }

        // The app starts again, with neither computer in reach.
        var store = new MobileSettingsStore(folder);
        await using var again = new HubViewModel(new PhoneHubDeviceStore(store));
        var left = again.StartPhone(store.Load());
        AssertAsLeft(left, studio);
        await SwitchToAsync(again, laptop);
        AssertAsLeft(again.Session!, laptop);

        await ForgetAsync(again, studio.Pc);
        // An update that was still on its way to the session left behind brings nothing back.
        left.Client.Pictures!.StoreChats(new RemoteChatPage());
        await left.Client.Pictures.FlushAsync();
        Assert.Single(Directory.GetDirectories(Path.Combine(folder, "chats")));
        Assert.Equal([NameOf(laptop)], ChatsKeptIn(folder));
        Assert.Single(Directory.GetFiles(folder, "resume*"));
        Assert.False(File.Exists(studio.Picture));
        Assert.True(File.Exists(laptop.Picture));
        AssertAsLeft(again.Session!, laptop);
    });

    [Fact]
    public Task AComputerThatRemovesThePhoneTakesOnlyItsOwnChats() => RunAsync(async (_, _) =>
    {
        await using var studio = StartKeptComputer("Studio", "Ship on Friday", "Move it to Monday");
        await using var laptop = StartKeptComputer("Laptop", "Three open points", "Add a fourth");
        var folder = Path.Combine(TestProfile.Root, Guid.NewGuid().ToString("N"));
        await using var hub = await KeepChatsOfAsync(folder, studio, laptop);
        await hub.Session!.NotifyApplicationDeactivatedAsync();
        await hub.Session.NotifyApplicationActivatedAsync();
        await WaitUntilAsync(() => ChatsKeptIn(folder).Length == 2);

        laptop.Pc.RevokePhone();
        await hub.Session.RefreshSnapshotAsync();
        await WaitUntilAsync(() => !hub.Session.IsPaired && ChatsKeptIn(folder).Length == 1);
        Assert.Equal([NameOf(studio)], ChatsKeptIn(folder));
        Assert.False(File.Exists(laptop.Picture));
        Assert.True(File.Exists(studio.Picture));

        studio.Pc.IsUnreachable = true;
        await SwitchToAsync(hub, studio);
        AssertAsLeft(hub.Session!, studio);
        hub.Session!.NewListedChatCommand.Execute(null);
        Assert.Equal(studio.NewChatDraft, hub.Session.Chat.PromptText);
        Assert.Single(hub.Session.Chat.Attachments);
    });

    [Fact]
    public Task StoppingToKeepChatsRemovesThoseOfEveryComputerAndNoDraft() => RunAsync(async (_, _) =>
    {
        await using var studio = StartKeptComputer("Studio", "Ship on Friday", "Move it to Monday");
        await using var laptop = StartKeptComputer("Laptop", "Three open points", "Add a fourth");
        var folder = Path.Combine(TestProfile.Root, Guid.NewGuid().ToString("N"));
        await using (var hub = await KeepChatsOfAsync(folder, studio, laptop))
        {
            Assert.Contains(NameOf(studio), ChatsKeptIn(folder));
            hub.Session!.KeepsChats = false;
            await WaitUntilAsync(() => ChatsKeptIn(folder).Length == 0);
            Assert.False(File.Exists(studio.Picture) || File.Exists(laptop.Picture));
        }

        var store = new MobileSettingsStore(folder);
        await using var again = new HubViewModel(new PhoneHubDeviceStore(store));
        Assert.Equal(laptop.Draft, again.StartPhone(store.Load()).Chat.PromptText);
        await SwitchToAsync(again, studio);
        Assert.Equal(studio.Draft, again.Session!.Chat.PromptText);
        again.Session.NewListedChatCommand.Execute(null);
        Assert.Equal(studio.NewChatDraft, again.Session.Chat.PromptText);
        Assert.Empty(ChatsKeptIn(folder));
    });

    [Theory]
    [InlineData(412, false, "i20")]
    [InlineData(412, true, "i20")]
    [InlineData(1180, false, "i20")]
    [InlineData(412, false, "tall")]
    [InlineData(412, true, "i20", true)]
    public Task AKeptChatReopensWhereTheUserWasReading(double width, bool restarts, string message, bool hasLeftThePage = false) => RunAsync(async (_, window) =>
    {
        await using var studio = StartKeptComputer("Studio", "Ship on Friday", "");
        await using var laptop = StartKeptComputer("Laptop", "Three open points", "");
        // Far taller than its few words suggest, and just above the last screenful.
        laptop.Pc.Transcript.Turns.Insert(30, new RemoteTranscriptTurn
        {
            Id = "tall", Items = [new RemoteTranscriptItem { Id = "tall", Kind = RemoteProtocol.ItemKinds.User, Text = string.Join("\n", Enumerable.Repeat("x", 120)) }]
        });
        var folder = Path.Combine(TestProfile.Root, Guid.NewGuid().ToString("N"));
        window.Width = width;
        StrataChatShell Transcript() => window.GetVisualDescendants().OfType<StrataChatShell>().Single();
        // Where each message is on the screen, from the first one in view.
        (string Id, double Y)[] InView()
        {
            var scroll = Transcript().TranscriptScrollViewer!;
            return [.. scroll.GetVisualDescendants().OfType<TranscriptTurnView>()
                // The rows of the chat that was left stay a moment longer, hidden.
                .Where(turn => turn.IsEffectivelyVisible)
                .Select(turn => (((TranscriptTurnViewModel)turn.DataContext!).Items[0].Id, turn.TranslatePoint(default, scroll)!.Value.Y, turn.Bounds.Height))
                .Where(turn => turn.Y + turn.Height > 0 && turn.Y < scroll.Viewport.Height)
                .Select(turn => (turn.Id, turn.Y))];
        }
        async Task SettleAsync()
        {
            for (var i = 0; i < 8; i++)
            {
                Pump(window);
                await Task.Delay(20);
            }
        }
        (string Id, double Y) reading;
        async Task ReadsWhereLeftAsync()
        {
            await SettleAsync();
            var now = InView();
            var found = now.FirstOrDefault(turn => turn.Id == reading.Id);
            Assert.True(found.Id is not null && Math.Abs(found.Y - reading.Y) <= 1,
                $"left {reading.Id} at {reading.Y:F1}, came back to {string.Join(", ", now.Take(3).Select(turn => $"{turn.Id} at {turn.Y:F1}"))}");
        }
        await using (var hub = await KeepChatsOfAsync(folder, studio, laptop))
        {
            var view = new MobileShellView { DataContext = hub.Session };
            hub.SessionChanged += next => view.DataContext = next;
            window.Content = view;
            await WaitUntilAsync(() =>
            {
                Pump(window);
                return Transcript() is { VerticalOffset: > 1000, CurrentDistanceFromBottom: < 1 };
            });
            while (InView().All(turn => turn.Id != message))
            {
                Transcript().PreserveViewport();
                Transcript().ScrollToVerticalOffset(Transcript().VerticalOffset - 600);
                await SettleAsync();
            }
            reading = InView()[0];

            studio.Pc.IsUnreachable = laptop.Pc.IsUnreachable = true;
            if (!restarts)
            {
                await SwitchToAsync(hub, studio);
                await SettleAsync();
                Assert.True(Transcript().CurrentDistanceFromBottom < 1, $"{Transcript().CurrentDistanceFromBottom:F0} px above the end it was left at");
                await SwitchToAsync(hub, laptop);
                await ReadsWhereLeftAsync();
                Assert.False(hub.Session!.HasRestoredTranscriptOffset);
                return;
            }
        }

        if (hasLeftThePage)
        {
            foreach (var saved in Directory.GetFiles(folder, "resume*"))
                File.WriteAllText(saved, Regex.Replace(File.ReadAllText(saved), "(\"messageId\": )\"[^\"]+\"", "$1\"gone\""));
        }
        var store = new MobileSettingsStore(folder);
        await using var again = new HubViewModel(new PhoneHubDeviceStore(store));
        window.Content = new MobileShellView { DataContext = again.StartPhone(store.Load()) };
        if (hasLeftThePage)
        {
            // Near it, then, and not at the end.
            await SettleAsync();
            Assert.Contains(InView(), turn => turn.Id == reading.Id);
        }
        else
            await ReadsWhereLeftAsync();
        Assert.False(again.Session!.HasRestoredTranscriptOffset);
    });

    [Fact]
    public Task AForgottenComputerStaysForgottenWhenThePhonePairsAgain() => RunAsync(async (_, _) =>
    {
        await using var studio = new FakeLumiDesktop();
        await using var laptop = new FakeLumiDesktop();
        await using var cloud = new FakeLumiDesktop();
        foreach (var pc in new[] { studio, laptop, cloud })
            pc.Start();
        var store = new MobileSettingsStore(Path.Combine(TestProfile.Root, Guid.NewGuid().ToString("N")));
        await using var hub = new HubViewModel(new PhoneHubDeviceStore(store));
        await PairPhoneAsync(hub, store, studio);
        await PairAnotherAsync(hub, laptop);

        // Disconnected from the one in use, the phone shows its setup screen, and still has the picker.
        await hub.Session!.ForgetPcLocallyCommand.ExecuteAsync(null);
        await ForgetAsync(hub, studio);
        await ConnectAsync(hub.Session, cloud);
        Assert.Equal(cloud.IssuedToken, store.Load().Token);
        Assert.Empty(store.Load().OtherComputers ?? []);
    });
    [Fact]
    public Task AnInvitationOutlastsAnAttemptThatNeverReachedItsComputer() => RunAsync(async (_, _) =>
    {
        await using var current = new FakeLumiDesktop();
        await using var invited = new FakeLumiDesktop { PairingCode = null, Invitation = new string('a', 64) };
        invited.Capabilities.Add(RemoteProtocol.Capabilities.DevicesV1);
        current.Start();
        invited.Start();
        var store = new MobileSettingsStore(Path.Combine(TestProfile.Root, Guid.NewGuid().ToString("N")));
        await using var hub = new HubViewModel(new PhoneHubDeviceStore(store));
        var shell = await PairPhoneAsync(hub, store, current);

        // The other computer's QR is scanned while the phone still waits for the one it is on.
        var reply = new TaskCompletionSource<RemoteCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        current.CommandResponseFactory = _ => reply.Task;
        var pending = shell.SendCommandAsync(
            new RemoteCommand(RemoteProtocol.Actions.RenameChat).With("chatId", Guid.NewGuid().ToString()));
        await shell.HandleConnectionLaunchAsync(new MobileConnectionLaunchRequest(invited.BaseUrl, invited.Invitation));
        await hub.ConnectCommand.ExecuteAsync(null);
        Assert.NotNull(hub.Error);

        reply.SetResult(new RemoteCommandResult { Ok = true });
        await pending;
        await hub.ConnectCommand.ExecuteAsync(null);
        Assert.Null(hub.Error);
        Assert.Equal(invited.BaseUrl, store.Load().BaseUrl);
        Assert.Equal(invited.IssuedToken, store.Load().Token);
    });

    [Fact]
    public Task ScanningASavedTunnelAfterForgettingTheActivePcStillConfirmsReplacement() => RunAsync(async (_, window) =>
    {
        const string origin = "https://studio-47653.euw.devtunnels.ms";
        var ticket = new string('A', 64);
        await using var pc = new FakeLumiDesktop { HostName = "Studio", Invitation = ticket };
        pc.Capabilities.Add(RemoteProtocol.Capabilities.DevicesV1);
        pc.Start();
        var store = new MobileSettingsStore(Path.Combine(TestProfile.Root, Guid.NewGuid().ToString("N")));
        var phone = store.Load();
        phone.BaseUrl = "https://laptop-47653.euw.devtunnels.ms";
        phone.Token = new string('b', 64);
        phone.DiscoveryNetwork = RemoteNetwork.DevTunnel;
        var saved = new string('c', 64);
        phone.OtherComputers = [new() { BaseUrl = origin, HostName = "Studio", Token = saved }];
        store.Save(phone);
        await using var hub = new HubViewModel(new TunnelDevices(store, pc));
        var shell = hub.StartPhone(phone);
        var view = Assert.IsType<MobileShellView>(window.Content);
        view.DataContext = shell;
        hub.SessionChanged += next => view.DataContext = next;
        await shell.ForgetPcLocallyCommand.ExecuteAsync(null);
        Assert.False(shell.IsPaired);
        hub.IsOpen = false;

        await shell.HandleConnectionLaunchAsync(new(origin, ticket));
        await SettleFramesAsync(window, 22);
        Assert.Equal("Studio", hub.ReplaceTarget?.HostName);
        var replace = Named(window, "HubReplacePairingButton");
        Assert.True(replace.IsEffectivelyVisible);
        Assert.Equal(saved, Assert.Single(store.Load().PairingTokens));
        Assert.Null(pc.IssuedToken);
        Tap(window, replace);
        await hub.ReplacePairingCommand.ExecutionTask!;
        Assert.Null(hub.Error);
        Assert.NotNull(pc.IssuedToken);
        Assert.Equal(pc.IssuedToken, Assert.Single(store.Load().PairingTokens));
        Assert.Equal(origin, store.Load().BaseUrl);
    });

    [Fact]
    public Task APhoneFindsTheOtherTunnelComputersButStillNeedsEachNewComputersQr() => RunAsync(async (_, window) =>
    {
        const string home = "https://home1234-47653.euw.devtunnels.ms";
        const string laptop = "https://mobile23-47653.euw.devtunnels.ms";
        const string office = "https://workdesk-55001.uks1.devtunnels.ms";
        var ticket = new string('A', 64);
        await using var pc = new FakeLumiDesktop
        {
            HostName = "Studio", Invitation = ticket,
            Snapshot = new RemoteSnapshot { HostName = "Studio", IsConnected = true }
        };
        pc.Capabilities.Add(RemoteProtocol.Capabilities.DevicesV1);
        pc.Computers.Add(new("Travel laptop", "https://lumi-11111111111111111111111111111111-47653.euw.devtunnels.ms")
            { WebAppOrigin = laptop });
        pc.Start();
        var store = new MobileSettingsStore(Path.Combine(TestProfile.Root, Guid.NewGuid().ToString("N")));
        var phone = store.Load();
        phone.KeepChatsPromptAnswered = true;
        phone.OtherComputers = [new() { BaseUrl = laptop, HostName = "Old name", Token = new string('b', 64) }];
        store.Save(phone);
        await using var hub = new HubViewModel(new TunnelDevices(store, pc));
        var shell = hub.StartPhone(phone);
        Assert.IsType<MobileShellView>(window.Content).DataContext = shell;
        await shell.HandleConnectionLaunchAsync(new(home, ticket));
        await shell.Connect.ConnectManuallyCommand.ExecuteAsync(null);
        Assert.True(shell.IsPaired, shell.Connect.ErrorText);
        await WaitUntilAsync(() => shell.IsConnected);
        shell.Chat.PromptText = "Unsent on Studio";
        Layout(window, shell, 360, 812);
        hub.Open();
        await WaitUntilAsync(() => !hub.IsSearching);
        await SettleFramesAsync(window, 22);
        Assert.Equal(["Studio", "Travel laptop"], hub.Rows.Select(row => row.Name));
        var refresh = Named(window, "HubRefreshButton");
        Assert.True(refresh.Bounds.Width >= 48 && refresh.Bounds.Height >= 48);

        pc.Computers.AddRange([
            new("Office", "https://lumi-22222222222222222222222222222222-55001.uks1.devtunnels.ms") { WebAppOrigin = office },
            new("Alias", office) { WebAppOrigin = office }
        ]);
        Tap(window, refresh);
        await hub.RefreshCommand.ExecutionTask!;
        Pump(window);
        Assert.Equal(["Studio", "Travel laptop", "Office"], hub.Rows.Select(row => row.Name));
        Assert.True(hub.Rows[0].IsCurrent);
        Assert.True(hub.Rows[1].CanForget);
        Assert.Equal(office, Assert.Single(hub.Rows, row => row.IsNew).Computer.BaseUrl);
        var button = window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.Name == "HubComputerButton" && b.DataContext is HubRow { IsNew: true });
        Tap(window, button);
        await SettleFramesAsync(window, 12);
        Assert.True(Named(window, "HubTunnelInstructions").IsEffectivelyVisible);
        Assert.Equal("Office", hub.QrTarget);
        Assert.Null(hub.Error);
        Assert.Same(shell, hub.Session);
        Assert.Equal("Unsent on Studio", shell.Chat.PromptText);
        Assert.Equal(home, store.Load().BaseUrl);
        Assert.Equal(pc.IssuedToken, store.Load().Token);
        Assert.Equal(laptop, Assert.Single(store.Load().OtherComputers!).BaseUrl);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task FreshTunnelQrReplacesOnlyTheConfirmedPairing(bool current) => RunAsync(async (_, window) =>
    {
        const string origin = "https://fs3t88qv-47653.euw.devtunnels.ms";
        const string other = "https://sample23-47653.euw.devtunnels.ms";
        var ticket = new string('A', 64);
        await using var pc = new FakeLumiDesktop { PairingCode = null, Invitation = ticket };
        pc.Capabilities.Add(RemoteProtocol.Capabilities.DevicesV1);
        pc.Start();
        var store = new MobileSettingsStore(Path.Combine(TestProfile.Root, Guid.NewGuid().ToString("N")));
        var phone = store.Load();
        var revoked = new string('b', 64);
        var retained = new string('d', 64);
        phone.HostName = current ? "Studio" : "Laptop";
        phone.BaseUrl = current ? origin : other;
        phone.Token = current ? revoked : retained;
        phone.DiscoveryNetwork = RemoteNetwork.DevTunnel;
        phone.OtherComputers = [new()
        {
            BaseUrl = current ? other : origin, HostName = current ? "Laptop" : "Studio",
            Token = current ? retained : revoked
        }];
        store.Save(phone);
        await using var hub = new HubViewModel(new TunnelDevices(store, pc));
        var shell = hub.StartPhone(phone);
        var view = Assert.IsType<MobileShellView>(window.Content);
        view.DataContext = shell;
        hub.SessionChanged += next => view.DataContext = next;
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.ShowGatewaySignInAction);
        shell.Chat.PromptText = "Unsent";
        await shell.HandleConnectionLaunchAsync(new(phone.BaseUrl));
        Assert.False(hub.IsOpen);
        await shell.HandleConnectionLaunchAsync(new(origin, ticket));
        await SettleFramesAsync(window, 22);
        Assert.Equal("Studio", hub.TargetName);
        Assert.True(Named(window, "HubReplacePairingButton").IsEffectivelyVisible);
        Tap(window, Named(window, "HubCancelButton"));
        Assert.False(hub.IsOpen);
        Assert.Contains(revoked, store.Load().PairingTokens);
        Assert.Equal("Unsent", shell.Chat.PromptText);

        await shell.HandleConnectionLaunchAsync(new(origin, new string('C', 64)));
        await hub.ReplacePairingCommand.ExecuteAsync(null);
        Assert.NotNull(hub.Error);
        Assert.Contains(revoked, store.Load().PairingTokens);
        Assert.Equal("Unsent", shell.Chat.PromptText);

        await shell.HandleConnectionLaunchAsync(new(origin, ticket));
        await SettleFramesAsync(window, 22);
        Assert.True(hub.IsOpen);
        Tap(window, Named(window, "HubReplacePairingButton"));
        await hub.ReplacePairingCommand.ExecutionTask!;
        Assert.Null(hub.Error);
        Assert.NotSame(shell, hub.Session);
        Assert.NotNull(pc.IssuedToken);
        await WaitUntilAsync(() => hub.Session!.IsConnected || hub.Session!.IsGatewaySignInRequired);
        Assert.True(hub.Session!.IsConnected, hub.Session.ConnectionMessage);
        Assert.Equal(pc.IssuedToken, store.Load().Token);
        Assert.Equal(retained, Assert.Single(store.Load().OtherComputers!).Token);
        Assert.False(hub.IsOpen);
    });

    // Use the real phone store and picker, with only Microsoft's HTTPS hop and browser replaced.
    private sealed class TunnelDevices(MobileSettingsStore storage, FakeLumiDesktop pc) : HubDeviceStore, IPhoneTunnelPlatform
    {
        private readonly PhoneHubDeviceStore _phone = new(storage);
        private PhoneTunnelStore? _tunnels;
        public override bool IsDesktop => false;
        public override RemoteNetwork Network => _phone.Network;
        public override IEnumerable<RemoteComputer> Computers => _phone.Computers;
        public override Task<MobileConnectionSettings> LoadAsync(RemoteComputer computer) => _phone.LoadAsync(computer);
        public override Task RememberAsync(MobileConnectionSettings settings) => _phone.RememberAsync(settings);
        public override Task ForgetAsync(RemoteComputer computer) => _phone.ForgetAsync(computer);
        public override Task<List<RemoteComputer>> DiscoverAsync(LumiRemoteClient? client, CancellationToken ct) =>
            _phone.DiscoverAsync(client, ct);
        public override LumiRemoteClient CreateClient(MobileConnectionSettings settings) =>
            new(settings.DeviceId, settings.DeviceName, (_tunnels ??= new(this)).CreateHandler(new TestRelay(pc.BaseUrl)));

        public RemoteTunnelAccess? Read(string key) => null;
        public void Write(string key, RemoteTunnelAccess? access) { }
        public Task<string?> SignInAsync(string origin, string proof, CancellationToken ct) =>
            Task.FromResult(pc.Invitation is { } invitation && RemoteTunnelSignIn.Matches(origin, invitation, proof, DateTimeOffset.UtcNow)
                ? RemoteTunnelSignIn.Protect(new() { Token = "fixture", ExpiresAt = DateTimeOffset.UtcNow.AddDays(1) }, invitation, proof)
                : null);

        private sealed class TestRelay(string address) : DelegatingHandler(LumiRemoteClient.CreateDefaultHandler())
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Assert.Equal("tunnel fixture", Assert.Single(request.Headers.GetValues(RemoteTunnelSignIn.AuthorizationHeader)));
                request.Headers.Remove(RemoteTunnelSignIn.AuthorizationHeader);
                request.RequestUri = new Uri(address + request.RequestUri!.PathAndQuery);
                return base.SendAsync(request, ct);
            }
        }
    }

    private sealed class WebPickerHost(string origin) : IMobileHostEnvironment
    {
        public bool HasFixedEndpoint => true;
        public string FixedBaseUrl => origin;
        public string FixedEndpointName => "Studio";
        public List<string> Opened { get; } = [];
        public Func<string, bool> OpenComputerWebApp => address => { Opened.Add(address); return true; };
    }

    [Fact]
    public Task WebPickerUsesThePairedDesktopAndOpensOnlyPublishedWebApps() => RunAsync(async (_, window) =>
    {
        await using var desktop = new FakeLumiDesktop
        {
            HostName = "Studio", Invitation = new string('a', 64),
            Snapshot = new RemoteSnapshot { HostName = "Studio", IsConnected = true }
        };
        desktop.Capabilities.AddRange([RemoteProtocol.Capabilities.DevicesV1, RemoteProtocol.Capabilities.ResumePingV1]);
        desktop.Start();
        const string web = "https://laptop.example.ts.net:8443";
        desktop.Computers.AddRange([
            new("Laptop", "http://100.75.0.2:47653") { WebAppOrigin = web },
            new("Duplicate", web) { WebAppOrigin = web },
            new("Studio", desktop.BaseUrl) { WebAppOrigin = desktop.BaseUrl },
            new("No web app", "http://100.75.0.3:47653"),
            new("Not an origin", web) { WebAppOrigin = web + "/app/?lumi-chat=old" },
            new("Other network", "http://192.168.2.4:47653") { WebAppOrigin = "http://192.168.2.4:47653" }
        ]);
        var previous = MobilePlatformServices.HostEnvironment;
        var host = new WebPickerHost(desktop.BaseUrl);
        MobilePlatformServices.HostEnvironment = host;
        try
        {
            var store = new MobileSettingsStore(Path.Combine(TestProfile.Root, Guid.NewGuid().ToString("N")));
            var settings = store.Load();
            settings.KeepChatsPromptAnswered = true;
            store.Save(settings);
            await using var page = new MobileShellViewModel(store: store);
            page.ShowStartupSurface();
            var view = Assert.IsType<MobileShellView>(window.Content);
            view.DataContext = page;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            page.Client.FrameReceived += _ => ready.TrySetResult();
            page.Connect.TakeWebInvitation = () => desktop.Invitation;
            await page.StartAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Layout(window, page, 390, 844);
            Tap(window, Named(window, "DrawerComputerButton"));
            var picker = Assert.IsType<WebHubViewModel>(page.ComputerPicker);
            Assert.True(picker.IsOpen && page.CanGoBack);
            await picker.RefreshCommand.ExecuteAsync(null);
            Pump(window);
            Assert.DoesNotContain(window.GetVisualDescendants(), control => control.Name == "HubWifiButton");
            Assert.True(Named(window, "HubWebRefreshButton").IsEffectivelyVisible);
            Assert.Equal(["Studio", "Laptop"], picker.Rows.Select(row => row.Name));
            Assert.True(picker.Rows[0].IsCurrent);
            Assert.Empty(host.Opened);
            page.GoBackCommand.Execute(null);
            Assert.False(picker.IsOpen);

            // The list can be opened from the local copy before the desktop answers on resume.
            await page.Client.StopEventStreamAsync();
            await WaitUntilAsync(() => !page.IsConnected);
            picker.Open();
            Assert.NotNull(picker.DiscoveryIssue);
            const string other = "https://office.example.ts.net:8443";
            desktop.Computers.Add(new("Office", "http://100.75.0.4:47653") { WebAppOrigin = other });
            await page.StartAsync();
            await WaitUntilAsync(() => !picker.IsSearching && picker.Rows.Count == 3);
            Assert.Null(picker.DiscoveryIssue);
            Assert.Equal(["Studio", "Laptop", "Office"], picker.Rows.Select(row => row.Name));
            await picker.ChooseCommand.ExecuteAsync(Assert.Single(picker.Rows, row => row.Name == "Laptop"));
            Assert.Equal([web], host.Opened);
            Assert.False(picker.IsOpen);
            Assert.Equal(desktop.BaseUrl, page.Client.BaseUrl);
            Assert.Equal(desktop.IssuedToken, store.Load().Token);
            Assert.True(page.Client.IsEventStreamActive);
            await page.NotifyApplicationDeactivatedAsync();
            Assert.False(page.Client.IsEventStreamActive);
        }
        finally
        {
            MobilePlatformServices.HostEnvironment = previous;
        }
    });

    private static RemoteTranscript LongTranscript(Guid chatId) => new()
    {
        ChatId = chatId,
        Revision = 1,
        Turns =
        [
            .. Enumerable.Range(0, 40).Select(i => new RemoteTranscriptTurn
            {
                Id = $"t{i}",
                Items =
                [
                    new RemoteTranscriptItem
                    {
                        Id = $"i{i}",
                        Kind = RemoteProtocol.ItemKinds.User,
                        Text = $"message number {i} with enough text to take a line or two on a phone"
                    }
                ]
            })
        ]
    };

    private static void Layout(Window window, MobileShellViewModel shell, double width, double height,
        FoldPosture posture = FoldPosture.Flat, double hingeSize = 0, double hingePosition = 0)
    {
        // Drive the same path the real heads use: the host pushes posture onto the view, the view
        // derives the layout from its own bounds. Calling shell.UpdateLayout directly would bypass
        // (and be immediately overwritten by) the view's own size-changed push.
        var view = (MobileShellView)window.Content!;
        view.Posture = posture;
        view.HingeSize = hingeSize;
        view.HingePosition = hingePosition;

        window.Width = width;
        window.Height = height;
        Pump(window);
    }

    /// <summary>
    /// The app IS the chat: it launches straight into a conversation surface, never a list. This is
    /// the single most important structural property of the redesign, and the thing every other
    /// navigation assertion below depends on.
    /// </summary>
    [Fact]
    public async Task PairedShell_LandsOnTheChatSurfaceNotAList()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            Layout(window, shell, 412, 892);

            Assert.True(shell.IsChatPage);
            Assert.True(Named(window, "ChatSurface").IsVisible);
            Assert.False(Named(window, "LibraryHost").IsVisible);
            Assert.False(Named(window, "SettingsPage").IsVisible);

            var separator = window.GetVisualDescendants().OfType<Border>()
                .Single(border => border.Name == "PART_HeaderSeparator");
            Assert.Equal(0, separator.Bounds.Height);

            // Nothing is docked or slid open on a phone until the user asks for it.
            Assert.False(shell.IsDrawerDocked);
            Assert.False(DrawerOpen(window));
        });
    }

    [Fact]
    public async Task SettingsContentIsBuiltOnTheFirstVisitNotDuringChatStartup()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            var settings = new MobileSettingsView { DataContext = shell, IsVisible = false };
            window.Content = settings;
            Pump(window);
            Assert.Null(settings.Content);

            shell.SelectPlace(MobilePlace.Settings);
            settings.IsVisible = true;
            Pump(window);
            var content = Assert.IsAssignableFrom<Control>(settings.Content);
            Assert.True(settings.FindControl<Button>("SettingsConnectionRow")?.IsEffectivelyVisible);

            settings.IsVisible = false;
            shell.SelectPlace(MobilePlace.Chats);
            settings.IsVisible = true;
            shell.SelectPlace(MobilePlace.Settings);
            Pump(window);
            Assert.Same(content, settings.Content);
        });
    }

    [Fact]
    public async Task HiddenPagesBuildContentLazilyOnFirstUse()
    {
        await Run((shell, window) =>
        {
            Pair(shell);

            var search = new MobileSearchView { DataContext = shell, IsVisible = false };
            window.Content = search;
            Pump(window);
            Assert.Null(search.Content);
            search.IsVisible = true;
            Pump(window);
            Assert.NotNull(search.FindControl<TextBox>("SearchField"));

            var library = new LibraryView { DataContext = shell.Library, IsVisible = false };
            window.Content = library;
            Pump(window);
            Assert.Null(library.Content);
            library.EnsureInitialized();
            Pump(window);
            Assert.NotNull(library.FindControl<StackPanel>("LibraryListContent"));

            var preview = new FilePreviewView { DataContext = null };
            window.Content = preview;
            Pump(window);
            Assert.Null(preview.Content);
            preview.DataContext = new FilePreviewViewModel(
                new RemoteAttachment { FileName = "readme.md", Extension = ".md", MessageId = Guid.NewGuid() },
                Guid.NewGuid(),
                _ => Task.FromResult(new ProducedFileDownload(null, null)));
            Pump(window);
            Assert.NotNull(preview.FindControl<Button>("PreviewBackButton"));

            var git = new GitChangesView { DataContext = null };
            window.Content = git;
            Pump(window);
            Assert.Null(git.Content);
            git.DataContext = new GitReviewViewModel(Guid.NewGuid(), null, null, () => { }, () => { });
            Pump(window);
            Assert.NotNull(git.FindControl<Grid>("GitPanes"));

            var connect = new ConnectView { DataContext = shell.Connect, IsVisible = false };
            window.Content = connect;
            Pump(window);
            Assert.Null(connect.Content);
            connect.EnsureInitialized();
            Pump(window);
            Assert.NotNull(connect.Content);
        });
    }

    /// <summary>What a sheet is filled with gets its look from beside the sheets, so every page that has one brings it.</summary>
    [Fact]
    public async Task EverySheetGivesItsRowsTheirLook()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            var view = (MobileShellView)window.Content!;
            var library = view.FindControl<LibraryView>("LibraryPage")!;
            library.EnsureInitialized();
            view.FindControl<MobileSettingsView>("SettingsPage")!.EnsureInitialized();
            Assert.True(view.TryFindResource("Mobile.Sheet.RowHeight", out var height));

            var sheets = 0;
            foreach (var page in new Control[] { view, new LiveBrowserView() })
            {
                window.Content = page;
                foreach (var sheet in page.GetLogicalDescendants().OfType<StrataBottomSheet>().ToArray())
                {
                    var row = new Button { Classes = { "sheet-item" } };
                    sheet.Content = row;
                    Assert.True(Equals(height, row.MinHeight), $"a row in {sheet.Name ?? sheet.Title} is {row.MinHeight} high");
                    sheets++;
                }
            }
            Assert.True(sheets > 25, $"only {sheets} sheets");

            window.Content = view;
            var elsewhere = new Button { Classes = { "sheet-item" } };
            library.FindControl<StackPanel>("LibraryListContent")!.Children.Add(elsewhere);
            Assert.NotEqual(height, elsewhere.MinHeight);
        });
    }

    [Fact]
    public async Task ButtonsThatNeverShowTheHoverLineAreBuiltWithoutItsParts()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            shell.SelectPlace(MobilePlace.Settings);
            Pump(window);
            var other = new Button { Content = "Other", Classes = { "other-row" } };
            var settings = (Control)Named(window, "SettingsPage");
            settings.GetVisualDescendants().OfType<StackPanel>().First(panel => panel.IsEffectivelyVisible).Children.Add(other);
            foreach (var section in new[] { SettingsSection.None, SettingsSection.Appearance })
            {
                shell.SettingsSection = section;
                Pump(window);
                foreach (var name in section == SettingsSection.None ? new[] { "list-row", "place" } : ["segment", "bare-choice"])
                {
                    var buttons = window.GetVisualDescendants().OfType<Button>().Where(button => button.Classes.Contains(name) && button.IsEffectivelyVisible).ToArray();
                    Assert.True(buttons.Length > 1, $"only {buttons.Length} of {name}");
                    Assert.All(buttons, button => Assert.False(HasHoverLine(button)));
                }
                if (section == SettingsSection.None) Assert.True(HasHoverLine(other));
            }

            static bool HasHoverLine(Button button) => button.GetVisualDescendants().Any(part => part.Name == "PART_Aurora");
        });
    }

    [Fact]
    public async Task ElevatedTopChromeFollowsFullPaneVersusIslandSurfaces()
    {
        await Run((shell, window) =>
        {
            Assert.False(shell.UsesElevatedTopChrome);
            Pair(shell);
            Pump(window);
            // Phone single-pane chat fills the top edge with ChatCanvas.
            Assert.True(shell.UsesElevatedTopChrome);

            shell.IsDrawerOpen = true;
            Pump(window);
            Assert.False(shell.UsesElevatedTopChrome);

            shell.IsDrawerOpen = false;
            shell.SelectPlace(MobilePlace.Settings);
            Pump(window);
            Assert.False(shell.UsesElevatedTopChrome);

            shell.SettingsSection = SettingsSection.Appearance;
            Pump(window);
            Assert.True(shell.UsesElevatedTopChrome);

            // Wide two-pane / unfolded Fold surrounds islands with Surface0 canvas.
            shell.UpdateLayout(900, 800, FoldPosture.Flat, 0, 0);
            Pump(window);
            Assert.False(shell.UsesElevatedTopChrome);
        });
    }

    [Fact]
    public async Task WorkLeftRunningHasAPillThatOpensItAndCanStopIt()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            shell.IsConnected = true;
            shell.IsHostReady = true;
            OpenChat(shell);
            shell.ChatList.Apply(
            [
                new RemoteChatGroup
                {
                    Label = "Today",
                    Chats = [new RemoteChat { Id = shell.Chat.ChatId, Title = "Background" }]
                }
            ]);
            shell.Chat.ApplyStatus(new RemoteChatStatus
            {
                ChatId = shell.Chat.ChatId,
                IsSessionActive = true
            });
            Layout(window, shell, 1200, 900);

            var indicator = Named(window, "HeaderRunningButton");
            Assert.True(indicator.IsEffectivelyVisible);
            Tap(window, indicator);
            Pump(window);
            Assert.True(shell.Chat.IsRunningSheetOpen);
            var stop = Assert.IsType<Button>(Named(window, "StopBackgroundSession"));
            Assert.True(stop.IsEffectivelyVisible && stop.IsEnabled);
            Assert.True(stop.Bounds.Height >= 48, "a finger has to find it");
            Assert.Same(shell.Chat.StopCommand, stop.Command);

            // However much runs, the sheet scrolls as one, down to Stop.
            for (var index = 0; index < 20; index++)
                shell.Chat.Header.RunningSessionActivities.Add(new RunningTaskViewModel(shell.Chat.Header, new RemoteRunningTask
                {
                    Id = $"{index}", Title = $"Command {index}", Owner = "PowerShell", StartedAt = DateTimeOffset.UtcNow
                }));
            typeof(ObservableObject).GetMethod("OnPropertyChanged", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, [typeof(string)])!
                .Invoke(shell.Chat.Header, [nameof(ChatHeaderViewModel.HasRunningSessionActivities)]);
            Layout(window, shell, 390, 700);
            Pump(window);
            Assert.False(IsWithin(stop));
            Assert.Single(stop.GetVisualAncestors().OfType<ScrollViewer>()).ScrollToEnd();
            Pump(window);
            Assert.True(IsWithin(stop));
            shell.Chat.Header.RunningSessionActivities.Clear();
            Layout(window, shell, 1200, 900);

            bool IsWithin(Control control) =>
                control.TranslatePoint(new Point(0, control.Bounds.Height), window) is { Y: var bottom } && bottom <= window.Height;

            shell.Chat.IsRunningSheetOpen = false;
            Pump(window);
            Assert.False(Assert.IsType<StrataChatComposer>(Named(window, "Composer")).IsBusy);
            Assert.False(Assert.IsType<StrataTypingIndicator>(Named(window, "ChatTyping")).IsActive);
            Assert.Contains(window.GetVisualDescendants().OfType<Control>(), control =>
                control.Name == "BackgroundChatIndicator" && control.IsEffectivelyVisible);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Control>(), control =>
                control.Name == "BusyIndicator" && control.IsEffectivelyVisible);

            shell.Chat.IsBusy = true;
            Pump(window);
            Assert.False(indicator.IsEffectivelyVisible);

            shell.Chat.IsBusy = false;
            shell.Chat.IsStreaming = true;
            Pump(window);
            Assert.False(indicator.IsEffectivelyVisible);

            shell.Chat.IsStreaming = false;
            shell.Chat.IsSessionActive = false;
            Pump(window);
            Assert.False(indicator.IsEffectivelyVisible);
        });
    }

    [Fact]
    public async Task SlashStrategy_CanBeTappedAndOnlyChangesTheMobileDraft()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            Layout(window, shell, 412, 892);
            shell.Chat.AvailableSkills.Add(new StrataComposerChip("Code review"));

            var input = Assert.IsType<TextBox>(Named(window, "PART_Input"));
            var popup = Assert.IsType<Popup>(Named(window, "PART_AutoCompletePopup"));
            Border? Option(string name) => popup.Child!.GetVisualDescendants().OfType<Border>()
                .SingleOrDefault(row => row.Name == "SlashOption" + name);
            void Type(string text, int caret)
            {
                input.Text = text;
                input.CaretIndex = caret;
                Pump(window);
                Assert.True(popup.IsOpen);
            }

            Type("/", 1);
            Assert.Null(Option("Autopilot"));
            Assert.Contains(popup.Child!.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "Code review");

            shell.Client.MarkProtocolCompatibleForTests(runOptions: true);
            shell.Chat.ApplyCatalogs(new RemoteSettings { UseByokOnly = true });
            Type("/Existing draft", 1);
            Assert.NotNull(Option("Autopilot"));
            Assert.False(Option("Research")!.IsEnabled);
            var row = Assert.IsType<Border>(Option("Parallel"));
            Assert.True(row.Bounds.Height >= 48);
            Tap(window, row);

            Assert.False(popup.IsOpen);
            Assert.Equal("Existing draft", shell.Chat.PromptText);
            Assert.Equal(RemoteProtocol.RunOptions.Parallel, Assert.Single(shell.Chat.RunOptions).Id);
            var chips = Assert.IsType<ItemsControl>(Named(window, "ComposerRunOptionChips"));
            Assert.True(chips.IsEffectivelyVisible);
            Assert.Single(chips.Items);
            Assert.Equal(Guid.Empty, shell.Chat.ChatId);
        });
    }

    [Fact]
    public async Task NativeComposer_RemainsVisibleBesideDockedDrawerButHidesForOverlays()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);

            Assert.True(ChatDetailView.ShouldShowNativeComposerEditor(shell));

            shell.ToggleDrawerCommand.Execute(null);
            Assert.True(shell.IsDrawerOverlay);
            Assert.False(ChatDetailView.ShouldShowNativeComposerEditor(shell));

            Layout(window, shell, 1200, 900);
            Assert.True(shell.IsDrawerDocked);
            Assert.False(shell.IsDrawerOverlay);
            Assert.True(ChatDetailView.ShouldShowNativeComposerEditor(shell));

            shell.Chat.OpenRunSettingsSheetCommand.Execute(null);
            Assert.False(ChatDetailView.ShouldShowNativeComposerEditor(shell));
        });
    }

    [Fact]
    public async Task PairedButOffline_ShowsAVisibleReconnectBanner()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            shell.IsConnected = false;
            shell.IsHostReady = false;
            Layout(window, shell, 412, 892);

            var banner = Named(window, "ConnectionBanner");
            Assert.True(banner.IsEffectivelyVisible);
            Assert.Contains("Reconnecting", shell.ConnectionBannerText);
            Assert.Contains(Pc, shell.ConnectionBannerText);
            shell.ConnectionMessage = "Microsoft sign-in needs attention. Reopen this web app.";
            Pump(window);
            Assert.Contains("Microsoft sign-in needs attention", shell.ConnectionBannerText);

            shell.IsConnected = true;
            shell.IsHostReady = true;
            Pump(window);
            Assert.False(banner.IsEffectivelyVisible);
        });
    }

    [Fact]
    public async Task UnpairedShell_PaintsConnectFlowOnly()
    {
        await Run((shell, window) =>
        {
            Layout(window, shell, 412, 892);

            Assert.True(Named(window, "ConnectHost").IsVisible);
            Assert.False(Named(window, "NavDrawer").IsVisible);
        });
    }

    [Fact]
    public async Task BrowserPairingInputTracksTheRenderedFieldAndHidesWhenPairingStarts()
    {
        var presenter = new RecordingNativeTextInputOverlayPresenter();
        MobilePlatformServices.TextInputOverlayPresenter = presenter;
        try
        {
            await Run((shell, window) =>
            {
                Layout(window, shell, 412, 892);
                shell.Connect.TargetHostName = Pc;
                shell.Connect.Step = ConnectStep.EnterCode;
                Pump(window);

                var textBox = Assert.IsType<TextBox>(Named(window, "PairingCodeBox"));
                var origin = textBox.TranslatePoint(default, window);
                Assert.NotNull(origin);
                var pairingSession = Assert.Single(
                    presenter.Sessions,
                    session => session.IsShown && session.Options.Placeholder == "000000");
                Assert.Equal(new Rect(origin.Value, textBox.Bounds.Size), pairingSession.Bounds);
                Assert.Equal(pairingSession.Bounds, pairingSession.ClipBounds);
                Assert.Empty(pairingSession.Value);
                Assert.False(textBox.IsFocused);
                Assert.True(textBox.Focusable);
                Assert.True(pairingSession.FocusRequested);
                Assert.Equal("numeric", pairingSession.Options.InputMode);
                Assert.Equal("done", pairingSession.Options.EnterKeyHint);
                Assert.True(pairingSession.Options.IsSensitive);
                Assert.Equal(6, pairingSession.Options.MaxLength);
                KeyEventArgs? forwarded = null;
                textBox.AddHandler(
                    InputElement.KeyDownEvent,
                    (_, args) =>
                    {
                        if (args.Key != Key.Escape)
                            return;
                        forwarded = args;
                        args.Handled = true;
                    },
                    RoutingStrategies.Tunnel);
                Assert.True(pairingSession.SimulateKey(
                    Key.Escape,
                    KeyModifiers.Control | KeyModifiers.Shift));
                Assert.NotNull(forwarded);
                Assert.Equal(
                    KeyModifiers.Control | KeyModifiers.Shift,
                    forwarded.KeyModifiers);

                pairingSession.SimulateText("123456");
                Pump(window);
                Assert.Equal("123456", shell.Connect.PairingCode);
                Assert.Equal("123456", pairingSession.Value);

                shell.Connect.Step = ConnectStep.Connecting;
                Pump(window);
                Assert.False(pairingSession.IsShown);

                shell.Connect.Step = ConnectStep.EnterCode;
                Layout(window, shell, 360, 400);
                var scroll = textBox.GetVisualAncestors().OfType<ScrollViewer>().First();
                var beforeScroll = pairingSession.Bounds;
                scroll.Offset = new Vector(
                    0,
                    Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height));
                Pump(window);
                var scrollOrigin = scroll.TranslatePoint(default, window);
                Assert.NotNull(scrollOrigin);
                if (scroll.Offset.Y > 0 && pairingSession.IsShown)
                    Assert.NotEqual(beforeScroll.Y, pairingSession.Bounds.Y);
                if (pairingSession.IsShown)
                {
                    var viewport = new Rect(scrollOrigin.Value, scroll.Bounds.Size);
                    Assert.True(
                        pairingSession.ClipBounds.Top >= viewport.Top
                        && pairingSession.ClipBounds.Bottom <= viewport.Bottom,
                        $"Pairing clip {pairingSession.ClipBounds} escaped onboarding viewport {viewport}.");
                }
            });
        }
        finally
        {
            MobilePlatformServices.ResetTextInputOverlayPresenter(presenter);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BrowserPairingInputStaysFocusedWhenTheKeyboardShrinksItsViewport(bool keyboardOverlaps)
    {
        var presenter = new RecordingNativeTextInputOverlayPresenter();
        MobilePlatformServices.TextInputOverlayPresenter = presenter;
        try
        {
            await RunAsync(async (shell, window) =>
            {
                Layout(window, shell, 412, 892);
                shell.Connect.TargetHostName = Pc;
                shell.Connect.Step = ConnectStep.EnterCode;
                await Task.Delay(320);
                Pump(window);

                var textBox = Assert.IsType<TextBox>(Named(window, "PairingCodeBox"));
                var pairingSession = Assert.Single(presenter.Sessions,
                    session => session.IsShown && session.Options.Placeholder == "000000");
                pairingSession.SimulateText("12", 1);
                pairingSession.FocusAt(1);
                Pump(window);
                var hides = pairingSession.HideCount;
                var focusRequests = pairingSession.FocusRequestCount;

                if (keyboardOverlaps)
                    ((MobileShellView)window.Content!).ApplyPlatformInsets(default, keyboardInset: 480);
                else
                    Layout(window, shell, 412, 412);
                Pump(window);

                Assert.True(pairingSession.IsShown,
                    "Opening the keyboard must scroll the focused pairing field into view, not hide its native input.");
                Assert.Equal(hides, pairingSession.HideCount);
                Assert.Contains("native-input-focused", textBox.Classes);
                Assert.False(textBox.IsFocused);
                Assert.Equal(focusRequests, pairingSession.FocusRequestCount);
                Assert.Equal(1, pairingSession.CaretIndex);
                var scroll = textBox.GetVisualAncestors().OfType<ScrollViewer>().First();
                var viewport = new Rect(scroll.TranslatePoint(default, window)!.Value, scroll.Bounds.Size);
                Assert.True(pairingSession.Bounds.Top >= viewport.Top - 1
                    && pairingSession.Bounds.Bottom <= viewport.Bottom + 1,
                    $"Pairing field {pairingSession.Bounds} must stay inside the keyboard-reduced viewport {viewport}.");
                var submit = Named(window, "PairButton");
                var submitBottom = submit.TranslatePoint(new Point(0, submit.Bounds.Height), window)!.Value.Y;
                Assert.True(submitBottom <= viewport.Bottom + 1,
                    $"The pairing button ends at {submitBottom}, below the keyboard-reduced viewport {viewport}.");
                pairingSession.SimulateText("123456");
                Pump(window);
                Assert.Equal("123456", shell.Connect.PairingCode);
                Assert.True(shell.Connect.CanSubmitCode);

                scroll.Offset = default;
                Pump(window);
                Assert.False(pairingSession.IsShown,
                    "Explicitly scrolling the field offscreen must still hide its native overlay.");
            });
        }
        finally
        {
            MobilePlatformServices.ResetTextInputOverlayPresenter(presenter);
        }
    }

    [Theory]
    [InlineData(412)]
    [InlineData(1100)]
    public async Task BrowserTextInputOverlaysSynchronizeSearchAndLibraryEditors(double width)
    {
        var presenter = new RecordingNativeTextInputOverlayPresenter();
        MobilePlatformServices.TextInputOverlayPresenter = presenter;
        try
        {
            await RunAsync(async (shell, window) =>
            {
                Pair(shell);
                OpenChat(shell);
                Layout(window, shell, width, 892);
                await Task.Delay(360);
                Pump(window);

                var composerBox = window.GetVisualDescendants()
                    .OfType<TextBox>()
                    .Single(textBox => textBox.Name == "PART_Input");
                var composerSession = Assert.Single(
                    presenter.Sessions,
                    session => session.IsShown
                               && session.Options.Placeholder == composerBox.PlaceholderText);
                Assert.True(NativeTextInputOverlay.GetForwardEnterKey(composerBox));
                Assert.Equal("enter", composerSession.Options.EnterKeyHint);
                Assert.True(composerSession.Options.IsMultiline);
                Assert.NotNull(composerSession.Options.ImagePasteTarget?.Invoke());
                Assert.Single(presenter.Sessions, session => session.Options.ImagePasteTarget is not null);
                var emptyComposerBounds = composerSession.Bounds;
                composerSession.SimulateText("שלום");
                await Task.Delay(340);
                Pump(window);
                Assert.Equal("שלום", shell.Chat.PromptText);
                Assert.Equal("rtl", composerSession.Options.Direction);
                var draftComposerBounds = composerSession.Bounds;
                Assert.True(draftComposerBounds.Width > emptyComposerBounds.Width);
                Assert.True(draftComposerBounds.Y < emptyComposerBounds.Y);

                composerSession.FocusAt(5);
                await Task.Delay(340);
                Pump(window);
                var focusedComposerBounds = composerSession.Bounds;
                Assert.Equal(draftComposerBounds, focusedComposerBounds);
                var nativeFocusCount = composerSession.FocusRequestCount;
                composerSession.SimulateText("Hello from browser", 5);
                Pump(window);
                Assert.Equal("Hello from browser", shell.Chat.PromptText);
                Assert.Equal("Hello from browser", composerBox.Text);
                Assert.Equal("ltr", composerSession.Options.Direction);
                Assert.Equal(focusedComposerBounds, composerSession.Bounds);
                Assert.Equal(5, composerBox.CaretIndex);
                Assert.Equal(nativeFocusCount, composerSession.FocusRequestCount);
                composerBox.CaretIndex = 12;
                Pump(window);
                Assert.Equal(12, composerSession.CaretIndex);
                Assert.Equal(nativeFocusCount + 1, composerSession.FocusRequestCount);

                shell.ShowPageCommand.Execute("Search");
                Pump(window);

                var searchBox = Assert.IsType<TextBox>(Named(window, "SearchField"));
                var searchSession = Assert.Single(
                    presenter.Sessions,
                    session => session.IsShown && session.Options.Placeholder == "Search chats");
                Assert.True(searchBox.Focusable);
                Assert.True(searchSession.FocusRequested);
                Assert.Equal("search", searchSession.Options.InputMode);
                // The native editor spans the whole capsule, so its text must clear the magnifier and
                // start where Avalonia's own text does (the 1dp glass border is the only difference).
                var searchText = searchBox.GetVisualDescendants().OfType<TextPresenter>().Single();
                var searchTextLeft = searchText.TranslatePoint(default, searchBox)!.Value.X;
                Assert.True(searchTextLeft > searchBox.Padding.Left + 20,
                    "the search capsule must lead with its magnifier");
                Assert.InRange(searchSession.Options.Padding.Left, searchTextLeft - 1.5, searchTextLeft + 0.5);
                Assert.Equal(searchBox.Padding.Top, searchSession.Options.Padding.Top);
                Assert.Equal(searchBox.Padding.Right, searchSession.Options.Padding.Right);
                Assert.Equal(searchBox.Padding.Bottom, searchSession.Options.Padding.Bottom);
                Assert.Equal(searchBox.FontSize, searchSession.Options.FontSize);
                Assert.Equal((int)searchBox.FontWeight, searchSession.Options.FontWeight);
                Assert.Equal(searchBox.TextAlignment.ToString().ToLowerInvariant(),
                    searchSession.Options.TextAlignment);
                searchSession.SimulateText("needle");
                Pump(window);
                Assert.Equal("needle", shell.SearchChatList.SearchText);
                Assert.Equal("needle", searchBox.Text);

                shell.Page = MobilePage.Library;
                Pump(window);

                var librarySearch = Assert.Single(
                    presenter.Sessions,
                    session => session.IsShown && session.Options.Placeholder == shell.Library.SearchPlaceholder);
                Assert.Equal($"Search {shell.Library.SectionTitle.ToLowerInvariant()}", shell.Library.SearchPlaceholder);
                // Its native text also clears the capsule's magnifier.
                Assert.True(librarySearch.Options.Padding.Left > 30);
                librarySearch.SimulateText("agent");
                Pump(window);
                Assert.Equal("agent", shell.Library.SearchText);

                shell.Library.IsRowActionsOpen = true;
                Pump(window);
                Assert.False(
                    librarySearch.IsShown,
                    "A modal sheet must suspend browser inputs behind its scrim.");
                shell.Library.IsRowActionsOpen = false;
                Pump(window);
                Assert.False(librarySearch.IsShown,
                    "The browser input must stay behind the closing sheet.");
                await Task.Delay(StrataBottomSheet.CloseDuration + TimeSpan.FromMilliseconds(60));
                Pump(window);
                Assert.True(librarySearch.IsShown);

                shell.Library.IsEditing = true;
                Pump(window);

                var nameSession = Assert.Single(
                    presenter.Sessions,
                    session => session.IsShown && session.Options.Placeholder == "Name");
                var bodySession = Assert.Single(
                    presenter.Sessions,
                    session => session.IsShown
                               && session.Options.IsMultiline
                               && session.Options.Placeholder.Length == 0);
                var nameBox = Assert.IsType<TextBox>(Named(window, "EditNameBox"));
                Assert.True(nameBox.Focus());
                Pump(window);
                Assert.True(nameSession.FocusRequested);
                Assert.False(bodySession.SimulateKey(Key.Enter, KeyModifiers.Shift));
                Assert.False(bodySession.SimulateKey(Key.Enter));
                nameBox.AcceptsReturn = true;
                NativeTextInputOverlay.SetForwardEnterKey(nameBox, true);
                KeyEventArgs? editorEnter = null;
                nameBox.AddHandler(
                    InputElement.KeyDownEvent,
                    (_, args) =>
                    {
                        if (args.Key != Key.Enter)
                            return;
                        editorEnter = args;
                        args.Handled = true;
                    },
                    RoutingStrategies.Tunnel);
                Assert.True(nameSession.SimulateKey(Key.Enter));
                Assert.NotNull(editorEnter);
                Assert.False(nameSession.SimulateKey(Key.Enter, KeyModifiers.Shift));
                nameSession.SimulateText("Browser skill");
                bodySession.SimulateText("Line one\nLine two");
                Pump(window);

                Assert.Equal("Browser skill", shell.Library.EditName);
                Assert.Equal("Line one\nLine two", shell.Library.EditBody);
                Assert.Equal("Browser skill", Named(window, "EditNameBox").GetValue(TextBox.TextProperty));
                Assert.Equal("Line one\nLine two", Named(window, "EditBodyBox").GetValue(TextBox.TextProperty));

                var chatId = Guid.NewGuid();
                shell.Page = MobilePage.Chat;
                shell.Chat.Reset(chatId, "Question");
                shell.Chat.ApplyTranscript(new RemoteTranscript
                {
                    ChatId = chatId,
                    Revision = 1,
                    Turns =
                    [
                        new RemoteTranscriptTurn
                        {
                            Id = "question-turn",
                            Items =
                            [
                                new RemoteTranscriptItem
                                {
                                    Id = "question",
                                    Kind = RemoteProtocol.ItemKinds.Question,
                                    Question = new RemoteQuestion
                                    {
                                        QuestionId = "question",
                                        Text = "Type an answer",
                                        Options = ["A", "B"],
                                        AllowFreeText = true
                                    }
                                }
                            ]
                        }
                    ]
                });
                Pump(window);

                var questionSession = Assert.Single(
                    presenter.Sessions,
                    session => session.IsShown
                               && session.Options.Placeholder == "Type your answer...");
                questionSession.SimulateText("Custom answer");
                Pump(window);
                Assert.Equal(
                    "Custom answer",
                    Assert.IsType<TextBox>(Named(window, "PART_FreeTextBox")).Text);

                shell.Page = MobilePage.Library;
                shell.Library.IsEditing = true;
                shell.Library.EditBody = string.Join("\n", Enumerable.Repeat("A long line of project instructions.", 24));
                Layout(window, shell, 412, 460);
                var editorScroll = Named(window, "EditNameBox")
                    .GetVisualAncestors()
                    .OfType<ScrollViewer>()
                    .First();
                editorScroll.Offset = new Vector(
                    0,
                    Math.Max(0, editorScroll.Extent.Height - editorScroll.Viewport.Height));
                Pump(window);

                Assert.False(
                    nameSession.IsShown,
                    "A scrolled-off TextBox must not leave a fixed browser input over the page. "
                    + $"Scroll {editorScroll.Offset} of {editorScroll.Extent} in {editorScroll.Viewport}; "
                    + $"session {nameSession.Bounds} clip {nameSession.ClipBounds}.");
                Assert.All(
                    presenter.Sessions.Where(session => session.IsShown),
                    session =>
                    {
                        Assert.InRange(session.ClipBounds.Left, 0, window.ClientSize.Width);
                        Assert.InRange(session.ClipBounds.Top, 0, window.ClientSize.Height);
                        Assert.InRange(session.ClipBounds.Right, 0, window.ClientSize.Width);
                        Assert.InRange(session.ClipBounds.Bottom, 0, window.ClientSize.Height);
                    });
            });
        }
        finally
        {
            MobilePlatformServices.ResetTextInputOverlayPresenter(presenter);
        }
    }

    [Fact]
    public async Task BrowserEditorKeepsProgrammaticFocusOffTheCanvasAndItsHiddenInput()
    {
        var presenter = new RecordingNativeTextInputOverlayPresenter();
        MobilePlatformServices.TextInputOverlayPresenter = presenter;
        try
        {
            await Run((shell, window) =>
            {
                Pair(shell);
                OpenChat(shell);
                Pump(window);
                var editor = Assert.IsType<TextBox>(Named(window, "PART_Input"));
                var native = Assert.Single(presenter.Sessions,
                    session => session.IsShown && session.Options.Placeholder == editor.PlaceholderText);

                // Avalonia's browser root focuses the canvas on any unhandled GotFocus.
                window.GotFocus += (_, e) =>
                {
                    if (e.Source == editor)
                        native.Blur();
                };
                Assert.True(editor.Focus());
                Pump(window);
                Assert.True(native.FocusRequested);
                Assert.False(InputMethod.GetIsInputMethodEnabled(editor));
                native.SimulateText("Reply", 2);
                Pump(window);
                Assert.Equal("Reply", shell.Chat.PromptText);
                Assert.Equal(2, editor.CaretIndex);

                NativeTextInputOverlay.SetIsEnabled(editor, false);
                Assert.True(InputMethod.GetIsInputMethodEnabled(editor));
            });
        }
        finally
        {
            MobilePlatformServices.ResetTextInputOverlayPresenter(presenter);
        }
    }

    [Fact]
    public async Task BrowserBlurUpdatesTheCaretWithoutTakingFocusBack()
    {
        var presenter = new RecordingNativeTextInputOverlayPresenter();
        MobilePlatformServices.TextInputOverlayPresenter = presenter;
        try
        {
            await Run((_, window) =>
            {
                var editor = new TextBox { Classes = { "mobile" }, AcceptsReturn = true, Text = "First line\nSecond line" };
                window.Content = editor;
                Pump(window);
                Assert.True(editor.Focus());
                Pump(window);
                Assert.True(editor.IsFocused);
                var native = Assert.Single(presenter.Sessions, session => session.IsShown);
                native.FocusAt(3);
                Assert.NotEqual(native.CaretIndex, editor.CaretIndex);
                var focusCount = native.FocusRequestCount;

                native.Blur();
                Pump(window);

                Assert.Equal(3, editor.CaretIndex);
                Assert.Equal(focusCount, native.FocusRequestCount);
                Assert.False(native.FocusRequested);
            });
        }
        finally
        {
            MobilePlatformServices.ResetTextInputOverlayPresenter(presenter);
        }
    }

    [Fact]
    public async Task AskLumiHidesTheBrowserEditorUnderTheCardAndReturnsTheMainDraft()
    {
        var presenter = new RecordingNativeTextInputOverlayPresenter();
        MobilePlatformServices.TextInputOverlayPresenter = presenter;
        try
        {
            await RunAsync(async (shell, window) =>
            {
                await using var server = new FakeLumiDesktop();
                server.Capabilities.Add(RemoteProtocol.Capabilities.SideQuestionsV1);
                server.Start();
                await shell.Client.HelloAsync(server.BaseUrl, CancellationToken.None);
                Pair(shell);
                shell.IsConnected = true;
                OpenChat(shell);
                Layout(window, shell, 412, 892);
                const string draft = "First line\nSecond line\nThird line\nFourth line";
                shell.Chat.PromptText = draft;
                await WaitUntilAsync(() => presenter.Sessions.Any(s => s.IsShown && s.Value == draft));
                var main = Assert.Single(presenter.Sessions, s => s.IsShown && s.Value == draft);

                shell.Chat.OpenSideChatCommand.Execute(null);
                Pump(window);
                var host = Assert.IsType<SideChatHost>(Named(window, "SideChatHost"));
                var side = Assert.IsType<Lumi.ViewModels.SideChatSession>(host.Content);
                Assert.False(main.IsShown);
                var editor = Assert.Single(presenter.Sessions, s => s.IsShown && s.Options.Placeholder == side.Placeholder);
                editor.SimulateText("A side question");
                Assert.Equal("A side question", side.Draft);
                Assert.Equal(draft, shell.Chat.PromptText);

                Assert.True(host.TryMinimize());
                await WaitUntilAsync(() => main.IsShown && !editor.IsShown);
                Assert.Equal(draft, main.Value);
            });
        }
        finally
        {
            MobilePlatformServices.ResetTextInputOverlayPresenter(presenter);
        }
    }

    [Fact]
    public async Task BrowserUpdateDisablesNativeInputsUntilActivationFails()
    {
        var presenter = new RecordingNativeTextInputOverlayPresenter();
        var previousHost = MobilePlatformServices.HostEnvironment;
        MobilePlatformServices.TextInputOverlayPresenter = presenter;
        MobilePlatformServices.HostEnvironment = new UpdateableWebHost();
        try
        {
            await RunAsync(async (shell, window) =>
            {
                Pair(shell);
                OpenChat(shell);
                Layout(window, shell, 412, 892);
                shell.Chat.PromptText = "Keep this draft if the update fails";
                await Task.Delay(360);
                Pump(window);
                var composerBox = Assert.IsType<TextBox>(Named(window, "PART_Input"));
                var composer = Assert.Single(presenter.Sessions,
                    session => session.IsShown && session.Options.Placeholder == composerBox.PlaceholderText);
                Assert.True(composer.Options.IsEnabled);
                shell.WebAppUpdateState = WebAppUpdateState.Ready;
                shell.ApplyWebAppUpdateCommand.Execute(null);
                Assert.True(shell.IsWebAppUpdateConfirmationOpen);

                shell.ConfirmWebAppUpdateCommand.Execute(null);

                Assert.True(shell.IsWebAppUpdateRequested);
                Assert.True(composerBox.IsEnabled);
                Assert.False(composerBox.IsEffectivelyEnabled);
                Assert.False(composer.Options.IsEnabled);
                shell.WebAppUpdateState = WebAppUpdateState.Applying;
                shell.WebAppUpdateState = WebAppUpdateState.Failed;
                Assert.True(composer.Options.IsEnabled);
                Assert.Equal("Keep this draft if the update fails", shell.Chat.PromptText);
            });
        }
        finally
        {
            MobilePlatformServices.HostEnvironment = previousHost;
            MobilePlatformServices.ResetTextInputOverlayPresenter(presenter);
        }
    }

    [Fact]
    public async Task BrowserTextInputOverlayOnlyCallsTheBrowserWhenTheInputChanges()
    {
        var presenter = new RecordingNativeTextInputOverlayPresenter();
        MobilePlatformServices.TextInputOverlayPresenter = presenter;
        try
        {
            await RunAsync(async (shell, window) =>
            {
                Pair(shell);
                OpenChat(shell);
                Layout(window, shell, 412, 892);
                await Task.Delay(360);
                Pump(window);

                var composerBox = window.GetVisualDescendants()
                    .OfType<TextBox>()
                    .Single(textBox => textBox.Name == "PART_Input");
                var composer = Assert.Single(
                    presenter.Sessions,
                    session => session.IsShown
                               && session.Options.Placeholder == composerBox.PlaceholderText);
                composer.FocusAt(0);
                composer.SimulateText("Hello");
                await Task.Delay(400);
                Pump(window);

                // Every layout pass in the app reaches the overlay; unchanged inputs must stay silent.
                var shows = composer.ShowCount;
                var hides = presenter.Sessions.Sum(session => session.HideCount);
                for (var pass = 0; pass < 5; pass++)
                    Pump(window);
                Assert.Equal(shows, composer.ShowCount);
                Assert.Equal(hides, presenter.Sessions.Sum(session => session.HideCount));

                // Text typed in the browser is already displayed there.
                composer.SimulateText("Hello there");
                Pump(window);
                Assert.Equal("Hello there", composerBox.Text);
                Assert.Equal(shows, composer.ShowCount);

                // A change made by Lumi still reaches the browser.
                shell.Chat.PromptText = "Replaced by Lumi";
                Pump(window);
                Assert.True(composer.ShowCount > shows);
                Assert.Equal("Replaced by Lumi", composer.Value);
            });
        }
        finally
        {
            MobilePlatformServices.ResetTextInputOverlayPresenter(presenter);
        }
    }

    [Fact]
    public async Task PairingSwapsConnectFlowForTheShell()
    {
        await Run((shell, window) =>
        {
            Layout(window, shell, 412, 892);
            Assert.True(Named(window, "ConnectHost").IsVisible);

            Pair(shell);
            Pump(window);

            Assert.False(Named(window, "ConnectHost").IsVisible);
            Assert.True(Named(window, "ShellRoot").IsVisible);
        });
    }

    /// <summary>The hamburger opens a scrimmed overlay drawer, and the scrim dismisses it.</summary>
    [Fact]
    public async Task CompactWidth_HamburgerOpensAnOverlayDrawerThatTheScrimDismisses()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            Layout(window, shell, 412, 892);

            Assert.True(shell.ShowMenuButton);
            Assert.False(DrawerOpen(window));

            shell.ToggleDrawerCommand.Execute(null);
            Pump(window);

            Assert.True(DrawerOpen(window));
            Assert.True(DrawerOpen(window));

            // The chat stays mounted underneath — the drawer covers it, never replaces it.
            Assert.True(Named(window, "ChatSurface").IsVisible);

            shell.CloseDrawerCommand.Execute(null);
            Pump(window);

            Assert.False(DrawerOpen(window));
            Assert.False(DrawerOpen(window));
        });
    }

    /// <summary>
    /// At expanded widths the drawer docks beside the chat — and is still collapsible, because even
    /// on a tablet the sidebar costs the conversation a third of its width.
    /// </summary>
    [Fact]
    public async Task ExpandedWidth_DocksTheDrawerAndLetsTheUserCollapseIt()
    {
        await RunAsync(async (shell, window) =>
        {
            Pair(shell);
            Layout(window, shell, 1112, 834);

            Assert.True(shell.IsDrawerDocked);
            Assert.True(shell.ShowMenuButton);
            Assert.True(DrawerOpen(window));
            Assert.False(Drawer(window).IsModal);

            var narrow = Named(window, "ChatSurface").Bounds.Width;

            // Collapsing hands the sidebar's width to the conversation, without floating a second
            // copy of the drawer over the top.
            shell.ToggleDrawerCommand.Execute(null);
            Pump(window);

            Assert.True(shell.IsSidebarCollapsed);
            // Pump can advance a frame; verify the live edge instead of assuming motion has not begun.
            var expectedWidth = window.ClientSize.Width - Drawer(window).PanelWidth * Drawer(window).Progress;
            Assert.InRange(Math.Abs(expectedWidth - Named(window, "ChatSurface").Bounds.Width), 0, 1);
            await Task.Delay(55);
            Pump(window);
            Assert.InRange(Drawer(window).Progress, 0.001, 0.999);
            Assert.True(Named(window, "ChatSurface").Bounds.Width > narrow);
            await Task.Delay(300);
            Pump(window);
            Assert.Equal(0, Drawer(window).Progress);
            Assert.False(DrawerOpen(window));
            Assert.True(Named(window, "ChatSurface").Bounds.Width > narrow);

            shell.ToggleDrawerCommand.Execute(null);
            Pump(window);
            await Task.Delay(300);
            Pump(window);

            Assert.True(DrawerOpen(window));
            Assert.Equal(1, Drawer(window).Progress);
        });
    }

    [Fact]
    public async Task RotatingBackToCompact_UndocksTheListAndKeepsTheOpenChatInView()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 1112, 834);
            Assert.True(DrawerOpen(window));

            Layout(window, shell, 412, 892);

            Assert.False(shell.IsDrawerDocked);
            Assert.False(DrawerOpen(window));
            Assert.Equal(0, Drawer(window).Progress);
            Assert.True(shell.ShowMenuButton);
            Assert.True(shell.ShowBackToChats);
            Assert.True(shell.CanGoBack, "back from the chat returns to the chat list");
        });
    }

    /// <summary>With nothing open, one pane lands where the app starts: the chat list.</summary>
    [Fact]
    public async Task FoldingWithNothingOpen_LandsOnTheChatList()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            Layout(window, shell, 1112, 834);
            Assert.True(shell.IsDrawerDocked);

            Layout(window, shell, 412, 892);

            Assert.False(shell.IsDrawerDocked);
            Assert.True(shell.IsDrawerOpen);
            Assert.False(shell.CanGoBack, "the list is home, so back leaves the app");
        });
    }

    /// <summary>
    /// A drawer that stays open after you pick something from it hides the very thing you asked
    /// for, so every drawer action must dismiss it.
    /// </summary>
    [Fact]
    public async Task PickingFromTheDrawer_ClosesItAndShowsThePage()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            Layout(window, shell, 412, 892);

            shell.ToggleDrawerCommand.Execute(null);
            Pump(window);
            Assert.True(DrawerOpen(window));

            shell.ShowPageCommand.Execute("Library");
            Pump(window);

            Assert.False(DrawerOpen(window));
            Assert.True(Named(window, "LibraryHost").IsVisible);
        });
    }

    /// <summary>
    /// Search takes the whole screen, so the keyboard is not competing with a list behind it.
    /// </summary>
    [Fact]
    public async Task SearchOpensFullScreenAndBackReturnsToTheChat()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            Layout(window, shell, 412, 892);
            shell.ChatList.Apply(
            [
                new RemoteChatGroup
                {
                    Label = "Today",
                    Chats =
                    [
                        new RemoteChat
                        {
                            Id = Guid.NewGuid(),
                            Title = "Cached drawer chat"
                        }
                    ]
                }
            ]);

            shell.ToggleDrawerCommand.Execute(null);
            shell.OpenSearchCommand.Execute(null);
            Pump(window);

            Assert.True(shell.IsSearchPage);
            Assert.False(DrawerOpen(window));
            Assert.Equal(1, shell.SearchChatList.VisibleChatCount);

            var search = Named(window, "SearchPage");
            Assert.True(search.IsVisible);
            Assert.True(search.Bounds.Width > 400, "search must own the full width");
            Assert.True(
                Named(window, "SearchField").IsFocused,
                "the search field must own focus so Android opens the keyboard without a second tap");
            Assert.NotSame(shell.ChatList, shell.SearchChatList);
            var searchField = Assert.IsType<TextBox>(Named(window, "SearchField"));
            searchField.Text = "needle";
            Pump(window);
            Assert.Equal("needle", shell.SearchChatList.SearchText);
            Assert.Equal("", shell.ChatList.SearchText);
            var focusAccent = Named(window, "SearchField")
                .GetVisualDescendants()
                .OfType<Border>()
                .Single(border => border.Name == "FocusAccentBar");
            Assert.False(
                focusAccent.IsVisible,
                "a capsule search field must not render Strata's rectangular bottom accent line");

            shell.GoBackCommand.Execute(null);
            Pump(window);
            Assert.True(shell.IsChatPage);
        });
    }

    [Fact]
    public async Task LibrarySectionSelection_IsOneRowOnARoundedCard()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            Layout(window, shell, 412, 892);
            shell.Page = MobilePage.Library;
            Pump(window);

            var picker = Assert.IsType<ListBox>(Named(window, "SectionPicker"));
            var selected = picker.GetVisualDescendants()
                .OfType<ListBoxItem>()
                .Single(item => item.IsSelected);
            var outer = selected.GetVisualDescendants()
                .OfType<Border>()
                .Single(border => border.Name == "LayoutRoot");
            var content = selected.GetVisualDescendants()
                .OfType<ContentPresenter>()
                .Single(presenter => presenter.Name == "PART_ContentPresenter");
            var pipe = selected.GetVisualDescendants()
                .OfType<Border>()
                .Single(border => border.Name == "PART_SelectedPipe");

            // The sections are rows on one rounded card that clips them, as on the desktop's Customize.
            var card = picker.GetVisualAncestors().OfType<Border>().First(border => border.CornerRadius != default);
            Assert.Equal(new CornerRadius(14), card.CornerRadius);
            Assert.True(card.ClipToBounds);
            Assert.Equal(default, outer.CornerRadius);
            Assert.Equal(default, content.CornerRadius);
            Assert.True(
                content.Background is null
                || content.Background is ISolidColorBrush { Color.A: 0 },
                "the inner presenter must not paint a second selection rectangle");
            Assert.False(pipe.IsVisible);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpeningAProjectChat_DoesNotChangeTheProjectFilter(bool openViaLink)
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            Layout(window, shell, 412, 892);
            var chatId = Guid.NewGuid();
            var projectId = Guid.NewGuid();
            shell.ChatList.Apply(
            [
                new RemoteChatGroup
                {
                    Label = "Today",
                    Chats =
                    [
                        new RemoteChat
                        {
                            Id = chatId,
                            Title = "Apollo chat",
                            ProjectId = projectId,
                            ProjectName = "Apollo",
                            LastModelUsed = "claude-opus-5"
                        }
                    ]
                }
            ]);

            if (openViaLink)
                new MobileChatLinkHandler(shell).Open(new LumiChatLink(chatId).ToString(), new StrataMarkdown());
            else
                shell.ChatList.OpenChatCommand.Execute(
                    shell.ChatList.Groups.SelectMany(group => group.Chats).Single());
            shell.Chat.ApplyStatus(new RemoteChatStatus
            {
                ChatId = chatId,
                ProjectId = projectId,
                ProjectName = "Apollo",
                Model = "claude-opus-5"
            });

            Assert.Equal(chatId, shell.Chat.ChatId);
            Assert.Null(shell.ActiveProjectId);
            Assert.Null(shell.ChatList.ProjectFilterId);
            Assert.Equal("claude-opus-5", shell.Chat.Model);
        });
    }

    [Fact]
    public async Task SwitchingChats_SeedsAndNeverClearsTheirPersistedModel()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            Layout(window, shell, 412, 892);
            var opus = Guid.NewGuid();
            var gpt = Guid.NewGuid();
            shell.ChatList.Apply(
            [
                new RemoteChatGroup
                {
                    Label = "Today",
                    Chats =
                    [
                        new RemoteChat { Id = opus, Title = "Opus", LastModelUsed = "claude-opus-5" },
                        new RemoteChat { Id = gpt, Title = "GPT", LastModelUsed = "gpt-5.6-sol" }
                    ]
                }
            ]);

            shell.ChatList.OpenChatCommand.Execute(
                shell.ChatList.Groups.SelectMany(group => group.Chats).Single(chat => chat.Id == opus));
            Assert.Equal("claude-opus-5", shell.Chat.Model);

            // An inactive/racing transcript used to carry Model=null and erase the seeded value.
            shell.Chat.ApplyStatus(new RemoteChatStatus { ChatId = opus, Model = null });
            Assert.Equal("claude-opus-5", shell.Chat.Model);

            shell.ChatList.OpenChatCommand.Execute(
                shell.ChatList.Groups.SelectMany(group => group.Chats).Single(chat => chat.Id == gpt));
            Assert.Equal("gpt-5.6-sol", shell.Chat.Model);
        });
    }

    /// <summary>
    /// The chat list is home: back from another place lands on it, back from a chat returns to
    /// it, and back from the list itself leaves the app.
    /// </summary>
    [Fact]
    public async Task SystemBackReturnsToThePreviousScreenThenTheChatListThenStops()
    {
        await RunAsync(async (shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);

            shell.ShowPageCommand.Execute("Settings");
            await Task.Delay(80);
            Pump(window);
            Assert.True(Named(window, "SettingsPage").IsVisible);

            Assert.True(shell.CanGoBack);
            var back = new RoutedEventArgs(TopLevel.BackRequestedEvent);
            window.RaiseEvent(back);
            await Task.Delay(260);
            Pump(window);
            Assert.True(shell.IsChatPage);
            Assert.True(back.Handled);
            Assert.False(DrawerOpen(window));
            Assert.True(shell.CanGoBack);

            back = new RoutedEventArgs(TopLevel.BackRequestedEvent);
            window.RaiseEvent(back);
            Pump(window);
            Assert.True(DrawerOpen(window));

            // Nothing left of ours: the system back must fall through and leave the app.
            Assert.False(shell.CanGoBack);
            back = new RoutedEventArgs(TopLevel.BackRequestedEvent);
            window.RaiseEvent(back);
            Assert.False(back.Handled);
        });
    }

    [Fact]
    public async Task FoldableOnboardingKeepsThePhysicalHingeClear()
    {
        await Run((shell, window) =>
        {
            Layout(window, shell, 884, 908, FoldPosture.BookVerticalHinge, 24, 430);

            Assert.False(shell.IsPaired);
            Assert.Equal(430, Named(window, "ConnectHingeLead").Bounds.Width, 1);
            Assert.Equal(24, Named(window, "ConnectHingeGap").Bounds.Width, 1);
            Assert.Equal(454, Named(window, "ConnectHost").Bounds.X, 1);
            Assert.Equal(430, Named(window, "ConnectHost").Bounds.Width, 1);

            Layout(window, shell, 884, 908, FoldPosture.TabletopHorizontalHinge, 24, 454);

            Assert.Equal(454, Named(window, "ConnectLayout").Bounds.Height, 1);
            Assert.Equal(0, Named(window, "ConnectHingeLead").Bounds.Width, 1);
            Assert.Equal(884, Named(window, "ConnectHost").Bounds.Width, 1);
        });
    }

    [Fact]
    public async Task UnfoldedFoldable_DocksTheDrawerAndKeepsTheHingeClear()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 884, 908, FoldPosture.BookVerticalHinge, 24, 430);

            Assert.True(shell.IsDrawerDocked);
            Assert.True(shell.HasHingeGap);
            Assert.Equal(24, shell.HingeGapWidth, 1);

            // The drawer must end exactly at the crease. Docking it at the default 320 would leave
            // the conversation starting mid-drawer and running underneath the physical fold.
            var drawer = Named(window, "DrawerPane");
            Assert.True(drawer.IsVisible);
            Assert.Equal(430, drawer.Bounds.Width, 1);
        });
    }

    /// <summary>
    /// The ambient field has to travel vertically with the work, exactly like the desktop: resting
    /// low at the composer, rising into the conversation when a turn starts, and settling back down
    /// when it lands. A field pinned at one height — which is what the first version did, swapping
    /// between two fixed points only on <c>HasChat</c> — reads as a static gradient, not a presence.
    /// </summary>
    [Fact]
    public async Task Presence_RisesWhileLumiWorksAndSettlesBackDownWhenItFinishes()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);

            var presence = Assert.IsType<StrataPresence>(Named(window, "Presence"));
            Assert.False(presence.AnimateWhileWorking);

            var resting = presence.FocusPoint.Y;
            Assert.True(resting > 0.6, $"idle field sat at {resting:F2}, expected it low near the composer");

            shell.Chat.ApplyStatus(new RemoteChatStatus { ChatId = shell.Chat.ChatId, IsBusy = true });
            Pump(window);

            var working = presence.FocusPoint.Y;
            Assert.True(working < resting - 0.1,
                $"field moved from {resting:F2} to {working:F2} — it must visibly rise into the conversation");

            shell.Chat.ApplyTranscript(new RemoteTranscript
            {
                ChatId = shell.Chat.ChatId,
                Revision = 1,
                IsLatestWindow = true,
                Turns =
                [
                    new RemoteTranscriptTurn
                    {
                        Id = "completed",
                        Items =
                        [
                            new RemoteTranscriptItem
                            {
                                Id = "assistant",
                                Kind = RemoteProtocol.ItemKinds.Assistant,
                                Text = "Done"
                            }
                        ]
                    }
                ],
                Status = new RemoteChatStatus
                {
                    ChatId = shell.Chat.ChatId,
                    IsBusy = false
                }
            });
            Pump(window);

            Assert.True(presence.FocusPoint.Y > working + 0.1,
                $"field stayed at {presence.FocusPoint.Y:F2} after the turn — it must pour back down to the composer");
        });
    }

    /// <summary>
    /// An empty chat used to be a greeting on a blank screen, which tells a new user nothing about
    /// what Lumi can do and leaves the expensive part on a phone — typing — entirely to them.
    ///
    /// <para>The trigger is an EMPTY CONVERSATION rather than a missing one. "New chat" creates the
    /// chat on the desktop immediately, so keying off <c>HasChat</c> meant the panel vanished the
    /// instant you started a chat and you were left staring at nothing.</para>
    /// </summary>
    [Fact]
    public async Task NewChat_OffersStartersUntilThereIsAChat()
    {
        await RunAsync(async (shell, window) =>
        {
            Pair(shell);
            Layout(window, shell, 412, 892);

            var starters = Named(window, "WelcomeStarters");
            Assert.True(starters.IsVisible);

            var buttons = starters.GetVisualDescendants().OfType<Button>().ToList();
            Assert.Equal(shell.Chat.Starters.Count, buttons.Count);
            Assert.NotEmpty(buttons);

            // Tapping one has to load the composer, not send blind.
            buttons[0].Command!.Execute(buttons[0].CommandParameter);
            Assert.Equal(shell.Chat.Starters[0].EffectivePrompt, shell.Chat.PromptText);

            // A chat that exists isn't a new one, even before its first message: the starters leave, as on the desktop.
            OpenChat(shell);
            Pump(window);
            Assert.True(shell.Chat.IsEmpty);
            // On its way out it no longer takes a tap meant for the conversation.
            Assert.False(Named(window, "WelcomeSideInset").IsHitTestVisible);
            await WaitUntilAsync(() => !Named(window, "NoChatPlaceholder").IsEffectivelyVisible);
        });
    }

    [Theory]
    [InlineData("the chat list covers it")]
    [InlineData("another page covers it")]
    [InlineData("motion is off")]
    public async Task NewChatIsSimplyGoneWhereNobodySeesItLeave(string reason)
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            Layout(window, shell, 412, 892);
            switch (reason)
            {
                case "the chat list covers it": shell.IsDrawerOpen = true; break;
                case "another page covers it": shell.SelectPlace(MobilePlace.Settings); break;
                default: UIMotion.SetIsOff(window, true); break;
            }
            Pump(window);
            Assert.True(Named(window, "WelcomeSideInset").IsVisible);

            OpenChat(shell);
            Assert.False(Named(window, "WelcomeSideInset").IsVisible);
        });
    }


    /// <summary>
    /// Every change of layout announces the new chat again. Its entrance used to replay each time, so it flickered
    /// all the way through resizing a window.
    /// </summary>
    [Fact]
    public Task ResizingTheWindowDoesNotReplayTheNewChatsEntrance() => RunAsync(async (shell, window) =>
    {
        Pair(shell);
        Layout(window, shell, 412, 892);
        var hero = Named(window, "WelcomeHero");
        await WaitUntilAsync(() => hero.Opacity == 1);

        for (var width = 420; width <= 460; width += 10)
        {
            Layout(window, shell, width, 892);
            Assert.Equal(1, hero.Opacity);
        }
    });

    /// <summary>A phone given another computer: its chats rise in when they come, and only then.</summary>
    [Fact]
    public Task AnotherComputersChatsRiseInOnceTheyAreThere() => RunAsync(async (shell, window) =>
    {
        Pair(shell);
        shell.ChatList.Apply([new RemoteChatGroup { Label = "Today", Chats = [new() { Id = Guid.NewGuid(), Title = "On this one" }] }]);
        Layout(window, shell, 412, 892);
        shell.IsDrawerOpen = true;
        var history = Named(window, "DrawerHistory");
        await WaitUntilAsync(() => history.Opacity == 1);

        await using var other = new MobileShellViewModel(
            store: new MobileSettingsStore(Path.Combine(TestProfile.Root, Guid.NewGuid().ToString("N"))), post: action => action());
        Pair(other);
        other.IsDrawerOpen = true;
        ((MobileShellView)window.Content!).DataContext = other;
        Pump(window);
        Assert.Equal(1, history.Opacity);

        RemoteChatGroup[] chats = [new() { Label = "Today", Chats = [new() { Id = Guid.NewGuid(), Title = "On the other" }] }];
        other.ChatList.Apply(chats);
        Assert.Equal(0, history.Opacity);
        await WaitUntilAsync(() => history.Opacity == 1);
        other.ChatList.Apply(chats);
        Assert.Equal(1, history.Opacity);
    });

    /// <summary>What a desktop window waits for before it shows another computer.</summary>
    [Theory]
    [InlineData("its chats came")]
    [InlineData("the chat open on it came")]
    [InlineData("it can't be reached")]
    [InlineData("it takes too long")]
    public Task ComputerIsReadyToShowWhen(string reason) => RunAsync(async (shell, window) =>
    {
        Pair(shell);
        var view = (MobileShellView)window.Content!;
        var ready = view.WaitForChatsAsync(reason == "it takes too long" ? TimeSpan.FromMilliseconds(80) : TimeSpan.FromMinutes(1));
        await Task.Delay(20);
        Assert.False(ready.IsCompleted);
        if (reason == "its chats came")
            shell.ChatList.Apply(new RemoteChatPage());
        else if (reason == "the chat open on it came")
        {
            // Which chat is open there is only known together with its chats.
            var chatId = Guid.NewGuid();
            shell.ChatList.Apply(new RemoteChatPage());
            shell.Chat.Reset(chatId, "Open there", isLoading: true);
            await Task.Delay(60);
            Assert.False(ready.IsCompleted);
            shell.Chat.ApplyTranscript(new RemoteTranscript
            {
                ChatId = chatId,
                Turns = [new() { Id = "turn", Items = [new() { Id = "answer", Kind = RemoteProtocol.ItemKinds.Assistant, Text = "Hello" }] }],
            });
            shell.Chat.IsLoading = false;
            Pump(window);
        }
        else if (reason == "it can't be reached")
            shell.IsConnectionOffline = true;
        await ready.WaitAsync(TimeSpan.FromSeconds(10));
    });

    [Fact]
    public Task ThePhonesOwnSettingTurnsMotionOffAndBackOn() => Run((_, window) =>
    {
        var view = (MobileShellView)window.Content!;
        var reduced = MobilePlatformServices.IsMotionReduced;
        try
        {
            MobilePlatformServices.IsMotionReduced = () => true;
            Assert.True(UIMotion.GetIsOff(new MobileShellView()));
            // It can change while the app is in the background.
            Assert.False(UIMotion.GetIsOff(view));
            view.NotifyApplicationActivated();
            Assert.True(UIMotion.GetIsOff(view));

            // Without it, a desktop window's own setting still reaches the view.
            MobilePlatformServices.IsMotionReduced = () => false;
            view.NotifyApplicationActivated();
            Assert.False(UIMotion.GetIsOff(view));
            UIMotion.SetIsOff(window, true);
            Assert.True(UIMotion.GetIsOff(view));
        }
        finally
        {
            MobilePlatformServices.IsMotionReduced = reduced;
        }
    });

    /// <summary>
    /// Live progress belongs at the end of the transcript. A status strip docked to the composer
    /// steals height from the one control the user came for and duplicates the conversation.
    /// </summary>
    [Fact]
    public async Task Composer_CarriesNoProgressOrSuggestionFurniture()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);

            shell.Chat.ApplyStatus(new RemoteChatStatus
            {
                ChatId = shell.Chat.ChatId,
                IsBusy = true,
                StatusText = "Running powershell"
            });
            Pump(window);

            var composer = window.GetVisualDescendants().OfType<StrataChatComposer>().Single();
            Assert.Null(composer.StatusContent);
            Assert.Equal("", composer.SuggestionA);

            // Nothing in the composer may claim vertical space to report progress or offer prompts:
            // on a phone that height comes straight out of the user's view of their own draft.
            Assert.DoesNotContain(composer.GetVisualDescendants().OfType<StrataTypingIndicator>(),
                i => i.IsVisible);
            Assert.DoesNotContain(
                composer.GetVisualDescendants().OfType<Button>(),
                b => b.Name == "PART_ActionA" && b.IsVisible);

            var typing = Assert.IsType<StrataTypingIndicator>(Named(window, "ChatTyping"));
            Assert.True(typing.IsVisible);
            Assert.Equal("Running powershell", typing.Label);
        });
    }

    [Fact]
    public async Task Composer_EnterIsReservedForNewlinesOnMobile()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);

            var composer = window.GetVisualDescendants().OfType<StrataChatComposer>().Single();
            var input = composer.GetVisualDescendants()
                .OfType<TextBox>()
                .Single(control => control.Name == "PART_Input");
            var args = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Enter
            };

            typeof(StrataChatComposer)
                .GetMethod(
                    "OnInputKeyDown",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(composer, [composer, args]);

            Assert.False(composer.SendWithEnter);
            Assert.True(input.AcceptsReturn);
            Assert.Equal(TextInputContentType.Normal, TextInputOptions.GetContentType(input));
            Assert.Equal(TextInputReturnKeyType.Return, TextInputOptions.GetReturnKeyType(input));
            Assert.True(TextInputOptions.GetMultiline(input));
            Assert.True(TextInputOptions.GetAutoCapitalization(input));
            Assert.True(TextInputOptions.GetShowSuggestions(input));
            Assert.False(args.Handled);
        });
    }

    [Fact]
    public async Task SendWithEnterSettingUpdatesBrowserComposerWithoutChangingShiftEnter()
    {
        var presenter = new RecordingNativeTextInputOverlayPresenter();
        MobilePlatformServices.TextInputOverlayPresenter = presenter;
        try
        {
            await RunAsync(async (shell, window) =>
            {
                Pair(shell);
                OpenChat(shell);
                Layout(window, shell, 412, 892);
                await Task.Delay(360);
                Pump(window);

                var composer = window.GetVisualDescendants().OfType<StrataChatComposer>().Single();
                var input = composer.GetVisualDescendants().OfType<TextBox>()
                    .Single(control => control.Name == "PART_Input");
                var native = Assert.Single(presenter.Sessions,
                    session => session.IsShown && session.Options.Placeholder == input.PlaceholderText);
                var sends = 0;
                composer.SetCurrentValue(StrataChatComposer.SendCommandProperty,
                    new RelayCommand(() => sends++));
                var draft = string.Join('\n', Enumerable.Range(1, 80).Select(i => $"Line {i} of the draft"));
                native.SimulateText(draft);
                Pump(window);

                Assert.False(composer.SendWithEnter);
                var middle = draft.IndexOf("41", StringComparison.Ordinal);
                native.FocusAt(middle);
                Assert.Equal(draft.Length, input.CaretIndex);
                Assert.True(native.SimulateKey(Key.Enter));
                Assert.Equal(draft.Insert(middle, input.NewLine), shell.Chat.PromptText);
                Assert.Equal(middle + input.NewLine.Length, native.CaretIndex);
                Assert.Equal(0, sends);
                shell.Page = MobilePage.Settings;
                Pump(window);
                var toggle = Assert.IsType<ToggleSwitch>(Named(window, "SendWithEnterSwitch"));
                Assert.False(toggle.IsChecked);
                toggle.IsChecked = true;
                Pump(window);
                Assert.True(shell.SendWithEnter);
                Assert.True(composer.SendWithEnter);

                shell.Page = MobilePage.Chat;
                Pump(window);
                Assert.False(native.SimulateKey(Key.Enter, KeyModifiers.Shift));
                Assert.True(native.SimulateKey(Key.Enter));
                Assert.Equal(1, sends);
            });
        }
        finally
        {
            MobilePlatformServices.ResetTextInputOverlayPresenter(presenter);
        }
    }

    [Fact]
    public async Task SendWithEnterDoesNotStopAReplyWhenTheDraftIsEmpty()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            shell.SendWithEnter = true;
            shell.Chat.IsBusy = true;
            Layout(window, shell, 412, 892);
            Pump(window);

            var composer = window.GetVisualDescendants().OfType<StrataChatComposer>().Single();
            var input = composer.GetVisualDescendants().OfType<TextBox>()
                .Single(control => control.Name == "PART_Input");
            var stops = 0;
            composer.SetCurrentValue(StrataChatComposer.StopCommandProperty,
                new RelayCommand(() => stops++));
            input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            Assert.Equal(0, stops);
        });
    }

    [Fact]
    public async Task SendWithEnterSendsAnAttachmentWithoutText()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            shell.SendWithEnter = true;
            shell.Chat.Attachments.Add(new PendingAttachment("notes.txt", "notes.txt"));
            Layout(window, shell, 412, 892);
            Pump(window);

            var composer = window.GetVisualDescendants().OfType<StrataChatComposer>().Single();
            var input = composer.GetVisualDescendants().OfType<TextBox>()
                .Single(control => control.Name == "PART_Input");
            var sends = 0;
            composer.SetCurrentValue(StrataChatComposer.SendCommandProperty,
                new RelayCommand(() => sends++));
            input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            Assert.Equal(1, sends);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendWithEnterReachesThePairedDesktop(bool attachmentOnly)
    {
        await using var desktop = new FakeLumiDesktop();
        desktop.Start();
        var presenter = new RecordingNativeTextInputOverlayPresenter();
        MobilePlatformServices.TextInputOverlayPresenter = presenter;
        try
        {
            await RunAsync(async (shell, window) =>
            {
                shell.Connect.ManualAddress = desktop.BaseUrl;
                await shell.Connect.ConnectManuallyCommand.ExecuteAsync(null);
                shell.Connect.PairingCode = "123456";
                await shell.Connect.SubmitCodeCommand.ExecuteAsync(null);
                Assert.True(shell.IsPaired);
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (shell.BootstrapSnapshotCount == 0 && DateTime.UtcNow < deadline)
                    await Task.Delay(25);
                Assert.True(shell.BootstrapSnapshotCount > 0);

                var chatId = Guid.NewGuid();
                shell.Chat.Reset(chatId, "Send-key test");
                shell.Page = MobilePage.Chat;
                shell.IsDrawerOpen = false;
                shell.SendWithEnter = true;
                Layout(window, shell, 412, 892);
                await Task.Delay(360);
                Pump(window);

                var composer = window.GetVisualDescendants().OfType<StrataChatComposer>().Single();
                var input = composer.GetVisualDescendants().OfType<TextBox>()
                    .Single(control => control.Name == "PART_Input");
                var native = Assert.Single(presenter.Sessions,
                    session => session.IsShown && session.Options.Placeholder == input.PlaceholderText);
                if (attachmentOnly)
                    await shell.Chat.AttachFileAsync("notes.txt", new byte[] { 1, 2, 3 });
                else
                    native.SimulateText("A message from Enter");
                Pump(window);
                if (attachmentOnly)
                    Assert.True(composer.CanSendWithoutPrompt);
                Assert.True(native.SimulateKey(Key.Enter));

                RemoteCommand? sent = null;
                deadline = DateTime.UtcNow.AddSeconds(10);
                while (sent is null && DateTime.UtcNow < deadline)
                {
                    lock (desktop.ReceivedCommands)
                        sent = desktop.ReceivedCommands.LastOrDefault(command =>
                            command.Action == RemoteProtocol.Actions.SendMessage);
                    if (sent is null)
                        await Task.Delay(25);
                }
                Assert.NotNull(sent);
                if (attachmentOnly)
                    Assert.Contains(desktop.UploadedPath!, sent.Get("message"));
                else
                    Assert.Equal("A message from Enter", sent.Get("message"));
                Assert.Equal(chatId.ToString(), sent.Get("chatId"));
            });
        }
        finally
        {
            MobilePlatformServices.ResetTextInputOverlayPresenter(presenter);
        }
    }

    /// <summary>
    /// A queue request the PC turns down comes back ahead of what was typed meanwhile. The browser's
    /// editor keeps its caret where it was, so the caret goes to the end of both: typing carries on
    /// after the newer draft instead of inside the returned text, and a composer without focus stays down.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BrowserComposerKeepsTypingAfterARejectedQueueReturnsItsDraft(bool focused)
    {
        await using var desktop = new FakeLumiDesktop();
        desktop.Start();
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reject = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        desktop.CommandResponseFactory = async command =>
        {
            if (command?.Action != RemoteProtocol.Actions.QueueMessage)
                return new RemoteCommandResult { Ok = true, Message = "ok" };
            requested.TrySetResult();
            await reject.Task;
            return new RemoteCommandResult { Ok = false, Error = "This chat is paused." };
        };
        var presenter = new RecordingNativeTextInputOverlayPresenter();
        MobilePlatformServices.TextInputOverlayPresenter = presenter;
        try
        {
            await RunAsync(async (shell, window) =>
            {
                shell.Connect.ManualAddress = desktop.BaseUrl;
                await shell.Connect.ConnectManuallyCommand.ExecuteAsync(null);
                shell.Connect.PairingCode = "123456";
                await shell.Connect.SubmitCodeCommand.ExecuteAsync(null);
                Assert.True(shell.IsPaired);
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (shell.BootstrapSnapshotCount == 0 && DateTime.UtcNow < deadline)
                    await Task.Delay(25);
                Assert.True(shell.BootstrapSnapshotCount > 0);

                var chatId = Guid.NewGuid();
                shell.Chat.Reset(chatId, "Queue test");
                shell.Page = MobilePage.Chat;
                shell.IsDrawerOpen = false;
                Layout(window, shell, 412, 892);
                await Task.Delay(360);
                Pump(window);
                shell.Chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsBusy = true, SupportsQueuedSends = true });
                Pump(window);

                var composer = window.GetVisualDescendants().OfType<StrataChatComposer>().Single();
                var input = composer.GetVisualDescendants().OfType<TextBox>()
                    .Single(control => control.Name == "PART_Input");
                var native = Assert.Single(presenter.Sessions,
                    session => session.IsShown && session.Options.Placeholder == input.PlaceholderText);
                native.FocusAt(0);
                native.SimulateText("first");
                Pump(window);

                Assert.True(shell.Chat.QueueSendCommand.CanExecute(null));
                var queue = shell.Chat.QueueSendCommand.ExecuteAsync(null);
                await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Pump(window);
                Assert.Equal("", native.Value);

                // The user keeps typing while the PC decides, then (in one case) leaves the composer.
                native.SimulateText("second");
                Pump(window);
                if (!focused)
                {
                    native.Blur();
                    Pump(window);
                }
                var focusRequests = native.FocusRequestCount;

                reject.SetResult();
                await queue.WaitAsync(TimeSpan.FromSeconds(10));
                Pump(window);

                const string returned = "first\n\nsecond";
                Assert.Equal(returned, shell.Chat.PromptText);
                Assert.Equal(returned, input.Text);
                Assert.Equal(returned, native.Value);
                Assert.Equal(returned.Length, input.CaretIndex);
                if (focused)
                {
                    Assert.True(native.FocusRequested);
                    Assert.Equal(focusRequests + 1, native.FocusRequestCount);
                    Assert.Equal(returned.Length, native.CaretIndex);
                }
                else
                {
                    Assert.False(native.FocusRequested);
                    Assert.Equal(focusRequests, native.FocusRequestCount);
                }
                Assert.Equal("This chat is paused.", shell.Chat.ErrorText);
                lock (desktop.ReceivedCommands)
                {
                    var queued = Assert.Single(desktop.ReceivedCommands,
                        command => command.Action == RemoteProtocol.Actions.QueueMessage);
                    Assert.Equal("first", queued.Get("message"));
                }
            });
        }
        finally
        {
            MobilePlatformServices.ResetTextInputOverlayPresenter(presenter);
        }
    }

    [Fact]
    public async Task AnswersSelectInPlace_AndBubblesOpenTheirMenu_WithoutPersistentCopyButtons()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);
            shell.Chat.ApplyTranscript(new RemoteTranscript
            {
                ChatId = shell.Chat.ChatId,
                Revision = 1,
                Turns =
                [
                    new RemoteTranscriptTurn
                    {
                        Id = "turn",
                        Items =
                        [
                            new RemoteTranscriptItem
                            {
                                Id = "user",
                                Kind = RemoteProtocol.ItemKinds.User,
                                Text = "Selectable user text"
                            },
                            new RemoteTranscriptItem
                            {
                                Id = "assistant",
                                Kind = RemoteProtocol.ItemKinds.Assistant,
                                Text = "Selectable assistant text"
                            }
                        ]
                    }
                ]
            });
            Pump(window);

            var chatSurface = Assert.IsType<ChatDetailView>(Named(window, "ChatSurface"));
            Assert.False(StrataTextSelection.GetIsTouchSelectionEnabled(chatSurface));
            Assert.DoesNotContain(
                window.GetVisualDescendants().OfType<Button>(),
                button => button.Classes.Contains("msg-action"));

            var selectableBlocks = chatSurface.GetVisualDescendants()
                .OfType<SelectableTextBlock>()
                .ToArray();
            // The user's bubble opens its menu on a long press, whose Select text then selects it in place.
            var userText = Assert.Single(
                selectableBlocks,
                block => block.Text == "Selectable user text");
            var userBubble = userText.FindAncestorOfType<StrataChatMessage>()!;
            Assert.True(MessageLongPress.GetIsEnabled(userBubble));
            Assert.True(userBubble.GetValue(InputElement.IsHoldingEnabledProperty));
            Assert.NotNull(MessageLongPress.GetCommand(userBubble));
            Assert.True(userText.FontSize >= 14);

            // An answer selects its words in place: a long press picks a word, with Reply and Comment after Copy.
            var assistantText = Assert.Single(
                selectableBlocks,
                block => StrataTextSelection.GetSelectableText(block) == "Selectable assistant text");
            var assistantMarkdown = Assert.Single(
                chatSurface.GetVisualDescendants().OfType<StrataMarkdown>());
            Assert.False(MessageLongPress.GetIsEnabled(assistantMarkdown));
            Assert.True(StrataTextSelection.GetIsLongPressSelectionEnabled(assistantText));
            Assert.False(assistantText.GetValue(InputElement.IsHoldingEnabledProperty));
            var actions = StrataTextSelection.GetTouchActions(assistantText)!;
            Assert.Equal([shell.Chat.ReplyToSelectionCommand, shell.Chat.CommentOnSelectionCommand, shell.Chat.AskAboutSelectionCommand],
                actions.Select(action => action.Command));
            Assert.False(shell.Chat.AskAboutSelectionCommand.CanExecute(
                new StrataTextSelectionRequest("assistant", assistantText)));
        });
    }

    [Fact]
    public void AMessageLongPressOpensItsActionsOnce()
    {
        var opened = 0;
        MobilePlatformServices.ArmMessageLongPress(() => opened++);
        Assert.True(MobilePlatformServices.IsMessageLongPressActive());

        Assert.True(MobilePlatformServices.PresentMessageLongPress());
        Assert.False(MobilePlatformServices.PresentMessageLongPress());
        Assert.Equal(1, opened);
        Assert.True(MobilePlatformServices.IsMessageLongPressActive());

        MobilePlatformServices.ArmMessageLongPress(() => opened++);
        MobilePlatformServices.ClearMessageLongPress();
        Assert.False(MobilePlatformServices.IsMessageLongPressActive());
        Assert.False(MobilePlatformServices.PresentMessageLongPress());
        Assert.Equal(1, opened);
    }

    /// <summary>
    /// The drawer must track the finger, not just toggle when a threshold is crossed.
    ///
    /// <para>This is the difference Adir could feel: a panel that snaps open after 56px of travel
    /// reads as a menu that happens to slide, because it never responds to the hand moving it. It
    /// also could not work at all through pointer events — once the transcript's scroll recognizer
    /// captures the pointer, Avalonia delivers moves straight to that recognizer and they stop
    /// travelling the event route, so the shell's own PointerMoved handler went silent on a real
    /// device while appearing to work against synthetic desktop events.</para>
    /// </summary>
    [Fact]
    public async Task Drawer_TracksTheFingerAndSettlesOnRelease()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);

            var drawer = Drawer(window);
            var width = drawer.PanelWidth;
            Assert.True(width > 0);
            Assert.False(drawer.IsOpen);
            Assert.True(drawer.CanOpenFromAnywhere);
            var chatSurface = Assert.IsType<ChatDetailView>(Named(window, "ChatSurface"));
            Assert.False(StrataTextSelection.GetIsTouchSelectionEnabled(chatSurface));

            // Halfway through the drag the panel must be halfway out — not still closed.
            drawer.RaiseEvent(new EdgeDragEventArgs(
                EdgeDragGestureRecognizer.EdgeDragEvent, width * 0.5, width * 0.5));
            Assert.Equal(0.5, drawer.Progress, 2);
            Assert.False(drawer.IsOpen);

            // Released past halfway with no throw: settles open.
            drawer.RaiseEvent(new EdgeDragEndedEventArgs(
                EdgeDragGestureRecognizer.EdgeDragEndedEvent, 0));
            Assert.True(drawer.IsOpen);
            Assert.True(shell.IsDrawerOpen);
        });
    }

    /// <summary>
    /// A short, fast flick opens the drawer even though it never travelled past halfway — matching
    /// every native drawer. Requiring 50% of travel regardless of speed feels unresponsive.
    /// </summary>
    [Fact]
    public async Task Drawer_FlingBeatsDistance()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);

            var drawer = Drawer(window);

            drawer.RaiseEvent(new EdgeDragEventArgs(
                EdgeDragGestureRecognizer.EdgeDragEvent, drawer.PanelWidth * 0.2, 40));
            drawer.RaiseEvent(new EdgeDragEndedEventArgs(
                EdgeDragGestureRecognizer.EdgeDragEndedEvent, 1600));

            Assert.True(drawer.IsOpen);

            // ...and the mirror: a fast leftward flick from nearly open still closes it.
            drawer.RaiseEvent(new EdgeDragEventArgs(
                EdgeDragGestureRecognizer.EdgeDragEvent, -drawer.PanelWidth * 0.1, 200));
            drawer.RaiseEvent(new EdgeDragEndedEventArgs(
                EdgeDragGestureRecognizer.EdgeDragEndedEvent, -1600));

            Assert.False(drawer.IsOpen);
        });
    }

    /// <summary>
    /// Phone and tablet navigation share horizontal gestures; vertical intent still belongs to chat.
    /// </summary>
    [Fact]
    public async Task Drawer_RemainsDraggableWhileDocked()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);
            Assert.True(Drawer(window).IsDragEnabled);

            Layout(window, shell, 1100, 900);
            Assert.True(shell.IsDrawerDocked);
            Assert.True(Drawer(window).IsDragEnabled);
        });
    }

    [Fact]
    public async Task Drawer_DoesNotDragWhileAModalSheetOwnsTheSurface()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);

            var drawer = Drawer(window);
            Assert.True(drawer.IsDragEnabled);

            shell.Chat.IsPlanOpen = true;
            Pump(window);
            Assert.False(drawer.IsDragEnabled);

            shell.Chat.IsPlanOpen = false;
            shell.IsChatActionsOpen = true;
            Pump(window);
            Assert.False(drawer.IsDragEnabled);

            shell.IsChatActionsOpen = false;
            Pump(window);
            Assert.True(drawer.IsDragEnabled);

            shell.Page = MobilePage.Library;
            shell.Library.IsEditing = true;
            Pump(window);
            Assert.False(drawer.IsDragEnabled);

            shell.Page = MobilePage.Chat;
            Pump(window);
            Assert.True(drawer.IsDragEnabled);
        });
    }

    /// <summary>
    /// The starters must be genuinely tappable, not merely present and visible.
    ///
    /// <para>They were neither: <c>NoChatPlaceholder</c> was declared before <c>ChatShell</c> in the
    /// same <c>Panel</c>, so the transcript's scroll surface painted on top and swallowed every tap.
    /// The buttons rendered perfectly and did nothing. The previous test missed it completely by
    /// invoking <c>Command.Execute</c> directly, which bypasses hit-testing — so it asserted the
    /// binding was wired while the control was unreachable by a finger. Hit-testing at the button's
    /// own centre is the only assertion that can tell those two apart.</para>
    /// </summary>
    [Fact]
    public async Task WelcomeStarters_AreActuallyHittableAndNotCoveredByTheTranscript()
    {
        await RunAsync(async (shell, window) =>
        {
            Pair(shell);
            Layout(window, shell, 412, 892);
            await Task.Delay(320);
            Pump(window);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            using var frame = window.CaptureRenderedFrame();

            var starter = Named(window, "WelcomeStarters")
                .GetVisualDescendants().OfType<Button>().First();

            Assert.True(starter.Bounds.Width > 0 && starter.Bounds.Height > 0);

            var centre = starter.TranslatePoint(
                new Point(starter.Bounds.Width / 2, starter.Bounds.Height / 2), window);
            Assert.NotNull(centre);

            var hit = window.InputHitTest(centre!.Value);
            Assert.NotNull(hit);

            // Whatever is on top at that point must belong to the button, not to the transcript.
            var hitVisual = Assert.IsAssignableFrom<Visual>(hit);
            Assert.True(
                ReferenceEquals(hitVisual, starter) || hitVisual.GetVisualAncestors().Contains(starter),
                $"tap at {centre} landed on {hitVisual.GetType().Name}, not the starter " +
                $"'{string.Join(" ", starter.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text))}'");
        });
    }

    [Fact]
    public async Task ShortLandscapeWelcomeNeverCoversTheComposerInput()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            Layout(window, shell, 892, 360);

            var input = Named(window, "Composer")
                .GetVisualDescendants()
                .OfType<TextBox>()
                .Single(control => control.Name == "PART_Input");
            var welcome = Named(window, "WelcomeSideInset");
            Assert.False(shell.IsWelcomeVisible);
            Assert.False(welcome.IsEffectivelyVisible);
            Assert.True(input.IsHitTestVisible);
            Assert.True(input.IsEffectivelyVisible);
        });
    }

    [Fact]
    public async Task ScrollingButtonUnderTheFingerDoesNotTurnTheReleaseIntoAClick()
    {
        await Run((_, window) =>
        {
            var clicks = 0;
            var row = new Button { Content = "Summary", Width = 280, Height = 56 };
            row.Click += (_, _) => clicks++;
            window.Content = row;
            Pump(window);
            var center = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window)!.Value;
            window.MouseDown(center, MouseButton.Left);
            row.RenderTransform = new TranslateTransform(0, 40);
            Pump(window);
            window.MouseMove(center + new Point(0, 40), RawInputModifiers.LeftMouseButton);
            window.MouseUp(center + new Point(0, 40), MouseButton.Left);
            Pump(window);
            Assert.Equal(0, clicks);

            window.MouseDown(center + new Point(0, 40), MouseButton.Left);
            window.MouseUp(center + new Point(0, 40), MouseButton.Left);
            Assert.Equal(1, clicks);
        });
    }

    [Fact]
    public async Task DraggingAcrossAButton_DoesNotInvokeItOnRelease()
    {
        await Run((shell, window) =>
        {
            var clicks = 0;
            var row = new Button
            {
                Content = "Do not open",
                Width = 320,
                Height = 56,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            row.Click += (_, _) => clicks++;
            window.Content = row;
            Pump(window);

            var centre = row.TranslatePoint(
                new Point(row.Bounds.Width / 2, row.Bounds.Height / 2),
                window)!.Value;

            window.MouseDown(centre, MouseButton.Left, RawInputModifiers.None);
            window.MouseMove(centre + new Point(0, 18), RawInputModifiers.LeftMouseButton);
            window.MouseUp(centre + new Point(0, 18), MouseButton.Left, RawInputModifiers.None);
            Pump(window);

            Assert.Equal(0, clicks);

            // A real tap still works.
            window.MouseDown(centre, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(centre, MouseButton.Left, RawInputModifiers.None);
            Pump(window);
            Assert.Equal(1, clicks);
        });
    }

    [Fact]
    public async Task CriticalChatActions_AreActuallyHittable()
    {
        await RunAsync(async (shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            shell.Chat.ApplyCatalogs(new RemoteSettings
            {
                AvailableModels = ["claude-opus-5"],
                ModelReasoningEfforts = ["claude-opus-5=low,medium,high"]
            });
            shell.Chat.Model = "claude-opus-5";
            shell.Chat.PromptText = "hello";
            Layout(window, shell, 412, 892);
            Named(window, "PART_Input").Focus();
            await Task.Delay(280);
            Pump(window);

            foreach (var name in new[]
                     {
                         "MenuButton",
                         "NewChatButton",
                         "ComposerAttachButton",
                         "PART_SendButton",
                         "ComposerModelButton"
                     })
            {
                var control = Named(window, name);
                Assert.True(control.IsEffectivelyVisible, $"{name} is not visible");
                Assert.True(
                    control.Bounds.Width >= 48 && control.Bounds.Height >= 48,
                    $"{name} is only {control.Bounds.Width:0.#}x{control.Bounds.Height:0.#}");

                var centre = control.TranslatePoint(
                    new Point(control.Bounds.Width / 2, control.Bounds.Height / 2),
                    window);
                Assert.NotNull(centre);

                var hit = Assert.IsAssignableFrom<Visual>(window.InputHitTest(centre!.Value));
                Assert.True(
                    ReferenceEquals(hit, control) || hit.GetVisualAncestors().Contains(control),
                    $"{name}'s centre is covered by {hit.GetType().Name}");
            }
        });
    }

    /// <summary>
    /// Body text has to be sized for a phone. Strata's desktop scale is 14px and mobile views
    /// additionally hardcoded 9-13px, which at phone viewing distance reads as a shrunken desktop
    /// app — the single biggest reason it did not feel native.
    /// </summary>
    [Fact]
    public async Task Typography_UsesThePhoneScaleNotTheDesktopOne()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);

            // Inter's lowercase stands as tall as Roboto's: 16 is Android's 16sp body.
            Assert.Equal(16d, window.FindResource("Font.SizeBody"));

            // Nothing anywhere in the shell may render below the caption rung.
            var caption = (double)window.FindResource("Font.SizeCaption")!;
            var tooSmall = window.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.IsVisible && !string.IsNullOrWhiteSpace(t.Text) && t.FontSize < caption)
                .Select(t => $"{t.Name ?? t.Text} @ {t.FontSize}px")
                .ToList();

            Assert.Empty(tooSmall);
        });
    }

    /// <summary>
    /// A local send must snap the transcript to the tail.
    ///
    /// <para>Tapping send is explicit intent to be at the bottom, but the view only issued the
    /// gentle "layout changed" notify — which honours a reader who has scrolled up, and is posted at
    /// Background priority. So after sending from anywhere but the very bottom, the echoed bubble
    /// and the thinking row both landed off-screen and the app looked like it had ignored the tap
    /// until the answer eventually pushed the view down.</para>
    /// </summary>
    [Fact]
    public async Task LocalSend_SnapsTheTranscriptToTheTail()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);

            shell.Chat.ApplyTranscript(LongTranscript(shell.Chat.ChatId));
            Pump(window);

            var scroll = window.GetVisualDescendants().OfType<ScrollViewer>()
                .Single(s => s.Name == "PART_TranscriptScroll");

            // Park the reader at the top, as if they had scrolled back through history.
            scroll.Offset = new Vector(0, 0);
            Pump(window);
            Assert.Equal(0, scroll.Offset.Y, 1);

            shell.Chat.PromptText = "new local message";
            shell.Chat.SendCommand.Execute(null);
            Pump(window);

            Assert.True(
                scroll.Offset.Y > 0,
                "sending left the transcript parked at the top, so the thinking row was off-screen");
        });
    }

    [Fact]
    public async Task RemoteActivityStart_DoesNotStealManualScroll()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);

            shell.Chat.ApplyTranscript(LongTranscript(shell.Chat.ChatId));
            Pump(window);

            var chatShell = Assert.IsType<StrataChatShell>(Named(window, "ChatShell"));
            var scroll = Assert.IsType<ScrollViewer>(chatShell.TranscriptScrollViewer);
            scroll.Offset = new Vector(0, 0);
            Pump(window);
            Assert.False(chatShell.IsFollowingTail);

            shell.Chat.ApplyStatus(new RemoteChatStatus
            {
                ChatId = shell.Chat.ChatId,
                IsBusy = true
            });
            Pump(window);

            Assert.False(chatShell.IsFollowingTail);
            Assert.Equal(0, scroll.Offset.Y, 1);
        });
    }

    [Fact]
    public async Task ActivePhaseTransition_DoesNotStealManualScroll()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);

            shell.Chat.ApplyTranscript(LongTranscript(shell.Chat.ChatId));
            shell.Chat.IsBusy = true;
            Pump(window);

            var chatShell = Assert.IsType<StrataChatShell>(Named(window, "ChatShell"));
            var scroll = Assert.IsType<ScrollViewer>(chatShell.TranscriptScrollViewer);
            scroll.Offset = new Vector(0, 0);
            Pump(window);
            Assert.False(chatShell.IsFollowingTail);

            shell.Chat.ApplyStatus(new RemoteChatStatus
            {
                ChatId = shell.Chat.ChatId,
                IsBusy = false,
                IsStreaming = true
            });
            Pump(window);

            Assert.False(chatShell.IsFollowingTail);
            Assert.Equal(0, scroll.Offset.Y, 1);
        });
    }

    [Fact]
    public async Task ServerTurnAddedDuringActiveChat_DoesNotStealManualScroll()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);

            shell.Chat.ApplyTranscript(LongTranscript(shell.Chat.ChatId));
            shell.Chat.IsBusy = true;
            Pump(window);

            var chatShell = Assert.IsType<StrataChatShell>(Named(window, "ChatShell"));
            var scroll = Assert.IsType<ScrollViewer>(chatShell.TranscriptScrollViewer);
            scroll.Offset = new Vector(0, 0);
            Pump(window);
            Assert.False(chatShell.IsFollowingTail);

            var serverTurn = new TranscriptTurnViewModel("server-turn");
            serverTurn.Items.Add(new AssistantItemViewModel(new RemoteTranscriptItem
            {
                Id = "server-answer",
                Kind = RemoteProtocol.ItemKinds.Assistant,
                Text = "A later server update arrived while the reader was reviewing history."
            }));
            shell.Chat.Turns.Add(serverTurn);
            Pump(window);

            Assert.False(chatShell.IsFollowingTail);
            Assert.Equal(0, scroll.Offset.Y, 1);
        });
    }

    [Fact]
    public async Task LocalSteerWhileActive_StillJumpsToLatest()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);

            shell.Chat.ApplyTranscript(LongTranscript(shell.Chat.ChatId));
            shell.Chat.IsBusy = true;
            Pump(window);

            var chatShell = Assert.IsType<StrataChatShell>(Named(window, "ChatShell"));
            var scroll = Assert.IsType<ScrollViewer>(chatShell.TranscriptScrollViewer);
            scroll.Offset = new Vector(0, 0);
            Pump(window);
            Assert.False(chatShell.IsFollowingTail);

            shell.Chat.PromptText = "Change direction";
            shell.Chat.SendCommand.Execute(null);
            Pump(window);

            Assert.True(chatShell.IsFollowingTail);
            Assert.True(scroll.Offset.Y > 0);
        });
    }

    [Fact]
    public async Task SwitchingChatsAfterManualScroll_OpensTheNewChatAtLatest()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);

            shell.Chat.ApplyTranscript(LongTranscript(shell.Chat.ChatId));
            Pump(window);

            var chatShell = Assert.IsType<StrataChatShell>(Named(window, "ChatShell"));
            var scroll = Assert.IsType<ScrollViewer>(chatShell.TranscriptScrollViewer);
            scroll.Offset = new Vector(0, 0);
            Pump(window);
            Assert.False(chatShell.IsFollowingTail);

            var nextChatId = Guid.NewGuid();
            shell.Chat.Reset(nextChatId, "Next chat");
            shell.Chat.ApplyTranscript(LongTranscript(nextChatId));
            Pump(window);

            Assert.True(chatShell.IsFollowingTail);
            Assert.True(scroll.Offset.Y > 0);
        });
    }

    [Fact]
    public async Task ReopeningSameChatAfterManualScroll_OpensAtLatest()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);

            var chatId = shell.Chat.ChatId;
            shell.Chat.ApplyTranscript(LongTranscript(chatId));
            Pump(window);

            var chatShell = Assert.IsType<StrataChatShell>(Named(window, "ChatShell"));
            var scroll = Assert.IsType<ScrollViewer>(chatShell.TranscriptScrollViewer);
            scroll.Offset = new Vector(0, 0);
            Pump(window);
            Assert.False(chatShell.IsFollowingTail);

            shell.Chat.Reset(chatId, "Reopened chat");
            shell.Chat.ApplyTranscript(LongTranscript(chatId));
            Pump(window);

            Assert.True(chatShell.IsFollowingTail);
            Assert.True(scroll.Offset.Y > 0);
        });
    }

    [Fact]
    public async Task SwitchingToBlankChat_ResetsThePreviousScrollIntent()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);

            shell.Chat.ApplyTranscript(LongTranscript(shell.Chat.ChatId));
            Pump(window);

            var chatShell = Assert.IsType<StrataChatShell>(Named(window, "ChatShell"));
            var scroll = Assert.IsType<ScrollViewer>(chatShell.TranscriptScrollViewer);
            scroll.Offset = new Vector(0, 0);
            Pump(window);
            Assert.False(chatShell.IsFollowingTail);

            shell.Chat.Reset(Guid.Empty, "New chat");
            Pump(window);

            Assert.True(chatShell.IsFollowingTail);
        });
    }

    /// <summary>
    /// Surfaces must bleed to the screen edges while only content takes the safe area.
    ///
    /// <para>The shell used to apply the insets as its own <c>Padding</c>, which pushed the drawer,
    /// the top bar and the conversation background all inside the safe area — so the app sat in a
    /// letterbox with a dead black band under the status bar instead of looking full-screen. The
    /// insets now travel on the view model and each surface pads its own content.</para>
    /// </summary>
    [Fact]
    public async Task SafeArea_InsetsContentWithoutLetterboxingTheSurfaces()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);

            var statusBar = 48d;
            var shellView = window.GetVisualDescendants().OfType<MobileShellView>().Single();
            shellView.ApplyPlatformInsets(new Thickness(0, statusBar, 0, 24));
            Pump(window);

            Assert.Equal(new Thickness(0, statusBar, 0, 0), shell.SafeAreaTop);
            Assert.Equal(new Thickness(0, 0, 0, 24), shell.SafeAreaBottom);

            // The shell itself must NOT consume the inset, or everything inside it is letterboxed.
            Assert.Equal(default, shellView.Padding);

            // The chat surface still fills the window top to bottom. Alone on a phone the chat is the whole
            // pane, its surface under the status bar and its content clear of it, so its top bar needs no
            // inset of its own.
            var chat = Named(window, "ChatSurface");
            Assert.Equal(0, chat.Bounds.Y, 1);
            Assert.Equal(892, chat.Bounds.Height, 1);

            var island = Assert.IsAssignableFrom<ContentControl>(Named(window, "ChatIsland"));
            Assert.Equal(0, island.Bounds.Y, 1);
            Assert.Equal(statusBar, island.Padding.Top, 1);
            var topBarInset = Assert.IsType<Border>(Named(window, "TopBarInset"));
            Assert.Equal(0, topBarInset.Padding.Top, 1);
        });
    }

    [Fact]
    public async Task TabletopInsetsOnlyApplyKeyboardOverlapWithTheUpperPane()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 884, 908);
            var shellView = window.GetVisualDescendants().OfType<MobileShellView>().Single();
            shellView.Posture = FoldPosture.TabletopHorizontalHinge;
            shellView.HingePosition = 454;
            shellView.HingeSize = 24;
            Pump(window);

            shellView.ApplyPlatformInsets(new Thickness(0, 24, 0, 24), keyboardInset: 308);
            Pump(window);

            Assert.Equal(454, shell.UsableContentHeight, 1);
            Assert.Equal(0, shell.SafeAreaBottom.Bottom, 1);
            Assert.Equal(454, Named(window, "ShellRoot").Bounds.Height, 1);

            shellView.ApplyPlatformInsets(new Thickness(0, 24, 0, 24), keyboardInset: 508);
            Pump(window);

            Assert.Equal(54, shell.SafeAreaBottom.Bottom, 1);
        });
    }

    [Fact]
    public async Task TheChatFollowsTheKeyboardsSlideInsteadOfJumpingToItsEnd()
    {
        await RunAsync(async (shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);
            var view = window.GetVisualDescendants().OfType<MobileShellView>().Single();
            view.ApplyInputPaneGeometry(Avalonia.Controls.Platform.InputPaneState.Open, new Rect(0, 572, 412, 320));
            Pump(window);
            Assert.Equal(320, shell.SafeArea.Bottom, 1);

            // Android reports a closing keyboard once, with its slide's duration and curve.
            var duration = TimeSpan.FromMilliseconds(400);
            view.ApplyInputPaneGeometry(
                Avalonia.Controls.Platform.InputPaneState.Closed, default, duration, new Avalonia.Animation.Easings.LinearEasing());
            Pump(window);
            Assert.Equal(320, shell.SafeArea.Bottom, 1);

            var seen = new List<double>();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.Elapsed < duration + TimeSpan.FromMilliseconds(150))
            {
                await Task.Delay(16);
                Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Pump(window);
                seen.Add(shell.SafeArea.Bottom);
            }

            Assert.Contains(seen, bottom => bottom is > 40 and < 280);
            Assert.True(seen.Zip(seen.Skip(1)).All(pair => pair.Second <= pair.First + 0.5),
                "The closing keyboard's inset must only shrink: " + string.Join(", ", seen.Select(v => v.ToString("F0"))));
            Assert.False(shell.IsKeyboardOpen);
            Assert.Equal(0, shell.SafeArea.Bottom, 1);

            // A newer report (or the app leaving) replaces a slide still in progress.
            view.ApplyInputPaneGeometry(Avalonia.Controls.Platform.InputPaneState.Open, new Rect(0, 572, 412, 320),
                duration, new Avalonia.Animation.Easings.LinearEasing());
            view.ApplyInputPaneGeometry(Avalonia.Controls.Platform.InputPaneState.Closed, default);
            for (var frame = 0; frame < 6; frame++)
            {
                await Task.Delay(16);
                Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Pump(window);
                Assert.Equal(0, shell.SafeArea.Bottom, 1);
            }
        });
    }

    [Fact]
    public async Task AppDeactivationClearsAStaleKeyboardInset()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);
            var shellView = window.GetVisualDescendants().OfType<MobileShellView>().Single();

            shellView.ApplyPlatformInsets(new Thickness(0, 48, 0, 24), keyboardInset: 320);
            Pump(window);
            Assert.True(shell.IsKeyboardOpen);
            Assert.Equal(320, shell.SafeArea.Bottom, 1);

            shellView.NotifyApplicationDeactivated();
            Pump(window);

            Assert.False(shell.IsKeyboardOpen);
            Assert.Equal(24, shell.SafeArea.Bottom, 1);
        });
    }

    [Fact]
    public async Task ResumeIgnoresLateAndFullWindowKeyboardRectsUntilFreshGeometryArrives()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);
            var view = window.GetVisualDescendants().OfType<MobileShellView>().Single();
            view.ApplyPlatformInsets(new Thickness(0, 48, 0, 24), keyboardInset: 320);
            view.NotifyApplicationDeactivated();
            view.ApplyInputPaneGeometry(Avalonia.Controls.Platform.InputPaneState.Open, new Rect(0, 572, 412, 320));
            view.ApplyPlatformInsets(new Thickness(0, 48, 0, 24), keyboardInset: 320);
            Pump(window);
            Assert.False(shell.IsKeyboardOpen);
            Assert.Equal(24, shell.SafeArea.Bottom);

            view.NotifyApplicationActivated();
            view.ApplyInputPaneGeometry(Avalonia.Controls.Platform.InputPaneState.Open, new Rect(0, 0, 412, 892));
            Pump(window);
            Assert.False(shell.IsKeyboardOpen);
            Assert.Equal(24, shell.SafeArea.Bottom);
            view.ApplyInputPaneGeometry(Avalonia.Controls.Platform.InputPaneState.Open, new Rect(0, 572, 412, 320));
            Pump(window);
            Assert.True(shell.IsKeyboardOpen);
            Assert.Equal(320, shell.SafeArea.Bottom, 1);
            view.ApplyInputPaneGeometry(Avalonia.Controls.Platform.InputPaneState.Closed, default);
            Pump(window);
            Assert.False(shell.IsKeyboardOpen);
            Assert.Equal(24, shell.SafeArea.Bottom);
        });
    }

    [Fact]
    public async Task JobWakeOpensInPlaceUnderAFinger()
    {
        await RunAsync(async (shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);
            shell.Chat.ApplyTranscript(new RemoteTranscript
            {
                ChatId = shell.Chat.ChatId,
                Revision = 1,
                Turns = [new RemoteTranscriptTurn
                {
                    Id = "job",
                    Items = [new RemoteTranscriptItem
                    {
                        Id = "wake", Kind = RemoteProtocol.ItemKinds.User,
                        Author = "Lumi Job - Build watcher",
                        Text = "Background job triggered: Build watcher\nJob instructions:\nReport progress.\nTrigger context:\nBuild finished.\nFull script output:\n{\"status\":\"passed\"}\nRespond as Lumi"
                    }]
                }]
            });
            Pump(window);
            await Task.Delay(250);
            Pump(window);
            var wake = Assert.IsType<JobWakeItemViewModel>(shell.Chat.Turns[0].Items[0]);
            var button = window.GetVisualDescendants().OfType<Button>().Single(control => control.Name == "JobWakeHeader");
            Assert.True(button.Bounds.Height >= 48);
            var center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
            var hit = window.InputHitTest(center) as Visual;
            Assert.True(ReferenceEquals(hit, button) || hit?.GetVisualAncestors().Contains(button) == true,
                $"Job event at {center} is covered by {hit?.GetType().Name} {(hit as Control)?.Name}.");
            window.MouseDown(center, MouseButton.Left);
            window.MouseUp(center, MouseButton.Left);
            Pump(window);
            await Task.Delay(400);
            Pump(window);
            Assert.True(wake.IsExpanded);
            Assert.False(shell.Chat.HasOpenSheet);
            var output = window.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Single(text => text.Name == "JobOutput");
            Assert.Equal("{\"status\":\"passed\"}", output.Text);
            Assert.True(output.Bounds.Height > 0 && StrataTextSelection.GetIsLongPressSelectionEnabled(output));
            // What it opens onto grows below it.
            Assert.Equal(center.Y, button.TranslatePoint(new Point(0, button.Bounds.Height / 2), window)!.Value.Y, 1);
        });
    }

    [Fact]
    public async Task AScreenReaderFindsWhatAJobsWakeCardSays()
    {
        await RunAsync(async (shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);
            shell.Chat.ApplyTranscript(new RemoteTranscript
            {
                ChatId = shell.Chat.ChatId,
                Revision = 1,
                Turns = [new RemoteTranscriptTurn
                {
                    Id = "job",
                    Items = [new RemoteTranscriptItem
                    {
                        Id = "wake", Kind = RemoteProtocol.ItemKinds.User, Timestamp = DateTimeOffset.Now,
                        Author = "Lumi Job - Build watcher",
                        Text = "Background job triggered: Build watcher\n\nJob instructions:\nReport the build.\n\nTrigger context:\nWake script exited with code 0.\nStarted: 2026-10-05 18:00:00 +00:00\nCompleted: 2026-10-05 18:00:12 +00:00\nBuild finished.\n\nRespond as Lumi"
                    }]
                }]
            });
            Pump(window);
            await Task.Delay(250);
            Pump(window);

            var wake = Assert.IsType<JobWakeItemViewModel>(shell.Chat.Turns[0].Items[0]);
            Assert.True(wake is { HasDuration: true, HasBody: true, HasTimestamp: true });
            var button = window.GetVisualDescendants().OfType<Button>().Single(control => control.Name == "JobWakeHeader");
            var peer = ControlAutomationPeer.CreatePeerForElement(button);
            Assert.Equal((wake.JobName, wake.ReasonText), (peer.GetName(), peer.GetHelpText()));
            // The button says what woke the chat. The rest are texts of their own.
            Assert.Equal([wake.DurationText, wake.BodyText, wake.TimestampText], Texts(peer));

            static IEnumerable<string?> Texts(AutomationPeer peer) => peer.GetChildren().SelectMany(child =>
                child.IsControlElement() && child.GetAutomationControlType() == AutomationControlType.Text ? [child.GetName()] : Texts(child));
        });
    }

    [Theory]
    [InlineData(320)]
    [InlineData(412)]
    [InlineData(884)]
    public async Task DesktopSetupCardsAreTouchReachableAndKeepTheDraft(double width)
    {
        await RunAsync(async (shell, window) =>
        {
            Pair(shell);
            Layout(window, shell, width, 892);
            shell.IsSidebarCollapsed = true;
            var projectId = Guid.NewGuid();
            var agentId = Guid.NewGuid();
            shell.Chat.ApplyLibraryCatalogs(new RemoteLibrary
            {
                Projects = [new RemoteProject { Id = projectId, Name = "Lumi", IsCodingProject = true }],
                Lumis = [new RemoteLumi { Id = agentId, Name = "Coding Lumi" }]
            });
            shell.Chat.ApplyCatalogs(new RemoteSettings
            {
                PreferredModel = "model-a",
                AvailableModels = ["model-a"],
                ModelReasoningEfforts = ["model-a=Low,High"]
            });
            shell.ApplyNewChatExperience(new RemoteNewChatExperience
            {
                Greeting = "Good evening, Adir",
                Brief = "You're all caught up. What's next?",
                SetupsTitle = "Start with",
                Setups = [new RemoteChatSetup
                {
                    Id = "lumi-worktree", Title = "Lumi",
                    Description = "Coding Lumi · Model A · High · Worktree",
                    Glyph = "L", ProjectId = projectId, ProjectName = "Lumi",
                    AgentId = agentId, AgentName = "Coding Lumi",
                    Model = "model-a", Quality = "High", UseWorktree = true
                }],
                Starters = [new RemoteChatStarter
                {
                    Glyph = "R", Label = "Recap my day", Prompt = "Recap my conversations from today."
                }]
            });
            shell.Chat.PromptText = "Keep my draft";
            shell.Chat.Attachments.Add(new PendingAttachment("notes.txt", @"C:\fixture\notes.txt"));
            Pump(window);
            await Task.Delay(250);
            Pump(window);
            var card = Named(window, "WelcomeSetups").GetVisualDescendants().OfType<Button>()
                .Single(button => button.Classes.Contains("welcome-setup"));
            Assert.True(card.Bounds.Height >= 48);
            TapCard();
            Assert.Equal(Guid.Empty, shell.Chat.ChatId);
            Assert.Equal(projectId.ToString(), shell.Chat.ProjectValue);
            Assert.Equal(agentId.ToString(), shell.Chat.AgentValue);
            Assert.Equal("High", shell.Chat.Quality);
            Assert.True(shell.Chat.UseWorktree);
            Assert.Equal("Keep my draft", shell.Chat.PromptText);
            Assert.Equal("notes.txt", Assert.Single(shell.Chat.Attachments).FileName);
            Assert.True(Assert.Single(shell.Launchpad.Setups).IsActive);

            // A second tap on the applied card puts back the draft it replaced, as on the desktop. The
            // composer now carries the setup's project and agent, so the card has risen with it.
            Pump(window);
            TapCard();
            Assert.False(Assert.Single(shell.Launchpad.Setups).IsActive);
            Assert.Null(shell.Chat.ProjectValue);
            Assert.Null(shell.Chat.AgentValue);
            Assert.False(shell.Chat.UseWorktree);
            Assert.Null(shell.ActiveProjectId);
            Assert.Equal("Keep my draft", shell.Chat.PromptText);
            Assert.Equal("notes.txt", Assert.Single(shell.Chat.Attachments).FileName);

            void TapCard()
            {
                var center = card.TranslatePoint(new Point(card.Bounds.Width / 2, card.Bounds.Height / 2), window)!.Value;
                var hit = Assert.IsAssignableFrom<Visual>(window.InputHitTest(center));
                Assert.True(ReferenceEquals(hit, card) || hit.GetVisualAncestors().Contains(card),
                    $"The desktop setup is covered by {hit.GetType().Name} at {center}.");
                window.MouseDown(center, MouseButton.Left);
                window.MouseUp(center, MouseButton.Left);
                Pump(window);
            }
        });
    }

    /// <summary>
    /// The drawer is one scroll surface. New chat, Library, Projects and the history used to be
    /// fixed rows above a scroller that owned only the chat list, so on a short viewport the history
    /// got a few rows and a long project list simply could not be reached.
    /// </summary>
    [Fact]
    public async Task Drawer_ScrollsAsOneSurface()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);

            // Laid out wide so the drawer is docked and therefore actually measured: an invisible
            // drawer never realizes its template children, and this is a structural assertion.
            Layout(window, shell, 1100, 900);
            Assert.True(shell.IsDrawerDocked);
            Pump(window);

            var drawer = window.GetVisualDescendants().OfType<MobileDrawerView>().First();

            // The whole history is the scrolling surface. A date group's own list never scrolls.
            var scroller = Assert.Single(drawer.GetVisualDescendants().OfType<ScrollViewer>(),
                viewer => viewer.VerticalScrollBarVisibility != Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
            var history = drawer.GetVisualDescendants().OfType<Control>().Single(c => c.Name == "DrawerChatGroups");
            Assert.True(
                history.GetVisualAncestors().Contains(scroller),
                "the history is outside the list's scroll surface");

            // Search, the project lens and the places stay pinned while it scrolls beneath them.
            foreach (var name in new[] { "DrawerSearchButton", "DrawerProjectButton", "DrawerPlaces" })
            {
                var pinned = drawer.GetVisualDescendants().OfType<Control>().Single(c => c.Name == name);
                Assert.DoesNotContain(scroller, pinned.GetVisualAncestors());
            }
        });
    }

    /// <summary>
    /// Model selection is a sheet, not the composer's anchored popup. The desktop picker is a 160dp
    /// dropdown that assumes a cursor; on a phone it opened over the keyboard as a cramped list.
    /// </summary>
    [Fact]
    public async Task ModelSelection_IsASheetOfFullWidthRows()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);

            shell.Chat.ApplyCatalogs(new RemoteSettings
            {
                AvailableModels = ["auto", "claude-opus-5", "gpt-5.6"],
                ModelDisplayNames =
                [
                    "auto=Auto",
                    "claude-opus-5=Claude Opus 5",
                    "gpt-5.6=GPT 5.6"
                ]
            });
            shell.Chat.ApplyStatus(new RemoteChatStatus
            {
                ChatId = shell.Chat.ChatId,
                Model = "claude-opus-5"
            });
            Pump(window);

            var sheet = window.GetVisualDescendants().OfType<StrataBottomSheet>()
                .Single(s => s.Name == "ModelSheet");
            Assert.False(sheet.IsOpen);

            // The composer must not also carry an inline picker — two ways to do one thing, and the
            // inline one is unusable on a phone.
            var composer = window.GetVisualDescendants().OfType<StrataChatComposer>().Single();
            Assert.Contains("mobile", composer.Classes);

            // Assert the part is REALIZED and hidden, not merely absent: an unrealised template
            // would make a "does not contain a visible picker" check pass for the wrong reason.
            var inlinePicker = Assert.Single(
                composer.GetVisualDescendants().OfType<Control>(),
                c => c.Name == "PART_ModelPickerWrap");
            Assert.False(inlinePicker.IsVisible);

            shell.Chat.OpenModelSheetCommand.Execute(null);
            Pump(window);
            Assert.True(sheet.IsOpen);

            // Exactly one row is ticked, and it is the active model.
            var selected = Assert.Single(shell.Chat.ModelOptions, o => o.IsSelected);
            Assert.Equal("claude-opus-5", selected.Name);
            Assert.Equal("Claude Opus 5", selected.Label);
            Assert.Equal("Claude Opus 5", shell.Chat.ModelDisplayName);

            var rows = Named(window, "ModelSheetList").GetVisualDescendants().OfType<Button>()
                .Where(button => button.Classes.Contains("model-option")).ToList();
            Assert.Equal(3, rows.Count);
            Assert.Equal(shell.Chat.ModelOptions.Select(option => StrataModelPicker.GetModelProviderLabel(option.Name)).Distinct(),
                shell.Chat.ModelGroups.Select(group => group.Label));
            Assert.All(shell.Chat.ModelGroups, group => Assert.NotEmpty(group.Options));
            Assert.Equal(1, shell.Chat.ModelGroups.Sum(group => group.Options.Count(option => option.IsSelected)));
            Assert.All(rows, r => Assert.True(r.Bounds.Height >= 48, $"row was {r.Bounds.Height}px tall"));
            Assert.Contains(
                rows.SelectMany(row => row.GetVisualDescendants().OfType<TextBlock>()),
                text => (string.IsNullOrEmpty(text.Text) ? text.Inlines?.Text : text.Text) == "Claude Opus 5");
            Assert.DoesNotContain(
                rows.SelectMany(row => row.GetVisualDescendants().OfType<TextBlock>()),
                text => (string.IsNullOrEmpty(text.Text) ? text.Inlines?.Text : text.Text) == "claude-opus-5");
            Assert.True(
                rows.Single(row => row.DataContext is ModelPickerOption { IsSelected: true }).IsFocused,
                "focus must move into the modal sheet, not remain on the composer behind it");

            // Picking dismisses; a sheet that lingers after a choice reads as broken.
            shell.Chat.PickModelCommand.Execute("gpt-5.6");
            Assert.Equal("gpt-5.6", shell.Chat.Model);
            Assert.False(sheet.IsOpen);
        });
    }

    /// <summary>
    /// Nothing a finger has to hit may be smaller than a fingertip.
    ///
    /// <para>Sweeps the real rendered tree rather than the stylesheet, so it catches a target that
    /// is small because of its content or its container as well as one that declares a small size.
    /// The floor is Android's documented 48dp minimum; padding around a 40dp button is not part of
    /// its hit target unless the parent itself handles the input.</para>
    /// </summary>
    [Theory]
    [InlineData(MobilePage.Chat)]
    [InlineData(MobilePage.Library)]
    [InlineData(MobilePage.Settings)]
    [InlineData(MobilePage.Search)]
    public async Task EveryTapTarget_IsAtLeastAFingertipSized(MobilePage page)
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);
            shell.Page = page;
            Pump(window);

            const double floor = 48;

            var tooSmall = window.GetVisualDescendants().OfType<Control>()
                .Where(control => control is Button or TextBox or ToggleSwitch or ListBoxItem or Slider)
                .Where(control => control.IsVisible && control.IsEffectivelyVisible)
                .Where(control => control.Bounds.Width > 0 && control.Bounds.Height > 0)
                .Where(control => control.Bounds.Width < floor || control.Bounds.Height < floor)
                // ScrollBar repeat buttons are page-jump internals of a drag affordance, not
                // targets the user aims at.
                .Where(control => control is not RepeatButton)
                .Select(control =>
                    $"{control.Name ?? control.Classes.FirstOrDefault() ?? "?"} " +
                    $"{control.Bounds.Width:0.#}x{control.Bounds.Height:0.#}px")
                .Distinct()
                .ToList();

            Assert.Empty(tooSmall);
        });
    }

    /// <summary>
    /// The light variant has to actually change the palette.
    ///
    /// <para>It did nothing, for two compounding reasons. The mobile colours were merged flat into
    /// <c>Application.Resources</c>, which outranks a theme's ThemeDictionaries — so the dark set
    /// applied in both variants. Splitting them into ThemeDictionaries declared directly on the
    /// outer application dictionary then only half-worked: Strata-owned surfaces turned white while
    /// anything reading a Lumi token stayed black. They have to be nested inside
    /// <c>MergedDictionaries</c>, matching StrataTheme's own structure.</para>
    /// </summary>
    [Fact]
    public async Task LightTheme_ActuallyRepaintsTheSurfaces()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);

            // The open chat's island wears the chat surface.
            var chat = Assert.IsAssignableFrom<ContentControl>(Named(window, "ChatIsland"))
                .GetVisualDescendants().OfType<Border>().Single(border => border.Name == "PART_IslandSurface");

            static Color SurfaceOf(Control control) =>
                Assert.IsType<SolidColorBrush>(control.GetValue(Border.BackgroundProperty)).Color;

            window.RequestedThemeVariant = ThemeVariant.Dark;
            Pump(window);
            var dark = SurfaceOf(chat);

            window.RequestedThemeVariant = ThemeVariant.Light;
            Pump(window);
            var light = SurfaceOf(chat);


            Assert.NotEqual(dark, light);

            // Not just different — actually light. A half-applied switch left this black.
            Assert.True(
                light.R > 0xC0 && light.G > 0xC0 && light.B > 0xC0,
                $"light surface was #{light.R:X2}{light.G:X2}{light.B:X2}, which is not a light colour");
            Assert.True(
                dark.R < 0x40 && dark.G < 0x40 && dark.B < 0x40,
                $"dark surface was #{dark.R:X2}{dark.G:X2}{dark.B:X2}");
        });
    }

    /// <summary>
    /// A sheet's primary action reads white on the accent in both themes. Strata colours every
    /// TextBlock itself, so the label never inherits the button's foreground: in the light theme
    /// "Turn on notifications" (and the rename sheet's Save) were dark text on dark purple.
    /// </summary>
    [Fact]
    public async Task SheetPrimaryActionLabel_IsWhiteOnTheAccentInBothThemes()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            Layout(window, shell, 412, 892);
            shell.IsNotificationsPromptOpen = true;
            Pump(window);
            var label = Named(window, "TurnOnNotificationsButton")
                .GetVisualDescendants().OfType<TextBlock>().Single();

            foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                window.RequestedThemeVariant = theme;
                Pump(window);
                Assert.Equal(Colors.White, Assert.IsAssignableFrom<ISolidColorBrush>(label.Foreground).Color);
            }
        });
    }

    /// <summary>
    /// The model sits beside send, as on the desktop, and opens one picker holding the model, its
    /// effort and its context window. The chat's own settings stay behind its title.
    /// </summary>
    [Fact]
    public async Task Composer_ShowsTheModelAndOpensItsPicker()
    {
        await RunAsync(async (shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);

            shell.Chat.ApplyCatalogs(new RemoteSettings
            {
                AvailableModels = ["auto", "claude-opus-5"],
                ModelDisplayNames = ["auto=Auto", "claude-opus-5=Claude Opus 5"],
                ModelReasoningEfforts = ["claude-opus-5=low,medium,high"],
                ModelContextWindowTiers = ["claude-opus-5=Default,Long context"]
            });
            shell.Chat.ApplyStatus(new RemoteChatStatus
            {
                ChatId = shell.Chat.ChatId,
                Model = "claude-opus-5",
                Quality = "high",
                QualityLevels = ["low", "medium", "high"]
            });
            Pump(window);

            Assert.Equal("Claude Opus 5", shell.Chat.ModelDisplayName);
            Assert.Equal("High", shell.Chat.EffortLabel);

            Named(window, "PART_Input").Focus();
            await Task.Delay(280);
            Pump(window);
            var model = Assert.IsType<Button>(Named(window, "ComposerModelButton"));
            Assert.True(model.IsVisible);
            Assert.True(model.Bounds.Height >= 48, $"the model button was {model.Bounds.Height}px tall");
            Assert.Contains(model.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "Claude Opus 5");
            // Beside send, as on the desktop, not at the far side of the composer from it.
            var send = Named(window, "PART_SendButton");
            var gap = send.TranslatePoint(default, window)!.Value.X
                      - model.TranslatePoint(new Point(model.Bounds.Width, 0), window)!.Value.X;
            Assert.InRange(gap, 0, 16);

            var sheet = window.GetVisualDescendants().OfType<StrataBottomSheet>()
                .Single(s => s.Name == "ModelSheet");
            Assert.False(sheet.IsOpen);

            Tap(window, model);
            Pump(window);
            Assert.True(sheet.IsOpen);
            // The picker carries the model's effort as the desktop's segments, named as it names them.
            Assert.True(Named(window, "ModelSheetEffort").IsEffectivelyVisible);
            Assert.Equal(["Low", "Medium", "High"], shell.Chat.QualityOptions.Select(option => option.Label));
            Assert.Equal("high", Assert.Single(shell.Chat.QualityOptions, option => option.IsSelected).Name);
            shell.Chat.PickQualityCommand.Execute("low");
            Pump(window);
            Assert.Equal("low", shell.Chat.Quality);
            Assert.True(sheet.IsOpen, "an effort is a setting of the open picker, not a choice that dismisses it");
            Assert.Equal("low", Assert.Single(shell.Chat.QualityOptions, option => option.IsSelected).Name);
            shell.Chat.IsModelSheetOpen = false;
            Pump(window);

            // The chat's own settings remain one tap away behind its title.
            var details = window.GetVisualDescendants().OfType<StrataBottomSheet>()
                .Single(s => s.Name == "RunSettingsSheet");
            Tap(window, Assert.IsType<Button>(Named(window, "HeaderDetailsButton")));
            Pump(window);
            Assert.True(details.IsOpen);

            // A model with no effort/context choice still leaves the stable settings entry point.
            shell.Chat.ApplyStatus(new RemoteChatStatus
            {
                ChatId = shell.Chat.ChatId,
                Model = "auto",
                QualityLevels = []
            });
            Pump(window);
            Assert.Equal("Auto", shell.Chat.ModelDisplayName);
            Assert.False(Named(window, "RunSettingsEffortButton").IsEnabled);
            Assert.False(Named(window, "RunSettingsContextButton").IsEnabled);
            Assert.False(Named(window, "ModelSheetEffort").IsVisible);
        });
    }

    [Theory]
    [InlineData("en", "Session cost")]
    [InlineData("he", "עלות הסשן")]
    public async Task TheContextCardShowsTheSessionsOwnUnitOnlyWhileReported(string language, string label)
    {
        await Run((shell, window) =>
        {
            var previous = ChatSessionStrings.Language;
            try
            {
                ChatSessionStrings.Load(language);
                window.Content = new MobileShellView { DataContext = shell };
                Pair(shell);
                OpenChat(shell);
                Layout(window, shell, 412, 892);
                var status = new RemoteChatStatus { ChatId = shell.Chat.ChatId, SessionCost = new(0.045m, "USD") };
                shell.Chat.ApplyStatus(status);
                Tap(window, Named(window, "HeaderDetailsButton"));
                Pump(window);
                Assert.True(Named(window, "RunSettingsContextButton").IsEnabled);
                shell.Chat.OpenContextFromRunSettingsCommand.Execute(null);
                Pump(window);
                var row = Named(window, "SessionCostRow");
                var value = row.FindControl<TextBlock>("SessionCostValue")!;
                Assert.True(row.IsEffectivelyVisible);
                Assert.Contains(row.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == label);
                Assert.Equal($"{0.045m} USD", value.Text);
                Assert.False(Named(window, "ChatCopilotUsageCard").IsVisible);
                status.SessionCost = new(0, "credits");
                shell.Chat.ApplyStatus(status);
                Pump(window);
                Assert.Equal("0 credits", value.Text);
                status.SessionCost = null;
                shell.Chat.ApplyStatus(status);
                Pump(window);
                Assert.False(row.IsVisible);
            }
            finally
            {
                ChatSessionStrings.Load(previous);
            }
        });
    }

    [Fact]
    public async Task CopilotCreditsRenderOnTheContextCardAndOnTheCompanionCard()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);
            Tap(window, Named(window, "HeaderDetailsButton"));
            Pump(window);
            Assert.True(shell.Chat.IsRunSettingsSheetOpen);
            var row = Named(window, "RunSettingsContextButton");
            Assert.False(row.IsEnabled);

            // Even without a context limit, the chat may have reportable Copilot usage.
            ApplyUsage(new());
            Assert.True(row.IsEnabled);
            shell.Chat.OpenContextFromRunSettingsCommand.Execute(null);
            Pump(window);
            var details = Named(window, "ChatCopilotUsageCard");
            Assert.True(details.IsEffectivelyVisible);
            Assert.Contains(Strings("CopilotUsageUnavailable"), Texts(details));

            ApplyUsage(new(0));
            Assert.Contains("0", Texts(details));
            Assert.Contains(Strings("CopilotUsageCaption"), Texts(details));

            ApplyUsage(new(0.0004, IsPartial: true));
            Assert.Contains($"<{0.001:N3}", Texts(details));
            Assert.Contains(Strings("CopilotUsagePartial"), Texts(details));

            // A response from an older host has no field, and another chat must not inherit it.
            ApplyUsage(null);
            Assert.False(details.IsVisible);
            ApplyUsage(new(12.5));
            OpenChat(shell);
            Assert.False(shell.Chat.ShowsCopilotUsage);
            shell.Chat.ApplyTranscript(new RemoteTranscript
            {
                ChatId = shell.Chat.ChatId, Revision = 1, IsCompanion = true,
                Companion = new RemoteCompanionProfile { Name = "Lumi" },
                Status = new RemoteChatStatus { ChatId = shell.Chat.ChatId, CopilotUsage = new(12.5) },
            });
            Pump(window);
            Tap(window, Named(window, "HeaderDetailsButton"));
            Pump(window);
            Assert.True(shell.Chat.IsCompanionCardOpen);
            var card = Named(window, "CompanionCardCopilotUsage");
            Assert.True(card.IsEffectivelyVisible);
            Assert.Contains($"{12.5:#,0.###}", Texts(card));
            var cost = Named(window, "CompanionCardSessionCost");
            Assert.False(cost.IsVisible);
            shell.Chat.ApplyStatus(new RemoteChatStatus { ChatId = shell.Chat.ChatId, SessionCost = new(0, "credits") });
            Pump(window);
            Assert.False(card.IsVisible);
            Assert.True(cost.IsEffectivelyVisible);
            Assert.Contains("0 credits", Texts(cost));
            ApplyUsage(null);
            Assert.False(cost.IsVisible);

            void ApplyUsage(RemoteCopilotUsage? usage)
            {
                shell.Chat.ApplyStatus(new RemoteChatStatus { ChatId = shell.Chat.ChatId, CopilotUsage = usage });
                Pump(window);
            }

            static string Strings(string key) => ChatSessionStrings.Get(key);
            static IEnumerable<string?> Texts(Control control) =>
                control.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text);
        });
    }

    [Fact]
    public async Task BlankCodingChatOffersLocalOrNewWorktree()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            Layout(window, shell, 412, 892);
            var projectId = Guid.NewGuid();
            shell.Chat.ApplyProjectCatalog(
            [
                new RemoteProject
                {
                    Id = projectId,
                    Name = "Lumi",
                    IsCodingProject = true,
                    DefaultNewChatsUseWorktree = true
                }
            ]);
            var project = new ProjectPickViewModel
            {
                Id = projectId,
                Name = "Lumi"
            };
            shell.Projects.Add(project);
            shell.Chat.Reset(Guid.Empty, "New chat");
            shell.CommitProjectPick(project.Id);
            shell.Chat.OpenRunSettingsSheetCommand.Execute(null);
            Pump(window);

            Assert.Equal(projectId.ToString(), shell.Chat.ProjectValue);
            Assert.Equal("Lumi", shell.Chat.ProjectName);
            Assert.True(shell.Chat.CanChooseWorktree);
            Assert.True(shell.Chat.UseWorktree);
            Assert.True(Named(window, "RunSettingsWorkspace").IsEffectivelyVisible);

            shell.Chat.SelectLocalWorkspaceCommand.Execute(null);
            Assert.False(shell.Chat.UseWorktree);
            Assert.True(shell.Chat.IsLocalWorkspaceSelected);
        });
    }

    [Theory]
    [InlineData(320, 740)]
    [InlineData(412, 892)]
    [InlineData(884, 920)]
    public async Task NewChatWorktreeIndicator_TracksTheChoiceWithoutChangingExistingChats(double width, double height)
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            Layout(window, shell, width, height);
            var projectId = Guid.NewGuid();
            shell.Chat.ApplyProjectCatalog(
            [
                new RemoteProject
                {
                    Id = projectId,
                    Name = "A project with a long name",
                    IsCodingProject = true,
                    DefaultNewChatsUseWorktree = true
                }
            ]);
            shell.Chat.Reset(Guid.Empty, "New chat");
            Pump(window);
            var indicator = Named(window, "NewChatWorktreeIndicator");
            var header = Assert.IsType<Button>(Named(window, "HeaderDetailsButton"));
            var headerHeight = header.Bounds.Height;
            Assert.False(indicator.IsEffectivelyVisible);

            shell.Chat.ProjectValue = projectId.ToString();
            shell.Chat.ProjectName = "A project with a long name";
            Pump(window);
            Assert.True(indicator.IsEffectivelyVisible);
            Assert.Contains(indicator.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text == ChatSessionStrings.Get("NewWorktree"));
            Assert.Equal(headerHeight, header.Bounds.Height);
            var indicatorOrigin = indicator.TranslatePoint(default, header)!.Value;
            Assert.True(new Rect(header.Bounds.Size).Contains(new Rect(indicatorOrigin, indicator.Bounds.Size)));
            Assert.False(shell.Chat.IsRunSettingsSheetOpen);

            Tap(window, header);
            Pump(window);
            Assert.True(shell.Chat.IsRunSettingsSheetOpen);
            shell.Chat.SelectLocalWorkspaceCommand.Execute(null);
            shell.Chat.IsRunSettingsSheetOpen = false;
            Pump(window);
            Assert.False(indicator.IsEffectivelyVisible);

            shell.Chat.SelectNewWorktreeCommand.Execute(null);
            Pump(window);
            Assert.True(indicator.IsEffectivelyVisible);
            shell.Chat.RemoveProjectCommand.Execute(null);
            Pump(window);
            Assert.False(indicator.IsEffectivelyVisible);

            shell.Chat.ProjectValue = projectId.ToString();
            shell.Chat.ProjectName = "A project with a long name";
            Pump(window);
            Assert.True(indicator.IsEffectivelyVisible);
            shell.Chat.ChatId = Guid.NewGuid();
            Pump(window);
            Assert.True(shell.Chat.UseWorktree);
            Assert.False(indicator.IsEffectivelyVisible);
        });
    }

    [Fact]
    public async Task ProjectScopeCanChangeWhileTheFirstSendDestinationIsFrozen()
    {
        await RunAsync(async (shell, window) =>
        {
            Pair(shell);
            Layout(window, shell, 412, 892);
            var firstProjectId = Guid.NewGuid();
            var secondProjectId = Guid.NewGuid();
            shell.Chat.ApplyProjectCatalog(
            [
                new RemoteProject
                {
                    Id = firstProjectId,
                    Name = "First",
                    IsCodingProject = true
                },
                new RemoteProject
                {
                    Id = secondProjectId,
                    Name = "Second",
                    IsCodingProject = true
                }
            ]);
            var firstProject = new ProjectPickViewModel
            {
                Id = firstProjectId,
                Name = "First"
            };
            var secondProject = new ProjectPickViewModel
            {
                Id = secondProjectId,
                Name = "Second"
            };
            shell.Projects.Add(firstProject);
            shell.Projects.Add(secondProject);
            shell.Chat.Reset(Guid.Empty, "New chat");
            shell.CommitProjectPick(firstProject.Id);
            shell.Chat.IsBusy = true;
            shell.IsNavigationOpen = true;
            await Task.Delay(260);
            Pump(window);
            Assert.False(shell.Chat.CanChangeProjectSelection);
            Assert.True(shell.CanChangeProjectScope);
            Assert.True(shell.OpenProjectPickerCommand.CanExecute(null));
            Assert.True(Named(window, "DrawerProjectButton").IsEffectivelyEnabled);
            Tap(window, Named(window, "DrawerProjectButton"));
            Assert.True(shell.IsProjectPickerOpen);

            shell.CommitProjectPick(secondProject.Id);
            Assert.Equal(secondProjectId, shell.ActiveProjectId);
            Assert.Equal(secondProjectId, shell.ChatList.ProjectFilterId);
            shell.CommitProjectPick(null);

            Assert.Null(shell.ActiveProjectId);
            Assert.Null(shell.ChatList.ProjectFilterId);
            Assert.Equal(firstProjectId.ToString(), shell.Chat.ProjectValue);
            Assert.Equal("First", shell.Chat.ProjectName);
        });
    }

    /// <summary>The composer has to say what it is for while it is empty.</summary>
    [Fact]
    public async Task Composer_ShowsItsPlaceholderWhileEmpty()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);

            var composer = window.GetVisualDescendants().OfType<StrataChatComposer>().Single();
            var watermark = composer.GetVisualDescendants().OfType<TextBlock>()
                .Single(t => t.Name == "PART_Watermark");

            Assert.True(watermark.IsVisible);
            Assert.False(string.IsNullOrWhiteSpace(watermark.Text));

            shell.Chat.PromptText = "typing";
            Pump(window);
            Assert.False(watermark.IsVisible);
        });
    }

    [Fact]
    public async Task ExpandedComposer_KeepsAttachSettingsAndSendOnOneRow()
    {
        await RunAsync(async (shell, window) =>
        {
            Pair(shell);
            Layout(window, shell, 360, 780);
            shell.Chat.ApplyCatalogs(new RemoteSettings
            {
                PreferredModel = "claude-opus-5",
                AvailableModels = ["claude-opus-5"],
                ModelDisplayNames = ["claude-opus-5=Claude Opus 5"],
                ModelReasoningEfforts = ["claude-opus-5=low,medium,high"],
                ModelContextWindowTiers = ["claude-opus-5=Default,Long"]
            });
            Pump(window);

            var composer = Named(window, "Composer");
            Assert.InRange(composer.Bounds.Height, 48, 76);
            Named(window, "PART_Input").Focus();
            await Task.Delay(280);
            Pump(window);
            var attach = Named(window, "ComposerAttachButton");
            var settings = Named(window, "ComposerModelButton");
            var send = Named(window, "PART_SendButton");

            Assert.True(composer.Bounds.Height <= 144, $"expanded composer was {composer.Bounds.Height:0.#}dp tall");
            var attachTop = attach.TranslatePoint(default, composer)!.Value.Y;
            Assert.Equal(attachTop, settings.TranslatePoint(default, composer)!.Value.Y, precision: 1);
            Assert.Equal(attachTop, send.TranslatePoint(default, composer)!.Value.Y, precision: 1);
        });
    }

    /// <summary>A starter too long for the screen trims to its capsule's one line, which never runs past the screen.</summary>
    [Fact]
    public async Task LongStarterText_TrimsInsteadOfClipping()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            Layout(window, shell, 360, 780);
            shell.Chat.ApplyStatus(new RemoteChatStatus
            {
                Suggestions =
                [
                    "Research an intentionally very long topic whose label cannot fit on one compact phone row"
                ]
            });
            Pump(window);

            var starters = Named(window, "WelcomeStarters");
            var starterText = starters
                .GetVisualDescendants()
                .OfType<LaunchpadStarterLabel>()
                .First(label => string.Concat(label.Inlines!.OfType<Avalonia.Controls.Documents.Run>().Select(run => run.Text))
                    .StartsWith("Research an intentionally", StringComparison.Ordinal));

            Assert.Equal(TextTrimming.CharacterEllipsis, starterText.TextTrimming);
            Assert.Equal(TextWrapping.NoWrap, starterText.TextWrapping);
            var area = BoundsIn(starters, window);
            var capsule = BoundsIn(starterText.GetVisualAncestors().OfType<Button>().First(), window);
            Assert.True(capsule.Left >= area.Left - 0.5 && capsule.Right <= area.Right + 0.5, $"capsule {capsule} runs past {area}");
            var natural = new TextBlock
            {
                Text = "Research an intentionally very long topic whose label cannot fit on one compact phone row",
                FontFamily = starterText.FontFamily,
                FontSize = starterText.FontSize,
                LetterSpacing = starterText.LetterSpacing
            };
            natural.Measure(Size.Infinity);
            Assert.True(starterText.Bounds.Width < natural.DesiredSize.Width,
                $"the label is {starterText.Bounds.Width:0.#} dp of its {natural.DesiredSize.Width:0.#}: it must trim to its capsule");
            Assert.True(BoundsIn(starterText, window).Right <= capsule.Right + 0.5, "the words stay inside their capsule");
        });
    }

    /// <summary>
    /// Theme is a three-way, and "System" has to mean Avalonia's <see cref="ThemeVariant.Default"/>
    /// — that is what defers to the OS and re-resolves when the OS flips on its own schedule.
    /// </summary>
    [Theory]
    [InlineData(MobileShellViewModel.ThemePreference.Light)]
    [InlineData(MobileShellViewModel.ThemePreference.Dark)]
    [InlineData(MobileShellViewModel.ThemePreference.System)]
    public async Task ThemePreference_MapsOntoTheRightVariant(MobileShellViewModel.ThemePreference preference)
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            Layout(window, shell, 412, 892);

            shell.SelectThemeCommand.Execute(preference.ToString());
            Assert.Equal(preference, shell.Theme);

            // Exactly one segment reads as selected.
            var selected = new[] { shell.IsSystemTheme, shell.IsLightTheme, shell.IsDarkTheme }.Count(on => on);
            Assert.Equal(1, selected);

            var expected = preference switch
            {
                MobileShellViewModel.ThemePreference.Light => ThemeVariant.Light,
                MobileShellViewModel.ThemePreference.Dark => ThemeVariant.Dark,
                _ => ThemeVariant.Default
            };

            // The mapping, not the app wiring: the headless harness skips initialization, so the
            // instance hook that normally applies this never runs here.
            Assert.Equal(expected, App.VariantFor(preference));
        });
    }

    /// <summary>
    /// The welcome panel is centred in the remaining space, so when the IME lifts the composer it
    /// landed directly on top of it. Someone who is typing has also stopped needing a greeting.
    ///
    /// <para>Asserted on EFFECTIVE visibility, not each control's own flag: hiding the starters and
    /// the subtitle individually left the orb and the "Good afternoon" heading behind — which is
    /// exactly what the composer then collided with — while a test reading their own IsVisible
    /// would have passed.</para>
    /// </summary>
    [Fact]
    public async Task WelcomePanel_GetsOutOfTheWayWhenTheKeyboardOpens()
    {
        await RunAsync(async (shell, window) =>
        {
            Pair(shell);
            Layout(window, shell, 412, 892);

            var starters = Named(window, "WelcomeStarters");
            var greeting = Named(window, "GreetingText");
            Assert.True(starters.IsEffectivelyVisible);
            Assert.True(greeting.IsEffectivelyVisible);

            var shellView = window.GetVisualDescendants().OfType<MobileShellView>().Single();
            shellView.ApplyPlatformInsets(new Thickness(0, 48, 0, 24), keyboardInset: 320);
            Pump(window);

            Assert.True(shell.IsKeyboardOpen);
            // The greeting must not sit above the lifted composer: it leaves from where it was, out of a tap's way.
            var welcome = Named(window, "WelcomeSideInset");
            Assert.False(welcome.IsHitTestVisible);

            // A keyboard that closes again before it is gone calls it back.
            shellView.ApplyPlatformInsets(new Thickness(0, 48, 0, 24));
            Pump(window);
            Assert.True(welcome.IsHitTestVisible);
            Assert.True(double.IsNaN(Named(window, "WelcomeScroll").Height));
            await Task.Delay(NewChatMotion.Slide * 2);
            Assert.True(starters.IsEffectivelyVisible);

            shellView.ApplyPlatformInsets(new Thickness(0, 48, 0, 24), keyboardInset: 320);
            Pump(window);
            await WaitUntilAsync(() => !starters.IsEffectivelyVisible && !greeting.IsEffectivelyVisible);

            shellView.ApplyPlatformInsets(new Thickness(0, 48, 0, 24));
            Pump(window);
            Assert.False(shell.IsKeyboardOpen);
            Assert.True(starters.IsEffectivelyVisible);
            Assert.True(greeting.IsEffectivelyVisible);
        });
    }

    private static void ApplyDesktopWelcome(MobileShellViewModel shell)
    {
        RemoteChatSetup Setup(int index) => new()
        {
            Id = $"setup-{index}", Title = $"Project {index}", Description = "Coding Lumi · Worktree · Model A · High",
            Glyph = "P", ProjectId = Guid.NewGuid(), ProjectName = $"Project {index}"
        };

        shell.ApplyNewChatExperience(new RemoteNewChatExperience
        {
            Greeting = "Good evening, Adir",
            Brief = "1 chat needs your answer · 1 new reply",
            SetupsTitle = "Start with",
            Setups = [.. Enumerable.Range(1, 3).Select(Setup)],
            Starters =
            [
                new RemoteChatStarter { Glyph = "🌙", Label = "Recap my day", Prompt = "Recap my day." },
                new RemoteChatStarter { Glyph = "🗓️", Label = "Plan tomorrow", Prompt = "Help me plan tomorrow." },
                new RemoteChatStarter { Glyph = "🔍", Label = "Research a topic", Prompt = "Research a topic" }
            ]
        });
    }

    private static Rect BoundsIn(Control control, Visual root) =>
        new(control.TranslatePoint(default, root)!.Value, control.Bounds.Size);

    /// <summary>
    /// The new chat is laid out for a thumb, as the desktop's launchpad is for a pointer: the greeting
    /// and the starters gather in the presence, and the user's usual setups sit on the composer they
    /// configure, a short reach from the input, centred on it and never wider. Every action is a full
    /// touch target that a finger at its centre actually reaches; setups the screen has no room for
    /// gather into the stack.
    /// </summary>
    [Theory]
    [InlineData(360, 780)]
    [InlineData(412, 892)]
    [InlineData(984, 1092)]
    public async Task NewChatWelcome_PutsTheSetupsOnTheComposerWithinTheThumbsReach(double width, double height)
    {
        await RunAsync(async (shell, window) =>
        {
            Pair(shell);
            shell.UserName = "Adir";
            shell.IsSidebarCollapsed = true;
            Layout(window, shell, width, height);
            ApplyDesktopWelcome(shell);
            Pump(window);
            await Task.Delay(400);
            Pump(window);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            await SettleFramesAsync(window);

            var composer = BoundsIn(Named(window, "Composer"), window);
            var header = BoundsIn(Named(window, "ChatHeaderSideInset"), window);
            var welcome = BoundsIn(Named(window, "WelcomeSideInset"), window);
            var hero = BoundsIn(Named(window, "WelcomeHero"), window);
            var startersControl = Named(window, "WelcomeStarters");
            var starters = BoundsIn(startersControl, window);
            var setupsControl = Named(window, "WelcomeSetups");
            var setups = BoundsIn(Named(window, "WelcomeSetupsHost"), window);
            var row = BoundsIn(Named(window, "WelcomeSetupRow"), window);

            // The welcome scrolls as one surface, so its box stays between the floating bars.
            Assert.True(welcome.Top >= header.Bottom - 0.5, $"welcome {welcome} reaches under the header {header}");
            Assert.True(welcome.Bottom <= composer.Top, $"welcome {welcome} reaches under the composer {composer}");
            Assert.True(hero.Bottom <= starters.Top, $"hero {hero} must lead the starters {starters}");
            Assert.True(starters.Bottom < setups.Top, $"starters {starters} must sit above the setups {setups}");
            Assert.InRange(composer.Top - setups.Bottom, 0, 24);
            Assert.True(row.Left >= composer.Left - 0.5 && row.Right <= composer.Right + 0.5,
                $"setups {row} overhang the composer {composer}");
            Assert.InRange(Math.Abs(row.Center.X - composer.Center.X), 0, 1);

            var cards = setupsControl.GetVisualDescendants().OfType<Button>()
                .Where(button => button.Classes.Contains("welcome-setup")).ToList();
            Assert.Equal(3, cards.Count);
            var shown = cards.Where(card => card.IsEffectivelyVisible).ToList();
            Assert.NotEmpty(shown);
            Assert.Equal(cards.Take(shown.Count), shown);
            Assert.Equal(3 - shown.Count, shell.Launchpad.OverflowCount);
            var stack = Named(window, "WelcomeStarterStack");
            Assert.Equal(shell.Launchpad.HasOverflow, stack.IsEffectivelyVisible);

            var pills = startersControl.GetVisualDescendants().OfType<Button>().ToList();
            Assert.Equal(3, pills.Count);
            // Three starters pair up rather than standing one to a line, even on a compact phone.
            Assert.True(pills.Select(pill => Math.Round(BoundsIn(pill, window).Top)).Distinct().Count() <= 2);

            var targets = pills.Concat(shown).Cast<Control>().ToList();
            if (stack.IsEffectivelyVisible)
                targets.Add(stack);
            foreach (var target in targets)
            {
                Assert.True(target.Bounds.Height >= 48, $"{target.Bounds.Height} dp is under a fingertip");
                // The whole target takes the tap, including the strips beside a pill drawn inside it.
                foreach (var y in new[] { 1, target.Bounds.Height / 2, target.Bounds.Height - 1 })
                {
                    var point = target.TranslatePoint(new Point(target.Bounds.Width / 2, y), window)!.Value;
                    var hit = Assert.IsAssignableFrom<Visual>(window.InputHitTest(point));
                    Assert.True(ReferenceEquals(hit, target) || hit.GetVisualAncestors().Contains(target),
                        $"a tap at {point} landed on {hit.GetType().Name}");
                }
            }
        });
    }

    /// <summary>
    /// What floats over the composer, such as a dictation's notice, lifts the setups with it: they sit on the notice
    /// rather than sliding under it, and settle back onto the composer once it's gone.
    /// </summary>
    [Fact]
    public Task NewChatWelcome_PutsTheSetupsOnANoticeOverTheComposer() => RunAsync(async (shell, window) =>
    {
        Pair(shell);
        shell.IsSidebarCollapsed = true;
        Layout(window, shell, 412, 892);
        ApplyDesktopWelcome(shell);
        Pump(window);
        await Task.Delay(400);
        Pump(window);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        await SettleFramesAsync(window);
        var resting = BoundsIn(Named(window, "WelcomeSetupsHost"), window);

        shell.Chat.VoiceNotice = "Lumi can't find a microphone on this device.";
        await SettleFramesAsync(window);
        var notice = BoundsIn(Named(window, "VoiceNoticeBar"), window);
        var setups = BoundsIn(Named(window, "WelcomeSetupsHost"), window);
        Assert.True(notice.Height >= 44, $"notice {notice}");
        Assert.InRange(notice.Top - setups.Bottom, 0, 24);

        shell.Chat.VoiceNotice = null;
        await SettleFramesAsync(window);
        var settled = BoundsIn(Named(window, "WelcomeSetupsHost"), window);
        Assert.InRange(Math.Abs(settled.Bottom - resting.Bottom), 0, 0.5);
    });

    /// <summary>
    /// However wide the composer, the starters row never outgrows it: the lit starter's capsule, wider for its ⋯, and the
    /// stack included.
    /// </summary>
    [Fact]
    public Task Launchpad_TheStartersRowNeverOutgrowsTheComposer() => RunAsync(async (shell, window) =>
    {
        Pair(shell);
        shell.IsSidebarCollapsed = true;
        shell.Chat.ApplyLibraryCatalogs(MobileLaunchpadTests.Library());
        shell.Chat.ApplyCatalogs(MobileLaunchpadTests.Catalogs());
        shell.ApplyNewChatExperience(MobileLaunchpadTests.Experience());
        for (var width = 360; width <= 600; width += 16)
        {
            Layout(window, shell, width, 892);
            await SettleFramesAsync(window);
            var host = BoundsIn(Named(window, "WelcomeSetupsHost"), window);
            var shown = Named(window, "WelcomeSetupRow").GetVisualDescendants().OfType<Button>()
                .Where(button => button.IsEffectivelyVisible
                                 && (button.Classes.Contains("welcome-setup") || button.Name == "WelcomeNewStarter"))
                .Select(button => BoundsIn(button, window))
                .ToList();
            Assert.NotEmpty(shown);
            Assert.True(shown.Min(bounds => bounds.Left) >= host.Left - 0.5 && shown.Max(bounds => bounds.Right) <= host.Right + 0.5,
                $"At {width} dp the starters ({string.Join(", ", shown.Select(bounds => $"{bounds.Left:0}-{bounds.Right:0}"))}) "
                + $"outgrow the row's {host.Left:0}-{host.Right:0}");
        }
    });

    /// <summary>
    /// In a right-to-left language the row ends on the left, so the stacked starters rise above the stack there,
    /// aligned with its left edge, as they align with its right edge otherwise.
    /// </summary>
    [Fact]
    public Task Launchpad_RaisesTheStackedStartersAboveTheStack_InARightToLeftLanguageToo() =>
        RunAsync(async (shell, window) =>
        {
            var language = ChatSessionStrings.Language;
            ChatSessionStrings.Load("he");
            try
            {
                // The views read the interface's direction as they are made.
                window.Content = new MobileShellView { DataContext = shell };
                Pair(shell);
                shell.IsSidebarCollapsed = true;
                Layout(window, shell, 412, 892);
                shell.Chat.ApplyLibraryCatalogs(MobileLaunchpadTests.Library());
                shell.Chat.ApplyCatalogs(MobileLaunchpadTests.Catalogs());
                shell.ApplyNewChatExperience(MobileLaunchpadTests.Experience());
                await SettleFramesAsync(window);

                // Where things are on screen: a mirrored control's origin is its right edge.
                Rect OnScreen(Visual visual) => new Rect(visual.Bounds.Size).TransformToAABB(visual.TransformToVisual(window)!.Value);
                var stack = Named(window, "WelcomeStarterStack");
                var stackBounds = OnScreen(stack);
                Assert.True(stackBounds.Right < 412 / 2d, $"The stack {stackBounds} should end the row on the left");

                Tap(window, stack);
                Assert.True(shell.Launchpad.IsDialOpen);
                await SettleFramesAsync(window, frames: 30);
                var raised = Named(window, "StarterDialItems").GetVisualDescendants().OfType<Button>()
                    .Where(button => button.Classes.Contains("welcome-setup"))
                    .Select(OnScreen)
                    .ToList();
                Assert.NotEmpty(raised);
                Assert.All(raised, bounds =>
                {
                    Assert.True(bounds.Bottom <= stackBounds.Top + 0.5, $"{bounds} isn't above the stack {stackBounds}");
                    Assert.InRange(Math.Abs(bounds.Left - stackBounds.Left), 0, 1);
                });
            }
            finally
            {
                ChatSessionStrings.Load(language);
            }
        });

    /// <summary>
    /// The launchpad on a phone: the tabs over the starters as glass capsules centred line by line, as the desktop's
    /// are, keeping room for the tab needing the most lines so switching tabs moves nothing. A starter fills the
    /// composer with its first blank selected and send turned toward the next; nothing is sent. The starters row on the
    /// composer shows what fits, the lit one always, and stacks the rest: a tap on the stack raises them in a column
    /// above it, the nearest first and New starter last, and a tap on one starts the chat there. The lit starter carries
    /// the ⋯ that opens its sheet, as holding any starter does, and a draft no starter fits shows dashed on the row.
    /// </summary>
    [Fact]
    public async Task Launchpad_FillsTheComposerAndRaisesTheStartersTheRowHasNoRoomFor()
    {
        await RunAsync(async (shell, window) =>
        {
            Pair(shell);
            shell.IsSidebarCollapsed = true;
            Layout(window, shell, 412, 892);
            shell.Chat.ApplyLibraryCatalogs(MobileLaunchpadTests.Library());
            shell.Chat.ApplyCatalogs(MobileLaunchpadTests.Catalogs());
            shell.ApplyNewChatExperience(MobileLaunchpadTests.Experience());
            await SettleFramesAsync(window);

            var tabs = Assert.IsType<ListBox>(Named(window, "WelcomeTabs"));
            Assert.True(tabs.IsEffectivelyVisible);
            Assert.Equal(2, tabs.ItemCount);
            var startersControl = Named(window, "WelcomeStarters");
            var forYou = BoundsIn(startersControl, window);
            var tabsTop = BoundsIn(tabs, window).Top;
            shell.Launchpad.SelectedCategory = shell.Launchpad.Categories[1];
            await SettleFramesAsync(window);

            // For you's one starter keeps the room Plan's need, so the tabs stay where the finger left them, and the
            // tab needing the most lines fills that room exactly.
            var area = BoundsIn(startersControl, window);
            Assert.InRange(Math.Abs(BoundsIn(tabs, window).Top - tabsTop), 0, 0.5);
            Assert.InRange(Math.Abs(area.Height - forYou.Height), 0, 0.5);
            var cards = startersControl.GetVisualDescendants().OfType<Button>().ToList();
            Assert.Equal(2, cards.Count);
            Assert.InRange(Math.Abs(cards.Max(card => BoundsIn(card, window).Bottom) - area.Bottom), 0, 0.5);
            Assert.All(cards, card => Assert.True(card.Bounds.Height >= 48, $"{card.Bounds.Height} dp is under a fingertip"));
            foreach (var line in cards.Select(card => BoundsIn(card, window)).GroupBy(bounds => Math.Round(bounds.Top)))
            {
                var left = line.Min(bounds => bounds.Left) - area.Left;
                var right = area.Right - line.Max(bounds => bounds.Right);
                Assert.InRange(Math.Abs(left - right), 0, 1);
            }

            // A starter: its first blank selected, send turned toward the next one, and nothing sent.
            Tap(window, cards[0]);
            await SettleFramesAsync(window);
            var input = Named(window, "Composer").GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "PART_Input");
            Assert.Equal("Plan a trip to [where?] in [when?]", input.Text);
            Assert.Equal("[where?]", input.SelectedText);
            var send = Named(window, "Composer").GetVisualDescendants().OfType<Button>().Single(button => button.Name == "PART_SendButton");
            Assert.Equal(InteractiveLabels.Current["nextBlank"], Avalonia.Automation.AutomationProperties.GetName(send));
            Tap(window, send);
            await SettleFramesAsync(window);
            Assert.Equal("[when?]", input.SelectedText);
            Assert.Equal(InteractiveLabels.Current["send"], Avalonia.Automation.AutomationProperties.GetName(send));
            Assert.Equal(Guid.Empty, shell.Chat.ChatId);

            // Five starters don't fit a phone: the row, centred on the composer, shows those that do. The kept ones hold
            // their places; the lit one (Just chat) has no room beside them, so it waits in the stack, which wears its light.
            var composer = BoundsIn(Named(window, "Composer"), window);
            var setups = Named(window, "WelcomeSetups");
            var stack = Named(window, "WelcomeStarterStack");
            Button Card(LaunchpadSetupItem setup) => setups.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Classes.Contains("welcome-setup") && ReferenceEquals(button.DataContext, setup));
            Assert.True(shell.Launchpad.HasOverflow);
            Assert.True(stack.IsEffectivelyVisible);
            Assert.True(stack.Bounds.Height >= 48);
            Assert.False(Named(window, "WelcomeNewStarter").IsVisible);
            Assert.All(shell.Launchpad.Setups.Where(static setup => setup.IsKept), setup => Assert.True(Card(setup).IsEffectivelyVisible));
            Assert.False(Card(shell.Launchpad.ActiveSetup!).IsEffectivelyVisible);
            Assert.Contains("active", stack.Classes);
            // A capsule answers over its whole 48 dp target, drawn smaller within it.
            Assert.All([cards[0], (Button)stack, Card(shell.Launchpad.Setups[0])], capsule =>
            {
                var target = BoundsIn(capsule, window);
                Assert.Contains(capsule, Assert.IsAssignableFrom<Visual>(window.InputHitTest(new Point(target.Center.X, target.Top + 1))).GetSelfAndVisualAncestors());
            });
            Assert.Equal(
                shell.Launchpad.Setups.Count - shell.Launchpad.OverflowCount,
                shell.Launchpad.Setups.Count(setup => Card(setup).IsEffectivelyVisible));
            var row = BoundsIn(Named(window, "WelcomeSetupRow"), window);
            Assert.True(row.Left >= composer.Left - 0.5 && row.Right <= composer.Right + 0.5, $"setups {row} overhang the composer {composer}");
            Assert.InRange(Math.Abs(row.Center.X - composer.Center.X), 0, 1);

            // The stack raises them above it, end-aligned with it, the nearest first and New starter last, over the chat;
            // the lit one among them wears its light.
            List<Button> Dial() => Named(window, "StarterDialItems").GetVisualDescendants().OfType<Button>()
                .Where(button => button.Classes.Contains("welcome-setup")).ToList();
            Tap(window, stack);
            Assert.True(shell.Launchpad.IsDialOpen);
            await SettleFramesAsync(window, frames: 30);
            var stackBounds = BoundsIn(stack, window);
            var dial = Dial();
            Assert.Equal<object?>(shell.Launchpad.Overflow, dial.Select(button => button.DataContext));
            Assert.Contains("active", dial.Single(button => ReferenceEquals(button.DataContext, shell.Launchpad.ActiveSetup)).Classes);
            var raised = dial.Select(button => BoundsIn(button, window)).ToList();
            Assert.All(raised, bounds =>
            {
                Assert.True(bounds.Bottom <= stackBounds.Top + 0.5, $"{bounds} isn't above the stack {stackBounds}");
                Assert.InRange(Math.Abs(bounds.Right - stackBounds.Right), 0, 1);
                Assert.True(bounds.Height >= 48);
            });
            Assert.Equal(raised.OrderByDescending(bounds => bounds.Top), raised);
            Assert.True(BoundsIn(Named(window, "StarterDialNewStarter"), window).Bottom <= raised[^1].Top + 0.5);
            var hit = Assert.IsAssignableFrom<Visual>(window.InputHitTest(raised[0].Center));
            Assert.True(ReferenceEquals(hit, dial[0]) || hit.GetVisualAncestors().Contains(dial[0]));

            // The scrim dims the chat and the row around the stack: its one hole is the stack's own capsule (its surface
            // 4 dp inside its 48 dp target), which reaches no starter on the row.
            var dialLayer = Named(window, "StarterDialLayer");
            var dim = Assert.IsType<Avalonia.Media.CombinedGeometry>(
                Assert.IsType<Avalonia.Controls.Shapes.Path>(Named(window, "StarterDialScrim")).Data);
            Assert.Equal(Avalonia.Media.GeometryCombineMode.Exclude, dim.GeometryCombineMode);
            var hole = Assert.IsType<Avalonia.Media.RectangleGeometry>(dim.Geometry2);
            Rect InLayer(Control control) => new Rect(control.Bounds.Size).TransformToAABB(control.TransformToVisual(dialLayer)!.Value);
            var capsule = InLayer(stack).Deflate(new Thickness(0, 4));
            Assert.True(Math.Abs(hole.Rect.X - capsule.X) < 0.5 && Math.Abs(hole.Rect.Y - capsule.Y) < 0.5
                        && Math.Abs(hole.Rect.Width - capsule.Width) < 0.5 && Math.Abs(hole.Rect.Height - capsule.Height) < 0.5,
                $"The scrim's hole {hole.Rect} isn't the stack's capsule {capsule}");
            Assert.Equal(capsule.Height / 2, hole.RadiusX, 1);
            Assert.All(shell.Launchpad.Setups.Where(setup => Card(setup).IsEffectivelyVisible),
                setup => Assert.False(hole.Rect.Intersects(InLayer(Card(setup))), $"{setup.Title} is left lit"));

            // A tap beside them folds them back.
            var layer = BoundsIn(dialLayer, window);
            window.MouseDown(new Point(layer.Left + 16, layer.Center.Y), MouseButton.Left);
            window.MouseUp(new Point(layer.Left + 16, layer.Center.Y), MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.False(shell.Launchpad.IsDialOpen);

            // A tap on one starts the chat there and folds them; with the row's room held by the kept starters, it waits
            // in the stack, which keeps its light.
            Tap(window, stack);
            await SettleFramesAsync(window, frames: 30);
            var nearest = Dial()[0];
            var fromDial = Assert.IsType<LaunchpadSetupItem>(nearest.DataContext);
            Tap(window, nearest);
            Assert.False(shell.Launchpad.IsDialOpen);
            Assert.Same(fromDial, shell.Launchpad.ActiveSetup);
            await SettleFramesAsync(window);
            Assert.False(Card(fromDial).IsEffectivelyVisible);
            Assert.Contains("active", stack.Classes);

            // A kept starter tapped on the row is lit there, and carries its ⋯, and only it.
            var picked = shell.Launchpad.Setups[0];
            Tap(window, Card(picked));
            await SettleFramesAsync(window);
            Assert.Same(picked, shell.Launchpad.ActiveSetup);
            Assert.DoesNotContain("active", stack.Classes);
            var more = setups.GetVisualDescendants().OfType<Button>()
                .Where(button => button.Classes.Contains("welcome-setup-more")).ToList();
            var shown = Assert.Single(more, button => button.IsEffectivelyVisible);
            Assert.Same(picked, shown.DataContext);
            Assert.True(shown.Bounds.Height >= 48);
            Tap(window, shown);
            Assert.True(shell.Launchpad.Editor.IsSheetOpen);
            Assert.Same(picked, shell.Launchpad.Editor.Starter);
            shell.Launchpad.Editor.IsSheetOpen = false;

            // Holding another opens its sheet without starting the chat there.
            var held = Card(shell.Launchpad.Setups.First(setup => setup != picked && Card(setup).IsEffectivelyVisible));
            Assert.True(InputElement.GetIsHoldingEnabled(held));
            var centre = held.TranslatePoint(new Point(held.Bounds.Width / 2, held.Bounds.Height / 2), window)!.Value;
            window.MouseDown(centre, MouseButton.Left);
            held.RaiseEvent((HoldingRoutedEventArgs)Activator.CreateInstance(
                typeof(HoldingRoutedEventArgs),
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
                binder: null, [HoldingState.Started, new Point(20, 20), PointerType.Touch, null], culture: null)!);
            window.MouseUp(centre, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.True(shell.Launchpad.Editor.IsSheetOpen);
            Assert.Same(held.DataContext, shell.Launchpad.Editor.Starter);
            Assert.Same(picked, shell.Launchpad.ActiveSetup);
            shell.Launchpad.Editor.IsSheetOpen = false;

            // A project picked in the composer shows dashed on the row, its pin in reach; its face opens the new starter
            // sheet, the starter's sheet filled from the draft, with its place to choose and Add at its foot.
            shell.Chat.OpenContextPickerCommand.Execute("Project");
            shell.Chat.PickContextOptionCommand.Execute(shell.Chat.ContextOptions.Single(option => option.Name == "Travel"));
            await SettleFramesAsync(window);
            Assert.True(Named(window, "WelcomeDraftChip").IsEffectivelyVisible);
            Assert.True(Named(window, "WelcomeKeepDraft").Bounds.Height >= 48);
            row = BoundsIn(Named(window, "WelcomeSetupRow"), window);
            Assert.True(row.Left >= composer.Left - 0.5 && row.Right <= composer.Right + 0.5, $"setups {row} overhang the composer {composer}");
            Tap(window, Named(window, "WelcomeDraftSetup"));
            await SettleFramesAsync(window, frames: 30);
            Assert.True(shell.Launchpad.Editor.IsSheetOpen);
            Assert.True(shell.Launchpad.Editor.IsNew);
            var startsIn = Named(window, "LaunchpadStarterPlace");
            Assert.True(startsIn.IsEffectivelyVisible);
            Assert.True(startsIn.Bounds.Height >= 48);
            Assert.False(Named(window, "LaunchpadStarterRemove").IsEffectivelyVisible);
            Assert.False(Named(window, "LaunchpadStarterKeep").IsEffectivelyVisible);
            var add = Named(window, "LaunchpadAddStarter");
            Assert.True(add.IsEffectivelyVisible);
            Assert.True(add.Bounds.Height >= 48);

            // Starts in turns the sheet to its places, Just chat first; a tap on one turns it back, starting there.
            Tap(window, startsIn);
            await SettleFramesAsync(window);
            Assert.True(Named(window, "LaunchpadStarterPlaces").IsEffectivelyVisible);
            Assert.False(Named(window, "LaunchpadStarterName").IsEffectivelyVisible);
            var justChat = Named(window, "LaunchpadPlaceJustChat");
            Assert.True(justChat.IsEffectivelyVisible);
            Assert.True(BoundsIn(justChat, window).Bottom <= BoundsIn(Named(window, "LaunchpadPlaceProjects"), window).Top);
            var codingLumi = Named(window, "LaunchpadPlaceAgents").GetVisualDescendants().OfType<Button>().Single();
            Assert.True(codingLumi.Bounds.Height >= 48);
            Tap(window, codingLumi);
            await SettleFramesAsync(window);
            Assert.False(shell.Launchpad.Editor.IsChoosingPlace);
            Assert.True(Named(window, "LaunchpadStarterName").IsEffectivelyVisible);
            Assert.Equal("Coding Lumi", shell.Launchpad.Editor.Starter.PlaceTitle);
            Tap(window, startsIn);
            await SettleFramesAsync(window);
            Tap(window, justChat.GetVisualDescendants().OfType<Button>().First());
            await SettleFramesAsync(window);
            Assert.False(shell.Launchpad.Editor.IsChoosingPlace);
            Assert.True(shell.Launchpad.Editor.Starter.IsJustChat);
            shell.Launchpad.Editor.IsSheetOpen = false;

            // With room for every starter, a round + ends the row instead of the stack.
            shell.Launchpad.Setups.Single(setup => setup.Title == "Just chat").SelectCommand.Execute(null);
            Layout(window, shell, 984, 1092);
            await SettleFramesAsync(window);
            Assert.False(shell.Launchpad.HasOverflow);
            Assert.All(shell.Launchpad.Setups, setup => Assert.True(Card(setup).IsEffectivelyVisible));
            var plus = Named(window, "WelcomeNewStarter");
            Assert.True(plus.IsEffectivelyVisible);
            Assert.True(plus.Bounds.Height >= 48);
            Tap(window, plus);
            Assert.True(shell.Launchpad.Editor.IsSheetOpen);
            Assert.True(shell.Launchpad.Editor.IsNew);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Launchpad_StarterCanBeTappedInAnotherNewChatAfterSending(bool sendTimedOut)
    {
        var chatId = Guid.NewGuid();
        const string message = "A message from the first starter";
        await using var desktop = new FakeLumiDesktop
        {
            Snapshot = new RemoteSnapshot
            {
                Settings = MobileLaunchpadTests.Catalogs(),
                Library = MobileLaunchpadTests.Library()
            },
            CommandResultFactory = command =>
            {
                if (command?.Action != RemoteProtocol.Actions.SendMessage)
                    return new RemoteCommandResult { Ok = true };

                return sendTimedOut
                    ? new RemoteCommandResult { IsTimeout = true, Error = "Send acknowledgement timed out" }
                    : new RemoteCommandResult { Ok = true, ChatId = chatId };
            },
            Transcript = new RemoteTranscript
            {
                ChatId = chatId,
                Revision = 1,
                TotalRawMessageCount = 1,
                WindowEndMessageIndex = 1,
                Turns = [new() { Id = "turn", Items = [new() { Id = "user", Kind = RemoteProtocol.ItemKinds.User, Text = message }] }],
                Status = new RemoteChatStatus { ChatId = chatId, IsBusy = true, IsStreaming = true }
            }
        };
        desktop.Snapshot.Settings.NewChat = MobileLaunchpadTests.Experience();
        desktop.Start();

        await RunAsync(async (shell, window) =>
        {
            shell.Connect.ManualAddress = desktop.BaseUrl;
            await shell.Connect.ConnectManuallyCommand.ExecuteAsync(null);
            shell.Connect.PairingCode = "123456";
            await shell.Connect.SubmitCodeCommand.ExecuteAsync(null);
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!shell.Launchpad.IsSupported && DateTime.UtcNow < deadline)
                await Task.Delay(20);
            Assert.True(shell.Launchpad.IsSupported);
            Layout(window, shell, 412, 892);
            shell.IsDrawerOpen = false;
            await SettleFramesAsync(window);

            Button Card(string title) => Named(window, "WelcomeSetups").GetVisualDescendants().OfType<Button>()
                .Single(button => button.Name == "StartSetupCard" && button.DataContext is LaunchpadSetupItem setup && setup.Title == title);

            Tap(window, Card("UI dev"));
            Assert.Equal("UI dev", shell.Launchpad.ActiveSetup?.Title);
            shell.Chat.PromptText = message;
            Pump(window);
            var send = Named(window, "Composer").GetVisualDescendants().OfType<Button>()
                .Single(button => button.Name == "PART_SendButton");
            Tap(window, send);
            await shell.Chat.SendCommand.ExecutionTask!.WaitAsync(TimeSpan.FromSeconds(10));
            if (sendTimedOut)
            {
                Assert.Equal(Guid.Empty, shell.Chat.ChatId);
                Assert.False(shell.Chat.IsWorking);
                Assert.Equal(message, shell.Chat.PromptText);
                Assert.False(shell.Chat.CanChangeProjectSelection);
            }
            else
            {
                deadline = DateTime.UtcNow.AddSeconds(10);
                while (!shell.Chat.IsStreaming && DateTime.UtcNow < deadline)
                    await Task.Delay(20);
                Assert.Equal(chatId, shell.Chat.ChatId);
                Assert.True(shell.Chat.IsStreaming);
            }
            Assert.False(Card("UI dev").IsEffectivelyEnabled);

            Tap(window, Named(window, "MenuButton"));
            await SettleFramesAsync(window, frames: 30);
            Tap(window, Named(window, "DrawerNewChatButton"));
            await SettleFramesAsync(window, frames: 30);
            Assert.Equal(Guid.Empty, shell.Chat.ChatId);
            Assert.Empty(shell.Chat.PromptText);

            var next = Card("Fixes");
            Assert.True(next.IsEffectivelyVisible);
            Assert.True(next.IsEffectivelyEnabled);
            Tap(window, next);
            Assert.Equal("Fixes", shell.Launchpad.ActiveSetup?.Title);
            Assert.True(shell.Chat.UseWorktree);
        });
    }

    /// <summary>Runs layout, the dispatcher and render frames, so posted work and frame-driven glides finish.</summary>
    private static async Task SettleFramesAsync(Window window, int frames = 12)
    {
        for (var frame = 0; frame < frames; frame++)
        {
            Pump(window);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(16);
        }
        Pump(window);
    }

    /// <summary>The greeting keeps the desktop's accent on the user's name.</summary>
    [Fact]
    public async Task NewChatWelcome_AccentsTheUsersName()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            shell.UserName = "Adir";
            Layout(window, shell, 412, 892);
            shell.ApplyNewChatExperience(new RemoteNewChatExperience { Greeting = "Working late, Adir?" });
            Pump(window);

            var greeting = Assert.IsType<TextBlock>(Named(window, "GreetingText"));
            var runs = greeting.Inlines!.OfType<Avalonia.Controls.Documents.Run>().ToList();
            Assert.Equal("Working late, |Adir|?", string.Join("|", runs.Select(run => run.Text)));
            Assert.True(window.TryFindResource("Brush.AccentText", window.ActualThemeVariant, out var accent));
            Assert.Equal(
                Assert.IsAssignableFrom<ISolidColorBrush>(accent).Color,
                Assert.IsAssignableFrom<ISolidColorBrush>(runs[1].Foreground).Color);
            Assert.False(runs[0].IsSet(Avalonia.Controls.Documents.TextElement.ForegroundProperty));
            Assert.False(runs[2].IsSet(Avalonia.Controls.Documents.TextElement.ForegroundProperty));
        });
    }

    /// <summary>
    /// A short screen keeps what the user acts on: the greeting, the starters and the setups stay, and
    /// Lumi's mark gives up its room. A tall one shows the mark.
    /// </summary>
    [Fact]
    public async Task NewChatWelcome_LetsTheMarkGoOnAShortScreen()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            Layout(window, shell, 412, 892);
            ApplyDesktopWelcome(shell);
            Pump(window);
            Pump(window);
            var mark = Named(window, "WelcomeMark");
            Assert.True(mark.IsEffectivelyVisible);
            Assert.Same(LumiAppIcon.Image, mark.GetVisualDescendants().OfType<Image>().Single().Source);

            Layout(window, shell, 412, 540);
            Pump(window);
            Pump(window);
            Assert.True(shell.IsWelcomeVisible);
            Assert.False(mark.IsEffectivelyVisible);
            Assert.True(Named(window, "GreetingText").IsEffectivelyVisible);
            Assert.True(Named(window, "WelcomeStarters").IsEffectivelyVisible);
            Assert.True(Named(window, "WelcomeSetups").IsEffectivelyVisible);

            Layout(window, shell, 412, 892);
            Pump(window);
            Pump(window);
            Assert.True(mark.IsEffectivelyVisible);
        });
    }

    /// <summary>On the welcome, Lumi's presence gathers behind its mark and the greeting.</summary>
    [Fact]
    public async Task NewChatWelcome_GathersThePresenceBehindTheGreeting()
    {
        await RunAsync(async (shell, window) =>
        {
            Pair(shell);
            Layout(window, shell, 412, 892);
            ApplyDesktopWelcome(shell);
            Pump(window);
            await Task.Delay(500);
            Pump(window);

            var presence = window.GetVisualDescendants().OfType<StrataPresence>().Single();
            var hero = Named(window, "WelcomeHero");
            var anchor = hero.TranslatePoint(new Point(hero.Bounds.Width / 2, hero.Bounds.Height / 2), presence)!.Value;
            Assert.InRange(Math.Abs(presence.FocusPoint.Y - anchor.Y / presence.Bounds.Height), 0, 0.03);
            Assert.InRange(Math.Abs(presence.FocusPoint.X - anchor.X / presence.Bounds.Width), 0, 0.03);
        });
    }

    /// <summary>
    /// Effort is an ordered scale, so it gets a slider. Its bounds come from what the model actually
    /// supports, which on a not-yet-created chat has to come from the catalog rather than a status.
    /// </summary>
    [Fact]
    public async Task EffortSlider_TracksTheModelsOwnLevels()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            Layout(window, shell, 412, 892);

            shell.Chat.ApplyCatalogs(new RemoteSettings
            {
                AvailableModels = ["auto", "claude-opus-5"],
                ModelReasoningEfforts = ["claude-opus-5=low,medium,high"]
            });

            // "auto" supports none, so the settings row explains the limitation instead of the
            // entire run-settings entry disappearing.
            shell.Chat.Model = "auto";
            Pump(window);
            Assert.False(shell.Chat.HasQualityLevels);
            shell.Chat.OpenRunSettingsSheetCommand.Execute(null);
            Pump(window);
            Assert.False(Named(window, "RunSettingsEffortButton").IsEnabled);
            shell.Chat.IsRunSettingsSheetOpen = false;
            Pump(window);

            shell.Chat.Model = "claude-opus-5";
            Pump(window);

            Assert.True(shell.Chat.HasQualityLevels);
            shell.Chat.OpenRunSettingsSheetCommand.Execute(null);
            Pump(window);
            Assert.True(Named(window, "RunSettingsEffortButton").IsEnabled);
            shell.Chat.IsRunSettingsSheetOpen = false;
            Pump(window);
            Assert.Equal(2, shell.Chat.EffortMax);

            // An OPEN chat must offer them too. The desktop only reports levels for the chat it
            // currently has active, so a chat opened from the list arrived with none and the pill
            // stayed hidden — but which efforts exist is a property of the model, not the chat.
            shell.Chat.Reset(Guid.NewGuid(), "Existing");
            shell.Chat.Model = "claude-opus-5";
            Pump(window);

            Assert.True(shell.Chat.HasQualityLevels, "an existing chat must offer its model's efforts too");

            // Dragging the slider selects by position, and the label follows.
            shell.Chat.EffortIndex = 2;
            Assert.Equal("high", shell.Chat.Quality);
            Assert.Equal("High", shell.Chat.EffortLabel);

            shell.Chat.OpenEffortSheetCommand.Execute(null);
            Pump(window);
            var sheet = window.GetVisualDescendants().OfType<StrataBottomSheet>()
                .Single(s => s.Name == "EffortSheet");
            Assert.True(sheet.IsOpen);
            Assert.True(
                Named(window, "EffortSlider").IsFocused,
                "the slider must own focus while its modal sheet is open");
        });
    }

    [Fact]
    public async Task NewChat_CanChooseContextWindowBeforeFirstSend()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            Layout(window, shell, 412, 892);
            shell.Chat.ApplyCatalogs(new RemoteSettings
            {
                PreferredModel = "claude-opus-5",
                AvailableModels = ["claude-opus-5"],
                ModelDisplayNames = ["claude-opus-5=Claude Opus 5"],
                ModelReasoningEfforts = ["claude-opus-5=low,medium,high"],
                ModelContextWindowTiers = ["claude-opus-5=Default,Long context"]
            });

            Assert.Equal(Guid.Empty, shell.Chat.ChatId);
            Assert.True(shell.Chat.HasQualityLevels);
            Assert.True(shell.Chat.HasContextWindowTiers);

            shell.Chat.OpenRunSettingsSheetCommand.Execute(null);
            Pump(window);
            Assert.True(Named(window, "RunSettingsEffortButton").IsEnabled);
            Assert.True(Named(window, "RunSettingsContextButton").IsEnabled);

            shell.Chat.OpenContextFromRunSettingsCommand.Execute(null);
            Pump(window);
            Assert.True(
                window.GetVisualDescendants().OfType<StrataBottomSheet>()
                    .Single(sheet => sheet.Name == "ContextSheet")
                    .IsOpen);
            Assert.Equal(["Default", "Long context"], shell.Chat.ContextWindowTiers);

            shell.Chat.PickContextTierCommand.Execute("Long context");
            Assert.Equal("Long context", shell.Chat.ContextWindowTier);
        });
    }

    /// <summary>
    /// After tapping send, the progress indicator must be ON SCREEN — not merely visible somewhere
    /// in the scroll content.
    ///
    /// <para>The indicator lives at the end of the transcript, so in a conversation long enough to
    /// scroll it sits below the fold. If the viewport does not follow, the user taps send and sees
    /// absolutely nothing change until the server's reply eventually pushes the view down, which
    /// reads as a long delay even though the view model flipped instantly.</para>
    /// </summary>
    [Fact]
    public async Task Sending_BringsTheProgressIndicatorIntoTheViewport()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);

            // A conversation tall enough that the tail is well below the fold.
            var transcript = new RemoteTranscript { ChatId = shell.Chat.ChatId, Title = "Long", Revision = 1 };
            for (var i = 0; i < 40; i++)
            {
                transcript.Turns.Add(new RemoteTranscriptTurn
                {
                    Items =
                    [
                        new RemoteTranscriptItem { Kind = "user", Text = $"question {i}" },
                        new RemoteTranscriptItem { Kind = "assistant", Text = $"answer {i}" }
                    ]
                });
            }

            shell.Chat.ApplyTranscript(transcript);
            Pump(window);

            // Scroll away from the tail, the way someone re-reading earlier context would.
            var scroller = window.GetVisualDescendants().OfType<ScrollViewer>()
                .First(s => s.GetVisualDescendants().Any(d => d.Equals(Named(window, "Transcript"))));
            scroller.Offset = new Vector(0, 0);
            Pump(window);

            shell.Chat.PromptText = "new optimistic message";
            shell.Chat.SendCommand.Execute(null);
            Pump(window);

            // The headless shell has no desktop transport, so its send fails immediately after the
            // local submission signal. Reapply the server's working status to keep the real progress
            // state visible while verifying the viewport chosen by that explicit local send.
            shell.Chat.ApplyStatus(new RemoteChatStatus
            {
                ChatId = shell.Chat.ChatId,
                IsBusy = true
            });
            Pump(window);

            var indicator = Named(window, "ChatTyping");
            Assert.True(indicator.IsVisible, "the indicator should be shown while Lumi is working");

            // Its position in the window is what the user actually experiences.
            var topLeft = indicator.TranslatePoint(new Point(0, 0), window);
            Assert.NotNull(topLeft);

            var y = topLeft!.Value.Y;
            Assert.True(
                y >= 0 && y <= window.Height,
                $"the progress indicator is off-screen at y={y:F0} in a {window.Height:F0}px window — "
                + "the user would see nothing happen after tapping send");

        });
    }

    /// <summary>
    /// The theme picker is three segments wide. In a side-by-side settings row that leaves the
    /// description a few words per line, which is exactly the "shrunken desktop" look. Stacking puts
    /// the control on its own full-width line under the labels.
    /// </summary>
    [Fact]
    public async Task ThemeSetting_StacksItsControlBelowTheLabelsAtFullWidth()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            Layout(window, shell, 412, 892);

            shell.ShowPageCommand.Execute("Settings");
            shell.OpenSettingsSectionCommand.Execute("Appearance");
            Pump(window);

            var options = Named(window, "ThemeOptions");
            var labels = window.GetVisualDescendants().OfType<TextBlock>()
                .First(t => t.Text == "Theme");

            // Below, not beside.
            var optionsTop = options.TranslatePoint(new Point(0, 0), window)!.Value.Y;
            var labelBottom = labels.TranslatePoint(new Point(0, labels.Bounds.Height), window)!.Value.Y;
            Assert.True(
                optionsTop >= labelBottom,
                $"theme options start at y={optionsTop:F0} but the label still runs to y={labelBottom:F0}");

            // And it uses the row, rather than being squeezed into a right-hand column.
            Assert.True(
                options.Bounds.Width > 260,
                $"theme options only got {options.Bounds.Width:F0}px of a {window.Width:F0}px screen");

            // Every segment stays a real touch target.
            foreach (var name in new[] { "ThemeSystemButton", "ThemeLightButton", "ThemeDarkButton" })
            {
                var b = Named(window, name);
                Assert.True(b.Bounds.Height >= 44, $"{name} is only {b.Bounds.Height:F0}px tall");
            }
        });
    }

    [Fact]
    public async Task CompactWidth_TheChatGetsTheWholeSurface()
    {
        await Run((shell, window) =>
        {
            Pair(shell);
            OpenChat(shell);
            Layout(window, shell, 412, 892);

            // No rail, no tab bar, no list column: on a phone the conversation owns every pixel.
            var chat = Named(window, "ChatSurface");
            Assert.True(chat.Bounds.Width > 400, $"chat was {chat.Bounds.Width}px wide, expected full width");
        });
    }
}
