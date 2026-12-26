using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Lumi.Remote.Protocol;
using Lumi.UI;
using Xunit;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.Tests;

/// <summary>
/// Dictation from the phone: the microphone's audio reaches the PC in pieces while the user talks, the PC's words land
/// in the draft they were said for, and the PC's speech model is set up from the phone the first time.
/// </summary>
[Collection("Voice recorder")]
public sealed class MobileVoiceTests
{
    private static readonly TimeSpan[] NoWaiting = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero];

    // ── The dictation's way to the PC ──────────────────────────────────────────────────────────

    [Fact]
    public async Task PiecesReachThePcWhileTheUserTalks_AndOneItDidntAnswerIsSentAgainAsItWas()
    {
        var pc = new VoicePc();
        var unanswered = 0;
        pc.Answer = piece => Task.FromResult(piece.Sequence == 0 && unanswered++ == 0
            ? new RemoteVoiceResult { IsUnreachable = true }
            : new RemoteVoiceResult { Ok = true, Text = piece.Final ? "turn on the lights" : null });
        var dictation = new VoiceDictation(pc, TimeSpan.FromMilliseconds(10), NoWaiting);

        dictation.OnAudio(Speech(seconds: 1, tone: 1));
        dictation.StartStreaming();
        await WaitAsync(() => pc.Count(piece => piece.Sequence == 1) == 0 && pc.Count(piece => piece.Sequence == 0) == 2,
            "the first piece to be sent again");
        dictation.OnAudio(Speech(seconds: 1, tone: 2));
        await WaitAsync(() => pc.Count(piece => piece.Sequence == 1) == 1, "the next words to follow");
        var result = await dictation.FinishAsync();

        Assert.True(result.Ok);
        Assert.Equal("turn on the lights", result.Text);
        var pieces = pc.Pieces();
        Assert.Equal(pieces[0].Audio, pieces[1].Audio);
        Assert.Equal(Speech(seconds: 1, tone: 1), pieces[0].Audio);
        Assert.Equal(Speech(seconds: 1, tone: 2), pieces[2].Audio);
        Assert.Single(pieces.Select(static piece => piece.Session).Distinct());
        Assert.True(pieces[^1].Final);
        Assert.Equal(pieces.Count - 1, pieces.Count(static piece => !piece.Final));
    }

    [Fact]
    public async Task APcThatForgotTheDictation_HearsItAgainFromTheStart()
    {
        var pc = new VoicePc();
        var forgot = false;
        pc.Answer = piece =>
        {
            // The PC restarted after the first piece: it no longer knows the dictation.
            if (piece.Sequence == 1 && !forgot)
            {
                forgot = true;
                return Task.FromResult(new RemoteVoiceResult { Error = RemoteVoice.Errors.Expired });
            }
            return Task.FromResult(new RemoteVoiceResult { Ok = true, Text = piece.Final ? "hello" : null });
        };
        var dictation = new VoiceDictation(pc, TimeSpan.FromMilliseconds(10), NoWaiting);

        dictation.OnAudio(Speech(seconds: 1, tone: 1));
        dictation.StartStreaming();
        await WaitAsync(() => pc.Count(piece => piece.Sequence == 0) == 1, "the first piece");
        dictation.OnAudio(Speech(seconds: 1, tone: 2));
        await WaitAsync(() => forgot, "the PC to forget");
        var result = await dictation.FinishAsync();

        Assert.Equal("hello", result.Text);
        var pieces = pc.Pieces();
        var again = pieces.Where(piece => piece.Session != pieces[0].Session).ToList();
        Assert.Equal(0, again[0].Sequence);
        byte[] everything = [.. Speech(seconds: 1, tone: 1), .. Speech(seconds: 1, tone: 2)];
        Assert.Equal(everything, again.SelectMany(static piece => piece.Audio).ToArray());
        Assert.True(again[^1].Final);
    }

    [Fact]
    public async Task AFinishThePcDidntAnswer_CanBeAskedAgainWithEverythingItHeard()
    {
        var pc = new VoicePc();
        var reachable = false;
        pc.Answer = piece => Task.FromResult(!reachable
            ? new RemoteVoiceResult { IsUnreachable = true }
            : new RemoteVoiceResult { Ok = true, Text = piece.Final ? "still here" : null });
        var dictation = new VoiceDictation(pc, TimeSpan.FromMilliseconds(10), NoWaiting);
        dictation.OnAudio(Speech(seconds: 2, tone: 3));

        var first = await dictation.FinishAsync();
        Assert.True(first.IsUnreachable);
        Assert.Equal(1 + NoWaiting.Length, pc.Pieces().Count);

        reachable = true;
        var second = await dictation.FinishAsync();

        Assert.Equal("still here", second.Text);
        var pieces = pc.Pieces();
        Assert.All(pieces, piece => Assert.Equal(Speech(seconds: 2, tone: 3), piece.Audio));
        Assert.All(pieces, static piece => Assert.True(piece.Final));
        Assert.Single(pieces.Select(static piece => (piece.Session, piece.Sequence)).Distinct());
    }

    // ── The composer ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Dictating_RecordsUntilFinished_AndTheWordsLandAtTheEndOfTheDraft()
    {
        var microphone = new FakeMicrophone();
        using var _ = UseMicrophone(microphone);
        var pc = new VoicePc();
        var chat = new MobileChatViewModel(pc, action => action());
        chat.Reset(Guid.NewGuid(), "Lights");
        chat.PromptText = "Please";
        Assert.True(chat.CanDictate);

        await chat.ToggleVoiceCommand.ExecuteAsync(null);
        Assert.True(chat.IsRecording);
        Assert.Null(chat.VoiceStatus);
        Assert.False(chat.SendCommand.CanExecute(null));
        Assert.Equal(Strings.Get("VoiceListening"), chat.ComposerPlaceholder);
        microphone.Speak(seconds: 1);

        // Let go (or tapped again): the microphone closes and the PC's words arrive.
        chat.ToggleVoiceCommand.Execute(null);
        Assert.Equal(1, microphone.Closed);
        await WaitAsync(() => !chat.IsRecording, "the words to arrive");

        Assert.Equal("Please turn on the lights", chat.PromptText);
        Assert.True(chat.SendCommand.CanExecute(null));
        Assert.Equal(Speech(seconds: 1, tone: 5), pc.Pieces().SelectMany(static piece => piece.Audio));

        // The PC said it was ready once; it isn't asked again.
        await chat.ToggleVoiceCommand.ExecuteAsync(null);
        chat.DiscardVoiceCommand.Execute(null);
        Assert.False(chat.IsRecording);
        Assert.Equal("Please turn on the lights", chat.PromptText);
        Assert.Single(pc.Commands(), static command => command.Action == RemoteProtocol.Actions.VoiceStatus);
    }

    [Fact]
    public async Task WordsSaidForAnotherChat_LandInItsOwnDraft()
    {
        var microphone = new FakeMicrophone();
        using var _ = UseMicrophone(microphone);
        var pc = new VoicePc();
        var answer = new TaskCompletionSource<RemoteVoiceResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        pc.Answer = piece => piece.Final ? answer.Task : Task.FromResult(new RemoteVoiceResult { Ok = true });
        var chat = new MobileChatViewModel(pc, action => action());
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        chat.Reset(first, "First");
        chat.PromptText = "Remember";

        await chat.ToggleVoiceCommand.ExecuteAsync(null);
        microphone.Speak(seconds: 1);
        // Leaving the chat finishes the recording; its words are still on their way.
        chat.Reset(second, "Second");
        Assert.False(chat.IsRecording);
        Assert.Equal(1, microphone.Closed);
        var landed = false;
        chat.PropertyChanged += (_, e) => landed |= e.PropertyName == nameof(MobileChatViewModel.HasUnsentWork);
        answer.SetResult(new RemoteVoiceResult { Ok = true, Text = "the milk" });
        await WaitAsync(() => landed, "the words to land");

        Assert.Equal("", chat.PromptText);
        chat.Reset(first, "First");
        Assert.Equal("Remember the milk", chat.PromptText);
    }

    [Fact]
    public async Task APcWithoutItsSpeechModel_OffersTheDownload_AndShowsItThrough()
    {
        var microphone = new FakeMicrophone();
        using var _ = UseMicrophone(microphone);
        var pc = new VoicePc();
        var state = new RemoteVoiceState { State = RemoteVoice.States.NeedsModel, DownloadBytes = 574_000_000 };
        pc.Voice = command =>
        {
            if (command.Action == RemoteProtocol.Actions.InstallVoice)
                state = new RemoteVoiceState
                {
                    State = RemoteVoice.States.Downloading, DownloadBytes = 574_000_000, ReceivedBytes = 287_000_000
                };
            return state;
        };
        var chat = new MobileChatViewModel(pc, action => action());
        chat.Reset(Guid.NewGuid(), "Setup");

        await chat.ToggleVoiceCommand.ExecuteAsync(null);

        Assert.False(chat.IsRecording);
        Assert.Equal(0, microphone.Opened);
        Assert.True(chat.IsVoiceSheetOpen);
        Assert.True(chat.IsVoiceSetUpOffered);
        Assert.Equal(Strings.Get("VoiceSetupBody", 574), chat.VoiceSetupText);

        await chat.InstallVoiceModelCommand.ExecuteAsync(null);
        Assert.True(chat.IsVoiceDownloading);
        Assert.Equal(50, chat.VoiceDownloadPercent, precision: 1);
        Assert.Equal(Strings.Get("VoiceDownloadProgress", 287, 574), chat.VoiceDownloadText);

        // The sheet follows the PC's download until the model is there.
        state = new RemoteVoiceState { State = RemoteVoice.States.Ready };
        await WaitAsync(() => chat.IsVoiceReadyShown, "the model to be ready");
        chat.CloseVoiceSheetCommand.Execute(null);
        Assert.False(chat.IsVoiceSheetOpen);

        await chat.ToggleVoiceCommand.ExecuteAsync(null);
        Assert.True(chat.IsRecording);
        Assert.Equal(1, microphone.Opened);
        chat.DiscardVoiceCommand.Execute(null);
    }

    [Fact]
    public async Task InADesktopsWindow_TheComposersCardsAskAndExplain_AsTheDesktopsOwnDo()
    {
        var microphone = new FakeMicrophone();
        using var _ = UseMicrophone(microphone);
        var pc = new VoicePc { ShowsLikePc = true };
        var state = new RemoteVoiceState { State = RemoteVoice.States.NeedsModel, DownloadBytes = 574_000_000 };
        pc.Voice = command =>
        {
            if (command.Action == RemoteProtocol.Actions.InstallVoice)
                state = new RemoteVoiceState
                {
                    State = RemoteVoice.States.Downloading, DownloadBytes = 574_000_000, ReceivedBytes = 287_000_000
                };
            return state;
        };
        var chat = new MobileChatViewModel(pc, action => action());
        chat.Reset(Guid.NewGuid(), "Setup");
        IVoiceCards cards = chat;

        await chat.ToggleVoiceCommand.ExecuteAsync(null);
        Assert.True(cards.IsVoiceSetupVisible);
        Assert.Equal(Strings.Get("VoiceSetupBody", 574), cards.VoiceSetupMessage);
        Assert.False(chat.IsVoiceSheetShown);
        Assert.False(chat.HasOpenSheet);

        // Typing instead answers the card, and so does the microphone.
        chat.PromptText = "I'll type";
        Assert.False(cards.IsVoiceSetupVisible);
        await chat.ToggleVoiceCommand.ExecuteAsync(null);
        Assert.True(cards.IsVoiceSetupVisible);
        await chat.ToggleVoiceCommand.ExecuteAsync(null);
        Assert.False(cards.IsVoiceSetupVisible);

        // Once the model it asked for is there, it listens by itself.
        await chat.ToggleVoiceCommand.ExecuteAsync(null);
        cards.DownloadVoiceModelCommand.Execute(null);
        Assert.True(cards.IsVoiceDownloadVisible);
        Assert.Equal(Strings.Get("Voice_DownloadProgress", 287, 574), cards.VoiceDownloadText);
        state = new RemoteVoiceState { State = RemoteVoice.States.Ready };
        await WaitAsync(() => chat.IsRecording, "listening to start by itself");
        Assert.False(cards.IsVoiceDownloadVisible);

        // What went wrong stays until it is answered, and Try again starts over.
        pc.Answer = static _ => Task.FromResult(new RemoteVoiceResult { Error = RemoteVoice.Errors.NoSpeech });
        microphone.Speak(seconds: 1);
        await chat.ToggleVoiceCommand.ExecuteAsync(null);
        await WaitAsync(() => cards.IsVoiceProblemVisible, "the card that says nothing was heard");
        Assert.True(cards.IsVoiceNoSpeech);
        Assert.Equal(Strings.Get("Voice_NoSpeechTitle"), cards.VoiceProblemTitle);
        Assert.False(chat.HasVoiceNotice);
        cards.RetryVoiceCommand.Execute(null);
        await WaitAsync(() => chat.IsRecording, "another try");
        Assert.False(cards.IsVoiceProblemVisible);
        chat.DiscardVoiceCommand.Execute(null);

        microphone.StartFailure = new InvalidOperationException("In use.");
        await chat.ToggleVoiceCommand.ExecuteAsync(null);
        Assert.True(cards.IsVoiceMicrophoneProblem);
        Assert.Equal("In use.", cards.VoiceProblemDetail);
        cards.DismissVoiceCommand.Execute(null);
        Assert.False(cards.IsVoiceProblemVisible);
    }

    /// <summary>
    /// As on the PC, sending ends a dictation and takes its words along. Without any, what was typed goes as it is; words
    /// the PC couldn't give would be missing, so then nothing goes.
    /// </summary>
    [Fact]
    public async Task InADesktopsWindow_SendingTakesTheWordsStillBeingHeard()
    {
        var microphone = new FakeMicrophone();
        using var _ = UseMicrophone(microphone);
        var pc = new VoicePc { ShowsLikePc = true };
        var chat = new MobileChatViewModel(pc, action => action()) { VoiceRetryDelays = NoWaiting };
        var sent = new List<string?>();

        await DictateAndSendAsync("");
        Assert.Equal(["turn on the lights"], sent);
        await DictateAndSendAsync("Please");
        Assert.Equal("Please turn on the lights", sent[^1]);

        pc.Answer = static piece => Task.FromResult(piece.Final
            ? new RemoteVoiceResult { Error = RemoteVoice.Errors.NoSpeech }
            : new RemoteVoiceResult { Ok = true });
        await DictateAndSendAsync("Never mind");
        Assert.Equal((3, "Never mind"), (sent.Count, sent[^1]));

        pc.Answer = static _ => Task.FromResult(new RemoteVoiceResult { IsUnreachable = true });
        await DictateAndSendAsync("Then");
        Assert.Equal((3, "Then"), (sent.Count, chat.PromptText));
        Assert.True(((IVoiceCards)chat).IsVoiceProblemVisible);

        async Task DictateAndSendAsync(string typed)
        {
            chat.Reset(Guid.NewGuid(), "Lights");
            chat.PromptText = typed;
            await chat.ToggleVoiceCommand.ExecuteAsync(null);
            microphone.Speak(seconds: 1);
            Assert.True(chat.IsRecording && chat.SendCommand.CanExecute(null));
            await chat.SendCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(chat.IsRecording);
            sent.Clear();
            sent.AddRange(pc.Commands().Where(static command => command.Action == RemoteProtocol.Actions.SendMessage)
                .Select(static command => command.Get("message")));
        }
    }

    /// <summary>A suggestion goes as it reads, so what was being said beside it lands in the draft, which waits.</summary>
    [Fact]
    public async Task InADesktopsWindow_ASuggestionLeavesTheDictationToTheDraft()
    {
        var microphone = new FakeMicrophone();
        using var _ = UseMicrophone(microphone);
        var pc = new VoicePc { ShowsLikePc = true };
        var chat = new MobileChatViewModel(pc, action => action());
        chat.Reset(Guid.NewGuid(), "Lights");
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chat.ChatId, Suggestions = ["Run the tests"] });
        chat.PromptText = "Please";
        await chat.ToggleVoiceCommand.ExecuteAsync(null);
        microphone.Speak(seconds: 1);

        await chat.SendFollowUpCommand.ExecuteAsync("Run the tests").WaitAsync(TimeSpan.FromSeconds(10));

        var sent = Assert.Single(pc.Commands(), static command => command.Action == RemoteProtocol.Actions.SendMessage);
        Assert.Equal(("Run the tests", "Please turn on the lights"), (sent.Get("message"), chat.PromptText));
    }

    /// <summary>An edit takes the composer over, so what was being said lands in the draft that waits behind it.</summary>
    [Fact]
    public async Task InADesktopsWindow_AnEditLeavesTheDictationToTheDraft()
    {
        var microphone = new FakeMicrophone();
        using var _ = UseMicrophone(microphone);
        var pc = new VoicePc { ShowsLikePc = true };
        var chat = new MobileChatViewModel(pc, action => action());
        chat.Reset(Guid.NewGuid(), "Lights");
        chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = chat.ChatId, Revision = 1, IsLatestWindow = true, Status = new RemoteChatStatus { ChatId = chat.ChatId },
            Turns = [new() { Id = "turn", Items = [new() { Id = Guid.NewGuid().ToString(), Kind = RemoteProtocol.ItemKinds.User, Text = "Lights?" }] }]
        });
        chat.PromptText = "Please";
        await chat.ToggleVoiceCommand.ExecuteAsync(null);
        microphone.Speak(seconds: 1);

        ((UserTurnItemViewModel)chat.Turns[0].Items[0]).BeginEditCommand!.Execute(null);

        Assert.True(chat.IsComposerEditing);
        Assert.False(chat.IsRecording);
        await WaitAsync(() => chat.PromptText == "Please turn on the lights", "the words to land");
        Assert.Equal("Lights?", chat.ComposerText);
    }

    [Fact]
    public async Task TheMicrophone_IsAskedForFirst_AndARefusalSaysHowToAllowIt()
    {
        var microphone = new FakeMicrophone { Access = MicrophoneAccess.AllowedNow };
        using var _ = UseMicrophone(microphone);
        var chat = new MobileChatViewModel(new VoicePc(), action => action());
        chat.Reset(Guid.NewGuid(), "Permissions");

        // Allowed in the prompt just now: the user's attention was on the prompt, so the next press records.
        await chat.ToggleVoiceCommand.ExecuteAsync(null);
        Assert.False(chat.IsRecording);
        Assert.Equal(0, microphone.Opened);
        Assert.Equal(Strings.Get("VoiceMicrophoneAllowed"), chat.VoiceNotice);

        microphone.Access = MicrophoneAccess.Denied;
        await chat.ToggleVoiceCommand.ExecuteAsync(null);
        Assert.False(chat.IsRecording);
        Assert.True(chat.IsVoiceSheetOpen);
        Assert.True(chat.IsMicrophoneBlocked);
        Assert.True(chat.HasOpenSheet);
    }

    [Fact]
    public async Task AMicrophoneThatWontOpen_SaysWhetherThereIsOneAtAll()
    {
        var microphone = new FakeMicrophone { StartFailure = new NoMicrophoneException("No capture device.") };
        using var _ = UseMicrophone(microphone);
        var chat = new MobileChatViewModel(new VoicePc(), action => action());
        chat.Reset(Guid.NewGuid(), "No microphone");

        await chat.ToggleVoiceCommand.ExecuteAsync(null);
        Assert.False(chat.IsRecording);
        Assert.False(chat.IsVoiceSheetOpen);
        Assert.Equal(Strings.Get("VoiceNoMicrophone"), chat.VoiceNotice);

        // One that's there but won't open is likely busy with another app.
        microphone.StartFailure = new InvalidOperationException("In use.");
        await chat.ToggleVoiceCommand.ExecuteAsync(null);
        Assert.False(chat.IsRecording);
        Assert.Equal(Strings.Get("VoiceMicrophoneFailed"), chat.VoiceNotice);
    }

    [Fact]
    public async Task GoingToTheBackground_DropsAPressStillStarting_ButNotOneAskingForTheMicrophone()
    {
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var microphone = new FakeMicrophone { Opening = opening };
        using var _ = UseMicrophone(microphone);
        var pc = new VoicePc();
        var chat = new MobileChatViewModel(pc, action => action());
        chat.Reset(Guid.NewGuid(), "Background");

        // The phone is locked while the microphone opens: it closes again as soon as it has, and nothing is sent.
        var press = chat.ToggleVoiceCommand.ExecuteAsync(null);
        Assert.Equal(Strings.Get("VoiceStarting"), chat.VoiceStatus);
        chat.FinishVoiceInBackground();
        Assert.False(chat.IsRecording);
        opening.SetResult();
        await press;
        Assert.False(chat.IsRecording);
        Assert.Equal(1, microphone.Closed);
        Assert.Empty(pc.Pieces());

        // Android's prompt for the microphone sends Lumi to the background: that press waits for the user's answer.
        var asking = new TaskCompletionSource<MicrophoneAccess>(TaskCreationOptions.RunContinuationsAsynchronously);
        microphone.Opening = null;
        microphone.Asking = asking;
        press = chat.ToggleVoiceCommand.ExecuteAsync(null);
        chat.FinishVoiceInBackground();
        Assert.True(chat.IsRecording);
        asking.SetResult(MicrophoneAccess.AllowedNow);
        await press;
        Assert.Equal(Strings.Get("VoiceMicrophoneAllowed"), chat.VoiceNotice);
    }

    [Fact]
    public async Task ARecordingThePcCouldntBeReachedToFinish_WaitsInItsOwnChatForTryAgain()
    {
        var microphone = new FakeMicrophone();
        using var _ = UseMicrophone(microphone);
        var pc = new VoicePc();
        var offline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reachable = false;
        pc.Answer = async piece =>
        {
            if (!piece.Final)
                return new RemoteVoiceResult { Ok = true };
            await offline.Task;
            return reachable
                ? new RemoteVoiceResult { Ok = true, Text = "call mom" }
                : new RemoteVoiceResult { IsUnreachable = true };
        };
        var posts = 0;
        var chat = new MobileChatViewModel(pc, action =>
        {
            action();
            Interlocked.Increment(ref posts);
        })
        {
            VoiceRetryDelays = NoWaiting
        };
        var mom = Guid.NewGuid();
        chat.Reset(mom, "Mom");
        await chat.ToggleVoiceCommand.ExecuteAsync(null);
        microphone.Speak(seconds: 1);
        chat.ToggleVoiceCommand.Execute(null);

        // While the PC is out of reach the user opens another chat, and the last attempt fails there.
        chat.Reset(Guid.NewGuid(), "Groceries");
        var before = Volatile.Read(ref posts);
        offline.SetResult();
        await WaitAsync(() => Volatile.Read(ref posts) > before, "the dictation to give up");
        Assert.Null(chat.VoiceNotice);

        // Back in its chat, what was heard is kept for Try again.
        chat.Reset(mom, "Mom");
        Assert.Equal(Strings.Get("VoiceUnsent"), chat.VoiceNotice);
        Assert.True(chat.CanRetryVoice);
        reachable = true;
        chat.RetryVoiceCommand.Execute(null);
        await WaitAsync(() => chat.PromptText == "call mom", "the words to land");
    }

    [Fact]
    public async Task ARecordingFinishes_WhenTheChatListOrAnotherPageCoversTheComposer()
    {
        var microphone = new FakeMicrophone();
        using var _ = UseMicrophone(microphone);
        await using var desktop = new FakeLumiDesktop();
        desktop.Capabilities.Add(RemoteProtocol.Capabilities.VoiceInputV1);
        desktop.CommandResultFactory = command => new RemoteCommandResult
        {
            Ok = true,
            Voice = command?.Action == RemoteProtocol.Actions.VoiceStatus
                ? new RemoteVoiceState { State = RemoteVoice.States.Ready }
                : null
        };
        desktop.VoiceResultFactory = request => new RemoteVoiceResult
        {
            Ok = true,
            Text = request.QueryString[RemoteVoice.Query.Final] == "1" ? "milk" : null
        };
        desktop.Start();
        await using var shell = CreateShell();
        await PairAsync(shell, desktop);
        shell.UpdateLayout(393, 852);
        shell.IsDrawerOpen = false;

        // Back to the chat list, on a phone, covers the composer: the recording finishes and its words land.
        await shell.Chat.ToggleVoiceCommand.ExecuteAsync(null);
        Assert.True(shell.Chat.IsRecording);
        microphone.Speak(seconds: 1);
        shell.GoBackCommand.Execute(null);
        Assert.True(shell.IsDrawerOpen);
        Assert.False(shell.Chat.IsRecording);
        Assert.Equal(1, microphone.Closed);
        await WaitAsync(() => shell.Chat.PromptText == "milk", "the words to land");

        // So does another page.
        shell.IsDrawerOpen = false;
        await shell.Chat.ToggleVoiceCommand.ExecuteAsync(null);
        Assert.True(shell.Chat.IsRecording);
        shell.Page = MobilePage.Settings;
        Assert.False(shell.Chat.IsRecording);
        Assert.Equal(2, microphone.Closed);

        // A list docked beside the chat leaves the composer in view, listening.
        shell.Page = MobilePage.Chat;
        shell.UpdateLayout(984, 1092);
        await shell.Chat.ToggleVoiceCommand.ExecuteAsync(null);
        shell.IsDrawerOpen = true;
        Assert.True(shell.Chat.IsRecording);
        shell.Chat.DiscardVoiceCommand.Execute(null);
    }

    // ── On the wire ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task DictationPieces_TravelAsRawAudio_AndTheLastAsksForTheWords()
    {
        await using var desktop = new FakeLumiDesktop();
        desktop.Capabilities.Add(RemoteProtocol.Capabilities.VoiceInputV1);
        desktop.VoiceResultFactory = request => request.QueryString[RemoteVoice.Query.Final] == "1"
            ? new RemoteVoiceResult { Ok = true, Text = "שלום" }
            : new RemoteVoiceResult { Ok = true };
        desktop.Start();
        await using var shell = CreateShell();
        await PairAsync(shell, desktop);
        Assert.True(shell.SupportsVoice);

        var session = Guid.NewGuid();
        var audio = Speech(seconds: 1, tone: 4);
        var piece = await shell.SendVoiceAsync(session, 0, audio, final: false, CancellationToken.None);
        var last = await shell.SendVoiceAsync(session, 1, ReadOnlyMemory<byte>.Empty, final: true, CancellationToken.None);
        await shell.CancelVoiceAsync(session);

        Assert.True(piece.Ok);
        Assert.Equal("שלום", last.Text);
        var pieces = desktop.VoicePieces;
        Assert.Equal($"?session={session:N}&seq=0", pieces[0].Query);
        Assert.Equal(audio, pieces[0].Audio);
        Assert.Equal("application/octet-stream", pieces[0].ContentType);
        Assert.Equal($"?session={session:N}&seq=1&final=1", pieces[1].Query);
        Assert.Empty(pieces[1].Audio);
        Assert.Equal($"?session={session:N}&cancel=1", pieces[2].Query);
    }

    // ── Helpers ────────────────────────────────────────────────────────────────────────────────

    private static MobileShellViewModel CreateShell()
    {
        var store = new MobileSettingsStore(Path.Combine(Path.GetTempPath(), "lumi-mobile-tests", Guid.NewGuid().ToString("n")));
        // The offer to keep chats follows pairing a moment later, and Back would answer it first.
        var settings = store.Load();
        settings.KeepChatsPromptAnswered = true;
        store.Save(settings);
        return new(new LumiRemoteClient("device-1", "Test Phone"), new LumiDiscoveryClient(), store, action => action());
    }

    private static async Task PairAsync(MobileShellViewModel shell, FakeLumiDesktop desktop)
    {
        shell.Connect.ManualAddress = desktop.BaseUrl;
        await shell.Connect.ConnectManuallyCommand.ExecuteAsync(null);
        shell.Connect.PairingCode = "123456";
        await shell.Connect.SubmitCodeCommand.ExecuteAsync(null);
    }

    /// <summary>A second of a pure tone at 16 kHz mono 16-bit, different for each <paramref name="tone"/>.</summary>
    private static byte[] Speech(double seconds, int tone)
    {
        var samples = (int)(RemoteVoice.SampleRate * seconds);
        var pcm = new byte[samples * 2];
        for (var i = 0; i < samples; i++)
        {
            var value = (short)(8000 * Math.Sin(2 * Math.PI * (200 + 100 * tone) * i / RemoteVoice.SampleRate));
            pcm[i * 2] = (byte)value;
            pcm[i * 2 + 1] = (byte)(value >> 8);
        }
        return pcm;
    }

    private static async Task WaitAsync(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail($"Timed out waiting for {because}.");
            await Task.Delay(10);
        }
    }

    private static IDisposable UseMicrophone(IVoiceRecorder microphone)
    {
        var previous = MobilePlatformServices.VoiceRecorder;
        MobilePlatformServices.VoiceRecorder = microphone;
        return new Restore(() => MobilePlatformServices.VoiceRecorder = previous);
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    private readonly record struct Piece(Guid Session, int Sequence, byte[] Audio, bool Final);

    /// <summary>A PC that turns a phone's voice into text: it answers each piece as the test says.</summary>
    private sealed class VoicePc : IRemoteCommandSink, IRemoteVoiceSink, IRemoteActivityDetailSink
    {
        public bool ShowsLikePc { get; init; }
        public bool SupportsMessageEditing => ShowsLikePc;

        public Task<RemoteActivityDetails?> GetActivityDetailsAsync(Guid chatId, string cardId, string? stepId) =>
            Task.FromResult<RemoteActivityDetails?>(null);

        private readonly List<Piece> _pieces = [];
        private readonly List<RemoteCommand> _commands = [];

        public bool SupportsVoice => true;

        public Func<RemoteCommand, RemoteVoiceState?> Voice { get; set; } =
            static _ => new RemoteVoiceState { State = RemoteVoice.States.Ready };

        public Func<Piece, Task<RemoteVoiceResult>> Answer { get; set; } =
            static piece => Task.FromResult(new RemoteVoiceResult { Ok = true, Text = piece.Final ? "turn on the lights" : null });

        public List<Piece> Pieces()
        {
            lock (_pieces)
                return [.. _pieces];
        }

        public int Count(Func<Piece, bool> match) => Pieces().Count(match);

        public List<RemoteCommand> Commands()
        {
            lock (_commands)
                return [.. _commands];
        }

        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command)
        {
            lock (_commands)
                _commands.Add(command);
            var voice = command.Action is RemoteProtocol.Actions.VoiceStatus or RemoteProtocol.Actions.InstallVoice
                or RemoteProtocol.Actions.CancelVoiceInstall
                ? Voice(command)
                : null;
            return Task.FromResult(new RemoteCommandResult { Ok = true, Voice = voice });
        }

        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) =>
            Task.FromResult(new RemoteUploadResponse { Ok = false });

        public Task<RemoteVoiceResult> SendVoiceAsync(
            Guid session, int sequence, ReadOnlyMemory<byte> audio, bool final, CancellationToken cancellationToken)
        {
            var piece = new Piece(session, sequence, audio.ToArray(), final);
            lock (_pieces)
                _pieces.Add(piece);
            return Answer(piece);
        }

        public Task CancelVoiceAsync(Guid session) => Task.CompletedTask;
    }

    private sealed class FakeMicrophone : IVoiceRecorder
    {
        private Action<ReadOnlyMemory<byte>>? _onAudio;

        public MicrophoneAccess Access { get; set; } = MicrophoneAccess.Allowed;

        /// <summary>What opening the microphone throws, when it doesn't open.</summary>
        public Exception? StartFailure { get; set; }

        /// <summary>While set, the microphone opens only once this completes.</summary>
        public TaskCompletionSource? Opening { get; set; }

        /// <summary>While set, the platform is asking the user for the microphone until this completes.</summary>
        public TaskCompletionSource<MicrophoneAccess>? Asking { get; set; }

        public int Opened { get; private set; }

        public int Closed { get; private set; }

        public bool IsAvailable => true;

        public Task<MicrophoneAccess> RequestAccessAsync() => Asking?.Task ?? Task.FromResult(Access);

        public async Task<IAsyncDisposable> StartAsync(Action<ReadOnlyMemory<byte>> onAudio, CancellationToken cancellationToken)
        {
            if (StartFailure is { } failure)
                throw failure;
            if (Opening is { } opening)
                await opening.Task;
            Opened++;
            _onAudio = onAudio;
            return new Recording(this);
        }

        public void Speak(double seconds) => _onAudio?.Invoke(Speech(seconds, tone: 5));

        private sealed class Recording(FakeMicrophone microphone) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                microphone.Closed++;
                microphone._onAudio = null;
                return ValueTask.CompletedTask;
            }
        }
    }
}

[CollectionDefinition("Voice recorder", DisableParallelization = true)]
public sealed class VoiceRecorderCollection;
