using System.Runtime.ExceptionServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Models;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Views;
using Lumi.Remote.Protocol;
using Xunit;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.Tests;

/// <summary>Sub-chats on the phone as the PC nests them: in the chat list, in a chat's actions, and in an open sub-chat.</summary>
[Collection("Headless mobile UI")]
public sealed class MobileSubChatTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;

    [Fact]
    public void SubChatsNestUnderTheirParent_NewestFirst_WhereverTheirRowsArrived_WhileSearchListsThemAlone()
    {
        var parent = Row("Plan the release", -600);
        var older = SubChat("Draft notes", parent, -500);
        var fresh = SubChat("Check the build", parent, -1);
        var other = Row("Groceries", -2);
        using var list = new ChatListViewModel(new CommandSink());
        // A push puts a new sub-chat at the top of its group, away from its parent.
        list.Apply([Group("Today", fresh, other), Group("Yesterday", parent, older)]);

        Assert.Equal(["Groceries", "Plan the release", "Check the build", "Draft notes"], Titles(list));
        var rows = Rows(list);
        Assert.False(rows[0].IsNested);
        Assert.Equal(0, rows[0].NestedSubChatCount);
        Assert.Equal(2, rows[1].NestedSubChatCount);
        Assert.True(rows[2].IsNested);
        Assert.False(rows[2].IsLastSubChat);
        Assert.True(rows[3].IsNested);
        Assert.True(rows[3].IsLastSubChat);

        list.SearchText = "the";
        Assert.Equal(["Check the build", "Plan the release"], Titles(list));
        Assert.All(Rows(list), row => Assert.False(row.IsNested));
        Assert.Equal(0, Rows(list)[1].NestedSubChatCount);
        Assert.Equal("Plan the release", Rows(list)[0].ParentChatTitle);
    }

    [Fact]
    public void FoldingAParent_HidesItsSubChats_AndItsPillWearsTheirMostUrgentDot()
    {
        var parent = Row("Plan the release", -10);
        var first = SubChat("Check the build", parent, -1);
        var second = SubChat("Draft notes", parent, -5);
        using var list = new ChatListViewModel(new CommandSink());
        list.Apply([Group("Today", parent, first, second)]);
        var parentRow = Rows(list)[0];

        list.ToggleSubChatsCommand.Execute(parentRow);
        Assert.Equal(["Plan the release"], Titles(list));
        Assert.True(parentRow.AreSubChatsFolded);
        Assert.Equal(2, parentRow.NestedSubChatCount);
        Assert.Equal(ChatListState.Idle, parentRow.CollapsedSubChatState);

        // Out of sight, a sub-chat at work shows on the pill, and one waiting on the user outranks it.
        list.SetRunning(first.Id, true);
        Assert.Equal(ChatListState.Working, parentRow.CollapsedSubChatState);
        list.SetAwaitingUser(second.Id, isAwaitingInput: true, replyAwaitsInput: false);
        Assert.Equal(ChatListState.NeedsYouNow, parentRow.CollapsedSubChatState);

        // Opening a sub-chat folded away (from a notification, say) unfolds its family, as on the PC.
        list.SelectedChatId = second.Id;
        Assert.Equal(["Plan the release", "Check the build", "Draft notes"], Titles(list));
        Assert.True(Rows(list)[2].IsSelected);
        Assert.Equal(ChatListState.Idle, parentRow.CollapsedSubChatState);

        // Folded around the open chat, the pill is tinted, to say where it went.
        list.ToggleSubChatsCommand.Execute(parentRow);
        Assert.True(parentRow.HoldsActiveSubChat);
        list.SelectedChatId = parent.Id;
        Assert.False(parentRow.HoldsActiveSubChat);

        list.ToggleSubChatsCommand.Execute(parentRow);
        Assert.Equal(["Plan the release", "Check the build", "Draft notes"], Titles(list));
        Assert.False(parentRow.AreSubChatsFolded);
        Assert.Equal(ChatListState.Idle, parentRow.CollapsedSubChatState);
    }

    [Fact]
    public void SendingInASubChat_BringsItsFamilyToTheTop()
    {
        var parent = Row("Plan the release", -1500);
        var sub = SubChat("Draft notes", parent, -1490);
        var recent = Row("Groceries", -1);
        using var list = new ChatListViewModel(new CommandSink());
        list.Apply([Group("Today", recent), Group("Yesterday", parent, sub)]);

        list.PromoteChat(new RemoteChat { Id = sub.Id, Title = sub.Title, IsRunning = true });

        Assert.Equal(["Plan the release", "Draft notes", "Groceries"], Titles(list));
        Assert.True(Rows(list)[1].IsNested);
        Assert.Equal("Today", Assert.Single(list.Groups).Label);
    }

    [Fact]
    public async Task ChatActions_StartASubChatInTheFamily_MoveOneUp_AndDeleteAParentWithTheSubChatsTheyNamed()
    {
        // The PC's list, which answers each action as the PC would.
        var parent = Row("Plan the release", -10);
        parent.SubChatCount = 2;
        var first = SubChat("Check the build", parent, -1);
        var second = SubChat("Draft notes", parent, -5);
        var created = Guid.NewGuid();
        List<RemoteChat> listed = [parent, first, second];
        await using var desktop = new FakeLumiDesktop();
        desktop.Snapshot.Chats.Groups = [Group("Today", [.. listed])];
        desktop.CommandResultFactory = command =>
        {
            switch (command?.Action)
            {
                case RemoteProtocol.Actions.CreateSubChat:
                    var subChat = SubChat("New sub-chat", parent, 0);
                    subChat.Id = created;
                    listed.Insert(1, subChat);
                    parent.SubChatCount++;
                    break;
                case RemoteProtocol.Actions.PromoteSubChat:
                    second.ParentChatId = null;
                    second.ParentChatTitle = null;
                    parent.SubChatCount--;
                    break;
            }

            desktop.ChatCatalog = [Group("Today", [.. listed])];
            return new RemoteCommandResult
            {
                Ok = true,
                ChatId = command?.Action == RemoteProtocol.Actions.CreateSubChat ? created : command?.GetGuid("chatId"),
                RemovedChatIds = command?.Action == RemoteProtocol.Actions.DeleteChat ? [parent.Id, created, first.Id] : null
            };
        };
        desktop.Capabilities.Add(RemoteProtocol.Capabilities.SubChatsV1);
        desktop.Start();
        await using var shell = new MobileShellViewModel(store: new MemoryStore(), post: action => action());
        await PairAsync(shell, desktop);
        await WaitUntilAsync(() => shell.ChatList.FindChat(second.Id) is { IsNested: true });

        // A sub-chat's actions: no pin, a way out of its family, and a new sub-chat beside it.
        shell.OpenChatActionsCommand.Execute(shell.ChatList.FindChat(first.Id));
        Assert.False(shell.CanPinActionChat);
        Assert.True(shell.CanPromoteActionChat);
        Assert.True(shell.CanStartSubChatFromActionChat);
        await shell.StartSubChatFromActionChatCommand.ExecuteAsync(null);

        var start = Assert.Single(Received(desktop, RemoteProtocol.Actions.CreateSubChat));
        Assert.Equal(first.Id, start.GetGuid("chatId"));
        Assert.False(shell.IsChatActionsOpen);
        // It opens at once, nested under the root parent, and the open sub-chat names that parent.
        Assert.Equal(created, shell.ChatList.SelectedChatId);
        await WaitUntilAsync(() => shell.Chat.ChatId == created && shell.ChatList.FindChat(created) is { IsNested: true });
        Assert.Equal(3, shell.ChatList.FindLoadedChat(parent.Id)!.SubChatCount);
        Assert.True(shell.IsOpenChatSubChat);
        Assert.Equal("Plan the release", shell.OpenChatParentTitle);
        Assert.Equal(Strings.Get("SubChatOf", "Plan the release"), shell.OpenChatParentLabel);
        Assert.False(shell.CanPinOpenChat);
        Assert.True(shell.CanPromoteOpenChat);
        // The new sub-chat exists already, so it never asks the PC for setups, and says nothing of updating it.
        Assert.False(shell.ShowsSetupsUpdateNote);

        shell.OpenParentChatCommand.Execute(null);
        Assert.Equal(parent.Id, shell.ChatList.SelectedChatId);

        // A message another chat sent opens that chat, when the PC says which one it was.
        RemoteTranscriptItem Sent(Guid? sender) => new()
        {
            Id = "u1", Kind = RemoteProtocol.ItemKinds.User, Text = "Check it", Author = RemoteChatSender.AuthorFor("Second"), LinkedChatId = sender
        };
        var handoff = new UserTurnItemViewModel(Sent(null), new MessageSource { OpenChat = (id, _) => shell.OpenLinkedChat(id) });
        Assert.False(handoff.Sender!.CanOpen);
        Assert.Equal(parent.Id, shell.ChatList.SelectedChatId);
        handoff.Update(Sent(second.Id));
        handoff.Sender.OpenCommand!.Execute(null);
        Assert.Equal(second.Id, shell.ChatList.SelectedChatId);
        shell.OpenLinkedChat(parent.Id);

        shell.OpenChatActionsCommand.Execute(shell.ChatList.FindChat(second.Id));
        await shell.PromoteActionChatCommand.ExecuteAsync(null);
        var promote = Assert.Single(Received(desktop, RemoteProtocol.Actions.PromoteSubChat));
        Assert.Equal(second.Id, promote.GetGuid("chatId"));
        Assert.Null(shell.ChatList.FindLoadedChat(second.Id)!.ParentChatId);
        Assert.False(shell.ChatList.FindChat(second.Id)!.IsNested);

        // Deleting the parent names its sub-chats, and tells the PC how many it named.
        shell.OpenChatActionsCommand.Execute(shell.ChatList.FindChat(parent.Id));
        Assert.True(shell.CanPinActionChat);
        Assert.False(shell.CanPromoteActionChat);
        shell.DeleteActionChatCommand.Execute(null);
        Assert.Equal(Strings.Get("DeleteChatWithSubChatsWarning", 2), shell.ChatDeleteWarning);
        await shell.ConfirmDeleteActionChatCommand.ExecuteAsync(null);
        var delete = Assert.Single(Received(desktop, RemoteProtocol.Actions.DeleteChat));
        Assert.Equal(parent.Id, delete.GetGuid("chatId"));
        Assert.Equal("2", delete.Get("subChatCount"));
        Assert.False(shell.IsChatActionsOpen);
        // The open parent went with it.
        Assert.Equal(Guid.Empty, shell.Chat.ChatId);
    }

    [Fact]
    public async Task DeletingAParent_TakesTheSubChatsItsConfirmationCounted_AndLetsGoOfOnlyWhatThePCDeleted()
    {
        var parent = Row("Plan the release", -10);
        parent.SubChatCount = 1;
        var child = SubChat("Check the build", parent, -1);
        // Moved to the top level on the PC, but too old for the PC's pushes to bring back: the phone still nests it.
        var moved = SubChat("Draft notes", parent, -5);
        var startedSince = Guid.NewGuid();
        var alsoSince = Guid.NewGuid();
        await using var desktop = new FakeLumiDesktop();
        desktop.Snapshot.Chats.Groups = [Group("Today", parent, child, moved)];
        desktop.Capabilities.Add(RemoteProtocol.Capabilities.SubChatsV1);
        // By the time the user confirms, the PC holds three sub-chats: the one shown and two started since.
        desktop.CommandResultFactory = command => command switch
        {
            { Action: RemoteProtocol.Actions.DeleteChat } delete when delete.Get("subChatCount") == "3" =>
                new RemoteCommandResult { Ok = true, ChatId = parent.Id, RemovedChatIds = [parent.Id, child.Id, startedSince, alsoSince] },
            { Action: RemoteProtocol.Actions.DeleteChat } =>
                new RemoteCommandResult { Ok = false, Error = "The sub-chats changed.", ChatId = parent.Id, SubChatCount = 3 },
            _ => new RemoteCommandResult { Ok = true, ChatId = command?.GetGuid("chatId") }
        };
        desktop.Start();
        await using var shell = new MobileShellViewModel(store: new MemoryStore(), post: action => action());
        await PairAsync(shell, desktop);
        await WaitUntilAsync(() => shell.ChatList.FindChat(moved.Id) is { IsNested: true });
        shell.ChatList.OpenChatCommand.Execute(shell.ChatList.FindChat(moved.Id));
        await WaitUntilAsync(() => shell.Chat.ChatId == moved.Id);

        shell.OpenChatActionsCommand.Execute(shell.ChatList.FindChat(parent.Id));
        shell.DeleteActionChatCommand.Execute(null);
        Assert.Equal(Strings.Get("DeleteChatWithSubChatWarning"), shell.ChatDeleteWarning);

        // A push brings one of them to the row; the open confirmation still says what the user read...
        shell.ActionChat!.SubChatCount = 2;
        Assert.Equal(Strings.Get("DeleteChatWithSubChatWarning"), shell.ChatDeleteWarning);
        // ...and asks the PC for only that, which it refuses, saying how many there are now, which the confirmation
        // then says: the PC's count, as the list may be behind.
        await shell.ConfirmDeleteActionChatCommand.ExecuteAsync(null);
        Assert.Equal("1", Received(desktop, RemoteProtocol.Actions.DeleteChat)[^1].Get("subChatCount"));
        Assert.True(shell.IsChatActionsOpen);
        Assert.Equal("The sub-chats changed.", shell.ChatActionError);
        Assert.Equal(Strings.Get("DeleteChatWithSubChatsWarning", 3), shell.ChatDeleteWarning);

        await shell.ConfirmDeleteActionChatCommand.ExecuteAsync(null);
        Assert.Equal("3", Received(desktop, RemoteProtocol.Actions.DeleteChat)[^1].Get("subChatCount"));
        Assert.False(shell.IsChatActionsOpen);
        // The phone lets go of the chats the PC deleted, not of one it still nested under the parent.
        Assert.Equal(moved.Id, shell.Chat.ChatId);
    }

    [Fact]
    public async Task ASubChatOpenedFromSearch_KeepsItsFamily_ThoughTheListNeverLoadedIt()
    {
        var parent = Row("Plan the release", -6000);
        var sub = SubChat("Draft notes", parent, -5000);
        var moving = SubChat("Check the build", parent, -5500);
        var groceries = Row("Groceries", -1);
        var created = Guid.NewGuid();
        await using var desktop = new FakeLumiDesktop();
        // The list's pages hold none of the family: only search reaches it.
        desktop.Snapshot.Chats.Groups = [Group("Today", groceries)];
        desktop.Capabilities.Add(RemoteProtocol.Capabilities.SubChatsV1);
        desktop.CommandResultFactory = command =>
        {
            if (command?.Action != RemoteProtocol.Actions.CreateSubChat)
                return new RemoteCommandResult { Ok = true, ChatId = command?.GetGuid("chatId") };

            // As the PC then lists it: the family comes up whole, the new sub-chat first under its parent.
            var createdRow = SubChat("New sub-chat", parent, 0);
            createdRow.Id = created;
            desktop.ChatCatalog = [Group("Today", parent, createdRow, sub, groceries)];
            return new RemoteCommandResult { Ok = true, ChatId = created };
        };
        desktop.Start();
        await using var shell = new MobileShellViewModel(store: new MemoryStore(), post: action => action());
        await PairAsync(shell, desktop);
        shell.SearchChatList.Apply([Group("Older", sub, moving)]);

        shell.SearchChatList.OpenChatCommand.Execute(shell.SearchChatList.FindChat(moving.Id));
        await WaitUntilAsync(() => shell.Chat.ChatId == moving.Id);
        Assert.True(shell.IsOpenChatSubChat);
        Assert.Equal("Plan the release", shell.OpenChatParentTitle);
        Assert.False(shell.CanPinOpenChat);
        // Moved to the top level, it stops naming a parent at once.
        await shell.PromoteOpenChatCommand.ExecuteAsync(null);
        Assert.False(shell.IsOpenChatSubChat);
        Assert.True(shell.CanPinOpenChat);

        desktop.Transcript = new RemoteTranscript { ChatId = sub.Id, Title = sub.Title, Revision = 1 };
        shell.SearchChatList.OpenChatCommand.Execute(shell.SearchChatList.FindChat(sub.Id));
        await WaitUntilAsync(() => shell.Chat.ChatId == sub.Id && !shell.Chat.IsLoading);
        Assert.True(shell.CanPromoteOpenChat);
        // Sending in it lists it with its family, so its header still names its parent.
        shell.Chat.PromptText = "Next step";
        await shell.Chat.SendCommand.ExecuteAsync(null);
        Assert.Contains(Received(desktop, RemoteProtocol.Actions.SendMessage), command => command.GetGuid("chatId") == sub.Id);
        Assert.Equal(parent.Id, shell.ChatList.FindLoadedChat(sub.Id)!.ParentChatId);
        Assert.Equal("Plan the release", shell.OpenChatParentTitle);
        // A new sub-chat from it starts under the same parent, as the PC makes it.
        await shell.StartSubChatFromOpenChatCommand.ExecuteAsync(null);
        Assert.Equal(parent.Id, shell.ChatList.FindLoadedChat(created)!.ParentChatId);
        await WaitUntilAsync(() => shell.Chat.ChatId == created);
        Assert.Equal("Plan the release", shell.OpenChatParentTitle);
    }

    [Fact]
    public async Task GoingBackToTheListBeforeThePCStartsTheSubChat_KeepsThePhoneOnTheList()
    {
        var parent = Row("Plan the release", -10);
        var answer = new TaskCompletionSource<RemoteCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var desktop = new FakeLumiDesktop();
        desktop.Snapshot.Chats.Groups = [Group("Today", parent)];
        desktop.Transcript = new RemoteTranscript { ChatId = parent.Id, Title = parent.Title, Revision = 1 };
        desktop.Capabilities.Add(RemoteProtocol.Capabilities.SubChatsV1);
        desktop.CommandResponseFactory = command => command?.Action == RemoteProtocol.Actions.CreateSubChat
            ? answer.Task
            : Task.FromResult(new RemoteCommandResult { Ok = true, ChatId = command?.GetGuid("chatId") });
        desktop.Start();
        await using var shell = new MobileShellViewModel(store: new MemoryStore(), post: action => action());
        await PairAsync(shell, desktop);
        await WaitUntilAsync(() => shell.ChatList.FindChat(parent.Id) is not null);
        shell.ChatList.OpenChatCommand.Execute(shell.ChatList.FindChat(parent.Id));
        await WaitUntilAsync(() => shell.Chat.ChatId == parent.Id && !shell.Chat.IsLoading);

        // New sub-chat from the chat's details, then Back to the list while the PC starts it.
        var starting = shell.StartSubChatFromOpenChatCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => Received(desktop, RemoteProtocol.Actions.CreateSubChat).Count == 1);
        shell.GoBackCommand.Execute(null);
        Assert.True(shell.IsDrawerOverlay);

        answer.SetResult(new RemoteCommandResult { Ok = true, ChatId = Guid.NewGuid() });
        await starting;

        // The PC's answer doesn't pull the phone off the list it went back to.
        Assert.True(shell.IsDrawerOverlay);
        Assert.Equal(parent.Id, shell.Chat.ChatId);
    }

    [Fact]
    public void SendingInASubChat_OfAPinnedParent_PutsItUnderItsParent_InPinned()
    {
        var parent = Row("Weekly review", -3000);
        parent.IsPinned = true;
        var newer = SubChat("Agenda", parent, -20);
        var older = SubChat("Notes", parent, -2000);
        var recent = Row("Groceries", -1);
        using var list = new ChatListViewModel(new CommandSink());
        list.Apply([Group("Pinned", parent, newer, older), Group("Today", recent)]);

        list.PromoteChat(new RemoteChat { Id = older.Id, Title = older.Title, IsRunning = true });

        Assert.Equal(["Weekly review", "Notes", "Agenda", "Groceries"], Titles(list));
        Assert.Equal(["Pinned", "Today"], list.Groups.Select(group => group.Label));
    }

    [Fact]
    public void ALiveUpdate_ChangesASubChatWhereItIs_WithoutReorderingItsSiblings()
    {
        var parent = Row("Plan the release", -10);
        var newer = SubChat("Check the build", parent, -2);
        var older = SubChat("Draft notes", parent, -5);
        using var list = new ChatListViewModel(new CommandSink());
        list.Apply([Group("Today", parent, newer, older)]);

        // The older sub-chat finishes a turn on the PC.
        var finished = SubChat("Draft notes", parent, 0);
        finished.Id = older.Id;
        list.ApplyLive(new RemoteChatPage { TotalCount = 3, Groups = [Group("Today", finished)] });

        Assert.Equal(["Plan the release", "Check the build", "Draft notes"], Titles(list));
        Assert.True(Rows(list)[2].IsLastSubChat);
    }

    [Fact]
    public async Task APCWithoutSubChats_OffersNoSubChatActions()
    {
        await using var desktop = new FakeLumiDesktop();
        desktop.Start();
        await using var shell = new MobileShellViewModel(store: new MemoryStore(), post: action => action());
        await PairAsync(shell, desktop);
        await WaitUntilAsync(() => shell.IsConnected);
        var chat = new ChatListItemViewModel(Row("Plan the release", -10));
        // A new chat on a PC without the launchpad still says why its setups are missing.
        Assert.True(shell.ShowsSetupsUpdateNote);

        shell.OpenChatActionsCommand.Execute(chat);

        Assert.False(shell.CanStartSubChatFromActionChat);
        Assert.False(shell.CanPromoteActionChat);
        Assert.True(shell.CanPinActionChat);
        shell.DeleteActionChatCommand.Execute(null);
        Assert.Equal(Strings.Get("DeleteChatWarning"), shell.ChatDeleteWarning);
    }

    [Fact]
    public async Task TheDrawerDrawsAFamilyAsATree_AndAParentsPillFoldsIt()
    {
        using var session = HeadlessMobileSession.Start();
        ExceptionDispatchInfo? failure = null;
        await session.Dispatch(async () =>
        {
            Window? window = null;
            await using var shell = new MobileShellViewModel(store: session.NewStore(), post: action => action());
            try
            {
                var parent = Row("Plan the release", -10);
                shell.ChatList.Apply(
                [
                    Group("Today", parent, SubChat("Check the build", parent, -1), SubChat("Draft notes", parent, -5))
                ]);
                window = new Window { Width = 412, Height = 892, Content = new MobileDrawerView { DataContext = shell } };
                window.Show();
                Pump(window);

                var rows = ChatRows(window);
                Assert.Equal(3, rows.Count);
                // The sub-chats sit in a lane indented under their parent, on a branch drawn in the indent.
                Assert.True(rows[1].Bounds.X > rows[0].Bounds.X);
                var branches = window.GetVisualDescendants().OfType<Grid>()
                    .Where(grid => grid.Name == "SubChatBranch" && grid.IsEffectivelyVisible).ToList();
                Assert.Equal(2, branches.Count);

                // The pill is a full-height touch target at the parent's end, and a tap folds the family.
                var pill = rows[0].GetVisualDescendants().OfType<Button>().Single(button => button.Name == "SubChatsToggleButton");
                Assert.True(pill.IsEffectivelyVisible);
                Assert.True(pill.Bounds.Width >= 48);
                Assert.True(pill.Bounds.Height >= rows[0].Bounds.Height - 1);
                Tap(window, pill);
                Assert.Single(ChatRows(window));
                Assert.DoesNotContain("expanded", pill.Classes);
                Assert.Equal(Guid.Empty, shell.ChatList.SelectedChatId);

                Tap(window, pill);
                Assert.Equal(3, ChatRows(window).Count);
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                window?.Close();
            }
        }, CancellationToken.None);

        failure?.Throw();
    }

    private static List<ListBoxItem> ChatRows(Window window) =>
    [
        .. window.GetVisualDescendants().OfType<ItemsControl>().Single(control => control.Name == "DrawerChatGroups")
            .GetVisualDescendants().OfType<ListBoxItem>().Where(row => row.IsEffectivelyVisible)
    ];

    private static void Tap(Window window, Control control)
    {
        var center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
        Pump(window);
    }

    private static void Pump(Window window)
    {
        window.InvalidateMeasure();
        Dispatcher.UIThread.RunJobs();
    }

    private static RemoteChat Row(string title, int minutes) => new()
    {
        Id = Guid.NewGuid(),
        Title = title,
        UpdatedAt = Now.AddMinutes(minutes)
    };

    private static RemoteChat SubChat(string title, RemoteChat parent, int minutes)
    {
        var chat = Row(title, minutes);
        chat.ParentChatId = parent.Id;
        chat.ParentChatTitle = parent.Title;
        return chat;
    }

    private static RemoteChatGroup Group(string label, params RemoteChat[] rows) =>
        new() { Label = label, Chats = [.. rows] };

    /// <summary>The commands of one kind the PC took so far, read under the lock it records them with.</summary>
    private static List<RemoteCommand> Received(FakeLumiDesktop desktop, string action)
    {
        lock (desktop.ReceivedCommands)
            return [.. desktop.ReceivedCommands.Where(command => command.Action == action)];
    }

    private static List<ChatListItemViewModel> Rows(ChatListViewModel list) =>
        [.. list.Groups.SelectMany(group => group.Chats)];

    private static List<string> Titles(ChatListViewModel list) => [.. Rows(list).Select(row => row.Title)];

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The phone did not reach the expected state.");
            await Task.Delay(5);
        }
    }

    private static async Task PairAsync(MobileShellViewModel shell, FakeLumiDesktop desktop)
    {
        shell.Connect.ManualAddress = desktop.BaseUrl;
        await shell.Connect.ConnectManuallyCommand.ExecuteAsync(null);
        shell.Connect.PairingCode = "123456";
        await shell.Connect.SubmitCodeCommand.ExecuteAsync(null);
        Assert.True(shell.IsPaired);
    }

    /// <summary>A PC that takes commands but serves no pages, so the list filters what it has.</summary>
    private sealed class CommandSink : IRemoteCommandSink
    {
        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command) =>
            Task.FromResult(new RemoteCommandResult { Ok = true });

        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) =>
            Task.FromResult(new RemoteUploadResponse { Ok = true });
    }

    private sealed class MemoryStore : IMobileSettingsStore
    {
        private MobileConnectionSettings _settings = new();
        public MobileConnectionSettings Load() => _settings;
        public void Save(MobileConnectionSettings settings) => _settings = settings;
    }
}
