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

    protected TranscriptItemViewModel(RemoteTranscriptItem item)
    {
        Id = item.Id;
        Kind = item.Kind;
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
    public abstract void Update(RemoteTranscriptItem item);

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
    [ObservableProperty] private bool _canWithdraw;
    [ObservableProperty] private bool _canEditSteer;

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
        CanWithdraw = item.CanWithdraw;
        CanEditSteer = item.CanEditSteer;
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

    private void StartInlineImagesIfNeeded()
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

public sealed partial class ReasoningItemViewModel : TranscriptItemViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Summary))]
    private string _text = "";
    [ObservableProperty] private string _label = Strings.Get("Thinking");
    [ObservableProperty] private bool _isStreaming;

    /// <summary>The thought's first line, beside the chip's label as on the desktop.</summary>
    public string Summary
    {
        get
        {
            var text = Text.TrimStart();
            var end = text.IndexOfAny(['\r', '\n']);
            var first = (end >= 0 ? text[..end] : text).Trim().TrimStart('#', '*', '-', ' ');
            return first.Length > 120 ? first[..120] : first;
        }
    }

    public ReasoningItemViewModel(RemoteTranscriptItem item) : base(item) => Update(item);

    public override void Update(RemoteTranscriptItem item)
    {
        var text = item.Text ?? "";
        // Same rule as answers: an older capture never shortens reasoning that is still streaming.
        if (IsStreaming
            && item.IsStreaming
            && Text.Length > text.Length
            && Text.StartsWith(text, StringComparison.Ordinal))
        {
            text = Text;
        }

        Text = text;
        Label = string.IsNullOrWhiteSpace(item.Label) ? Strings.Get("Thinking") : item.Label!;
        IsStreaming = item.IsStreaming;
    }
}

public sealed partial class ToolCallViewModel : ObservableObject
{
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _displayName = "";
    [ObservableProperty] private string? _iconKey;
    [ObservableProperty] private string? _input;
    [ObservableProperty] private string? _output;
    [ObservableProperty] private string _status = "Completed";
    [ObservableProperty] private double? _durationMs;

    public string Id { get; private set; } = "";

    public bool IsRunning => Status == "InProgress";
    public bool IsSucceeded => Status == "Completed";
    public bool IsFailed => Status == "Failed";
    public bool IsStopped => Status == "Stopped";

    public ToolCallViewModel(RemoteToolCall tool) => Update(tool);

    public void Update(RemoteToolCall tool)
    {
        Id = tool.Id;
        Name = tool.Name;
        DisplayName = string.IsNullOrWhiteSpace(tool.DisplayName) ? tool.Name : tool.DisplayName!;
        IconKey = tool.Icon;
        Input = tool.Input;
        Output = tool.Output;
        Status = tool.Status;
        DurationMs = tool.DurationMs;
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsSucceeded));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(IsStopped));
    }
}

public sealed partial class ActivityStepViewModel : ObservableObject
{
    [ObservableProperty] private string _displayName = "";
    [ObservableProperty] private string? _iconKey;
    [ObservableProperty] private string _status = "Completed";
    [ObservableProperty] private string? _input;
    [ObservableProperty] private string? _output;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleTechnicalDetails))]
    private bool _showTechnicalDetails;

    public ActivityStepViewModel? VisibleTechnicalDetails => ShowTechnicalDetails ? this : null;

    public string Id { get; private set; } = "";
    public string Category { get; private set; } = "other";
    public double? DurationMs { get; private set; }

    public bool IsRunning => Status == "InProgress";
    public bool IsSucceeded => Status == "Completed";
    public bool IsFailed => Status == "Failed";
    public bool IsStopped => Status == "Stopped";
    public bool HasTechnicalDetails =>
        !string.IsNullOrWhiteSpace(Input) || !string.IsNullOrWhiteSpace(Output);
    public string DurationText => FormatDuration(DurationMs);

    public ActivityStepViewModel(RemoteToolCall tool) => Update(tool);

    public void Update(RemoteToolCall tool)
    {
        Id = tool.Id;
        Category = string.IsNullOrWhiteSpace(tool.Category) ? "other" : tool.Category;
        DisplayName = string.IsNullOrWhiteSpace(tool.DisplayName) ? tool.Name : tool.DisplayName!;
        IconKey = tool.Icon;
        Status = tool.Status;
        Input = tool.Input;
        Output = tool.Output;
        DurationMs = tool.DurationMs;
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsSucceeded));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(IsStopped));
        OnPropertyChanged(nameof(HasTechnicalDetails));
        OnPropertyChanged(nameof(DurationText));
    }

    internal static string FormatDuration(double? durationMs)
    {
        if (durationMs is null or <= 0)
            return "";

        var totalSeconds = Math.Max(1, (int)Math.Round(durationMs.Value / 1000));
        return totalSeconds < 60
            ? Strings.Get("DurationSeconds", totalSeconds)
            : Strings.Get("DurationMinutesSeconds", totalSeconds / 60, totalSeconds % 60);
    }
}

public sealed class ActivitySectionViewModel
{
    public ActivitySectionViewModel(string category, IEnumerable<ActivityStepViewModel> steps)
    {
        Category = category;
        Label = category switch
        {
            "research" => Strings.Get("Researched"),
            "work" => Strings.Get("Implemented"),
            "verify" => Strings.Get("Verified"),
            _ => Strings.Get("Worked")
        };
        Steps = new ObservableCollection<ActivityStepViewModel>(steps);
    }

    public string Category { get; }
    public string Label { get; }
    public ObservableCollection<ActivityStepViewModel> Steps { get; }
    public string CountText => Steps.Count == 1 ? Strings.Get("ActionCountOne") : Strings.Get("ActionCountMany", Steps.Count);
}

public sealed class ActivityFileChangeViewModel
{
    public ActivityFileChangeViewModel(RemoteFileChange change)
    {
        Path = change.Path;
        FileName = change.FileName;
        Operation = change.Operation;
        LinesAdded = Math.Max(0, change.LinesAdded);
        LinesRemoved = Math.Max(0, change.LinesRemoved);
    }

    public string Path { get; }
    public string FileName { get; }
    public string Operation { get; }
    public int LinesAdded { get; }
    public int LinesRemoved { get; }

    /// <summary>The folder the file lives in, quieter beside its name.</summary>
    public string Directory
    {
        get
        {
            var separator = Path.LastIndexOfAny(['/', '\\']);
            return separator > 0 ? Path[..separator] : "";
        }
    }

    /// <summary>The desktop's icon for what happened to the file.</summary>
    public string IconKey => Operation switch
    {
        "Created" => "create",
        "Deleted" => "deleted",
        _ => "edit"
    };

    public bool HasLinesAdded => LinesAdded > 0;
    public bool HasLinesRemoved => LinesRemoved > 0;
    public string LinesAddedText => $"+{LinesAdded}";
    public string LinesRemovedText => $"\u2212{LinesRemoved}";
    public bool HasStats => LinesAdded > 0 || LinesRemoved > 0;
}

/// <summary>
/// One contiguous segment of technical work. Raw tool input/output is loaded only when opened.
/// </summary>
public sealed partial class ActivitySummaryItemViewModel : TranscriptItemViewModel
{
    private readonly Func<ActivitySummaryItemViewModel, Task>? _openAction;
    private long _detailsVersion;

    [ObservableProperty] private string _activityId = "";
    [ObservableProperty] private string _label = Strings.Get("WorkingDots");
    [ObservableProperty] private string? _iconKey;
    [ObservableProperty] private string _status = "Completed";
    [ObservableProperty] private int _actionCount;
    [ObservableProperty] private double? _durationMs;
    [ObservableProperty] private long? _remoteDetailVersion;
    [ObservableProperty] private int _totalFileChangeCount;
    [ObservableProperty] private bool _isLoadingDetails;
    [ObservableProperty] private bool _detailsLoaded;
    [ObservableProperty] private string? _detailsError;
    [ObservableProperty] private bool _isTechnicalDetailsVisible;

    public ObservableCollection<ActivityFileChangeViewModel> FileChanges { get; } = [];
    public ObservableCollection<ActivitySectionViewModel> Sections { get; } = [];
    internal long DetailsVersion => Volatile.Read(ref _detailsVersion);

    public bool IsRunning => Status == "InProgress";
    public bool IsSucceeded => Status == "Completed";
    public bool IsFailed => Status == "Failed";
    public bool IsStopped => Status == "Stopped";
    public bool HasFileChanges => FileChanges.Count > 0;
    public bool HasSections => Sections.Count > 0;
    internal bool TechnicalDetailsDeferred { get; private set; }
    public bool CanShowTechnicalDetails =>
        TechnicalDetailsDeferred || Sections.SelectMany(section => section.Steps).Any(step => step.HasTechnicalDetails);
    public string FileSummary =>
        TotalFileChangeCount == 1 ? Strings.Get("FileChangedOne") : Strings.Get("FileChangedMany", TotalFileChangeCount);
    public string SummaryText
    {
        get
        {
            if (IsRunning)
                return string.IsNullOrWhiteSpace(Label) ? Strings.Get("WorkingDots") : Label;

            var duration = ActivityStepViewModel.FormatDuration(DurationMs);
            var actions = ActionCount switch
            {
                <= 0 => "",
                1 => Strings.Get("ActionCountOne"),
                _ => Strings.Get("ActionCountMany", ActionCount)
            };
            var prefix = Status switch
            {
                "Failed" => Strings.Get("FinishedWithIssue"),
                "Stopped" => Strings.Get("Stopped"),
                _ => Strings.Get("Worked")
            };

            if (duration.Length > 0)
                return actions.Length > 0
                    ? Strings.Get("WorkForDurationActions", prefix, duration, actions)
                    : Strings.Get("WorkForDuration", prefix, duration);
            if (actions.Length > 0)
                return $"{prefix} · {actions}";
            return HasFileChanges ? FileSummary : prefix;
        }
    }

    public string TechnicalDetailsLabel =>
        Strings.Get(IsTechnicalDetailsVisible ? "HideTechnicalDetails" : "ShowTechnicalDetails");

    /// <summary>The chip's label: what is happening now, or how the work went.</summary>
    public string ChipLabel
    {
        get
        {
            if (IsRunning)
                return string.IsNullOrWhiteSpace(Label) ? Strings.Get("WorkingDots") : Label;

            var duration = ActivityStepViewModel.FormatDuration(DurationMs);
            var prefix = Status switch
            {
                "Failed" => Strings.Get("FinishedWithIssue"),
                "Stopped" => Strings.Get("Stopped"),
                _ => Strings.Get("Worked")
            };
            if (duration.Length > 0)
                return Strings.Get("WorkForDuration", prefix, duration);
            if (ActionCount <= 0 && HasFileChanges)
                return FileSummary;
            // Work without steps is the model thinking; the desktop names it ("Thought through the response").
            return ActionCount <= 0 && Label is { Length: > 0 } label && label != "Activity" && !label.EndsWith("...", StringComparison.Ordinal)
                ? label
                : prefix;
        }
    }

    /// <summary>How many steps, in the chip's quieter voice beside its label.</summary>
    public string? ChipMeta => ActionCount switch
    {
        <= 0 => null,
        1 => Strings.Get("ActionCountOne"),
        _ => Strings.Get("ActionCountMany", ActionCount)
    };

    public int LinesAdded => FileChanges.Sum(static change => change.LinesAdded);
    public int LinesRemoved => FileChanges.Sum(static change => change.LinesRemoved);
    public bool HasLineStats => LinesAdded > 0 || LinesRemoved > 0;
    public bool HasLinesRemoved => LinesRemoved > 0;
    public string LinesAddedText => $"+{LinesAdded}";
    public string LinesRemovedText => $"\u2212{LinesRemoved}";

    public ActivitySummaryItemViewModel(
        RemoteTranscriptItem item,
        Func<ActivitySummaryItemViewModel, Task>? openAction = null)
        : base(item)
    {
        _openAction = openAction;
        Update(item);
    }

    public override void Update(RemoteTranscriptItem item)
    {
        var detailsChanged =
            ActionCount != Math.Max(0, item.ActionCount ?? 0)
            || !string.Equals(Status, item.Status ?? "Completed", StringComparison.Ordinal)
            || DurationMs != item.DurationMs
            || RemoteDetailVersion != item.DetailVersion
            || TotalFileChangeCount != (item.FileChangeCount ?? item.FileChanges?.Count ?? 0)
            || !FileChangesMatch(item.FileChanges);

        ActivityId = item.ActivityId ?? item.Id;
        Label = string.IsNullOrWhiteSpace(item.Label) ? Strings.Get("WorkingDots") : item.Label!;
        // Work without steps is the model thinking; a host predating icons sends none.
        IconKey = item.Icon ?? (item.ActionCount is null or <= 0 ? "think" : null);
        Status = item.Status ?? "Completed";
        ActionCount = Math.Max(0, item.ActionCount ?? 0);
        DurationMs = item.DurationMs;
        RemoteDetailVersion = item.DetailVersion;
        TotalFileChangeCount = Math.Max(
            0,
            item.FileChangeCount ?? item.FileChanges?.Count ?? 0);

        FileChanges.Clear();
        foreach (var change in item.FileChanges ?? [])
            FileChanges.Add(new ActivityFileChangeViewModel(change));

        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsSucceeded));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(IsStopped));
        OnPropertyChanged(nameof(HasFileChanges));
        OnPropertyChanged(nameof(FileSummary));
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(ChipLabel));
        OnPropertyChanged(nameof(ChipMeta));
        OnPropertyChanged(nameof(LinesAdded));
        OnPropertyChanged(nameof(LinesRemoved));
        OnPropertyChanged(nameof(HasLineStats));
        OnPropertyChanged(nameof(HasLinesRemoved));
        OnPropertyChanged(nameof(LinesAddedText));
        OnPropertyChanged(nameof(LinesRemovedText));

        if (detailsChanged && DetailsLoaded)
        {
            DetailsLoaded = false;
            TechnicalDetailsDeferred = false;
            Sections.Clear();
            OnPropertyChanged(nameof(HasSections));
            OnPropertyChanged(nameof(CanShowTechnicalDetails));
        }
        if (detailsChanged)
            Interlocked.Increment(ref _detailsVersion);
    }

    private bool FileChangesMatch(IReadOnlyList<RemoteFileChange>? incoming)
    {
        if (FileChanges.Count != (incoming?.Count ?? 0))
            return false;
        if (incoming is null)
            return true;

        for (var index = 0; index < incoming.Count; index++)
        {
            var current = FileChanges[index];
            var next = incoming[index];
            if (!string.Equals(current.Path, next.Path, StringComparison.Ordinal)
                || !string.Equals(current.Operation, next.Operation, StringComparison.Ordinal)
                || current.LinesAdded != next.LinesAdded
                || current.LinesRemoved != next.LinesRemoved)
            {
                return false;
            }
        }

        return true;
    }

    public void ApplyDetails(RemoteActivityDetails details)
    {
        TechnicalDetailsDeferred = details.TechnicalDetailsDeferred;
        Sections.Clear();
        var sections = new List<ActivitySectionViewModel>();
        foreach (var tool in details.Tools)
        {
            var category = string.IsNullOrWhiteSpace(tool.Category) ? "other" : tool.Category;
            var step = new ActivityStepViewModel(tool)
            {
                ShowTechnicalDetails = IsTechnicalDetailsVisible
            };
            // Categories are headings, not a sort order: reviewing work must not move a later
            // research action ahead of the edit or verification that preceded it.
            if (sections.Count > 0 && sections[^1].Category == category)
                sections[^1].Steps.Add(step);
            else
                sections.Add(new ActivitySectionViewModel(category, [step]));
        }
        foreach (var section in sections)
            Sections.Add(section);

        DetailsError = null;
        DetailsLoaded = true;
        OnPropertyChanged(nameof(HasSections));
        OnPropertyChanged(nameof(CanShowTechnicalDetails));
    }

    [RelayCommand]
    private Task OpenAsync() => _openAction?.Invoke(this) ?? Task.CompletedTask;

    [RelayCommand]
    private async Task ToggleTechnicalDetailsAsync()
    {
        IsTechnicalDetailsVisible = !IsTechnicalDetailsVisible;
        foreach (var step in Sections.SelectMany(section => section.Steps))
            step.ShowTechnicalDetails = IsTechnicalDetailsVisible;
        OnPropertyChanged(nameof(TechnicalDetailsLabel));
        if (IsTechnicalDetailsVisible && TechnicalDetailsDeferred && _openAction is not null)
            await _openAction(this);
    }

    partial void OnStatusChanged(string value)
    {
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsSucceeded));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(IsStopped));
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(ChipLabel));
    }

    partial void OnLabelChanged(string value)
    {
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(ChipLabel));
    }

    partial void OnActionCountChanged(int value)
    {
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(ChipLabel));
        OnPropertyChanged(nameof(ChipMeta));
    }

    partial void OnDurationMsChanged(double? value)
    {
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(ChipLabel));
    }
    partial void OnIsTechnicalDetailsVisibleChanged(bool value) =>
        OnPropertyChanged(nameof(TechnicalDetailsLabel));
}

public sealed partial class ToolGroupItemViewModel : TranscriptItemViewModel
{
    [ObservableProperty] private string _label = Strings.Get("Working");
    [ObservableProperty] private bool _isRunning;

    public ObservableCollection<ToolCallViewModel> Tools { get; } = [];

    public ToolGroupItemViewModel(RemoteTranscriptItem item) : base(item) => Update(item);

    public override void Update(RemoteTranscriptItem item)
    {
        Label = string.IsNullOrWhiteSpace(item.Label) ? Strings.Get("Working") : item.Label!;

        var incoming = item.Tools ?? [];
        for (var i = 0; i < incoming.Count; i++)
        {
            if (i < Tools.Count)
                Tools[i].Update(incoming[i]);
            else
                Tools.Add(new ToolCallViewModel(incoming[i]));
        }

        while (Tools.Count > incoming.Count)
            Tools.RemoveAt(Tools.Count - 1);

        IsRunning = Tools.Any(t => t.IsRunning);
    }
}

public sealed partial class TerminalItemViewModel : TranscriptItemViewModel
{
    [ObservableProperty] private string _command = "";
    [ObservableProperty] private string _output = "";
    [ObservableProperty] private string _status = "Completed";
    [ObservableProperty] private double? _durationMs;
    [ObservableProperty] private string _toolName = "terminal";

    public TerminalItemViewModel(RemoteTranscriptItem item) : base(item) => Update(item);

    public override void Update(RemoteTranscriptItem item)
    {
        var tool = item.Tools is { Count: > 0 } tools ? tools[0] : null;
        Command = tool?.Input ?? item.Text ?? "";
        Output = tool?.Output ?? "";
        Status = tool?.Status ?? item.Status ?? "Completed";
        DurationMs = tool?.DurationMs ?? item.DurationMs;
        ToolName = string.IsNullOrWhiteSpace(item.Label) ? tool?.Name ?? "terminal" : item.Label!;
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
        Func<ActivitySummaryItemViewModel, Task>? openActivity = null,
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
        RemoteProtocol.ItemKinds.Activity => new ActivitySummaryItemViewModel(item, openActivity),
        RemoteProtocol.ItemKinds.Reasoning => new ReasoningItemViewModel(item),
        RemoteProtocol.ItemKinds.ToolGroup or RemoteProtocol.ItemKinds.Tool => new ToolGroupItemViewModel(item),
        RemoteProtocol.ItemKinds.Terminal => new TerminalItemViewModel(item),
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
            && RemoteJobWake.IsJobWake(item.Author, item.Text));
}

/// <summary>
/// Finished work folded behind one line, Strata's turn summary: "Worked for 2m 14s · 6 actions". A
/// local disclosure; the wire and canonical items remain flat for streaming and paging.
/// </summary>
public sealed partial class WorkSummaryItemViewModel : TranscriptItemViewModel
{
    private readonly Action _expansionChanged;
    [ObservableProperty] private string _label = Strings.Get("Worked");
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private bool _hasFailures;

    public ObservableCollection<TranscriptItemViewModel> Items { get; } = [];

    public WorkSummaryItemViewModel(RemoteTranscriptItem item, Action expansionChanged) : base(item)
    {
        _expansionChanged = expansionChanged;
        Update(item);
    }

    public override void Update(RemoteTranscriptItem item)
    {
        var duration = ActivityStepViewModel.FormatDuration(item.DurationMs);
        var label = duration.Length > 0 ? Strings.Get("WorkedForDuration", duration)
            : item.DurationMs is null ? Strings.Get("Worked")
            : Strings.Get("WorkedForDuration", Strings.Get("DurationSeconds", 0));
        Label = item.ActionCount switch
        {
            null or <= 0 => label,
            1 => $"{label} · {Strings.Get("ActionCountOne")}",
            var count => $"{label} · {Strings.Get("ActionCountMany", count)}"
        };
        HasFailures = item.Status == "Failed";
    }

    partial void OnIsExpandedChanged(bool value) => _expansionChanged();

    [RelayCommand]
    private void Toggle() => IsExpanded = !IsExpanded;
}

/// <summary>One user turn plus everything the assistant produced in response.</summary>
public sealed partial class TranscriptTurnViewModel : ObservableObject, IDisposable
{
    private readonly Func<ActivitySummaryItemViewModel, Task>? _openActivity;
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
    private WorkSummaryItemViewModel? _workSummary;
    private readonly Action<TranscriptItemViewModel>? _openMessageActions;
    // Set for My Lumi, whose rows are bubbles.
    private readonly CompanionBubbleContext? _companion;
    private readonly HashSet<string> _workItemIds = new(StringComparer.Ordinal);

    public TranscriptTurnViewModel(
        string id,
        Func<ActivitySummaryItemViewModel, Task>? openActivity = null,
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
        _openActivity = openActivity;
        _openSources = openSources;
        _resolveInlineImages = resolveInlineImages;
        _releaseInlineImages = releaseInlineImages;
        _openJobWake = openJobWake;
        _displayModel = displayModel;
        _openMessageActions = openMessageActions;
        Items.CollectionChanged += (_, _) =>
        {
            if (!_applying)
                RefreshDisplayItems();
        };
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

    public ObservableCollection<TranscriptItemViewModel> DisplayItems { get; } = [];
    private bool _applying;

    public void Apply(RemoteTranscriptTurn turn)
    {
        _applying = true;
        for (var i = 0; i < turn.Items.Count; i++)
        {
            var incoming = turn.Items[i];

            if (i < Items.Count && TranscriptItemFactory.CanReuse(Items[i], incoming, _companion is not null))
            {
                Items[i].Update(incoming);
                continue;
            }

            var created = TranscriptItemFactory.Create(
                incoming,
                _openActivity,
                _openSources,
                _resolveInlineImages,
                _releaseInlineImages,
                _openJobWake,
                _displayModel,
                _companion);
            if (created is UserTurnItemViewModel or AssistantItemViewModel or CompanionBubbleItemViewModel
                && _openMessageActions is not null)
                created.OpenActionsCommand = new RelayCommand(() => _openMessageActions(created));
            if (i < Items.Count)
            {
                var replaced = Items[i];
                Items[i] = created;
                replaced.Dispose();
            }
            else
                Items.Add(created);
        }

        while (Items.Count > turn.Items.Count)
        {
            var removed = Items[^1];
            Items.RemoveAt(Items.Count - 1);
            removed.Dispose();
        }

        _applying = false;
        _workItemIds.Clear();
        var finalAnswerIndex = turn.FinalAnswerId is { } finalId
            ? turn.Items.FindIndex(item => item.Id == finalId
                && item.Kind == RemoteProtocol.ItemKinds.Assistant && !item.IsStreaming)
            : -1;
        for (var index = 0; index < Items.Count; index++)
        {
            if (Items[index] is AssistantItemViewModel answer)
                answer.IsFinalAnswer = index == finalAnswerIndex;
        }
        // Once Lumi stops, its work folds up to its last word even when that is no answer (a steered,
        // stopped or cut-off turn), as on the desktop; until then each update stays in view.
        var foldEnd = finalAnswerIndex >= 0 || turn.IsSettled != true
            ? finalAnswerIndex
            : turn.Items.FindLastIndex(static item => item.Kind == RemoteProtocol.ItemKinds.Assistant
                && !item.IsStreaming && !string.IsNullOrWhiteSpace(item.Text));
        for (var index = 0; index < foldEnd; index++)
        {
            var item = turn.Items[index];
            // Keep every recorded answer part, questions, errors and files accessible, and work still
            // running in the background in view, as the desktop does.
            if (item.Kind is RemoteProtocol.ItemKinds.Assistant
                or RemoteProtocol.ItemKinds.Activity
                or RemoteProtocol.ItemKinds.Reasoning
                or RemoteProtocol.ItemKinds.ToolGroup
                or RemoteProtocol.ItemKinds.Tool
                or RemoteProtocol.ItemKinds.Terminal
                && (item.Kind != RemoteProtocol.ItemKinds.Assistant || item.IsProgress != false)
                && !IsStillWorking(item))
            {
                _workItemIds.Add(item.Id);
            }
        }
        // The thinking behind the answer can be recorded just after it; it folds with the work it ended.
        if (finalAnswerIndex >= 0)
        {
            for (var index = finalAnswerIndex + 1; index < turn.Items.Count; index++)
            {
                var item = turn.Items[index];
                if (item is { Kind: RemoteProtocol.ItemKinds.Reasoning, IsStreaming: false }
                    || item.Kind == RemoteProtocol.ItemKinds.Activity
                    && item.ActionCount is null or <= 0
                    && (item.FileChangeCount ?? item.FileChanges?.Count ?? 0) == 0
                    && !IsStillWorking(item))
                {
                    _workItemIds.Add(item.Id);
                }
            }
        }
        // Without an answer, a lone step already reads as one line of its own, as on the desktop.
        else if (_workItemIds.Count < 2)
            _workItemIds.Clear();

        if (_workItemIds.Count > 0)
        {
            var folded = Items.Where(item => _workItemIds.Contains(item.Id)).ToArray();
            var summary = new RemoteTranscriptItem
            {
                Id = $"work-{folded[0].Id}",
                Kind = "work",
                DurationMs = turn.WorkDurationMs,
                ActionCount = folded.OfType<ActivitySummaryItemViewModel>().Sum(static activity => activity.ActionCount)
                              + folded.OfType<ToolGroupItemViewModel>().Sum(static group => group.Tools.Count)
                              + folded.Count(static item => item is TerminalItemViewModel),
                Status = folded.Any(static item => item is ActivitySummaryItemViewModel { IsFailed: true })
                    ? "Failed"
                    : "Completed"
            };
            if (_workSummary?.Id == summary.Id)
                _workSummary.Update(summary);
            else
                _workSummary = new WorkSummaryItemViewModel(summary, RefreshDisplayItems);
        }
        else
            _workSummary = null;

        RefreshDisplayItems();
    }

    internal void ResumeStreaming()
    {
        if (_workSummary is null)
            return;
        _workItemIds.Clear();
        _workSummary.Items.Clear();
        _workSummary = null;
        RefreshDisplayItems();
    }

    private static bool IsStillWorking(RemoteTranscriptItem item) =>
        item.IsStreaming
        || string.Equals(item.Status, "InProgress", StringComparison.Ordinal)
        || item.Tools?.Any(static tool => string.Equals(tool.Status, "InProgress", StringComparison.Ordinal)) == true;

    private void RefreshDisplayItems()
    {
        // Files the turn made belong to the answer that closes it, as on the desktop; until there is
        // one they follow the work.
        var closing = Items.OfType<AssistantItemViewModel>().FirstOrDefault(static answer => answer.IsFinalAnswer);
        var files = Items.OfType<FileItemViewModel>().ToArray();
        foreach (var answer in Items.OfType<AssistantItemViewModel>())
            answer.ShowFiles(ReferenceEquals(answer, closing) ? files.SelectMany(static item => item.Files).ToArray() : []);

        var desired = new List<TranscriptItemViewModel>();
        var workItems = new List<TranscriptItemViewModel>();
        var addedSummary = false;
        foreach (var item in Items)
        {
            if (item is FileItemViewModel)
                continue;
            if (_workSummary is not null && _workItemIds.Contains(item.Id))
            {
                if (!addedSummary)
                {
                    desired.Add(_workSummary);
                    addedSummary = true;
                }
                workItems.Add(item);
                continue;
            }

            desired.Add(item);
        }

        // Keep deliverables below the reply while preserving canonical order for streaming and paging.
        if (closing is null)
            desired.AddRange(files);
        // Folded work is built the first time it is opened, then kept in step so it can close with
        // its content rather than emptying first.
        if (_workSummary is not null && (_workSummary.IsExpanded || _workSummary.Items.Count > 0))
            SynchronizeDisplayItems(_workSummary.Items, workItems);
        SynchronizeDisplayItems(DisplayItems, desired);
    }

    internal static void SynchronizeDisplayItems(
        ObservableCollection<TranscriptItemViewModel> target,
        IReadOnlyList<TranscriptItemViewModel> desired)
    {
        for (var index = 0; index < desired.Count; index++)
        {
            if (index < target.Count && ReferenceEquals(target[index], desired[index]))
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
        _workSummary?.Items.Clear();
        _workSummary = null;
        _workItemIds.Clear();
    }
}
