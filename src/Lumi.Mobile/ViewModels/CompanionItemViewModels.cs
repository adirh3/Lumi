using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Windows.Input;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Services;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.UI;
using StrataTheme.Controls;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>What My Lumi's rows can do on the phone, supplied by the chat that shows them.</summary>
/// <param name="Picture">The picture a file Lumi shared is, from the chat's <see cref="CompanionPictures"/>.</param>
public sealed record CompanionBubbleContext(
    Action<CompanionBubbleItemViewModel, string> React,
    Action<string> Copy,
    Action<Guid, string> OpenChat,
    Func<RemoteAttachment, Task<Bitmap?>>? Picture = null)
{
    public Action<TranscriptItemViewModel>? Reply { get; init; }
    public Action<TranscriptItemViewModel>? Edit { get; init; }
    public Action<RemoteAttachment>? OpenFile { get; init; }
}

/// <summary>A picture Lumi shared, whole in its bubble. A tap opens it.</summary>
public sealed class SharedPictureViewModel(Bitmap image, RemoteAttachment file, Action<RemoteAttachment>? open)
{
    public Bitmap Image => image;
    public string FileName => file.FileName;
    public ICommand? OpenCommand { get; } = MessageSource.CommandFor(open, file);
}

/// <summary>
/// The pictures My Lumi shared in the open chat, each brought over from the PC and decoded once. The phone builds its
/// rows again whenever the window of messages it shows moves on, and a picture must not be fetched again, or fall back
/// to its file, each time. Pictures no row shows are let go, but for the few that left the view last.
/// </summary>
public sealed class CompanionPictures(Func<RemoteAttachment, CancellationToken, Task<string?>> download) : IDisposable
{
    // Decoded no larger than a phone shows a picture: about a screen's width in pixels, a little taller.
    private static readonly PixelSize Size = new(1280, 1600);

    // A picture that leaves the view can come back (a long turn's steps fold away), so the last few stay a while.
    private const int KeptOutOfView = 2;

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private long _generation;

    /// <summary>The picture a file Lumi shared is, once it has arrived; null when it can't be had.</summary>
    public Task<Bitmap?> Get(RemoteAttachment file)
    {
        var key = Key(file);
        if (!_entries.TryGetValue(key, out var entry))
        {
            var cancel = new CancellationTokenSource();
            entry = new Entry(LoadAsync(file, cancel), cancel);
            _entries.Add(key, entry);
        }

        entry.LastShown = _generation;
        return entry.Load;
    }

    /// <summary>Lets go of the pictures no row shows any more, but for the few that left the view last.</summary>
    public void Keep(IEnumerable<RemoteAttachment> shown)
    {
        _generation++;
        foreach (var file in shown)
        {
            if (_entries.TryGetValue(Key(file), out var entry))
                entry.LastShown = _generation;
        }

        foreach (var (key, entry) in _entries
                     .Where(pair => pair.Value.LastShown != _generation)
                     .OrderByDescending(pair => pair.Value.LastShown)
                     .Skip(KeptOutOfView)
                     .ToList())
        {
            _entries.Remove(key);
            entry.Release();
        }
    }

    public void Dispose()
    {
        foreach (var entry in _entries.Values)
            entry.Release();
        _entries.Clear();
    }

    private async Task<Bitmap?> LoadAsync(RemoteAttachment file, CancellationTokenSource cancel)
    {
        var token = cancel.Token;
        string? path = null;
        try
        {
            path = await download(file, token).ConfigureAwait(true);
            if (path is null || token.IsCancellationRequested)
                return null;

            var picture = await StrataImageViewport.LoadImageAsync(path, Size, token).ConfigureAwait(true);
            if (!token.IsCancellationRequested)
                return picture;
            picture.Dispose();
            return null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            // Its file stays in the bubble, and opens as before.
            Trace.TraceWarning($"[Mobile] Could not show a picture My Lumi shared: {ex.Message}");
            return null;
        }
        finally
        {
            // Only the decoded picture is kept.
            if (path is not null)
            {
                try { File.Delete(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            cancel.Dispose();
        }
    }

    private static string Key(RemoteAttachment file) => $"{file.MessageId:N}/{file.FileName}";

    private sealed class Entry(Task<Bitmap?> load, CancellationTokenSource cancel)
    {
        public Task<Bitmap?> Load { get; } = load;
        public long LastShown { get; set; }

        /// <summary>A load still running lets go of what it decodes; a picture already here is let go now.</summary>
        public void Release()
        {
            // Loads finish on the UI thread, as this runs, so a running one still holds its cancellation.
            if (!Load.IsCompleted)
                cancel.Cancel();
            else if (Load.IsCompletedSuccessfully)
                Load.Result?.Dispose();
        }
    }
}

/// <summary>
/// A row of My Lumi's chat that reads as a message: a bubble, a chat card, a quiet event line. After a pause in
/// the conversation the first row carries the time above it, as messaging apps show it.
/// </summary>
public interface ICompanionRow : ICompanionItem
{
    DateTimeOffset? Timestamp { get; }

    /// <summary>The row starts an exchange: a message of the user's, or a wake. The time goes over these.</summary>
    bool StartsExchange { get; }

    new string? TimeHeader { get; set; }
}

/// <summary>
/// My Lumi's face as the PC describes it: an emoji on one of the shared gradients, or Lumi's own mark, with the
/// manner the user gave it (its id; the phone words it).
/// </summary>
public sealed record CompanionFace(string Name, string? Glyph, IBrush Background, string? Manner = null)
{
    public static IReadOnlyList<CompanionColor> Colors { get; } = RemoteCompanionProfile.Colors
        .Select(static color => new CompanionColor(color.Id, Color.Parse(color.From), Color.Parse(color.To))).ToArray();

    public static CompanionFace From(RemoteCompanionProfile? profile) => new(
        string.IsNullOrWhiteSpace(profile?.Name) ? "Lumi" : profile.Name,
        string.IsNullOrWhiteSpace(profile?.Glyph) ? null : profile.Glyph,
        (Colors.FirstOrDefault(color => color.Id == profile?.ColorId) ?? Colors[0]).Brush,
        profile?.Personality);

    public bool UsesMark => Glyph is null;
    public bool UsesGlyph => Glyph is not null;

    internal static string MannerResourceSuffix(string? manner) => manner switch
    {
        "playful" => "Playful",
        "crisp" => "Crisp",
        "professional" => "Professional",
        _ => "Warm",
    };
}

/// <summary>
/// One bubble in My Lumi: a message of the user's (right) or of Lumi's (left), a file Lumi shared, or one of its
/// charts or cards, with its reaction, quote and receipt, drawn by the same Strata bubble as on the PC.
/// </summary>
public sealed partial class CompanionBubbleItemViewModel : TranscriptItemViewModel, ICompanionRow, ICompanionBubble
{
    private readonly CompanionBubbleContext _context;
    private readonly ICommand _react;
    private readonly ICommand? _reply;
    private readonly ICommand _copy;
    private int _pictureVersion;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasText), nameof(IsMedia))]
    private string _text = "";

    [ObservableProperty] private bool _isContinuation;
    [ObservableProperty] private StrataBubbleDelivery _delivery;
    [ObservableProperty] private string? _reaction;
    [ObservableProperty] private bool _isEdited;
    [ObservableProperty] private string? _quoteAuthor;
    [ObservableProperty] private string? _quoteText;

    /// <summary>The caption under the bubble: how far the user's newest message got, and "Edited".</summary>
    [ObservableProperty] private string? _receipt;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTimeHeader))]
    private string? _timeHeader;

    public CompanionBubbleItemViewModel(RemoteTranscriptItem item, CompanionBubbleContext context, MessageSource? messages = null)
        : base(item)
    {
        _context = context;
        OpenActionsCommand = MessageSource.CommandFor(messages?.OpenActions, this);
        IsOutgoing = item.Kind == RemoteProtocol.ItemKinds.User;
        _react = new RelayCommand<string>(emoji =>
        {
            if (!string.IsNullOrWhiteSpace(emoji))
                _context.React(this, emoji);
        });
        _copy = new RelayCommand(() => _context.Copy(Text));
        if (IsOutgoing)
            EditCommand = MessageSource.CommandFor(context.Edit, this);
        else
            _reply = MessageSource.CommandFor(context.Reply, this);
        Update(item);
    }

    public bool IsOutgoing { get; }
    public bool IsIncoming => !IsOutgoing;
    public bool StartsExchange => IsOutgoing;
    public DateTimeOffset? Timestamp { get; private set; }
    public bool HasTimeHeader => !string.IsNullOrEmpty(TimeHeader);

    /// <summary>The stored message this bubble shows; a reaction goes to it.</summary>
    public string? MessageId { get; private set; }

    /// <summary>A mid-turn message's delivery as the PC reports it (Queued, Steering, Steered, Failed).</summary>
    public string? SteerState { get; private set; }

    /// <summary>The PC says Lumi has taken this message: it worked, replied or reacted after it.</summary>
    public bool IsSeen { get; private set; }

    /// <summary>The phone's own copy of a message it just sent, until the PC confirms it.</summary>
    public bool IsLocalEcho { get; internal set; }

    /// <summary>Lumi's words (not a file it shared) can take a reaction once the PC knows the message.</summary>
    public bool CanReact => IsIncoming && MessageId is not null && !IsLocalEcho && Kind == RemoteProtocol.ItemKinds.Assistant;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAttachments), nameof(DisplayAttachments))]
    private IReadOnlyList<FileChipViewModel> _attachments = [];
    public bool HasAttachments => Attachments.Count > 0;
    public bool HasText => !string.IsNullOrWhiteSpace(Text);

    /// <summary>A picture Lumi shared, shown in the bubble once it arrives from the PC; its file stands in until then.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayAttachments))]
    private Bitmap? _picture;

    /// <summary>The shared file the picture is, which a tap opens in the preview.</summary>
    public RemoteAttachment? PictureFile { get; private set; }

    public IEnumerable DisplayAttachments => Picture is { } picture && PictureFile is { } file
        ? new[] { new SharedPictureViewModel(picture, file, _context.OpenFile) }
        : Attachments;

    /// <summary>A file Lumi shared, or a chart, a card or a picture: framed closely, at full width.</summary>
    public bool IsMedia => IsIncoming && (HasAttachments && !HasText || IsMediaText(Text));

    // Where the PC cut a long message short, it says so.
    string? ICompanionBubble.Text => Strings.LocalizeMobileTruncation(Text);

    public string? TimestampText => Timestamp?.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);

    // The chat moves new rows in itself.
    public bool PlaysEntrance => false;

    public ICommand? ReactCommand => CanReact ? _react : null;
    public ICommand? ReplyCommand => CanReact && HasText ? _reply : null;
    public ICommand? EditCommand { get; }
    public ICommand? CopyCommand => HasText ? _copy : null;

    public override void Update(RemoteTranscriptItem item)
    {
        IsLocalEcho = false;
        if (IsOutgoing)
        {
            var content = RemoteUserMessageContent.Parse(item.Text, item.Author);
            Text = content.Text;
            ShowFiles((item.Attachments ?? []).Concat(content.Attachments.Where(file =>
                item.Attachments?.Any(existing => existing.Path == file.Path) != true)));
        }
        else
        {
            Text = item.Text ?? "";
            ShowFiles(item.Kind == RemoteProtocol.ItemKinds.File ? item.Attachments ?? [] : []);
        }
        ShowPicture(Attachments is [{ File: { MessageId: not null } shared }] && IsIncoming
                    && FilePreviewContent.Classify(shared.FileName) == FilePreviewKind.Image
            ? shared
            : null);

        MessageId = item.MessageId;
        SteerState = item.SteerState;
        IsSeen = item.IsSeen;
        Timestamp = item.Timestamp;
        Reaction = item.Reaction;
        IsEdited = item.IsEdited;
        QuoteAuthor = item.QuoteAuthor;
        QuoteText = item.QuoteText;
        OnPropertyChanged(nameof(CanReact));
        OnPropertyChanged(nameof(IsMedia));
        OnPropertyChanged(nameof(TimestampText));
        OnPropertyChanged(nameof(ReactCommand));
        OnPropertyChanged(nameof(ReplyCommand));
        OnPropertyChanged(nameof(CopyCommand));
    }

    /// <summary>The reaction the phone shows at once, before the PC confirms it; the same emoji again takes it back.</summary>
    internal void ToggleReaction(string emoji) =>
        Reaction = string.Equals(Reaction, emoji, StringComparison.Ordinal) ? null : emoji;

    private void ShowFiles(IEnumerable<RemoteAttachment> files) =>
        Attachments = UserTurnItemViewModel.Keep(Attachments, files, static file => new FileChipViewModel(file),
            static part => (part.File.Path, part.FileName, part.FileSize, part.File.MessageId, part.File.AttachmentIndex));

    private void ShowPicture(RemoteAttachment? file)
    {
        if (file is null
                ? PictureFile is null
                : PictureFile is { } shown && shown.MessageId == file.MessageId && shown.FileName == file.FileName)
            return;

        _pictureVersion++;
        Picture = null;
        PictureFile = file;
        if (file is null || _context.Picture is not { } pictures)
            return;

        // A picture the chat already holds shows at once, so a row built again never falls back to its file.
        var load = pictures(file);
        if (load.IsCompletedSuccessfully)
            Picture = load.Result;
        else
            _ = ShowWhenLoadedAsync(load, _pictureVersion);
    }

    private async Task ShowWhenLoadedAsync(Task<Bitmap?> load, int version)
    {
        var picture = await load.ConfigureAwait(true);
        if (version == _pictureVersion)
            Picture = picture;
    }

    // The chat's pictures own the bitmap: a row only stops showing it.
    public override void Dispose()
    {
        _pictureVersion++;
        Picture = null;
        PictureFile = null;
    }

    private static bool IsMediaText(string? text)
    {
        var trimmed = text?.Trim() ?? "";
        return trimmed.Length > 6 && trimmed.StartsWith("```", StringComparison.Ordinal) && trimmed.EndsWith("```", StringComparison.Ordinal)
               // A picture on a line of its own, as the PC tells one apart.
               || trimmed.IndexOf('\n') < 0 && MarkdownParser.TryParseStandaloneImage(trimmed, out _, out _);
    }
}

/// <summary>A chat a card opens, as the PC says it stands.</summary>
public sealed partial class LinkedChatViewModel : ObservableObject, IChatState
{
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private ChatListState _listState;
}

/// <summary>A chat My Lumi started or handed work to: a card with its title and how it stands, which opens it.</summary>
public sealed partial class CompanionChatCardItemViewModel : TranscriptItemViewModel, ICompanionRow, ICompanionChatCard
{
    private readonly CompanionBubbleContext _context;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FallbackTitle))]
    private string _title = "";
    [ObservableProperty] private bool _isContinuation;
    [ObservableProperty] private LinkedChatViewModel? _linkedChat;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTimeHeader))]
    private string? _timeHeader;

    public CompanionChatCardItemViewModel(RemoteTranscriptItem item, CompanionBubbleContext context) : base(item)
    {
        _context = context;
        Update(item);
    }

    public Guid? ChatId { get; private set; }
    public DateTimeOffset? Timestamp { get; private set; }
    public bool StartsExchange => false;
    public bool HasTimeHeader => !string.IsNullOrEmpty(TimeHeader);
    public string FallbackTitle => Title;
    public bool CanOpen => ChatId is not null;
    IChatState? ICompanionChatCard.LinkedChat => LinkedChat;
    ICommand ICompanionChatCard.OpenCommand => OpenCommand;

    public override void Update(RemoteTranscriptItem item)
    {
        Title = string.IsNullOrWhiteSpace(item.Label) ? Strings.Get("Chat") : item.Label.Trim();
        ChatId = item.LinkedChatId;
        Timestamp = item.Timestamp;
        if (!Enum.TryParse<ChatListState>(item.LinkedChatState, out var state))
        {
            LinkedChat = null;
            return;
        }

        var chat = LinkedChat ?? new LinkedChatViewModel();
        (chat.Title, chat.ListState) = (Title, state);
        LinkedChat = chat;
    }

    [RelayCommand]
    private void Open()
    {
        if (ChatId is { } chatId)
            _context.OpenChat(chatId, Title);
    }
}

/// <summary>
/// What woke My Lumi, as a quiet line between the bubbles: a job or a chat it follows, which the line opens, or an
/// update another chat sent it.
/// </summary>
public sealed partial class CompanionEventItemViewModel : TranscriptItemViewModel, ICompanionRow, ICompanionEvent
{
    private readonly JobWakeItemViewModel? _wake;
    private readonly string? _sender;
    private readonly Action<Guid, string>? _openChat;
    private Guid? _senderChatId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTimeHeader))]
    private string? _timeHeader;

    public CompanionEventItemViewModel(RemoteTranscriptItem item, MessageSource? messages) : base(item)
    {
        _wake = new JobWakeItemViewModel(item, messages);
        Update(item);
    }

    /// <summary>An update another chat sent Lumi, named by that chat's title ("" when it had none), which it opens.</summary>
    public CompanionEventItemViewModel(RemoteTranscriptItem item, string sender, Action<Guid, string> openChat) : base(item)
    {
        _sender = sender;
        _openChat = openChat;
        Update(item);
    }

    public string Text => _wake switch
    {
        { IsChatEvent: true } => _wake.ReasonText,
        { } job => job.JobName,
        _ => string.IsNullOrEmpty(_sender) ? Strings.Get("CompanionChatUpdateUnnamed") : Strings.Get("CompanionChatUpdate", _sender)
    };

    /// <summary>It came from another chat, so the line wears the chat icon rather than the clock.</summary>
    public bool IsChatEvent => _wake?.IsChatEvent ?? true;
    public bool CanOpen => _wake?.HasActions ?? _senderChatId is not null;
    ICommand ICompanionEvent.OpenCommand => OpenCommand;

    public DateTimeOffset? Timestamp { get; private set; }
    public bool StartsExchange => true;
    public bool HasTimeHeader => !string.IsNullOrEmpty(TimeHeader);

    public override void Update(RemoteTranscriptItem item)
    {
        _wake?.Update(item);
        _senderChatId = item.LinkedChatId;
        OnPropertyChanged(nameof(CanOpen));
        Timestamp = item.Timestamp;
        OnPropertyChanged(nameof(Text));
    }

    [RelayCommand]
    private void Open()
    {
        if (_wake?.CanOpenSourceChat == true)
            _wake.OpenSourceChatCommand.Execute(null);
        else if (_wake is not null)
            _wake.OpenJobCommand.Execute(null);
        else if (_senderChatId is { } chatId)
            _openChat?.Invoke(chatId, _sender ?? "");
    }
}