using System.Collections;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows.Input;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Remote.Protocol;
using Lumi.UI;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>
/// Base for one renderable row. Concrete subclasses exist per kind so the transcript can use plain
/// <c>DataTemplate DataType=</c> matching instead of a hand-rolled template selector.
/// </summary>
public abstract partial class TranscriptItemViewModel : ObservableObject, IDisposable
{
    private long? _entranceRequestedAt;

    protected TranscriptItemViewModel(RemoteTranscriptItem item) : this(item.Id, item.Kind)
    {
    }

    private protected TranscriptItemViewModel(string id, string kind)
    {
        Id = id;
        Kind = kind;
    }

    public string Id { get; private set; }

    internal void AdoptServerIdentity(string id)
    {
        Id = id;
        OnPropertyChanged(nameof(Id));
    }

    public string Kind { get; }

    /// <summary>Opens the actions a long press on the message offers. Null for a row without any.</summary>
    public ICommand? OpenActionsCommand { get; internal init; }

    internal void RequestEntranceAnimation() => _entranceRequestedAt = Stopwatch.GetTimestamp();

    internal bool HasPendingEntranceAnimation => _entranceRequestedAt is not null;

    internal bool TryConsumeEntranceAnimation()
    {
        var requestedAt = _entranceRequestedAt;
        _entranceRequestedAt = null;
        return requestedAt is { } timestamp
               && Stopwatch.GetElapsedTime(timestamp) <= TimeSpan.FromSeconds(2);
    }

    /// <summary>Applies a newer server projection of the same row in place, keeping the control alive.</summary>
    public virtual void Update(RemoteTranscriptItem item)
    {
    }

    public virtual void Dispose()
    {
    }
}

/// <summary>The user's message and what went with it, drawn by the shared template (Lumi.UI).</summary>
public sealed partial class UserTurnItemViewModel : TranscriptItemViewModel, IUserMessage, ISentState
{
    private readonly MessageSource _source;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Content), nameof(HasContent), nameof(IsEditEnabled))]
    private string _text = "";
    [ObservableProperty]
    private string _author = Strings.Get("You");
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TimestampText), nameof(TimestampToolTip))]
    private DateTimeOffset? _timestamp;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSteerBadge), nameof(SteerBadgeText), nameof(IsSteerInProgress),
        nameof(IsSteerDelivered), nameof(IsSteerFailed), nameof(ShowSteerDot))]
    private string? _steerState;
    [ObservableProperty] private bool _canSendNow;
    [ObservableProperty] private bool _canWithdraw;
    [ObservableProperty] private bool _canEditSteer;

    /// <summary>The composer holds it, to be changed and sent again.</summary>
    [ObservableProperty] private bool _isBeingEdited;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayReply), nameof(HasReply))]
    private ReplyQuoteViewModel? _reply;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayComments), nameof(HasComments))]
    private IReadOnlyList<SentCommentViewModel> _comments = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayAttachments), nameof(HasAttachments))]
    private IReadOnlyList<FileChipViewModel> _attachments = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayReferencedChats), nameof(HasReferencedChats))]
    private IReadOnlyList<ChatChipViewModel> _referencedChats = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplaySkills), nameof(HasSkills))]
    private IReadOnlyList<SkillChipViewModel> _skills = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayRunOptions), nameof(HasRunOptions))]
    private IReadOnlyList<RunOptionBadge> _runOptions = [];

    public UserTurnItemViewModel(RemoteTranscriptItem item, MessageSource? source = null) : base(item)
    {
        _source = source ?? MessageSource.None;
        OpenActionsCommand = MessageSource.CommandFor(_source.OpenActions, this);
        BeginEditCommand = MessageSource.CommandFor(_source.Edit, this);
        ResendCommand = MessageSource.CommandFor(_source.Resend, this);
        SendNowCommand = MessageSource.CommandFor(_source.SendNow, this);
        EditSteerCommand = MessageSource.CommandFor(_source.EditSteer, this);
        QueueSteerCommand = MessageSource.CommandFor(_source.QueueSteer, this);
        CancelSteerCommand = MessageSource.CommandFor(_source.CancelSteer, this);
        Update(item);
    }

    public string? ExternalSender => null;
    public string Content => Strings.LocalizeMobileTruncation(Text) ?? "";
    public bool HasContent => !string.IsNullOrWhiteSpace(Text);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSender), nameof(CollapsedTextHeight))]
    private MessageSenderViewModel? _sender;
    IMessageSender? IUserMessage.Sender => Sender;
    public bool HasSender => Sender is not null;

    /// <summary>Whether a long message shows whole rather than its beginning, kept while the PC updates the row.</summary>
    [ObservableProperty] private bool _isExpanded;

    /// <summary>How much of a long message shows until it is opened: less of another chat's than of the user's own.</summary>
    public double CollapsedTextHeight => _source.ShowsLikePc ? (HasSender ? 150 : 280) : (HasSender ? 168 : 312);

    public string TimestampText => TranscriptTime.Format(Timestamp);
    public string? TimestampToolTip => TranscriptTime.Describe(Timestamp);

    public IReplyQuote? DisplayReply => Reply;
    public bool HasReply => Reply is not null;
    public IEnumerable? DisplayComments => HasComments ? Comments : null;
    public bool HasComments => Comments.Count > 0;
    public IEnumerable? DisplayAttachments => HasAttachments ? Attachments : null;
    public bool HasAttachments => Attachments.Count > 0;
    public IEnumerable? DisplayReferencedChats => HasReferencedChats ? ReferencedChats : null;
    public bool HasReferencedChats => ReferencedChats.Count > 0;
    public IEnumerable? DisplaySkills => HasSkills ? Skills : null;
    public bool HasSkills => Skills.Count > 0;
    public IEnumerable? DisplayRunOptions => HasRunOptions ? RunOptions : null;
    public bool HasRunOptions => RunOptions.Count > 0;

    public bool IsEditEnabled => _source.CanEdit?.Invoke(this) == true;
    public ICommand? BeginEditCommand { get; }
    public ICommand? ResendCommand { get; }
    public ICommand? SendNowCommand { get; }
    public ICommand? EditSteerCommand { get; }
    public ICommand? QueueSteerCommand { get; }
    public ICommand? CancelSteerCommand { get; }
    public bool CanFork => false;

    /// <summary>What the chat allows with its messages changed.</summary>
    internal void RefreshActions() => OnPropertyChanged(nameof(IsEditEnabled));

    ISentState IUserMessage.Source => this;
    public bool HasSteerBadge => SteerState is "Queued" or "Steering" or "Steered" or "Failed";
    public bool IsSteerInProgress => SteerState is "Queued" or "Steering";
    public bool IsSteerDelivered => SteerState is "Steered";
    public bool IsSteerFailed => SteerState is "Failed";
    public bool ShowSteerDot => HasSteerBadge && !IsSteerDelivered;
    public string SteerBadgeText => SteerState switch
    {
        "Queued" => Strings.Get("Steer_Queued"),
        "Steering" => Strings.Get("Steer_Steering"),
        "Steered" => Strings.Get("Steer_Delivered"),
        "Failed" => Strings.Get("Steer_Failed"),
        _ => ""
    };
    public object? FileRewind => null;
    public bool HasFileRewind => false;

    public override void Update(RemoteTranscriptItem item)
    {
        var content = RemoteUserMessageContent.Parse(item.Text, item.Author);
        // Sent with comments alone, the text only lists them for phones that don't show them.
        Text = item.HasOnlyComments && item.Comments is { Count: > 0 } ? "" : content.Text;
        Author = string.IsNullOrWhiteSpace(item.Author) ? Strings.Get("You") : item.Author!;
        if (RemoteChatSender.TitleOf(Author) is not { } title)
            Sender = null;
        else if (Sender is null || Sender.ChatId != item.LinkedChatId || Sender.SentAs != title)
            Sender = new MessageSenderViewModel(item.LinkedChatId, title, _source.OpenChat);
        Timestamp = item.Timestamp;
        SteerState = item.SteerState;
        CanSendNow = item.CanSendNow;
        CanWithdraw = item.CanWithdraw;
        CanEditSteer = item.CanEditSteer;

        if (item.QuoteText is not { Length: > 0 } quote)
            Reply = null;
        else if (Reply?.ReplyPreview != quote)
            Reply = new ReplyQuoteViewModel(item.QuoteAuthor, quote,
                item.QuoteMessageId is { } quoted ? MessageSource.CommandFor(_source.ShowMessage, quoted) : null);

        // The PC sends a message again whenever its chat moves on; parts that didn't change keep their controls.
        Comments = Keep(Comments, item.Comments ?? [],
            comment => new SentCommentViewModel(comment, _source.ShowMessage),
            static part => (part.QuotePreview, part.Text));
        Attachments = Keep(Attachments,
            (item.Attachments ?? []).Concat(content.Attachments.Where(file =>
                item.Attachments?.Any(existing => existing.Path == file.Path) != true)),
            static file => new FileChipViewModel(file),
            static part => (part.File.Path, part.FileName, part.FileSize, part.File.MessageId, part.File.AttachmentIndex));
        ReferencedChats = Keep(ReferencedChats, item.ReferencedChats ?? [],
            chat => new ChatChipViewModel(chat.Id, chat.Title, _source.OpenChat), static part => (part.ChatId, part.Title));
        Skills = Keep(Skills, item.Skills ?? [],
            static skill => new SkillChipViewModel(skill.Name, skill.Description), static part => part.Name);
        RunOptions = Keep(RunOptions, RemoteProtocol.RunOptions.Normalize(item.RunOptions).Select(RunOptionBadge.FromId).OfType<RunOptionBadge>(),
            static option => option, static part => part.Id);
    }

    /// <summary>The parts it shows now, or new ones when they changed.</summary>
    internal static IReadOnlyList<TPart> Keep<TItem, TPart, TKey>(
        IReadOnlyList<TPart> shown, IEnumerable<TItem> items, Func<TItem, TPart> create, Func<TPart, TKey> key)
    {
        var parts = items.Select(create).ToList();
        return shown.Select(key).SequenceEqual(parts.Select(key)) ? shown : parts;
    }
}

/// <summary>A message's time as the desktop transcript writes it.</summary>
internal static class TranscriptTime
{
    public static string Format(DateTimeOffset? timestamp) =>
        timestamp?.ToLocalTime().ToString("HH:mm", CultureInfo.CurrentCulture) ?? "";

    /// <summary>All of it, for the pointer resting on the time.</summary>
    public static string? Describe(DateTimeOffset? timestamp) =>
        timestamp?.ToLocalTime() is { } local ? $"{local:F} ({local:zzz})" : null;
}

/// <summary>A job that woke the chat, over the turn it started: its card is the shared one (Lumi.UI).</summary>
public sealed partial class JobWakeItemViewModel : TranscriptItemViewModel, IJobWake
{
    private readonly MessageSource _source;
    private JobWakeWords _words = null!;
    private (string? Author, string? Text, string? Status, bool? IsChecking, int? Checks, DateTimeOffset? At)? _shown;

    [ObservableProperty] private bool _isExpanded;

    public JobWakeItemViewModel(RemoteTranscriptItem item, MessageSource? source = null) : base(item)
    {
        _source = source ?? MessageSource.None;
        Update(item);
    }

    public string JobName { get; private set; } = "";
    public string TimestampText { get; private set; } = "";
    public string Instructions { get; private set; } = "";
    public string DisplayOutput { get; private set; } = "";
    public bool IsStatusLine { get; private set; }

    public string ReasonText => _words.Reason;
    public string BodyText => _words.Body;
    public string DurationText => _words.Duration;
    public string RunText => _words.Run;
    public string SourceChatTitle => _words.SourceChatTitle;
    public bool IsScheduled => _words.Kind is JobWakeKind.Scheduled or JobWakeKind.RunManually;
    public bool IsScript => _words.Kind == JobWakeKind.Script;
    public bool IsChatEvent => _words.Kind == JobWakeKind.ChatEvent;
    public bool IsFailed => _words.IsFailed;

    public bool HasTimestamp => TimestampText.Length > 0;
    public bool HasBody => BodyText.Length > 0;
    public bool HasDuration => DurationText.Length > 0;
    public bool HasRunText => RunText.Length > 0;
    public bool HasInstructions => Instructions.Length > 0;
    public bool HasOutput => DisplayOutput.Length > 0;
    public bool HasActions => CanOpenSourceChat || CanOpenJob;
    public bool CanOpenSourceChat => _words.SourceChatId is not null && _source.OpenChat is not null;
    public bool CanOpenJob => _source.OpenJob is not null;
    ICommand IJobWake.ToggleExpandedCommand => ToggleExpandedCommand;
    ICommand? IJobWake.OpenSourceChatCommand => OpenSourceChatCommand;
    ICommand? IJobWake.OpenJobCommand => OpenJobCommand;

    public override void Update(RemoteTranscriptItem item)
    {
        // The PC sends it again whenever its turn goes on, and it seldom changed.
        var shown = (item.Author, item.Text, item.JobRunStatus, item.JobRunChecking, item.JobRunCount, item.Timestamp);
        if (_shown == shown)
            return;

        _shown = shown;
        var details = RemoteJobWake.Parse(item.Author, item.Text ?? "",
            Strings.Get("Jobs_WakeFallbackName"), Strings.Get("Jobs_WakeFallbackSignal"));
        IsStatusLine = item.JobRunStatus is not null;
        _words = new JobWakeWords(
            new JobWakeSignal(item.Text ?? "", details.WakeSignal, details.ExitCode,
                details.StartedText, details.CompletedText, details.OutputText),
            IsStatusLine
                ? new JobWakeStatus(item.JobRunStatus, item.JobRunChecking == true, item.Timestamp ?? default, item.JobRunCount ?? 1)
                : null);
        JobName = details.JobName;
        Instructions = Strings.LocalizeMobileTruncation(details.Instructions) ?? "";
        DisplayOutput = Strings.LocalizeMobileTruncation(_words.Output) ?? "";
        // A status row says when it checked.
        TimestampText = IsStatusLine ? "" : TranscriptTime.Format(item.Timestamp);
        OnPropertyChanged(string.Empty);
    }

    [RelayCommand]
    private void ToggleExpanded() => IsExpanded = !IsExpanded;

    [RelayCommand]
    private void OpenSourceChat()
    {
        if (_words.SourceChatId is { } chatId)
            _source.OpenChat?.Invoke(chatId, SourceChatTitle);
    }

    [RelayCommand]
    private void OpenJob() => _source.OpenJob?.Invoke(JobName);
}

public sealed partial class AssistantItemViewModel : TranscriptItemViewModel
{
    private readonly Dictionary<string, string> _pendingInteractionStates = [];
    [ObservableProperty] private IReadOnlyDictionary<string, string>? _interactionStates;
    [ObservableProperty] private string _interactionLanguage = Strings.Language;

    internal void StageInteractionState(string blockId, string json)
    {
        _pendingInteractionStates[blockId] = json;
        var values = InteractionStates is null ? new Dictionary<string, string>()
            : new Dictionary<string, string>(InteractionStates);
        values[blockId] = json;
        InteractionStates = values;
    }

    internal void ConfirmInteractionState(string blockId, string json)
    {
        if (_pendingInteractionStates.GetValueOrDefault(blockId) == json)
            _pendingInteractionStates.Remove(blockId);
    }

    private readonly MessageSource _source;
    private readonly Func<
        string,
        string,
        IReadOnlyList<RemoteInlineImage>,
        CancellationToken,
        Task<string>>? _resolveInlineImages;
    private readonly Action<string, IReadOnlyList<RemoteInlineImage>>? _releaseInlineImages;
    private CancellationTokenSource? _imageResolutionCts;
    private IReadOnlyList<RemoteInlineImage>? _inlineImages;
    private IReadOnlyList<RemoteInlineImage>? _leasedInlineImages;
    private bool _inlineImagesOnDemand;
    private bool _nearViewport;
    private long _imageResolutionVersion;
    private readonly CancellationTokenSource _lifetime = new();

    /// <summary>Cancelled once the answer leaves the transcript, so work done only to show it stops.</summary>
    internal CancellationToken Lifetime => _lifetime.Token;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProgressUpdate), nameof(ShowsActions), nameof(CanComment))]
    private string _text = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsActions), nameof(CanComment))]
    private bool _isStreaming;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HeaderLabel))]
    private string? _model;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TimestampText), nameof(TimestampToolTip))]
    private DateTimeOffset? _timestamp;

    /// <summary>Who wrote the answer, as the transcript names them (Lumi, or an agent).</summary>
    public string? Author { get; private set; }

    /// <summary>The words of this answer the next message comments on, marked over the text.</summary>
    [ObservableProperty] private IReadOnlyList<StrataTheme.Controls.StrataCommentHighlight>? _commentHighlights;

    /// <summary>The mark lit brighter: the comment the sheet is writing or changing.</summary>
    [ObservableProperty] private StrataTheme.Controls.StrataCommentHighlight? _activeCommentHighlight;

    internal void ShowComments(
        IReadOnlyList<StrataTheme.Controls.StrataCommentHighlight>? highlights,
        StrataTheme.Controls.StrataCommentHighlight? active)
    {
        // Marks are matched again only when what they mark changes.
        if (highlights is null ? CommentHighlights is not null
                : CommentHighlights is null || !highlights.SequenceEqual(CommentHighlights))
            CommentHighlights = highlights;
        ActiveCommentHighlight = active;
    }

    /// <summary>The settled reply that closes its turn.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProgressUpdate), nameof(ShowsActions))]
    private bool _isFinalAnswer;

    /// <summary>Whether the PC recorded it as written while working; null in history from before it did.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProgressUpdate), nameof(ShowsActions))]
    private bool? _isProgress;

    internal string SourceText { get; private set; } = "";

    /// <summary>The skills it used that no message before it showed.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSkills))]
    private IReadOnlyList<SkillChipViewModel> _skills = [];

    /// <summary>Files Lumi made in the turn this answer closes, shown with it as on the desktop.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFiles))]
    private IReadOnlyList<FileChipViewModel> _files = [];

    /// <summary>The pages it came from. Null when it names none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSources))]
    private AnswerSources? _sources;

    public bool HasSkills => Skills.Count > 0;
    public bool HasFiles => Files.Count > 0;
    public bool HasSources => Sources is not null;

    /// <summary>
    /// A word written while working rather than an answer, which carries no actions. In older history that is
    /// everything but the reply closing its turn.
    /// </summary>
    public bool IsProgressUpdate => (IsProgress ?? !IsFinalAnswer) || string.IsNullOrWhiteSpace(Text);

    internal bool ShowsActions => !IsProgressUpdate && !IsStreaming;

    /// <summary>One still arriving keeps changing under the selection.</summary>
    public bool CanComment => !IsStreaming && !string.IsNullOrWhiteSpace(Text);

    /// <summary>Which model answered, beside the answer's actions.</summary>
    public string HeaderLabel => _source.DisplayModel?.Invoke(Model) ?? Model ?? "";
    public string TimestampText => TranscriptTime.Format(Timestamp);
    public string? TimestampToolTip => TranscriptTime.Describe(Timestamp);

    public bool CanShare => Services.MobilePlatformServices.TextShare.IsAvailable;
    public string SelectionText => RemoteMarkdownImages.ToSelectionText(Strings.LocalizeMobileTruncation(Text)!);

    public AssistantItemViewModel(
        RemoteTranscriptItem item,
        MessageSource? source = null,
        Func<
            string,
            string,
            IReadOnlyList<RemoteInlineImage>,
            CancellationToken,
            Task<string>>? resolveInlineImages = null,
        Action<string, IReadOnlyList<RemoteInlineImage>>? releaseInlineImages = null)
        : base(item)
    {
        _source = source ?? MessageSource.None;
        _resolveInlineImages = resolveInlineImages;
        _releaseInlineImages = releaseInlineImages;
        Update(item);
    }

    public override void Update(RemoteTranscriptItem item)
    {
        var sourceText = item.Text ?? "";
        // A transcript captured before deltas this phone already applied must not shorten a
        // still-streaming answer: what the phone shows is a strict extension of it.
        if (IsStreaming
            && item.IsStreaming
            && SourceText.Length > sourceText.Length
            && SourceText.StartsWith(sourceText, StringComparison.Ordinal))
        {
            sourceText = SourceText;
        }

        var images = !item.IsStreaming && item.InlineImages is { Count: > 0 }
            ? item.InlineImages
            : null;
        var retainImages = string.Equals(SourceText, sourceText, StringComparison.Ordinal)
                           && IsStreaming == item.IsStreaming
                           && HaveSameInlineImages(_inlineImages, images);
        if (!retainImages)
        {
            CancelImageResolution();
            ReleaseInlineImages();
            SourceText = sourceText;
            Text = sourceText;
            _inlineImages = images?.Select(image => new RemoteInlineImage
            {
                Index = image.Index,
                FileName = image.FileName
            }).ToArray();
        }
        IsStreaming = item.IsStreaming;
        IsProgress = item.IsProgress;
        Model = item.Model;
        Author = item.Author;
        Timestamp = item.Timestamp;
        // The chat may learn its models' names after the answer arrived.
        OnPropertyChanged(nameof(HeaderLabel));
        Skills = UserTurnItemViewModel.Keep(Skills, item.Skills ?? [],
            static skill => new SkillChipViewModel(skill.Name, skill.Description), static part => part.Name);
        ShowSources(item);
        InteractionLanguage = item.InteractionLanguage ?? Strings.Language;
        var states = item.InteractionStates is null ? new Dictionary<string, string>()
            : new Dictionary<string, string>(item.InteractionStates);
        foreach (var pending in _pendingInteractionStates.ToArray())
        {
            if (states.GetValueOrDefault(pending.Key) == pending.Value)
                _pendingInteractionStates.Remove(pending.Key);
            else
                states[pending.Key] = pending.Value;
        }
        InteractionStates = states;

        _inlineImagesOnDemand = item.InlineImagesOnDemand;
        StartInlineImagesIfNeeded();
    }

    private string? _sourceDetailsVersion;
    private bool _requestedExcerpts;

    private void ShowSources(RemoteTranscriptItem item)
    {
        // The version covers the whole list, including the excerpts a scoped transcript leaves on the PC.
        if (item.SourceDetailsVersion is not null && item.SourceDetailsVersion == _sourceDetailsVersion)
            return;

        var shown = Sources?.Sources ?? [];
        var pages = UserTurnItemViewModel.Keep(shown, item.Sources ?? [],
            source => (IAnswerSource)new AnswerSourceViewModel(source, _source.OpenPage), static page => (page.Url, page.Title, page.Snippet));
        if (ReferenceEquals(pages, shown) && item.SourceDetailsVersion == _sourceDetailsVersion)
            return;

        _sourceDetailsVersion = item.SourceDetailsVersion;
        _requestedExcerpts = false;
        var wasOpen = Sources?.IsExpanded == true;
        Sources = pages.Count == 0 ? null : new AnswerSources(pages) { Opened = () => _ = ReadExcerptsAsync() };
        if (wasOpen && Sources is not null)
            Sources.IsExpanded = true;
    }

    private async Task ReadExcerptsAsync()
    {
        if (_requestedExcerpts || _sourceDetailsVersion is null || Sources is not { IsExpanded: true } list
            || _source.ReadSourcesAsync is not { } read || !Guid.TryParse(Id, out var messageId) || Lifetime.IsCancellationRequested)
            return;

        _requestedExcerpts = true;
        try
        {
            var details = await read(messageId, Lifetime);
            if (Lifetime.IsCancellationRequested || !ReferenceEquals(list, Sources))
                return;
            if (details is not null)
            {
                // An older PC may have shortened even the links to fit the transcript. The separate
                // read has its own budget, so take the complete pages, not just their excerpts.
                Sources = details.Count == 0 ? null : new AnswerSources(
                    [.. details.Select(source => new AnswerSourceViewModel(source, _source.OpenPage))])
                {
                    IsExpanded = list.IsExpanded
                };
                return;
            }
        }
        catch (OperationCanceledException)
        {
            // A connection change can interrupt a read. Opening the list again can retry it.
        }
        if (ReferenceEquals(list, Sources))
            _requestedExcerpts = false;
    }

    internal void ShowFiles(IEnumerable<FileChipViewModel> files) =>
        Files = UserTurnItemViewModel.Keep(Files, files, static file => file, static part => (part.File.MessageId, part.FileName, part.FileSize));

    internal void SetInlineImageDemand(bool nearViewport)
    {
        if (_nearViewport == nearViewport)
            return;

        _nearViewport = nearViewport;
        if (nearViewport)
            StartInlineImagesIfNeeded();
        else if (_inlineImagesOnDemand)
            CancelImageResolution();
    }

    internal void StartInlineImagesIfNeeded()
    {
        if ((!_inlineImagesOnDemand || _nearViewport)
            && _inlineImages is { Count: > 0 }
            && _resolveInlineImages is not null
            && _imageResolutionCts is null
            && (_leasedInlineImages?.Count ?? 0) < _inlineImages.Count)
        {
            var pendingImages = _inlineImages.Where(image =>
                _leasedInlineImages?.Any(leased => leased.Index == image.Index) != true).ToArray();
            var version = Interlocked.Increment(ref _imageResolutionVersion);
            var current = new CancellationTokenSource();
            _imageResolutionCts = current;
            _ = ResolveInlineImagesAsync(
                SourceText,
                Text,
                pendingImages,
                version,
                current);
        }
    }

    internal void ApplyStreamText(string sourceText)
    {
        CancelImageResolution();
        ReleaseInlineImages();
        _inlineImages = null;
        SourceText = sourceText;
        Text = sourceText;
        IsStreaming = true;
    }

    public override void Dispose()
    {
        CancelImageResolution();
        ReleaseInlineImages();
        _inlineImages = null;
        _lifetime.Cancel();
    }

    partial void OnTextChanged(string value) =>
        OnPropertyChanged(nameof(SelectionText));

    private void CancelImageResolution()
    {
        Interlocked.Increment(ref _imageResolutionVersion);
        var previous = Interlocked.Exchange(ref _imageResolutionCts, null);
        previous?.Cancel();
    }

    private static bool HaveSameInlineImages(
        IReadOnlyList<RemoteInlineImage>? current,
        IReadOnlyList<RemoteInlineImage>? incoming)
    {
        if (current is null || incoming is null)
            return current is null && incoming is null;
        if (current.Count != incoming.Count)
            return false;
        for (var index = 0; index < current.Count; index++)
        {
            if (current[index].Index != incoming[index].Index
                || !string.Equals(current[index].FileName, incoming[index].FileName, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private async Task ResolveInlineImagesAsync(
        string sourceText,
        string renderText,
        IReadOnlyList<RemoteInlineImage> images,
        long version,
        CancellationTokenSource cancellation)
    {
        var cancellationToken = cancellation.Token;
        var leaseTransferred = false;
        try
        {
            var resolved = await _resolveInlineImages!(
                Id,
                renderText,
                images,
                cancellationToken);
            if (cancellationToken.IsCancellationRequested)
                return;
            var previousTargets = RemoteMarkdownImages.Find(renderText)
                .ToDictionary(image => image.Index, image => image.Target);
            var resolvedTargets = RemoteMarkdownImages.Find(resolved)
                .ToDictionary(image => image.Index, image => image.Target);
            var resolvedImages = images.Where(image =>
                previousTargets.TryGetValue(image.Index, out var previousTarget)
                && resolvedTargets.TryGetValue(image.Index, out var resolvedTarget)
                && !string.Equals(previousTarget, resolvedTarget, StringComparison.Ordinal)).ToArray();
            if (resolvedImages.Length == 0)
            {
                Trace.TraceWarning($"[Mobile] No inline images could be resolved for message {Id}.");
                return;
            }

            void ApplyResolvedText()
            {
                if (version == Volatile.Read(ref _imageResolutionVersion)
                    && string.Equals(SourceText, sourceText, StringComparison.Ordinal))
                {
                    Text = resolved;
                    _leasedInlineImages = (_leasedInlineImages ?? []).Concat(resolvedImages).ToArray();
                    leaseTransferred = true;
                }
            }

            if (Dispatcher.UIThread.CheckAccess())
                ApplyResolvedText();
            else
                await Dispatcher.UIThread.InvokeAsync(ApplyResolvedText);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Mobile] Could not resolve inline markdown images: {ex}");
        }
        finally
        {
            if (!leaseTransferred)
                _releaseInlineImages?.Invoke(Id, images);
            Interlocked.CompareExchange(
                ref _imageResolutionCts,
                null,
                cancellation);
            cancellation.Dispose();
        }
    }

    private void ReleaseInlineImages()
    {
        if (_leasedInlineImages is not { } images)
            return;

        _leasedInlineImages = null;
        _releaseInlineImages?.Invoke(Id, images);
    }

}

public sealed partial class QuestionItemViewModel : TranscriptItemViewModel
{
    [ObservableProperty] private string _text = "";
    [ObservableProperty] private bool _allowFreeText = true;
    [ObservableProperty] private bool _allowMultiSelect;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsPending))] private bool _isAnswered;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsPending))] private bool _isExpired;
    [ObservableProperty] private string? _answer;
    [ObservableProperty] private bool _hasAnswerDraft;

    public bool IsPending => !IsAnswered && !IsExpired;
    public string QuestionId { get; private set; } = "";

    public ObservableCollection<string> Options { get; } = [];

    public QuestionItemViewModel(RemoteTranscriptItem item) : base(item) => Update(item);

    public override void Update(RemoteTranscriptItem item)
    {
        var question = item.Question;
        QuestionId = question?.QuestionId ?? item.Id;
        Text = question?.Text ?? item.Text ?? "";
        AllowFreeText = question?.AllowFreeText ?? true;
        AllowMultiSelect = question?.AllowMultiSelect ?? false;
        IsAnswered = question?.IsAnswered ?? false;
        IsExpired = item.Status == "Expired";

        // Desktop sends the saved tool output; the card matches choices by their exact labels.
        const string prefix = "User answered: ";
        var answer = question?.Answer;
        Answer = answer?.StartsWith(prefix, StringComparison.Ordinal) == true ? answer[prefix.Length..] : answer;

        Options.Clear();
        foreach (var option in question?.Options ?? [])
            Options.Add(option);
    }
}

public sealed partial class ErrorItemViewModel : TranscriptItemViewModel, IErrorMessage
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Content))]
    private string _text = "";

    private bool _canRetry;
    private bool _retryPending;
    internal string? RetryRequestId { get; set; }

    [ObservableProperty] private bool _showRetryButton;

    public ErrorItemViewModel(RemoteTranscriptItem item, MessageSource? source = null) : base(item)
    {
        if (source?.Retry is { } retry)
            RetryCommand = new RelayCommand(() =>
            {
                if (!ShowRetryButton)
                    return;
                _retryPending = true;
                ShowRetryButton = false;
                retry(this);
            });
        Update(item);
    }

    public string Content => Strings.LocalizeMobileTruncation(Text) ?? "";
    public ICommand? RetryCommand { get; }

    public override void Update(RemoteTranscriptItem item)
    {
        Text = item.Text ?? "";
        _canRetry = item.CanRetry && RetryCommand is not null;
        ShowRetryButton = _canRetry && !_retryPending;
    }

    internal void FinishRetry(bool accepted)
    {
        _retryPending = false;
        // A fresher transcript may already have retired this error while its request was in flight.
        ShowRetryButton = !accepted && _canRetry;
    }
}

/// <summary>Files Lumi made, which follow its work until an answer takes them.</summary>
public sealed partial class FileItemViewModel : TranscriptItemViewModel
{
    [ObservableProperty] private IReadOnlyList<FileChipViewModel> _files = [];

    public FileItemViewModel(RemoteTranscriptItem item) : base(item) => Update(item);

    public override void Update(RemoteTranscriptItem item) =>
        Files = UserTurnItemViewModel.Keep(Files, item.Attachments ?? [],
            static file => new FileChipViewModel(file), static part => (part.File.MessageId, part.FileName, part.FileSize));
}

public static class TranscriptItemFactory
{
    public static TranscriptItemViewModel Create(
        RemoteTranscriptItem item,
        WorkSource? work = null,
        MessageSource? messages = null,
        Func<
            string,
            string,
            IReadOnlyList<RemoteInlineImage>,
            CancellationToken,
            Task<string>>? resolveInlineImages = null,
        Action<string, IReadOnlyList<RemoteInlineImage>>? releaseInlineImages = null,
        CompanionBubbleContext? companion = null) => companion is not null && CreateCompanion(item, companion, messages) is { } bubble
        ? bubble
        : item.Kind switch
    {
        RemoteProtocol.ItemKinds.User when RemoteJobWake.IsJobWake(item.Author, item.Text) =>
            new JobWakeItemViewModel(item, messages),
        RemoteProtocol.ItemKinds.User when item.InteractionReceipt is not null => new InteractionReceiptItemViewModel(item),
        RemoteProtocol.ItemKinds.User => new UserTurnItemViewModel(item, messages),
        RemoteProtocol.ItemKinds.Activity => WorkCardViewModel.Create(item, work),
        RemoteProtocol.ItemKinds.Question => new QuestionItemViewModel(item),
        RemoteProtocol.ItemKinds.Input => new InputRequestItemViewModel(item),
        RemoteProtocol.ItemKinds.Error => new ErrorItemViewModel(item, messages),
        RemoteProtocol.ItemKinds.File => new FileItemViewModel(item),

        // Unknown kinds degrade to plain assistant text rather than breaking the transcript.
        _ => new AssistantItemViewModel(item, messages, resolveInlineImages, releaseInlineImages)
    };

    /// <summary>
    /// My Lumi's rows: bubbles for what the user and Lumi say and the files Lumi shares, a card for a chat it
    /// started, and a quiet line for what woke it.
    /// </summary>
    private static TranscriptItemViewModel? CreateCompanion(
        RemoteTranscriptItem item,
        CompanionBubbleContext companion,
        MessageSource? messages) => item.Kind switch
    {
        RemoteProtocol.ItemKinds.User when RemoteJobWake.IsJobWake(item.Author, item.Text) =>
            new CompanionEventItemViewModel(item, messages),
        RemoteProtocol.ItemKinds.User when RemoteChatSender.TitleOf(item.Author) is { } sender =>
            new CompanionEventItemViewModel(item, sender, companion.OpenChat),
        RemoteProtocol.ItemKinds.User when item.InteractionReceipt is null => new CompanionBubbleItemViewModel(item, companion, messages),
        RemoteProtocol.ItemKinds.Assistant or RemoteProtocol.ItemKinds.File => new CompanionBubbleItemViewModel(item, companion, messages),
        RemoteProtocol.ItemKinds.Chat => new CompanionChatCardItemViewModel(item, companion),
        _ => null
    };

    private static bool IsCompanionRow(RemoteTranscriptItem item) =>
        item.Kind is RemoteProtocol.ItemKinds.Assistant or RemoteProtocol.ItemKinds.File or RemoteProtocol.ItemKinds.Chat
        || item.Kind == RemoteProtocol.ItemKinds.User && item.InteractionReceipt is null;

    /// <summary>True when an existing row can be updated in place instead of being replaced.</summary>
    public static bool CanReuse(TranscriptItemViewModel existing, RemoteTranscriptItem item, bool companion = false) =>
        companion && IsCompanionRow(item)
            ? existing.Id == item.Id && existing.Kind == item.Kind
              && (existing is CompanionEventItemViewModel)
                 == (RemoteJobWake.IsJobWake(item.Author, item.Text) || RemoteChatSender.TitleOf(item.Author) is not null)
              && existing is CompanionBubbleItemViewModel or CompanionEventItemViewModel or CompanionChatCardItemViewModel
            : CanReuseDefault(existing, item);

    private static bool CanReuseDefault(TranscriptItemViewModel existing, RemoteTranscriptItem item) =>
        existing.Id == item.Id && existing.Kind == item.Kind
        && (existing is InteractionReceiptItemViewModel) == (item.InteractionReceipt is not null)
        && (existing is JobWakeItemViewModel) == (item.Kind == RemoteProtocol.ItemKinds.User
            && RemoteJobWake.IsJobWake(item.Author, item.Text))
        && (existing as WorkCardViewModel)?.CanShow(item.Cards![0]) != false;
}

/// <summary>One user turn plus everything the assistant produced in response.</summary>
public sealed partial class TranscriptTurnViewModel : ObservableObject, IDisposable
{
    private readonly WorkReader? _readWork;
    private readonly WorkSource _work;
    private readonly MessageSource? _messages;
    private readonly Func<
        string,
        string,
        IReadOnlyList<RemoteInlineImage>,
        CancellationToken,
        Task<string>>? _resolveInlineImages;
    private readonly Action<string, IReadOnlyList<RemoteInlineImage>>? _releaseInlineImages;
    // What the phone itself folds: in a turn of a PC without cards, or of a long reply up to one of its rows.
    private TurnFold? _foldedHere;
    private string? _foldedThrough;
    private const int LatestRowsOnPhone = 24;
    private const int LatestRowsInWindow = 96;
    private FileChangesItemViewModel? _fileChanges;
    // Set for My Lumi, whose rows are bubbles.
    private readonly CompanionBubbleContext? _companion;
    // Cards the user holds open though they folded, and those whose end the PC was asked for.
    private IReadOnlyList<WorkCardViewModel> _held = [];
    private readonly HashSet<string> _ended = new(StringComparer.Ordinal);

    public TranscriptTurnViewModel(
        string id,
        WorkSource? work = null,
        MessageSource? messages = null,
        Func<
            string,
            string,
            IReadOnlyList<RemoteInlineImage>,
            CancellationToken,
            Task<string>>? resolveInlineImages = null,
        Action<string, IReadOnlyList<RemoteInlineImage>>? releaseInlineImages = null,
        CompanionBubbleContext? companion = null)
    {
        Id = id;
        _companion = companion;
        _readWork = work?.ReadAsync;
        _work = (work ?? new WorkSource(ReadWorkAsync)) with { ReadAsync = ReadWorkAsync, MergeRows = MergeFolded };
        _messages = messages;
        _resolveInlineImages = resolveInlineImages;
        _releaseInlineImages = releaseInlineImages;
        Items.CollectionChanged += (_, _) => RefreshDisplayItems();
    }

    public string Id { get; private set; }

    /// <summary>A turn of My Lumi, whose rows are bubbles.</summary>
    public bool IsCompanion => _companion is not null;

    /// <summary>An earlier message is being edited, and sending it replaces this turn.</summary>
    [ObservableProperty] private bool _isReplacedByEdit;

    internal void AdoptServerIdentity(string turnId, string userId)
    {
        Items[0].AdoptServerIdentity(userId);
        SetPageId(turnId);
    }

    internal void SetPageId(string turnId)
    {
        if (Id == turnId)
            return;
        Id = turnId;
        OnPropertyChanged(nameof(Id));
    }

    public ObservableCollection<TranscriptItemViewModel> Items { get; } = [];

    /// <summary>The answer that closes the turn is in.</summary>
    internal bool HasFinalAnswer => Items.OfType<AssistantItemViewModel>().Any(static answer => answer.IsFinalAnswer);

    /// <summary>The chat's plan, on the turn it follows.</summary>
    internal PlanCardViewModel? PlanCard
    {
        get;
        set
        {
            if (field == value)
                return;
            field = value;
            RefreshDisplayItems();
        }
    }

    private IReadOnlyList<ApprovalItemViewModel> _approvals = [];

    /// <summary>What waits for approval in this turn, or got its answer here.</summary>
    internal void ShowApprovals(IReadOnlyList<ApprovalItemViewModel> approvals)
    {
        if (_approvals.Count == 0 && approvals.Count == 0)
            return;
        _approvals = approvals;
        RefreshDisplayItems();
    }

    /// <summary>The turn's rows with those an opened fold shows.</summary>
    public IEnumerable<TranscriptItemViewModel> AllItems =>
        Items.Concat(Items.OfType<WorkSummaryItemViewModel>().SelectMany(static fold => fold.InnerItems));

    internal bool ContainsRow(string id) =>
        AllItems.Any(item => item.Id == id) || _foldedHere?.Rows.Exists(row => row.Id == id) == true;

    /// <summary>A message may be behind a fold made here, a fold made on the PC, or both.</summary>
    internal async Task<TranscriptItemViewModel?> RevealMessageAsync(string messageId, string rowId)
    {
        if (Items.FirstOrDefault(item => item.Id == messageId) is { } visible)
            return visible;
        if (_foldedHere is { } local && local.Rows.Exists(row => row.Id == rowId))
            await Items.OfType<WorkSummaryItemViewModel>().First(line => line.Id == local.Id).ExpandAsync();

        var fold = AllItems.OfType<WorkSummaryItemViewModel>()
            .FirstOrDefault(line => line.Id == rowId || line.InnerItems.Any(item => item.Id == messageId));
        if (fold is null)
            return null;
        await fold.ExpandAsync();
        return fold.InnerItems.FirstOrDefault(item => item.Id == messageId);
    }

    public ObservableCollection<TranscriptItemViewModel> DisplayItems { get; } = [];
    private bool _applying;

    /// <param name="isReadBack">The user has scrolled back from the end.</param>
    public void Apply(RemoteTranscriptTurn turn, bool isReadBack = false)
    {
        _applying = true;
        var rows = TurnRows.Of(turn);
        if (_companion is null)
            rows = rows.WithEarlierFolded(_work.OpensLikePc ? LatestRowsInWindow : LatestRowsOnPhone, ref _foldedThrough, isReadBack);
        _foldedHere = rows.Fold;
        var items = Merge(Items, rows.Rows);
        var gone = KeepOpen(Items, items, isAtWork: turn is { FinalAnswerId: null, IsSettled: not true });
        Synchronize(Items, items);
        foreach (var item in gone)
            item.Dispose();

        foreach (var answer in Items.OfType<AssistantItemViewModel>())
            answer.IsFinalAnswer = answer is { IsStreaming: false } && answer.Id == turn.FinalAnswerId;

        if (rows.FileChanges.Count == 0)
            _fileChanges = null;
        else
        {
            (_fileChanges ??= new FileChangesItemViewModel($"files-{items[0].Id}"))
                .Update(rows.FileChanges, rows.FileChangeCount, rows.FilesId, _work);
        }

        _applying = false;
        RefreshDisplayItems();
        _held = Items.ExceptBy(rows.Rows.Select(static row => row.Id), static item => item.Id).OfType<WorkCardViewModel>().ToList();
        AskHowHeldCardsEnded();
    }

    /// <summary>The PC answers again, so what couldn't be read before is asked for once more.</summary>
    internal void RetryFailedReads()
    {
        foreach (var card in Items.OfType<WorkCardViewModel>().ToList())
            card.RetryFailedRead();
        AskHowHeldCardsEnded();
    }

    private void AskHowHeldCardsEnded()
    {
        foreach (var card in _held)
            _ = ShowHowItEndedAsync(card);
    }

    /// <summary>
    /// Only finished work folds, often in the very update that ends it. A card that stays in view because the user has it
    /// open is no longer among the turn's rows then, so the PC is asked once how it ended. A finished step's chip says so.
    /// </summary>
    private async Task ShowHowItEndedAsync(WorkCardViewModel card)
    {
        if (card is StepCardViewModel { IsActive: false } || !_ended.Add(card.Id))
            return;

        RemoteTranscriptItem? row = null;
        try
        {
            row = (await ReadWorkAsync(card.Id, card.Id))?.Rows?.FirstOrDefault();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Mobile] Could not read how a work card ended: {ex}");
        }

        var place = Items.IndexOf(card);
        if (row is null || place < 0)
        {
            // The next change asks again, and so does the next time the PC answers.
            _ended.Remove(card.Id);
            return;
        }

        var shown = Merge([card], TurnRows.RowsOf(row).ToList())[0];
        if (ReferenceEquals(shown, card))
            return;
        Items[place] = shown;
        card.Dispose();
    }

    private Task<RemoteActivityDetails?> ReadWorkAsync(string cardId, string? stepId) =>
        cardId == _foldedHere?.Id ? Task.FromResult<RemoteActivityDetails?>(new RemoteActivityDetails { Rows = _foldedHere.Rows })
        : _readWork?.Invoke(cardId, stepId) ?? Task.FromResult<RemoteActivityDetails?>(null);

    /// <summary>The PC's rows as the phone shows them, keeping the ones it has. The caller lets go of the others.</summary>
    private List<TranscriptItemViewModel> Merge(IReadOnlyList<TranscriptItemViewModel> shown, IReadOnlyList<RemoteTranscriptItem> rows)
    {
        var known = new Dictionary<string, TranscriptItemViewModel>(StringComparer.Ordinal);
        foreach (var item in shown)
            known.TryAdd(item.Id, item);

        var items = new List<TranscriptItemViewModel>(rows.Count);
        foreach (var row in rows)
        {
            if (known.Remove(row.Id, out var item) && TranscriptItemFactory.CanReuse(item, row, _companion is not null))
            {
                item.Update(row);
                items.Add(item);
                continue;
            }

            var created = TranscriptItemFactory.Create(
                row,
                _work,
                _messages,
                _resolveInlineImages,
                _releaseInlineImages,
                _companion);
            // A step that ended or was joined by another is a new card, open if its last one was.
            if (created is WorkCardViewModel card && item is WorkCardViewModel { IsOpen: true } open)
                card.OpenInPlaceOf(open);
            items.Add(created);
        }

        return items;
    }

    /// <summary>What an opened line covers. A card that stayed in view when it folded, because it was open, moves in with it.</summary>
    private List<TranscriptItemViewModel> MergeFolded(IReadOnlyList<TranscriptItemViewModel> shown, IReadOnlyList<RemoteTranscriptItem> rows)
    {
        // While a turn is applied, KeepOpen sees to that.
        var stayed = _applying ? [] : Items.Where(item => rows.Any(row => row.Id == item.Id)).ToList();
        foreach (var item in stayed)
            Items.Remove(item);
        if (stayed.Count > 0)
            RefreshDisplayItems();
        return Merge([.. stayed, .. shown], rows);
    }

    /// <summary>
    /// As on the desktop, a card the user has open stays where it is while Lumi works, though the PC folded it, unless the
    /// line it folds behind is open too. The end of the turn folds it as well, and the line opens around it.
    /// </summary>
    /// <returns>The rows that are no longer shown.</returns>
    private List<TranscriptItemViewModel> KeepOpen(
        IReadOnlyList<TranscriptItemViewModel> shown, List<TranscriptItemViewModel> items, bool isAtWork)
    {
        var gone = new List<TranscriptItemViewModel>();
        var next = 0;
        WorkSummaryItemViewModel? fold = null;
        foreach (var item in shown)
        {
            var place = items.FindIndex(row => row.Id == item.Id);
            if (place >= 0)
            {
                if (!isAtWork && item is WorkSummaryItemViewModel)
                    MoveReceipts(item.Id, null);
                // A step that ended has a new card there.
                if (!ReferenceEquals(items[place], item))
                    gone.Add(item);
                next = place + 1;
                fold = null;
                continue;
            }

            var heldOpen = item is WorkCardViewModel { IsOpen: true };
            if (!heldOpen && (!isAtWork || _approvals.Count == 0))
            {
                gone.Add(item);
                continue;
            }

            // It folded behind the line before it, which grew, or behind the one that now stands in its place. A question can
            // stand between it and the phone's own line.
            if (_foldedHere?.Rows.Exists(row => row.Id == item.Id) == true)
                fold = items.OfType<WorkSummaryItemViewModel>().First(line => line.Id == _foldedHere.Id);
            fold ??= items.ElementAtOrDefault(next - 1) as WorkSummaryItemViewModel
                     ?? items.ElementAtOrDefault(next) as WorkSummaryItemViewModel;
            if (fold is null || !heldOpen)
            {
                gone.Add(item);
            }
            else if (item is WorkSummaryItemViewModel line)
            {
                fold.OpenAround(line.TakeRows());
                gone.Add(line);
            }
            else if (isAtWork && !fold.IsExpanded)
            {
                next = Math.Max(next, items.IndexOf(fold) + 1);
                items.Insert(next++, item);
                continue;
            }
            else
            {
                fold.OpenAround([item]);
            }

            // Receipts travel with status, not the fold's rows. Keep them beside the fold until the turn settles.
            if (isAtWork && fold is not null)
                MoveReceipts(item.Id, fold.Id);
        }

        return gone;

        void MoveReceipts(string from, string? to)
        {
            foreach (var approval in _approvals)
                if (!approval.IsPending && approval.Follows == from)
                    approval.Follows = to;
        }
    }

    private void RefreshDisplayItems()
    {
        if (_applying)
            return;

        // Files the turn made belong to the answer that closes it, as on the desktop; until there is
        // one they follow the work.
        var closing = Items.OfType<AssistantItemViewModel>().FirstOrDefault(static answer => answer.IsFinalAnswer);
        var files = Items.OfType<FileItemViewModel>().ToArray();
        foreach (var answer in Items.OfType<AssistantItemViewModel>())
            answer.ShowFiles(ReferenceEquals(answer, closing) ? files.SelectMany(static item => item.Files) : []);

        var desired = Items.Where(static item => item is not FileItemViewModel).ToList();
        // Keep deliverables below the reply while preserving canonical order for streaming and paging.
        if (closing is null)
            desired.AddRange(files);
        if (_fileChanges is not null)
            desired.Add(_fileChanges);
        foreach (var approval in _approvals)
        {
            // Until it is answered the work waits there, at the end of what it did.
            if (approval.IsPending)
            {
                approval.Follows = desired.LastOrDefault(Items.Contains)?.Id;
                desired.Add(approval);
                continue;
            }

            var place = desired.FindLastIndex(row => row.Id == approval.Follows) + 1;
            if (place == 0)
                continue;
            while (place < desired.Count && desired[place] is ApprovalItemViewModel)
                place++;
            desired.Insert(place, approval);
        }
        if (PlanCard is not null)
            desired.Add(PlanCard);
        Synchronize(DisplayItems, desired);
    }

    /// <summary>Makes a list the desired one and lets go of the rows that left it.</summary>
    internal static void Replace(ObservableCollection<TranscriptItemViewModel> target, IReadOnlyList<TranscriptItemViewModel> desired)
    {
        var gone = target.Except(desired).ToList();
        Synchronize(target, desired);
        foreach (var item in gone)
            item.Dispose();
    }

    /// <summary>Makes a list the desired one, moving what it has rather than building it again.</summary>
    internal static void Synchronize<T>(ObservableCollection<T> target, IReadOnlyList<T> desired) where T : class
    {
        for (var index = 0; index < desired.Count; index++)
        {
            if (index == target.Count)
            {
                target.Add(desired[index]);
                continue;
            }
            if (ReferenceEquals(target[index], desired[index]))
                continue;
            var existing = target.IndexOf(desired[index]);
            if (existing >= 0)
                target.Move(existing, index);
            else
                target.Insert(index, desired[index]);
        }
        while (target.Count > desired.Count)
            target.RemoveAt(target.Count - 1);
    }

    public void Dispose()
    {
        foreach (var item in Items)
            item.Dispose();
        Items.Clear();
        DisplayItems.Clear();
    }
}
