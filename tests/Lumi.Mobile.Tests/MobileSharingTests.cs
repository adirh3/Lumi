using System.Runtime.ExceptionServices;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Lumi.Remote.Protocol;
using Xunit;

namespace Lumi.Mobile.Tests;

public sealed class MobileSharingTests
{
    [Fact]
    public async Task ShareWaitsForAConversationAndCancelLeavesExistingDraftAlone()
    {
        await using var shell = NewShell();
        shell.IsPaired = true;
        shell.Chat.PromptText = "Existing draft";
        shell.Chat.Attachments.Add(new PendingAttachment("existing.txt", "C:\\existing.txt"));
        var opened = false;
        var file = new MobileSharedFile("shared.txt", 1, _ =>
        {
            opened = true;
            return Task.FromResult<Stream>(new MemoryStream([1]));
        });

        shell.ReceiveShare(new MobileShareRequest("Shared words", [file]));
        Assert.True(shell.HasPendingShare);
        Assert.True(shell.IsDrawerOpen);
        Assert.False(opened);
        Assert.Equal("Existing draft", shell.Chat.PromptText);
        Assert.Single(shell.Chat.Attachments);

        shell.CancelShareCommand.Execute(null);
        shell.ChatList.NewChatCommand.Execute(null);
        Assert.False(shell.HasPendingShare);
        Assert.False(opened);
        Assert.DoesNotContain("Shared words", shell.Chat.PromptText);
    }

    [Fact]
    public async Task SharesReceivedBeforePairingCombineAndStageOnlyOnAnExplicitPick()
    {
        await using var shell = NewShell();
        shell.ReceiveShare(new MobileShareRequest("First", []));
        shell.ReceiveShare(new MobileShareRequest("Second", []));
        Assert.False(shell.IsPaired);
        Assert.True(shell.HasPendingShare);
        Assert.Empty(shell.Chat.PromptText);
        shell.IsPaired = true;
        shell.ShowLaunchHome();
        Assert.True(shell.HasPendingShare);

        shell.NewListedChatCommand.Execute(null);
        Assert.False(shell.HasPendingShare);
        Assert.Equal("First\n\nSecond", shell.Chat.PromptText);
        Assert.False(shell.IsDrawerOpen);
        Assert.Equal(Guid.Empty, shell.Chat.ChatId);
        Assert.False(shell.Chat.SendCommand.IsRunning);
    }

    [Fact]
    public async Task NotificationThenOrdinaryNewChatCannotConsumeTheHiddenShare()
    {
        await using var shell = NewShell();
        shell.IsPaired = true;
        var opened = false;
        shell.ReceiveShare(new MobileShareRequest("Shared words",
            [new MobileSharedFile("shared.txt", 1, _ =>
            {
                opened = true;
                return Task.FromResult<Stream>(new MemoryStream([1]));
            })]));
        shell.OpenChatFromNotification(Guid.NewGuid(), "Notification chat");
        Assert.False(shell.IsNavigationOpen);
        Assert.True(shell.HasPendingShare);

        shell.ChatList.NewChatCommand.Execute(null);
        // Even the list's command cannot take a share while its surface is hidden.
        shell.NewListedChatCommand.Execute(null);
        Assert.True(shell.HasPendingShare);
        Assert.False(opened);
        Assert.Empty(shell.Chat.PromptText);
        Assert.Empty(shell.Chat.Attachments);

        shell.ShowHome();
        shell.NewListedChatCommand.Execute(null);
        Assert.False(shell.HasPendingShare);
        Assert.True(opened);
        Assert.Equal("Shared words", shell.Chat.PromptText);
    }

    [Fact]
    public async Task GenericChatActivationLeavesTheShareForAnExplicitSearchResultPick()
    {
        await using var shell = NewShell();
        shell.IsPaired = true;
        var destination = Guid.NewGuid();
        shell.ChatList.Apply([new RemoteChatGroup { Label = "Today", Chats =
            [new RemoteChat { Id = destination, Title = "Destination" }] }]);
        var row = shell.ChatList.Groups[0].Chats[0];
        shell.ReceiveShare(new MobileShareRequest("Shared caption", []));
        shell.ChatList.OpenChatCommand.Execute(row);
        Assert.True(shell.HasPendingShare);
        Assert.Empty(shell.Chat.PromptText);

        shell.Page = MobilePage.Search;
        shell.OpenListedChatCommand.Execute(row);
        Assert.False(shell.HasPendingShare);
        Assert.Equal(destination, shell.Chat.ChatId);
        Assert.Equal("Shared caption", shell.Chat.PromptText);
        Assert.False(shell.Chat.SendCommand.IsRunning);
    }

    [Theory]
    [InlineData(MobilePage.Settings)]
    [InlineData(MobilePage.Library)]
    public async Task VisibleDrawerCanChooseTheShareDestinationOverAnotherPage(MobilePage page)
    {
        await using var shell = NewShell();
        shell.IsPaired = true;
        shell.ReceiveShare(new MobileShareRequest("Shared text", []));
        shell.Page = page;
        shell.IsNavigationOpen = false;
        shell.IsNavigationOpen = true;
        shell.NewListedChatCommand.Execute(null);
        Assert.False(shell.HasPendingShare);
        Assert.Equal("Shared text", shell.Chat.PromptText);
        Assert.Equal(MobilePage.Chat, shell.Page);
    }

    [Fact]
    public async Task RejectedIncomingFileAndLaterUploadFailureBothStayVisibleWithTheValidDraft()
    {
        var chat = new MobileChatViewModel(new RecordingSink(), post: action => action());
        chat.Reset(Guid.NewGuid(), "Chosen");
        await chat.StageShareAsync(new MobileShareRequest("Keep the captions",
            [new MobileSharedFile("missing.txt", null, _ => throw new IOException("Gone")), File("good.txt", [8])],
            "unsupported.txt: rejected"));
        Assert.Equal("Keep the captions", chat.PromptText);
        Assert.Equal("good.txt", Assert.Single(chat.Attachments).FileName);
        Assert.Contains("unsupported.txt", chat.ErrorText);
        Assert.Contains("missing.txt", chat.ErrorText);
    }

    [Fact]
    public async Task ShareAppendsToExistingDraftAndFilesAndOnlyExplicitSendSubmitsIt()
    {
        var sink = new RecordingSink();
        var chat = new MobileChatViewModel(sink, post: action => action());
        var id = Guid.NewGuid();
        chat.Reset(id, "Chosen chat");
        chat.PromptText = "Existing";
        chat.Attachments.Add(new PendingAttachment("old.txt", "C:\\old.txt"));
        await chat.StageShareAsync(new MobileShareRequest("Shared", [File("first.txt", [1]), File("second.txt", [2, 3])]));

        Assert.Empty(sink.Commands);
        Assert.Equal("Existing\n\nShared", chat.PromptText);
        Assert.Equal(["first.txt", "second.txt"], sink.Uploads.Select(upload => upload.Name));
        Assert.Equal(new byte[] { 2, 3 }, sink.Uploads[1].Bytes);
        Assert.Equal(3, chat.Attachments.Count);
        Assert.False(chat.IsUploading);
        chat.PromptText += "\nMy added instructions";
        await chat.SendCommand.ExecuteAsync(null);
        var sent = Assert.Single(sink.Commands);
        Assert.Equal(RemoteProtocol.Actions.SendMessage, sent.Action);
        Assert.Equal(id.ToString(), sent.Get("chatId"));
        Assert.Contains("My added instructions", sent.Get("message"));
        Assert.Contains("C:\\shared\\second.txt", sent.Get("message"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShareRevealsACollapsedTabletConversationListIncludingAfterPairing(bool alreadyPaired)
    {
        await using var shell = NewShell();
        shell.UpdateLayout(1000, 900);
        shell.IsPaired = alreadyPaired;
        shell.IsSidebarCollapsed = true;
        shell.ReceiveShare(new MobileShareRequest("Shared", []));
        if (!alreadyPaired)
        {
            shell.IsPaired = true;
            shell.ShowLaunchHome();
        }
        Assert.True(shell.CanDockDrawer);
        Assert.True(shell.IsNavigationOpen);
        Assert.True(shell.HasPendingShare);
        Assert.True(shell.ShowListNewChat);
        Assert.Empty(shell.Chat.PromptText);
        shell.CancelShareCommand.Execute(null);
        Assert.False(shell.ShowListNewChat);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SendWaitsForBothTheSharedFileAndAFilePickedWhileItUploads(bool sharedFinishesFirst)
    {
        var shared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var picked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        var sink = new RecordingSink
        {
            BeforeUpload = () =>
            {
                if (Interlocked.Increment(ref count) == 1)
                    return shared.Task;
                bothStarted.SetResult();
                return picked.Task;
            }
        };
        var chat = new MobileChatViewModel(sink, post: action => action());
        chat.Reset(Guid.NewGuid(), "Chosen");
        var sharing = chat.StageShareAsync(new MobileShareRequest("Shared", [File("shared.txt", [1])]));
        var picking = chat.AttachFileAsync("picked.txt", new byte[] { 2 });
        await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        (sharedFinishesFirst ? shared : picked).SetResult();
        await (sharedFinishesFirst ? sharing : picking);
        Assert.True(chat.IsUploading);
        Assert.False(chat.SendCommand.CanExecute(null));
        (sharedFinishesFirst ? picked : shared).SetResult();
        await Task.WhenAll(sharing, picking);
        Assert.False(chat.IsUploading);
        Assert.True(chat.SendCommand.CanExecute(null));
        Assert.Equal(2, chat.Attachments.Count);
        Assert.Empty(sink.Commands);
    }

    [Fact]
    public async Task AllFilesStayWithThePickedConversationAcrossSwitchesDuringUpload()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new RecordingSink
        {
            BeforeUpload = async () => { started.TrySetResult(); await finish.Task; }
        };
        var chat = new MobileChatViewModel(sink, post: action => action());
        var destination = Guid.NewGuid();
        var other = Guid.NewGuid();
        chat.Reset(destination, "Destination");
        var staging = chat.StageShareAsync(new MobileShareRequest("Shared", [File("first.txt", [1]), File("second.txt", [2])]));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        chat.Reset(other, "Other");
        chat.PromptText = "Other draft";
        Assert.False(chat.IsUploading);
        chat.Reset(destination, "Destination");
        Assert.True(chat.IsUploading);
        Assert.False(chat.SendCommand.CanExecute(null));
        chat.Reset(other, "Other");
        finish.SetResult();
        await staging;
        Assert.Equal("Other draft", chat.PromptText);
        Assert.Empty(chat.Attachments);
        chat.Reset(destination, "Destination");
        Assert.Equal("Shared", chat.PromptText);
        Assert.Equal(["first.txt", "second.txt"], chat.Attachments.Select(file => file.FileName));
        Assert.False(chat.IsUploading);
        Assert.Empty(sink.Commands);
    }

    [Fact]
    public async Task OversizedOrUnreadableFilesReportErrorsWithoutLosingTheOtherFilesOrText()
    {
        var sink = new RecordingSink();
        var chat = new MobileChatViewModel(sink, post: action => action());
        chat.Reset(Guid.NewGuid(), "Chosen");
        var oversizedOpened = false;
        var oversized = new MobileSharedFile("huge.bin", RemoteProtocol.MaxUploadBytes + 1, _ =>
        {
            oversizedOpened = true;
            return Task.FromResult<Stream>(new MemoryStream([1]));
        });
        var unreadable = new MobileSharedFile("denied.txt", null, _ => throw new IOException("Permission revoked."));
        await chat.StageShareAsync(new MobileShareRequest("Keep this", [oversized, unreadable, File("good.txt", [7])]));
        Assert.False(oversizedOpened);
        Assert.Equal("Keep this", chat.PromptText);
        Assert.Equal("good.txt", Assert.Single(chat.Attachments).FileName);
        Assert.Contains("huge.bin", chat.ErrorText);
        Assert.Contains("denied.txt", chat.ErrorText);
        Assert.Single(sink.Uploads);
        Assert.Empty(sink.Commands);
    }

    [Fact]
    public async Task ChangingPcWhileOpeningAFileDoesNotUploadPrivateBytesToTheNewPc()
    {
        var content = new TaskCompletionSource<Stream>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new RecordingSink();
        var chat = new MobileChatViewModel(sink, post: action => action());
        chat.Reset(Guid.NewGuid(), "Old PC");
        var staging = chat.StageShareAsync(new MobileShareRequest(null,
            [new MobileSharedFile("private.txt", null, _ => content.Task)]));
        chat.ResetHostState();
        content.SetResult(new MemoryStream([1, 2, 3]));
        await staging;
        Assert.Empty(sink.Uploads);
        Assert.Empty(chat.Attachments);
        Assert.False(chat.IsUploading);
    }

    [Fact]
    [Trait("Category", "CoreQA")]
    public async Task AndroidShareUsesTheChosenConversationAndWaitsForExplicitSend()
    {
        await using var desktop = new FakeLumiDesktop();
        var id = Guid.NewGuid();
        desktop.Snapshot = new RemoteSnapshot
        {
            IsConnected = true,
            Chats = new RemoteChatPage
            {
                Groups = [new RemoteChatGroup { Label = "Today", Chats = [new RemoteChat { Id = id, Title = "Chosen chat" }] }]
            }
        };
        desktop.Transcript = new RemoteTranscript { ChatId = id, Title = "Chosen chat", Revision = 1 };
        desktop.Start();
        using var session = HeadlessMobileSession.Start();
        ExceptionDispatchInfo? failure = null;
        await session.Dispatch(async () =>
        {
            try
            {
                // Use the app's dispatcher for both list updates and selection.
                await using var shell = new MobileShellViewModel(store: session.NewStore());
                shell.ReceiveShare(new MobileShareRequest("Shared text", [File("report.txt", [4, 5, 6])]));
                shell.Connect.ManualAddress = desktop.BaseUrl;
                await shell.Connect.ConnectManuallyCommand.ExecuteAsync(null);
                shell.Connect.PairingCode = "123456";
                await shell.Connect.SubmitCodeCommand.ExecuteAsync(null);
                await WaitUntilAsync(() => shell.ChatList.FindChat(id) is not null);
                Assert.Null(desktop.UploadedBytes);
                Assert.DoesNotContain(desktop.ReceivedCommands, command => command.Action == RemoteProtocol.Actions.SendMessage);
                shell.OpenListedChatCommand.Execute(shell.ChatList.FindChat(id));
                await WaitUntilAsync(() => !shell.Chat.IsLoading && !shell.Chat.IsUploading && shell.Chat.HasAttachments);
                Assert.Equal(id, shell.Chat.ChatId);
                Assert.Equal("Shared text", shell.Chat.PromptText);
                Assert.Equal(new byte[] { 4, 5, 6 }, desktop.UploadedBytes);
                Assert.DoesNotContain(desktop.ReceivedCommands, command => command.Action == RemoteProtocol.Actions.SendMessage);
                shell.Chat.PromptText += "\nMy instructions";
                await shell.Chat.SendCommand.ExecuteAsync(null);
                var sent = Assert.Single(desktop.ReceivedCommands, command => command.Action == RemoteProtocol.Actions.SendMessage);
                Assert.Equal(id.ToString(), sent.Get("chatId"));
                Assert.Contains("My instructions", sent.Get("message"));
                Assert.Contains(desktop.UploadedPath!, sent.Get("message"));
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
        }, CancellationToken.None);
        failure?.Throw();
    }

    private static MobileShellViewModel NewShell() =>
        new(store: new MobileSettingsStore(Path.Combine(Path.GetTempPath(), "lumi-share-tests", Guid.NewGuid().ToString("n"))),
            post: action => action());

    private static MobileSharedFile File(string name, byte[] bytes) =>
        new(name, bytes.Length, _ => Task.FromResult<Stream>(new MemoryStream(bytes)));

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
            await Task.Delay(20, timeout.Token);
    }

    private sealed class RecordingSink : IRemoteCommandSink
    {
        public List<RemoteCommand> Commands { get; } = [];
        public List<(string Name, byte[] Bytes)> Uploads { get; } = [];
        public Func<Task>? BeforeUpload { get; init; }

        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command)
        {
            Commands.Add(command);
            return Task.FromResult(new RemoteCommandResult { Ok = true });
        }

        public async Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content)
        {
            if (BeforeUpload is not null)
                await BeforeUpload();
            Uploads.Add((fileName, content.ToArray()));
            return new RemoteUploadResponse { Ok = true, FileName = fileName, Path = "C:\\shared\\" + fileName };
        }
    }
}
