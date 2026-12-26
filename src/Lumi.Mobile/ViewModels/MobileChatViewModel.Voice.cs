using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>What the voice sheet asks or shows.</summary>
public enum VoiceSheetMode
{
    /// <summary>The PC needs its speech model: the one-time download is offered.</summary>
    SetUp,
    Downloading,
    Ready,
    DownloadFailed,

    /// <summary>The phone refused Lumi its microphone.</summary>
    Microphone
}

/// <summary>
/// Dictation: the phone records, the PC turns what was said into text with its own speech model, and the words land
/// in the draft. Holding the microphone records until it is let go; a tap starts recording until the microphone (or
/// ✓) is tapped again; sliding a held microphone away, or ✕, throws the recording away. Pieces reach the PC while the
/// user talks, so it transcribes as they go and only the last words wait. The first time, the PC may need its speech
/// model: the voice sheet offers the one-time download and shows it through.
/// </summary>
public sealed partial class MobileChatViewModel
{
    private enum VoicePhase { Idle, Starting, Recording, Transcribing }

    private static readonly TimeSpan VoiceNoticeDuration = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan VoiceDownloadPollInterval = TimeSpan.FromSeconds(1);

    private VoicePhase _voicePhase;
    private VoiceDictation? _dictation;
    private ChatSurfaceIdentity _dictationSurface;
    private long _dictationHost;
    // The PC said its speech model is ready. It is asked once per PC: after that, its answer to a dictation says if
    // the model went missing.
    private long _voiceReadyHost = -1;
    // A dictation the PC couldn't be reached to finish, kept with everything it heard for Try again.
    private (VoiceDictation Dictation, ChatSurfaceIdentity Surface, long Host)? _unsentDictation;
    // The platform is asking the user for the microphone, which can send Lumi to the background meanwhile.
    private bool _askingForMicrophone;
    private CancellationTokenSource? _voiceSheetWatch;
    private CancellationTokenSource? _voiceNoticeTimer;

    /// <summary>How long a dictation waits before asking an unreachable PC again; tests ask at once.</summary>
    internal IReadOnlyList<TimeSpan>? VoiceRetryDelays { get; set; }

    /// <summary>The composer offers dictation: the PC transcribes a phone's voice, and this phone has a microphone.</summary>
    public bool CanDictate =>
        _sink is IRemoteVoiceSink { SupportsVoice: true } && MobilePlatformServices.VoiceRecorder.IsAvailable && !IsComposerEditing;

    /// <summary>Dictating: starting the microphone, recording, or waiting for the PC's words.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ComposerPlaceholder))]
    private bool _isRecording;

    [ObservableProperty] private double _voiceLevel;

    /// <summary>A short note in place of the recording's time, while it starts or the PC transcribes.</summary>
    [ObservableProperty] private string? _voiceStatus;

    /// <summary>What happened to the last dictation, floating over the composer for a moment.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasVoiceNotice))]
    private string? _voiceNotice;

    /// <summary>The PC couldn't be reached to finish the last dictation, which is kept to send again.</summary>
    [ObservableProperty] private bool _canRetryVoice;

    public bool HasVoiceNotice => !string.IsNullOrEmpty(VoiceNotice);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenSheet), nameof(IsVoiceSheetShown))]
    private bool _isVoiceSheetOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VoiceSheetTitle), nameof(IsVoiceSetUpOffered), nameof(IsVoiceDownloading),
        nameof(IsVoiceReadyShown), nameof(IsVoiceDownloadFailed), nameof(IsMicrophoneBlocked))]
    private VoiceSheetMode _voiceSheetMode;

    [ObservableProperty] private string _voiceSetupText = "";
    [ObservableProperty] private double _voiceDownloadPercent;
    [ObservableProperty] private string _voiceDownloadText = "";

    public string VoiceSheetTitle => Strings.Get(VoiceSheetMode switch
    {
        VoiceSheetMode.Downloading => "Voice_DownloadTitle",
        VoiceSheetMode.Ready => "VoiceReadyTitle",
        VoiceSheetMode.DownloadFailed => "VoiceDownloadFailedTitle",
        VoiceSheetMode.Microphone => "VoiceMicrophoneTitle",
        _ => "Voice_SetupTitle"
    });

    public bool IsVoiceSetUpOffered => VoiceSheetMode == VoiceSheetMode.SetUp;
    public bool IsVoiceDownloading => VoiceSheetMode == VoiceSheetMode.Downloading;
    public bool IsVoiceReadyShown => VoiceSheetMode == VoiceSheetMode.Ready;
    public bool IsVoiceDownloadFailed => VoiceSheetMode == VoiceSheetMode.DownloadFailed;
    public bool IsMicrophoneBlocked => VoiceSheetMode == VoiceSheetMode.Microphone;
    public bool CanOpenMicrophoneSettings => MobilePlatformServices.VoiceRecorder.CanOpenSettings;

    private bool IsDictating => _voicePhase != VoicePhase.Idle;

    /// <summary>
    /// The composer's microphone: starts dictation, or finishes it while recording. A hold that is let go finishes it
    /// through here too.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleVoiceAsync()
    {
        switch (_voicePhase)
        {
            case VoicePhase.Starting or VoicePhase.Recording:
                FinishVoice();
                return;
            case VoicePhase.Transcribing:
                return;
        }

        if (PutVoiceCardAway())
            return;
        await BeginVoiceAsync();
    }

    /// <summary>✕, or a held microphone slid away: the recording is thrown away and the draft stays as it was.</summary>
    [RelayCommand]
    private void DiscardVoice()
    {
        if (_dictation is not { } dictation)
            return;
        if (_voicePhase == VoicePhase.Recording)
            MobilePlatformServices.VoiceRecorder.Tap();
        EndVoice();
        _ = dictation.CancelAsync();
    }

    private async Task BeginVoiceAsync()
    {
        if (!CanDictate || _sink is not IRemoteVoiceSink voiceSink)
            return;

        ForgetUnsentDictation();
        var host = Volatile.Read(ref _hostGeneration);
        var dictation = new VoiceDictation(voiceSink, retryDelays: VoiceRetryDelays);
        _dictation = dictation;
        _dictationSurface = CurrentSurface;
        _dictationHost = host;
        // Recording counts from the press, so a hold let go while the microphone opens ends it.
        SetVoicePhase(VoicePhase.Starting);
        DismissVoiceNotice();

        if (_voiceReadyHost != host)
        {
            var state = await GetVoiceStateAsync(RemoteProtocol.Actions.VoiceStatus);
            if (!ReferenceEquals(_dictation, dictation))
                return;
            switch (state?.State)
            {
                case null:
                    EndVoice();
                    ShowVoiceNotice("VoiceCantReachPc");
                    return;
                case RemoteVoice.States.Ready:
                    _voiceReadyHost = host;
                    break;
                case RemoteVoice.States.Unavailable:
                    EndVoice();
                    ShowVoiceNotice("VoiceUnavailableOnPc");
                    return;
                default:
                    EndVoice();
                    OpenVoiceSheet(state);
                    return;
            }
        }

        var recorder = MobilePlatformServices.VoiceRecorder;
        MicrophoneAccess access;
        _askingForMicrophone = true;
        try
        {
            access = await recorder.RequestAccessAsync();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Mobile] Couldn't ask for the microphone: {ex.Message}");
            access = MicrophoneAccess.Denied;
        }
        finally
        {
            _askingForMicrophone = false;
        }
        if (!ReferenceEquals(_dictation, dictation))
            return;
        if (access == MicrophoneAccess.Denied)
        {
            EndVoice();
            VoiceSheetMode = VoiceSheetMode.Microphone;
            IsVoiceSheetOpen = true;
            return;
        }
        if (access == MicrophoneAccess.AllowedNow)
        {
            // The user's attention was on the prompt: the next press starts recording.
            EndVoice();
            ShowVoiceNotice("VoiceMicrophoneAllowed");
            return;
        }

        dictation.LevelChanged += level => _post(() =>
        {
            if (ReferenceEquals(_dictation, dictation) && _voicePhase == VoicePhase.Recording)
                VoiceLevel = level;
        });
        dictation.Refused += result => _post(() => OnVoiceRefused(dictation, result));
        dictation.Full += () => _post(() =>
        {
            if (ReferenceEquals(_dictation, dictation))
                FinishVoice();
        });

        IAsyncDisposable recording;
        try
        {
            recording = await recorder.StartAsync(dictation.OnAudio, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Mobile] The microphone didn't start: {ex.Message}");
            if (ReferenceEquals(_dictation, dictation))
            {
                EndVoice();
                // A browser asks only as the microphone opens, so its refusal comes here.
                if (ex is UnauthorizedAccessException)
                {
                    VoiceSheetMode = VoiceSheetMode.Microphone;
                    IsVoiceSheetOpen = true;
                }
                else
                {
                    ShowVoiceNotice(ex is NoMicrophoneException ? "VoiceNoMicrophone" : "VoiceMicrophoneFailed", problem: ex.Message);
                }
            }
            return;
        }

        dictation.UseRecording(recording);
        if (!ReferenceEquals(_dictation, dictation) || _voicePhase != VoicePhase.Starting)
        {
            // Finished or thrown away while the microphone opened: nothing was said yet.
            await dictation.CancelAsync();
            return;
        }

        recorder.Tap();
        SetVoicePhase(VoicePhase.Recording);
        dictation.StartStreaming();
    }

    /// <summary>Finishes the dictation: the microphone closes and the PC's words land in the draft it was started in.</summary>
    private void FinishVoice()
    {
        if (_dictation is not { } dictation)
            return;
        if (_voicePhase == VoicePhase.Starting)
        {
            // Let go before the microphone opened: nothing was heard.
            EndVoice();
            _ = dictation.CancelAsync();
            return;
        }

        SetVoicePhase(VoicePhase.Transcribing);
        _ = FinishVoiceAsync(dictation, _dictationSurface, _dictationHost);
    }

    private async Task FinishVoiceAsync(VoiceDictation dictation, ChatSurfaceIdentity surface, long host)
    {
        RemoteVoiceResult result;
        try
        {
            result = await dictation.FinishAsync();
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Mobile] Dictation failed: {ex}");
            result = new RemoteVoiceResult { Error = RemoteVoice.Errors.Failed, Message = ex.Message };
        }

        _post(() =>
        {
            var shown = ReferenceEquals(_dictation, dictation);
            var send = shown ? _sendAfterVoice : null;
            if (shown)
            {
                _sendAfterVoice = null;
                EndVoice();
            }
            if (!IsCurrentHost(host))
            {
                send?.TrySetResult(false);
                return;
            }
            if (result is { Ok: true, Text.Length: > 0 })
            {
                LandVoiceText(surface, result.Text);
                send?.TrySetResult(true);
                return;
            }
            if (shown || IsCurrentSurface(surface))
                ShowVoiceProblem(result, dictation, surface, host);
            else if (result.IsUnreachable)
                // Kept for the draft it was said for: Try again is offered there once the user is back.
                _unsentDictation = (dictation, surface, host);
            // With nothing said, what was typed goes as it is. Words the PC couldn't give are missing from it.
            send?.TrySetResult(result.Error is RemoteVoice.Errors.NoSpeech or RemoteVoice.Errors.Silent);
        });
    }

    // A message that waits for the words still being heard. True once they are in the draft.
    private TaskCompletionSource<bool>? _sendAfterVoice;

    /// <summary>
    /// As on the PC, sending takes the words still being heard along. False when the user moved on while the last of them
    /// were on their way (another chat, an edit, a discard), or they never came: nothing is sent then.
    /// </summary>
    private async Task<bool> FinishVoiceBeforeSendAsync()
    {
        if (!IsDictating)
            return true;
        if (_sendAfterVoice is not null)
            return false;
        if (_voicePhase == VoicePhase.Starting)
        {
            FinishVoice();
            return true;
        }

        var surface = CurrentSurface;
        var activation = _surfaceActivationGeneration;
        var landed = _sendAfterVoice = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_voicePhase == VoicePhase.Recording)
            FinishVoice();
        return await landed.Task && IsCurrentSurfaceActivation(surface, activation) && !IsComposerEditing;
    }

    private void OnVoiceRefused(VoiceDictation dictation, RemoteVoiceResult result)
    {
        if (!ReferenceEquals(_dictation, dictation))
            return;
        EndVoice();
        _ = dictation.CancelAsync();
        ShowVoiceProblem(result, dictation, _dictationSurface, _dictationHost);
    }

    /// <summary>The words go at the end of the draft they were said for, as typed words would.</summary>
    private void LandVoiceText(ChatSurfaceIdentity surface, string text)
    {
        static string Append(string draft, string words) =>
            draft.Length > 0 && !char.IsWhiteSpace(draft[^1]) ? draft + " " + words : draft + words;

        if (IsCurrentSurface(surface))
        {
            PromptText = Append(PromptText, text);
            return;
        }

        var draft = GetDraft(surface);
        StoreDraft(surface, draft with { PromptText = Append(draft.PromptText, text) });
    }

    private void ShowVoiceProblem(
        RemoteVoiceResult result, VoiceDictation dictation, ChatSurfaceIdentity surface, long host)
    {
        if (result.IsUnreachable)
        {
            _unsentDictation = (dictation, surface, host);
            ShowVoiceNotice("VoiceUnsent", canRetry: true);
            return;
        }

        switch (result.Error)
        {
            case RemoteVoice.Errors.NeedsModel:
                _voiceReadyHost = -1;
                OpenVoiceSheet(result.Voice);
                break;
            case RemoteVoice.Errors.NoSpeech:
                ShowVoiceNotice("VoiceNoSpeech");
                break;
            case RemoteVoice.Errors.Silent:
                ShowVoiceNotice("VoiceSilent");
                break;
            case RemoteVoice.Errors.Busy:
                ShowVoiceNotice("VoiceBusy");
                break;
            case RemoteVoice.Errors.Unavailable:
                ShowVoiceNotice("VoiceUnavailableOnPc");
                break;
            default:
                ShowVoiceNotice(
                    string.IsNullOrWhiteSpace(result.Message) ? "VoiceFailed" : "VoiceFailedWith", problem: result.Message);
                break;
        }
    }

    /// <summary>
    /// Try again: what a dictation the PC couldn't be reached to finish heard is sent again. A desktop's card offers it
    /// for every other problem too, where it starts over.
    /// </summary>
    [RelayCommand]
    private Task RetryVoiceAsync()
    {
        if (IsDictating)
            return Task.CompletedTask;
        if (_unsentDictation is not { } unsent)
            return IsVoiceSheetOpen && IsVoiceDownloadFailed ? InstallVoiceModelAsync() : BeginVoiceAsync();
        if (IsCurrentHost(unsent.Host))
            SendUnsentDictation(unsent);
        return Task.CompletedTask;
    }

    private void SendUnsentDictation((VoiceDictation Dictation, ChatSurfaceIdentity Surface, long Host) unsent)
    {
        _unsentDictation = null;
        DismissVoiceNotice();
        _dictation = unsent.Dictation;
        _dictationSurface = unsent.Surface;
        _dictationHost = unsent.Host;
        SetVoicePhase(VoicePhase.Transcribing);
        _ = FinishVoiceAsync(unsent.Dictation, unsent.Surface, unsent.Host);
    }

    [RelayCommand]
    private void DismissVoiceNotice()
    {
        _voiceNoticeTimer?.Cancel();
        _voiceNoticeTimer = null;
        VoiceNotice = null;
        CanRetryVoice = false;
        ShowVoiceProblemCard(null);
    }

    /// <param name="notice">The words' name.</param>
    /// <param name="problem">What the system or the PC gave as the reason, for words that take it.</param>
    private void ShowVoiceNotice(string notice, bool canRetry = false, string? problem = null)
    {
        if (ShowsLikePc)
        {
            ShowVoiceProblemCard(DescribeVoiceProblem(notice, problem));
            return;
        }

        _voiceNoticeTimer?.Cancel();
        var timer = new CancellationTokenSource();
        _voiceNoticeTimer = timer;
        VoiceNotice = Strings.Get(notice, problem ?? "");
        CanRetryVoice = canRetry;
        _ = HideVoiceNoticeLaterAsync(timer);
    }

    private async Task HideVoiceNoticeLaterAsync(CancellationTokenSource timer)
    {
        try
        {
            // A dictation waiting to be sent again keeps its notice longer, so Try again stays in reach.
            await Task.Delay(CanRetryVoice ? VoiceNoticeDuration * 3 : VoiceNoticeDuration, timer.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        _post(() =>
        {
            if (ReferenceEquals(_voiceNoticeTimer, timer))
                DismissVoiceNotice();
        });
    }

    private void ForgetUnsentDictation()
    {
        if (_unsentDictation is { } unsent)
            _ = unsent.Dictation.CancelAsync();
        _unsentDictation = null;
        if (CanRetryVoice)
            DismissVoiceNotice();
    }

    /// <summary>Back in the draft of a dictation the PC couldn't be reached to finish: Try again is offered again.</summary>
    private void OfferUnsentDictation()
    {
        if (_unsentDictation is { } unsent && !IsDictating
            && IsCurrentHost(unsent.Host) && IsCurrentSurface(unsent.Surface))
        {
            ShowVoiceNotice("VoiceUnsent", canRetry: true);
        }
    }

    private void SetVoicePhase(VoicePhase phase)
    {
        _voicePhase = phase;
        IsRecording = phase != VoicePhase.Idle;
        VoiceStatus = phase switch
        {
            VoicePhase.Starting => Strings.Get("VoiceStarting"),
            VoicePhase.Transcribing => Strings.Get("VoiceTranscribing"),
            _ => null
        };
        if (phase != VoicePhase.Recording)
            VoiceLevel = 0;
        OnPropertyChanged(nameof(ComposerPlaceholder));
        OnPropertyChanged(nameof(HasUnsentWork));
        NotifySendCommandsCanExecuteChanged();
    }

    /// <summary>The composer stops dictating; a dictation still finishing lands its words in its own draft later.</summary>
    private void EndVoice()
    {
        _dictation = null;
        _sendAfterVoice?.TrySetResult(false);
        _sendAfterVoice = null;
        SetVoicePhase(VoicePhase.Idle);
    }

    /// <summary>
    /// Leaving the draft (another chat, or the chat list or a page over it): a recording finishes, so what was said still
    /// lands in the draft it was said for; one still starting is dropped.
    /// </summary>
    internal void FinishVoiceForLeaving()
    {
        if (_voicePhase is VoicePhase.Starting or VoicePhase.Recording)
            FinishVoice();
        // Its words land in their own draft whichever chat is open by then; this composer stops showing it.
        if (_voicePhase == VoicePhase.Transcribing)
            EndVoice();
    }

    /// <summary>
    /// Lumi went to the background: the microphone closes, and what was said still lands in its draft. A press still
    /// starting is dropped, unless it is asking for the microphone, which is what sent Lumi to the background.
    /// </summary>
    public void FinishVoiceInBackground()
    {
        if (_voicePhase == VoicePhase.Recording || (_voicePhase == VoicePhase.Starting && !_askingForMicrophone))
            FinishVoice();
    }

    /// <summary>Another PC: what this one was hearing is thrown away.</summary>
    private void ResetVoiceForHost()
    {
        if (_dictation is { } dictation)
        {
            EndVoice();
            _ = dictation.CancelAsync();
        }
        ForgetUnsentDictation();
        DismissVoiceNotice();
        IsVoiceSheetOpen = false;
        _voiceReadyHost = -1;
    }

    private async Task<RemoteVoiceState?> GetVoiceStateAsync(string action)
    {
        try
        {
            var result = await _sink.SendCommandAsync(new RemoteCommand(action));
            return result.Ok ? result.Voice : null;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Mobile] Voice status failed: {ex.Message}");
            return null;
        }
    }

    // ── The voice sheet: setting the PC's speech model up, and the microphone ──────────────────

    private void OpenVoiceSheet(RemoteVoiceState? state)
    {
        ShowVoiceState(state ?? new RemoteVoiceState { State = RemoteVoice.States.NeedsModel });
        IsVoiceSheetOpen = true;
    }

    private void ShowVoiceState(RemoteVoiceState state)
    {
        var megabytes = Math.Max(1, (state.DownloadBytes + 500_000) / 1_000_000);
        VoiceSetupText = Strings.Get("VoiceSetupBody", megabytes);
        VoiceDownloadPercent = state.DownloadBytes > 0
            ? Math.Clamp(state.ReceivedBytes * 100.0 / state.DownloadBytes, 0, 100)
            : 0;
        VoiceDownloadText = Strings.Get(ShowsLikePc ? "Voice_DownloadProgress" : "VoiceDownloadProgress", state.ReceivedBytes / 1_000_000, megabytes);
        switch (state.State)
        {
            case RemoteVoice.States.Ready:
                _voiceReadyHost = Volatile.Read(ref _hostGeneration);
                if (ShowsLikePc)
                {
                    // The download was asked for by the microphone, so it listens now.
                    IsVoiceSheetOpen = false;
                    _ = BeginVoiceAsync();
                    break;
                }
                VoiceSheetMode = VoiceSheetMode.Ready;
                break;
            case RemoteVoice.States.Downloading:
                VoiceSheetMode = VoiceSheetMode.Downloading;
                WatchVoiceDownload();
                break;
            default:
                VoiceSheetMode = state.DownloadFailed ? VoiceSheetMode.DownloadFailed : VoiceSheetMode.SetUp;
                break;
        }
    }

    /// <summary>"Download to PC": the PC downloads its speech model, which carries on even if the phone looks away.</summary>
    [RelayCommand]
    private async Task InstallVoiceModelAsync()
    {
        var host = Volatile.Read(ref _hostGeneration);
        VoiceSheetMode = VoiceSheetMode.Downloading;
        var state = await GetVoiceStateAsync(RemoteProtocol.Actions.InstallVoice);
        if (!IsCurrentHost(host) || !IsVoiceSheetOpen)
            return;
        if (state is null)
        {
            VoiceSheetMode = VoiceSheetMode.DownloadFailed;
            return;
        }
        ShowVoiceState(state);
    }

    [RelayCommand]
    private async Task CancelVoiceDownloadAsync()
    {
        StopWatchingVoiceDownload();
        IsVoiceSheetOpen = false;
        await GetVoiceStateAsync(RemoteProtocol.Actions.CancelVoiceInstall);
    }

    [RelayCommand]
    private void CloseVoiceSheet() => IsVoiceSheetOpen = false;

    [RelayCommand]
    private void OpenMicrophoneSettings()
    {
        IsVoiceSheetOpen = false;
        MobilePlatformServices.VoiceRecorder.OpenSettings();
    }

    partial void OnIsVoiceSheetOpenChanged(bool value)
    {
        if (!value)
            StopWatchingVoiceDownload();
        NotifyVoiceCards();
    }

    partial void OnVoiceSheetModeChanged(VoiceSheetMode value) => NotifyVoiceCards();

    /// <summary>While the sheet shows the download, the PC is asked how it is going once a second.</summary>
    private void WatchVoiceDownload()
    {
        if (_voiceSheetWatch is not null)
            return;
        var watch = new CancellationTokenSource();
        _voiceSheetWatch = watch;
        _ = WatchVoiceDownloadAsync(watch, Volatile.Read(ref _hostGeneration));
    }

    private void StopWatchingVoiceDownload()
    {
        _voiceSheetWatch?.Cancel();
        _voiceSheetWatch = null;
    }

    private async Task WatchVoiceDownloadAsync(CancellationTokenSource watch, long host)
    {
        try
        {
            while (true)
            {
                await Task.Delay(VoiceDownloadPollInterval, watch.Token);
                var state = await GetVoiceStateAsync(RemoteProtocol.Actions.VoiceStatus);
                if (watch.IsCancellationRequested || !IsCurrentHost(host))
                    return;
                if (state is null)
                    continue;
                var done = state.State != RemoteVoice.States.Downloading;
                _post(() =>
                {
                    if (!ReferenceEquals(_voiceSheetWatch, watch) || !IsVoiceSheetOpen)
                        return;
                    if (done)
                        _voiceSheetWatch = null;
                    ShowVoiceState(state);
                });
                if (done)
                    return;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
