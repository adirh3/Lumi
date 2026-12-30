using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;
using Lumi.UI;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;
using StrataTheme.Controls;

namespace Lumi.Mobile.ViewModels;

/// <summary>How one live streaming delta related to the transcript the phone shows.</summary>
internal enum StreamDeltaOutcome
{
    /// <summary>The visible text grew.</summary>
    Applied,

    /// <summary>Another chat, or text the phone already shows.</summary>
    Ignored,

    /// <summary>The row is not in the transcript yet.</summary>
    Missing,

    /// <summary>The delta starts beyond, or disagrees with, the visible text.</summary>
    Gap
}

/// <summary>
/// The open chat: transcript, live status and composer state. All mutations funnel through
/// <see cref="ApplyTranscript"/> / <see cref="ApplyDelta"/> so the server stays the source of truth
/// and a dropped SSE frame can never leave the phone showing something the desktop isn't.
/// </summary>
public sealed partial class MobileChatViewModel : ObservableObject
{
    private static readonly TimeSpan PendingRetryReplayWindow = TimeSpan.FromMinutes(9);
    private readonly IRemoteCommandSink _sink;
    private readonly Func<DateTimeOffset> _now;
    private readonly Action<Action> _post;
    private readonly SemaphoreSlim _configurationGate = new(1, 1);
    private readonly List<(ChatSurfaceIdentity Surface, long HostGeneration, CancellationTokenSource Cancellation)> _stagedSends = [];
    private readonly List<ChatSurfaceIdentity> _runOptionsSendsInFlight = [];
    private string? _preferredModel;
    private long _revision = -1;
    private string? _revisionEpoch;
    private string? _transcriptVersion;
    private long _hostGeneration;
    private long _blankSurfaceGeneration;
    private long? _blankSendInFlightGeneration;
    private long _surfaceActivationGeneration;
    private long _statusVersion;
    /// <summary>Statuses a transcript carried. They leave <see cref="StatusVersion"/> alone, so Stop counts them
    /// separately.</summary>
    private long _transcriptStatusCount;
    private long _copilotUsageVersion;
    private readonly Dictionary<Guid, string> _pendingStopRequestIds = [];
    // Steer Edits whose answer may not have arrived, by chat and message.
    private readonly Dictionary<(Guid ChatId, string MessageId), SteerEdit> _steerEdits = [];
    private readonly Dictionary<ChatSurfaceIdentity, DraftState> _drafts = [];
    private readonly Dictionary<ChatSurfaceIdentity, ChatSurfaceIdentity> _surfaceMappings = [];
    private CancellationTokenSource? _fileSuggestionCts;
    private long _fileSuggestionVersion;
    private bool _restoringDraftState;
    private bool _useByokOnly;
    private int _uploadsInFlight;

    /// <summary>
    /// Set while server state is being written into the selection properties. Their setters push a
    /// <c>configure_chat</c> command, so without this guard every status frame would bounce straight
    /// back to the desktop and the two ends would fight over the chat's configuration.
    /// </summary>
    private bool _applyingServerState;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSubmitInteractions))]
    [NotifyPropertyChangedFor(nameof(ShowFollowUpSuggestions))]
    [NotifyPropertyChangedFor(nameof(ShowNewChatWorktree))]
    [NotifyPropertyChangedFor(nameof(CanAskLumi))]
    private Guid _chatId;
    [ObservableProperty] private string _title = "";
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand), nameof(QueueSendCommand), nameof(StopAndSendCommand))]
    [NotifyPropertyChangedFor(nameof(HasUnsentWork))]
    [NotifyPropertyChangedFor(nameof(ShowFollowUpSuggestions))]
    private string _promptText = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBackgroundActivity))]
    [NotifyPropertyChangedFor(nameof(CanSubmitInteractions))]
    [NotifyPropertyChangedFor(nameof(ShowFollowUpSuggestions))]
    [NotifyPropertyChangedFor(nameof(QueuedSendActionLabel), nameof(QueuedSendActionHelp))]
    private bool _isBusy;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBackgroundActivity))]
    [NotifyPropertyChangedFor(nameof(ShowFollowUpSuggestions))]
    private bool _isStreaming;
    /// <summary>The turn is a job run that has not notified: busy, but not Lumi typing or thinking.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowThinking))]
    [NotifyPropertyChangedFor(nameof(ShowsWorkingIndicator))]
    private bool _isQuietJobRun;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBackgroundActivity))]
    private bool _isSessionActive;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand), nameof(QueueSendCommand), nameof(StopAndSendCommand))]
    [NotifyPropertyChangedFor(nameof(CanSubmitInteractions))]
    [NotifyPropertyChangedFor(nameof(ShowFollowUpSuggestions))]
    [NotifyPropertyChangedFor(nameof(CanAskLumi))]
    private bool _isLoading;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(QueueSendCommand))]
    [NotifyPropertyChangedFor(nameof(ComposerQueueCommand))]
    private bool _supportsQueuedSends;
    [ObservableProperty] private string? _statusText;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReadStateActionLabel))]
    private bool? _hasUnreadMessages;

    public string ReadStateActionLabel => Strings.Get(HasUnreadMessages == true ? "MarkAsRead" : "MarkAsUnread");

    [ObservableProperty] private string? _errorText;

    [ObservableProperty] private string? _transcriptErrorText;
    [ObservableProperty] private long _contextCurrentTokens;
    [ObservableProperty] private long _contextTokenLimit;
    [ObservableProperty] private int _windowStartMessageIndex;
    [ObservableProperty] private int _windowEndMessageIndex;
    [ObservableProperty] private int _totalRawMessageCount;
    [ObservableProperty] private bool _hasEarlierMessages;
    [ObservableProperty] private bool _hasLaterMessages;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand), nameof(QueueSendCommand), nameof(StopAndSendCommand))]
    [NotifyPropertyChangedFor(nameof(ShowFollowUpSuggestions))]
    private bool _isLatestWindow = true;
    [ObservableProperty] private bool _hasNewerActivity;

    // ── Composer configuration. Setting any of these configures the chat on the PC. ──
    [ObservableProperty] private string? _model;
    [ObservableProperty] private string? _quality;
    [ObservableProperty] private string? _contextWindowTier;
    [ObservableProperty] private string? _agentName;
    [ObservableProperty] private string? _agentValue;
    [ObservableProperty] private string _agentGlyph = "◉";
    [ObservableProperty] private string? _projectName;
    [ObservableProperty] private string? _projectValue;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNewChatWorktree))]
    private bool _useWorktree;

    private readonly Dictionary<Guid, RemoteProject> _projectCatalog = [];
    private bool _worktreeChoiceExplicit;
    private bool _hasAuthoritativeTranscript;
    private bool _supportsAtomicWorktreeSelection = true;

    public bool CanChooseWorktree =>
        _supportsAtomicWorktreeSelection &&
        HasConfirmedEmptyHistory &&
        CanChangeProjectSelection &&
        !HasPendingReplay &&
        TryGetSelectedProject(out var project) &&
        project.IsCodingProject;

    public bool CanChangeProjectSelection =>
        !HasPendingReplay &&
        !IsCurrentBlankSendInFlight &&
        (HasChat || !IsWorking) &&
        !(ChatId != Guid.Empty &&
          UseWorktree &&
          _hasAuthoritativeTranscript &&
          TotalRawMessageCount > 0);

    public bool IsLocalWorkspaceSelected => !UseWorktree;

    public bool ShowNewChatWorktree => ChatId == Guid.Empty && UseWorktree;

    public string WorkspaceSummary => Strings.Get(UseWorktree ? "NewWorktree" : "LocalCheckout");

    public void ApplyRemoteProtocolVersion(int protocolVersion)
    {
        var supportsWorktrees = RemoteProtocol.IsCompatibleVersion(protocolVersion);
        if (_supportsAtomicWorktreeSelection == supportsWorktrees)
            return;

        _supportsAtomicWorktreeSelection = supportsWorktrees;
        if (!supportsWorktrees)
        {
            _pendingConfiguration.RemoveScalar("worktree");
            _worktreeChoiceExplicit = false;
            UseWorktree = false;
        }

        OnPropertyChanged(nameof(CanChooseWorktree));
        OnPropertyChanged(nameof(RunSettingsSummary));
    }

    /// <summary>
    /// Files the user attached but has not sent yet, as absolute paths ON THE PC.
    ///
    /// <para>Uploaded the moment they are picked rather than at send: an upload can fail or be slow,
    /// and finding that out after tapping send — with the message already gone — would be worse than
    /// finding out while still composing.</para>
    /// </summary>
    public ObservableCollection<PendingAttachment> Attachments { get; } = [];

    public bool HasAttachments => Attachments.Count > 0;

    private bool HasPendingSend =>
        SendCommand.IsRunning || QueueSendCommand.IsRunning || StopAndSendCommand.IsRunning;

    internal bool HasPendingOperation =>
        IsUploading
        || IsPickingAttachment
        || _uploadsInFlight > 0
        || HasPendingSend
        || IsDictating;

    internal bool HasUnsentWork => PromptText.Length > 0 || HasUnfinishedQueuedEdits || _steerEdits.Count > 0
        || HasWorkOutsideWebResume
        || _drafts.Any(draft => !IsCurrentSurface(draft.Key) && draft.Value.HasUnsentWork);

    // The browser restores every chat's text and chat references, and queued edits, not the other draft state.
    internal bool HasWorkOutsideWebResume =>
        HasAttachments
        || HasPendingReply
        || HasPendingComments
        || HasPendingOperation
        || HasPendingConfiguration
        || HasPendingReplay
        || _approvals.Exists(static approval => approval.HasNote)
        || Turns.SelectMany(turn => turn.Items).OfType<QuestionItemViewModel>()
            .Any(question => question.HasAnswerDraft && question.IsPending)
        || _drafts.Any(draft => !IsCurrentSurface(draft.Key) && draft.Value.HasWorkOutsideWebResume);

    internal void NotifyUnsentWorkChanged() => OnPropertyChanged(nameof(HasUnsentWork));

    internal long StatusVersion => Volatile.Read(ref _statusVersion);
    internal long CopilotUsageVersion => Volatile.Read(ref _copilotUsageVersion);

    /// <summary>An upload in flight, so the composer can show progress instead of appearing to hang.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand), nameof(QueueSendCommand), nameof(StopAndSendCommand))]
    [NotifyPropertyChangedFor(nameof(HasUnsentWork))]
    [NotifyPropertyChangedFor(nameof(ShowFollowUpSuggestions))]
    private bool _isUploading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnsentWork))]
    private bool _isPickingAttachment;

    /// <summary>
    /// Asks the view to open the file picker. The picker needs a TopLevel, which a view model has
    /// no business holding, so the view subscribes and calls back into <see cref="AttachFileAsync"/>.
    /// </summary>
    [RelayCommand]
    private void PickAttachment() => AttachmentPickRequested?.Invoke();

    public event Action? AttachmentPickRequested;

    /// <summary>
    /// The phone can take a photo for the next message: the Android app on a phone with a camera, or the web
    /// app in a mobile browser.
    /// </summary>
    public bool CanTakePhoto => Services.MobilePlatformServices.PhotoCapture.IsAvailable;

    /// <summary>
    /// Asks the view to take a photo and attach it, as <see cref="AttachmentPickRequested"/> asks it to
    /// pick files: the view reads the photo and calls back into <see cref="AttachFileAsync"/>.
    /// </summary>
    public event Action? PhotoCaptureRequested;

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SearchFilesAsync(string? rawQuery)
    {
        _fileSuggestionCts?.Cancel();
        _fileSuggestionCts?.Dispose();
        var cts = new CancellationTokenSource();
        _fileSuggestionCts = cts;

        if (_sink is not IRemoteFileSuggestionSink suggestionSink)
        {
            AvailableFiles.Clear();
            return;
        }

        var version = Interlocked.Increment(ref _fileSuggestionVersion);
        var hostGeneration = Volatile.Read(ref _hostGeneration);
        var surface = CurrentSurface;
        var activation = Volatile.Read(ref _surfaceActivationGeneration);
        var query = rawQuery?.Trim() ?? "";
        var projectId = Guid.TryParse(ProjectValue, out var parsedProjectId)
            ? parsedProjectId
            : (Guid?)null;
        try
        {
            await Task.Delay(90, cts.Token);
            var suggestions = await suggestionSink.GetFileSuggestionsAsync(
                ChatId == Guid.Empty ? null : ChatId,
                projectId,
                query,
                cts.Token);
            var items = suggestions?.Items ?? [];
            _post(() =>
            {
                if (cts.IsCancellationRequested
                    || version != Volatile.Read(ref _fileSuggestionVersion)
                    || !IsCurrentHost(hostGeneration)
                    || !IsCurrentSurfaceActivation(surface, activation))
                {
                    return;
                }

                SyncCatalog(AvailableFiles, items, "📄");
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (version == Volatile.Read(ref _fileSuggestionVersion)
                && IsCurrentHost(hostGeneration)
                && IsCurrentSurfaceActivation(surface, activation))
            {
                _post(AvailableFiles.Clear);
            }
            Trace.TraceWarning($"[Mobile] File suggestions failed: {ex}");
        }
    }

    [RelayCommand]
    private void SelectFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        CancelFileSuggestionSearch();
        var fileName = FileNameFromRemotePath(filePath);
        ApplyUploadedAttachment(
            CurrentSurface,
            new PendingAttachment(
                string.IsNullOrWhiteSpace(fileName) ? filePath : fileName,
                filePath));
        AvailableFiles.Clear();
    }

    internal static string FileNameFromRemotePath(string path)
    {
        var normalized = path.Replace('\\', '/').TrimEnd('/');
        var separator = normalized.LastIndexOf('/');
        return separator >= 0 && separator + 1 < normalized.Length
            ? normalized[(separator + 1)..]
            : normalized;
    }

    private void CancelFileSuggestionSearch()
    {
        _fileSuggestionCts?.Cancel();
        _fileSuggestionCts?.Dispose();
        _fileSuggestionCts = null;
        Interlocked.Increment(ref _fileSuggestionVersion);
    }

    /// <summary>
    /// Hands one file to <paramref name="attach"/>, which uploads it, unless it is over the upload limit.
    ///
    /// <para>Size is checked BEFORE reading. The upload encodes as base64, so a file costs roughly 2.4x
    /// its size in managed memory before it ever leaves the phone — reading a video first and validating
    /// afterwards is how you turn "too big" into an OutOfMemoryException that no catch block can usefully
    /// recover from.</para>
    /// </summary>
    internal async Task AttachBoundedAsync(
        string fileName,
        long size,
        Func<Task<Stream>> openRead,
        Func<string, ReadOnlyMemory<byte>, Task> attach,
        Action<string>? reportTooLarge = null)
    {
        reportTooLarge ??= message => ErrorText = message;
        if (size > RemoteProtocol.MaxUploadBytes)
        {
            reportTooLarge(MobileAttachmentReader.FileTooLargeMessage(fileName, size));
            return;
        }

        await using var stream = await openRead();
        var read = await MobileAttachmentReader.ReadBoundedAsync(
            stream,
            checked((int)RemoteProtocol.MaxUploadBytes));
        using var buffer = read.Buffer;
        if (read.IsTooLarge)
        {
            reportTooLarge(MobileAttachmentReader.FileTooLargeMessage(fileName, size: null));
            return;
        }

        // GetBuffer avoids a second full-size copy that ToArray would make.
        await attach(
            fileName,
            buffer.GetBuffer().AsMemory(0, (int)buffer.Length));
    }


    /// <summary>
    /// Uploads a picked file and stages it for the next message.
    ///
    /// <para>Never throws. Its callers are <c>async void</c> event handlers, and the upload
    /// crosses the network — a dropped Wi-Fi association mid-send would otherwise escape as an
    /// unhandled exception and kill the process rather than showing a message.</para>
    /// </summary>
    public Task AttachFileAsync(string fileName, ReadOnlyMemory<byte> content) =>
        AttachFileAsync(fileName, content, Volatile.Read(ref _hostGeneration), CurrentSurface);

    private async Task AttachFileAsync(
        string fileName,
        ReadOnlyMemory<byte> content,
        long hostGeneration,
        ChatSurfaceIdentity surface)
    {
        BeginUpload(hostGeneration, surface);
        try
        {
            var result = await _sink.UploadAsync(fileName, content);
            if (!IsCurrentHost(hostGeneration))
                return;

            if (!result.Ok || result.Path is not { Length: > 0 } path)
            {
                ApplyUploadError(
                    surface,
                    result.Error ?? Strings.Get("ReceiveFileFailed"));
                return;
            }

            ApplyUploadedAttachment(
                surface,
                new PendingAttachment(result.FileName ?? fileName, path));
        }
        catch (Exception ex)
        {
            if (!IsCurrentHost(hostGeneration))
                return;

            ApplyUploadError(surface, Strings.Get("SendFileFailed"));
            Trace.TraceWarning($"[Mobile] Upload failed: {ex}");
        }
        finally
        {
            EndUpload(hostGeneration, surface);
        }
    }

    private void BeginUpload(long hostGeneration, ChatSurfaceIdentity surface)
    {
        _attachmentUploads.Add((hostGeneration, surface));
        _uploadsInFlight++;
        // Progress shows on the draft on screen; a file can be bound for one that is not.
        if (IsCurrentHost(hostGeneration) && IsCurrentSurface(ResolveSurface(surface)))
            IsUploading = true;
    }

    private void EndUpload(long hostGeneration, ChatSurfaceIdentity surface)
    {
        _attachmentUploads.Remove((hostGeneration, surface));
        if (IsCurrentHost(hostGeneration) && IsCurrentSurface(ResolveSurface(surface)))
            IsUploading = HasAttachmentUpload;
        _uploadsInFlight--;
        OnPropertyChanged(nameof(HasUnsentWork));
    }

    /// <summary>The draft and PC on screen when Take photo was tapped, until the photo is staged or dropped.</summary>
    private PhotoDestination? _photoDestination;

    /// <summary>
    /// Take photo was tapped: the photo belongs to the draft and PC on screen now, even if another chat is
    /// opened while it is taken, and that draft's Send waits for it until <see cref="EndPhotoCapture"/>.
    /// </summary>
    internal void BeginPhotoCapture()
    {
        _photoDestination = new PhotoDestination(Volatile.Read(ref _hostGeneration), CurrentSurface);
        NotifySendCommandsCanExecuteChanged();
    }

    /// <summary>Uploads the taken photo to the draft it was taken for, or drops it once another PC is paired.</summary>
    internal Task AttachPhotoAsync(string fileName, ReadOnlyMemory<byte> content) =>
        _photoDestination is { } destination && IsCurrentHost(destination.HostGeneration)
            ? AttachFileAsync(fileName, content, destination.HostGeneration, destination.Surface)
            : Task.CompletedTask;

    /// <summary>The photo is staged, or the capture ended without one: its draft can send again.</summary>
    internal void EndPhotoCapture()
    {
        _photoDestination = null;
        NotifySendCommandsCanExecuteChanged();
    }

    private bool IsTakingPhotoForCurrentDraft =>
        _photoDestination is { } destination
        && IsCurrentHost(destination.HostGeneration)
        && IsCurrentSurface(destination.Surface);

    [RelayCommand]
    private void RemoveAttachment(PendingAttachment? attachment)
    {
        if (attachment is not null && Attachments.Remove(attachment))
        {
            ClearPendingRetryIfPayloadChanged();
            OnPropertyChanged(nameof(HasAttachments));
            NotifySendCommandsCanExecuteChanged();
        }
    }

    public MobileChatViewModel(IRemoteCommandSink sink, Action<Action>? post = null)
        : this(sink, static () => DateTimeOffset.UtcNow, post)
    {
    }

    internal MobileChatViewModel(
        IRemoteCommandSink sink,
        Func<DateTimeOffset> now,
        Action<Action>? post = null)
    {
        _sink = sink;
        _now = now;
        _post = post ?? (static action => action());
        Header = new ChatHeaderViewModel(this, sink as IRemoteChatDetailsSink);
        Header.RunningListClosing += () => IsRunningSheetOpen = false;

        // The composer adds a picked skill / MCP straight into these collections, so watching them
        // is the only way to learn about a "+" menu selection. Adds made by ApplyStatus are ignored
        // via _applyingServerState, leaving only the ones the user actually made on the phone.
        SkillChips.CollectionChanged += (_, e) => PushChipAdditions(e, "addSkills");
        McpChips.CollectionChanged += (_, e) => PushChipAdditions(e, "addMcps");
        AvailableModels.CollectionChanged += (_, _) => _modelCatalogRevision++;
        InitializeComposerContext();
        Attachments.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasUnsentWork));
            OnPropertyChanged(nameof(ShowFollowUpSuggestions));
        };
        Suggestions.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowFollowUpSuggestions));
        QueuedMessages.CollectionChanged += OnQueuedMessagesChanged;
        InitializeQuotes();
        SendCommand.PropertyChanged += OnSendActivityChanged;
        QueueSendCommand.PropertyChanged += OnSendActivityChanged;
        StopAndSendCommand.PropertyChanged += OnSendActivityChanged;
    }

    private void OnSendActivityChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SendCommand.IsRunning))
        {
            NotifySendCommandsCanExecuteChanged();
            OnPropertyChanged(nameof(HasUnsentWork));
            OnPropertyChanged(nameof(ShowFollowUpSuggestions));
        }
    }

    private void NotifySendCommandsCanExecuteChanged()
    {
        SendCommand.NotifyCanExecuteChanged();
        QueueSendCommand.NotifyCanExecuteChanged();
        StopAndSendCommand.NotifyCanExecuteChanged();
    }

    private void PushChipAdditions(NotifyCollectionChangedEventArgs e, string key)
    {
        if (_applyingServerState || _restoringDraftState
            || e.Action != NotifyCollectionChangedAction.Add || e.NewItems is null)
            return;

        foreach (var item in e.NewItems)
        {
            if (ChipName(item) is { Length: > 0 } name)
                _ = ConfigureAsync(key, name);
        }
    }

    public ObservableCollection<TranscriptTurnViewModel> Turns { get; } = [];

    private bool _isConfirmingTranscript;

    /// <summary>
    /// The chat shows the phone's copy, or an early read, that the desktop has not confirmed yet. It is shown at once,
    /// but it neither sends, answers, edits nor reacts until a read made after the subscription confirms what it
    /// shows: the chat may have moved on in between.
    /// </summary>
    internal bool IsConfirmingTranscript
    {
        get => _isConfirmingTranscript;
        set
        {
            if (!SetProperty(ref _isConfirmingTranscript, value))
                return;
            NotifySendCommandsCanExecuteChanged();
            OnPropertyChanged(nameof(AwaitsPc));
            OnPropertyChanged(nameof(CanAskLumi));
            OnPropertyChanged(nameof(CanSubmitInteractions));
            OnPropertyChanged(nameof(CanEditSelectedMessage));
            OnPropertyChanged(nameof(CanReactToSelectedMessage));
            OnPropertyChanged(nameof(CanAnswerRequests));
            OnPropertyChanged(nameof(CanNavigateTranscript));
            RefreshMessageActions();
            RefreshApprovalActions();
            if (value)
                return;
            // Pictures the phone didn't have when it showed the chat can be read now.
            foreach (var answer in Turns.SelectMany(turn => turn.AllItems).OfType<AssistantItemViewModel>())
                answer.StartInlineImagesIfNeeded();
        }
    }

    /// <summary>
    /// The questions and input requests the chat shows can be answered: not before the desktop confirms them.
    /// </summary>
    public bool CanAnswerRequests => !IsConfirmingTranscript;

    private bool _isConnected;

    /// <summary>The phone's link to the PC is live. Without it, earlier messages come from the phone's own copy.</summary>
    internal bool IsConnected
    {
        get => _isConnected;
        set
        {
            if (SetProperty(ref _isConnected, value))
            {
                OnPropertyChanged(nameof(CanNavigateTranscript));
                OnPropertyChanged(nameof(CanAskLumi));
            }
        }
    }

    /// <summary>The chat isn't on this phone and the PC can't be reached; it opens as soon as the PC can.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty), nameof(AwaitsPc), nameof(CanAskLumi))]
    [NotifyCanExecuteChangedFor(nameof(SendCommand), nameof(QueueSendCommand), nameof(StopAndSendCommand))]
    private bool _isWaitingForPc;

    /// <summary>Ends a load that only the PC can finish.</summary>
    internal void WaitForPc()
    {
        // In this order the chat doesn't pass for an empty one in between.
        IsWaitingForPc = true;
        IsLoading = false;
    }

    /// <summary>The app has started and its PC hasn't answered yet: a new chat, with nothing to confirm, waits too.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AwaitsPc), nameof(CanAskLumi))]
    [NotifyCanExecuteChangedFor(nameof(SendCommand), nameof(QueueSendCommand), nameof(StopAndSendCommand))]
    private bool _isBeforeFirstConnection;

    /// <summary>
    /// The PC has yet to say how this chat stands. A draft can be written meanwhile, and send stays quiet until it goes.
    /// </summary>
    public bool AwaitsPc => IsBeforeFirstConnection || IsConfirmingTranscript || IsWaitingForPc;

    /// <summary>
    /// The desktop no longer has what the chat shows, or answered for another: the unconfirmed turns go, and the chat
    /// is left as a first open that could not be read.
    /// </summary>
    internal void DiscardUnconfirmedTranscript()
    {
        if (!IsConfirmingTranscript)
            return;

        DisposeTurns();
        ExitCompanionMode();
        Turns.Clear();
        _revision = -1;
        _transcriptVersion = null;
        _hasAuthoritativeTranscript = false;
        WindowStartMessageIndex = 0;
        WindowEndMessageIndex = 0;
        TotalRawMessageCount = 0;
        ReadThroughMessageCount = 0;
        HasEarlierMessages = false;
        HasLaterMessages = false;
        IsLatestWindow = true;
        HasNewerActivity = false;
        IsConfirmingTranscript = false;
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(IsInitialLoading));
    }

    public ObservableCollection<string> Suggestions { get; } = [];

    private bool _showFollowUpSuggestions = true;
    private bool HasFollowUps =>
        _showFollowUpSuggestions && HasChat && Suggestions.Count > 0 && !IsWorking && !IsLoading && IsLatestWindow && !IsAwaitingInput
        && !HasPendingSend;

    /// <summary>On a phone they make room for what is being written.</summary>
    public bool ShowFollowUpSuggestions => HasFollowUps && PromptText.Length == 0 && !HasAttachments && !IsUploading;

    /// <summary>The three static starters shown when the desktop has nothing more specific.</summary>
    private static ChatStarter[] DefaultStarters =>
    [
        new("plan", Strings.Get("StarterPlanDay"), "Plan my day"),
        new("search", Strings.Get("StarterResearch"), "Research a topic"),
        new("create", Strings.Get("StarterCreateDocument"), "Create a document")
    ];
    private IReadOnlyList<ChatStarter>? _desktopStarters;

    internal void ApplyNewChatStarters(IReadOnlyList<RemoteChatStarter>? starters)
    {
        _desktopStarters = starters is { Count: > 0 }
            ? starters.Take(3).Select(starter =>
                new ChatStarter("", starter.Label, starter.Prompt, starter.Glyph)).ToArray()
            : null;
        OnPropertyChanged(nameof(Starters));
    }

    internal void ApplyStartSetup(RemoteChatSetup setup)
    {
        _pendingConfiguration.SetScalar("useChatSetup", "true");
        SetComposerProject(setup.ProjectId?.ToString(), setup.ProjectName);
        SetComposerAgent(setup.AgentId?.ToString(), setup.AgentName, setup.AgentGlyph);
        if (setup.Model is { Length: > 0 } model)
            Model = model;
        if (setup.Quality is { Length: > 0 } quality)
            Quality = quality;
        _worktreeChoiceExplicit = true;
        UseWorktree = setup.ProjectId is not null && setup.UseWorktree;
        if (CanChooseWorktree)
            _pendingConfiguration.SetScalar("worktree", UseWorktree ? "true" : "false");
    }

    // The draft's own choices from before the first setup was applied to it, so tapping the applied
    // setup again puts them back, as on the desktop. Only what a setup changes is kept: the prompt,
    // attachments, skills and connectors stay as the user left them. A new surface forgets it.
    private SetupBaseline? _setupBaseline;

    private static readonly string[] SetupScalarKeys =
        ["useChatSetup", "model", "quality", "contextWindowTier", "agent", "agentId", "project", "projectId", "worktree"];

    private sealed record SetupBaseline(
        string? Model,
        string? Quality,
        string? ContextWindowTier,
        string? AgentValue,
        string? AgentName,
        string AgentGlyph,
        string? ProjectValue,
        string? ProjectName,
        bool UseWorktree,
        bool WorktreeChoiceExplicit,
        IReadOnlyDictionary<string, string> PendingScalars);

    internal bool HasDraftBeforeSetup => _setupBaseline is not null;

    /// <summary>Remembers the draft before a setup is first applied to it; later setups keep that one.</summary>
    internal void RememberDraftBeforeSetup()
    {
        if (_setupBaseline is not null)
            return;

        var pendingScalars = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in SetupScalarKeys)
        {
            if (_pendingConfiguration.TryGetScalar(key, out var value))
                pendingScalars[key] = value;
        }

        _setupBaseline = new SetupBaseline(
            Model, Quality, ContextWindowTier, AgentValue, AgentName, AgentGlyph,
            ProjectValue, ProjectName, UseWorktree, _worktreeChoiceExplicit, pendingScalars);
    }

    /// <summary>Puts back the draft the first setup replaced.</summary>
    internal void RestoreDraftBeforeSetup()
    {
        if (_setupBaseline is not { } baseline)
            return;

        _setupBaseline = null;
        _restoringDraftState = true;
        try
        {
            // The model first: it re-derives the efforts and context tiers the draft can use.
            Model = baseline.Model;
            Quality = baseline.Quality;
            ContextWindowTier = baseline.ContextWindowTier;
            AgentValue = baseline.AgentValue;
            AgentName = baseline.AgentName;
            AgentGlyph = baseline.AgentGlyph;
            ProjectValue = baseline.ProjectValue;
            ProjectName = baseline.ProjectName;
            _worktreeChoiceExplicit = baseline.WorktreeChoiceExplicit;
            UseWorktree = baseline.UseWorktree;

            // Those selections re-derive some of what the first message carries, so the draft's own
            // goes back last, without the setup's marker.
            foreach (var key in SetupScalarKeys)
            {
                if (baseline.PendingScalars.TryGetValue(key, out var value))
                    _pendingConfiguration.SetScalar(key, value);
                else
                    _pendingConfiguration.RemoveScalar(key);
            }
        }
        finally
        {
            _restoringDraftState = false;
        }

        OnPropertyChanged(nameof(CanChooseWorktree));
        OnPropertyChanged(nameof(HasUnsentWork));
    }

    /// <summary>
    /// What an empty chat offers before the user has typed anything. An empty canvas gives no clue
    /// what Lumi can actually do, and on a phone — where typing is the expensive part — a tap that
    /// fills the composer is worth far more than it is on a desktop.
    ///
    /// <para>These belong on the canvas, not in the composer. A suggestion chip stacked above the
    /// input steals height from the one control the user came for, and on a phone that is the
    /// difference between seeing two lines of your draft and seeing four.</para>
    /// </summary>
    public IReadOnlyList<ChatStarter> Starters => Suggestions.Count > 0
        ? [.. Suggestions.Take(3).Select(text => new ChatStarter("chat", text))]
        : _desktopStarters ?? DefaultStarters;

    public ObservableCollection<string> AvailableModels { get; } = [];

    public ObservableCollection<string> QualityLevels { get; } = [];

    public ObservableCollection<string> ContextWindowTiers { get; } = [];

    /// <summary>Skills attached to this chat, as composer chips.</summary>
    public ObservableCollection<StrataComposerChip> SkillChips { get; } = [];

    /// <summary>MCP servers attached to this chat, as composer chips.</summary>
    public ObservableCollection<StrataComposerChip> McpChips { get; } = [];

    public ObservableCollection<StrataComposerChip> AvailableAgents { get; } = [];
    public ObservableCollection<StrataComposerChip> AvailableSkills { get; } = [];
    public ObservableCollection<StrataComposerChip> AvailableMcps { get; } = [];
    public ObservableCollection<StrataComposerChip> AvailableProjects { get; } = [];
    public ObservableCollection<StrataComposerChip> AvailableFiles { get; } = [];

    public bool HasChat => ChatId != Guid.Empty;

    public bool HasBackgroundActivity => IsSessionActive && !IsBusy && !IsStreaming && !IsPaused;

    // Comments say something without words, as on the desktop.
    private bool HasSendDraft => !string.IsNullOrWhiteSpace(PromptText) || HasAttachments || HasPendingComments;

    /// <summary>Offers queueing only when the PC accepts that action.</summary>
    public IAsyncRelayCommand? ComposerQueueCommand => SupportsQueuedSends ? QueueSendCommand : null;

    /// <summary>
    /// True when the blank surface has become the user's work rather than the untouched launch
    /// surface. An initial desktop snapshot may choose the launch chat, but must never replace this.
    /// </summary>
    public bool HasStagedBlankState =>
        ChatId == Guid.Empty &&
        (PromptText.Length > 0 ||
         HasAttachments ||
         IsUploading ||
         IsBusy ||
         Turns.Count > 0 ||
         !_pendingConfiguration.IsEmpty);

    /// <summary>There is nothing in this chat yet, as opposed to a chat that could not be read.</summary>
    public bool IsEmpty => Turns.Count == 0 && !IsLoading && !IsWaitingForPc && !(HasChat && TranscriptErrorText is not null);

    public bool IsInitialLoading => IsLoading && Turns.Count == 0;

    internal bool IsApplyingTranscript { get; private set; }

    public event Action? TranscriptApplied;

    // A page read while the open's subscription travels would be taken for a confirmation. Without the PC nothing
    // travels, and pages come from the phone's copy.
    public bool CanNavigateTranscript => !IsLoading && (!IsConfirmingTranscript || !IsConnected);

    public string NewerActivityLabel => HasNewerActivity
        ? Strings.Get("NewerActivityAvailable")
        : Strings.Get("NewerActivity");

    public string WindowSummary => TotalRawMessageCount == 0
        ? ""
        : Strings.Get("ActivityWindow", WindowStartMessageIndex + 1, WindowEndMessageIndex, TotalRawMessageCount);

    /// <summary>
    /// The transcript-level "thinking" row. It is asserted optimistically in the same frame as the
    /// user's message, then yields only once another visible response row can take over.
    /// </summary>
    public bool ShowThinking => !IsAwaitingInput && !IsQuietJobRun && (IsBusy || IsStreaming) && _awaitingVisibleActivity;

    public bool IsWorking => IsBusy || IsStreaming;

    public string WorkingStatusText => IsAwaitingInput ? Strings.Get("WaitingForInput")
        : !string.IsNullOrWhiteSpace(StatusText) ? StatusText!
        : ShowThinking ? Strings.Get("ThinkingEllipsis")
        : IsStreaming ? Strings.Get("WritingEllipsis")
        : Strings.Get("WorkingEllipsis");

    /// <summary>
    /// What Lumi is doing right now, in words — the label on the transcript's thinking row. The
    /// difference between "something is happening" and "I have no idea if my tap registered".
    /// </summary>
    public string ProgressText => !string.IsNullOrWhiteSpace(StatusText)
        ? StatusText!
        : Strings.Get("ThinkingEllipsis");

    /// <summary>A single option is not a choice — hide the picker rather than show a dead control.</summary>
    public bool HasQualityLevels => QualityLevels.Count > 1;

    /// <summary>
    /// What the composer's picker pill says: the model, plus the reasoning effort when the model
    /// actually offers a choice. Selecting a model is the most-changed setting in a chat, so the
    /// composer has to show what is currently in effect rather than making the user open a sheet to
    /// find out.
    /// </summary>
    public string ModelDisplayName => DisplayModel(Model) ?? Strings.Get("Model");

    public string ModelSummary => Model is { Length: > 0 }
        ? HasQualityLevels && Quality is { Length: > 0 } quality
            ? $"{ModelDisplayName} · {(Strings.Language == "en" ? quality : EffortDisplay(quality))}"
            : ModelDisplayName
        : Strings.Get("Model");

    public bool HasContextWindowTiers => ContextWindowTiers.Count > 1;

    public string ContextWindowLabel => string.IsNullOrWhiteSpace(ContextWindowTier)
        ? Strings.Get(SelectedModelDefaults is { ContextWindowTier: null } ? "NotSupported" : "SetByDesktop")
        : ContextDisplay(ContextWindowTier!);

    public string RunSettingsSummary
    {
        get
        {
            var parts = new List<string> { ModelDisplayName };
            if (HasQualityLevels)
                parts.Add(EffortLabel);
            if (HasContextWindowTiers
                && !string.IsNullOrWhiteSpace(ContextWindowTier)
                && !string.Equals(ContextWindowTier, "Default", StringComparison.OrdinalIgnoreCase))
            {
                parts.Add(ContextWindowLabel);
            }
            if (CanChooseWorktree)
                parts.Add(WorkspaceSummary);

            return string.Join(" · ", parts);
        }
    }

    /// <summary>
    /// Model / effort / context selection, as a sheet rather than the composer's anchored popup.
    ///
    /// <para>The desktop picker is a 160dp dropdown that assumes a cursor and opens against the
    /// composer. On a phone it rendered as a cramped popup over the keyboard, and the composer strip
    /// that hosted it was five sub-30dp targets wide. A sheet gives every option a full-width row.</para>
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenSheet))]
    private bool _isModelSheetOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenSheet))]
    private bool _isRunSettingsSheetOpen;

    /// <summary>My Lumi's contact card: its face, its name, how it's doing and how it talks.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenSheet))]
    private bool _isCompanionCardOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenSheet))]
    private bool _isContextSheetOpen;

    [RelayCommand]
    private void OpenRunSettingsSheet() => IsRunSettingsSheetOpen = true;

    /// <summary>The header opens what the chat is: My Lumi's contact card, or any other chat's settings.</summary>
    [RelayCommand]
    private void OpenChatDetails()
    {
        if (IsCompanion)
            IsCompanionCardOpen = true;
        else
            IsRunSettingsSheetOpen = true;
    }

    [RelayCommand]
    private void ClosePickerSheet() => DismissTopmostSheet();

    [RelayCommand]
    private void OpenPlanFromRunSettings()
    {
        IsRunSettingsSheetOpen = false;
        IsPlanOpen = true;
    }

    [RelayCommand]
    private async Task OpenGitChangesFromRunSettingsAsync()
    {
        IsRunSettingsSheetOpen = false;
        await OpenGitChangesCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private void SelectLocalWorkspace()
    {
        if (!CanChooseWorktree)
            return;

        _worktreeChoiceExplicit = true;
        if (UseWorktree)
            UseWorktree = false;
        else
            _pendingConfiguration.SetScalar("worktree", "false");
    }

    [RelayCommand]
    private void SelectNewWorktree()
    {
        if (!CanChooseWorktree)
            return;

        _worktreeChoiceExplicit = true;
        UseWorktree = true;
    }

    [RelayCommand]
    private void OpenModelFromRunSettings()
    {
        IsRunSettingsSheetOpen = false;
        OpenModelSheet();
    }

    [RelayCommand]
    private void OpenEffortFromRunSettings()
    {
        IsRunSettingsSheetOpen = false;
        OpenEffortSheet();
    }

    [RelayCommand]
    private void OpenContextFromRunSettings()
    {
        IsRunSettingsSheetOpen = false;
        RefreshContextWindowTiers();
        IsContextSheetOpen = true;
    }

    /// <summary>
    /// The pickable options, carrying their own selected state. A converter comparing each row
    /// against the current selection cannot work here — Avalonia's ConverterParameter is not
    /// bindable — and pushing the comparison into the view model keeps it testable besides.
    /// </summary>
    public ObservableCollection<ModelPickerOption> ModelOptions { get; } = [];

    /// <summary>
    /// The model sheet's sections, as the desktop's picker lists them: pinned models first, then each
    /// provider or connected account, newest models first.
    /// </summary>
    public ObservableCollection<ModelProviderGroup> ModelGroups { get; } = [];

    /// <summary>Headers and model rows in display order, so one list can virtualize across providers.</summary>
    public ObservableCollection<object> ModelRows { get; } = [];

    public ObservableCollection<PickerOption> QualityOptions { get; } = [];

    public ObservableCollection<PickerOption> ContextTierOptions { get; } = [];

    /// <summary>The model sheet's docked settings show while the current model offers a choice.</summary>
    public bool HasModelSettings => HasQualityLevels || HasContextWindowTiers;

    /// <summary>True when the PC takes pins from the phone, so each model row offers its pin.</summary>
    public bool CanPinModels => _sink.SupportsModelPins;

    /// <summary>Why the last pin did not reach the PC, shown in the model sheet until it is next used.</summary>
    [ObservableProperty] private string? _modelPinError;

    private bool _isListingModels;
    private long _modelCatalogRevision;
    private (long Revision, string? SelectedModel, bool CanPin, string Language, bool IsStarted) _lastBuiltModelRowsKey = (-1, null, false, "", false);

    private void RefreshPickerOptions()
    {
        SyncOptions(QualityOptions, QualityLevels, Quality, EffortDisplay);
        SyncOptions(ContextTierOptions, ContextWindowTiers, ContextWindowTier, ContextDisplay);

        var isStarted = !HasConfirmedEmptyHistory;
        var nextKey = (Revision: _modelCatalogRevision, SelectedModel: Model, CanPin: CanPinModels, Language: Strings.Language, IsStarted: isStarted);
        if (_lastBuiltModelRowsKey == nextKey && (ModelRows.Count > 0 || AvailableModels.Count == 0))
            return;

        _lastBuiltModelRowsKey = nextKey;
        var sections = StrataModelPicker.GetModelSections(
            OrderPinnedFirst(AvailableModels
                .Where(model => FindModelRow(model) is not { } row || row.Model == model)
                // A started chat stays with the agent that runs it.
                .Where(model => !isStarted || AgentOf(model) == AgentOf(Model)).ToArray())
                .Select(CreateModelRow).ToList(), Strings.Get("PinnedModels"));
        var rows = sections.SelectMany(section => section.Models).Cast<ModelPickerOption>().ToList();
        // Handed models while it shows none, the composer's picker takes the first. That fills a gap in the view and is
        // not the user's choice: taken for one, a new chat would start on whichever model the PC lists first.
        _isListingModels = true;
        try
        {
            SyncRows(ModelOptions, rows);
        }
        finally
        {
            _isListingModels = false;
        }
        for (var i = 0; i < sections.Count; i++)
        {
            if (i >= ModelGroups.Count)
                ModelGroups.Add(new ModelProviderGroup(sections[i].Label));
            else if (ModelGroups[i].Label != sections[i].Label)
                ModelGroups[i] = new ModelProviderGroup(sections[i].Label);

            SyncRows(ModelGroups[i].Options, sections[i].Models.Cast<ModelPickerOption>().ToList());
        }
        while (ModelGroups.Count > sections.Count)
            ModelGroups.RemoveAt(ModelGroups.Count - 1);
        var displayRows = new List<object>(sections.Count + rows.Count);
        foreach (var group in ModelGroups)
        {
            displayRows.Add(group);
            displayRows.AddRange(group.Options);
        }
        while (ModelRows.Count > displayRows.Count)
            ModelRows.RemoveAt(ModelRows.Count - 1);
        for (var i = 0; i < displayRows.Count; i++)
        {
            if (i >= ModelRows.Count)
                ModelRows.Add(displayRows[i]);
            else if (!Equals(ModelRows[i], displayRows[i]))
                ModelRows[i] = displayRows[i];
        }

        static void SyncRows(ObservableCollection<ModelPickerOption> target, IReadOnlyList<ModelPickerOption> source)
        {
            while (target.Count > source.Count)
                target.RemoveAt(target.Count - 1);
            for (var i = 0; i < source.Count; i++)
            {
                if (i >= target.Count)
                    target.Add(source[i]);
                else if (target[i] != source[i])
                    target[i] = source[i];
            }
        }

        void SyncOptions(
            ObservableCollection<PickerOption> target,
            IReadOnlyList<string> source,
            string? selected,
            Func<string, string?>? display = null)
        {
            while (target.Count > source.Count)
                target.RemoveAt(target.Count - 1);

            for (var i = 0; i < source.Count; i++)
            {
                var option = new PickerOption(
                    source[i],
                    string.Equals(source[i], selected, StringComparison.OrdinalIgnoreCase),
                    display?.Invoke(source[i]));
                if (i < target.Count)
                {
                    if (target[i] != option)
                        target[i] = option;
                }
                else
                {
                    target.Add(option);
                }
            }
        }
    }

    private string? DisplayModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
            return null;

        return FindModelRow(model)?.DisplayName
            ?? (_modelDisplayNames.TryGetValue(model, out var display) ? display
                // What stands before a model names its account. A model of the user's own is known by a token alone.
                : model.StartsWith("byok:", StringComparison.Ordinal) ? model
                : ModelNames.FromId(model[(model.LastIndexOf(':') + 1)..]));
    }

    /// <summary>
    /// A model's own name as the PC names it in a setup's menu: a Fusion tier by its tier ("Copilot Fusion Max"), not by
    /// the picker row that groups the tiers.
    /// </summary>
    internal string? DisplayModelName(string? model)
        => model is { Length: > 0 } && _modelDisplayNames.TryGetValue(model, out var display) ? display : DisplayModel(model);

    private RemoteModelOption? FindModelRow(string? model)
        => model is null ? null : _modelRows.GetValueOrDefault(model)
            ?? _modelRows.Values.FirstOrDefault(row => row.SelectionAliases.Contains(model, StringComparer.Ordinal));

    /// <summary>The models the picker lists, in its order: Copilot Fusion once for its tiers, as the PC lists them.</summary>
    internal IReadOnlyList<string> PickerModels(IReadOnlyList<string>? catalog = null)
        => OrderPinnedFirst((catalog ?? AvailableModels).Where(model => FindModelRow(model) is not { } row || row.Model == model).ToArray()).ToList();

    /// <summary>A picker row's name, as the model sheet shows it.</summary>
    internal string PickerModelName(string model)
        => _modelRows.TryGetValue(model, out var row) && row.DisplayName is { Length: > 0 } name ? name : DisplayModel(model) ?? model;

    /// <summary>The agent an agent's model runs on, where a list of models doesn't head it; empty for the PC's own accounts.</summary>
    internal string PickerModelAgent(string model) => AgentOf(model) is null ? "" : FindModelRow(model)?.ProviderName ?? "";

    /// <summary>Whether a picker row is the one <paramref name="model"/> selects: Copilot Fusion's for any of its tiers.</summary>
    internal bool IsPickerModel(string row, string? model)
        => model is not null
           && (string.Equals(row, model, StringComparison.OrdinalIgnoreCase)
               || _modelRows.GetValueOrDefault(row)?.SelectionAliases.Contains(model, StringComparer.Ordinal) == true);

    /// <summary>The efforts a model offers, as its picker names them: reasoning efforts, or Copilot Fusion's tiers.</summary>
    internal IReadOnlyList<string> QualityLevelsOf(string? model)
        => model is not null && _modelEfforts.TryGetValue(model, out var levels) ? levels : [];

    private static bool IsFusionRow(RemoteModelOption? row)
        => row is not null && (row.IsFusion
            || (row.SelectionAliases.Count > 0 && row.Model.StartsWith("auto:", StringComparison.Ordinal)));

    private string? SelectFusionTierAlias(RemoteModelOption row, string? quality)
    {
        var qualified = row.Model.StartsWith("ghcp:", StringComparison.Ordinal);
        return row.SelectionAliases
            .OrderByDescending(alias => alias.StartsWith("ghcp:", StringComparison.Ordinal) == qualified)
            .FirstOrDefault(alias => _modelDefaults.TryGetValue(alias, out var defaults)
                && string.Equals(defaults.Quality, quality, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A Copilot Fusion tier as its picker names it among the tiers ("High"); null for any other model.</summary>
    internal string? TierQualityOf(string? model)
        => IsFusionRow(FindModelRow(model)) ? _modelDefaults.GetValueOrDefault(model!)?.Quality : null;

    /// <summary>The effort a new chat on a model starts at, as its picker names it; null for a model without efforts.</summary>
    internal string? DefaultQualityOf(string? model) => model is null ? null : _modelDefaults.GetValueOrDefault(model)?.Quality;

    /// <summary>The model a picker row works at an effort: Copilot Fusion's tier for it, else the row's own model.</summary>
    internal string ModelAtQuality(string model, string quality)
        => FindModelRow(model) is { } row && IsFusionRow(row)
           && SelectFusionTierAlias(row, quality) is { } tier
            ? tier
            : model;

    /// <summary>The model is the PC's default for new chats (or none is chosen), which a starter on the default model follows.</summary>
    internal bool IsPreferredModel(string? model)
        => string.IsNullOrEmpty(model) || string.Equals(model, _preferredModel, StringComparison.Ordinal);

    public string ModelEffortName => EffortNameOf(Model);

    /// <summary>What a model's efforts are called: Copilot Fusion's tiers, or reasoning effort.</summary>
    internal string EffortNameOf(string? model) => IsFusionRow(FindModelRow(model))
        ? Strings.Get("FusionEffort") : Strings.Get("ReasoningEffort");

    public string ModelEffortDescription => IsFusionRow(FindModelRow(Model))
        ? Strings.Get("FusionEffortDescription") : Strings.Get("EffortDescription");

    /// <summary>Pinned models first in the order they were pinned, then the rest in catalog order, as on the PC.</summary>
    private IEnumerable<string> OrderPinnedFirst(IReadOnlyList<string> models)
    {
        var pinned = _pinnedModels.Where(model => models.Contains(model, StringComparer.Ordinal)).ToList();
        return pinned.Concat(models.Where(model => !pinned.Contains(model, StringComparer.Ordinal)));
    }

    private ModelPickerOption CreateModelRow(string model)
    {
        _modelRows.TryGetValue(model, out var row);
        return new ModelPickerOption(
            model,
            row?.DisplayName is { Length: > 0 } name ? name : DisplayModel(model) ?? model,
            string.Equals(model, Model, StringComparison.OrdinalIgnoreCase)
                || row?.SelectionAliases.Contains(Model ?? "", StringComparer.Ordinal) == true,
            IsModelPinned(model),
            CanPinModels,
            row?.ProviderName,
            row?.Account,
            row?.Status,
            row?.Cost,
            row?.ContextSize,
            row?.SelectionAliases,
            IsFusionRow(row));
    }

    private bool IsModelPinned(string model) => _pinnedModels.Contains(model, StringComparer.Ordinal);

    private static void SetPinned(List<string> pins, string model, bool pinned)
    {
        if (!pinned)
            pins.RemoveAll(id => string.Equals(id, model, StringComparison.Ordinal));
        else if (!pins.Contains(model, StringComparer.Ordinal))
            pins.Add(model);
    }

    /// <summary>Shows the PC's pins as it last listed them, with the pins still on their way to it applied over them.</summary>
    private void ShowModelPins()
    {
        _pinnedModels.Clear();
        _pinnedModels.AddRange(_pcPinnedModels);
        foreach (var (model, pending) in _pendingModelPins)
            SetPinned(_pinnedModels, model, pending.Pinned);
    }

    /// <summary>
    /// Pins or unpins a model, as the desktop picker's pin does: the row moves at once, the PC keeps
    /// the pin for every picker there and here, and a pin the PC refuses puts the row back. Each row
    /// tracks its own pin in flight, so pinning one model never disables the others' pins.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleModelPinAsync(ModelPickerOption? option)
    {
        if (option is null || !CanPinModels)
            return;

        var model = option.Name;
        var pinned = !IsModelPinned(model);
        var version = ++_modelPinVersion;
        _pendingModelPins[model] = (pinned, version);
        ModelPinError = null;
        SetPinned(_pinnedModels, model, pinned);
        _modelCatalogRevision++;
        RefreshPickerOptions();

        RemoteCommandResult result;
        try
        {
            result = await _sink.SendCommandAsync(new RemoteCommand(RemoteProtocol.Actions.PinModel)
                .With("model", model)
                .With("pinned", pinned ? "true" : "false"));
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Mobile] Pinning a model failed: {ex}");
            result = new RemoteCommandResult { Error = Strings.Get("PcNoAnswer") };
        }

        // A newer tap on the same row owns it now. Switching PCs drops every pin in flight.
        if (!_pendingModelPins.TryGetValue(model, out var pending) || pending.Version != version)
            return;

        _pendingModelPins.Remove(model);
        if (result.Ok)
        {
            // The PC holds the pin now, as its next catalog will say.
            SetPinned(_pcPinnedModels, model, pinned);
            return;
        }

        // Back to the PC's own pins rather than the row's previous state: an unpinned row returns to its
        // place among them, and a pin the PC took anyway, as a catalog may already have said, stays.
        ShowModelPins();
        _modelCatalogRevision++;
        if (IsModelPinned(model) != pinned)
            ModelPinError = Strings.Get(pinned ? "PinModelFailed" : "UnpinModelFailed", option.Label, result.Error).TrimEnd();
        RefreshPickerOptions();
    }

    [RelayCommand]
    private void OpenModelSheet()
    {
        // The sheet carries the model's context tiers as well as its effort levels.
        RefreshContextWindowTiers();
        RefreshPickerOptions();
        ModelPinError = null;
        IsModelSheetOpen = true;
    }

    /// <summary>
    /// Reasoning effort as a slider position rather than a list.
    ///
    /// <para>Effort is an ordered scale — low through high — and a list of radio-ish rows hides that.
    /// A slider states the ordering, is one gesture instead of open-scroll-tap, and gives a much
    /// bigger target than three stacked rows.</para>
    /// </summary>
    public double EffortIndex
    {
        get => Math.Max(0, QualityLevels.IndexOf(Quality ?? ""));
        set
        {
            var index = (int)Math.Round(value);
            if (index < 0 || index >= QualityLevels.Count)
                return;

            if (!string.Equals(QualityLevels[index], Quality, StringComparison.Ordinal))
                Quality = QualityLevels[index];

            OnPropertyChanged();
            OnPropertyChanged(nameof(EffortLabel));
        }
    }

    /// <summary>Upper bound for the slider — one less than the number of levels.</summary>
    public double EffortMax => Math.Max(0, QualityLevels.Count - 1);

    public string EffortLabel => Quality is { Length: > 0 } quality
        ? EffortDisplay(quality)
        : Strings.Get(SelectedModelDefaults is { Quality: null } ? "NotSupported" : "SetByDesktop");

    /// <summary>An effort level as the desktop names it: "High", and "X-High" for xhigh.</summary>
    internal static string EffortDisplay(string quality) => quality.ToLowerInvariant() switch
    {
        "none" => Strings.Get("EffortNone"),
        "minimal" => Strings.Get("EffortMinimal"),
        "standard" => Strings.Get("EffortStandard"),
        "low" => Strings.Get("EffortLow"),
        "medium" => Strings.Get("EffortMedium"),
        "high" => Strings.Get("EffortHigh"),
        "xhigh" => Strings.Get("EffortXHigh"),
        "max" => Strings.Get("EffortMax"),
        _ => quality.Length > 0 ? char.ToUpperInvariant(quality[0]) + quality[1..] : quality
    };

    internal static string ContextDisplay(string tier) => tier switch
    {
        "Default" => Strings.Get("ContextDefault"),
        "Long" => Strings.Get("ContextWindow_Long"),
        "Long context" => Strings.Get("ContextLong"),
        _ => tier
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenSheet))]
    private bool _isEffortSheetOpen;

    [RelayCommand]
    private void OpenEffortSheet()
    {
        OnPropertyChanged(nameof(EffortIndex));
        OnPropertyChanged(nameof(EffortMax));
        OnPropertyChanged(nameof(EffortLabel));
        IsEffortSheetOpen = true;
    }

    /// <summary>Dismisses after a model pick so the live switch notice is visible in the chat.</summary>
    [RelayCommand]
    private void PickModel(string? model)
    {
        if (model is { Length: > 0 })
        {
            var row = FindModelRow(model);
            if (row?.SelectionAliases.Contains(Model ?? "", StringComparer.Ordinal) != true)
                Model = model;
        }

        IsModelSheetOpen = false;
    }

    [RelayCommand]
    private void PickQuality(string? quality)
    {
        if (quality is { Length: > 0 })
        {
            Quality = quality;
            if (IsWorking)
            {
                IsModelSheetOpen = false;
                IsEffortSheetOpen = false;
            }
        }

        RefreshPickerOptions();
    }

    [RelayCommand]
    private void PickContextTier(string? tier)
    {
        if (tier is { Length: > 0 })
            ContextWindowTier = tier;

        RefreshPickerOptions();
        IsContextSheetOpen = false;
    }

    /// <summary>Whether any modal sheet currently covers the conversation. A side panel does not.</summary>
    public bool HasOpenSheet =>
        (IsMessageActionsOpen && !IsComposerEditing) ||
        IsCommentEditorOpen ||
        IsCommentsSheetOpen ||
        IsInteractivePickerOpen ||
        (!UseSidePanels && (IsAgentSheetOpen || IsPlanSheetOpen)) ||
        IsRunSettingsSheetOpen ||
        IsCompanionCardOpen ||
        IsModelSheetOpen ||
        IsContextSheetOpen ||
        IsRunningSheetOpen ||
        IsEffortSheetOpen ||
        IsAddSheetOpen ||
        IsContextPickerOpen ||
        IsVoiceSheetShown;

    /// <summary>
    /// Closes the visually topmost chat sheet. The plan and an agent's work come after the pickers:
    /// beside the chat they are panels that a picker can open over.
    /// </summary>
    internal bool DismissTopmostSheet()
    {
        if (IsCommentEditorOpen)
        {
            IsCommentEditorOpen = false;
            return true;
        }
        if (IsCommentsSheetOpen)
        {
            IsCommentsSheetOpen = false;
            return true;
        }
        if (IsMessageActionsOpen && !IsComposerEditing)
        {
            CloseMessageActions();
            return true;
        }
        if (IsInteractivePickerOpen)
        {
            IsInteractivePickerOpen = false;
            return true;
        }

        if (IsContextPickerOpen)
        {
            IsContextPickerOpen = false;
            return true;
        }

        if (IsVoiceSheetOpen)
        {
            IsVoiceSheetOpen = false;
            return true;
        }

        if (IsAddSheetOpen)
        {
            IsAddSheetOpen = false;
            return true;
        }

        if (IsEffortSheetOpen)
        {
            IsEffortSheetOpen = false;
            return true;
        }

        if (IsContextSheetOpen)
        {
            IsContextSheetOpen = false;
            return true;
        }

        if (IsRunningSheetOpen)
        {
            IsRunningSheetOpen = false;
            return true;
        }

        if (IsModelSheetOpen)
        {
            IsModelSheetOpen = false;
            return true;
        }

        if (IsRunSettingsSheetOpen)
        {
            IsRunSettingsSheetOpen = false;
            return true;
        }

        if (IsCompanionCardOpen)
        {
            IsCompanionCardOpen = false;
            return true;
        }

        if (IsAgentSheetOpen)
        {
            IsAgentOpen = false;
            return true;
        }

        if (IsPlanSheetOpen)
        {
            IsPlanOpen = false;
            return true;
        }

        if (GitReview is { IsFileOpen: true } review)
        {
            review.Back();
            return true;
        }

        return LiveBrowser?.DismissOverlay() == true || StepBackInPane();
    }

    // ── Context window ───────────────────────────────────────────────────────────────────────

    public bool HasContextUsage => ContextCurrentTokens > 0 && ContextTokenLimit > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsCopilotUsage), nameof(CopilotCreditsDisplay), nameof(CopilotUsageDetail), nameof(CanOpenContext))]
    private RemoteCopilotUsage? _copilotUsage;

    public bool ShowsCopilotUsage => CopilotUsage is not null;

    public string? CopilotCreditsDisplay => CopilotUsage?.ReportedCredits is { } credits
        ? credits is > 0 and < 0.001 ? $"<{0.001:N3}" : $"{credits:#,0.###}"
        : null;

    public string CopilotUsageDetail => CopilotUsage switch
    {
        { ReportedCredits: not null, IsPartial: true } => Strings.Get("CopilotUsagePartial"),
        { ReportedCredits: not null } => Strings.Get("CopilotUsageCaption"),
        _ => Strings.Get("CopilotUsageUnavailable"),
    };

    partial void OnChatIdChanged(Guid value)
    {
        SetAvailableStrategies(null);
        HasBrowser = false;
        CloseLiveBrowser();
        CloseGitChanges();
        // A preview belongs to its chat. A blank chat adopting the ID the PC gave it is the same surface.
        if (FilePreview is { } preview && preview.ChatId != value)
            ReplaceFilePreview(null);
        OnPropertyChanged(nameof(HasChat));
        OnPropertyChanged(nameof(CanChooseWorktree));
        OnPropertyChanged(nameof(RunSettingsSummary));
        _revision = -1;
        _revisionEpoch = null;
        _transcriptVersion = null;
    }

    partial void OnPromptTextChanged(string value)
    {
        if (!_restoringDraftState)
            ClearPendingRetryIfPayloadChanged();
        if (!(IsVoiceSheetOpen && IsVoiceDownloading))
            PutVoiceCardAway();
    }

    partial void OnTranscriptErrorTextChanged(string? value)
    {
        if (Turns.Count == 0)
            OnPropertyChanged(nameof(IsEmpty));
    }

    partial void OnIsLoadingChanged(bool value)
    {
        if (value)
            IsWaitingForPc = false;
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(IsInitialLoading));
        OnPropertyChanged(nameof(CanChooseWorktree));
        OnPropertyChanged(nameof(CanNavigateTranscript));
        RefreshMessageActions();
    }

    partial void OnHasNewerActivityChanged(bool value) =>
        OnPropertyChanged(nameof(NewerActivityLabel));

    partial void OnWindowStartMessageIndexChanged(int value) =>
        OnPropertyChanged(nameof(WindowSummary));

    partial void OnWindowEndMessageIndexChanged(int value) =>
        OnPropertyChanged(nameof(WindowSummary));

    partial void OnTotalRawMessageCountChanged(int value) =>
        OnPropertyChanged(nameof(WindowSummary));

    partial void OnIsBusyChanged(bool value)
    {
        RaiseWorkingChanged();
        RefreshMessageActions();
    }

    partial void OnIsStreamingChanged(bool value) => RaiseWorkingChanged();

    partial void OnStatusTextChanged(string? value)
    {
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(WorkingStatusText));
    }

    private void RaiseWorkingChanged()
    {
        OnPropertyChanged(nameof(ShowThinking));
        OnPropertyChanged(nameof(ProgressText));
        OnPropertyChanged(nameof(IsWorking));
        OnPropertyChanged(nameof(WorkingStatusText));
        NotifyCompanionWorkingChanged();
        RefreshCompanionBubbles();
    }

    partial void OnContextCurrentTokensChanged(long value) => RaiseContextChanged();

    partial void OnContextTokenLimitChanged(long value) => RaiseContextChanged();

    private void RaiseContextChanged()
    {
        OnPropertyChanged(nameof(HasContextWindowTiers));
        OnPropertyChanged(nameof(HasContextUsage));
        OnPropertyChanged(nameof(ContextRowText));
        OnPropertyChanged(nameof(CanOpenContext));
    }

    // ── Selection setters: each pushes exactly the one field the user changed ──

    partial void OnModelChanged(string? value)
    {
        OnPropertyChanged(nameof(ModelDisplayName));
        OnPropertyChanged(nameof(ModelSummary));
        OnPropertyChanged(nameof(RunSettingsSummary));

        // Which efforts a model supports is a property of the model, so derive it from the catalog
        // rather than waiting for a chat status that may never carry them.
        RefreshEffortLevels();
        RefreshContextWindowTiers();
        RefreshBlankModelDefaults();
        if (IsFusionRow(FindModelRow(value))
            && value is not null && _modelDefaults.TryGetValue(value, out var defaults))
        {
            var wasApplying = _applyingServerState;
            _applyingServerState = true;
            try { Quality = defaults.Quality; }
            finally { _applyingServerState = wasApplying; }
            if (!wasApplying && !_restoringDraftState)
                _pendingConfiguration.RemoveScalar("quality");
        }
        PushConfiguration("model", value);
        if (AgentOf(value) is not null && !_applyingServerState && !_restoringDraftState)
            ApplyUserRunOptions([]);
        RefreshPickerOptions();
    }

    partial void OnQualityChanged(string? value)
    {
        if (!_applyingServerState && FindModelRow(Model) is { } row && IsFusionRow(row))
        {
            var selection = SelectFusionTierAlias(row, value);
            if (selection is not null && selection != Model)
                Model = selection;
            return;
        }
        PushConfiguration("quality", value);
        OnPropertyChanged(nameof(ModelSummary));
        OnPropertyChanged(nameof(RunSettingsSummary));
        OnPropertyChanged(nameof(EffortIndex));
        OnPropertyChanged(nameof(EffortLabel));
    }

    partial void OnContextWindowTierChanged(string? value)
    {
        PushConfiguration("contextWindowTier", value);
        OnPropertyChanged(nameof(ContextWindowLabel));
        RaiseContextChanged();
        OnPropertyChanged(nameof(RunSettingsSummary));
    }

    partial void OnAgentNameChanged(string? value)
    {
        if (string.IsNullOrWhiteSpace(AgentValue))
            PushIdentityConfiguration("agent", value ?? "", "agentId");
    }

    partial void OnAgentValueChanged(string? value) =>
        PushIdentityConfiguration("agentId", value ?? "", "agent");

    partial void OnProjectNameChanged(string? oldValue, string? newValue)
    {
        if (_restoringDraftState)
            return;

        if (ShouldRejectProjectSelectionChange())
        {
            RestoreRejectedProjectSelection(ProjectValue, oldValue);
            return;
        }

        if (string.IsNullOrWhiteSpace(ProjectValue))
            ResetWorktreeChoiceForProjectChange();
        RefreshWorktreeChoice();
        if (string.IsNullOrWhiteSpace(ProjectValue))
            PushIdentityConfiguration("project", newValue ?? "", "projectId");
    }

    partial void OnProjectValueChanged(string? oldValue, string? newValue)
    {
        // A starter or restored draft can change the checkout without pushing a configuration change.
        if (!HasChat)
            CloseGitChanges();

        if (_restoringDraftState)
            return;

        if (ShouldRejectProjectSelectionChange())
        {
            RestoreRejectedProjectSelection(oldValue, ProjectName);
            return;
        }

        ResetWorktreeChoiceForProjectChange();
        RefreshWorktreeChoice();
        PushIdentityConfiguration("projectId", newValue ?? "", "project");
    }

    partial void OnUseWorktreeChanged(bool value)
    {
        OnPropertyChanged(nameof(IsLocalWorkspaceSelected));
        OnPropertyChanged(nameof(WorkspaceSummary));
        OnPropertyChanged(nameof(RunSettingsSummary));

        if (_applyingServerState || _restoringDraftState || !CanChooseWorktree)
            return;

        _pendingConfiguration.SetScalar("worktree", value ? "true" : "false");
    }

    private void RefreshWorktreeChoice()
    {
        OnPropertyChanged(nameof(CanChooseWorktree));
        if (!HasConfirmedEmptyHistory)
            return;

        if (_pendingConfiguration.TryGetScalar("worktree", out var pendingWorktree)
            && bool.TryParse(pendingWorktree, out var usePendingWorktree))
        {
            _worktreeChoiceExplicit = true;
            UseWorktree = usePendingWorktree;
            return;
        }

        if (!TryGetSelectedProject(out var project))
        {
            ClearWorktreeChoice();
            return;
        }

        if (!project.IsCodingProject)
        {
            ClearWorktreeChoice();
            return;
        }

        if (!_worktreeChoiceExplicit)
        {
            UseWorktree = project.DefaultNewChatsUseWorktree;
            if (!_applyingServerState)
                _pendingConfiguration.SetScalar("worktree", UseWorktree ? "true" : "false");
        }
    }

    private void ResetWorktreeChoiceForProjectChange()
    {
        if (_applyingServerState || _restoringDraftState || !HasConfirmedEmptyHistory)
            return;

        _pendingConfiguration.RemoveScalar("worktree");
        _worktreeChoiceExplicit = false;
    }

    private bool ShouldRejectProjectSelectionChange() =>
        !_applyingServerState &&
        !_restoringDraftState &&
        !CanChangeProjectSelection;

    private void RestoreRejectedProjectSelection(string? projectValue, string? projectName)
    {
        _restoringDraftState = true;
        try
        {
            ProjectValue = projectValue;
            ProjectName = projectName;
        }
        finally
        {
            _restoringDraftState = false;
        }
    }

    private void ClearWorktreeChoice()
    {
        var shouldDetachExistingWorktree =
            ChatId != Guid.Empty
            && HasConfirmedEmptyHistory
            && UseWorktree
            && !_applyingServerState;
        _worktreeChoiceExplicit = false;
        UseWorktree = false;
        if (shouldDetachExistingWorktree)
            _pendingConfiguration.SetScalar("worktree", "false");
        else
            _pendingConfiguration.RemoveScalar("worktree");
    }

    private bool TryGetSelectedProject(out RemoteProject project)
    {
        if (Guid.TryParse(ProjectValue, out var projectId)
            && _projectCatalog.TryGetValue(projectId, out project!))
        {
            return true;
        }

        project = _projectCatalog.Values.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, ProjectName, StringComparison.Ordinal))!;
        return project is not null;
    }

    private bool HasConfirmedEmptyHistory =>
        ChatId == Guid.Empty
            ? IsEmpty
            : _hasAuthoritativeTranscript && TotalRawMessageCount == 0 && IsEmpty;

    private void PushIdentityConfiguration(string key, string value, string supersededKey)
    {
        if (_applyingServerState || _restoringDraftState)
            return;

        _pendingConfiguration.RemoveScalar(supersededKey);
        PushConfiguration(key, value);
    }

    private void PushConfiguration(string key, string? value)
    {
        if (_applyingServerState || _restoringDraftState || value is null)
            return;

        if (key is "model" or "quality")
        {
            ModelSwitchError = null;
            if (ModelSwitch != RemoteModelSwitchState.Switching)
                ModelSwitch = RemoteModelSwitchState.None;
        }

        Interlocked.Increment(ref _statusVersion);

        // A phone launches into an empty surface, so the user reaches the pickers before any chat
        // exists. Remember the choice and replay it the moment the desktop creates one, instead of
        // silently dropping it — that is what made the model and agent pickers dead on a new chat.
        if (ChatId == Guid.Empty)
        {
            if (key is ("quality" or "contextWindowTier") && Model is { Length: > 0 } model)
                _pendingConfiguration.SetScalar("model", model);
            _pendingConfiguration.SetScalar(key, value);
            OnPropertyChanged(nameof(HasUnsentWork));
            return;
        }

        // Keep every unconfirmed choice in one batch. SendAsync carries the same batch atomically,
        // so an immediate send cannot overtake a fire-and-forget configure request.
        _pendingConfiguration.SetScalar(key, value);
        OnPropertyChanged(nameof(HasUnsentWork));
        _ = FlushPendingConfigurationAsync();
    }

    /// <summary>Choices made before the chat existed, replayed once it does.</summary>
    private readonly PendingChatConfiguration _pendingConfiguration = new();
    private RemoteAgentSelection? _latestAgentSelection;
    private PendingRetry? _pendingRetry;
    internal bool HasPendingReplay => _pendingRetry is { PayloadEdited: false };

    /// <summary>True when the user configured something the desktop has not been told about yet.</summary>
    public bool HasPendingConfiguration => !_pendingConfiguration.IsEmpty;

    internal bool HasPendingProjectSelection => HasPendingIdentity("project");

    private ChatSurfaceIdentity CurrentSurface =>
        new(ChatId, ChatId == Guid.Empty ? _blankSurfaceGeneration : 0);

    private bool IsCurrentBlankSendInFlight =>
        ChatId == Guid.Empty &&
        _blankSendInFlightGeneration == _blankSurfaceGeneration;

    private void LockBlankProjectSelection(ChatSurfaceIdentity surface)
    {
        if (!surface.IsBlank)
            return;

        _blankSendInFlightGeneration = surface.BlankGeneration;
        OnPropertyChanged(nameof(CanChooseWorktree));
    }

    private void ReleaseBlankProjectSelection(ChatSurfaceIdentity surface)
    {
        if (!surface.IsBlank ||
            _blankSendInFlightGeneration != surface.BlankGeneration)
        {
            return;
        }

        _blankSendInFlightGeneration = null;
        OnPropertyChanged(nameof(CanChooseWorktree));
    }

    private bool IsCurrentActivation(long activation) =>
        activation == _surfaceActivationGeneration;

    private bool IsCurrentHost(long generation) =>
        generation == Volatile.Read(ref _hostGeneration);

    private bool IsCurrentSurface(ChatSurfaceIdentity surface) =>
        ResolveSurface(CurrentSurface) == ResolveSurface(surface);

    private bool IsCurrentSurfaceActivation(
        ChatSurfaceIdentity surface,
        long activation) =>
        IsCurrentActivation(activation) &&
        IsCurrentSurface(surface);

    private ChatSurfaceIdentity ResolveSurface(ChatSurfaceIdentity surface)
    {
        while (_surfaceMappings.TryGetValue(surface, out var mapped) && mapped != surface)
            surface = mapped;

        return surface;
    }

    private ChatSurfaceIdentity MapSurfaceToChat(ChatSurfaceIdentity surface, Guid chatId)
    {
        surface = ResolveSurface(surface);
        if (!surface.IsBlank || chatId == Guid.Empty)
            return surface;

        var target = new ChatSurfaceIdentity(chatId, 0);
        _surfaceMappings[surface] = target;

        if (_drafts.Remove(surface, out var sourceDraft))
        {
            var targetDraft = GetDraft(target);
            StoreDraft(target, MergeDrafts(sourceDraft, targetDraft));
        }

        return target;
    }

    private static DraftState MergeDrafts(DraftState source, DraftState target)
    {
        var attachments = target.Attachments.ToList();
        foreach (var attachment in source.Attachments)
        {
            if (!attachments.Contains(attachment))
                attachments.Add(attachment);
        }

        var configuration = source.Configuration.Clone();
        configuration.MergeFrom(
            target.Configuration,
            overwriteScalars: true,
            overwriteCollectionValues: true);

        var textDraft = target.PromptText.Length > 0 ? target : source;
        var promptText = textDraft.PromptText;
        var quotes = target.Quotes.IsEmpty ? source.Quotes : target.Quotes;
        var retry = target.PendingRetry ?? source.PendingRetry;
        if (retry is not null && !retry.Payload.Matches(promptText, attachments, GetDraftRunOptions(configuration, retry),
                textDraft.ChatReferences, quotes))
            retry = null;

        return new DraftState(
            promptText,
            [.. attachments],
            target.ErrorText ?? source.ErrorText,
            configuration,
            retry,
            textDraft.ChatReferences,
            quotes);
    }

    private void SaveDraft(ChatSurfaceIdentity surface)
    {
        StoreDraft(surface, CaptureCurrentDraft());
    }

    private void RestoreDraft(ChatSurfaceIdentity surface)
    {
        ApplyDraft(GetDraft(surface), restoreSelections: true);
    }

    /// <summary>What the user wrote in other chats and hasn't sent. A new chat's draft is under the empty id.</summary>
    internal IEnumerable<(Guid ChatId, string Text, RemoteChatReference[] References)> CaptureParkedDrafts() =>
        _drafts
            .Where(draft => draft.Value.PromptText.Length > 0 && !IsCurrentSurface(draft.Key)
                && (!draft.Key.IsBlank || draft.Key.BlankGeneration == _blankSurfaceGeneration))
            .Select(static draft => (draft.Key.ChatId, draft.Value.PromptText, draft.Value.ChatReferences));

    /// <summary>Only unsent work crosses a Hub switch, never a transcript or its live client.</summary>
    internal sealed class ParkedDrafts
    {
        private readonly Dictionary<ChatSurfaceIdentity, DraftState> _saved;
        private readonly long _blank;

        internal ParkedDrafts(MobileChatViewModel source)
        {
            source.SaveDraft(source.CurrentSurface);
            _saved = new(source._drafts);
            _blank = source._blankSurfaceGeneration;
        }

        /// <summary>Returns whether the open chat has a draft.</summary>
        internal bool Restore(MobileChatViewModel chat)
        {
            chat._blankSurfaceGeneration = _blank;
            foreach (var (surface, draft) in _saved)
                chat._drafts[surface] = draft;
            chat.RestoreDraft(chat.CurrentSurface);
            return chat.GetDraft(chat.CurrentSurface).HasUnsentWork;
        }
    }

    private DraftState CaptureCurrentDraft() =>
        new(
            PromptText,
            [.. Attachments],
            ErrorText,
            _pendingConfiguration.Clone(),
            _pendingRetry?.Copy(),
            CaptureChatReferences(),
            CaptureQuotes());

    private DraftState GetDraft(ChatSurfaceIdentity surface)
    {
        surface = ResolveSurface(surface);
        return _drafts.TryGetValue(surface, out var draft)
            ? draft.Copy()
            : DraftState.Empty;
    }

    private void StoreDraft(ChatSurfaceIdentity surface, DraftState draft)
    {
        surface = ResolveSurface(surface);
        if (draft.IsEmpty)
            _drafts.Remove(surface);
        else
            _drafts[surface] = draft.Copy();
        OnPropertyChanged(nameof(HasUnsentWork));
    }

    private void ApplyDraft(DraftState draft, bool restoreSelections)
    {
        _restoringDraftState = true;
        try
        {
            PromptText = draft.PromptText;
            RestoreChatReferences(draft.ChatReferences);
            RestoreQuotes(draft.Quotes);
            Attachments.Clear();
            foreach (var attachment in draft.Attachments)
                Attachments.Add(attachment);

            ErrorText = draft.ErrorText;
            _pendingConfiguration.CopyFrom(draft.Configuration);
            _pendingRetry = draft.PendingRetry?.Copy();

            if (restoreSelections)
                RestorePendingConfigurationSelections();
        }
        finally
        {
            _restoringDraftState = false;
        }

        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(HasUnsentWork));
        NotifySendCommandsCanExecuteChanged();
    }

    private void RestorePendingConfigurationSelections()
    {
        if (_pendingConfiguration.TryGetScalar("model", out var model))
            Model = model;
        if (_pendingConfiguration.TryGetScalar("quality", out var quality))
            Quality = quality;
        if (_pendingConfiguration.TryGetScalar("contextWindowTier", out var contextTier))
            ContextWindowTier = contextTier;
        if (HasPendingIdentity("agent"))
        {
            var selection = ResolvePendingIdentity("agent", AvailableAgents, AgentValue, AgentName);
            AgentValue = selection.Value;
            AgentName = selection.Name;
            AgentGlyph = selection.Glyph ?? "◉";
        }
        if (HasPendingIdentity("project"))
        {
            var selection = ResolvePendingIdentity("project", AvailableProjects, ProjectValue, ProjectName);
            ProjectValue = selection.Value;
            ProjectName = selection.Name;
        }
        if (_pendingConfiguration.TryGetScalar("worktree", out var worktree)
            && bool.TryParse(worktree, out var useWorktree))
        {
            _worktreeChoiceExplicit = true;
            UseWorktree = useWorktree;
        }
        if (_pendingConfiguration.TryGetScalar("runOptions", out _) || _pendingRetry?.RestoresRunOptions == true)
            SyncRunOptions(GetDraftRunOptions(_pendingConfiguration, _pendingRetry));

        ShowNewChatConnectors();
        foreach (var skill in _pendingConfiguration.AddSkills)
            AddPendingChip(SkillChips, AvailableSkills, skill, "✦");
        foreach (var mcp in _pendingConfiguration.AddMcps)
            AddPendingChip(McpChips, AvailableMcps, mcp, "⚙");
        foreach (var skill in _pendingConfiguration.RemoveSkills)
            RemoveChipByName(SkillChips, skill);
        foreach (var mcp in _pendingConfiguration.RemoveMcps)
            RemoveChipByName(McpChips, mcp);
    }

    /// <summary>
    /// The PC starts a chat with every connector it has on, so a new one shows them, less those the user took out.
    /// </summary>
    private void ShowNewChatConnectors()
    {
        if (ChatId != Guid.Empty)
            return;
        var wasApplyingServerState = _applyingServerState;
        _applyingServerState = true;
        try
        {
            SyncChips(McpChips,
                WithPendingChips([.. AvailableMcps.Select(static mcp => mcp.Name)],
                    _pendingConfiguration.AddMcps, _pendingConfiguration.RemoveMcps),
                AvailableMcps, "⚙");
        }
        finally
        {
            _applyingServerState = wasApplyingServerState;
        }
    }

    private static void AddPendingChip(
        ObservableCollection<StrataComposerChip> target,
        IReadOnlyList<StrataComposerChip> catalog,
        string name,
        string fallbackGlyph)
    {
        if (target.Any(chip => string.Equals(chip.Name, name, StringComparison.OrdinalIgnoreCase)))
            return;

        var known = catalog.FirstOrDefault(chip =>
            string.Equals(chip.Name, name, StringComparison.OrdinalIgnoreCase));
        target.Add(known ?? new StrataComposerChip(name, fallbackGlyph));
    }

    private void ApplyUploadedAttachment(
        ChatSurfaceIdentity surface,
        PendingAttachment attachment)
    {
        surface = ResolveSurface(surface);

        if (IsCurrentSurface(surface))
        {
            if (!Attachments.Contains(attachment))
                Attachments.Add(attachment);

            ClearPendingRetryIfPayloadChanged();
            OnPropertyChanged(nameof(HasAttachments));
            NotifySendCommandsCanExecuteChanged();
            StoreDraft(surface, CaptureCurrentDraft());
            return;
        }

        var draft = GetDraft(surface);
        var attachments = draft.Attachments.ToList();
        if (!attachments.Contains(attachment))
            attachments.Add(attachment);

        var retry = draft.PendingRetry;
        if (retry is not null && !retry.Payload.Matches(draft.PromptText, attachments, GetDraftRunOptions(draft.Configuration, retry),
                draft.ChatReferences, draft.Quotes))
            retry = retry with { PayloadEdited = true };

        StoreDraft(surface, draft with
        {
            Attachments = [.. attachments],
            PendingRetry = retry
        });
    }

    private void ApplyUploadError(ChatSurfaceIdentity surface, string error)
    {
        surface = ResolveSurface(surface);
        if (IsCurrentSurface(surface))
        {
            ErrorText = error;
            StoreDraft(surface, CaptureCurrentDraft());
            return;
        }

        var draft = GetDraft(surface);
        StoreDraft(surface, draft with { ErrorText = error });
    }

    private void ClearPendingRetryIfPayloadChanged()
    {
        if (_pendingRetry is { PayloadEdited: false } pending &&
            !pending.Payload.Matches(PromptText, Attachments, GetSelectedRunOptionIds(), CaptureChatReferences(), CaptureQuotes()))
        {
            // Editing starts a new explicit send, but the old request still needs a receipt check.
            _pendingRetry = pending with { PayloadEdited = true };
            OnPropertyChanged(nameof(CanChooseWorktree));
            OnPropertyChanged(nameof(HasUnsentWork));
        }
    }

    /// <summary>
    /// Applies everything the user picked while the surface was empty. Called after the desktop
    /// creates a chat, before the first reply lands.
    /// </summary>
    public async Task FlushPendingConfigurationAsync()
    {
        await _configurationGate.WaitAsync();
        try
        {
            if (_pendingConfiguration.IsEmpty || ChatId == Guid.Empty)
                return;

            var surface = CurrentSurface;
            var activation = _surfaceActivationGeneration;
            var hostGeneration = Volatile.Read(ref _hostGeneration);
            var wasWorking = IsWorking;
            var pending = _pendingConfiguration.Clone();
            // Worktree selection is consumed only by the first send. Configure-chat has no
            // worktree operation, so flushing other staged settings must leave this intent armed.
            pending.RemoveScalar("worktree");
            if (!_hasAuthoritativeTranscript || HasConfirmedEmptyHistory)
            {
                // Project and workspace jointly decide where the first coding turn runs. Applying
                // one before the other can strand an old worktree under a new project. Keep them
                // coupled while history is unknown and while the chat is authoritatively empty.
                pending.RemoveScalar("project");
                pending.RemoveScalar("projectId");
            }
            if (pending.IsEmpty)
                return;

            var command = new RemoteCommand(RemoteProtocol.Actions.ConfigureChat)
                .With("chatId", ChatId.ToString());
            pending.ApplyTo(command, includeCreationAliases: false);

            RemoteCommandResult result;
            try
            {
                result = await _sink.SendCommandAsync(command);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"[Mobile] Pending chat configuration failed: {ex}");
                if (wasWorking && IsCurrentHost(hostGeneration) && IsCurrentSurfaceActivation(surface, activation))
                    ReportModelConfigurationFailure(pending, null);
                return;
            }

            if (!IsCurrentHost(hostGeneration))
                return;
            if (result.AgentSelection is { } agent && !IsAmbiguousFailure(result))
                ReconcileAgentConfiguration(surface, pending, agent);

            if (!result.Ok)
            {
                if (wasWorking && IsCurrentSurfaceActivation(surface, activation))
                    ReportModelConfigurationFailure(pending, result.Error);
                if (IsCurrentSurfaceActivation(surface, activation) && result.Error is { Length: > 0 } error)
                    ErrorText = error;
                if (!IsAmbiguousFailure(result)
                    && pending.TryGetScalar("runOptions", out var rejectedRunOptions)
                    && RemoteProtocol.RunOptions.Parse(rejectedRunOptions).Contains(RemoteProtocol.RunOptions.Research, StringComparer.Ordinal))
                {
                    var rejectedOnly = new PendingChatConfiguration();
                    rejectedOnly.SetScalar("runOptions", rejectedRunOptions);
                    if (IsCurrentSurfaceActivation(surface, activation)
                        && _pendingConfiguration.TryGetScalar("runOptions", out var currentRunOptions)
                        && currentRunOptions == rejectedRunOptions)
                    {
                        _pendingConfiguration.RemoveApplied(rejectedOnly);
                        SyncRunOptions([]);
                        ErrorText = result.Error;
                    }
                    else if (!IsCurrentSurface(surface))
                    {
                        var rejectedDraft = GetDraft(surface);
                        var pruned = rejectedDraft.Configuration.Clone();
                        pruned.RemoveApplied(rejectedOnly);
                        StoreDraft(surface, rejectedDraft with { Configuration = pruned });
                    }
                }
                return;
            }

            if (IsCurrentSurfaceActivation(surface, activation))
            {
                _pendingConfiguration.RemoveApplied(pending);
                // A transcript fetched during the write may still carry the old configuration.
                Interlocked.Increment(ref _statusVersion);
                if (pending.TryGetScalar("projectId", out _) || pending.TryGetScalar("project", out _))
                    Header.FollowCheckout();
                return;
            }

            var draft = GetDraft(surface);
            var remaining = draft.Configuration.Clone();
            remaining.RemoveApplied(pending);
            StoreDraft(surface, draft with { Configuration = remaining });
        }
        finally
        {
            _configurationGate.Release();
            OnPropertyChanged(nameof(HasUnsentWork));
        }
    }

    /// <summary>Clears everything so a chat switch never flashes the previous conversation.</summary>
    public void Reset(Guid chatId, string title, string? model = null, bool isLoading = false,
        bool restoreBlankDraft = false)
    {
        IsReadBack = false;
        StatusDetailsVersion = null;
        ResetMessageActions();
        CloseFilePreview();
        HasBrowser = false;
        FinishVoiceForLeaving();
        // A dictation's notice belongs to the draft it was said for; Try again is offered there again on return.
        DismissVoiceNotice();
        IsVoiceSheetOpen = false;
        var previousSurface = CurrentSurface;
        SaveDraft(previousSurface);

        if (chatId == Guid.Empty && !HasParkedBlankDraft(restoreBlankDraft))
            _blankSurfaceGeneration++;

        // Drafts belong to chats, but async completions belong to this particular activation. A user
        // who leaves chat A and later returns to A must not receive A's stale command/upload result.
        _surfaceActivationGeneration++;
        CancelFileSuggestionSearch();
        AvailableFiles.Clear();
        SearchChatReferencesCommand.Cancel();
        AvailableChatReferences.Clear();

        _applyingServerState = true;
        try
        {
            _pendingConfiguration.Clear();
            _latestAgentSelection = null;
            _pendingRetry = null;
            _setupBaseline = null;

            ChatId = chatId;
            Title = title;
            IsLoading = isLoading;
            DisposeTurns();
            // Another chat (or a new one) is laid out as usual until its transcript says it is My Lumi.
            ExitCompanionMode();
            Turns.Clear();
            IsInteractivePickerOpen = false;
            ChatSurfaceReset?.Invoke();
            Suggestions.Clear();
            RunOptions.Clear();
            SkillChips.Clear();
            McpChips.Clear();
            QualityLevels.Clear();
            ContextWindowTiers.Clear();
            ErrorText = null;
            TranscriptErrorText = null;
            ContextCurrentTokens = 0;
            ContextTokenLimit = 0;
            CopilotUsage = null;
            StatusText = null;
            ModelSwitch = RemoteModelSwitchState.None;
            ModelSwitchNoticeText = null;
            ModelSwitchError = null;
            HasUnreadMessages = null;
            PlanContent = null;
            IsPlanOpen = false;
            IsPaused = false;
            _pauseId = null;
            IsStrategyInterrupted = false;
            (Continuation, ContinuationDetail) = (RemoteContinuation.None, null);
            IsRunSettingsSheetOpen = false;
            IsModelSheetOpen = false;
            IsContextSheetOpen = false;
            IsRunningSheetOpen = false;
            IsEffortSheetOpen = false;
            IsAddSheetOpen = false;
            IsContextPickerOpen = false;
            ContextOptions.Clear();
            ResetAgent();
            ResetVisibleActivityProgress();
            Model = model ?? (chatId == Guid.Empty ? _preferredModel : null);
            Quality = null;
            ContextWindowTier = null;
            AgentValue = null;
            AgentName = null;
            ProjectValue = null;
            ProjectName = null;
            UseWorktree = false;
            _worktreeChoiceExplicit = false;
            IsSessionActive = false;
            IsBusy = false;
            IsStreaming = false;
            RuntimeCanPause = null;
            SupportsQueuedSends = false;
            QueuedMessages.Clear();
            SyncQueuedMessages(null);
            ResetApprovals();
            Header.Reset();
            IsUploading = HasAttachmentUpload;
            _revision = -1;
            _transcriptVersion = null;
            _pendingEchoBaselineRevision = null;
            _pendingEchoRequestId = null;
            _hasAuthoritativeTranscript = chatId == Guid.Empty;
            WindowStartMessageIndex = 0;
            WindowEndMessageIndex = 0;
            TotalRawMessageCount = 0;
            ReadThroughMessageCount = 0;
            HasEarlierMessages = false;
            HasLaterMessages = false;
            IsLatestWindow = true;
            HasNewerActivity = false;
            IsConfirmingTranscript = false;
            IsWaitingForPc = false;

            RestoreDraft(CurrentSurface);
        }
        finally
        {
            _applyingServerState = false;
        }

        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(IsInitialLoading));
        OnPropertyChanged(nameof(CanChangeProjectSelection));
        OnPropertyChanged(nameof(CanChooseWorktree));
        OnPropertyChanged(nameof(ShowThinking));
        OnPropertyChanged(nameof(HasQualityLevels));
        RaiseContextChanged();
        OnPropertyChanged(nameof(HasModelSettings));
        OnPropertyChanged(nameof(SupportsRunOptions));
        OnPropertyChanged(nameof(CanUseResearch));
        RefreshEffortLevels();
        RefreshContextWindowTiers();
        RefreshBlankModelDefaults();
        OfferUnsentDictation();

        if (ChatId != Guid.Empty && HasPendingConfiguration)
            _ = FlushPendingConfigurationAsync();
    }

    public void ResetHostState()
    {
        ResetVoiceForHost();
        Interlocked.Increment(ref _hostGeneration);
        _pendingStopRequestIds.Clear();
        _steerEdits.Clear();
        _runOptionsSendsInFlight.Clear();
        _queuedActionRequests.Clear();
        _drafts.Clear();
        _surfaceMappings.Clear();
        _lastWorkspace = null;
        _lastStrategy = null;
        _closedStrategyPages.Clear();
        _pendingConfiguration.RemoveScalar("runOptions");
        _preferredModel = null;
        _showFollowUpSuggestions = true;
        _modelDefaults.Clear();
        _modelEfforts.Clear();
        _modelContextTiers.Clear();
        _modelDisplayNames.Clear();
        _modelRows.Clear();
        _pcPinnedModels.Clear();
        _pinnedModels.Clear();
        _pendingModelPins.Clear();
        _modelCatalogRevision++;
        ModelPinError = null;
        AvailableModels.Clear();
        Reset(Guid.Empty, Strings.Get("NewChat"));
        _drafts.Clear();
        _surfaceMappings.Clear();
    }

    private bool HasParkedBlankDraft(bool returning)
    {
        var blank = new ChatSurfaceIdentity(Guid.Empty, _blankSurfaceGeneration);
        return _blankSendInFlightGeneration != blank.BlankGeneration
            && !_surfaceMappings.ContainsKey(blank)
            && _drafts.TryGetValue(blank, out var draft)
            && (returning
                ? draft.HasUnsentWork
                : draft.Configuration.TryGetScalar("runOptions", out var options) && options.Length > 0);
    }

    /// <summary>The user has scrolled back from the end of the chat.</summary>
    internal bool IsReadBack { get; set; }

    public void ApplyTranscript(RemoteTranscript transcript, long? statusVersionAtRequest = null,
        long? copilotUsageVersionAtRequest = null) =>
        ApplyTranscript(transcript, statusVersionAtRequest, copilotUsageVersionAtRequest, preview: false);

    /// <summary>
    /// Shows a window of the phone's copy, unconfirmed. Its model, project and agent show at once too; what was going on
    /// in the chat, and anything it was waiting for, is the desktop's to say.
    /// </summary>
    internal void ShowFromCopy(RemoteTranscript transcript)
    {
        IsConfirmingTranscript = true;
        ApplyTranscript(transcript, null, null, preview: true);
        ApplyChatConfiguration(transcript.Status);
        IsWaitingForPc = false;
        IsLoading = false;
    }

    private void ApplyTranscript(RemoteTranscript transcript, long? statusVersionAtRequest,
        long? copilotUsageVersionAtRequest, bool preview)
    {
        IsApplyingTranscript = true;
        try
        {
            ApplyTranscriptCore(transcript, statusVersionAtRequest, copilotUsageVersionAtRequest, preview);
        }
        finally
        {
            IsApplyingTranscript = false;
            NotifyUnsentWorkChanged();
            OnPropertyChanged(nameof(IsInitialLoading));
            // Answers built anew mark the words the draft's comments are on.
            UpdateCommentHighlights();
            // An answer that finished streaming in place can be replied to now.
            ReplyToMessageCommand.NotifyCanExecuteChanged();
            TranscriptApplied?.Invoke();
        }
    }

    private void ApplyTranscriptCore(RemoteTranscript transcript, long? statusVersionAtRequest,
        long? copilotUsageVersionAtRequest, bool preview)
    {
        if (transcript.ChatId != ChatId)
            return;

        var incomingEpoch = string.IsNullOrWhiteSpace(transcript.RevisionEpoch)
            ? null
            : transcript.RevisionEpoch;
        var epochChanged = incomingEpoch is not null
                           && !string.Equals(
                               incomingEpoch,
                               _revisionEpoch,
                               StringComparison.Ordinal);

        // Revisions are monotonic only inside one running desktop generation. A server restart starts
        // a new epoch at a low revision, while a legacy server with no epoch keeps the old monotonic
        // comparison so an absent additive field never weakens stale-response rejection. A window of the
        // phone's copy isn't a late response: it was asked for here, however long ago the PC sent it.
        if (!preview && !epochChanged && transcript.Revision < _revision)
            return;

        var previousItemIds = _hasAuthoritativeTranscript
                              && IsLatestWindow && transcript.IsLatestWindow
                              && (!epochChanged || _revisionEpoch is null) && transcript.Revision > _revision
            ? Turns.SelectMany(turn => turn.DisplayItems).Select(item => item.Id)
                .ToHashSet(StringComparer.Ordinal)
            : null;
        var echo = Turns.FirstOrDefault(turn => turn.Id == EchoTurnId);
        var hadPendingEcho = echo is not null;
        var confirmedEcho = _pendingEchoRequestId is { } requestId
            ? transcript.Turns.FirstOrDefault(turn => turn.Items.FirstOrDefault() is
                { Kind: RemoteProtocol.ItemKinds.User } user && user.RequestId == requestId)
            : null;
        if (echo is not null && confirmedEcho is not null)
        {
            // Keep the bubble and its render-thread motion; only its server identity changes.
            echo.AdoptServerIdentity(confirmedEcho.Id, confirmedEcho.Items[0].Id);
            _pendingEchoBaselineRevision = null;
            _pendingEchoRequestId = null;
        }

        if (incomingEpoch is not null)
            _revisionEpoch = incomingEpoch;
        _revision = preview ? -1 : transcript.Revision;
        _transcriptVersion = transcript.IsLatestWindow ? transcript.TranscriptVersion : null;
        var tailMoved = IsLatestWindow && transcript.IsLatestWindow
            && WindowStartMessageIndex != transcript.WindowStartMessageIndex;
        if (!preview)
            Title = transcript.Title;
        WindowStartMessageIndex = transcript.WindowStartMessageIndex;
        WindowEndMessageIndex = transcript.WindowEndMessageIndex;
        TotalRawMessageCount = transcript.TotalRawMessageCount;
        ReadThroughMessageCount = transcript.ReadThroughMessageCount ?? transcript.TotalRawMessageCount;
        HasEarlierMessages = transcript.HasEarlierMessages;
        HasLaterMessages = transcript.HasLaterMessages;
        IsLatestWindow = transcript.IsLatestWindow;
        if (transcript.IsLatestWindow)
            HasNewerActivity = false;
        TranscriptErrorText = null;

        // A transcript request already in flight when Send was tapped can arrive after the
        // optimistic bubble with the same pre-send revision. Reconcile its authoritative turns
        // without counting the local echo, keeping it at the tail until a newer projection arrives.
        var retainPendingEcho = _pendingEchoBaselineRevision is { } echoRevision
                                && !epochChanged
                                && transcript.Revision <= echoRevision;
        var pendingEcho = retainPendingEcho
            ? Turns.FirstOrDefault(turn => turn.Id == EchoTurnId)
            : null;
        var keepPendingEchoInPlace = pendingEcho is not null
                                     && Turns.IndexOf(pendingEcho) == transcript.Turns.Count;
        if (pendingEcho is not null && !keepPendingEchoInPlace)
            Turns.Remove(pendingEcho);
        else if (pendingEcho is null)
        {
            ClearPendingEchoes();
        }

        // The PC numbers turns within each page. After a roll, "turn-23" can be yesterday's
        // last answer OR the new echo. Match surviving exchanges by their first message instead.
        var alignTail = Turns.Count > 0 && (tailMoved || echo is not null && confirmedEcho is not null);
        if (alignTail)
        {
            var pageIds = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var incoming in transcript.Turns)
                if (incoming.Items.FirstOrDefault()?.Id is { Length: > 0 } first)
                    pageIds[first] = incoming.Id;

            for (var index = Turns.Count - 1; index >= 0; index--)
            {
                var turn = Turns[index];
                if (ReferenceEquals(turn, pendingEcho))
                    continue;
                if (turn.Items.FirstOrDefault()?.Id is { Length: > 0 } first && pageIds.TryGetValue(first, out var pageId))
                {
                    turn.SetPageId(pageId);
                    continue;
                }
                Turns.RemoveAt(index);
                turn.Dispose();
            }
        }

        ApplyCompanionMode(transcript);
        var imageChatId = transcript.ChatId;
        Func<
            string,
            string,
            IReadOnlyList<RemoteInlineImage>,
            CancellationToken,
            Task<string>> resolveInlineImages =
            (messageId, markdown, images, cancellationToken) =>
                ResolveInlineImagesAsync(
                    imageChatId,
                    messageId,
                    markdown,
                    images,
                    cancellationToken);
        Action<string, IReadOnlyList<RemoteInlineImage>> releaseInlineImages =
            (messageId, images) =>
                ReleaseInlineImages(imageChatId, messageId, images);

        for (var i = 0; i < transcript.Turns.Count; i++)
        {
            var incoming = transcript.Turns[i];

            if (i < Turns.Count && Turns[i].Id == incoming.Id)
            {
                Turns[i].Apply(incoming, IsReadBack);
                continue;
            }

            var created = new TranscriptTurnViewModel(
                incoming.Id,
                Work,
                Messages,
                resolveInlineImages,
                releaseInlineImages,
                _companionContext);
            created.Apply(incoming);

            if (i < Turns.Count)
            {
                if (alignTail)
                    Turns.Insert(i, created);
                else
                {
                    var replaced = Turns[i];
                    Turns[i] = created;
                    replaced.Dispose();
                }
            }
            else
                Turns.Add(created);
        }

        while (Turns.Count > transcript.Turns.Count + (keepPendingEchoInPlace ? 1 : 0))
        {
            var removed = Turns[^1];
            Turns.RemoveAt(Turns.Count - 1);
            removed.Dispose();
        }

        if (pendingEcho is not null && !keepPendingEchoInPlace)
            Turns.Add(pendingEcho);

        if (previousItemIds is not null)
        {
            foreach (var item in Turns.SelectMany(turn => turn.DisplayItems))
            {
                // The optimistic bubble already arrived locally; its server copy is not a new send.
                if (!previousItemIds.Contains(item.Id)
                    && !(hadPendingEcho && item is UserTurnItemViewModel or CompanionBubbleItemViewModel { IsOutgoing: true }))
                    item.RequestEntranceAnimation();
            }
        }

        _hasAuthoritativeTranscript = !preview;
        RefreshOpenWork();
        FollowOpenAgent();
        Header.NotifyLiveActivity();
        if (IsComposerEditing)
            MarkEditedTurns();
        RefreshMessageActions();
        RefreshCompanionBubbles();
        // A local projection supplies rows and their conditional version only. Never
        // replay its status, reconcile a send or change the user's pending configuration.
        if (preview)
        {
            PlacePlan();
            OnPropertyChanged(nameof(IsEmpty));
            return;
        }
        ReconcilePendingRetry(transcript, epochChanged);
        if (!retainPendingEcho && HasNewVisibleResponseActivity(transcript))
            MarkVisibleResponseActivity();

        if (transcript.TotalRawMessageCount > 0)
        {
            // Another surface may have completed the first turn while this phone still had a
            // pre-chat workspace choice staged. Once authoritative history exists, creating or
            // detaching a worktree is no longer a valid deferred operation.
            _pendingConfiguration.RemoveScalar("worktree");
            if (transcript.Status.UsesWorktree)
            {
                _pendingConfiguration.RemoveScalar("project");
                _pendingConfiguration.RemoveScalar("projectId");
            }
        }

        ApplyTranscriptStatus(transcript.Status, statusVersionAtRequest, copilotUsageVersionAtRequest);
        PlacePlan();
        PlaceApprovals();
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(CanChooseWorktree));
        RefreshWorktreeChoice();
        if (transcript.TotalRawMessageCount > 0 && HasPendingConfiguration)
            _ = FlushPendingConfigurationAsync();
    }

    private void ReconcilePendingRetry(RemoteTranscript transcript, bool epochChanged)
    {
        foreach (var request in GetPendingSendReconciliations())
            TryReconcilePendingSend(request, transcript);

        if (_pendingRetry is not { } pending || !epochChanged || HasPendingSend)
            return;

        var error = Strings.Get("SendRestarted");
        var unsafeRetry = pending with { ReplayAllowed = false, ErrorText = error };
        var unresolved = CaptureCurrentDraft() with
        {
            ErrorText = error,
            PendingRetry = unsafeRetry
        };
        StoreDraft(CurrentSurface, unresolved);
        ApplyDraft(unresolved, restoreSelections: true);
    }

    internal IReadOnlyList<PendingSendReconciliation> GetPendingSendReconciliations()
    {
        if (HasPendingSend)
            return [];

        var requests = new List<PendingSendReconciliation>();
        Add(CurrentSurface, _pendingRetry);
        foreach (var (surface, draft) in _drafts)
        {
            if (!IsCurrentSurface(surface))
                Add(surface, draft.PendingRetry);
        }
        return requests.DistinctBy(request => request.RequestId).ToArray();

        void Add(ChatSurfaceIdentity surface, PendingRetry? pending)
        {
            if (pending is not null)
                requests.Add(new PendingSendReconciliation(
                    surface.ChatId, surface.BlankGeneration, pending.RequestId,
                    pending.Payload.BeforeMessageIndex, _hostGeneration, pending.ErrorText));
        }
    }

    internal bool TryReconcilePendingSend(PendingSendReconciliation request, RemoteTranscript transcript)
    {
        if (HasPendingSend || !IsCurrentHost(request.HostGeneration) || transcript.ChatId == Guid.Empty)
            return false;

        var surface = ResolveSurface(new ChatSurfaceIdentity(request.ChatId, request.BlankGeneration));
        if (surface.ChatId != Guid.Empty && surface.ChatId != transcript.ChatId)
            return false;

        var isCurrent = IsCurrentSurface(surface);
        var draft = isCurrent ? CaptureCurrentDraft() : GetDraft(surface);
        if (draft.PendingRetry is not { } pending ||
            !string.Equals(pending.RequestId, request.RequestId, StringComparison.Ordinal) ||
            !transcript.Turns.SelectMany(turn => turn.Items).Any(item =>
                item.Kind == RemoteProtocol.ItemKinds.User &&
                string.Equals(item.RequestId, request.RequestId, StringComparison.Ordinal)))
        {
            return false;
        }

        var remainingConfiguration = draft.Configuration.Clone();
        if (pending.Mode == SendMode.Send)
            remainingConfiguration.RemoveApplied(pending.Configuration);
        var completed = draft with
        {
            PromptText = !pending.PayloadEdited &&
                         string.Equals(draft.PromptText, pending.Payload.PromptText, StringComparison.Ordinal)
                ? ""
                : draft.PromptText,
            Attachments = draft.Attachments.Where(attachment => !pending.Payload.Attachments.Contains(attachment)).ToArray(),
            ErrorText = string.Equals(draft.ErrorText, pending.ErrorText, StringComparison.Ordinal) ? null : draft.ErrorText,
            Configuration = remainingConfiguration,
            PendingRetry = null,
            Quotes = draft.Quotes.Without(pending.Payload.Quotes)
        };
        StoreDraft(surface, completed);
        if (isCurrent)
        {
            if (pending.RestoresRunOptions)
                SyncRunOptions([]);
            ApplyDraft(completed, restoreSelections: true);
        }

        if (surface.IsBlank)
        {
            MapSurfaceToChat(surface, transcript.ChatId);
            ChatCreated?.Invoke(transcript.ChatId, surface.BlankGeneration);
        }
        return true;
    }

    public void MarkNewerActivityAvailable()
    {
        if (ChatId != Guid.Empty)
            HasNewerActivity = true;
    }

    /// <summary>The desktop's version of the latest window this phone shows, for conditional refreshes.</summary>
    internal string? TranscriptVersion => IsLatestWindow ? _transcriptVersion : null;

    internal int ReadThroughMessageCount { get; private set; }

    /// <summary>The next refresh must read the whole window.</summary>
    internal void ForgetTranscriptVersion() => _transcriptVersion = null;

    /// <summary>
    /// Applies a conditional refresh that confirmed the latest window is unchanged: the turns stay,
    /// only the live status, title and revision move. Returns false when the confirmation no longer
    /// describes what the phone shows, so the caller fetches the full window instead.
    /// </summary>
    internal bool ApplyUnchangedTranscript(RemoteTranscript transcript, long? statusVersionAtRequest,
        long? copilotUsageVersionAtRequest = null)
    {
        if (transcript.ChatId != ChatId
            || !transcript.IsUnchanged
            || !IsLatestWindow
            || _transcriptVersion is null
            || !string.Equals(transcript.TranscriptVersion, _transcriptVersion, StringComparison.Ordinal)
            || (!string.IsNullOrWhiteSpace(transcript.RevisionEpoch)
                && !string.Equals(transcript.RevisionEpoch, _revisionEpoch, StringComparison.Ordinal)))
        {
            return false;
        }

        if (transcript.Revision < _revision)
            return true;

        _revision = transcript.Revision;
        if (!string.IsNullOrWhiteSpace(transcript.Title))
            Title = transcript.Title;
        HasNewerActivity = false;
        TranscriptErrorText = null;
        _hasAuthoritativeTranscript = true;
        foreach (var turn in Turns)
            turn.RetryFailedReads();
        ApplyTranscriptStatus(transcript.Status, statusVersionAtRequest, copilotUsageVersionAtRequest);
        return true;
    }

    private void ApplyTranscriptStatus(RemoteChatStatus status, long? statusVersionAtRequest,
        long? copilotUsageVersionAtRequest)
    {
        if (statusVersionAtRequest is null || statusVersionAtRequest == StatusVersion)
            ApplyStatus(status, trackVersion: false,
                applyCopilotUsage: copilotUsageVersionAtRequest is null || copilotUsageVersionAtRequest == CopilotUsageVersion);
    }

    public void InvalidateTranscriptAuthority()
    {
        if (ChatId == Guid.Empty)
            return;

        _hasAuthoritativeTranscript = false;
        // The invalidation may represent another surface completing the first turn. Do not keep a
        // first-turn-only workspace operation armed while history is unknown.
        _pendingConfiguration.RemoveScalar("worktree");
        OnPropertyChanged(nameof(CanChooseWorktree));
    }

    public void ApplyStatus(RemoteChatStatus status) => ApplyStatus(status, trackVersion: true);

    internal void ApplyCopilotUsage(RemoteChatCopilotUsage update)
    {
        if (update.ChatId != ChatId)
            return;
        Interlocked.Increment(ref _copilotUsageVersion);
        CopilotUsage = update.Usage;
    }

    internal void ApplyReadState(bool unread)
    {
        Interlocked.Increment(ref _statusVersion);
        HasUnreadMessages = unread;
    }

    internal string? StatusDetailsVersion { get; private set; }

    private void ApplyStatus(RemoteChatStatus status, bool trackVersion, bool applyCopilotUsage = true)
    {
        if (status.ChatId != Guid.Empty && status.ChatId != ChatId)
            return;
        if (trackVersion)
            Interlocked.Increment(ref _statusVersion);
        else
            _transcriptStatusCount++;

        // Status and transcript frames are independent. The desktop can report busy and then idle
        // before the transcript carrying the first reasoning/tool/assistant row reaches the phone.
        // Preserve the working state across that gap; a visible response row, Stop, or an explicit
        // send failure is what ends the optimistic progress state.
        // The desktop briefly pauses the underlying turn to continue it on the new model. Any other pause holds the
        // work: nothing is on its way until the chat is resumed.
        var isSwitchingModel = status.ModelSwitch == RemoteModelSwitchState.Switching;
        var isHeld = !isSwitchingModel && (status.IsPaused || status.Continuation != RemoteContinuation.None);
        var isBusy = isSwitchingModel || status.IsBusy && !isHeld;
        var isStreaming = status.IsStreaming && !isHeld;
        var reportsWorking = isBusy || isStreaming;
        var reportsSessionActive = status.IsSessionActive || reportsWorking;
        var wasWorking = IsBusy || IsStreaming;
        if (reportsWorking && !wasWorking && !_hasVisibleResponseActivity)
            BeginAwaitingVisibleActivity();

        var statusChatId = status.ChatId == Guid.Empty ? ChatId : status.ChatId;
        // Assistant idle does not acknowledge a session Stop while attached work is still active.
        var pendingStopCompleted = !reportsSessionActive &&
                                   statusChatId != Guid.Empty &&
                                   _pendingStopRequestIds.Remove(statusChatId);
        var holdingProgress = !pendingStopCompleted &&
                              !isHeld &&
                              !_nextIdleEndsProgress &&
                              _awaitingVisibleActivity &&
                              ModelSwitch != RemoteModelSwitchState.Switching &&
                              !reportsWorking &&
                              wasWorking &&
                              // The work that just ended was a quiet job run: it has no reply to wait for.
                              !IsQuietJobRun &&
                              // My Lumi can end a turn with nothing to show (a reaction, or silence), so once it has
                              // taken the user's newest message there is no reply to wait for.
                              (!IsCompanion || IsCompanionMessageOnItsWay());
        _idleAwaitingVisibleActivity = holdingProgress;
        if (!reportsSessionActive)
            IsSessionActive = false;
        if (pendingStopCompleted)
        {
            ResetVisibleActivityProgress();
            ApplyWorkingState(isBusy: false, isStreaming: false);
        }
        else if (!holdingProgress)
        {
            ApplyWorkingState(isBusy, isStreaming);
            if (!reportsWorking)
                ResetVisibleActivityProgress();
        }

        if (reportsSessionActive)
            IsSessionActive = true;

        StatusText = status.StatusText;
        if (status.HasUnreadMessages is { } unread)
            HasUnreadMessages = unread;
        IsAwaitingInput = status.IsAwaitingInput;
        IsQuietJobRun = status.IsQuietJobRun;
        SetHasBrowser(status.HasBrowser);
        SupportsQueuedSends = status.SupportsQueuedSends;
        SyncQueuedMessages(status.QueuedMessages);
        SyncApprovals(status.Approvals);
        _pauseId = status.PauseId;
        IsPaused = status.IsPaused;
        RuntimeCanPause = status.RuntimeCanPause;
        (Continuation, ContinuationDetail) = (status.Continuation, status.ContinuationDetail);
        SetAvailableStrategies(status.AvailableStrategies);
        ApplyStrategy(status.Strategy);
        IsStrategyInterrupted = status.Strategy is { NeedsResume: true } header && header.Key == ChatId;
        Header.ApplyRunning(status.Running);
        ContextCurrentTokens = status.ContextCurrentTokens;
        ContextTokenLimit = status.ContextTokenLimit;
        if (applyCopilotUsage)
            CopilotUsage = status.CopilotUsage;
        // A compact status frame leaves an unchanged plan out instead of repeating it.
        if (!status.IsPlanOmitted)
        {
            PlanContent = status.PlanContent;
            StatusDetailsVersion = status.DetailsVersion;
        }

        ApplyChatConfiguration(status);
        ApplyModelSwitchStatus(status);
        Header.FollowCheckout();

        IsWritingSuggestions = status.IsWritingSuggestions;
        Sync(Suggestions, status.Suggestions
            .Where(suggestion => !string.IsNullOrWhiteSpace(suggestion))
            .Distinct(StringComparer.Ordinal)
            .Take(3)
            .ToList());
        OnPropertyChanged(nameof(Starters));
        RetrySteerEdits();
    }

    /// <summary>What the chat is set up with: its model, project, agent, skills and connectors, below what is staged here.</summary>
    private void ApplyChatConfiguration(RemoteChatStatus status)
    {
        _applyingServerState = true;
        try
        {
            var hasPendingModel = _pendingConfiguration.TryGetScalar("model", out var pendingModel)
                && !string.Equals(pendingModel, status.Model, StringComparison.OrdinalIgnoreCase);
            if (!hasPendingModel)
            {
                if (!string.IsNullOrWhiteSpace(status.Model))
                    Model = status.Model;
                if (!_pendingConfiguration.TryGetScalar("quality", out _))
                    Quality = status.Quality;
                if (!_pendingConfiguration.TryGetScalar("contextWindowTier", out _))
                    ContextWindowTier = status.ContextWindowTier;
                Sync(QualityLevels, status.QualityLevels);
                Sync(ContextWindowTiers, status.ContextWindowTiers);
            }
            ApplyAgentStatus(new RemoteAgentSelection(status.AgentId, status.AgentName, status.AgentGlyph,
                status.AgentSelectionVersion));
            var hasPendingProject = HasPendingProjectSelection;
            if (!hasPendingProject)
            {
                ProjectValue = status.ProjectId?.ToString();
                ProjectName = status.ProjectName;
            }
            if (!hasPendingProject && !_pendingConfiguration.TryGetScalar("worktree", out _))
            {
                // For an existing chat, both "local" and "worktree" are authoritative persisted
                // states. Project defaults apply only to a genuinely new surface or after the user
                // deliberately changes projects.
                _worktreeChoiceExplicit = ChatId != Guid.Empty;
                UseWorktree = status.UsesWorktree;
            }

            SyncChips(SkillChips,
                WithPendingChips(status.SkillNames, _pendingConfiguration.AddSkills, _pendingConfiguration.RemoveSkills),
                AvailableSkills, "✦");
            SyncChips(McpChips,
                WithPendingChips(status.McpNames, _pendingConfiguration.AddMcps, _pendingConfiguration.RemoveMcps),
                AvailableMcps, "⚙");
            if (!_pendingConfiguration.TryGetScalar("runOptions", out _)
                && _pendingRetry?.RestoresRunOptions != true
                && !HasRunOptionsSendInFlight(CurrentSurface))
                SyncRunOptions(status.RunOptions);
            if (status.HasComposerCatalogs)
            {
                SyncCatalog(AvailableAgents, status.AvailableAgents, "◉", namesSource: true);
                SyncCatalog(AvailableSkills, status.AvailableSkills, "✦", namesSource: true);
                SyncCatalog(AvailableMcps, status.AvailableMcps, "⚙", isConnectors: true);
                SyncCatalog(AvailableProjects, status.AvailableProjects, "▤");
            }
        }
        finally
        {
            _applyingServerState = false;
        }

        OnPropertyChanged(nameof(HasQualityLevels));
        RaiseContextChanged();
        OnPropertyChanged(nameof(HasModelSettings));
        RefreshEffortLevels();
        RefreshContextWindowTiers();

        // The sheet's rows carry their own selected state, so they have to be re-derived whenever
        // the desktop changes the selection or the catalog underneath us.
        RefreshPickerOptions();
        OnPropertyChanged(nameof(ModelSummary));
        OnPropertyChanged(nameof(RunSettingsSummary));
        OnPropertyChanged(nameof(EffortIndex));
        OnPropertyChanged(nameof(EffortMax));
        OnPropertyChanged(nameof(EffortLabel));
    }

    private void ApplyWorkingState(bool isBusy, bool isStreaming)
    {
        // Keep the combined working state continuously true when the server changes phase from
        // thinking/tools to text streaming (or back). Clearing the old flag before setting the new
        // one creates a false idle -> active edge that makes transcript observers jump to the tail.
        if (isBusy)
            IsBusy = true;
        if (isStreaming)
            IsStreaming = true;
        if (!isBusy)
            IsBusy = false;
        if (!isStreaming)
            IsStreaming = false;
    }

    private bool HasPendingIdentity(string key) =>
        _pendingConfiguration.TryGetScalar(key, out _) || _pendingConfiguration.TryGetScalar(key + "Id", out _);

    private void ReconcileAgentConfiguration(
        ChatSurfaceIdentity surface, PendingChatConfiguration attempted, RemoteAgentSelection selection)
    {
        var key = "agentId";
        if (!attempted.TryGetScalar(key, out var value))
        {
            key = "agent";
            if (!attempted.TryGetScalar(key, out value))
                return;
        }
        if (IsCurrentSurface(surface))
        {
            _pendingConfiguration.RemoveAppliedScalar(key, value);
            ApplyAgentStatus(selection);
            return;
        }

        var draft = GetDraft(surface);
        draft.Configuration.RemoveAppliedScalar(key, value);
        StoreDraft(surface, draft);
    }

    private void ApplyAgentStatus(RemoteAgentSelection selection)
    {
        if (_latestAgentSelection is { Version: { } latest }
            && (selection.Version is not { } incoming
                || incoming.Epoch == latest.Epoch && incoming.Sequence < latest.Sequence))
        {
            selection = _latestAgentSelection.Value;
        }
        else
            _latestAgentSelection = selection;

        if (HasPendingIdentity("agent"))
            return;

        var wasApplying = _applyingServerState;
        _applyingServerState = true;
        try
        {
            AgentValue = selection.Id?.ToString();
            AgentName = selection.Name;
            AgentGlyph = string.IsNullOrWhiteSpace(selection.Glyph) ? "◉" : selection.Glyph;
        }
        finally
        {
            _applyingServerState = wasApplying;
        }
    }

    private (string? Value, string? Name, string? Glyph) ResolvePendingIdentity(
        string key, IReadOnlyList<StrataComposerChip> catalog, string? currentValue, string? currentName)
    {
        if (_pendingConfiguration.TryGetScalar(key + "Id", out var id))
        {
            if (id.Length == 0)
                return (null, null, null);
            var chip = catalog.FirstOrDefault(candidate => SameName(candidate.Value, id));
            return (id, chip?.Name ?? (SameName(id, currentValue) ? currentName : null), chip?.Glyph);
        }

        _pendingConfiguration.TryGetScalar(key, out var name);
        if (string.IsNullOrEmpty(name))
            return (null, null, null);
        return (null, name, catalog.FirstOrDefault(candidate => SameName(candidate.Name, name))?.Glyph);
    }

    private static IReadOnlyList<string> WithPendingChips(
        IReadOnlyList<string> names, IReadOnlyList<string> additions, IReadOnlyList<string> removals) =>
        additions.Count == 0 && removals.Count == 0
            ? names
            : names.Except(removals, StringComparer.OrdinalIgnoreCase)
                .Union(additions, StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>
    /// Loads the pickers' catalogs from a snapshot. Kept separate from <see cref="ApplyStatus"/>
    /// because the catalogs describe the PC (which models and skills exist at all), while the status
    /// describes this one chat (which of them it is using).
    /// </summary>
    public void ApplyCatalogs(RemoteSettings settings)
    {
        _preferredModel = settings.PreferredModel;
        var showSuggestions = settings.SuggestFollowUps != false;
        if (_showFollowUpSuggestions != showSuggestions)
        {
            _showFollowUpSuggestions = showSuggestions;
            OnPropertyChanged(nameof(ShowFollowUpSuggestions));
        }
        _useByokOnly = settings.UseByokOnly;
        OnPropertyChanged(nameof(SupportsRunOptions));
        OnPropertyChanged(nameof(CanUseResearch));
        OnPropertyChanged(nameof(CanDictate));

        Sync(AvailableModels, settings.AvailableModels);

        _modelDisplayNames.Clear();
        foreach (var entry in settings.ModelDisplayNames)
        {
            var separator = entry.IndexOf('=');
            if (separator <= 0)
                continue;

            _modelDisplayNames[entry[..separator]] = entry[(separator + 1)..];
        }

        _modelEfforts.Clear();
        foreach (var entry in settings.ModelReasoningEfforts)
        {
            var separator = entry.IndexOf('=');
            if (separator <= 0)
                continue;

            _modelEfforts[entry[..separator]] =
                entry[(separator + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries);
        }

        _modelContextTiers.Clear();
        foreach (var entry in settings.ModelContextWindowTiers)
        {
            var separator = entry.IndexOf('=');
            if (separator <= 0)
                continue;

            _modelContextTiers[entry[..separator]] =
                entry[(separator + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries);
        }

        _modelDefaults.Clear();
        foreach (var defaults in settings.ModelDefaults)
            _modelDefaults[defaults.Model] = defaults;

        _modelRows.Clear();
        _pcPinnedModels.Clear();
        foreach (var row in settings.ModelOptions)
        {
            if (string.IsNullOrWhiteSpace(row.Model))
                continue;

            _modelRows[row.Model] = row;
            if (row.IsPinned)
                SetPinned(_pcPinnedModels, row.Model, pinned: true);
        }
        ShowModelPins();
        _modelCatalogRevision++;

        RefreshEffortLevels();
        RefreshContextWindowTiers(refreshPicker: false);
        var wasApplyingServerState = _applyingServerState;
        _applyingServerState = true;
        try
        {
            if (ChatId == Guid.Empty && !IsCurrentBlankSendInFlight && !HasPendingReplay)
            {
                // A PC without a preference starts a new chat on the first model it offers.
                if (!_pendingConfiguration.TryGetScalar("model", out _))
                    Model = !string.IsNullOrWhiteSpace(_preferredModel) ? _preferredModel : Model ?? AvailableModels.FirstOrDefault();
                RefreshBlankModelDefaults(refreshPicker: false);
            }
        }
        finally
        {
            _applyingServerState = wasApplyingServerState;
        }

        RefreshPickerOptions();
        OnPropertyChanged(nameof(ModelDisplayName));
        OnPropertyChanged(nameof(ModelSummary));
        OnPropertyChanged(nameof(RunSettingsSummary));
        OnPropertyChanged(nameof(CanUseResearch));
    }

    public void ApplyLibraryCatalogs(RemoteLibrary library, bool reconcileProjectSelection = true)
    {
        StatusDetailsVersion = null;
        SyncCatalog(
            AvailableAgents,
            library.Lumis.Select(item => new RemoteChip
            {
                Name = item.Name,
                Glyph = item.IconGlyph,
                Description = item.Description,
                Value = item.Id.ToString()
            }).ToList(),
            "◉", namesSource: true);
        SyncCatalog(
            AvailableSkills,
            library.Skills.Select(item => new RemoteChip
            {
                Name = item.Name,
                Glyph = item.IconGlyph,
                Description = item.Description,
                Value = item.Id.ToString()
            }).ToList(),
            "✦", namesSource: true);
        SyncCatalog(
            AvailableMcps,
            library.McpServers.Where(item => item.IsEnabled).Select(item => new RemoteChip
            {
                Name = item.Name,
                Glyph = "⚙",
                Description = item.Description,
                Value = item.Id.ToString()
            }).ToList(),
            "⚙", isConnectors: true);
        ShowNewChatConnectors();
        ApplyProjectCatalog(library.Projects, reconcileProjectSelection);
    }

    public void ApplyProjectCatalog(
        IReadOnlyList<RemoteProject> projects,
        bool reconcileSelection = true)
    {
        _projectCatalog.Clear();
        foreach (var project in projects)
            _projectCatalog[project.Id] = project;

        SyncCatalog(
            AvailableProjects,
            projects.Select(item => new RemoteChip
            {
                Name = item.Name,
                Glyph = "▤",
                Description = item.Instructions,
                Value = item.Id.ToString()
            }).ToList(),
            "▤");

        if (reconcileSelection
            && ProjectName is { Length: > 0 } projectName
            && !projects.Any(project =>
                ProjectValue is { Length: > 0 } projectValue
                    ? string.Equals(project.Id.ToString(), projectValue, StringComparison.Ordinal)
                    : string.Equals(project.Name, projectName, StringComparison.Ordinal)))
        {
            _applyingServerState = true;
            try
            {
                ProjectName = null;
                ProjectValue = null;
            }
            finally
            {
                _applyingServerState = false;
            }
            _pendingConfiguration.RemoveScalar("project");
            _pendingConfiguration.RemoveScalar("projectId");
        }

        RefreshWorktreeChoice();
        RefreshPickerOptions();
        Header.FollowCheckout();
    }

    /// <summary>Which efforts each model supports, so a chat that does not exist yet can still offer them.</summary>
    private readonly Dictionary<string, string[]> _modelEfforts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string[]> _modelContextTiers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RemoteModelDefaults> _modelDefaults = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, string> _modelDisplayNames = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The desktop picker's row for each model: its name, account and facts.</summary>
    private readonly Dictionary<string, RemoteModelOption> _modelRows = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The PC's pinned models as it last listed them, in the order they were pinned.</summary>
    private readonly List<string> _pcPinnedModels = [];

    /// <summary>The pins the sheet shows: the PC's, with the pins still on their way to it applied.</summary>
    private readonly List<string> _pinnedModels = [];

    /// <summary>Pins on their way to the PC. A catalog that crossed one in flight must not undo it.</summary>
    private readonly Dictionary<string, (bool Pinned, long Version)> _pendingModelPins = new(StringComparer.Ordinal);
    private long _modelPinVersion;

    private RemoteModelDefaults? SelectedModelDefaults =>
        Model is { Length: > 0 } model ? _modelDefaults.GetValueOrDefault(model) : null;

    private void RefreshBlankModelDefaults(bool refreshPicker = true)
    {
        if (ChatId != Guid.Empty)
            return;

        var defaults = SelectedModelDefaults;
        var hasModelCatalog = defaults is not null ||
                              AvailableModels.Contains(Model ?? "", StringComparer.OrdinalIgnoreCase);
        var wasApplyingServerState = _applyingServerState;
        _applyingServerState = true;
        try
        {
            Quality = Select("quality", QualityLevels, defaults?.Quality);
            ContextWindowTier = Select("contextWindowTier", ContextWindowTiers, defaults?.ContextWindowTier);
        }
        finally
        {
            _applyingServerState = wasApplyingServerState;
        }
        if (refreshPicker)
            RefreshPickerOptions();

        string? Select(string key, IReadOnlyList<string> options, string? effectiveDefault)
        {
            if (_pendingConfiguration.TryGetScalar(key, out var pending))
            {
                var supported = options.FirstOrDefault(option =>
                    string.Equals(option, pending, StringComparison.OrdinalIgnoreCase));
                if (supported is not null)
                {
                    _pendingConfiguration.SetScalar(key, supported);
                    return supported;
                }
                if (!hasModelCatalog)
                    return pending;

                _pendingConfiguration.RemoveScalar(key);
            }

            // Only the desktop resolves fallbacks. Missing metadata from an older host is unknown,
            // not the first slider position or a guess based on its unnormalized global preference.
            return effectiveDefault;
        }
    }

    private void CaptureBlankModelSelection(PendingChatConfiguration configuration)
    {
        Capture("model", Model);
        if (IsFusionRow(FindModelRow(Model)))
            configuration.RemoveScalar("quality");
        else
            Capture("quality", Quality);
        Capture("contextWindowTier", ContextWindowTier);

        void Capture(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                configuration.SetScalar(key, value);
            else
                configuration.RemoveScalar(key);
        }
    }

    /// <summary>
    /// Recomputes the effort levels for the selected model from the PC's model catalog.
    ///
    /// <para>Which efforts exist is a property of the MODEL, not of the chat — only the current
    /// selection is chat state. Deriving them here therefore works before a chat exists, and also
    /// repairs an open chat whose status arrived without them (the desktop only reports levels for
    /// the chat it currently has active). Falls back to whatever the status supplied when the
    /// catalog has nothing to say about the model, so a BYOK or unknown model is left alone.</para>
    /// </summary>
    private void RefreshEffortLevels()
    {
        if (Model is not { Length: > 0 } model || !_modelEfforts.TryGetValue(model, out var levels))
        {
            // Nothing authoritative to apply. For a chat that does not exist yet there is also no
            // status to fall back on, so clear rather than leave a previous model's levels behind.
            if (ChatId == Guid.Empty)
                Sync(QualityLevels, []);
            else
                return;
        }
        else
        {
            Sync(QualityLevels, levels);
        }

        OnPropertyChanged(nameof(HasQualityLevels));
        OnPropertyChanged(nameof(ModelEffortName));
        OnPropertyChanged(nameof(ModelEffortDescription));
        OnPropertyChanged(nameof(HasModelSettings));
        OnPropertyChanged(nameof(EffortMax));
        OnPropertyChanged(nameof(EffortIndex));
        OnPropertyChanged(nameof(EffortLabel));
        OnPropertyChanged(nameof(ModelSummary));
        OnPropertyChanged(nameof(RunSettingsSummary));
    }

    private void RefreshContextWindowTiers(bool refreshPicker = true)
    {
        if (Model is not { Length: > 0 } model || !_modelContextTiers.TryGetValue(model, out var tiers))
        {
            if (ChatId == Guid.Empty)
                Sync(ContextWindowTiers, []);
            else
                return;
        }
        else
        {
            Sync(ContextWindowTiers, tiers);
        }

        RaiseContextChanged();
        OnPropertyChanged(nameof(HasModelSettings));
        OnPropertyChanged(nameof(ContextWindowLabel));
        OnPropertyChanged(nameof(RunSettingsSummary));
        if (refreshPicker)
            RefreshPickerOptions();
    }

    /// <param name="namesSource">Each says where it comes from, as the PC's own list does.</param>
    /// <param name="isConnectors">The user's own are listed apart from those of plugins and Copilot.</param>
    private static void SyncCatalog(
        ObservableCollection<StrataComposerChip> target,
        IReadOnlyList<RemoteChip> source,
        string fallbackGlyph,
        bool namesSource = false,
        bool isConnectors = false)
    {
        var chips = source.Select(chip => new StrataComposerChip(
            chip.Name,
            string.IsNullOrWhiteSpace(chip.Glyph) ? fallbackGlyph : chip.Glyph!,
            SecondaryText: chip.Description,
            Value: chip.Value,
            SourceLabel: namesSource || isConnectors ? chip.Source ?? Strings.Get("App_Name") : null,
            Group: !isConnectors ? null : Strings.Get(chip.Source is null ? "External_SectionYours" : "External_SidebarHeading")))
            .ToList();
        if (target.Select(static chip => (chip.Name, chip.Value, chip.SourceLabel))
            .SequenceEqual(chips.Select(static chip => (chip.Name, chip.Value, chip.SourceLabel))))
            return;

        target.Clear();
        foreach (var chip in chips)
            target.Add(chip);
    }

    /// <summary>
    /// Replaces a collection only when it actually differs. Rebuilding it wholesale would drop the
    /// composer's current selection on every status frame — several times a second on a busy chat.
    /// </summary>
    private static void Sync(ObservableCollection<string> target, IReadOnlyList<string> source)
    {
        if (Matches(target, source, static value => value))
            return;

        target.Clear();
        foreach (var value in source)
            target.Add(value);
    }

    /// <summary>Mirrors names onto chips, borrowing each glyph from the catalog when it is known.</summary>
    private static void SyncChips(
        ObservableCollection<StrataComposerChip> target,
        IReadOnlyList<string> names,
        IReadOnlyList<StrataComposerChip> catalog,
        string fallbackGlyph)
    {
        if (Matches(target, names, static chip => chip.Name))
            return;

        target.Clear();
        foreach (var name in names)
        {
            var glyph = catalog.FirstOrDefault(chip =>
                string.Equals(chip.Name, name, StringComparison.OrdinalIgnoreCase))?.Glyph;
            target.Add(new StrataComposerChip(name, string.IsNullOrWhiteSpace(glyph) ? fallbackGlyph : glyph!));
        }
    }

    private static bool Matches<T>(
        IReadOnlyList<T> target,
        IReadOnlyList<string> source,
        Func<T, string> key)
    {
        if (target.Count != source.Count)
            return false;

        for (var i = 0; i < source.Count; i++)
        {
            if (!string.Equals(key(target[i]), source[i], StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Applies hot streaming text without a transcript refetch. Returns false when the target row is
    /// not present yet or the text has a gap, which tells the caller to pull a fresh transcript.
    /// </summary>
    public bool ApplyDelta(RemoteStreamDelta delta) =>
        ApplyStreamDelta(delta) is StreamDeltaOutcome.Applied or StreamDeltaOutcome.Ignored;

    /// <summary>
    /// Applies one streaming delta by position. Text the phone already shows is never shortened or
    /// duplicated: a delta that overlaps the current text appends only its new tail, one that is
    /// entirely covered is ignored, and a replacement that is a prefix of the current text is stale.
    /// </summary>
    internal StreamDeltaOutcome ApplyStreamDelta(RemoteStreamDelta delta)
    {
        if (delta.ChatId != ChatId)
            return StreamDeltaOutcome.Ignored;

        foreach (var turn in Turns)
        {
            foreach (var item in turn.Items)
            {
                if (item.Id != delta.ItemId)
                    continue;

                switch (item)
                {
                    case AssistantItemViewModel assistant:
                    {
                        var outcome = MergeStreamChunk(
                            assistant.SourceText,
                            delta,
                            RemoteProtocol.MobileAssistantTextLimit,
                            out var assistantText);
                        if (outcome != StreamDeltaOutcome.Applied)
                            return outcome;
                        assistant.ApplyStreamText(assistantText);
                        MarkVisibleResponseActivity();
                        return outcome;
                    }
                    default:
                        return StreamDeltaOutcome.Missing;
                }
            }
        }

        return StreamDeltaOutcome.Missing;
    }

    internal static StreamDeltaOutcome MergeStreamChunk(
        string current,
        RemoteStreamDelta delta,
        int limit,
        out string text)
    {
        text = current;
        if (delta.Offset < 0)
        {
            var replacement = RemoteProtocol.TruncateForMobile(delta.Text, limit) ?? "";
            // A full-text frame that the phone already extends is older than what it shows.
            if (current.StartsWith(replacement, StringComparison.Ordinal))
                return StreamDeltaOutcome.Ignored;

            text = replacement;
            return StreamDeltaOutcome.Applied;
        }

        if (delta.Offset > current.Length)
            return StreamDeltaOutcome.Gap;

        var overlap = current.Length - delta.Offset;
        if (overlap >= delta.Text.Length)
        {
            return current.AsSpan(delta.Offset, delta.Text.Length).SequenceEqual(delta.Text)
                ? StreamDeltaOutcome.Ignored
                : StreamDeltaOutcome.Gap;
        }

        if (!current.AsSpan(delta.Offset).SequenceEqual(delta.Text.AsSpan(0, overlap)))
            return StreamDeltaOutcome.Gap;

        text = RemoteProtocol.TruncateForMobile(current + delta.Text[overlap..], limit) ?? "";
        return StreamDeltaOutcome.Applied;
    }

    private bool CanSend() =>
        !IsLoading
        && !AwaitsPc
        && IsLatestWindow
        && !IsUploading
        && !IsTakingPhotoForCurrentDraft
        && !HasPendingSend
        // In a desktop's window sending ends a dictation and takes its words along. A phone's ✓ ends it first.
        && (IsDictating ? ShowsLikePc : HasSendDraft);

    [RelayCommand(CanExecute = nameof(CanSend))]
    private Task SendAsync() => SendDraftAsync();

    private bool CanQueueSend() => HasChat && SupportsQueuedSends && CanSend();

    [RelayCommand(CanExecute = nameof(CanQueueSend))]
    private Task QueueSendAsync() => SendDraftAsync(SendMode.Queue);

    private async Task SendDraftAsync(SendMode? mode = null)
    {
        if (await FinishVoiceBeforeSendAsync() && TryTakeStrategyCommand())
            await SendCoreAsync(mode ?? (!IsWorking ? SendMode.Send
                : HasRunOptions ? SendMode.StopAndSend : SendMode.Steer));
    }

    private async Task SendCoreAsync(SendMode mode)
    {
        var hostGeneration = Volatile.Read(ref _hostGeneration);
        var surface = CurrentSurface;
        var activation = _surfaceActivationGeneration;
        if (surface.ChatId != Guid.Empty)
            _pendingStopRequestIds.Remove(surface.ChatId);
        LockBlankProjectSelection(surface);
        var draftText = PromptText;
        var text = draftText.Trim();

        // An attachment on its own is a complete message: "look at this". So are comments.
        if (text.Length == 0 && !HasAttachments && !HasPendingComments)
            return;

        var attached = Attachments.ToArray();
        var chatReferences = CaptureChatReferences();
        var quotes = CaptureQuotes();
        var runOptions = GetSelectedRunOptionIds();
        if (runOptions.Contains(RemoteProtocol.RunOptions.Research, StringComparer.Ordinal) && !CanUseResearch)
        {
            ErrorText = Strings.Get("ResearchRequiresCopilot");
            return;
        }

        var payload = new SendPayload(draftText, attached, runOptions, TotalRawMessageCount + 1,
            chatReferences, quotes, IsAwaitingInput);
        var matchingRetry = _pendingRetry is { PayloadEdited: false } pendingRetry &&
                            pendingRetry.Payload.Matches(draftText, attached, runOptions, chatReferences, quotes)
            ? pendingRetry
            : null;
        if (matchingRetry is not null &&
            (!matchingRetry.ReplayAllowed ||
             _now() - matchingRetry.CreatedAtUtc >= PendingRetryReplayWindow))
        {
            ErrorText =
                Strings.Get("SendReplayUnavailable");
            return;
        }
        if (matchingRetry is not null)
            payload = matchingRetry.Payload.Copy();
        if (surface.IsBlank && matchingRetry is null)
            _pendingStopBlankGeneration = null;
        var requestId = matchingRetry?.RequestId ?? Guid.NewGuid().ToString("N");
        // Reusing an idempotency key means replaying the same command. Configuration changed after
        // the timeout remains pending and is flushed after the original request is acknowledged.
        var pendingConfiguration = matchingRetry?.Configuration.Clone() ??
                                   _pendingConfiguration.Clone();
        // Strategy choices travel with this message rather than persisting onto the next draft.
        pendingConfiguration.RemoveScalar("runOptions");
        // An explicit clear is a configuration edit, not a strategy carried by a message.
        if (runOptions.Length > 0)
            _pendingConfiguration.RemoveScalar("runOptions");
        if (surface.IsBlank && matchingRetry is null)
            CaptureBlankModelSelection(pendingConfiguration);
        var effectiveMode = matchingRetry?.Mode ?? mode;

        PromptText = "";
        ChatReferenceItems.Clear();
        ClearQuotes();
        ErrorText = null;

        // Lumi reads files by path, so an attachment reaches it as a line naming where the file is.
        // Uploading put the bytes on the PC; this is what tells Lumi to go and look.
        var prompt = BuildSendPrompt(payload);

        Attachments.Clear();
        RunOptions.Clear();
        var trackedRunOptionsSend = payload.RunOptions.Length > 0;
        if (trackedRunOptionsSend)
        {
            Interlocked.Increment(ref _statusVersion);
            _runOptionsSendsInFlight.Add(surface);
        }
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(CanChooseWorktree));
        NotifySendCommandsCanExecuteChanged();

        // Queued drafts don't enter the transcript or start a Thinking indicator until the PC sends them.
        TranscriptTurnViewModel? echo = null;
        if (effectiveMode != SendMode.Queue)
        {
            BeginAwaitingVisibleActivity();
            IsBusy = true;
            // The user's message has a reply on its way, even if it lands during a quiet job run.
            IsQuietJobRun = false;
            echo = AddPendingEcho(text, requestId, effectiveMode, attached, payload.RunOptions, payload.Quotes);
            if (surface.ChatId != Guid.Empty)
                ChatActivitySubmitted?.Invoke(surface.ChatId, text);
        }

        var command = new RemoteCommand(effectiveMode == SendMode.Queue
            ? RemoteProtocol.Actions.QueueMessage
            : RemoteProtocol.Actions.SendMessage)
        {
            RequestId = requestId,
            ChatReferences = payload.ChatReferences.Length > 0 ? payload.ChatReferences : null,
            ReplyTo = payload.Quotes.Reply,
            Comments = payload.Quotes.Comments.Length > 0 ? payload.Quotes.Comments : null
        }.With("message", prompt);
        if (surface.ChatId != Guid.Empty)
        {
            command.With("chatId", surface.ChatId.ToString());
        }
        else
        {
            // Say so explicitly. Sending no chatId leaves the desktop to guess, and its guess is
            // "whichever chat I currently have open" — which posted the message into an unrelated
            // conversation. A deferred chat has no id yet, so the intent has to travel as a flag.
            command.With("newChat", "true");
        }

        pendingConfiguration.ApplyTo(command, includeCreationAliases: surface.IsBlank);
        if (payload.RunOptions.Length > 0)
            command.WithList("runOptions", payload.RunOptions);

        if (effectiveMode == SendMode.Steer)
            command.With("steer", "true");
        if (effectiveMode == SendMode.StopAndSend)
            command.With("stopAndSend", "true");

        // Capture the send and paint its feedback before waiting for a settings round trip.
        // The transport remains serialized with configuration changes.
        using var cancellation = new CancellationTokenSource();
        var staged = (Surface: surface, HostGeneration: hostGeneration, Cancellation: cancellation);
        void ReturnCancelledDraft()
        {
            if (!IsCurrentHost(hostGeneration))
                return;
            RestoreSendDraftForSurface(
                surface, activation, payload, pendingConfiguration, requestId,
                matchingRetry is not null, effectiveMode, null, echo);
            if (!surface.IsBlank && echo is not null)
                ChatActivitySubmissionFailed?.Invoke(surface.ChatId);
        }
        _stagedSends.Add(staged);
        try
        {
            await _configurationGate.WaitAsync(cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (trackedRunOptionsSend)
                _runOptionsSendsInFlight.Remove(surface);
            ReturnCancelledDraft();
            return;
        }
        finally
        {
            _stagedSends.Remove(staged);
        }
        try
        {
            if (!IsCurrentHost(hostGeneration))
                return;
            if (cancellation.IsCancellationRequested)
            {
                ReturnCancelledDraft();
                return;
            }

            RemoteCommandResult result;
            try
            {
                result = await _sink.SendCommandAsync(command);
            }
            catch (Exception ex)
            {
                if (!IsCurrentHost(hostGeneration))
                    return;

                if (surface.IsBlank && _pendingStopBlankGeneration == surface.BlankGeneration)
                    _pendingStopBlankGeneration = null;
                RestoreSendDraftForSurface(
                    surface,
                    activation,
                    payload,
                    pendingConfiguration,
                    requestId,
                    false,
                    effectiveMode,
                    Strings.Get("SendMessageFailed"),
                    echo);
                if (!surface.IsBlank && echo is not null)
                    ChatActivitySubmissionFailed?.Invoke(surface.ChatId);
                Trace.TraceWarning($"[Mobile] Send failed: {ex}");
                return;
            }

            if (!IsCurrentHost(hostGeneration))
                return;

            if (surface.IsBlank
                && result.ChatId is { } createdChatId
                && createdChatId != Guid.Empty
                && _pendingStopBlankGeneration == surface.BlankGeneration)
            {
                _pendingStopBlankGeneration = null;
                await StopCreatedChatAsync(createdChatId);
            }
            else if (surface.IsBlank
                     && !result.Ok
                     && !IsAmbiguousFailure(result)
                     && _pendingStopBlankGeneration == surface.BlankGeneration)
            {
                _pendingStopBlankGeneration = null;
            }

            var targetSurface = result.ChatId is { } resultChatId && resultChatId != Guid.Empty
                ? MapSurfaceToChat(surface, resultChatId)
                : ResolveSurface(surface);

            if (!result.Ok)
            {
                RestoreSendDraftForSurface(
                    surface,
                    activation,
                    payload,
                    pendingConfiguration,
                    result.RequestId ?? requestId,
                    IsAmbiguousFailure(result),
                    effectiveMode,
                    result.Error ?? Strings.Get("SendMessageFailed"),
                    echo);
                if (!surface.IsBlank && echo is not null)
                    ChatActivitySubmissionFailed?.Invoke(surface.ChatId);

                if (surface.IsBlank &&
                    result.ChatId is { } failedCreatedId &&
                    failedCreatedId != Guid.Empty)
                {
                    ChatCreated?.Invoke(failedCreatedId, surface.BlankGeneration);
                }

                return;
            }

            // A steer or Stop & Send can be accepted without applying any composer settings.
            // Leave them for configure_chat; the send receipt only confirms the message.
            CompleteSuccessfulSend(targetSurface, activation,
                effectiveMode == SendMode.Send ? pendingConfiguration : null);

            if (surface.IsBlank && result.ChatId is { } created && created != Guid.Empty)
                ChatCreated?.Invoke(created, surface.BlankGeneration);
            else if (surface.IsBlank)
                ReleaseBlankProjectSelection(surface);
        }
        finally
        {
            if (trackedRunOptionsSend)
                _runOptionsSendsInFlight.Remove(surface);
            _configurationGate.Release();
            if (!_pendingConfiguration.IsEmpty && ChatId != Guid.Empty)
                _ = FlushPendingConfigurationAsync();
        }
    }

    private bool HasRunOptionsSendInFlight(ChatSurfaceIdentity surface)
    {
        if (_runOptionsSendsInFlight.Count == 0)
            return false;
        var resolved = ResolveSurface(surface);
        return _runOptionsSendsInFlight.Any(candidate => ResolveSurface(candidate) == resolved);
    }

    private void RestoreSendDraftForSurface(
        ChatSurfaceIdentity surface,
        long activation,
        SendPayload sentPayload,
        PendingChatConfiguration sentConfiguration,
        string requestId,
        bool preserveRequestIdentity,
        SendMode mode,
        string? error,
        TranscriptTurnViewModel? echo)
    {
        var originSurface = surface;
        surface = ResolveSurface(surface);
        var isOriginalActivation = IsCurrentActivation(activation);
        var shouldApplyToCurrent = IsCurrentSurface(surface);
        var draft = shouldApplyToCurrent ? CaptureCurrentDraft() : GetDraft(surface);
        var attachments = draft.Attachments.ToList();
        foreach (var attachment in sentPayload.Attachments)
        {
            if (!attachments.Contains(attachment))
                attachments.Add(attachment);
        }

        // A rejected clarification or queue request comes back ahead of anything typed since.
        // Never merge a possible retry: the PC may already have taken that exact message.
        var prepend = !preserveRequestIdentity && (mode == SendMode.Queue || sentPayload.WasAwaitingInput);
        var (promptText, chatReferences) = prepend
            ? PrependReferenceDraft(sentPayload.PromptText, sentPayload.ChatReferences, draft.PromptText, draft.ChatReferences)
            : draft.PromptText.Length == 0
                ? (sentPayload.PromptText, sentPayload.ChatReferences)
                : (draft.PromptText, draft.ChatReferences);
        // The reply and comments it took come back too, ahead of any made since.
        var quotes = MessageQuotes.Merge(sentPayload.Quotes, draft.Quotes);
        var configuration = draft.Configuration.Clone();
        configuration.MergeFrom(
            sentConfiguration,
            overwriteScalars: false,
            overwriteCollectionValues: false);
        var restoreRunOptions = sentPayload.RunOptions.Length > 0 && !configuration.TryGetScalar("runOptions", out _);
        if (restoreRunOptions && !preserveRequestIdentity)
            configuration.SetScalar("runOptions", RemoteProtocol.RunOptions.Format(sentPayload.RunOptions));
        var retry = preserveRequestIdentity
            ? new PendingRetry(
                requestId,
                sentPayload,
                sentConfiguration.Clone(),
                mode,
                _now(),
                ReplayAllowed: true)
            {
                PayloadEdited = !sentPayload.Matches(promptText, attachments,
                    restoreRunOptions ? sentPayload.RunOptions : GetDraftRunOptions(configuration), chatReferences, quotes),
                RestoresRunOptions = restoreRunOptions,
                ErrorText = error
            }
            : null;
        var restored = new DraftState(
            promptText,
            [.. attachments],
            error ?? draft.ErrorText,
            configuration,
            retry,
            chatReferences,
            quotes);

        if (!preserveRequestIdentity)
            ReleaseBlankProjectSelection(originSurface);

        StoreDraft(surface, restored);
        if (!shouldApplyToCurrent)
            return;

        ApplyDraft(restored, restoreSelections: true);
        if (prepend)
            ComposerCaretToEndRequested?.Invoke();
        if (isOriginalActivation && echo is not null)
        {
            ResetVisibleActivityProgress();
            IsBusy = false;
            RemovePendingEcho(echo);
        }
    }

    private void CompleteSuccessfulSend(
        ChatSurfaceIdentity surface,
        long activation,
        PendingChatConfiguration? sentConfiguration)
    {
        surface = ResolveSurface(surface);
        var isActive = IsCurrentSurfaceActivation(surface, activation);
        var draft = isActive ? CaptureCurrentDraft() : GetDraft(surface);
        var remainingConfiguration = draft.Configuration.Clone();
        if (sentConfiguration is not null)
            remainingConfiguration.RemoveApplied(sentConfiguration);
        var completed = draft with
        {
            ErrorText = null,
            Configuration = remainingConfiguration,
            PendingRetry = null
        };

        StoreDraft(surface, completed);
        if (isActive)
        {
            ErrorText = null;
            if (sentConfiguration is { IsEmpty: false })
            {
                _pendingConfiguration.RemoveApplied(sentConfiguration);
                Interlocked.Increment(ref _statusVersion);
            }
            _pendingRetry = null;
            OnPropertyChanged(nameof(CanChooseWorktree));
            if (ChatId != Guid.Empty && HasPendingConfiguration)
                _ = FlushPendingConfigurationAsync();
        }
    }

    private static bool IsAmbiguousFailure(RemoteCommandResult result) =>
        result.IsTimeout || result.IsOutcomeUnknown;

    private bool _awaitingVisibleActivity;
    private bool _idleAwaitingVisibleActivity;
    private bool _hasVisibleResponseActivity;
    /// <summary>A Stop's response kept a reply's progress that may be the stopped reply's, so the next idle ends
    /// that progress instead of holding it for a first visible row that may never come.</summary>
    private bool _nextIdleEndsProgress;
    private readonly HashSet<string> _visibleActivityBaselineItemIds = new(StringComparer.Ordinal);
    private string? _visibleActivityBaselineTurnId;
    private long? _pendingEchoBaselineRevision;
    private long? _pendingStopBlankGeneration;

    private void BeginAwaitingVisibleActivity()
    {
        _nextIdleEndsProgress = false;
        _idleAwaitingVisibleActivity = false;
        _hasVisibleResponseActivity = false;
        _visibleActivityBaselineItemIds.Clear();

        var latestTurn = Turns.LastOrDefault(turn => turn.Id != EchoTurnId);
        _visibleActivityBaselineTurnId = latestTurn?.Id;
        if (latestTurn is not null)
        {
            foreach (var item in latestTurn.Items)
            {
                if (IsVisibleResponseActivity(item))
                    _visibleActivityBaselineItemIds.Add(item.Id);
            }
        }

        SetAwaitingVisibleActivity(true);
    }

    private void SetAwaitingVisibleActivity(bool value)
    {
        if (_awaitingVisibleActivity == value)
            return;

        _awaitingVisibleActivity = value;
        OnPropertyChanged(nameof(ShowThinking));
        OnPropertyChanged(nameof(WorkingStatusText));
    }

    private void MarkVisibleResponseActivity()
    {
        var idle = _idleAwaitingVisibleActivity;
        _idleAwaitingVisibleActivity = false;
        _hasVisibleResponseActivity = true;
        _visibleActivityBaselineItemIds.Clear();
        _visibleActivityBaselineTurnId = null;
        SetAwaitingVisibleActivity(false);
        // A newer idle frame can arrive while the reply's transcript request is still in flight.
        // That request must not apply stale status, but the held idle now has visible content.
        if (idle)
            ApplyWorkingState(isBusy: false, isStreaming: false);
    }

    private void ResetVisibleActivityProgress()
    {
        _nextIdleEndsProgress = false;
        _idleAwaitingVisibleActivity = false;
        _hasVisibleResponseActivity = false;
        _visibleActivityBaselineItemIds.Clear();
        _visibleActivityBaselineTurnId = null;
        SetAwaitingVisibleActivity(false);
    }

    private bool HasNewVisibleResponseActivity(RemoteTranscript transcript)
    {
        if (transcript.Turns.Count == 0)
            return false;

        var latestTurn = transcript.Turns[^1];
        var isNewTurn = !string.Equals(
            latestTurn.Id,
            _visibleActivityBaselineTurnId,
            StringComparison.Ordinal);
        foreach (var item in TurnRows.Of(latestTurn).Rows)
        {
            if (!IsVisibleResponseActivity(item))
                continue;

            if (isNewTurn || !_visibleActivityBaselineItemIds.Contains(item.Id))
                return true;
        }

        return false;
    }

    private static bool IsVisibleResponseActivity(RemoteTranscriptItem item)
    {
        // My Lumi can take a message and answer with no row at all (a reaction, or nothing), so the PC marks the
        // message it took as seen, and that is its response.
        if (item.Kind == RemoteProtocol.ItemKinds.User)
            return item.IsSeen;

        return item.Kind != RemoteProtocol.ItemKinds.Assistant
               || item.IsStreaming
               || !string.IsNullOrWhiteSpace(item.Text);
    }

    private static bool IsVisibleResponseActivity(TranscriptItemViewModel item) => item switch
    {
        UserTurnItemViewModel => false,
        CompanionBubbleItemViewModel bubble => bubble.IsIncoming || bubble.IsSeen,
        AssistantItemViewModel assistant => assistant.IsStreaming || assistant.Text.Length > 0,
        _ => true
    };

    private async Task StopCreatedChatAsync(Guid chatId)
    {
        try
        {
            var result = await _sink.SendCommandAsync(
                new RemoteCommand(RemoteProtocol.Actions.StopGeneration)
                    .With("chatId", chatId.ToString()));
            if (!result.Ok)
                Trace.TraceWarning($"[Mobile] Could not stop newly created chat {chatId}: {result.Error}");
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Mobile] Could not stop newly created chat {chatId}: {ex}");
        }
    }

    /// <summary>Identifies the local bubble until the desktop confirms its request.</summary>
    internal const string EchoTurnId = "__pending_echo__";
    private string? _pendingEchoRequestId;

    private TranscriptTurnViewModel? AddPendingEcho(
        string text,
        string requestId,
        SendMode mode,
        IReadOnlyList<PendingAttachment> attachments,
        IReadOnlyList<string> runOptions,
        MessageQuotes quotes)
    {
        _pendingEchoBaselineRevision = _revision;
        _pendingEchoRequestId = requestId;
        var surface = CurrentSurface;
        var imageChatId = surface.ChatId;
        var turn = new TranscriptTurnViewModel(
            EchoTurnId,
            Work,
            Messages,
            (messageId, markdown, images, cancellationToken) =>
            {
                // A blank surface receives its chat id only after the creating send is accepted.
                if (imageChatId == Guid.Empty)
                    imageChatId = ResolveSurface(surface).ChatId;
                return ResolveInlineImagesAsync(imageChatId, messageId, markdown, images, cancellationToken);
            },
            (messageId, images) => ReleaseInlineImages(imageChatId, messageId, images),
            _companionContext);
        var echoItem = new RemoteTranscriptItem
        {
            Id = EchoTurnId,
            RequestId = requestId,
            Kind = RemoteProtocol.ItemKinds.User,
            Text = text,
            Timestamp = DateTimeOffset.Now,
            Attachments = attachments.Select(file => new RemoteAttachment
            {
                FileName = file.FileName,
                Path = file.Path,
                Extension = Path.GetExtension(file.FileName)
            }).ToList(),
            RunOptions = runOptions.Count > 0 ? [.. runOptions] : null,
            QuoteAuthor = quotes.Reply is { } reply ? reply.Author ?? Strings.Get("AuthorLumi") : null,
            QuoteText = quotes.Reply is { } quoted
                ? QuotePreview.Build(quoted.Quote, quoted.IsSelection, QuotePreview.ReplyLength)
                : null,
            QuoteMessageId = quotes.Reply?.MessageId,
            Comments = quotes.Comments.Length > 0 ? [.. quotes.Comments] : null,
            HasOnlyComments = text.Length == 0 && attachments.Count == 0 && quotes.Comments.Length > 0,
            SteerState = mode switch
            {
                SendMode.Steer => "Steering",
                SendMode.StopAndSend => "Queued",
                _ => null
            }
        };
        TranscriptItemViewModel user;
        if (_companionContext is { } companion)
            user = new CompanionBubbleItemViewModel(echoItem, companion, Messages) { IsLocalEcho = true };
        else
            user = new UserTurnItemViewModel(echoItem, Messages);
        user.RequestEntranceAnimation();
        turn.Items.Add(user);

        Turns.Add(turn);
        RefreshCompanionBubbles();
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(CanChooseWorktree));
        return turn;
    }

    private async Task<string> ResolveInlineImagesAsync(
        Guid chatId,
        string messageId,
        string markdown,
        IReadOnlyList<RemoteInlineImage> images,
        CancellationToken cancellationToken)
    {
        if (_sink is not IRemoteMarkdownImageSink imageSink
            || chatId == Guid.Empty
            || !Guid.TryParseExact(messageId, "N", out var parsedMessageId))
        {
            return markdown;
        }

        var downloads = images.Select(async image =>
        {
            var path = await imageSink.DownloadMarkdownImageAsync(
                chatId,
                parsedMessageId,
                image.Index,
                image.FileName,
                cancellationToken);
            return (image.Index, Path: path);
        });
        var resolved = await Task.WhenAll(downloads);
        var replacements = resolved
            .Where(result => !string.IsNullOrWhiteSpace(result.Path))
            .ToDictionary(
                result => result.Index,
                result => result.Path!);

        return RemoteMarkdownImages.RewriteTargets(markdown, replacements);
    }

    private void ReleaseInlineImages(
        Guid chatId,
        string messageId,
        IReadOnlyList<RemoteInlineImage> images)
    {
        if (_sink is IRemoteMarkdownImageSink imageSink
            && chatId != Guid.Empty
            && Guid.TryParseExact(messageId, "N", out var parsedMessageId))
        {
            imageSink.ReleaseMarkdownImages(
                chatId,
                parsedMessageId,
                images);
        }
    }

    private void RemovePendingEcho(TranscriptTurnViewModel? turn)
    {
        if (turn is null || turn.Id != EchoTurnId)
            return;

        var removed = Turns.Remove(turn);
        _pendingEchoBaselineRevision = null;
        _pendingEchoRequestId = null;
        if (removed)
        {
            turn.Dispose();
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(CanChooseWorktree));
        }
    }

    /// <summary>
    /// Drops any optimistic echo still in the list. Called before applying a server transcript: the
    /// server's copy of that message is authoritative, and leaving the echo would double it.
    /// </summary>
    private void ClearPendingEchoes()
    {
        var removed = false;
        for (var i = Turns.Count - 1; i >= 0; i--)
        {
            if (Turns[i].Id == EchoTurnId)
            {
                var removedTurn = Turns[i];
                Turns.RemoveAt(i);
                removedTurn.Dispose();
                removed = true;
            }
        }

        _pendingEchoBaselineRevision = null;
        _pendingEchoRequestId = null;
        if (removed)
        {
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(CanChooseWorktree));
        }
    }

    /// <summary>
    /// Raised when sending into an empty surface caused the desktop to create a chat, even if the
    /// first turn itself failed after creation.
    /// </summary>
    public event Action<Guid, long>? ChatCreated;

    public event Action<Guid, string>? ChatActivitySubmitted;

    public event Action<Guid>? ChatActivitySubmissionFailed;

    /// <summary>Raised whenever chat activation clears the visible transcript, even for the same id.</summary>
    public event Action? ChatSurfaceReset;

    private void DisposeTurns()
    {
        // The following Turns.Clear detaches observers once for the page. Do not rescan
        // every remaining item for each individual turn's disposal.
        IsApplyingTranscript = true;
        try
        {
            foreach (var turn in Turns)
                turn.Dispose();
        }
        finally { IsApplyingTranscript = false; }
    }

    /// <summary>
    /// Promotes the blank surface that issued a send to its server-assigned chat id.
    /// The generation check matters because the UI-thread post may run after the user tapped New Chat
    /// again, even though the command result itself originally completed on the right surface.
    /// </summary>
    public bool TryAdoptCreatedChat(Guid chatId, long blankGeneration)
    {
        if (chatId == Guid.Empty ||
            ChatId != Guid.Empty ||
            _blankSurfaceGeneration != blankGeneration)
        {
            return false;
        }

        var blankSurface = new ChatSurfaceIdentity(Guid.Empty, blankGeneration);
        MapSurfaceToChat(blankSurface, chatId);
        ReleaseBlankProjectSelection(blankSurface);
        // A model picked while the creating send was pending belongs to the next configuration,
        // including the effective defaults now displayed for that model, not the first send's.
        if (_pendingConfiguration.TryGetScalar("model", out _))
            CaptureBlankModelSelection(_pendingConfiguration);
        ChatId = chatId;

        return true;
    }

    [RelayCommand]
    private async Task StopAsync()
    {
        var surface = CurrentSurface;
        foreach (var staged in _stagedSends.Where(staged =>
                     IsCurrentHost(staged.HostGeneration)
                     && ResolveSurface(staged.Surface) == ResolveSurface(surface)).ToArray())
            staged.Cancellation.Cancel();

        if (ChatId == Guid.Empty)
        {
            ResetVisibleActivityProgress();
            IsSessionActive = false;
            IsBusy = false;
            IsStreaming = false;
            _pendingStopBlankGeneration = _blankSurfaceGeneration;
            return;
        }

        var activation = _surfaceActivationGeneration;
        var chatId = ChatId;
        var previousStatus = StatusText;
        var requestId = _pendingStopRequestIds.TryGetValue(chatId, out var pendingRequestId)
            ? pendingRequestId
            : Guid.NewGuid().ToString("N");
        _pendingStopRequestIds[chatId] = requestId;
        StatusText = Strings.Get("Stopping");
        var statusVersionAtStop = StatusVersion;
        var transcriptStatusesAtStop = _transcriptStatusCount;
        var command = new RemoteCommand(RemoteProtocol.Actions.StopGeneration)
        {
            RequestId = requestId
        }.With("chatId", chatId.ToString());
        RemoteCommandResult result;
        try
        {
            result = await _sink.SendCommandAsync(command);
        }
        catch (Exception ex)
        {
            if (!IsCurrentSurfaceActivation(surface, activation))
                return;
            if (!_pendingStopRequestIds.TryGetValue(chatId, out var currentRequestId) ||
                !string.Equals(currentRequestId, requestId, StringComparison.Ordinal))
            {
                return;
            }
            ErrorText = Strings.Get("StopTurnFailedReason", ex.Message);
            StatusText = Strings.Get("Stopping");
            return;
        }

        if (!IsCurrentSurfaceActivation(surface, activation))
            return;
        if (!_pendingStopRequestIds.TryGetValue(chatId, out var activeRequestId) ||
            !string.Equals(activeRequestId, requestId, StringComparison.Ordinal))
        {
            return;
        }

        if (IsAmbiguousFailure(result))
        {
            ErrorText = result.Error;
            StatusText = Strings.Get("Stopping");
            return;
        }

        if (_pendingStopRequestIds.TryGetValue(chatId, out var completedRequestId) &&
            string.Equals(completedRequestId, requestId, StringComparison.Ordinal))
        {
            _pendingStopRequestIds.Remove(chatId);
        }
        if (!result.Ok)
        {
            ErrorText = result.Error ?? Strings.Get("StopTurnFailed");
            StatusText = previousStatus;
            return;
        }

        // A success with a note stopped the reply but left a command the PC can't stop running, so the
        // session, and with it Stop session, stays.
        var leftCommandRunning = !string.IsNullOrWhiteSpace(result.Error);
        // A status that reached the phone after the Stop went out, pushed or carried by a transcript, and still
        // reports work is the reply the PC started next (from its queue, say), so that reply's state stays and the
        // response only adds its note.
        var newerStatus = StatusVersion != statusVersionAtStop || _transcriptStatusCount != transcriptStatusesAtStop;
        var nextReplyRunning = newerStatus && IsWorking && !_idleAwaitingVisibleActivity;
        if (nextReplyRunning)
        {
            // That status can also be the stopped reply's own, sent just before the stop, or the stop can have
            // stopped the reply that started next, so the next idle ends this progress instead of holding it.
            _nextIdleEndsProgress = true;
        }
        else
        {
            ResetVisibleActivityProgress();
            if (!leftCommandRunning)
                IsSessionActive = false;
            IsBusy = false;
            IsStreaming = false;
            StatusText = null;
        }
        if (leftCommandRunning)
            ErrorText = result.Error;
    }

    /// <summary>
    /// Explicit Stop &amp; Send: abort the running desktop turn and submit this draft as a fresh turn.
    /// Ordinary mid-turn Send remains steering.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanSend))]
    private Task StopAndSendAsync() => SendDraftAsync(SendMode.StopAndSend);

    [RelayCommand]
    private async Task SendSteeredNowAsync(UserTurnItemViewModel? item)
    {
        if (item is { CanSendNow: true } && await SendSteerActionAsync(item, RemoteProtocol.Actions.SendSteeredNow))
            item.CanSendNow = false;
    }

    [RelayCommand]
    private Task QueueSteeredMessageAsync(UserTurnItemViewModel? item) =>
        WithdrawSteeredMessageAsync(item, RemoteProtocol.Actions.QueueSteeredMessage);

    [RelayCommand]
    private Task CancelSteeredMessageAsync(UserTurnItemViewModel? item) =>
        WithdrawSteeredMessageAsync(item, RemoteProtocol.Actions.RemoveSteeredMessage);

    /// <summary>
    /// Has the PC take the message out of the running reply and hand it over whole in one step, so it is never left
    /// where it could be sent, then puts it in the composer.
    /// </summary>
    [RelayCommand]
    private async Task EditSteeredMessageAsync(UserTurnItemViewModel? item)
    {
        if (item is not { CanEditSteer: true } || !IsShownSteer(item))
            return;

        var key = (ChatId, item.Id);
        if (_steerEdits.TryGetValue(key, out var edit) && !CanStillAnswer(edit))
        {
            // Too late to learn whether the PC took the message out: the phone's copy is what it can give back,
            // unless an answer is still on its way.
            if (!edit.IsAsking)
                HandOverSteerEdit(edit, edit.Text);
            return;
        }

        if (edit is null)
        {
            _steerEdits[key] = edit = new SteerEdit(CurrentSurface, item.Id, Guid.NewGuid().ToString("N"), _now(), item.Text);
            OnPropertyChanged(nameof(HasUnsentWork));
        }

        if (await AskForSteerEditAsync(edit))
            item.CanSendNow = item.CanWithdraw = item.CanEditSteer = false;
    }

    /// <summary>
    /// Asks the PC for a steer Edit, and puts the message in its chat's composer once the PC hands it over. Once a
    /// request may have reached the PC, only the PC's answer to it settles it, since the PC may have taken the message
    /// out already and only that answer carries it: tapping Edit again, or the PC's next status, asks again under the
    /// same id, which gets that answer, and the web app keeps the request across a reload. A refusal of a request
    /// asked again settles nothing, since a PC that restarted meanwhile has forgotten the first answer, so the phone's
    /// copy goes back instead.
    /// </summary>
    private async Task<bool> AskForSteerEditAsync(SteerEdit edit)
    {
        if (edit.IsAsking)
            return false;

        edit.IsAsking = true;
        var askedBefore = edit.MayHaveReachedPc;
        var activation = _surfaceActivationGeneration;
        var result = await SendSteerCommandAsync(
            edit.Surface, edit.MessageId, RemoteProtocol.Actions.EditSteeredMessage, edit.RequestId);
        edit.IsAsking = false;
        if (result is null)
            return false;

        edit.MayHaveReachedPc |= IsAmbiguousFailure(result);
        if (IsCurrentSurfaceActivation(edit.Surface, activation))
            ErrorText = result.Ok ? null : result.Error ?? Strings.Get("MessageEditFailed");
        if (result.Ok)
        {
            HandOverSteerEdit(edit, result.Text ?? edit.Text);
            return true;
        }

        // The PC's answers name the chat; a failure that never left the phone (a tunnel asking to sign in) doesn't.
        if (result.ChatId == edit.Surface.ChatId && askedBefore)
            HandOverSteerEdit(edit, edit.Text);
        else if (result.ChatId == edit.Surface.ChatId || !edit.MayHaveReachedPc)
            ForgetSteerEdit(edit);
        return false;
    }

    /// <summary>
    /// The PC answered again: a steer Edit whose answer may have been lost asks once more, while the PC still keeps
    /// that answer. Once it no longer does, the phone's copy goes back in the composer.
    /// </summary>
    private void RetrySteerEdits()
    {
        foreach (var edit in _steerEdits.Values.ToList())
        {
            if (edit.IsAsking)
                continue;
            if (CanStillAnswer(edit))
                _ = AskForSteerEditAsync(edit);
            else
                HandOverSteerEdit(edit, edit.Text);
        }
    }

    /// <summary>
    /// Puts a steer Edit's text in front of its chat's draft, where nothing sends it unless the user does: the message
    /// the PC handed over, or the phone's copy once the PC may have taken it out without saying so. A chat's draft is
    /// kept across a reload whether or not the chat is open, so that settles the Edit.
    /// </summary>
    private void HandOverSteerEdit(SteerEdit edit, string text)
    {
        if (text.Length > 0)
            ReturnQueuedMessageToComposer(edit.Surface, text);
        ForgetSteerEdit(edit);
    }

    private void ForgetSteerEdit(SteerEdit edit)
    {
        var key = (edit.Surface.ChatId, edit.MessageId);
        if (_steerEdits.TryGetValue(key, out var held) && ReferenceEquals(held, edit) && _steerEdits.Remove(key))
            OnPropertyChanged(nameof(HasUnsentWork));
    }

    /// <summary>A deleted chat takes its steer Edits with it: no draft is left to give their text to.</summary>
    internal void ForgetSteerEdits(Guid chatId)
    {
        foreach (var edit in _steerEdits.Values.Where(edit => edit.Surface.ChatId == chatId).ToList())
            ForgetSteerEdit(edit);
    }

    // The PC keeps a command's answer for ten minutes; asking later can't bring the message back.
    private bool CanStillAnswer(SteerEdit edit) => _now() - edit.AskedAt < PendingRetryReplayWindow;

    /// <summary>The steer Edits whose answer hasn't arrived, for the app to keep across a reload. Null when none.</summary>
    internal IReadOnlyList<Services.MobileResumeSteerEdit>? CaptureSteerEdits() => _steerEdits.Count == 0
        ? null
        : [.. _steerEdits.Values.Select(edit =>
            new Services.MobileResumeSteerEdit(edit.Surface.ChatId, edit.MessageId, edit.RequestId, edit.AskedAt, edit.Text))];

    /// <summary>
    /// Brings back the steer Edits a reload interrupted, with the phone's copy of each. Any of them may have reached
    /// the PC, so the PC's next status asks for their answers again, or gives back the copy once it is too late to.
    /// </summary>
    internal void RestoreSteerEdits(IReadOnlyList<Services.MobileResumeSteerEdit>? edits)
    {
        foreach (var saved in edits ?? [])
        {
            var edit = new SteerEdit(new ChatSurfaceIdentity(saved.ChatId, 0), saved.MessageId, saved.RequestId, saved.AskedAt,
                saved.Text ?? "")
            {
                MayHaveReachedPc = true
            };
            if (saved.ChatId != Guid.Empty && saved.MessageId.Length > 0 && saved.RequestId.Length > 0
                && (edit.Text.Length > 0 || CanStillAnswer(edit)))
                _steerEdits.TryAdd((saved.ChatId, saved.MessageId), edit);
        }

        OnPropertyChanged(nameof(HasUnsentWork));
    }

    /// <summary>
    /// A steer Edit, asked under one request id until the PC's answer arrives, with the phone's copy of the message
    /// for when that answer can no longer come.
    /// </summary>
    private sealed class SteerEdit(
        ChatSurfaceIdentity surface, string messageId, string requestId, DateTimeOffset askedAt, string text)
    {
        public ChatSurfaceIdentity Surface { get; } = surface;
        public string MessageId { get; } = messageId;
        public string RequestId { get; } = requestId;
        public DateTimeOffset AskedAt { get; } = askedAt;

        public string Text { get; } = text;

        /// <summary>An answer may have been lost, so the PC may have taken the message out already.</summary>
        public bool MayHaveReachedPc { get; set; }

        public bool IsAsking { get; set; }
    }

    private async Task<bool> WithdrawSteeredMessageAsync(UserTurnItemViewModel? item, string action)
    {
        if (item is not { CanWithdraw: true } || !await SendSteerActionAsync(item, action))
            return false;

        item.CanSendNow = item.CanWithdraw = item.CanEditSteer = false;
        return true;
    }

    /// <summary>Asks the PC to act on a message still on its way into the running reply. True once it has.</summary>
    private async Task<bool> SendSteerActionAsync(UserTurnItemViewModel item, string action)
    {
        if (!IsShownSteer(item))
            return false;

        var surface = CurrentSurface;
        var activation = _surfaceActivationGeneration;
        if (await SendSteerCommandAsync(surface, item.Id, action) is not { } result
            || !IsCurrentSurfaceActivation(surface, activation))
            return false;

        ErrorText = result.Ok ? null : result.Error ?? Strings.Get("SendMessageFailed");
        return result.Ok;
    }

    private bool IsShownSteer(UserTurnItemViewModel item) =>
        Guid.TryParse(item.Id, out _) && ChatId != Guid.Empty && Turns.Any(turn => turn.Items.Contains(item));

    /// <summary>
    /// Sends one action on a message still on its way into the running reply and returns the PC's answer, or null
    /// once the phone is connected to another PC.
    /// </summary>
    private async Task<RemoteCommandResult?> SendSteerCommandAsync(
        ChatSurfaceIdentity surface, string messageId, string action, string? requestId = null)
    {
        var host = Volatile.Read(ref _hostGeneration);
        RemoteCommandResult result;
        try
        {
            result = await _sink.SendCommandAsync(new RemoteCommand(action)
            {
                RequestId = requestId ?? Guid.NewGuid().ToString("N")
            }.With("chatId", surface.ChatId.ToString()).With("messageId", messageId));
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Mobile] {action} failed: {ex}");
            result = new RemoteCommandResult { Error = Strings.Get("SendMessageFailed"), IsOutcomeUnknown = true };
        }

        return IsCurrentHost(host) ? result : null;
    }

    [RelayCommand]
    private void UseSuggestion(string? suggestion)
    {
        if (!string.IsNullOrWhiteSpace(suggestion))
            PromptText = suggestion!;
    }

    /// <summary>Holding a suggestion: its words go in the composer to finish before sending.</summary>
    [RelayCommand]
    private void SelectFollowUp(string? suggestion)
    {
        if (ShowFollowUpSuggestions && suggestion is not null && Suggestions.Contains(suggestion))
            PromptText = suggestion;
    }

    /// <summary>
    /// Tapping a suggestion sends it as it reads, as the desktop's chip does. In a desktop's window it stays beside what is
    /// being written, which waits for its own turn: the words, those still being heard, and all that goes with them.
    /// </summary>
    [RelayCommand]
    private async Task SendFollowUpAsync(string? suggestion)
    {
        if (!IsOffered() || ShowsLikePc && IsDictating && (!await FinishVoiceBeforeSendAsync() || !IsOffered()))
            return;

        var written = PromptText.Length > 0 ? CaptureCurrentDraft() : null;
        var strategy = GetSelectedRunOptionIds();
        if (written is not null)
        {
            ApplyDraft(written with { Attachments = [], ChatReferences = [], Quotes = MessageQuotes.None }, restoreSelections: false);
            SyncRunOptions([]);
        }
        PromptText = suggestion!;
        var sending = SendCommand.CanExecute(null) ? SendCommand.ExecuteAsync(null) : Task.CompletedTask;
        if (written is not null)
        {
            ApplyDraft(CaptureCurrentDraft() with
            {
                PromptText = written.PromptText, Attachments = written.Attachments, ChatReferences = written.ChatReferences, Quotes = written.Quotes
            }, restoreSelections: false);
            SyncRunOptions(strategy);
        }
        await sending;

        bool IsOffered() =>
            (ShowsLikePc ? HasFollowUps : ShowFollowUpSuggestions) && suggestion is not null && Suggestions.Contains(suggestion);
    }

    [RelayCommand]
    private Task RemoveAgent()
    {
        SetComposerAgent(null, null, null);
        return Task.CompletedTask;
    }

    [RelayCommand]
    private Task RemoveProject()
    {
        SetComposerProject(null, null);
        return Task.CompletedTask;
    }

    private void SetComposerAgent(string? value, string? name, string? glyph)
    {
        _restoringDraftState = true;
        try
        {
            AgentValue = value;
            AgentName = name;
            AgentGlyph = string.IsNullOrWhiteSpace(glyph) ? "◉" : glyph;
        }
        finally
        {
            _restoringDraftState = false;
        }

        if (value is not null)
            PushIdentityConfiguration("agentId", value, "agent");
        else
            PushIdentityConfiguration("agent", name ?? "", "agentId");
    }

    private void SetComposerProject(string? value, string? name)
    {
        if (!CanChangeProjectSelection)
            return;

        var changed = ProjectValue != value || ProjectName != name;
        _restoringDraftState = true;
        try
        {
            ProjectValue = value;
            ProjectName = name;
        }
        finally
        {
            _restoringDraftState = false;
        }

        if (changed)
            ResetWorktreeChoiceForProjectChange();
        RefreshWorktreeChoice();
        if (value is not null)
            PushIdentityConfiguration("projectId", value, "project");
        else
            PushIdentityConfiguration("project", name ?? "", "projectId");
    }

    [RelayCommand]
    private Task RemoveSkill(object? chip)
    {
        if (ChipName(chip) is not { Length: > 0 } name)
            return Task.CompletedTask;

        RemoveChipByName(SkillChips, name);
        return ConfigureAsync("removeSkills", name);
    }

    [RelayCommand]
    private Task RemoveMcp(object? chip)
    {
        if (ChipName(chip) is not { Length: > 0 } name)
            return Task.CompletedTask;

        RemoveChipByName(McpChips, name);
        return ConfigureAsync("removeMcps", name);
    }

    private static void RemoveChipByName(
        ObservableCollection<StrataComposerChip> chips,
        string name)
    {
        for (var i = chips.Count - 1; i >= 0; i--)
        {
            if (string.Equals(chips[i].Name, name, StringComparison.OrdinalIgnoreCase))
                chips.RemoveAt(i);
        }
    }

    private static string? ChipName(object? chip) => chip switch
    {
        StrataComposerChip typed => typed.Name,
        string text => text,
        _ => null
    };

    private Task ConfigureAsync(string key, string value)
    {
        Interlocked.Increment(ref _statusVersion);
        _pendingConfiguration.AddValue(key, value);
        OnPropertyChanged(nameof(HasUnsentWork));
        return ChatId == Guid.Empty
            ? Task.CompletedTask
            : FlushPendingConfigurationAsync();
    }

    public Task AnswerQuestionAsync(string questionId, string answer) =>
        !CanAnswerRequests
            ? Task.CompletedTask
            : _sink.SendCommandAsync(
                new RemoteCommand(RemoteProtocol.Actions.AnswerQuestion)
                    .With("chatId", ChatId.ToString())
                    .With("questionId", questionId)
                    .With("answer", answer));

    private readonly record struct ChatSurfaceIdentity(Guid ChatId, long BlankGeneration)
    {
        public bool IsBlank => ChatId == Guid.Empty;
    }

    private readonly record struct PhotoDestination(long HostGeneration, ChatSurfaceIdentity Surface);

    private sealed record DraftState(
        string PromptText,
        PendingAttachment[] Attachments,
        string? ErrorText,
        PendingChatConfiguration Configuration,
        PendingRetry? PendingRetry,
        RemoteChatReference[] ChatReferences,
        MessageQuotes Quotes)
    {
        public static DraftState Empty =>
            new("", [], null, new PendingChatConfiguration(), null, [], MessageQuotes.None);

        public bool HasUnsentWork => PromptText.Length > 0 || HasWorkOutsideWebResume;

        public bool HasWorkOutsideWebResume =>
            Attachments.Length > 0 ||
            !Quotes.IsEmpty ||
            !Configuration.IsEmpty ||
            PendingRetry is { PayloadEdited: false };

        public bool IsEmpty =>
            PromptText.Length == 0 &&
            Attachments.Length == 0 &&
            Quotes.IsEmpty &&
            string.IsNullOrWhiteSpace(ErrorText) &&
            Configuration.IsEmpty &&
            PendingRetry is null;

        public DraftState Copy() =>
            this with
            {
                Attachments = [.. Attachments],
                Configuration = Configuration.Clone(),
                PendingRetry = PendingRetry?.Copy()
            };
    }

    private static IReadOnlyList<string> GetDraftRunOptions(PendingChatConfiguration configuration, PendingRetry? retry = null) =>
        configuration.TryGetScalar("runOptions", out var raw)
            ? RemoteProtocol.RunOptions.Parse(raw)
            : retry is { RestoresRunOptions: true } ? retry.Payload.RunOptions : [];

    private sealed record SendPayload(
        string PromptText,
        PendingAttachment[] Attachments,
        string[] RunOptions,
        int BeforeMessageIndex,
        RemoteChatReference[] ChatReferences,
        MessageQuotes Quotes,
        bool WasAwaitingInput)
    {
        public bool Matches(
            string promptText,
            IReadOnlyList<PendingAttachment> attachments,
            IReadOnlyList<string> runOptions,
            IReadOnlyList<RemoteChatReference> chatReferences,
            MessageQuotes quotes) =>
            string.Equals(PromptText, promptText, StringComparison.Ordinal) &&
            Attachments.SequenceEqual(attachments) &&
            RunOptions.SequenceEqual(runOptions, StringComparer.Ordinal) &&
            ChatReferences.SequenceEqual(chatReferences) &&
            Quotes.Matches(quotes);

        public SendPayload Copy() =>
            this with
            {
                Attachments = [.. Attachments],
                RunOptions = [.. RunOptions]
            };
    }

    private static string BuildSendPrompt(SendPayload payload)
        => RemoteUserMessageContent.BuildPrompt(payload.PromptText,
            payload.Attachments.Select(file => new RemoteAttachment
            {
                Path = file.Path,
                FileName = file.FileName
            }));

    private enum SendMode { Send, Steer, Queue, StopAndSend }

    private sealed record PendingRetry(
        string RequestId,
        SendPayload Payload,
        PendingChatConfiguration Configuration,
        SendMode Mode,
        DateTimeOffset CreatedAtUtc,
        bool ReplayAllowed)
    {
        public bool PayloadEdited { get; init; }
        // A possibly accepted send can restore chips locally for retry, not stage them on the PC again.
        public bool RestoresRunOptions { get; init; }
        public string? ErrorText { get; init; }

        public PendingRetry Copy() =>
            this with
            {
                Payload = Payload.Copy(),
                Configuration = Configuration.Clone()
            };
    }

    internal readonly record struct PendingSendReconciliation(
        Guid ChatId, long BlankGeneration, string RequestId, int BeforeMessageIndex,
        long HostGeneration, string? ErrorText);

    private sealed class PendingChatConfiguration
    {
        private readonly Dictionary<string, string> _scalars = new(StringComparer.Ordinal);
        private readonly List<string> _addSkills = [];
        private readonly List<string> _addMcps = [];
        private readonly List<string> _removeSkills = [];
        private readonly List<string> _removeMcps = [];

        public IReadOnlyList<string> AddSkills => _addSkills;
        public IReadOnlyList<string> AddMcps => _addMcps;
        public IReadOnlyList<string> RemoveSkills => _removeSkills;
        public IReadOnlyList<string> RemoveMcps => _removeMcps;

        public bool IsEmpty =>
            _scalars.Count == 0 &&
            _addSkills.Count == 0 &&
            _addMcps.Count == 0 &&
            _removeSkills.Count == 0 &&
            _removeMcps.Count == 0;

        public void Clear()
        {
            _scalars.Clear();
            _addSkills.Clear();
            _addMcps.Clear();
            _removeSkills.Clear();
            _removeMcps.Clear();
        }

        public void SetScalar(string key, string value) => _scalars[key] = value;

        public bool TryGetScalar(string key, out string value) =>
            _scalars.TryGetValue(key, out value!);

        public void AddValue(string key, string value)
        {
            switch (key)
            {
                case "addSkills":
                    SetCollectionValue(_addSkills, _removeSkills, value);
                    break;
                case "addMcps":
                    SetCollectionValue(_addMcps, _removeMcps, value);
                    break;
                case "removeSkills":
                    SetCollectionValue(_removeSkills, _addSkills, value);
                    break;
                case "removeMcps":
                    SetCollectionValue(_removeMcps, _addMcps, value);
                    break;
                default:
                    SetScalar(key, value);
                    break;
            }
        }

        public PendingChatConfiguration Clone()
        {
            var clone = new PendingChatConfiguration();
            clone.CopyFrom(this);
            return clone;
        }

        public void CopyFrom(PendingChatConfiguration source)
        {
            if (ReferenceEquals(this, source))
                return;

            Clear();
            MergeFrom(
                source,
                overwriteScalars: true,
                overwriteCollectionValues: true);
        }

        public void MergeFrom(
            PendingChatConfiguration source,
            bool overwriteScalars,
            bool overwriteCollectionValues)
        {
            foreach (var (key, value) in source._scalars)
            {
                var alias = key switch
                {
                    "agent" => "agentId",
                    "agentId" => "agent",
                    "project" => "projectId",
                    "projectId" => "project",
                    _ => null
                };
                if (!overwriteScalars && (_scalars.ContainsKey(key) || alias is not null && _scalars.ContainsKey(alias)))
                    continue;

                if (alias is not null)
                    _scalars.Remove(alias);
                _scalars[key] = value;
            }

            MergeCollectionValues(
                _addSkills,
                _removeSkills,
                source._addSkills,
                source._removeSkills,
                overwriteCollectionValues);
            MergeCollectionValues(
                _addMcps,
                _removeMcps,
                source._addMcps,
                source._removeMcps,
                overwriteCollectionValues);
        }

        public void RemoveApplied(PendingChatConfiguration applied)
        {
            foreach (var (key, value) in applied._scalars)
                RemoveAppliedScalar(key, value);

            foreach (var skill in applied._addSkills)
                Remove(_addSkills, skill);
            foreach (var mcp in applied._addMcps)
                Remove(_addMcps, mcp);
            foreach (var skill in applied._removeSkills)
                Remove(_removeSkills, skill);
            foreach (var mcp in applied._removeMcps)
                Remove(_removeMcps, mcp);
        }

        public void RemoveAppliedScalar(string key, string value)
        {
            if (_scalars.TryGetValue(key, out var current) && string.Equals(current, value, StringComparison.Ordinal))
                _scalars.Remove(key);
        }

        public void RemoveScalar(string key) => _scalars.Remove(key);

        public void ApplyTo(RemoteCommand command, bool includeCreationAliases)
        {
            foreach (var (key, value) in _scalars)
                command.With(key, value);

            // The creating-send path historically called this value reasoningEffort while the
            // configure-chat path calls it quality. Carry both until every desktop speaks one name.
            if (!_scalars.ContainsKey("reasoningEffort") &&
                _scalars.TryGetValue("quality", out var quality))
            {
                command.With("reasoningEffort", quality);
            }

            if (includeCreationAliases &&
                !_scalars.ContainsKey("projectName") &&
                _scalars.TryGetValue("project", out var project))
            {
                command.With("projectName", project);
            }

            if (_addSkills.Count > 0)
                command.WithList("addSkills", _addSkills);
            if (_addMcps.Count > 0)
                command.WithList("addMcps", _addMcps);
            if (_removeSkills.Count > 0)
                command.WithList("removeSkills", _removeSkills);
            if (_removeMcps.Count > 0)
                command.WithList("removeMcps", _removeMcps);
        }

        private static void MergeCollectionValues(
            List<string> targetAdds,
            List<string> targetRemoves,
            IReadOnlyList<string> sourceAdds,
            IReadOnlyList<string> sourceRemoves,
            bool overwriteValues)
        {
            foreach (var value in sourceAdds)
            {
                if (overwriteValues || !ContainsEither(targetAdds, targetRemoves, value))
                    SetCollectionValue(targetAdds, targetRemoves, value);
            }

            foreach (var value in sourceRemoves)
            {
                if (overwriteValues || !ContainsEither(targetAdds, targetRemoves, value))
                    SetCollectionValue(targetRemoves, targetAdds, value);
            }
        }

        private static void SetCollectionValue(
            List<string> selected,
            List<string> cancelled,
            string value)
        {
            Remove(cancelled, value);
            AddUnique(selected, value);
        }

        private static bool ContainsEither(
            IReadOnlyList<string> first,
            IReadOnlyList<string> second,
            string value) =>
            first.Any(existing =>
                string.Equals(existing, value, StringComparison.OrdinalIgnoreCase)) ||
            second.Any(existing =>
                string.Equals(existing, value, StringComparison.OrdinalIgnoreCase));

        private static void AddUnique(List<string> values, string value)
        {
            if (!values.Any(existing =>
                    string.Equals(existing, value, StringComparison.OrdinalIgnoreCase)))
            {
                values.Add(value);
            }
        }

        private static void Remove(List<string> values, string value) =>
            values.RemoveAll(existing =>
                string.Equals(existing, value, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>Narrow seam so view models can issue commands without owning the transport.</summary>
public interface IRemoteCommandSink
{
    bool SupportsMessageEditing => false;

    bool SupportsInteractiveResponses => false;

    /// <summary>True when the PC lists the picker's rows and takes pins from the phone.</summary>
    bool SupportsModelPins => false;

    /// <summary>True when the PC supports per-message Strategy options (Autopilot, Parallel, Research).</summary>
    bool SupportsRunOptions => false;
    bool SupportsChatReferences => false;

    /// <summary>True when the PC takes a message's reply to an answer and its comments on parts of answers.</summary>
    bool SupportsRepliesAndComments => false;
    bool SupportsSideQuestions => false;

    Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command);

    /// <summary>Sends a file to the PC. Lumi reads by path, so attaching means uploading first.</summary>
    Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content);
}

public interface IRemoteLibraryDetailSink
{
    Task<RemoteLibraryItem?> GetLibraryItemAsync(string resource, string identifier);
}

public interface IRemoteCatalogRefreshSink
{
    Task RefreshCatalogsAsync();
}

public interface IRemoteActivityDetailSink
{
    /// <summary>The excerpts of an answer's sources. Only read when its list opens.</summary>
    Task<List<RemoteSource>?> GetSourcesAsync(Guid chatId, Guid messageId, CancellationToken cancellationToken) =>
        Task.FromResult<List<RemoteSource>?>(null);

    /// <summary>What a work card holds, or one of its steps whole. Null when it can't be read.</summary>
    Task<RemoteActivityDetails?> GetActivityDetailsAsync(Guid chatId, string cardId, string? stepId);

    /// <summary>What changed in a file. Null when it can't be read.</summary>
    Task<RemoteFileDiff?> GetFileDiffAsync(Guid chatId, FileDiffSource source, CancellationToken cancellationToken) =>
        Task.FromResult<RemoteFileDiff?>(null);

    /// <summary>The chat shows in a desktop's window, so it opens and offers what the PC's own does.</summary>
    bool ShowsLikePc => false;
}

public interface IRemoteMarkdownImageSink
{
    Task<string?> DownloadMarkdownImageAsync(
        Guid chatId,
        Guid messageId,
        int imageIndex,
        string fileName,
        CancellationToken cancellationToken);

    void ReleaseMarkdownImages(
        Guid chatId,
        Guid messageId,
        IReadOnlyList<RemoteInlineImage> images);
}

public interface IRemoteFileSuggestionSink
{
    Task<RemoteFileSuggestions?> GetFileSuggestionsAsync(
        Guid? chatId,
        Guid? projectId,
        string query,
        CancellationToken cancellationToken);
}

/// <summary>A file already on the PC, waiting to be referenced by the next message.</summary>
/// <param name="FileName">What to show the user.</param>
/// <param name="Path">Where it landed on the PC, which is what Lumi needs.</param>
public sealed record PendingAttachment(string FileName, string Path);

/// <summary>A one-tap conversation starter offered on the empty chat canvas.</summary>
/// <param name="IconKey">The desktop's line icon for the starter's kind, as transcript chips use.</param>
/// <param name="Glyph">Emoji shown ahead of the label instead, when the desktop sends one.</param>
/// <param name="Text">The prompt text placed into the composer when tapped.</param>
public sealed record ChatStarter(string IconKey, string Text, string? Prompt = null, string? Glyph = null)
{
    public string EffectivePrompt => Prompt ?? Text;
    public bool HasGlyph => !string.IsNullOrWhiteSpace(Glyph);
}

public sealed class ModelProviderGroup(string label)
{
    public string Label { get; } = label;
    public ObservableCollection<ModelPickerOption> Options { get; } = [];
}

/// <summary>
/// One model in the model sheet, carrying what the desktop picker's row shows: its name, the account
/// a pinned row qualifies it with, a short status, its cost and context size, and its pin.
/// </summary>
/// <param name="Name">The model id: the value chosen, and what the PC pins.</param>
/// <param name="Label">The row's name.</param>
/// <param name="Provider">The group it is listed under; null groups it by its id, as the desktop does.</param>
/// <param name="Account">The connected account it runs on; null for a Copilot model.</param>
public sealed record ModelPickerOption(
    string Name,
    string Label,
    bool IsSelected,
    bool IsPinned,
    bool CanPin,
    string? Provider = null,
    string? Account = null,
    string? Status = null,
    string? Cost = null,
    string? ContextSize = null,
    IReadOnlyList<string>? Aliases = null,
    bool IsFusion = false) : IStrataModelOption, IModelRow
{
    public IReadOnlyList<string> SelectionAliases => Aliases ?? [];
    public int SortPriority => IsFusion ? 1 : 0;
    string IStrataModelOption.ModelId => Name;

    string IStrataModelOption.DisplayName => Label;

    string? IStrataModelOption.ProviderName => Provider;

    /// <summary>The account after a pinned row's name: the Pinned group has no account heading.</summary>
    public string? PinnedAccount => IsPinned && !string.IsNullOrWhiteSpace(Account) ? "  " + Account : null;

    public bool HasStatus => !string.IsNullOrWhiteSpace(Status);

    public bool HasCost => !string.IsNullOrWhiteSpace(Cost);

    public bool HasContextSize => !string.IsNullOrWhiteSpace(ContextSize);

    /// <summary>
    /// The row's name for a screen reader. It names the account as well, which the sheet shows in a
    /// section heading or, once pinned, beside the name, so two models of the same name read apart.
    /// </summary>
    public string AccessibleName => string.IsNullOrWhiteSpace(Account) ? Label : $"{Label}, {Account}";

    public string PinActionName => Strings.Get(IsPinned ? "UnpinNamed" : "PinNamed", AccessibleName);

    string IModelRow.DisplayName => Label;
    string? IModelRow.PinnedProviderSuffix => PinnedAccount;
    string? IModelRow.CostBadge => Cost;
    bool IModelRow.HasCostBadge => HasCost;
    string? IModelRow.ContextShort => ContextSize;
    string? IModelRow.DetailsToolTip => string.Join(" · ", new[]
        {
            IsPinned ? Provider : null,
            Status,
            HasContextSize ? Strings.Get("ModelPicker_ContextBadge", ContextSize!) : null
        }.Where(static fact => !string.IsNullOrWhiteSpace(fact))) is { Length: > 0 } details ? details : null;
}

/// <summary>One row in a picker sheet, carrying whether it is the current selection.</summary>
/// <param name="Name">The value, shown as the row's label.</param>
/// <param name="IsSelected">Whether this is the active choice, so the row can show a tick.</param>
public sealed record PickerOption(string Name, bool IsSelected, string? DisplayName = null)
{
    public string Label => string.IsNullOrWhiteSpace(DisplayName) ? Name : DisplayName;
}
