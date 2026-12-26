using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>
/// The app reads the phone's copy first (<see cref="PhoneCopy"/>) and the PC second. A chat shown from the copy can be
/// read, scrolled and drafted in; it is <see cref="MobileChatViewModel.IsConfirmingTranscript"/> until the PC answers for
/// it, and only then can anything be sent, answered or changed.
/// </summary>
public sealed partial class MobileShellViewModel
{
    /// <summary>Chats the user is likely to open next are read ahead, so they open at once and without the PC.</summary>
    internal const int RecentChatsReadAhead = 20;

    private static readonly TimeSpan ReadAheadDelay = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan ReadAheadPause = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan ScrollRest = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan ChatListStoreDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan QuietReconnect = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan QuietUpdate = TimeSpan.FromSeconds(1);

    /// <summary>A browser's storage can take seconds to fail. The PC is asked meanwhile, and the first answer shows.</summary>
    private static readonly TimeSpan CopyAnswerWait = TimeSpan.FromMilliseconds(300);

    private readonly PhoneCopy _copy;
    private bool _chatListMoved;
    private IDisposable? _chatListStore;
    private bool _answeredChatListFromCopy;
    private IDisposable? _readAheadDue;
    private CancellationTokenSource? _readAhead;
    private readonly HashSet<(Guid ChatId, string Stamp)> _readAheadDone = [];
    private IDisposable? _connectionSlowDue;
    private long _lastScroll;

    // ── Opening ──────────────────────────────────────────────────────────────────────────────

    /// <summary>Shows the PC's lists and catalogs as this phone last saw them, before the PC answers.</summary>
    private void ShowPhoneCopy()
    {
        if (!IsPaired || _copy.ReadSnapshot() is not { } snapshot)
            return;

        Client.RestoreCapabilities(snapshot.Capabilities);
        NotifyChatCapabilities();
        Chat.RefreshInteractiveCapabilities();
        Chat.RefreshReplyCapabilities();
        RestoreFilterPreference();
        // The pairing may have received a rename after the last full snapshot was cached.
        if (HostName.Length == 0 && snapshot.HostName.Length > 0)
            HostName = snapshot.HostName;
        Chat.ApplyRemoteProtocolVersion(snapshot.ProtocolVersion);
        ShowSnapshot(snapshot, new SnapshotParts(snapshot.Chats, true, snapshot.Library, true, snapshot.Settings, true));
    }

    /// <summary>
    /// Shows a chat from the phone's copy until the PC confirms it, and returns what it showed. Null when the phone
    /// doesn't have it, or another chat was opened meanwhile.
    /// </summary>
    private async Task<RemoteTranscript?> ShowChatFromCopyAsync(Guid chatId)
    {
        var surface = _transcriptSurfaceGeneration;
        // Someone who was reading earlier messages returns to that page, not to the newest ones.
        var window = _resumePosition is { WasLatestWindow: false } && _resumeTranscriptEnd is { } end
            ? await _copy.ReadPageAsync(chatId, end)
            : await _copy.ReadLatestAsync(chatId);
        if (window is null || surface != _transcriptSurfaceGeneration || Chat.ChatId != chatId || !Chat.IsInitialLoading)
            return null;

        if (_resumePosition is { } position && _resumeTranscriptEnd is not null)
        {
            _resumePosition = position with { EndMessageIndex = window.WindowEndMessageIndex };
            _resumeTranscriptEnd = null;
        }
        Chat.ShowFromCopy(window);
        // A chat older than the list names itself.
        if (FindKnownChat(chatId) is null && window.Title.Length > 0)
            Chat.Title = window.Title;
        return window;
    }

    /// <summary>The PC can't be reached: a chat still waiting for it shows what the phone has, or says it isn't here.</summary>
    private async Task SettleWithoutPcAsync()
    {
        if (!Chat.HasChat || !Chat.IsInitialLoading)
            return;

        var chatId = Chat.ChatId;
        var surface = _transcriptSurfaceGeneration;
        if (await _copy.ReadLatestAsync(chatId) is { } window)
        {
            if (surface == _transcriptSurfaceGeneration && Chat.IsInitialLoading)
            {
                ResetResumedTranscript();
                Chat.ShowFromCopy(window);
            }
        }
        else if (surface == _transcriptSurfaceGeneration && Chat.IsInitialLoading && !IsConnected)
        {
            Chat.WaitForPc();
        }
    }

    internal bool IsNetworkAvailable => _connection.IsNetworkAvailable;

    /// <summary>The open chat needs no PC to be shown, whether or not storage has answered with it yet.</summary>
    internal bool IsChatOnPhone => Chat.Turns.Count > 0 || _copy.Holds(Chat.ChatId);

    public string ChatWaitsForPcTitle => IsDesktopHub
        ? Strings.Get("NotificationWaiting", HostDisplayName)
        : Strings.Get("ChatNotOnPhoneTitle");

    public string ChatWaitsForPcText => Strings.Get("ChatNotOnPhoneText", HostDisplayName);

    /// <summary>The PC's word that a chat can't be read. That the PC can't be reached is the connection's to say.</summary>
    public bool ShowChatError => IsConnected && !string.IsNullOrEmpty(Chat.TranscriptErrorText);

    // ── Reading earlier messages without the PC ──────────────────────────────────────────────

    /// <summary>
    /// Whether earlier messages can be opened now: with the PC away, only the pages already read on this phone.
    /// </summary>
    public bool CanLoadEarlierActivity => Chat.CanNavigateTranscript
        && (!IsConnectionOffline || _copy.HoldsPage(Chat.ChatId, Chat.WindowStartMessageIndex));

    public string EarlierActivityNote => IsConnectionOffline && !CanLoadEarlierActivity
        ? Strings.Get("EarlierNeedsPc", HostDisplayName)
        : Chat.WindowSummary;

    private void NotifyEarlierActivity()
    {
        OnPropertyChanged(nameof(CanLoadEarlierActivity));
        OnPropertyChanged(nameof(EarlierActivityNote));
    }

    /// <summary>Opens a page the phone has while the PC is away; without a cursor, or without that page, the newest messages.</summary>
    private async Task ShowPageFromCopyAsync(int? beforeMessageIndex, TranscriptRefreshKind kind)
    {
        var chatId = Chat.ChatId;
        var surface = _transcriptSurfaceGeneration;
        var previousEnd = Chat.WindowEndMessageIndex;
        var page = beforeMessageIndex is { } before && _copy.HoldsPage(chatId, before)
            ? await _copy.ReadPageAsync(chatId, before)
            : kind == TranscriptRefreshKind.Earlier ? null : await _copy.ReadLatestAsync(chatId);
        if (page is null || surface != _transcriptSurfaceGeneration || IsConnected)
            return;

        ApplyTranscriptNavigation(kind, previousEnd, page);
        Chat.ShowFromCopy(page);
    }

    // ── Keeping the copy current ─────────────────────────────────────────────────────────────

    private RemoteChat? FindKnownChat(Guid chatId) =>
        ChatList.FindLoadedChat(chatId)
        ?? SearchChatList.FindLoadedChat(chatId)
        ?? (_adoptedChatSummary?.Id == chatId ? _adoptedChatSummary : null);

    private string? StampOf(Guid chatId) => FindKnownChat(chatId) is { } chat ? PhoneCopy.StampOf(chat) : null;

    /// <summary>Lumi no longer has the chat: neither does the phone.</summary>
    private void OnChatMissing(Guid chatId) => _copy.Remove(chatId);

    /// <summary>The PC's first page of all chats. One deleted while the phone was away is no longer on it.</summary>
    private void KeepListedChats(RemoteChatPage page) =>
        _copy.KeepListed(page.Groups.SelectMany(group => group.Chats).Select(chat => chat.Id).ToHashSet(), isWholeList: !page.HasMore);

    /// <summary>A live update moved the chat list on; it is stored as the phone shows it, a little later.</summary>
    private void OnChatListMoved()
    {
        _chatListMoved = true;
        _chatListStore ??= DispatcherTimer.RunOnce(StoreChatList, ChatListStoreDelay);
        QueueReadAhead();
    }

    private void StoreChatList()
    {
        _chatListStore?.Dispose();
        _chatListStore = null;
        // Any other list holds only some of the chats, or none for now; the last whole one stays.
        if (!_chatListMoved || !ChatList.IsWholeList)
            return;
        _chatListMoved = false;
        _copy.StoreChats(ChatList.CapturePage());
    }

    private void QueueReadAhead()
    {
        if (_copy.IsKept && IsLive && _isApplicationActive)
            _readAheadDue ??= DispatcherTimer.RunOnce(() =>
            {
                _readAheadDue = null;
                _ = ReadRecentChatsAheadAsync();
            }, ReadAheadDelay);
    }

    /// <summary>The user opened a chat: reading ahead gives way and goes on once it is shown.</summary>
    private void YieldReadAhead()
    {
        _readAheadDue?.Dispose();
        _readAheadDue = null;
        CancelSafely(_readAhead);
    }

    /// <summary>
    /// Reads the most recent chats the phone doesn't have as the list shows them, one at a time and only while nothing
    /// scrolls: in a browser both share a thread. A chat whose row didn't change isn't asked for at all, and of one that
    /// did, only its new rows travel.
    /// </summary>
    internal async Task ReadRecentChatsAheadAsync()
    {
        if (_readAhead is not null || !_copy.IsKept)
            return;

        using var request = CreateConnectionRequest();
        _readAhead = request;
        try
        {
            while (true)
            {
                while (Stopwatch.GetElapsedTime(_lastScroll) < ScrollRest)
                    await Task.Delay(ScrollRest, request.Token);
                if (NextChatToReadAhead() is not { } chat)
                    return;

                var stamp = PhoneCopy.StampOf(chat);
                var held = await _copy.ReadHeldAsync(chat.Id);
                var window = await Client.GetTranscriptAsync(
                    chat.Id,
                    beforeMessageIndex: null,
                    LatestWindowLimit,
                    held?.TranscriptVersion,
                    request.Token,
                    scoped: true,
                    knownStatusDetails: Chat.StatusDetailsVersion,
                    held: held);
                if (window is null && Client.State != RemoteLinkState.Connected)
                    return;

                _readAheadDone.Add((chat.Id, stamp));
                if (window is { IsUnchanged: true } && held is not null)
                    _copy.Confirm(held, stamp);
                else if (window is { IsUnchanged: false, IsLatestWindow: true } && window.ChatId == chat.Id)
                    _copy.Store(window, stamp, isAhead: true);
                await Task.Delay(ReadAheadPause, request.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // The user opened a chat, or the connection went; the next pause goes on from here.
        }
        finally
        {
            _readAhead = null;
        }
    }

    /// <summary>Something moves under the user's finger, or glides on after it.</summary>
    internal void NoteScrolling() => _lastScroll = Stopwatch.GetTimestamp();

    private RemoteChat? NextChatToReadAhead()
    {
        // The open chat comes first, and a reply in progress keeps the connection to itself.
        if (!IsLive || !_isApplicationActive || !ChatList.ShowsAllChats
            || Chat.IsLoading || Chat.IsWorking || Chat.HasChat && Chat.IsConfirmingTranscript)
            return null;

        return ChatList.LoadedChats
            .OrderByDescending(static chat => chat.UpdatedAt)
            .Take(RecentChatsReadAhead)
            .FirstOrDefault(chat => chat.Id != Chat.ChatId && chat is { MessageCount: > 0, IsRunning: false, IsSessionActive: false }
                && !_copy.IsCurrent(chat) && !_readAheadDone.Contains((chat.Id, PhoneCopy.StampOf(chat))));
    }

    private int LatestWindowLimit => Client.SupportsCompactTranscript
        ? RemoteProtocol.InitialCompactTranscriptWindowVisibleItemLimit
        : RemoteProtocol.InitialTranscriptWindowRawMessageLimit;

    /// <summary>
    /// The list's chats without the PC: filtered and searched among those the phone knows. Null when the PC answers, or
    /// this phone has no list.
    /// </summary>
    private RemoteChatPage? ReadChatPageFromCopy(int offset, string? query, Guid? projectId, RemoteChatFilter filter)
    {
        if (IsConnected || _copy.ReadChats() is not { } known)
            return null;

        _answeredChatListFromCopy = true;
        // Everything the phone knows fits the first answer.
        return offset > 0
            ? new RemoteChatPage { Offset = offset, ProjectId = projectId, Query = query?.Trim() }
            : LocalChatPages.Page(known, query, projectId, filter);
    }

    // ── The connection ───────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The PC hasn't answered for a few seconds. Until then a (re)connection goes unmentioned: the chats are there, and
    /// an app that announces every connection looks broken each time it opens.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowConnectionBanner))]
    private bool _isConnectionSlow;

    /// <summary>
    /// The chat on screen is the phone's copy, and the PC takes more than a moment to say what happened since. Unsaid, what
    /// it shows would pass for how the chat stands now.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowConnectionBanner), nameof(ConnectionBannerText))]
    private bool _isChatBehind;

    private async Task FollowConfirmationAsync()
    {
        IsChatBehind = false;
        if (!Chat.IsConfirmingTranscript)
            return;
        var surface = _transcriptSurfaceGeneration;
        try
        {
            await Task.Delay(QuietUpdate, _connection.Time, _lifetime.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        _post(() => IsChatBehind = surface == _transcriptSurfaceGeneration && Chat.IsConfirmingTranscript);
    }

    private void FollowConnection(bool restart = false)
    {
        if (restart || IsLive || !IsPaired)
        {
            _connectionSlowDue?.Dispose();
            _connectionSlowDue = null;
            IsConnectionSlow = false;
        }
        if (!IsLive && IsPaired && !IsConnectionSlow)
        {
            _connectionSlowDue ??= DispatcherTimer.RunOnce(() =>
            {
                _connectionSlowDue = null;
                IsConnectionSlow = !IsLive && IsPaired;
            }, QuietReconnect);
        }
    }

    /// <summary>The link came or went: the chat on screen changes what can be done in it, not what it shows.</summary>
    private void OnConnectionChanged(bool isConnected)
    {
        Chat.IsConnected = isConnected;
        FollowConnection();
        NotifyEarlierActivity();
        if (isConnected)
        {
            Chat.IsBeforeFirstConnection = false;
            // What couldn't be read without the PC is read again now.
            Chat.TranscriptErrorText = null;
        }
        OnPropertyChanged(nameof(ShowChatError));
        OnPropertyChanged(nameof(ShowsSetupsUpdateNote));
        if (!isConnected)
        {
            YieldReadAhead();
            // Without the PC the list is searched and filtered here, among the chats as they stood just now.
            StoreChatList();
        }
        SendFromNotificationWhenReady();
    }

    partial void OnIsHostReadyChanged(bool value) => FollowConnection();

    partial void OnIsConnectionOfflineChanged(bool value)
    {
        NotifyEarlierActivity();
        if (value)
            _ = SettleWithoutPcAsync();
    }

    // ── The user's choice ────────────────────────────────────────────────────────────────────

    /// <summary>The one offer to keep chats on this phone; Settings has the choice from then on.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack))]
    [NotifyPropertyChangedFor(nameof(CanDragDrawer))]
    [NotifyPropertyChangedFor(nameof(CanApplyWebAppUpdate))]
    private bool _isKeepChatsPromptOpen;

    public bool CanKeepChats => _store.PhoneCopyStore is not null;

    /// <summary>
    /// The user agreed to keep a copy of their chats on this phone. Turning it off removes the copy at once; what this
    /// run already shows stays on screen.
    /// </summary>
    public bool KeepsChats
    {
        get => _settings.KeepsChats;
        set
        {
            if (_settings.KeepsChats == value)
                return;

            _settings.KeepsChats = value;
            _settings.KeepChatsPromptAnswered = true;
            _store.Save(_settings);
            OnPropertyChanged();
            _ = ApplyKeepsChatsAsync(value);
        }
    }

    public string KeepChatsText => Strings.Get("KeepChatsText", HostDisplayName);

    public string KeepChatsHelp => Strings.Get("KeepChatsHelp", HostDisplayName);

    /// <summary>What the copy holds now, in Settings.</summary>
    public string StoredChatsSummary
    {
        get
        {
            var (chats, bytes) = _copy.Stored;
            var size = FilePreviewContent.FormatSize(bytes);
            return chats == 0 ? "" : chats == 1 ? Strings.Get("ChatsKeptOne", size) : Strings.Get("ChatsKeptMany", chats, size);
        }
    }

    private async Task ApplyKeepsChatsAsync(bool keeps)
    {
        if (!keeps)
        {
            YieldReadAhead();
            _readAheadDone.Clear();
            // The choice covers every computer.
            await ForgetChatsAsync(_settings.PairingTokens, keepInMemory: true);
            return;
        }

        await _copy.KeepAsync(_settings);
        StoreChatList();
        QueueReadAhead();
    }

    /// <summary>Removes the chats of these pairings from the phone, with the picture files made for showing them.</summary>
    private Task ForgetChatsAsync(IEnumerable<string> pairingTokens, bool keepInMemory = false)
    {
        LumiRemoteClient.DeletePictureFiles(pairingTokens);
        return _copy.ForgetAsync(keepInMemory, PhoneCopy.ScopesOf(_settings));
    }

    private bool CanOfferToKeepChats =>
        CanKeepChats && !_settings.KeepsChats && !_settings.KeepChatsPromptAnswered
        && !_notificationsSuggested && CanOfferSuggestion;

    [RelayCommand]
    private void KeepChats()
    {
        KeepsChats = true;
        IsKeepChatsPromptOpen = false;
    }

    [RelayCommand]
    private void DismissKeepChats() => IsKeepChatsPromptOpen = false;

    partial void OnIsKeepChatsPromptOpenChanged(bool value)
    {
        NotifyWebAppUpdateSafetyChanged();
        // A sheet dragged away is an answer too; one that went with its PC isn't.
        if (!value && IsPaired && !_settings.KeepChatsPromptAnswered)
        {
            _settings.KeepChatsPromptAnswered = true;
            _store.Save(_settings);
        }
    }
}
