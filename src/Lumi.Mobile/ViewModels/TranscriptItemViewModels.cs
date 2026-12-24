using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Remote.Protocol;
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

    public IRelayCommand? OpenActionsCommand { get; internal set; }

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

public sealed record RunOptionBadge(string Id, string Label)
{
    public bool IsAutopilot => string.Equals(Id, RemoteProtocol.RunOptions.Autopilot, StringComparison.Ordinal);
    public bool IsParallel => string.Equals(Id, RemoteProtocol.RunOptions.Parallel, StringComparison.Ordinal);
    public bool IsResearch => string.Equals(Id, RemoteProtocol.RunOptions.Research, StringComparison.Ordinal);

    public static RunOptionBadge? FromId(string? raw) => RemoteProtocol.RunOptions.Canonicalize(raw) switch
    {
        RemoteProtocol.RunOptions.Autopilot => new(RemoteProtocol.RunOptions.Autopilot, Strings.Get("Autopilot")),
        RemoteProtocol.RunOptions.Parallel => new(RemoteProtocol.RunOptions.Parallel, Strings.Get("Parallel")),
        RemoteProtocol.RunOptions.Research => new(RemoteProtocol.RunOptions.Research, Strings.Get("Research")),
        _ => null
    };
}

public sealed partial class UserTurnItemViewModel : TranscriptItemViewModel
{
    [ObservableProperty] private string _text = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExternalSender))]
    private string _author = Strings.Get("You");
    [ObservableProperty] private DateTimeOffset? _timestamp;
    [ObservableProperty] private string? _steerState;
    [ObservableProperty] private bool _canSendNow;

    public ObservableCollection<RemoteAttachment> Attachments { get; } = [];
    public ObservableCollection<RunOptionBadge> RunOptions { get; } = [];

    /// <summary>The comments the message went with: each excerpt and what was written about it.</summary>
    public ObservableCollection<SentCommentViewModel> Comments { get; } = [];

    /// <summary>Who wrote the answer this message replies to, and its words, as the quote shows them.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasQuote))]
    private string? _quoteText;

    [ObservableProperty] private string? _quoteAuthor;

    public bool HasQuote => !string.IsNullOrEmpty(QuoteText);
    public bool HasComments => Comments.Count > 0;

    public bool HasAttachments => Attachments.Count > 0;
    public bool HasRunOptions => RunOptions.Count > 0;

    public string? ExternalSender => RemoteUserMessageContent.ExternalSenderLabel(Author);

    public string TimestampText => TranscriptTime.Format(Timestamp);

    public bool HasSteerStatus => SteerState is "Queued" or "Steering" or "Steered" or "Failed";

    public string SteerStatusText => SteerState switch
    {
        "Queued" => Strings.Get("Queued"),
        "Steering" => Strings.Get("Steering"),
        "Steered" => Strings.Get("Steered"),
        "Failed" => Strings.Get("SteerFailed"),
        _ => ""
    };

    public UserTurnItemViewModel(RemoteTranscriptItem item) : base(item) => Update(item);

    public override void Update(RemoteTranscriptItem item)
    {
        var content = RemoteUserMessageContent.Parse(item.Text, item.Author);
        // Sent with comments alone, the text only lists them for phones that don't show them.
        Text = item.HasOnlyComments && item.Comments is { Count: > 0 } ? "" : content.Text;
        Author = string.IsNullOrWhiteSpace(item.Author) ? Strings.Get("You") : item.Author!;
        Timestamp = item.Timestamp;
        SteerState = item.SteerState;
        CanSendNow = item.CanSendNow;
        QuoteAuthor = item.QuoteAuthor;
        QuoteText = item.QuoteText;

        Comments.Clear();
        foreach (var comment in item.Comments ?? [])
            Comments.Add(new SentCommentViewModel(comment));

        Attachments.Clear();
        foreach (var attachment in (item.Attachments ?? []).Concat(content.Attachments.Where(file =>
                     item.Attachments?.Any(existing => existing.Path == file.Path) != true)))
            Attachments.Add(attachment);

        RunOptions.Clear();
        foreach (var id in RemoteProtocol.RunOptions.Normalize(item.RunOptions))
        {
            if (RunOptionBadge.FromId(id) is { } badge)
                RunOptions.Add(badge);
        }

        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(HasRunOptions));
        OnPropertyChanged(nameof(HasComments));
    }

    partial void OnSteerStateChanged(string? value)
    {
        OnPropertyChanged(nameof(HasSteerStatus));
        OnPropertyChanged(nameof(SteerStatusText));
    }

    partial void OnTimestampChanged(DateTimeOffset? value) => OnPropertyChanged(nameof(TimestampText));
}

/// <summary>A comment a user message was sent with: its excerpt on one line and what the user wrote.</summary>
public sealed class SentCommentViewModel(RemoteMessageComment comment)
{
    public string Excerpt { get; } = QuotePreview.Build(comment.Quote, isSelection: true, QuotePreview.CommentLength);
    public string Text { get; } = comment.Text;
    public bool HasText => Text.Length > 0;
}

/// <summary>A message's time as the desktop transcript writes it.</summary>
internal static class TranscriptTime
{
    public static string Format(DateTimeOffset? timestamp) =>
        timestamp?.ToLocalTime().ToString("HH:mm", CultureInfo.CurrentCulture) ?? "";
}

public sealed partial class JobWakeItemViewModel : TranscriptItemViewModel
{
    private readonly Action<JobWakeItemViewModel>? _open;
    [ObservableProperty] private RemoteJobWake _details = RemoteJobWake.Parse(
        null, "", Strings.Get("BackgroundJob"), Strings.Get("WakeSignalReceived"));
    [ObservableProperty] private string _timestampText = "";
    [ObservableProperty] private string? _jobRunStatus;
    [ObservableProperty] private bool _isChecking;

    /// <summary>A job's status line: its latest quiet run, still checking or without news.</summary>
    public bool IsStatusLine => JobRunStatus is not null;
    public string Caption => Strings.Get(!IsStatusLine ? "JobWokeChat"
        : IsChecking ? "JobStatusLineChecking"
        : "JobStatusLineCaption");

    public string Summary => IsStatusLine
        ? JobRunStatus is { Length: > 0 } status ? status : IsChecking ? "" : Strings.Get("JobStatusLineNoStatus")
        : Details.WakeSignal.StartsWith('{') || Details.WakeSignal.StartsWith('[')
        ? Strings.Get("JobWakeSummary")
        : Details.WakeSignal;
    public bool HasInstructions => Details.Instructions.Length > 0;
    public bool HasOutput => Details.OutputText.Length > 0;
    public bool HasExitCode => Details.ExitCode.Length > 0;
    public bool HasStarted => Details.StartedText.Length > 0;
    public bool HasCompleted => Details.CompletedText.Length > 0;

    public JobWakeItemViewModel(RemoteTranscriptItem item, Action<JobWakeItemViewModel>? open = null)
        : base(item)
    {
        _open = open;
        Update(item);
    }

    public override void Update(RemoteTranscriptItem item)
    {
        Details = RemoteJobWake.Parse(item.Author, item.Text ?? "",
            Strings.Get("BackgroundJob"), Strings.Get("WakeSignalReceived"));
        TimestampText = item.Timestamp?.ToLocalTime().ToString("t") ?? "";
        JobRunStatus = item.JobRunStatus;
        IsChecking = item.JobRunChecking == true;
        OnPropertyChanged(nameof(IsStatusLine));
        OnPropertyChanged(nameof(Caption));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(HasInstructions));
        OnPropertyChanged(nameof(HasOutput));
        OnPropertyChanged(nameof(HasExitCode));
        OnPropertyChanged(nameof(HasStarted));
        OnPropertyChanged(nameof(HasCompleted));
    }

    [RelayCommand]
    private void Open() => _open?.Invoke(this);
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

    private readonly Action<AssistantItemViewModel>? _openSources;
    private readonly Func<string, string?>? _displayModel;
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
    private string? _sourceDetailsVersion;
    private bool _sourceDetailsLoaded;
    private bool _loadingSourceDetails;
    private long _imageResolutionVersion;
    private readonly CancellationTokenSource _lifetime = new();

    /// <summary>Cancelled once the answer leaves the transcript, so work done only to show it stops.</summary>
    internal CancellationToken Lifetime => _lifetime.Token;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAnswerActions))]
    private string _text = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAnswerActions))]
    private bool _isStreaming;
    [ObservableProperty] private string? _model;
    [ObservableProperty] private DateTimeOffset? _timestamp;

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

    /// <summary>The settled reply that closes its turn; only it carries Copy and Share.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAnswerActions))]
    private bool _isFinalAnswer;

    internal string SourceText { get; private set; } = "";

    public ObservableCollection<RemoteSource> Sources { get; } = [];

    /// <summary>Files Lumi made in the turn this answer closes, shown with it as on the desktop.</summary>
    public ObservableCollection<RemoteAttachment> Files { get; } = [];

    public bool HasFiles => Files.Count > 0;

    internal void ShowFiles(IReadOnlyList<RemoteAttachment> files)
    {
        if (Files.Count == files.Count
            && Files.Zip(files).All(static pair => pair.First.MessageId == pair.Second.MessageId
                                                   && pair.First.FileName == pair.Second.FileName))
            return;

        Files.Clear();
        foreach (var file in files)
            Files.Add(file);
        OnPropertyChanged(nameof(HasFiles));
    }

    public bool HasSources => Sources.Count > 0;
    public bool ShowAnswerActions => IsFinalAnswer && !IsStreaming && !string.IsNullOrWhiteSpace(Text);

    /// <summary>Which model answered and when, beside the answer's actions: "Claude Opus 5.5 · 16:41".</summary>
    public string FooterText
    {
        get
        {
            var model = string.IsNullOrWhiteSpace(Model) ? null : _displayModel?.Invoke(Model) ?? Model;
            var time = TranscriptTime.Format(Timestamp);
            return string.Join(" · ", new[] { model, time }.Where(static part => !string.IsNullOrWhiteSpace(part)));
        }
    }

    public bool CanShare => Services.MobilePlatformServices.TextShare.IsAvailable;
    public string SelectionText => RemoteMarkdownImages.ToSelectionText(Strings.LocalizeMobileTruncation(Text)!);
    public string SourceCountText => Sources.Count == 1
        ? Strings.Get("SourceCountOne") : Strings.Get("SourceCountMany", Sources.Count);

    /// <summary>The sites the sources come from, beside the sources chip's count.</summary>
    public string SourceDomains => string.Join(" · ", Sources
        .Select(source => SourceHost(source.Url))
        .Where(static host => host.Length > 0)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Take(3));

    public AssistantItemViewModel(
        RemoteTranscriptItem item,
        Action<AssistantItemViewModel>? openSources = null,
        Func<
            string,
            string,
            IReadOnlyList<RemoteInlineImage>,
            CancellationToken,
            Task<string>>? resolveInlineImages = null,
        Action<string, IReadOnlyList<RemoteInlineImage>>? releaseInlineImages = null,
        Func<string, string?>? displayModel = null)
        : base(item)
    {
        _openSources = openSources;
        _resolveInlineImages = resolveInlineImages;
        _releaseInlineImages = releaseInlineImages;
        _displayModel = displayModel;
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
        Model = item.Model;
        Author = item.Author;
        Timestamp = item.Timestamp;
        // The chat may learn its models' names after the answer arrived.
        OnPropertyChanged(nameof(FooterText));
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

        if (item.SourceDetailsVersion is null || item.SourceDetailsVersion != _sourceDetailsVersion)
        {
            _sourceDetailsVersion = item.SourceDetailsVersion;
            _sourceDetailsLoaded = false;
            ShowSources(item.Sources ?? []);
        }

        _inlineImagesOnDemand = item.InlineImagesOnDemand;
        StartInlineImagesIfNeeded();
    }

    internal bool TryBeginSourceDetails(out string? version)
    {
        version = _sourceDetailsVersion;
        if (version is null || _sourceDetailsLoaded || _loadingSourceDetails)
            return false;
        _loadingSourceDetails = true;
        return true;
    }

    internal string? SourceDetailsVersion => _sourceDetailsVersion;

    internal void ApplySourceDetails(string? version, List<RemoteSource> sources)
    {
        if (version != _sourceDetailsVersion)
            return;
        _sourceDetailsLoaded = true;
        ShowSources(sources);
    }

    internal void EndSourceDetails() => _loadingSourceDetails = false;

    private void ShowSources(IReadOnlyList<RemoteSource> sources)
    {
        Sources.Clear();
        foreach (var source in sources)
            Sources.Add(source);
        OnPropertyChanged(nameof(HasSources));
        OnPropertyChanged(nameof(SourceCountText));
        OnPropertyChanged(nameof(SourceDomains));
    }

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

    [RelayCommand]
    private void OpenSources() => _openSources?.Invoke(this);

    private static string SourceHost(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)
            || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
        {
            return "";
        }

        return uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
            ? uri.Host[4..]
            : uri.Host;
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

public sealed partial class ErrorItemViewModel : TranscriptItemViewModel
{
    [ObservableProperty] private string _text = "";

    public ErrorItemViewModel(RemoteTranscriptItem item) : base(item) => Update(item);

    public override void Update(RemoteTranscriptItem item) => Text = item.Text ?? "";
}

/// <summary>A file Lumi produced, surfaced as a tappable attachment chip.</summary>
public sealed partial class FileItemViewModel : TranscriptItemViewModel
{
    public FileItemViewModel(RemoteTranscriptItem item) : base(item) => Update(item);

    public ObservableCollection<RemoteAttachment> Files { get; } = [];

    public override void Update(RemoteTranscriptItem item)
    {
        Files.Clear();
        foreach (var file in item.Attachments ?? [])
            Files.Add(file);
    }
}

public static class TranscriptItemFactory
{
    public static TranscriptItemViewModel Create(
        RemoteTranscriptItem item,
        WorkSource? work = null,
        Action<AssistantItemViewModel>? openSources = null,
        Func<
            string,
            string,
            IReadOnlyList<RemoteInlineImage>,
            CancellationToken,
            Task<string>>? resolveInlineImages = null,
        Action<string, IReadOnlyList<RemoteInlineImage>>? releaseInlineImages = null,
        Action<JobWakeItemViewModel>? openJobWake = null,
        Func<string, string?>? displayModel = null,
        CompanionBubbleContext? companion = null) => companion is not null && CreateCompanion(item, companion, openJobWake) is { } bubble
        ? bubble
        : item.Kind switch
    {
        RemoteProtocol.ItemKinds.User when RemoteJobWake.IsJobWake(item.Author, item.Text) =>
            new JobWakeItemViewModel(item, openJobWake),
        RemoteProtocol.ItemKinds.User when item.InteractionReceipt is not null => new InteractionReceiptItemViewModel(item),
        RemoteProtocol.ItemKinds.User => new UserTurnItemViewModel(item),
        RemoteProtocol.ItemKinds.Activity => WorkCardViewModel.Create(item, work),
        RemoteProtocol.ItemKinds.Question => new QuestionItemViewModel(item),
        RemoteProtocol.ItemKinds.Input => new InputRequestItemViewModel(item),
        RemoteProtocol.ItemKinds.Error => new ErrorItemViewModel(item),
        RemoteProtocol.ItemKinds.File => new FileItemViewModel(item),

        // Unknown kinds degrade to plain assistant text rather than breaking the transcript.
        _ => new AssistantItemViewModel(
            item,
            openSources,
            resolveInlineImages,
            releaseInlineImages,
            displayModel)
    };

    /// <summary>
    /// My Lumi's rows: bubbles for what the user and Lumi say and the files Lumi shares, a card for a chat it
    /// started, and a quiet line for what woke it.
    /// </summary>
    private static TranscriptItemViewModel? CreateCompanion(
        RemoteTranscriptItem item,
        CompanionBubbleContext companion,
        Action<JobWakeItemViewModel>? openJobWake) => item.Kind switch
    {
        RemoteProtocol.ItemKinds.User when RemoteJobWake.IsJobWake(item.Author, item.Text) =>
            new CompanionEventItemViewModel(item, openJobWake),
        RemoteProtocol.ItemKinds.User when RemoteChatSender.TitleOf(item.Author) is { } sender =>
            new CompanionEventItemViewModel(item, sender),
        RemoteProtocol.ItemKinds.User when item.InteractionReceipt is null => new CompanionBubbleItemViewModel(item, companion),
        RemoteProtocol.ItemKinds.Assistant or RemoteProtocol.ItemKinds.File => new CompanionBubbleItemViewModel(item, companion),
        RemoteProtocol.ItemKinds.Chat => new CompanionChatCardItemViewModel(item, companion.OpenChat),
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
    private readonly Action<AssistantItemViewModel>? _openSources;
    private readonly Action<JobWakeItemViewModel>? _openJobWake;
    private readonly Func<
        string,
        string,
        IReadOnlyList<RemoteInlineImage>,
        CancellationToken,
        Task<string>>? _resolveInlineImages;
    private readonly Action<string, IReadOnlyList<RemoteInlineImage>>? _releaseInlineImages;
    private readonly Func<string, string?>? _displayModel;
    // What the phone itself folds, in a turn of a PC without cards.
    private TurnFold? _foldedHere;
    private FileChangesItemViewModel? _fileChanges;
    private readonly Action<TranscriptItemViewModel>? _openMessageActions;
    // Set for My Lumi, whose rows are bubbles.
    private readonly CompanionBubbleContext? _companion;
    // Cards the user holds open though they folded, and those whose end the PC was asked for.
    private IReadOnlyList<WorkCardViewModel> _held = [];
    private readonly HashSet<string> _ended = new(StringComparer.Ordinal);

    public TranscriptTurnViewModel(
        string id,
        WorkSource? work = null,
        Action<AssistantItemViewModel>? openSources = null,
        Func<
            string,
            string,
            IReadOnlyList<RemoteInlineImage>,
            CancellationToken,
            Task<string>>? resolveInlineImages = null,
        Action<string, IReadOnlyList<RemoteInlineImage>>? releaseInlineImages = null,
        Action<JobWakeItemViewModel>? openJobWake = null,
        Func<string, string?>? displayModel = null,
        Action<TranscriptItemViewModel>? openMessageActions = null,
        CompanionBubbleContext? companion = null)
    {
        Id = id;
        _companion = companion;
        _readWork = work?.ReadAsync;
        _work = new WorkSource(ReadWorkAsync, work?.OpenWorkChanged, work?.OpensLikePc == true) { MergeRows = MergeFolded };
        _openSources = openSources;
        _resolveInlineImages = resolveInlineImages;
        _releaseInlineImages = releaseInlineImages;
        _openJobWake = openJobWake;
        _displayModel = displayModel;
        _openMessageActions = openMessageActions;
        Items.CollectionChanged += (_, _) => RefreshDisplayItems();
    }

    public string Id { get; private set; }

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

    /// <summary>The turn's rows with those an opened fold shows.</summary>
    public IEnumerable<TranscriptItemViewModel> AllItems =>
        Items.Concat(Items.OfType<WorkSummaryItemViewModel>().SelectMany(static fold => fold.InnerItems));

    public ObservableCollection<TranscriptItemViewModel> DisplayItems { get; } = [];
    private bool _applying;

    public void Apply(RemoteTranscriptTurn turn)
    {
        _applying = true;
        var rows = TurnRows.Of(turn);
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
            (_fileChanges ??= new FileChangesItemViewModel($"files-{items[0].Id}")).Update(rows.FileChanges, rows.FileChangeCount);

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
                _openSources,
                _resolveInlineImages,
                _releaseInlineImages,
                _openJobWake,
                _displayModel,
                _companion);
            if (created is UserTurnItemViewModel or AssistantItemViewModel or CompanionBubbleItemViewModel
                && _openMessageActions is not null)
                created.OpenActionsCommand = new RelayCommand(() => _openMessageActions(created));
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
    private static List<TranscriptItemViewModel> KeepOpen(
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
                // A step that ended has a new card there.
                if (!ReferenceEquals(items[place], item))
                    gone.Add(item);
                next = place + 1;
                fold = null;
                continue;
            }

            // It folded behind the line before it, which grew, or behind the one that now stands in its place.
            fold ??= items.ElementAtOrDefault(next - 1) as WorkSummaryItemViewModel
                     ?? items.ElementAtOrDefault(next) as WorkSummaryItemViewModel;
            if (fold is null || item is not WorkCardViewModel { IsOpen: true })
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
            }
            else
            {
                fold.OpenAround([item]);
            }
        }

        return gone;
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
            answer.ShowFiles(ReferenceEquals(answer, closing) ? files.SelectMany(static item => item.Files).ToArray() : []);

        var desired = Items.Where(static item => item is not FileItemViewModel).ToList();
        // Keep deliverables below the reply while preserving canonical order for streaming and paging.
        if (closing is null)
            desired.AddRange(files);
        if (_fileChanges is not null)
            desired.Add(_fileChanges);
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
