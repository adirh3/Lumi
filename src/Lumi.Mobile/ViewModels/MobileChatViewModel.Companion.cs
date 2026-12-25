using System.Diagnostics;
using CommunityToolkit.Mvvm.Input;
using Lumi.Remote.Protocol;
using Lumi.UI;
using StrataTheme.Controls;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>
/// My Lumi on the phone: the chat laid out as bubbles, with its face and presence in the header, a
/// composer that only writes and attaches, and reactions that reach the PC.
/// </summary>
public sealed partial class MobileChatViewModel
{
    private CompanionBubbleContext? _companionContext;
    private CompanionPictures? _companionPictures;
    private bool _isCompanion;
    private CompanionFace? _companionFace;

    /// <summary>The open chat is My Lumi.</summary>
    public bool IsCompanion
    {
        get => _isCompanion;
        private set
        {
            if (!SetProperty(ref _isCompanion, value))
                return;
            OnPropertyChanged(nameof(ComposerPlaceholder));
            OnPropertyChanged(nameof(CompanionStatusText));
            OnPropertyChanged(nameof(CanReplyToAnswers));
        }
    }

    /// <summary>My Lumi's face and name, while it is the open chat.</summary>
    public CompanionFace? CompanionFace
    {
        get => _companionFace;
        private set
        {
            if (!SetProperty(ref _companionFace, value))
                return;
            OnPropertyChanged(nameof(ComposerPlaceholder));
            OnPropertyChanged(nameof(CompanionMannerTitle));
            OnPropertyChanged(nameof(CompanionMannerDescription));
        }
    }

    /// <summary>How My Lumi talks, as the user set it up on the PC: the manner's name, then a few words on it.</summary>
    public string CompanionMannerTitle => Strings.Get(CompanionMannerKey);

    public string CompanionMannerDescription => Strings.Get(CompanionMannerKey + "Desc");

    private string CompanionMannerKey =>
        "MyLumi_Personality" + global::Lumi.Mobile.ViewModels.CompanionFace.MannerResourceSuffix(CompanionFace?.Manner);

    /// <summary>The card's Stop: what My Lumi is doing stops, and the card steps aside so the chat shows it.</summary>
    [RelayCommand]
    private async Task StopCompanionAsync()
    {
        IsCompanionCardOpen = false;
        await StopCommand.ExecuteAsync(null);
    }

    /// <summary>Under My Lumi's name: typing while it writes back, checking something while it works, online otherwise.</summary>
    public string CompanionStatusText => Strings.Get(
        IsWorking ? IsCompanionTyping ? "CompanionTyping" : "CompanionWorking" : "CompanionOnline");

    public StrataAvatarPresence CompanionPresence => IsWorking ? StrataAvatarPresence.Busy : StrataAvatarPresence.Online;

    // The user's newest message is the last word and Lumi is at work on it: Lumi looks like it is typing, as it does
    // before its hello. Once Lumi answers (or says it's on it), it only looks busy until it writes again.
    private bool _awaitingCompanionReply;

    /// <summary>My Lumi looks like it is typing back.</summary>
    public bool IsCompanionTyping => IsCompanion && IsWorking && _awaitingCompanionReply;

    /// <summary>The working indicator under the transcript: in My Lumi only while it types back, and never for a quiet job run.</summary>
    public bool ShowsWorkingIndicator => IsCompanion ? IsCompanionTyping : IsWorking && !IsQuietJobRun;

    public string ComposerPlaceholder => _voicePhase == VoicePhase.Transcribing ? Strings.Get("VoiceTranscribing")
        : IsRecording ? Strings.Get("VoiceListening")
        : IsCompanion && CompanionFace is { } face && !HasPendingReply && !IsHeld && !IsComposerEditing
            ? Strings.Get("MessageNamed", face.Name)
        : ComposerWords.Placeholder(IsComposerEditing, IsHeld, HasPendingComments, HasPendingReply);

    /// <summary>Asks the view to copy a bubble's text, since only the view reaches the clipboard.</summary>
    public event Action<string>? CopyTextRequested;

    /// <summary>A chat My Lumi started was opened from its card.</summary>
    public event Action<Guid, string>? LinkedChatOpenRequested;

    /// <summary>A chat's row, where the phone's list has it. A card that stands for the chat shows how it stands from it.</summary>
    public Func<Guid, IChatState?>? FindChat { get; set; }

    /// <summary>The list's rows changed, so the cards find theirs again.</summary>
    internal void FollowLinkedChats()
    {
        if (!IsCompanion)
            return;
        foreach (var card in Turns.SelectMany(static turn => turn.Items).OfType<CompanionChatCardItemViewModel>())
            card.FollowChat();
    }

    private void NotifyCompanionWorkingChanged()
    {
        OnPropertyChanged(nameof(ShowsWorkingIndicator));
        if (!IsCompanion)
            return;
        OnPropertyChanged(nameof(IsCompanionTyping));
        OnPropertyChanged(nameof(CompanionStatusText));
        OnPropertyChanged(nameof(CompanionPresence));
    }

    /// <summary>
    /// Takes the transcript's kind before its turns: a chat that becomes (or stops being) My Lumi drops the rows
    /// it built the other way, so every row is laid out as the chat now is.
    /// </summary>
    private void ApplyCompanionMode(RemoteTranscript transcript)
    {
        if (transcript.IsCompanion)
            CompanionFace = CompanionFace.From(transcript.Companion);
        SetCompanionMode(transcript.IsCompanion);
    }

    /// <summary>
    /// My Lumi opened from its row: its face and name head the chat, and its composer and rows are laid out as My
    /// Lumi's from the first frame. Its transcript then only confirms it.
    /// </summary>
    internal void ShowAsCompanion(RemoteCompanionProfile profile)
    {
        if (!HasChat)
            return;
        SetCompanionMode(true);
        CompanionFace = CompanionFace.From(profile);
        Title = CompanionFace.Name;
    }

    private void SetCompanionMode(bool isCompanion)
    {
        if (isCompanion == IsCompanion)
            return;

        foreach (var turn in Turns)
            turn.Dispose();
        Turns.Clear();
        _companionPictures?.Dispose();
        _companionPictures = null;
        IsCompanion = isCompanion;
        if (IsCompanion)
        {
            var pictures = new CompanionPictures(DownloadCompanionPictureAsync);
            _companionPictures = pictures;
            _companionContext = new CompanionBubbleContext(
                ReactToBubble,
                text => CopyTextRequested?.Invoke(text),
                (chatId, title) => LinkedChatOpenRequested?.Invoke(chatId, title),
                pictures.Get)
            {
                Reply = message => ReplyToMessageCommand.Execute(message),
                Edit = EditMessage,
                OpenFile = file => OpenFilePreview(file),
                FindChat = chatId => FindChat?.Invoke(chatId),
            };
        }
        else
        {
            _companionContext = null;
            CompanionFace = null;
            IsCompanionCardOpen = false;
        }
        NotifyCompanionWorkingChanged();
    }

    private void ExitCompanionMode()
    {
        IsCompanion = false;
        IsCompanionCardOpen = false;
        _companionContext = null;
        // The rows that showed its pictures are gone by now.
        _companionPictures?.Dispose();
        _companionPictures = null;
        CompanionFace = null;
        _awaitingCompanionReply = false;
        NotifyCompanionWorkingChanged();
    }

    /// <summary>
    /// The user's newest message hasn't reached Lumi yet: still being sent, queued, or not yet taken. Only then is a
    /// reply worth waiting for once the PC is idle, since Lumi can end a turn with nothing to show.
    /// </summary>
    private bool IsCompanionMessageOnItsWay()
    {
        for (var turnIndex = Turns.Count - 1; turnIndex >= 0; turnIndex--)
        {
            var items = Turns[turnIndex].Items;
            for (var index = items.Count - 1; index >= 0; index--)
            {
                switch (items[index])
                {
                    case CompanionBubbleItemViewModel { IsOutgoing: true } newest:
                        return newest.IsLocalEcho || !newest.IsSeen && newest.SteerState != "Failed";
                    // Lumi has spoken since.
                    case CompanionBubbleItemViewModel or CompanionChatCardItemViewModel:
                        return false;
                }
            }
        }

        return false;
    }

    /// <summary>Fetches a picture Lumi shared from the PC, as opening it in the preview does.</summary>
    private async Task<string?> DownloadCompanionPictureAsync(RemoteAttachment file, CancellationToken cancellationToken)
    {
        if (_sink is not IRemoteFilePreviewSink previews || ChatId == Guid.Empty)
            return null;

        var download = await previews.DownloadPreviewFileAsync(ChatId, file, cancellationToken).ConfigureAwait(true);
        return download.Path;
    }

    // A pause this long between the user's messages (or Lumi's wakes) puts the time over the next one.
    private static readonly TimeSpan CompanionTimeGap = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Lays My Lumi's rows out as the PC does: bubbles one after their own side's last tuck in; after a pause (or on
    /// another day) the time sits over the message that starts the next exchange; the user's newest message says how
    /// far it got until Lumi answers it (seen once Lumi is at work on it), an edited one says so, and a failed one
    /// keeps saying it wasn't delivered.
    /// </summary>
    private void RefreshCompanionBubbles()
    {
        if (!IsCompanion)
            return;

        bool? lastOutgoing = null;
        DateTimeOffset? previousExchange = null;
        CompanionBubbleItemViewModel? pendingOutgoing = null;
        foreach (var turn in Turns)
        {
            foreach (var item in turn.Items)
            {
                if (item is ICompanionRow row)
                {
                    string? header = null;
                    if (row.StartsExchange && row.Timestamp is { } at)
                    {
                        if (previousExchange is not { } previous
                            || at.ToLocalTime().Date != previous.ToLocalTime().Date
                            || at - previous >= CompanionTimeGap)
                            header = FormatCompanionTime(at);
                        previousExchange = at;
                    }
                    else if (previousExchange is null && row.Timestamp is { } first)
                    {
                        // The first row on the phone shows when the conversation it starts from happened.
                        header = FormatCompanionTime(first);
                        previousExchange = first;
                    }

                    row.TimeHeader = header;
                }

                switch (item)
                {
                    case CompanionBubbleItemViewModel bubble:
                        bubble.IsContinuation = lastOutgoing == bubble.IsOutgoing && !bubble.HasTimeHeader;
                        lastOutgoing = bubble.IsOutgoing;
                        if (!bubble.IsOutgoing)
                        {
                            pendingOutgoing = null;
                            continue;
                        }

                        bubble.Delivery = bubble.IsLocalEcho
                            ? StrataBubbleDelivery.Sending
                            : bubble.SteerState switch
                            {
                                "Queued" => StrataBubbleDelivery.Sending,
                                "Failed" => StrataBubbleDelivery.Failed,
                                "Steering" => StrataBubbleDelivery.Sent,
                                _ => StrataBubbleDelivery.Seen,
                            };
                        pendingOutgoing = bubble;
                        break;

                    case CompanionChatCardItemViewModel card:
                        card.IsContinuation = lastOutgoing == false && !card.HasTimeHeader;
                        lastOutgoing = false;
                        pendingOutgoing = null;
                        break;

                    default:
                        lastOutgoing = null;
                        break;
                }
            }
        }

        // The newest message nothing has answered yet is seen once Lumi is at work on it, or has taken it already.
        if (pendingOutgoing is { IsLocalEcho: false, SteerState: null or "", IsSeen: false } unanswered && !IsWorking)
            unanswered.Delivery = StrataBubbleDelivery.Sent;

        foreach (var turn in Turns)
        {
            foreach (var bubble in turn.Items.OfType<CompanionBubbleItemViewModel>())
            {
                if (!bubble.IsOutgoing)
                    continue;
                var state = ReferenceEquals(bubble, pendingOutgoing) || bubble.Delivery == StrataBubbleDelivery.Failed
                    ? bubble.Delivery switch
                    {
                        StrataBubbleDelivery.Sending => Strings.Get("CompanionSending"),
                        StrataBubbleDelivery.Sent => Strings.Get("CompanionDelivered"),
                        StrataBubbleDelivery.Seen => Strings.Get("CompanionSeen"),
                        StrataBubbleDelivery.Failed => Strings.Get("CompanionNotDelivered"),
                        _ => null,
                    }
                    : null;
                var edited = bubble.IsEdited ? Strings.Get("CompanionEdited") : null;
                bubble.Receipt = edited is null ? state : state is null ? edited : $"{edited} · {state}";
            }
        }

        var awaiting = pendingOutgoing is not null || Turns.Count == 0;
        if (awaiting != _awaitingCompanionReply)
        {
            _awaitingCompanionReply = awaiting;
            NotifyCompanionWorkingChanged();
        }

        _companionPictures?.Keep(Turns
            .SelectMany(static turn => turn.Items)
            .OfType<CompanionBubbleItemViewModel>()
            .Select(static bubble => bubble.PictureFile)
            .OfType<RemoteAttachment>());
    }

    private static string FormatCompanionTime(DateTimeOffset timestamp)
    {
        var local = timestamp.ToLocalTime();
        var today = DateTime.Today;
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        var time = local.ToString("t", culture);
        if (local.Date == today)
            return $"{Strings.Get("Today")} {time}";
        if (local.Date == today.AddDays(-1))
            return $"{Strings.Get("CompanionYesterday")} {time}";
        if (local.Date > today.AddDays(-7))
            return $"{local.ToString("dddd", culture)} {time}";
        return local.Year == today.Year
            ? $"{local.ToString("MMM d", culture)}, {time}"
            : $"{local.ToString("d", culture)}, {time}";
    }

    private async void ReactToBubble(CompanionBubbleItemViewModel bubble, string emoji)
    {
        // A bubble the desktop has not confirmed may be gone once it does: it takes no reaction until then.
        if (!bubble.CanReact || bubble.MessageId is not { } messageId || ChatId == Guid.Empty || IsConfirmingTranscript)
            return;

        // A reaction belongs to the message and shows under its last bubble, as the PC shows it.
        var shown = Turns.SelectMany(static turn => turn.Items).OfType<CompanionBubbleItemViewModel>()
            .LastOrDefault(candidate => candidate.MessageId == messageId) ?? bubble;
        var chatId = ChatId;
        var previous = shown.Reaction;
        shown.ToggleReaction(emoji);
        RemoteCommandResult result;
        try
        {
            result = await _sink.SendCommandAsync(new RemoteCommand(RemoteProtocol.Actions.ReactToMessage)
                .With("chatId", chatId.ToString())
                .With("messageId", messageId)
                .With("emoji", emoji));
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Mobile] Reacting to a message failed: {ex}");
            result = new RemoteCommandResult { Error = Strings.Get("PcNoAnswer") };
        }

        if (!result.Ok)
        {
            shown.Reaction = previous;
            if (ChatId == chatId)
                ErrorText = result.Error ?? Strings.Get("PcNoAnswer");
        }
    }
}
