using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Layout;
using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;
using Lumi.UI;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>
/// What is showing over the chat. The chat surface is always mounted underneath; pages for the
/// other places sit over it so returning to a chat never costs a transcript rebuild.
/// </summary>
public enum MobilePage
{
    /// <summary>Nothing on top: the conversation owns the screen.</summary>
    Chat,

    Library,

    Settings,

    /// <summary>Full-screen search, the way every mobile app does it.</summary>
    Search
}

/// <summary>
/// The desktop's places, in the order its bar lists them. Library is a desktop place for files the
/// phone does not browse, so the phone offers the other four.
/// </summary>
public enum MobilePlace
{
    Chats,
    Jobs,
    Customize,
    Settings
}

/// <summary>A Settings page. None is the list itself on a phone; a wide window shows a page beside it.</summary>
public enum SettingsSection
{
    None,
    Appearance,
    Connection,
    Notifications,
    About,
    ChatDefaults
}

public enum WebAppUpdateState
{
    Current,
    Downloading,
    Ready,
    Applying,
    Failed
}

/// <summary>A project the user can put the conversation into, straight from the drawer.</summary>
public sealed partial class ProjectPickViewModel : ObservableObject
{
    [ObservableProperty] private bool _isActive;

    public required Guid Id { get; init; }

    public required string Name { get; init; }
}

/// <summary>
/// The new-chat greeting split around the user's name, so the name can wear the accent as it does on
/// the desktop's launchpad. A greeting that does not contain the name stays whole in <see cref="Lead"/>.
/// </summary>
public sealed record WelcomeGreeting(string Lead, string Name, string Trail)
{
    public static WelcomeGreeting Split(string greeting, string? userName)
    {
        var name = userName?.Trim() ?? "";
        // The desktop inserts the name verbatim after the words of the greeting, so the last exact
        // match is the name rather than letters inside a word ("Ning" in "Good morning, Ning").
        var index = name.Length == 0 ? -1 : greeting.LastIndexOf(name, StringComparison.Ordinal);
        return index < 0
            ? new WelcomeGreeting(greeting, "", "")
            : new WelcomeGreeting(greeting[..index], name, greeting[(index + name.Length)..]);
    }
}


/// <summary>
/// Root view model: owns the transport, translates SSE frames into view-model state, and drives
/// adaptive navigation. Everything the phone renders hangs off this object.
/// </summary>
public sealed partial class MobileShellViewModel :
    ObservableObject,
    IRemoteCommandSink,
    IRemoteLibraryDetailSink,
    IRemoteCatalogRefreshSink,
    IRemoteChatPageSink,
    IRemoteActivityDetailSink,
    IRemoteMarkdownImageSink,
    IRemoteFileSuggestionSink,
    IAsyncDisposable
{
    private readonly IMobileSettingsStore _store;
    private readonly Action? _reloadWebApp = MobilePlatformServices.HostEnvironment.ReloadWebApp;
    private readonly Action? _signInToGateway = MobilePlatformServices.HostEnvironment.SignInToGateway;
    private readonly Action? _applyWebAppUpdate = MobilePlatformServices.HostEnvironment.ApplyWebAppUpdate;
    private readonly Action? _checkWebAppUpdate = MobilePlatformServices.HostEnvironment.CheckWebAppUpdate;
    private readonly MobileConnectionSettings _settings;
    private readonly Action<Action> _post;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly RemoteConnectionSupervisor _connection;
    private CancellationTokenSource _connectionLifetime = new();
    // User actions (send, stop, answers, uploads) belong to the paired PC, not to the foreground
    // stream: leaving the app must not abandon a message the user already sent.
    private CancellationTokenSource _hostLifetime = new();
    private long _connectionGeneration;
    private readonly SemaphoreSlim _snapshotRefreshGate = new(1, 1);
    private readonly SemaphoreSlim _sendReconciliationGate = new(1, 1);
    private long _sendReconciliationVersion;
    private IReadOnlyList<Guid> _sendReconciliationCandidates = [];
    private readonly SemaphoreSlim _startGate = new(1, 1);
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private long _snapshotRefreshVersion;
    private long _subscriptionGeneration;
    private long _lifecycleGeneration;
    private Task _backgroundSubscriptionUpdate = Task.CompletedTask;
    private bool _isApplicationActive = true;
    private MobilePage _lastObservedPage = MobilePage.Chat;
    private readonly Stack<PageNavigation> _pageHistory = new();
    private bool _chatActivationOwnsSubscription;
    private int _commandsInFlight;

    private readonly object _transcriptRefreshSync = new();
    private readonly Stack<int> _newerTranscriptCursors = new();
    private readonly Dictionary<Guid, int> _readWatermarks = [];
    // Null for a background refresh, Empty until a deliberate reopen sees its mark.
    private Guid? _mobileUnreadToAcknowledge;
    private TranscriptRefreshRequest? _pendingTranscriptRefresh;
    private TranscriptRefreshRequest? _activeTranscriptRefreshRequest;
    private TranscriptRefreshRequest? _applyingTranscriptRefreshRequest;
    private CancellationTokenSource? _activeTranscriptRefreshCts;
    private Task? _transcriptRefreshLoop;
    private long _transcriptRequestVersion;
    private long _transcriptSurfaceGeneration;
    private bool _hasDeferredNewerActivity;
    private bool _canAdoptDesktopActiveChat = true;
    // An open reads its chat while its event subscription is on its way: the surface whose reads precede the
    // subscription, and the surface owed a confirming read once those reads are done, with the transcript version
    // the desktop reported when the subscription reached it. Confirmed by that version, the surface still marking
    // the chat read.
    private long? _earlyReadSurface;
    private long? _confirmAfterEarlyRead;
    private string? _confirmAfterEarlyReadVersion;
    private long? _earlyReadMarkSurface;

    // Streaming deltas that arrived while their row was missing or a transcript fetch was in
    // flight. They are replayed once that transcript lands instead of each forcing another fetch.
    private const int MaxHeldDeltas = 512;
    private static readonly TimeSpan ConfirmRetryDelay = TimeSpan.FromSeconds(4);
    private readonly List<HeldDelta> _heldDeltas = [];
    private long _heldDeltaSequence;

    private sealed record HeldDelta(long Sequence, RemoteStreamDelta Delta);

    internal int BootstrapSnapshotCount { get; private set; }

    private enum TranscriptRefreshKind
    {
        Refresh,
        Restore,
        Earlier,
        Newer,
        Latest,

        /// <summary>The older page on screen, shown from the phone's copy, asked for again.</summary>
        Page
    }

    private enum SnapshotSource
    {
        ManualRefresh,
        Bootstrap,
        CatalogEvent
    }

    // PrecedesSubscription: made while the open's event subscription was still on its way. It shows the chat, but
    // only a read made after the subscription, or the version the desktop reported with it, can confirm the chat or
    // mark it read.
    // Stamp: the chat's row when the read was asked for, so the phone's copy says which state of the chat it is.
    private sealed record TranscriptRefreshRequest(
        Guid ChatId,
        int? BeforeMessageIndex,
        int PreviousWindowEndMessageIndex,
        TranscriptRefreshKind Kind,
        long SurfaceGeneration,
        long Version,
        long StatusVersion,
        long CopilotUsageVersion,
        string? KnownVersion,
        string? KnownStatusDetails,
        string? Stamp,
        bool PrecedesSubscription = false)
    {
        public bool IsNavigation =>
            Kind is TranscriptRefreshKind.Restore
                or TranscriptRefreshKind.Earlier
                or TranscriptRefreshKind.Newer
                or TranscriptRefreshKind.Latest
                or TranscriptRefreshKind.Page;
    }

    /// <summary>True while the phone's link to the desktop is live.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLive))]
    [NotifyPropertyChangedFor(nameof(ShowConnectionBanner))]
    [NotifyPropertyChangedFor(nameof(ConnectionBannerText))]
    [NotifyPropertyChangedFor(nameof(ConnectionStateLabel))]
    [NotifyPropertyChangedFor(nameof(CanEditChatDefaults))]
    [NotifyPropertyChangedFor(nameof(CanEditMyLumi))]
    [NotifyCanExecuteChangedFor(nameof(PauseAllChatsCommand), nameof(ResumeAllChatsCommand), nameof(MarkAllChatsReadCommand))]
    private bool _isConnected;

    /// <summary>
    /// True when the *desktop* reports its own Copilot session is ready. This is a different fact
    /// from <see cref="IsConnected"/> (the phone-to-desktop link) and must never be merged into it.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLive))]
    [NotifyPropertyChangedFor(nameof(ShowConnectionBanner))]
    [NotifyPropertyChangedFor(nameof(ConnectionBannerText))]
    [NotifyPropertyChangedFor(nameof(ConnectionStateLabel))]
    private bool _isHostReady;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowConnectionBanner))]
    [NotifyPropertyChangedFor(nameof(CanGoBack))]
    [NotifyPropertyChangedFor(nameof(ShowMenuButton))]
    [NotifyPropertyChangedFor(nameof(ShowHeaderNewChat))]
    [NotifyPropertyChangedFor(nameof(ShowBackToChats))]
    [NotifyPropertyChangedFor(nameof(HasOtherComputers))]
    [NotifyPropertyChangedFor(nameof(CanManageOpenChat))]
    [NotifyPropertyChangedFor(nameof(ShowOpenChatReadStateAction))]
    [NotifyPropertyChangedFor(nameof(CanChangeProjectScope))]
    [NotifyPropertyChangedFor(nameof(CanApplyWebAppUpdate))]
    [NotifyCanExecuteChangedFor(nameof(ApplyWebAppUpdateCommand))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmWebAppUpdateCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenProjectPickerCommand))]
    private bool _isPaired;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionBannerText))]
    [NotifyPropertyChangedFor(nameof(ChatWaitsForPcTitle))]
    [NotifyPropertyChangedFor(nameof(ChatWaitsForPcText))]
    [NotifyPropertyChangedFor(nameof(KeepChatsText))]
    [NotifyPropertyChangedFor(nameof(KeepChatsHelp))]
    private string _hostName = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionBannerText))]
    private string? _connectionMessage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionBannerText))]
    [NotifyPropertyChangedFor(nameof(ConnectionStateLabel))]
    [NotifyPropertyChangedFor(nameof(ShowConnectionBanner))]
    [NotifyPropertyChangedFor(nameof(ShowGatewaySignInAction))]
    [NotifyPropertyChangedFor(nameof(ShowWebAppUpdateBanner))]
    [NotifyPropertyChangedFor(nameof(ShowRetryConnectionAction))]
    private bool _isGatewaySignInRequired;

    [ObservableProperty] private MobileLayoutState _layout = MobileLayoutState.From(390, 844);
    [ObservableProperty] private ThemePreference _theme = ThemePreference.System;
    [ObservableProperty] private bool _sendWithEnter;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEnglishLanguage))]
    [NotifyPropertyChangedFor(nameof(IsHebrewLanguage))]
    [NotifyPropertyChangedFor(nameof(SelectedLanguageName))]
    [NotifyPropertyChangedFor(nameof(LanguageRestartRequired))]
    private string _language = "";
    [ObservableProperty] private string _userName = "";

    /// <summary>The page stacked over the conversation, if any.</summary>
    [ObservableProperty] private MobilePage _page = MobilePage.Chat;

    /// <summary>
    /// Overlay navigation state. Expanded layouts use the remembered sidebar preference instead.
    /// </summary>
    [ObservableProperty] private bool _isDrawerOpen;

    /// <summary>User collapsed the docked sidebar to give the conversation the full width.</summary>
    [ObservableProperty] private bool _isSidebarCollapsed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNavigationCoveringContent))]
    private bool _isDrawerPresented;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNavigationCoveringContent))]
    [NotifyPropertyChangedFor(nameof(IsPaneMoving))]
    private bool _isDrawerMoving;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanApplyWebAppUpdate))]
    [NotifyCanExecuteChangedFor(nameof(ApplyWebAppUpdateCommand))]
    private bool _isModalSheetPresented;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack))]
    [NotifyPropertyChangedFor(nameof(CanDragDrawer))]
    [NotifyPropertyChangedFor(nameof(CanApplyWebAppUpdate))]
    [NotifyPropertyChangedFor(nameof(IsProjectSheetOpen))]
    [NotifyCanExecuteChangedFor(nameof(ApplyWebAppUpdateCommand))]
    private bool _isProjectPickerOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWebAppUpdateBanner))]
    [NotifyPropertyChangedFor(nameof(WebAppUpdateTitle))]
    [NotifyPropertyChangedFor(nameof(WebAppUpdateMessage))]
    [NotifyPropertyChangedFor(nameof(IsWebAppUpdating))]
    [NotifyPropertyChangedFor(nameof(ShowApplyWebAppUpdateAction))]
    [NotifyPropertyChangedFor(nameof(ShowCheckWebAppUpdateAction))]
    [NotifyCanExecuteChangedFor(nameof(ApplyWebAppUpdateCommand))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmWebAppUpdateCommand))]
    private WebAppUpdateState _webAppUpdateState;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack))]
    [NotifyPropertyChangedFor(nameof(CanApplyWebAppUpdate))]
    [NotifyPropertyChangedFor(nameof(ShowApplyWebAppUpdateAction))]
    [NotifyCanExecuteChangedFor(nameof(ApplyWebAppUpdateCommand))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmWebAppUpdateCommand))]
    private bool _isWebAppUpdateConfirmationOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanApplyWebAppUpdate))]
    private bool _isWebAppUpdateRequested;

    public MobileShellViewModel(
        LumiRemoteClient? client = null,
        ILumiDiscoveryClient? discovery = null,
        IMobileSettingsStore? store = null,
        Action<Action>? post = null,
        RemoteConnectionOptions? connection = null)
        : this(client, discovery, store, post, connection, copy: null)
    {
    }

    /// <param name="copy">
    /// The phone's copy, already opened. A host whose storage answers only later opens it before the app starts;
    /// otherwise it is read here.
    /// </param>
    /// <param name="hub">What switches this session to another computer, in the desktop and Android apps.</param>
    internal MobileShellViewModel(
        LumiRemoteClient? client,
        ILumiDiscoveryClient? discovery,
        IMobileSettingsStore? store,
        Action<Action>? post,
        RemoteConnectionOptions? connection,
        PhoneCopy? copy,
        HubViewModel? hub = null)
    {
        _store = store ?? new MobileSettingsStore();
        _settings = _store.Load();
        _copy = copy ?? PhoneCopy.OpenAsync(_store, _settings).GetAwaiter().GetResult();
        Hub = hub;
        _showDrawerInbox = IsDesktopHub;
        if (!IsDesktopHub)
            Strings.Load(_settings.Language);
        _language = Strings.Language;
        ChatScopeTitle = ChatScopeDescription = Strings.Get("AllChats");
        _sendWithEnter = _settings.SendWithEnter;
        _post = post ?? (action => Dispatcher.UIThread.Post(action));

        Client = client ?? new LumiRemoteClient(_settings.DeviceId, _settings.DeviceName);
        Discovery = discovery ?? new LumiDiscoveryClient();
        _connection = new RemoteConnectionSupervisor(connection);
        Client.ReconnectPolicy = _connection;
        Client.KnownSnapshotSections = () => _copy.KnownSections;
        Client.Pictures = _copy;
        Client.ChatMissing += OnChatMissing;
        _copy.StoredChanged += () => _post(() => OnPropertyChanged(nameof(StoredChatsSummary)));
        _connection.OfflineChanged += () => _post(() =>
        {
            IsConnectionOffline = _connection.IsOffline || Client.State == RemoteLinkState.Offline;
            RetryConnectionCommand.NotifyCanExecuteChanged();
        });
        _connection.NetworkRestored += OnNetworkRestored;

        Theme = Enum.TryParse<ThemePreference>(_settings.Theme, ignoreCase: true, out var theme) ? theme : ThemePreference.System;
        LoadAppearance();

        ChatList = new ChatListViewModel(this, showCompanionShortcut: true);
        SearchChatList = new ChatListViewModel(this);
        Chat = new MobileChatViewModel(this, _post);
        Library = new LibraryViewModel(this);
        Launchpad = new LaunchpadViewModel(this);
        Launchpad.PropertyChanged += OnLaunchpadChanged;
        Launchpad.Editor.PropertyChanged += OnLaunchpadChanged;
        Connect = new ConnectViewModel(
            Client,
            Discovery,
            OnPairedAsync,
            MobilePlatformServices.HostEnvironment);
        Connect.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ConnectViewModel.Step))
                OnPropertyChanged(nameof(CanGoBack));
        };
        IsSidebarCollapsed = _settings.IsSidebarCollapsed;

        ChatList.ChatActivated += OnChatActivated;
        ChatList.ChatRemoved += OnChatRemoved;
        ChatList.InboxReceived += inbox => DrawerInbox = new ChatInbox(inbox, InboxName, OpenWaitingChat);
        ChatList.Rebuilt += RefreshOpenChatFamily;

        ChatList.Rebuilt += () => OnPropertyChanged(nameof(ShowConnectionBanner));
        SearchChatList.ChatActivated += OnSearchResultActivated;
        Client.StreamFrameReceived += OnFrameReceived;
        Client.StateChanged += OnClientStateChanged;

        // The details sheet keeps the chat identity; the header binds to the live model directly.
        Chat.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MobileChatViewModel.HasChat)
                or nameof(MobileChatViewModel.Title))
            {
                OnPropertyChanged(nameof(HeaderTitle));
                OnPropertyChanged(nameof(ChatDetailsTitle));
            }
            if (e.PropertyName is nameof(MobileChatViewModel.HasChat)
                or nameof(MobileChatViewModel.ChatId))
            {
                OnPropertyChanged(nameof(CanManageOpenChat));
                OnPropertyChanged(nameof(CanGoBack));
                OnPropertyChanged(nameof(ShowsSetupsUpdateNote));
                RefreshOpenChatFamily();
            }
            if (e.PropertyName is nameof(MobileChatViewModel.HasBackgroundActivity))
                OnPropertyChanged(nameof(ShowRunningPill));
            if (e.PropertyName is nameof(MobileChatViewModel.HasEarlierMessages))
                OnPropertyChanged(nameof(SubChatOrigin));
            if (e.PropertyName is nameof(MobileChatViewModel.ChatId) or nameof(MobileChatViewModel.HasUnreadMessages))
                OnPropertyChanged(nameof(ShowOpenChatReadStateAction));
            if (e.PropertyName is nameof(MobileChatViewModel.ProjectName)
                or nameof(MobileChatViewModel.ProjectValue)
                or nameof(MobileChatViewModel.AgentName)
                or nameof(MobileChatViewModel.AgentGlyph))
            {
                OnPropertyChanged(nameof(ChatHeaderMark));
                OnPropertyChanged(nameof(HasChatHeaderMark));
            }
            if (e.PropertyName is nameof(MobileChatViewModel.IsRunSettingsSheetOpen))
            {
                OnPropertyChanged(nameof(CanPinOpenChat));
                OnPropertyChanged(nameof(OpenChatPinLabel));
                OnPropertyChanged(nameof(CanStartSubChatFromOpenChat));
                RefreshOpenChatFamily();
            }
            if (e.PropertyName is nameof(MobileChatViewModel.HasChat)
                or nameof(MobileChatViewModel.IsWorking)
                or nameof(MobileChatViewModel.IsLoading)
                or nameof(MobileChatViewModel.CanChangeProjectSelection))
                Launchpad.NotifyCanSelect();
            if (e.PropertyName is nameof(MobileChatViewModel.IsLoading)
                or nameof(MobileChatViewModel.IsConfirmingTranscript)
                or nameof(MobileChatViewModel.ChatId)
                or nameof(MobileChatViewModel.PromptText))
                SendFromNotificationWhenReady();
            if (e.PropertyName is nameof(MobileChatViewModel.IsConfirmingTranscript))
                _ = FollowConfirmationAsync();
            // The names follow their ids (a project picked in the composer gets its name second), and the draft's chip shows them.
            if (e.PropertyName is nameof(MobileChatViewModel.ProjectValue)
                or nameof(MobileChatViewModel.ProjectName)
                or nameof(MobileChatViewModel.AgentValue)
                or nameof(MobileChatViewModel.AgentName)
                or nameof(MobileChatViewModel.AgentGlyph)
                or nameof(MobileChatViewModel.Model)
                or nameof(MobileChatViewModel.Quality)
                or nameof(MobileChatViewModel.UseWorktree)
                or nameof(MobileChatViewModel.ChatId))
                Launchpad.RefreshActiveSetup();
            if (e.PropertyName is nameof(MobileChatViewModel.ProjectValue))
                Launchpad.RefreshScope();
            if (e.PropertyName is nameof(MobileChatViewModel.Starters) && !Launchpad.IsSupported)
                Launchpad.RefreshSuggestions();

            if (e.PropertyName is nameof(MobileChatViewModel.IsEmpty) or nameof(MobileChatViewModel.HasChat))
                OnPropertyChanged(nameof(IsWelcomeVisible));

            if (e.PropertyName is nameof(MobileChatViewModel.TranscriptErrorText))
                OnPropertyChanged(nameof(ShowChatError));

            if (e.PropertyName is nameof(MobileChatViewModel.CanNavigateTranscript)
                or nameof(MobileChatViewModel.WindowSummary))
                NotifyEarlierActivity();

            if (e.PropertyName is nameof(MobileChatViewModel.IsCompanion))
                OnPropertyChanged(nameof(ShowsMyLumiChatState));

            if (e.PropertyName is nameof(MobileChatViewModel.HasOpenSheet))
            {
                OnPropertyChanged(nameof(CanGoBack));
                OnPropertyChanged(nameof(CanDragDrawer));
            }

            if (e.PropertyName is nameof(MobileChatViewModel.HasSidePanelOpen))
                OnSidePanelChanged();

            if (e.PropertyName is nameof(MobileChatViewModel.HasPreview))
                OnFilePreviewChanged();

            if (e.PropertyName is nameof(MobileChatViewModel.HasUnsentWork)
                or nameof(MobileChatViewModel.HasOpenSheet)
                or nameof(MobileChatViewModel.CanChooseWorktree))
            {
                NotifyWebAppUpdateSafetyChanged();
            }

            if (e.PropertyName is nameof(MobileChatViewModel.IsLatestWindow) or nameof(MobileChatViewModel.OpenWork))
                QueueSubscriptionUpdate();

            if (e.PropertyName is nameof(MobileChatViewModel.IsBusy)
                or nameof(MobileChatViewModel.IsStreaming))
            {
                var isRunning = Chat.IsBusy || Chat.IsStreaming;
                ChatList.SetRunning(Chat.ChatId, isRunning);
                SearchChatList.SetRunning(Chat.ChatId, isRunning);
            }

            if (e.PropertyName == nameof(MobileChatViewModel.IsSessionActive))
            {
                ChatList.SetSessionActive(Chat.ChatId, Chat.IsSessionActive);
                SearchChatList.SetSessionActive(Chat.ChatId, Chat.IsSessionActive);
            }

            if (e.PropertyName == nameof(MobileChatViewModel.IsAwaitingInput))
            {
                var replyAwaitsInput = ChatList.FindLoadedChat(Chat.ChatId)?.ReplyAwaitsInput == true;
                ChatList.SetAwaitingUser(Chat.ChatId, Chat.IsAwaitingInput, replyAwaitsInput);
                SearchChatList.SetAwaitingUser(Chat.ChatId, Chat.IsAwaitingInput, replyAwaitsInput);
            }

            if (e.PropertyName is nameof(MobileChatViewModel.ChatId))
            {
                SearchChatList.SelectedChatId = Chat.ChatId;
                QueueSubscriptionUpdate();
            }
            // Unsent work includes an Edit's copy waiting on the PC, which the web app keeps across a reload.
            if (e.PropertyName is nameof(MobileChatViewModel.ChatId) or nameof(MobileChatViewModel.PromptText)
                or nameof(MobileChatViewModel.HasUnsentWork))
                QueueResumeSave();

        };

        Library.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(LibraryViewModel.HasOpenSurface))
            {
                OnPropertyChanged(nameof(CanGoBack));
                OnPropertyChanged(nameof(CanDragDrawer));
            }
            if (e.PropertyName is nameof(LibraryViewModel.HasOpenSurface)
                or nameof(LibraryViewModel.HasUnsavedChanges)
                or nameof(LibraryViewModel.IsSaving)
                or nameof(LibraryViewModel.IsActionBusy))
            {
                NotifyWebAppUpdateSafetyChanged();
            }
        };

        // Typing into the empty launch surface makes the desktop create a chat; adopt it so the
        // reply streams into the transcript the user is already looking at, and replay anything
        // they configured before the chat existed.
        Chat.ChatCreated += (chatId, blankGeneration) => _post(() =>
        {
            if (!Chat.TryAdoptCreatedChat(chatId, blankGeneration))
                return;

            ChatList.SelectedChatId = chatId;
            PromoteActiveChat(chatId, LatestUserPreview(), isNewChat: true);
            ChatList.SetRunning(chatId, Chat.IsBusy || Chat.IsStreaming);
            if (FollowsChatList)
                _ = ChatList.RefreshFromServerAsync();
            QueueSubscriptionUpdate();
            _ = Chat.FlushPendingConfigurationAsync();
            _ = RefreshTranscriptAsync();
        });
        Chat.ChatActivitySubmitted += (chatId, preview) =>
            _post(() => PromoteActiveChat(chatId, preview));
        Chat.MessageEditAccepted += chatId => _post(() =>
        {
            if (Chat.ChatId == chatId)
                ReturnToLatestCommand.Execute(null);
        });
        Chat.LinkedChatOpenRequested += (chatId, title) => _post(() => OpenChatFromNotification(chatId, title));
        Chat.JobRequested += name => _post(() =>
        {
            var chatId = Chat.ChatId;
            SelectPlace(MobilePlace.Jobs);
            Library.OpenJob(name, chatId);
        });
        Chat.ChatActivitySubmissionFailed += _failedChatId =>
            _post(() =>
            {
                _ = ChatList.RefreshFromServerAsync();
            });
        Chat.SendCommand.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Chat.SendCommand.IsRunning) && !Chat.SendCommand.IsRunning)
                _post(() =>
                {
                    QueueSubscriptionUpdate();
                    _ = ReconcilePendingSendsAsync();
                });
        };

        Library.CloseRequested += GoBack;
        Library.ScopeChanged += () =>
        {
            if (Page == MobilePage.Library)
                NotifyPlaceChanged();
            QueueResumeSave();
        };
        // A job's page opens the chat it runs in, as the desktop's job page does.
        Library.ChatRequested += (chatId, title) =>
        {
            Library.CloseViewCommand.Execute(null);
            OnChatActivated(chatId, title, null);
        };

        if (_settings is { BaseUrl.Length: > 0, Token.Length: > 0 })
        {
            Client.Configure(_settings.BaseUrl, _settings.Token, _settings.HostId);
            HostName = _settings.HostName;
            IsPaired = true;
        }

        ComputerPicker = Hub is not null ? IsDesktopHub ? null : Hub
            : _openComputerWebApp is null ? null
            : WebHubViewModel.TryCreate(this, MobilePlatformServices.HostEnvironment.FixedBaseUrl);

        InitializeNotifications();
    }

    public LumiRemoteClient Client { get; }
    public bool SupportsInteractiveResponses => Client.SupportsInteractiveResponses;
    public bool SupportsModelPins => Client.SupportsModelPins;
    public bool SupportsMessageEditing => Client.SupportsMessageEditing;
    public bool SupportsRunOptions => Client.SupportsRunOptions;
    public bool SupportsChatReferences => Client.SupportsChatReferences;
    public bool SupportsRepliesAndComments => Client.SupportsRepliesAndComments;

    public ILumiDiscoveryClient Discovery { get; }

    public ConnectViewModel Connect { get; }

    public ChatListViewModel ChatList { get; }

    public ChatListViewModel SearchChatList { get; }

    public MobileChatViewModel Chat { get; }

    public LibraryViewModel Library { get; }

    /// <summary>Projects the user can put the conversation into, straight from the drawer.</summary>
    public ObservableCollection<ProjectPickViewModel> Projects { get; } = [];

    public bool HasProjects => Projects.Count > 0;

    // ── Chat action sheet ────────────────────────────────────────────────────────────────────

    private long _chatActionsVersion;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack))]
    [NotifyPropertyChangedFor(nameof(CanDragDrawer))]
    [NotifyPropertyChangedFor(nameof(CanApplyWebAppUpdate))]
    [NotifyCanExecuteChangedFor(nameof(ApplyWebAppUpdateCommand))]
    private bool _isChatActionsOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanManageActionChat))]
    [NotifyPropertyChangedFor(nameof(CanStartSubChatFromActionChat))]
    [NotifyPropertyChangedFor(nameof(CanPromoteActionChat))]
    [NotifyPropertyChangedFor(nameof(CanPinActionChat))]
    [NotifyPropertyChangedFor(nameof(ShowsRenameActionChat))]
    [NotifyCanExecuteChangedFor(nameof(PinActionChatCommand))]
    [NotifyCanExecuteChangedFor(nameof(SetActionChatReadStateCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteActionChatCommand))]
    [NotifyCanExecuteChangedFor(nameof(RenameActionChatCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartSubChatFromActionChatCommand))]
    [NotifyCanExecuteChangedFor(nameof(PromoteActionChatCommand))]
    private ChatListItemViewModel? _actionChat;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowChatActionList))]
    [NotifyPropertyChangedFor(nameof(ChatActionsTitle))]
    [NotifyPropertyChangedFor(nameof(CanApplyWebAppUpdate))]
    [NotifyCanExecuteChangedFor(nameof(ApplyWebAppUpdateCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveChatNameCommand))]
    private bool _isRenamingChat;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowChatActionList))]
    [NotifyPropertyChangedFor(nameof(ChatActionsTitle))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmDeleteActionChatCommand))]
    private bool _isConfirmingChatDelete;

    /// <summary>What the delete confirmation says goes with the chat: a parent's sub-chats, as many as it counted.</summary>
    [ObservableProperty] private string _chatDeleteWarning = "";

    /// <summary>The sub-chats <see cref="ChatDeleteWarning"/> counted, which the delete asks the PC to take.</summary>
    private int _confirmedSubChatCount;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveChatNameCommand))]
    private string _chatNameDraft = "";

    [ObservableProperty] private string? _chatActionError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanManageActionChat))]
    [NotifyCanExecuteChangedFor(nameof(PinActionChatCommand))]
    [NotifyCanExecuteChangedFor(nameof(SetActionChatReadStateCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteActionChatCommand))]
    [NotifyCanExecuteChangedFor(nameof(RenameActionChatCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveChatNameCommand))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmDeleteActionChatCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartSubChatFromActionChatCommand))]
    [NotifyCanExecuteChangedFor(nameof(PromoteActionChatCommand))]
    [NotifyPropertyChangedFor(nameof(CanApplyWebAppUpdate))]
    [NotifyCanExecuteChangedFor(nameof(ApplyWebAppUpdateCommand))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmWebAppUpdateCommand))]
    private bool _isChatActionBusy;

    public string ActionChatTitle => ActionChat?.Title ?? "";

    public string PinActionLabel => Strings.Get(ActionChat?.IsPinned == true ? "UnpinChat" : "PinChat");

    public string ChatActionsTitle => Strings.Get(IsRenamingChat ? "RenameChat"
        : IsConfirmingChatDelete ? "DeleteChatQuestion" : "ChatActions");

    public bool ShowChatActionList => !IsRenamingChat && !IsConfirmingChatDelete;

    public bool CanManageActionChat => ActionChat is not null && !IsChatActionBusy;

    public bool ShowsRenameActionChat => ActionChat is { IsCompanion: false };

    private bool CanRenameActionChat => ShowsRenameActionChat && !IsChatActionBusy;

    private bool CanSaveChatName => CanManageActionChat && IsRenamingChat
        && !string.IsNullOrWhiteSpace(ChatNameDraft);

    private bool CanConfirmChatDelete => CanManageActionChat && IsConfirmingChatDelete;

    [RelayCommand]
    private void OpenChatActions(ChatListItemViewModel? chat)
    {
        if (chat is null)
            return;

        _chatActionsVersion++;
        ActionChat = chat;
        CancelChatAction();
        IsChatActionsOpen = true;
    }

    [RelayCommand]
    private void CloseChatActions() => IsChatActionsOpen = false;

    [RelayCommand(CanExecute = nameof(CanManageActionChat))]
    private async Task PinActionChatAsync()
    {
        if (ActionChat is not { } chat)
            return;

        if (await RunChatActionAsync(new RemoteCommand(RemoteProtocol.Actions.PinChat)
                .With("chatId", chat.Id.ToString()).With("pinned", (!chat.IsPinned).ToString())))
        {
            IsChatActionsOpen = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanManageActionChat))]
    private async Task SetActionChatReadStateAsync()
    {
        if (!SupportsChatReadState || !IsConnected || ActionChat is not { } chat)
            return;

        if (await RunChatActionAsync(BuildReadStateCommand(chat.Id, !chat.HasUnreadMessages), readStateChatId: chat.Id))
            IsChatActionsOpen = false;
    }

    [RelayCommand(CanExecute = nameof(CanManageActionChat))]
    private void DeleteActionChat()
    {
        ChatActionError = null;
        CountWhatDeleteTakes();
        IsConfirmingChatDelete = true;
    }

    /// <summary>
    /// Counts the sub-chats deleting the chat takes now (<paramref name="subChatCount"/> when the PC said, else the
    /// row's), and says so. Live updates don't change what an open confirmation says: the delete takes what the user
    /// read, and a sub-chat started since has the PC refuse it.
    /// </summary>
    private void CountWhatDeleteTakes(int? subChatCount = null)
    {
        _confirmedSubChatCount = subChatCount ?? ActionChat?.SubChatCount ?? 0;
        ChatDeleteWarning = _confirmedSubChatCount switch
        {
            <= 0 => Strings.Get("DeleteChatWarning"),
            1 => Strings.Get("DeleteChatWithSubChatWarning"),
            var count => Strings.Get("DeleteChatWithSubChatsWarning", count)
        };
    }

    [RelayCommand(CanExecute = nameof(CanConfirmChatDelete))]
    private async Task ConfirmDeleteActionChatAsync()
    {
        if (ActionChat is not { } chat)
            return;

        var command = new RemoteCommand(RemoteProtocol.Actions.DeleteChat).With("chatId", chat.Id.ToString());
        // A parent goes with the sub-chats the confirmation counted, none included; the PC refuses if they changed.
        if (SupportsSubChats)
            command.With("subChatCount", _confirmedSubChatCount.ToString(CultureInfo.InvariantCulture));
        if (await SendChatActionAsync(command) is not { } result)
            return;
        if (!result.Ok)
        {
            // Beside the error, the confirmation says what the PC holds now, though the list may not show it yet:
            // confirming again deletes that.
            CountWhatDeleteTakes(result.SubChatCount);
            return;
        }

        IsChatActionsOpen = false;
        // The PC names each chat it deleted, a parent's sub-chats with it (one from before sub-chats, only the chat).
        // A list that is not on screen hears of the deletion only when it reloads, so the open chat leaves at once,
        // as on the desktop, and a single pane returns to the list.
        List<Guid> removed = result.RemovedChatIds is { Count: > 0 } ids ? ids : [chat.Id];
        var wasOpen = removed.Contains(Chat.ChatId);
        foreach (var removedChatId in removed)
            OnChatRemoved(removedChatId);
        if (wasOpen && !CanDockDrawer)
            ShowHome();
    }

    [RelayCommand(CanExecute = nameof(CanRenameActionChat))]
    private void RenameActionChat()
    {
        if (!CanRenameActionChat)
            return;

        IsDrawerOpen = false;
        ChatActionError = null;
        ChatNameDraft = ActionChatTitle;
        IsRenamingChat = true;
    }

    [RelayCommand(CanExecute = nameof(CanSaveChatName))]
    private async Task SaveChatNameAsync()
    {
        if (ActionChat is not { } chat)
            return;

        var title = ChatNameDraft.Trim();
        if (await RunChatActionAsync(new RemoteCommand(RemoteProtocol.Actions.RenameChat)
                .With("chatId", chat.Id.ToString()).With("title", title)))
        {
            chat.Title = title;
            if (Chat.ChatId == chat.Id)
                Chat.Title = title;
            IsChatActionsOpen = false;
        }
    }

    [RelayCommand]
    private void CancelChatAction()
    {
        IsRenamingChat = false;
        IsConfirmingChatDelete = false;
        ChatActionError = null;
    }

    private async Task<bool> RunChatActionAsync(RemoteCommand command, Guid? readStateChatId = null)
        => await SendChatActionAsync(command, readStateChatId) is { Ok: true };

    /// <summary>
    /// Runs an action from the chat actions sheet, which shows its progress and its error. The PC's result, or null
    /// once the sheet has moved on (closed, another chat, another connection).
    /// </summary>
    private async Task<RemoteCommandResult?> SendChatActionAsync(RemoteCommand command, Guid? readStateChatId = null)
    {
        var version = _chatActionsVersion;
        var connection = Volatile.Read(ref _connectionGeneration);
        IsChatActionBusy = true;
        ChatActionError = null;
        try
        {
            var result = readStateChatId is { } chatId
                ? await SendReadStateCommandAsync(chatId, command)
                : await SendCommandAsync(command);
            if (version != _chatActionsVersion || !IsChatActionsOpen
                || connection != Volatile.Read(ref _connectionGeneration))
                return null;

            if (!result.Ok)
                ChatActionError = result.Error ?? Strings.Get("ActionIncomplete");
            return result;
        }
        finally
        {
            IsChatActionBusy = false;
        }
    }

    partial void OnIsChatActionsOpenChanged(bool value)
    {
        if (!value)
        {
            _chatActionsVersion++;
            CancelChatAction();
        }
    }

    partial void OnActionChatChanged(ChatListItemViewModel? value)
    {
        OnPropertyChanged(nameof(ActionChatTitle));
        OnPropertyChanged(nameof(PinActionLabel));
    }

    /// <summary>The stable project currently filtering the drawer, or null for everything.</summary>
    [ObservableProperty] private Guid? _activeProjectId;

    public string? ActiveProject =>
        ActiveProjectId is { } id
            ? Projects.FirstOrDefault(project => project.Id == id)?.Name
            : null;

    public bool HasActiveProject => ActiveProjectId.HasValue;

    /// <summary>The chat list's title, as the desktop's project switcher names it.</summary>
    public string ProjectSwitcherTitle => ChatScopeTitle;

    /// <summary>Leave the title its own space, even with several filters in a narrow list.</summary>
    public string ProjectSwitcherMeta => HiddenFilterCount > 0 ? $"+{HiddenFilterCount}" : "";


    /// <summary>The open project's initial on its hue; empty while every chat is in view.</summary>
    public ChatMark ProjectSwitcherMark => ActiveProjectId is { } id && ActiveProject is { } name
        ? ChatMark.Create(id, name, null, null) ?? ChatMark.Empty
        : ChatMark.Empty;

    /// <summary>The open chat's identity in its title pill: agent glyph or project initial on its hue.</summary>
    public ChatMark ChatHeaderMark => Chat.Header.HeaderMark ?? ChatMark.Empty;

    public bool HasChatHeaderMark => !ReferenceEquals(ChatHeaderMark, ChatMark.Empty);

    /// <summary>
    /// New chat is the top right of the chat's title bar in every layout, balancing the back or sidebar
    /// button at its left. A docked list beside the chat leaves it to the chat's bar.
    /// </summary>
    public bool ShowHeaderNewChat => IsPaired && !HasDesktopSidebar && !ShowSidebarRail;

    /// <summary>
    /// The chat list carries New chat beside search only when it is a screen of its own; docked beside
    /// a chat, the chat's title bar has it.
    /// </summary>
    public bool ShowListNewChat => HasDesktopSidebar || !CanDockDrawer || HasPendingShare;

    private void NotifyProjectSwitcherChanged()
    {
        DescribeChatScope();
        OnPropertyChanged(nameof(ProjectSwitcherTitle));
        OnPropertyChanged(nameof(ProjectSwitcherMeta));
        OnPropertyChanged(nameof(ProjectSwitcherMark));
        OnPropertyChanged(nameof(ChatScopeDescription));
        OnPropertyChanged(nameof(HasChatScope));
    }

    public bool CanChangeProjectScope => IsPaired;

    [RelayCommand(CanExecute = nameof(CanChangeProjectScope))]
    private void OpenProjectPicker() => IsProjectPickerOpen = true;

    partial void OnIsPairedChanged(bool value)
    {
        if (!value)
        {
            if (ComputerPicker is WebHubViewModel picker)
                picker.IsOpen = false;
            Chat.CloseLiveBrowser();
            IsProjectPickerOpen = false;
            IsWebAppInstallPromptOpen = false;
            IsKeepChatsPromptOpen = false;
            IsNotificationsPromptOpen = false;
        }
    }

    partial void OnActiveProjectIdChanged(Guid? value)
    {
        ApplyChatScope();
        OnPropertyChanged(nameof(ActiveProject));
        OnPropertyChanged(nameof(HasActiveProject));
        SyncProjectSelection();

        SyncBlankProjectSelection();
    }

    private void SyncBlankProjectSelection()
    {
        // Browsing history never changes an existing chat or a first send already on its way.
        if (Chat.ChatId == Guid.Empty && Chat.CanChangeProjectSelection)
        {
            Chat.ProjectValue = ActiveProjectId?.ToString();
            Chat.ProjectName = ActiveProject;
        }
    }

    private void SyncProjectSelection()
    {
        foreach (var project in Projects)
            project.IsActive = project.Id == ActiveProjectId;
    }

    /// <summary>Rebuilds the drawer's project list only when it actually differs.</summary>
    private void SyncProjects(IReadOnlyList<RemoteProject> projects)
    {
        var changed = Projects.Count != projects.Count;
        if (!changed)
        {
            for (var i = 0; i < projects.Count; i++)
            {
                if (Projects[i].Id == projects[i].Id
                    && string.Equals(Projects[i].Name, projects[i].Name, StringComparison.Ordinal))
                    continue;
                changed = true;
                break;
            }
        }

        if (changed)
        {
            Projects.Clear();
            foreach (var project in projects)
                Projects.Add(new ProjectPickViewModel { Id = project.Id, Name = project.Name });

            OnPropertyChanged(nameof(HasProjects));
            OnPropertyChanged(nameof(ActiveProject));
            NotifyProjectSwitcherChanged();
            if (IsProjectPickerOpen)
                _filterChoicesChanged?.Invoke();
        }

        SyncProjectSelection();
    }

    private void ApplyLibrary(RemoteLibrary library, bool reconcileSelections = true, bool catalogOnly = false)
    {
        if (!catalogOnly || !_hasFullLibrary)
            Library.Apply(library);
        else if (library.CatalogMemoryCount is { } count)
            Library.MemoryCount = count;
        _hasFullLibrary |= !catalogOnly;
        SyncProjects(library.Projects);
        Chat.ApplyLibraryCatalogs(library, reconcileSelections);

        if (reconcileSelections
            && ActiveProjectId is { } activeProjectId
            && !library.Projects.Any(project => project.Id == activeProjectId))
        {
            ActiveProjectId = null;
        }

    }

    private bool _hasFullLibrary;

    public string DeviceName => _settings.DeviceName;

    public bool CanReloadWebApp => _reloadWebApp is not null;

    public bool ShowGatewaySignInAction => IsGatewaySignInRequired
        && (_signInToGateway is not null || IsDesktopHub || Client.PhoneTunnel is { IsPaired: true });

    private bool CanStartWebAppUpdate =>
        _applyWebAppUpdate is not null
        && _isApplicationActive
        && IsPaired
        && Volatile.Read(ref _commandsInFlight) == 0
        && !Chat.HasPendingOperation
        && !Library.IsSaving
        && !Library.IsActionBusy
        && !IsChatActionBusy;

    public bool CanApplyWebAppUpdate =>
        CanStartWebAppUpdate
        && (IsWebAppUpdateRequested
            || (!IsKeyboardOpen
                && !Chat.HasUnsentWork
                && !Chat.HasOpenSheet
                && !Chat.HasPreview
                && !Library.HasOpenSurface
                && !IsModalSheetPresented
                && !IsWebAppInstallPromptOpen
                && !IsKeepChatsPromptOpen
                && !IsProjectPickerOpen
                && !IsChatActionsOpen
                && !IsRenamingChat
                && !IsDisconnectConfirmationOpen
                && !IsChatDefaultSheetOpen
                && !IsMyLumiSetupOpen
                && !IsWebAppUpdateConfirmationOpen));

    internal bool PrepareWebAppRestart()
    {
        if (!CanApplyWebAppUpdate)
            return false;
        SaveResumeState();
        return true;
    }

    public bool ShowWebAppUpdateBanner =>
        _applyWebAppUpdate is not null && WebAppUpdateState != WebAppUpdateState.Current
        && (WebAppUpdateState != WebAppUpdateState.Failed || !IsGatewaySignInRequired);

    public bool IsWebAppUpdating =>
        WebAppUpdateState is WebAppUpdateState.Downloading or WebAppUpdateState.Applying;

    public bool ShowApplyWebAppUpdateAction =>
        WebAppUpdateState == WebAppUpdateState.Ready && !IsWebAppUpdateConfirmationOpen;

    public bool ShowCheckWebAppUpdateAction => WebAppUpdateState == WebAppUpdateState.Failed;

    public string WebAppUpdateTitle => WebAppUpdateState switch
    {
        WebAppUpdateState.Downloading => Strings.Get("UpdateDownloading"),
        WebAppUpdateState.Ready => Strings.Get("UpdateReady"),
        WebAppUpdateState.Applying => Strings.Get("UpdateApplying"),
        WebAppUpdateState.Failed => Strings.Get("UpdateFailed"),
        _ => ""
    };

    public string WebAppUpdateMessage => WebAppUpdateState switch
    {
        WebAppUpdateState.Downloading => Strings.Get("UpdateDownloadingHelp"),
        WebAppUpdateState.Ready => Strings.Get("UpdateReadyHelp"),
        WebAppUpdateState.Applying => Strings.Get("UpdateApplyingHelp"),
        WebAppUpdateState.Failed => Strings.Get("UpdateFailedHelp"),
        _ => ""
    };

    private bool CanApplyReadyWebAppUpdate =>
        ShowApplyWebAppUpdateAction && CanStartWebAppUpdate;

    private bool CanConfirmWebAppUpdate =>
        IsWebAppUpdateConfirmationOpen
        && WebAppUpdateState == WebAppUpdateState.Ready
        && CanStartWebAppUpdate;

    private bool CanCheckWebAppUpdate => _checkWebAppUpdate is not null;

    partial void OnWebAppUpdateStateChanged(WebAppUpdateState value)
    {
        if (value != WebAppUpdateState.Ready)
            IsWebAppUpdateConfirmationOpen = false;
        if (value != WebAppUpdateState.Applying)
        {
            IsWebAppUpdateRequested = false;
            OnPropertyChanged(nameof(CanApplyWebAppUpdate));
        }
    }

    private void NotifyWebAppUpdateSafetyChanged()
    {
        OnPropertyChanged(nameof(CanApplyWebAppUpdate));
        ApplyWebAppUpdateCommand.NotifyCanExecuteChanged();
        ConfirmWebAppUpdateCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanApplyReadyWebAppUpdate))]
    private void ApplyWebAppUpdate()
    {
        if (CanApplyWebAppUpdate)
        {
            SaveResumeState();
            _applyWebAppUpdate?.Invoke();
        }
        else
            IsWebAppUpdateConfirmationOpen = true;
    }

    [RelayCommand(CanExecute = nameof(CanConfirmWebAppUpdate))]
    private void ConfirmWebAppUpdate()
    {
        SaveResumeState();
        IsWebAppUpdateRequested = true;
        IsWebAppUpdateConfirmationOpen = false;
        NotifyWebAppUpdateSafetyChanged();
        _applyWebAppUpdate?.Invoke();
    }

    [RelayCommand]
    private void CancelWebAppUpdate() => IsWebAppUpdateConfirmationOpen = false;

    [RelayCommand(CanExecute = nameof(CanCheckWebAppUpdate))]
    private void CheckWebAppUpdate() => _checkWebAppUpdate?.Invoke();

    [RelayCommand(CanExecute = nameof(CanReloadWebApp))]
    private void ReloadWebApp()
    {
        SaveResumeState();
        _reloadWebApp?.Invoke();
    }

    [RelayCommand]
    private async Task SignInToGatewayAsync()
    {
        if (!ShowGatewaySignInAction)
            return;
        if (Hub is { IsDesktop: true } hub)
        {
            hub.Open();
            hub.SignInCommand.Execute(null);
            return;
        }
        SaveResumeState();
        if (Client.PhoneTunnel is { IsPaired: true } tunnel && Client.BaseUrl is { } origin)
        {
            try
            {
                await tunnel.SignInAsync(origin, null, _lifetime.Token);
                if (!_lifetime.IsCancellationRequested && Client.BaseUrl == origin)
                {
                    if (NotificationsEnabled)
                        ApplyNotificationConnection();
                    await RetryConnectionAsync();
                }
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or OperationCanceledException)
            {
                ConnectionMessage = ex is OperationCanceledException ? Strings.Get("TunnelFailed") : ex.Message;
            }
            return;
        }
        _signInToGateway?.Invoke();
    }

    /// <summary>
    /// The running build, shown in Settings. Without this there is no way to confirm which APK is
    /// actually on a phone — an install that silently kept the previous build looks identical to one
    /// that worked, and that ambiguity has already cost a debugging round.
    ///
    /// <para>Read from the ENTRY assembly, not this one: the version that matters is the platform
    /// head's, because that is what carries the Android versionName. This library's own version
    /// never changes and would always have reported 1.0.0.</para>
    /// </summary>
    public string AppVersion
    {
        get
        {
            var assembly = Assembly.GetEntryAssembly() ?? typeof(MobileShellViewModel).Assembly;
            var informational = assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

            return informational is { Length: > 0 }
                ? informational.Split('+')[0]
                : assembly.GetName().Version?.ToString() ?? Strings.Get("Unknown");
        }
    }

    /// <summary>Name for the drawer's account row; falls back to the device when unknown.</summary>
    public string AccountName => string.IsNullOrWhiteSpace(UserName) ? "Lumi" : UserName;

    /// <summary>Single letter for the account avatar disc.</summary>
    public string UserInitial => AccountName is { Length: > 0 } name
        ? name[..1].ToUpperInvariant()
        : "L";

    /// <summary>
    /// Chat identity above the labelled project or assistant settings affordance.
    /// </summary>
    public string HeaderTitle => Chat.HasChat && !string.IsNullOrWhiteSpace(Chat.Title)
        ? Chat.Title
        : "Lumi";

    /// <summary>The details popup is titled by the chat it configures; a blank chat is a new chat.</summary>
    public string ChatDetailsTitle => Chat.HasChat && !string.IsNullOrWhiteSpace(Chat.Title)
        ? Chat.Title
        : Strings.Get("NewChat");

    // ── The open chat's own actions ─────────────────────────────────────────────────────────
    //
    // The chat's details sheet also pins, renames and deletes it, as the desktop's header and
    // sidebar menu do, so a chat read full-screen never has to be found in the list first.

    public bool CanManageOpenChat => IsPaired && Chat.HasChat && Chat.ChatId != Guid.Empty;

    public bool SupportsChatReadState => Client.SupportsChatReadState;

    public bool ShowOpenChatReadStateAction =>
        SupportsChatReadState && CanManageOpenChat && Chat.HasUnreadMessages.HasValue;

    /// <summary>
    /// The open chat's last known summary, even when its row has left the filtered list.
    /// </summary>
    private RemoteChat? _adoptedChatSummary;

    private RemoteChat? OpenChatSummary => ChatList.FindLoadedChat(Chat.ChatId)
        ?? (_adoptedChatSummary?.Id == Chat.ChatId ? _adoptedChatSummary : null);

    /// <summary>Pinning is offered when the phone knows whether the open chat is pinned. A sub-chat stays under its parent.</summary>
    public bool CanPinOpenChat => CanManageOpenChat && OpenChatSummary is { ParentChatId: null };

    public bool IsOpenChatPinned => CanManageOpenChat && OpenChatSummary is { IsPinned: true };

    public string OpenChatPinLabel => Strings.Get(IsOpenChatPinned ? "UnpinChat" : "PinChat");

    /// <summary>The open chat as its list row when shown, else as its loaded summary.</summary>
    private ChatListItemViewModel? OpenChatRow()
    {
        if (!CanManageOpenChat)
            return null;
        if (ChatList.FindChat(Chat.ChatId) is { } row)
            return row;
        return OpenChatSummary is { } loaded
            ? new ChatListItemViewModel(loaded)
            : new ChatListItemViewModel(new RemoteChat { Id = Chat.ChatId, Title = Chat.Title });
    }

    [RelayCommand]
    private void RenameOpenChat()
    {
        if (OpenChatRow() is not { } chat)
            return;
        Chat.IsRunSettingsSheetOpen = false;
        RenameChat(chat);
    }

    [RelayCommand]
    private void DeleteOpenChat()
    {
        if (OpenChatRow() is not { } chat)
            return;
        Chat.IsRunSettingsSheetOpen = false;
        DeleteChat(chat);
    }

    // What the menu a pointer opens on a row does with its chat. Renaming and deleting ask something first, in the
    // sheet a long press opens.
    [RelayCommand]
    private void RenameChat(ChatListItemViewModel? chat)
    {
        OpenChatActions(chat);
        RenameActionChat();
    }

    [RelayCommand]
    private void DeleteChat(ChatListItemViewModel? chat)
    {
        OpenChatActions(chat);
        DeleteActionChat();
    }

    [RelayCommand]
    private async Task ToggleReadStateAsync(ChatListItemViewModel? chat)
    {
        if (chat is null || !SupportsChatReadState || !IsConnected)
            return;
        var open = Chat.ChatId;
        var result = await SendReadStateCommandAsync(chat.Id, BuildReadStateCommand(chat.Id, !chat.HasUnreadMessages));
        if (!result.Ok && Chat.ChatId == open)
            Chat.ErrorText = result.Error ?? Strings.Get("ActionIncomplete");
    }

    [RelayCommand]
    private async Task PinOpenChatAsync()
    {
        if (!CanManageOpenChat || OpenChatSummary is not { } chat)
            return;
        Chat.IsRunSettingsSheetOpen = false;
        await SetPinnedAsync(chat.Id, !chat.IsPinned);
    }

    /// <summary>A row's own pin, which shows under a pointer.</summary>
    [RelayCommand]
    private Task TogglePinAsync(ChatListItemViewModel? chat) =>
        chat is null || !IsConnected ? Task.CompletedTask : SetPinnedAsync(chat.Id, !chat.IsPinned);

    private async Task SetPinnedAsync(Guid chatId, bool pinned)
    {
        var open = Chat.ChatId;
        var result = await SendCommandAsync(new RemoteCommand(RemoteProtocol.Actions.PinChat)
            .With("chatId", chatId.ToString()).With("pinned", pinned.ToString()));
        if (result.Ok)
        {
            ChatList.SetPinned(chatId, pinned);
            if (_adoptedChatSummary is { } adopted && adopted.Id == chatId)
                adopted.IsPinned = pinned;
        }
        else if (Chat.ChatId == open)
            Chat.ErrorText = result.Error ?? Strings.Get("ActionIncomplete");
        OnPropertyChanged(nameof(OpenChatPinLabel));
    }

    [RelayCommand]
    private async Task SetOpenChatReadStateAsync()
    {
        if (!ShowOpenChatReadStateAction || !IsConnected || Chat.HasUnreadMessages is not { } wasUnread)
            return;

        var chatId = Chat.ChatId;
        var surface = _transcriptSurfaceGeneration;
        var connection = Volatile.Read(ref _connectionGeneration);
        var result = await SendReadStateCommandAsync(chatId, BuildReadStateCommand(chatId, !wasUnread));
        if (connection != Volatile.Read(ref _connectionGeneration) || surface != _transcriptSurfaceGeneration
            || Chat.ChatId != chatId || Page != MobilePage.Chat || !Chat.IsRunSettingsSheetOpen)
            return;

        Chat.IsRunSettingsSheetOpen = false;
        if (!result.Ok)
            Chat.ErrorText = result.Error ?? Strings.Get("ActionIncomplete");
        else if (!wasUnread && !CanDockDrawer)
            ShowHome();
    }

    private readonly Dictionary<Guid, object> _pendingReadStateResults = [];

    private async Task<RemoteCommandResult> SendReadStateCommandAsync(Guid chatId, RemoteCommand command)
    {
        var pending = new object();
        _pendingReadStateResults[chatId] = pending;
        try
        {
            var result = await SendCommandAsync(command);
            // The SSE stream may already have delivered a newer read decision for this chat.
            if (result.Ok && result.ChatId == chatId && result.HasUnreadMessages is { } unread
                && ReferenceEquals(_pendingReadStateResults.GetValueOrDefault(chatId), pending))
            {
                ApplyReadState(chatId, unread);
            }
            return result;
        }
        finally
        {
            if (ReferenceEquals(_pendingReadStateResults.GetValueOrDefault(chatId), pending))
                _pendingReadStateResults.Remove(chatId);
        }
    }

    private void ApplyReadState(Guid chatId, bool unread)
    {
        _pendingReadStateResults.Remove(chatId);
        ChatList.SetUnread(chatId, unread);
        SearchChatList.SetUnread(chatId, unread);
        if (Chat.ChatId == chatId)
            Chat.ApplyReadState(unread);
    }

    private RemoteCommand BuildReadStateCommand(Guid chatId, bool isUnread)
    {
        if (isUnread && chatId == Chat.ChatId)
            _mobileUnreadToAcknowledge = null;

        return new RemoteCommand(RemoteProtocol.Actions.SetChatUnread)
            .With("chatId", chatId.ToString()).With("isUnread", isUnread.ToString());
    }

    private void NotifyChatCapabilities()
    {
        OnPropertyChanged(nameof(ShowPauseAllChats));
        OnPropertyChanged(nameof(ShowResumeAllChats));
        OnPropertyChanged(nameof(IsNotificationInboxEmpty));
        OnPropertyChanged(nameof(SupportsChatReadState));
        OnPropertyChanged(nameof(ShowOpenChatReadStateAction));
        OnPropertyChanged(nameof(SupportsSubChats));
        OnPropertyChanged(nameof(CanStartSubChatFromActionChat));
        OnPropertyChanged(nameof(CanPromoteActionChat));
        OnPropertyChanged(nameof(CanStartSubChatFromOpenChat));
        OnPropertyChanged(nameof(CanPromoteOpenChat));
    }

    partial void OnUserNameChanged(string value)
    {
        OnPropertyChanged(nameof(AccountName));
        OnPropertyChanged(nameof(UserInitial));
        Launchpad.RefreshGreeting();
    }

    /// <summary>
    /// Search takes over the whole screen. An inline filter field is a desktop habit: on a phone the
    /// keyboard already eats half the display, so anything left around it is wasted.
    /// </summary>
    [RelayCommand]
    private void OpenSearch()
    {
        var previous = CaptureNavigation();
        SearchChatList.SetScope(ChatList.ProjectFilterId, _chatFilter with { GroupByStatus = false }, reload: false);
        SearchChatList.SearchText = "";
        SearchChatList.Apply(ChatList.SnapshotLoadedGroups());
        Page = MobilePage.Search;
        IsDrawerOpen = false;
        RememberNavigation(previous);
    }

    /// <summary>True only when the phone can actually reach a ready Lumi: link up AND host ready.</summary>
    public bool IsLive => IsConnected && IsHostReady;

    /// <summary>
    /// True when the phone stopped retrying because Lumi stayed unreachable. A network change, the
    /// app reopening or Retry resumes connecting.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionBannerText))]
    [NotifyPropertyChangedFor(nameof(ConnectionStateLabel))]
    [NotifyPropertyChangedFor(nameof(ShowConnectionBanner))]
    [NotifyPropertyChangedFor(nameof(ShowRetryConnectionAction))]
    private bool _isConnectionOffline;

    /// <summary>Retrying helps when the PC may be back. A phone without a network reconnects by itself once it has one.</summary>
    public bool ShowRetryConnectionAction =>
        IsConnectionOffline && !IsGatewaySignInRequired && IsNetworkAvailable;

    /// <summary>What the link has cost since launch, shown in Settings.</summary>
    [ObservableProperty] private string _connectionDiagnostics = "";

    [RelayCommand]
    private Task RetryConnectionAsync()
    {
        _connection.RetryNow();
        IsConnectionOffline = false;
        return Client.IsEventStreamActive ? Task.CompletedTask : StartAsync();
    }

    public string ConnectionStateLabel => Strings.Get(IsGatewaySignInRequired ? "SignInRequired"
        : IsConnectionOffline && !IsConnected ? "Offline"
        : !IsConnected ? "Reconnecting"
        : IsHostReady ? "Connected" : "GettingReady");

    /// <summary>
    /// A paired phone must never fail silently. The chat remains readable while reconnecting, but a
    /// compact banner makes it clear why sending or fresh data is unavailable.
    /// </summary>
    public bool ShowConnectionBanner => IsPaired && (IsLive ? IsChatBehind
        : IsConnectionSlow || IsConnectionOffline || IsGatewaySignInRequired || ChatList.TotalChats == 0);

    public string ConnectionBannerText
    {
        get
        {
            if (IsGatewaySignInRequired)
                return ConnectionMessage ?? Strings.Get("MicrosoftSignInAttention");

            if (!IsConnected)
            {
                var host = string.IsNullOrWhiteSpace(HostName) ? Strings.Get("YourPc") : HostName;
                if (IsConnectionOffline)
                {
                    return IsNetworkAvailable
                        ? Strings.Get("CantReachHost", host)
                        : Strings.Get("PhoneOffline", host);
                }
                return string.IsNullOrWhiteSpace(ConnectionMessage)
                    ? Strings.Get("ReconnectingToHost", host)
                    : Strings.Get("ReconnectingToHostReason", host, ConnectionMessage);
            }

            if (IsLive && IsChatBehind)
                return Strings.Get("UpdatingChat");

            return string.IsNullOrWhiteSpace(ConnectionMessage)
                ? Strings.Get("LumiGettingReady")
                : ConnectionMessage!;
        }
    }

    // ── Navigation ────────────────────────────────────────────────────────────────────────────
    //
    // The desktop's places, adapted to the window. With room for one pane the chat list is home:
    // a chat, or another place, opens over it and Back or a swipe from anywhere returns to it. With
    // room for two, the open place's list sits beside its content as the desktop sidebar does. The
    // chat surface is always mounted so coming back to it never rebuilds a transcript.

    public bool IsChatPage => Page == MobilePage.Chat;

    public bool IsLibraryPage => Page == MobilePage.Library;

    public bool IsSettingsPage => Page == MobilePage.Settings;

    public bool IsSearchPage => Page == MobilePage.Search;

    /// <summary>True when a page is stacked over the conversation.</summary>
    public bool HasPageOverlay => Page != MobilePage.Chat;

    /// <summary>The place the user is in, derived from the page and the Library's scope.</summary>
    public MobilePlace Place => Page switch
    {
        MobilePage.Library => Library.Scope switch
        {
            LibraryScope.Jobs => MobilePlace.Jobs,
            LibraryScope.Memories => MobilePlace.Settings,
            _ => MobilePlace.Customize
        },
        MobilePage.Settings => MobilePlace.Settings,
        _ => MobilePlace.Chats
    };

    public bool IsChatsPlace => Place == MobilePlace.Chats;

    public bool IsJobsPlace => Place == MobilePlace.Jobs;

    public bool IsCustomizePlace => Place == MobilePlace.Customize;

    public bool IsSettingsPlace => Place == MobilePlace.Settings;

    /// <summary>
    /// A place's own list sits beside its content. Not across a physical hinge, where the chat list
    /// keeps the leading pane and each place uses the other pane as one.
    /// </summary>
    public bool IsTwoPane => Layout.CanShowTwoPanes && !HasHingeGap;

    public bool IsSinglePane => !IsTwoPane;

    /// <summary>The window also has room for a supporting panel beside the chat.</summary>
    public bool IsThreePane => Layout.CanShowThreePanes;

    /// <summary>Width of a place's list column when it sits beside its content.</summary>
    public double ListPaneWidth => Layout.ListPaneWidth;

    /// <summary>
    /// At two-pane widths the chat list docks beside the chat instead of sliding over it. It is
    /// still collapsible: the list uses a meaningful share of the conversation width, so its
    /// visibility is controlled by the same button/gesture state and remembered between launches.
    /// </summary>
    public bool IsDrawerDocked => CanDockDrawer && !IsSidebarCollapsed;

    /// <summary>
    /// Wide enough to dock, whether or not the user has collapsed it. Only the chat list docks: the
    /// other places lay out their own list beside their content. Across a physical hinge the list
    /// keeps the leading pane for every place, since nothing can span the gap.
    /// </summary>
    public bool CanDockDrawer => Layout.CanShowTwoPanes && (Place == MobilePlace.Chats || HasHingeGap);

    public bool IsPhoneLayout => Layout.WidthClass == WidthSizeClass.Compact;

    /// <summary>The shared drawer drives the same gesture and button state in either layout.</summary>
    public bool IsNavigationOpen
    {
        get => CanDockDrawer ? !IsSidebarCollapsed : IsDrawerOpen;
        set
        {
            if (CanDockDrawer)
                IsSidebarCollapsed = !value;
            else
                IsDrawerOpen = value;
        }
    }

    public bool IsDrawerOverlay => !CanDockDrawer && IsDrawerOpen;

    /// <summary>Native input waits for moving pane geometry instead of painting at stale platform bounds.</summary>
    public bool IsNavigationCoveringContent => IsDrawerPresented && (!CanDockDrawer || IsDrawerMoving);

    /// <summary>
    /// Drawer gestures are suspended while another modal surface owns the pointer. This prevents a
    /// horizontal drift inside a model list or action sheet from stacking the navigation drawer over
    /// the active modal. A side panel holds the width the list would take, so it suspends them too.
    /// </summary>
    public bool CanDragDrawer =>
        !IsWebAppInstallPromptOpen &&
        !IsKeepChatsPromptOpen &&
        !IsChatActionsOpen &&
        !IsProjectPickerOpen &&
        !IsLaunchpadSurfaceOpen &&
        !IsDisconnectConfirmationOpen &&
        !IsChatDefaultSheetOpen &&
        !IsMyLumiSetupOpen &&
        (Page != MobilePage.Chat || (!Chat.HasOpenSheet && !Chat.HasSidePanelOpen && !Chat.HasPreview)) &&
        (Page != MobilePage.Library || !Library.HasOpenSurface);

    /// <summary>Scrim is shown for the sliding drawer only; a docked drawer never dims the chat.</summary>
    public bool ShowScrim => IsDrawerOverlay;

    /// <summary>Docked or slid open — either way the drawer's contents are on screen.</summary>
    public bool IsDrawerVisible => IsNavigationOpen;

    /// <summary>What the list says is on screen: its rows, or how many of them are unread.</summary>
    private bool FollowsChatList => IsDrawerVisible || ShowSidebarRail;

    /// <summary>
    /// Phones use the full screen. Larger layouts keep a readable pane width or honour the hinge.
    /// </summary>
    public double DrawerWidth => CanDockDrawer
        ? PreferredDrawerWidth is { } width
            ? Math.Min(width, Layout.Width - MobileLayoutState.MinimumDetailPaneWidth)
            : Layout.ListPaneWidth
        : IsPhoneLayout ? Layout.Width + SafeArea.Left + SafeArea.Right : Math.Min(360, Layout.Width);

    /// <summary>Final reserved width. The view follows drawer progress between these endpoints.</summary>
    public double NavigationLeadingWidth => ReservesHingeForNavigation
        ? Layout.HingePosition
        : IsDrawerDocked ? DrawerWidth : 0;

    /// <summary>The shared expander lives beside the chat title in both phone and tablet layouts.</summary>
    public bool ShowMenuButton => IsPaired && !HasDesktopSidebar && !ShowSidebarRail;

    /// <summary>One pane: the button returns to the list. Two panes: it shows or hides the list.</summary>
    public bool ShowBackToChats => IsPaired && !CanDockDrawer;

    public string NavigationToggleLabel => Strings.Get(!CanDockDrawer ? "BackToChats"
        : IsNavigationOpen ? "HideChats" : "ShowChats");

    /// <summary>Physical hinge gap kept empty between a docked drawer and the conversation.</summary>
    public double HingeGapWidth => Layout.HingeSize;

    public bool HasHingeGap => Layout.HingeSize > 0;

    public double UsableContentHeight => Layout.HorizontalHingePosition > 0
        ? Layout.HorizontalHingePosition
        : Layout.Height;

    [RelayCommand]
    private void ToggleDrawer() => IsNavigationOpen = !IsNavigationOpen;

    [RelayCommand]
    private void CloseDrawer() => IsDrawerOpen = false;

    /// <summary>
    /// Shows the chat list: docked beside the chat on a wide window, as the whole screen otherwise.
    /// This is where the app opens and where Back returns when there is no previous page.
    /// </summary>
    public void ShowHome()
    {
        _pageHistory.Clear();
        Page = MobilePage.Chat;
        if (!CanDockDrawer && IsPaired)
            IsDrawerOpen = true;
        OnPropertyChanged(nameof(CanGoBack));
    }

    private bool _isOpeningAtLaunch;

    /// <summary>
    /// Opens on the chat list at launch or right after pairing. The startup snapshot brings the
    /// chats, so the list is not fetched separately ahead of the connection being ready.
    /// </summary>
    public void ShowLaunchHome()
    {
        _isOpeningAtLaunch = true;
        try
        {
            ShowHome();
            if (HasPendingShare && IsPaired)
                IsNavigationOpen = true;
            // A docked list is in view without the drawer opening; the snapshot brings its chats.
            FollowChatListVisibility();
        }
        finally
        {
            _isOpeningAtLaunch = false;
        }
    }

    [RelayCommand]
    private void SelectPlace(string? place)
    {
        if (Enum.TryParse<MobilePlace>(place, ignoreCase: true, out var parsed))
            SelectPlace(parsed);
    }

    public void SelectPlace(MobilePlace place)
    {
        switch (place)
        {
            case MobilePlace.Chats:
                ShowHome();
                break;
            case MobilePlace.Jobs:
                ShowLibraryScope(LibraryScope.Jobs);
                break;
            case MobilePlace.Customize:
                ShowLibraryScope(LibraryScope.Customize);
                break;
            case MobilePlace.Settings:
                var previous = CaptureNavigation();
                SettingsSection = SettingsSection.None;
                Page = MobilePage.Settings;
                IsDrawerOpen = false;
                RememberNavigation(previous);
                break;
        }
    }

    /// <summary>
    /// Opens the Library page for a place. With unsaved edits the page stays on them and asks first;
    /// the scope follows only when the user discards.
    /// </summary>
    private void ShowLibraryScope(LibraryScope scope)
    {
        var previous = CaptureNavigation();
        Library.RequestScope(scope);
        Page = MobilePage.Library;
        IsDrawerOpen = false;
        RememberNavigation(previous);
    }

    /// <summary>Memories is a page of Settings, kept with the Library editor that already serves it.</summary>
    [RelayCommand]
    private void ShowMemories() => ShowLibraryScope(LibraryScope.Memories);

    /// <summary>The composer's lists lead to where what they offer is set up.</summary>
    [RelayCommand]
    private void ManageSkills() => ShowCustomizeSection(LibrarySection.Skills);

    /// <inheritdoc cref="ManageSkills"/>
    [RelayCommand]
    private void ManageConnectors() => ShowCustomizeSection(LibrarySection.McpServers);

    private void ShowCustomizeSection(LibrarySection section)
    {
        ShowLibraryScope(LibraryScope.Customize);
        Library.Section = section;
    }
    /// <summary>The Settings page in view. A phone starts on the list; a wide window shows a page beside it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack))]
    private SettingsSection _settingsSection;

    [RelayCommand]
    private void OpenSettingsSection(string? section)
    {
        if (Enum.TryParse<SettingsSection>(section, ignoreCase: true, out var parsed)
            && (parsed != SettingsSection.ChatDefaults || HasChatDefaults))
            SettingsSection = parsed;
    }

    /// <summary>The page a wide Settings shows beside its list: the chosen one, or the first.</summary>
    public SettingsSection VisibleSettingsSection => SettingsSection == SettingsSection.None && IsTwoPane
        ? FirstSettingsSection
        : SettingsSection;

    public bool ShowSettingsDetail => VisibleSettingsSection != SettingsSection.None;

    public bool IsAppearanceSectionVisible => VisibleSettingsSection == SettingsSection.Appearance;

    public bool IsConnectionSectionVisible => VisibleSettingsSection == SettingsSection.Connection;

    public bool IsAboutSectionVisible => VisibleSettingsSection == SettingsSection.About;

    public bool IsNotificationsSectionVisible => VisibleSettingsSection == SettingsSection.Notifications;

    public bool IsChatDefaultsSectionVisible => VisibleSettingsSection == SettingsSection.ChatDefaults;

    public string SettingsDetailTitle => VisibleSettingsSection switch
    {
        SettingsSection.Appearance => Strings.Get("Appearance"),
        SettingsSection.Connection => Strings.Get("Connection"),
        SettingsSection.Notifications => Strings.Get("Notifications"),
        SettingsSection.About => Strings.Get("About"),
        SettingsSection.ChatDefaults => Strings.Get("ChatDefaults"),
        _ => Strings.Get("Settings")
    };

    partial void OnSettingsSectionChanged(SettingsSection value)
    {
        IsChatDefaultSheetOpen = false;
        ChatDefaultError = "";
        NotifySettingsSectionChanged();
        QueueResumeSave();
    }

    private void NotifySettingsSectionChanged()
    {
        OnPropertyChanged(nameof(VisibleSettingsSection));
        OnPropertyChanged(nameof(ShowSettingsDetail));
        OnPropertyChanged(nameof(IsAppearanceSectionVisible));
        OnPropertyChanged(nameof(IsConnectionSectionVisible));
        OnPropertyChanged(nameof(IsNotificationsSectionVisible));
        OnPropertyChanged(nameof(IsAboutSectionVisible));
        OnPropertyChanged(nameof(IsChatDefaultsSectionVisible));
        OnPropertyChanged(nameof(SettingsDetailTitle));
        if (IsNotificationsSectionVisible)
            RefreshNotificationState();
    }

    // ── The supporting panel ──────────────────────────────────────────────────────────────────
    //
    // With two panes the plan and an agent's work open beside the chat. Below three panes the chat
    // list steps aside while one is open, and returns when it closes. In a desktop's window they open
    // where a file does (MobileShellViewModel.FilePreview).

    public const double SidePanelWidth = 400;

    /// <summary>The chat keeps at least this much beside a side panel; narrower windows use sheets.</summary>
    private const double MinimumChatBesidePanel = 480;

    /// <summary>The plan and an agent's work can open beside the chat rather than over it.</summary>
    public bool CanShowSidePanels =>
        !IsDesktopHub && IsTwoPane && Layout.Width >= SidePanelWidth + 12 + MinimumChatBesidePanel;

    private bool _sidebarYieldedToPanel;
    private bool _isYieldingSidebar;

    /// <summary>The room the chat's island leaves on its trailing edge for an open side panel.</summary>
    public Thickness ChatSidePanelInset => Chat.HasSidePanelOpen
        ? new Thickness(0, 0, SidePanelWidth + IslandGap, 0)
        : default;

    /// <summary>Where a side panel floats: beside the chat's island, clear of the bars as the island is.</summary>
    public Thickness SidePanelSheetMargin =>
        new(0, SafeArea.Top + IslandEdges.Top, SafeArea.Right + IslandEdges.Right, IslandFootClearance + IslandEdges.Bottom);

    private void OnSidePanelChanged()
    {
        ReconcileSidebarWithSidePanel();
        OnPropertyChanged(nameof(ChatSidePanelInset));
        NotifyIslandsChanged();
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanDragDrawer));
    }

    /// <summary>
    /// Below three panes the chat list steps aside while a side panel is open; it returns when the
    /// panel closes or the window grows room for all three. A file preview always takes the list's
    /// place, so the chat moves to the leading side and the preview opens beside it; only a desktop's
    /// window keeps the list then, if it has the room.
    /// </summary>
    private void ReconcileSidebarWithSidePanel()
    {
        var wantsListAway = (Chat.HasSidePanelOpen && !IsThreePane) || (IsFilePreviewBeside && !KeepsListBesidePreview);
        if (wantsListAway && IsDrawerDocked)
            YieldSidebar(collapsed: true);
        else if (_sidebarYieldedToPanel && !wantsListAway)
        {
            HoldChatIslandWhileListReturns();
            YieldSidebar(collapsed: false);
        }
    }

    private void YieldSidebar(bool collapsed)
    {
        _isYieldingSidebar = true;
        try
        {
            IsSidebarCollapsed = collapsed;
        }
        finally
        {
            _isYieldingSidebar = false;
        }

        _sidebarYieldedToPanel = collapsed;
    }

    private void CloseSidePanels()
    {
        Chat.IsPlanOpen = false;
        Chat.IsAgentOpen = false;
    }

    /// <summary>Raises everything that follows from the place and the window together.</summary>
    private void NotifyPlaceChanged()
    {
        OnPropertyChanged(nameof(Place));
        OnPropertyChanged(nameof(IsChatsPlace));
        OnPropertyChanged(nameof(IsJobsPlace));
        OnPropertyChanged(nameof(IsCustomizePlace));
        OnPropertyChanged(nameof(IsSettingsPlace));
        NotifyNavigationLayoutChanged();
    }

    private void NotifyNavigationLayoutChanged()
    {
        // Open state first: a drawer that closes while still docked and only then turns modal snaps
        // to its new layout, instead of sliding over the place that replaced it.
        OnPropertyChanged(nameof(IsNavigationOpen));
        OnPropertyChanged(nameof(CanDockDrawer));
        OnPropertyChanged(nameof(NavigationToggleLabel));
        OnPropertyChanged(nameof(IsDrawerDocked));
        OnPropertyChanged(nameof(HasDesktopSidebar));
        OnPropertyChanged(nameof(ShowSidebarRail));
        OnPropertyChanged(nameof(IsNavigationCoveringContent));
        OnPropertyChanged(nameof(CanDragDrawer));
        OnPropertyChanged(nameof(IsDrawerOverlay));
        OnPropertyChanged(nameof(IsDrawerVisible));
        OnPropertyChanged(nameof(ShowScrim));
        OnPropertyChanged(nameof(ShowMenuButton));
        OnPropertyChanged(nameof(ShowBackToChats));
        OnPropertyChanged(nameof(ShowHeaderNewChat));
        OnPropertyChanged(nameof(ShowListNewChat));
        OnPropertyChanged(nameof(DrawerWidth));
        OnPropertyChanged(nameof(NavigationLeadingWidth));
        OnPropertyChanged(nameof(ProjectPickerSheetMargin));
        OnPropertyChanged(nameof(CanGoBack));
        NotifyIslandsChanged();
    }

    private bool _isChatListShown;

    /// <summary>
    /// The PC tells the phone about its chats only while the list is on screen, so the list reloads when it
    /// comes back into view (the drawer opening, the sidebar showing, a place or a new layout bringing it
    /// back), and not on every change while it stays in view. Callers run it after their subscription
    /// update, so the list is read once the PC already sends what changes after it.
    /// </summary>
    private void FollowChatListVisibility()
    {
        // Closing or docking the list can expose the recovered new-chat composer without selecting a row.
        if (_resumeStarted && IsChatPage && !IsDrawerOverlay && Chat.ChatId == Guid.Empty
            && Chat.PromptText.Length == 0 && TakeRecoveryDraft(Guid.Empty) is { } draft)
        {
            Chat.PromptText = draft.Prompt;
            Chat.RestoreChatReferences(draft.References);
        }

        var shown = FollowsChatList;
        if (shown == _isChatListShown)
            return;

        _isChatListShown = shown;
        if (shown && IsPaired && !_isOpeningAtLaunch && !LoadsUnfilteredListFromStream)
            _ = ChatList.RefreshFromServerAsync();
    }

    private bool LoadsUnfilteredListFromStream => Client.SupportsScopedPayloads
        && FollowsChatList && ChatList.UsesUnfilteredPage;

    partial void OnIsSidebarCollapsedChanged(bool value)
    {
        if (!_isYieldingSidebar)
        {
            _settings.IsSidebarCollapsed = value;
            _store.Save(_settings);
            SidebarToggled?.Invoke(value);

            // Asking for the list back below three panes trades the supporting panel for it, and
            // at any width trades a preview for it: the preview had taken the list's place. The chat
            // stays an island while the list slides into their place.
            _sidebarYieldedToPanel = false;
            var replacesPanel = !value && Chat.HasSidePanelOpen && !IsThreePane;
            var replacesPreview = !value && IsFilePreviewBeside && !KeepsListBesidePreview;
            _holdChatIsland = replacesPanel || replacesPreview;
            if (replacesPanel)
                CloseSidePanels();
            if (replacesPreview)
                Chat.CloseFilePreviewCommand.Execute(null);
        }

        IsDrawerOpen = false;

        NotifyNavigationLayoutChanged();
        OnPropertyChanged(nameof(FilePreviewPaneWidth));
        OnPropertyChanged(nameof(HingeGapWidth));
        OnPropertyChanged(nameof(HasHingeGap));
        OnPropertyChanged(nameof(UsableContentHeight));
        QueueSubscriptionUpdate();
        FollowChatListVisibility();
    }

    [RelayCommand]
    private void ShowPage(string? page)
    {
        var previous = CaptureNavigation();
        if (Enum.TryParse<MobilePage>(page, ignoreCase: true, out var parsed))
            Page = parsed;

        // Opening a page from the drawer must dismiss it, or the page arrives behind the drawer.
        IsDrawerOpen = false;
        RememberNavigation(previous);
    }

    private readonly record struct PageNavigation(
        MobilePage Page, LibraryScope Scope, SettingsSection SettingsSection, bool IsDrawerOpen,
        Guid ChatId, string ChatTitle, string? Model);

    private PageNavigation CaptureNavigation() =>
        new(Page, Library.Scope, SettingsSection, IsDrawerOpen, Chat.ChatId, Chat.Title, Chat.Model);

    private void RememberNavigation(PageNavigation previous)
    {
        if (previous.Page == Page && (Page != MobilePage.Library || previous.Scope == Library.Scope))
            return;
        _pageHistory.Push(previous);
        OnPropertyChanged(nameof(CanGoBack));
    }

    private bool ReturnToPreviousPage()
    {
        if (!_pageHistory.TryPeek(out var previous))
            return false;
        if (previous.Page == MobilePage.Library && !Library.RequestScope(previous.Scope))
            return true;

        _pageHistory.Pop();
        if (previous.Page == MobilePage.Chat && previous.ChatId != Chat.ChatId)
        {
            ChatList.SelectedChatId = previous.ChatId;
            SearchChatList.SelectedChatId = previous.ChatId;
            _ = ActivateChatAsync(previous.ChatId, previous.ChatTitle, previous.Model, rememberPage: false,
                restoreBlankDraft: previous.ChatId == Guid.Empty);
        }
        else
            Page = previous.Page;
        if (previous.Page == MobilePage.Settings)
            SettingsSection = previous.SettingsSection;
        IsDrawerOpen = previous.IsDrawerOpen && !CanDockDrawer;
        OnPropertyChanged(nameof(CanGoBack));
        return true;
    }

    /// <summary>Dismisses whatever is stacked over the conversation.</summary>
    [RelayCommand]
    private void GoBack()
    {
        if (ComputerPicker is { IsOpen: true } picker)
        {
            picker.IsOpen = false;
            return;
        }
        if (IsWebAppInstallPromptOpen)
        {
            DismissWebAppInstall();
            return;
        }
        if (IsKeepChatsPromptOpen)
        {
            DismissKeepChats();
            return;
        }
        if (IsWebAppUpdateConfirmationOpen)
        {
            CancelWebAppUpdate();
            return;
        }

        if (!IsPaired && Connect.IsCodeStep)
        {
            Connect.BackCommand.Execute(null);
            return;
        }

        if (IsDisconnectConfirmationOpen)
        {
            IsDisconnectConfirmationOpen = false;
            return;
        }

        if (IsChatDefaultSheetOpen)
        {
            IsChatDefaultSheetOpen = false;
            return;
        }

        if (IsMyLumiSetupOpen)
        {
            CloseMyLumiSetup();
            return;
        }

        if (IsChatActionsOpen)
        {
            if (IsRenamingChat || IsConfirmingChatDelete)
                CancelChatAction();
            else
                IsChatActionsOpen = false;
            return;
        }

        if (IsProjectPickerOpen)
        {
            IsProjectPickerOpen = false;
            return;
        }

        if (DismissLaunchpadSheet())
            return;

        if (Page == MobilePage.Library && Library.DismissTopmostSurface())
            return;

        if (Page == MobilePage.Chat && Chat.DismissTopmostSheet())
            return;

        if (Page == MobilePage.Settings && SettingsSection != SettingsSection.None && IsSinglePane)
        {
            SettingsSection = SettingsSection.None;
            return;
        }

        if (ReturnToPreviousPage())
            return;

        if (Page == MobilePage.Library && Library.Scope == LibraryScope.Memories)
        {
            Page = MobilePage.Settings;
            return;
        }

        if (HasPageOverlay)
        {
            ShowHome();
            return;
        }

        if (IsReadingChatOverHome)
            IsDrawerOpen = true;
    }

    /// <summary>
    /// One pane, a chat (or a new one) in view: Back returns to the chat list. However wide the
    /// pane, the list is home, so Back from it leaves the app rather than returning to the chat.
    /// </summary>
    private bool IsReadingChatOverHome =>
        IsPaired && Page == MobilePage.Chat && !CanDockDrawer && !IsDrawerOpen;

    /// <summary>True when the system back gesture has something of ours to dismiss.</summary>
    public bool CanGoBack =>
        ComputerPicker?.IsOpen == true ||
        IsWebAppInstallPromptOpen ||
        IsKeepChatsPromptOpen ||
        (!IsPaired && Connect.IsCodeStep) ||
        IsWebAppUpdateConfirmationOpen ||
        IsDisconnectConfirmationOpen ||
        IsChatDefaultSheetOpen ||
        IsMyLumiSetupOpen ||
        IsChatActionsOpen ||
        IsProjectPickerOpen ||
        IsLaunchpadSurfaceOpen ||
        _pageHistory.Count > 0 ||
        (Page == MobilePage.Library && Library.HasOpenSurface) ||
        (Page == MobilePage.Chat && (Chat.HasOpenSheet || Chat.HasSidePanelOpen || Chat.HasPreview)) ||
        HasPageOverlay ||
        IsReadingChatOverHome;

    partial void OnPageChanged(MobilePage value)
    {
        IsWebAppInstallPromptOpen = false;
        IsWebAppUpdateConfirmationOpen = false;
        IsDisconnectConfirmationOpen = false;
        IsChatDefaultSheetOpen = false;
        IsMyLumiSetupOpen = false;
        IsProjectPickerOpen = false;
        CloseLaunchpadSheets();
        // A preview belongs to the chat it was opened from; another page leaves it behind.
        if (value != MobilePage.Chat)
        {
            Chat.CloseFilePreviewCommand.Execute(null);
            // The page covers the composer: a recording finishes, and its words land in their draft.
            Chat.FinishVoiceForLeaving();
        }
        var previousPage = _lastObservedPage;
        _lastObservedPage = value;
        OnPropertyChanged(nameof(IsChatPage));
        OnPropertyChanged(nameof(IsLibraryPage));
        OnPropertyChanged(nameof(IsSettingsPage));
        OnPropertyChanged(nameof(IsSearchPage));
        OnPropertyChanged(nameof(HasPageOverlay));
        NotifyPlaceChanged();
        if (_chatActivationOwnsSubscription)
        {
            // ActivateChatAsync installs the exact chat scope before its authoritative fetch.
        }
        else if (value == MobilePage.Chat
                 && previousPage != MobilePage.Chat
                 && Chat.ChatId != Guid.Empty)
        {
            _ = ReacquireVisibleChatAsync(Chat.ChatId);
        }
        else
        {
            QueueSubscriptionUpdate();
        }
        FollowChatListVisibility();
        if (value == MobilePage.Library && !_isOpeningAtLaunch)
            _ = RefreshSnapshotAsync();
        if (value == MobilePage.Search)
            _ = SearchChatList.RefreshFromServerAsync();
        if (value == MobilePage.Settings)
            ConnectionDiagnostics = Client.Stats.Snapshot().Summary;
        QueueResumeSave();
    }

    partial void OnIsDrawerOpenChanged(bool value)
    {
        if (value && Page == MobilePage.Chat)
            _pageHistory.Clear();
        // The chat list over the chat, rather than docked beside it, hides the composer as leaving the chat does.
        if (value && !CanDockDrawer)
            Chat.FinishVoiceForLeaving();
        OnPropertyChanged(nameof(IsNavigationOpen));
        OnPropertyChanged(nameof(NavigationToggleLabel));
        OnPropertyChanged(nameof(IsDrawerOverlay));
        OnPropertyChanged(nameof(IsDrawerVisible));
        OnPropertyChanged(nameof(ShowScrim));
        OnPropertyChanged(nameof(CanGoBack));
        if (!_chatActivationOwnsSubscription)
        {
            if (!value && IsChatTranscriptVisible && Chat.HasChat)
                _ = ReacquireVisibleChatAsync(Chat.ChatId);
            else
                QueueSubscriptionUpdate();
        }
        FollowChatListVisibility();
        QueueResumeSave();
    }

    partial void OnLayoutChanged(MobileLayoutState oldValue, MobileLayoutState newValue)
    {
        // Folding, unfolding or splitting the screen changes how many panes fit. Whatever was being
        // read stays in view; with nothing open, a single pane lands on the chat list.
        if (oldValue.CanShowTwoPanes != newValue.CanShowTwoPanes)
            IsDrawerOpen = !newValue.CanShowTwoPanes && IsPaired && Page == MobilePage.Chat && !Chat.HasChat;
        else if (oldValue.WidthClass != newValue.WidthClass && !IsPhoneLayout && Chat.HasChat)
            IsDrawerOpen = false;

        OnPropertyChanged(nameof(IsPhoneLayout));
        OnPropertyChanged(nameof(IsTwoPane));
        OnPropertyChanged(nameof(IsSinglePane));
        OnPropertyChanged(nameof(IsThreePane));
        OnPropertyChanged(nameof(ListPaneWidth));
        Chat.UseSidePanels = CanShowSidePanels;
        ReconcileSidebarWithSidePanel();
        NotifyFilePreviewLayoutChanged();
        SyncChatHiddenByPreview();
        OnPropertyChanged(nameof(SafeAreaSheetMargin));
        OnPropertyChanged(nameof(IsMessageEditCompact));
        OnPropertyChanged(nameof(MessageEditSheetMargin));
        NotifyNavigationLayoutChanged();
        NotifySettingsSectionChanged();
        OnPropertyChanged(nameof(HingeGapWidth));
        OnPropertyChanged(nameof(HasHingeGap));
        OnPropertyChanged(nameof(UsableContentHeight));
        OnPropertyChanged(nameof(HasWelcomeSpace));
        OnPropertyChanged(nameof(IsWelcomeVisible));
        // The initial browser layout can run before the event stream has registered.
        // Its bootstrap reconciles the actual layout once the PC can accept changes.
        if (!KeepsResume || IsConnected)
            QueueSubscriptionUpdate();
        FollowChatListVisibility();
    }

    /// <summary>
    /// How the app picks its theme. Three-way rather than a dark/light switch because "match my
    /// phone" is what most people actually want, and on Android the OS flips it on a schedule the
    /// app has no other way to follow.
    /// </summary>
    public enum ThemePreference
    {
        System,
        Light,
        Dark
    }

    partial void OnThemeChanged(ThemePreference value)
    {
        _settings.Theme = value.ToString();
        _store.Save(_settings);

        OnPropertyChanged(nameof(IsSystemTheme));
        OnPropertyChanged(nameof(IsLightTheme));
        OnPropertyChanged(nameof(IsDarkTheme));
        OnPropertyChanged(nameof(ThemeLabel));
        OnAppearanceChanged();
    }

    partial void OnSendWithEnterChanged(bool value)
    {
        _settings.SendWithEnter = value;
        _store.Save(_settings);
    }

    /// <summary>The theme in words, in the Appearance summary of the Settings list.</summary>
    public string ThemeLabel => Strings.Get(Theme.ToString());

    public bool IsEnglishLanguage => Language == "en";

    public bool IsHebrewLanguage => Language == "he";

    public IReadOnlyList<string> LanguageOptions { get; } =
        Strings.AvailableLanguages.Select(language => language.DisplayName).ToArray();

    public string? SelectedLanguageName
    {
        get => Strings.AvailableLanguages.First(language => language.Code == Strings.NormalizeLanguage(Language)).DisplayName;
        set
        {
            var code = Strings.AvailableLanguages.FirstOrDefault(language => language.DisplayName == value).Code;
            if (code is not null)
                SelectLanguage(code);
        }
    }

    public bool LanguageRestartRequired => Language != Strings.Language;

    partial void OnLanguageChanged(string value)
    {
        _settings.Language = value;
        _store.Save(_settings);
    }

    [RelayCommand]
    private void SelectLanguage(string? language)
    {
        if (language is not null && Strings.AvailableLanguages.Any(option => option.Code == language))
            Language = language;
    }

    /// <summary>Selected-state helpers for the settings segmented control.</summary>
    public bool IsSystemTheme => Theme == ThemePreference.System;

    public bool IsLightTheme => Theme == ThemePreference.Light;

    public bool IsDarkTheme => Theme == ThemePreference.Dark;

    [RelayCommand]
    private void SelectTheme(string? preference)
    {
        if (Enum.TryParse<ThemePreference>(preference, ignoreCase: true, out var parsed))
            Theme = parsed;
    }

    /// <summary>Called by the view whenever the visible surface changes size or posture.</summary>
    public void UpdateLayout(double width, double height, FoldPosture posture = FoldPosture.Flat,
        double hingeSize = 0, double hingePosition = 0)
    {
        var next = MobileLayoutState.From(width, height, posture, hingeSize, hingePosition).Following(Layout);
        // Only a phone gives up its list for want of height: a desktop window keeps it, as beside its own chats.
        if (IsDesktopHub)
            next = next with { PaneHeight = double.MaxValue };
        if (next != Layout)
            Layout = next;
    }

    /// <summary>
    /// The OS safe area (status bar, display cutout, gesture bar) plus any keyboard intrusion.
    ///
    /// <para>Held here rather than applied as padding on the shell so that <b>surfaces bleed to the
    /// edges while only content is inset</b> — which is what makes an app look like it owns the
    /// screen instead of sitting in a letterbox. Padding the shell pushed the drawer, the top bar
    /// and the conversation background all inside the safe area, leaving a black band under the
    /// status bar; every native app paints its chrome up into it and only keeps text and controls
    /// clear.</para>
    /// </summary>
    [ObservableProperty] private Thickness _safeArea;

    /// <summary>Top inset only — for the surfaces that must clear the status bar / cutout.</summary>
    public Thickness SafeAreaTop => new(0, SafeArea.Top, 0, 0);

    /// <summary>Bottom inset only — the gesture bar, or the keyboard when it is open.</summary>
    public Thickness SafeAreaBottom => new(0, 0, 0, SafeArea.Bottom);

    [ObservableProperty] private Thickness _composerSafeAreaBottom;

    /// <summary>Left/right insets, which a folded or rotated device can have.</summary>
    public Thickness SafeAreaSides => new(SafeArea.Left, 0, SafeArea.Right, 0);

    private double SheetGap => IsPhoneLayout ? 12 : 20;

    /// <summary>Keep the whole floating surface clear of cutouts, system bars and the keyboard.</summary>
    public Thickness SafeAreaSheetMargin => new(SafeArea.Left + SheetGap, SafeArea.Top + SheetGap,
        SafeArea.Right + SheetGap, SafeArea.Bottom + SheetGap);

    public bool IsMessageEditCompact =>
        UsableContentHeight > 0 && UsableContentHeight - SafeArea.Top - SafeArea.Bottom < 230;

    public Thickness MessageEditSheetMargin
    {
        get
        {
            var margin = SafeAreaSheetMargin;
            return IsMessageEditCompact
                ? new Thickness(margin.Left, SafeArea.Top, margin.Right, SafeArea.Bottom)
                : margin;
        }
    }

    /// <summary>On an unfolded phone or tablet, filters and notifications sit beside the list, clear of the hinge.</summary>
    public Thickness ProjectPickerSheetMargin
    {
        get
        {
            var margin = SafeAreaSheetMargin;
            var left = HasListBeside ? NavigationLeadingWidth + HingeGapWidth + SheetGap : margin.Left;
            var bottom = margin.Bottom + (Layout.Height - UsableContentHeight);
            // The sheet mirrors its margins in RTL, but a phone's drawer and hinge stay on the physical left. A desktop's
            // window mirrors its list too.
            return Strings.UiFlowDirection == FlowDirection.RightToLeft && !IsDesktopHub
                ? new Thickness(margin.Right, margin.Top, left, bottom)
                : new Thickness(left, margin.Top, margin.Right, bottom);
        }
    }

    /// <summary>
    /// True while the software keyboard is up.
    ///
    /// <para>The welcome panel is centred in the remaining space, so when the IME lifts the composer
    /// the panel ends up sitting directly on top of it. Typing is also the moment the user has
    /// stopped needing a greeting or a suggestion — they are already writing — so the whole panel
    /// goes away rather than just its lower half.</para>
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWelcomeVisible))]
    [NotifyPropertyChangedFor(nameof(CanApplyWebAppUpdate))]
    [NotifyCanExecuteChangedFor(nameof(ApplyWebAppUpdateCommand))]
    private bool _isKeyboardOpen;

    /// <summary>
    /// Whether the welcome panel (orb, greeting, starters) should be on screen.
    ///
    /// <para>Hiding the parts individually left the orb and greeting behind, which is what the
    /// composer then collided with. This is one decision for the whole panel.</para>
    /// </summary>
    public bool HasWelcomeSpace => IsDesktopHub || Layout.Height >= 500;

    // A chat that exists is never welcomed, even before its first message, as My Lumi's just after it is met.
    public bool IsWelcomeVisible => !Chat.HasChat && Chat.IsEmpty && !IsKeyboardOpen && HasWelcomeSpace;

    partial void OnSafeAreaChanged(Thickness value)
    {
        OnPropertyChanged(nameof(DrawerWidth));
        OnPropertyChanged(nameof(SidePanelSheetMargin));
        OnPropertyChanged(nameof(FilePreviewPaneMargin));
        OnPropertyChanged(nameof(SafeAreaTop));
        OnPropertyChanged(nameof(SafeAreaBottom));
        OnPropertyChanged(nameof(SafeAreaSides));
        OnPropertyChanged(nameof(SafeAreaSheetMargin));
        OnPropertyChanged(nameof(IsMessageEditCompact));
        OnPropertyChanged(nameof(MessageEditSheetMargin));
        OnPropertyChanged(nameof(ProjectPickerSheetMargin));
        NotifyIslandsChanged();
    }

    /// <summary>
    /// Reconnects using stored credentials and starts the capability-scoped event stream.
    /// </summary>
    public async Task StartAsync()
    {
        // A web invitation can complete pairing here and start the authenticated stream in turn.
        if (!IsPaired)
        {
            await Connect.InitializeAsync();
            return;
        }

        var restartOnboarding = false;
        await _startGate.WaitAsync();
        try
        {
            if (!IsPaired || !_isApplicationActive
                || Client.BaseUrl is not { Length: > 0 } baseUrl)
            {
                return;
            }

            var generation = Volatile.Read(ref _connectionGeneration);
            using var request = CreateConnectionRequest();

            // A host this phone already bootstrapped from proves its protocol again with the
            // stream's own snapshot, and a revoked token answers that request with 401. Skipping the
            // handshake saves a round trip on every resume.
            var startStream = true;
            var skipHandshake = Client.HasCompatibleBootstrap;
            if (!skipHandshake)
            {
                RemoteHello? hello = null;
                try
                {
                    var failures = 0;
                    while (hello is null)
                    {
                        try
                        {
                            hello = await Client.HelloAsync(baseUrl, request.Token, firstAttempt: failures == 0);
                        }
                        catch (OperationCanceledException) when (!request.IsCancellationRequested)
                        {
                            Trace.TraceWarning("[Mobile] The transport canceled the handshake attempt; retrying.");
                        }
                        if (hello is not null)
                            break;

                        if (!_isApplicationActive
                            || generation != Volatile.Read(ref _connectionGeneration)
                            || !IsPaired
                            || Client.State is RemoteLinkState.Unauthorized or RemoteLinkState.GatewaySignInRequired)
                        {
                            return;
                        }

                        // A transient resume/launch handshake failure happens before the SSE retry
                        // loop exists. The supervisor paces it like the stream, and stops trying
                        // while the PC stays unreachable until the network, a resume or Retry.
                        var delay = _connection.NextDelay(++failures);
                        await _connection.WaitAsync(delay, request.Token);
                    }
                }
                catch (OperationCanceledException) when (request.IsCancellationRequested)
                {
                    return;
                }
                if (!_isApplicationActive || generation != Volatile.Read(ref _connectionGeneration))
                    return;
                _connection.OnConnected();
                if (!RemoteProtocol.IsCompatibleVersion(hello.ProtocolVersion)
                    || !RemoteProtocol.HasRequiredCapabilities(hello.Capabilities))
                {
                    return;
                }

                if (!Client.SupportsScopedEvents || IsDesktopHub && !Client.SupportsDevices)
                {
                    ConnectionMessage = Strings.Get("VersionMismatch");
                    return;
                }

                if (!hello.IsPaired)
                {
                    ClearPairedState();
                    restartOnboarding = true;
                    startStream = false;
                }
            }

            if (startStream)
            {
                if (Client.IsEventStreamActive
                    && Client.State is RemoteLinkState.Connecting or RemoteLinkState.Connected)
                {
                    await UpdateEventSubscriptionForConnectionAsync(BuildEventSubscription());
                }
                else if (_isApplicationActive)
                {
                    await Client.StartEventStreamAsync(BuildEventSubscription(), skippedHandshake: skipHandshake);
                }
            }
        }
        finally
        {
            _startGate.Release();
        }

        if (restartOnboarding)
            await Connect.InitializeAsync();
    }

    public Task HandleConnectionLaunchAsync(MobileConnectionLaunchRequest request)
    {
        if (!IsPaired)
        {
            // Forgetting the active PC can leave other pairings. Their QR codes still need Hub's confirmation.
            var replacesSavedTunnel = Hub is { IsDesktop: false } && request.Invitation is not null
                && RemoteTunnelSignIn.IsOrigin(request.BaseUrl)
                && _settings.OtherComputers?.Exists(pc => pc.BaseUrl == request.BaseUrl) == true;
            if (!replacesSavedTunnel)
                return Connect.ApplyLaunchRequestAsync(request);
        }

        var current = Client.BaseUrl is { Length: > 0 } baseUrl
            ? LumiRemoteClient.NormalizeBaseUrl(baseUrl)
            : "";
        // An offline revocation can outlast the phone's tunnel grant. The old pairing
        // then can't get through the gateway even to learn that it was revoked.
        if (string.Equals(current, request.BaseUrl, StringComparison.OrdinalIgnoreCase)
            && (IsConnected || request.Invitation is null || Client.PhoneTunnel is not { IsPaired: true }))
            return Task.CompletedTask;

        if (Hub is not null)
            Hub.OpenAddress(request);
        else
            ConnectionMessage = Strings.Get("AlreadyPaired", HostName);
        return Task.CompletedTask;
    }

    private async Task OnPairedAsync(string baseUrl, string hostName)
    {
        if (_lifetime.IsCancellationRequested)
            return;
        await Client.StopEventStreamAsync();
        BeginConnectionGeneration();
        BeginHostGeneration();
        _settings.HostId = Client.PairedHostId;
        Client.Configure(baseUrl, Client.Token, _settings.HostId);
        ResetHostScopedState(_settings.Token);
        _settings.BaseUrl = baseUrl;
        _settings.Token = Client.Token ?? "";
        _settings.HostName = hostName;
        if (Hub is { IsDesktop: false })
            _settings.DiscoveryNetwork = HubPickerViewModel.NetworkOf(baseUrl) ?? RemoteNetwork.Tailscale;
        await _store.SavePairingAsync(_settings);

        // A phone that keeps its chats keeps the new PC's too.
        if (_settings.KeepsChats)
            await _copy.KeepAsync(_settings);

        HostName = hostName;
        _canAdoptDesktopActiveChat = !HasPendingShare;
        IsPaired = true;

        // A newly paired phone opens on the PC's chats, the app's home.
        ShowLaunchHome();

        // Notifications follow the phone to its new PC.
        if (NotificationsEnabled)
            ApplyNotificationConnection();

        await StartAsync();
    }

    public async Task NotifyApplicationDeactivatedAsync()
    {
        // The microphone closes with the app, and what was said still lands in its draft.
        Chat.FinishVoiceInBackground();
        Chat.Header.SetAppActive(false);
        SaveResumeState();
        YieldReadAhead();
        StoreChatList();
        _ = _copy.FlushAsync();
        var generation = Interlocked.Increment(ref _lifecycleGeneration);
        _isApplicationActive = false;
        // Only the system picker may cover the app, not the transfer before or after it.
        if (Chat.LiveBrowser is not { IsFilePickerOpen: true })
            Chat.CloseLiveBrowser();
        NotifyWebAppUpdateSafetyChanged();
        LogTransportSummary();

        // A live stream on a desktop that keeps background subscriptions quiet survives a short app
        // switch: a file picker, the share sheet or a glance elsewhere resumes without reconnecting.
        // A handshake, a retry pause or an older desktop stops at once, as before.
        // A page navigating to another computer is unloading, not pausing. WebKit rejects a
        // background subscription POST during that navigation; release this stream instead.
        var keepStream = !_leavingForAnotherComputer && _connection.BackgroundGrace > TimeSpan.Zero
                         && Client.SupportsResumePing
                         && Client.IsEventStreamActive
                         && Client.State == RemoteLinkState.Connected;
        _leavingForAnotherComputer = false;
        if (!keepStream)
            BeginConnectionGeneration();
        Task transport;
        await _lifecycleGate.WaitAsync();
        try
        {
            if (generation != Volatile.Read(ref _lifecycleGeneration) || _isApplicationActive)
                return;

            if (keepStream)
            {
                _connection.BeginBackgroundGrace(() => OnBackgroundGraceExpiredAsync(generation));
                transport = UpdateEventSubscriptionForConnectionAsync(BuildEventSubscription(), restartOnFailure: false);
                Volatile.Write(ref _backgroundSubscriptionUpdate, transport);
            }
            else
            {
                await Client.StopEventStreamAsync();
                return;
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }

        await transport;
    }

    public async Task NotifyApplicationActivatedAsync()
    {
        var generation = Interlocked.Increment(ref _lifecycleGeneration);
        var wasInBackground = !_isApplicationActive;
        _isApplicationActive = true;
        Chat.Header.SetAppActive(true);
        if (wasInBackground)
            Chat.LiveBrowser?.ResumeAfterPicker();
        NotifyWebAppUpdateSafetyChanged();
        FollowConnection(restart: true);
        // The user may have allowed or blocked notifications in the system's settings meanwhile.
        if (NotificationsEnabled)
        {
            ApplyNotificationConnection();
            RefreshNotificationState();
        }
        OfferPhoneSetupIfUseful();
        Task transport;
        await _lifecycleGate.WaitAsync();
        try
        {
            if (generation != Volatile.Read(ref _lifecycleGeneration) || !_isApplicationActive)
                return;

            if (_connection.EndBackgroundGrace()
                && Client.IsEventStreamActive
                && Client.State == RemoteLinkState.Connected)
            {
                transport = ResumeKeptStreamAsync(generation);
            }
            else
            {
                if (wasInBackground && Client.IsEventStreamActive)
                {
                    // The grace expired (possibly while the process was frozen), or the kept
                    // stream failed while we were away. Don't reuse it or its backoff.
                    BeginConnectionGeneration();
                    await Client.StopEventStreamAsync();
                }

                _connection.RetryNow();
                transport = StartAsync();
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }

        // A prior scope POST or handshake can be waiting on a sleeping network. The lifecycle
        // gate orders changes to the stream, not waits for that network to answer.
        await transport;
    }

    private async Task OnBackgroundGraceExpiredAsync(long lifecycleGeneration)
    {
        try
        {
            await _lifecycleGate.WaitAsync();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (_isApplicationActive || lifecycleGeneration != Volatile.Read(ref _lifecycleGeneration))
                return;

            BeginConnectionGeneration();
            await Client.StopEventStreamAsync();
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>
    /// Brings a stream kept through the background grace back to the foreground: the desktop pushes
    /// a ping in response, and a stream that stays silent is replaced.
    /// </summary>
    private async Task ResumeKeptStreamAsync(long lifecycleGeneration)
    {
        var connectionGeneration = Volatile.Read(ref _connectionGeneration);
        var routeEpoch = Client.EventStreamRouteEpoch;
        using var request = CreateConnectionRequest();
        using var budget = new CancellationTokenSource(_connection.ResumeProbeTimeout, _connection.Time);
        using var resume = CancellationTokenSource.CreateLinkedTokenSource(request.Token, budget.Token);
        var background = Volatile.Read(ref _backgroundSubscriptionUpdate);
        var receivedFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long? framesBeforeProbe = null;
        void OnFrame(RemoteEventFrame _) => receivedFrame.TrySetResult();
        try
        {
            // A replacement opened during the wait should already start with foreground scope.
            Client.StageEventSubscription(BuildEventSubscription());
            await background.WaitAsync(resume.Token);
            if (!IsCurrentForeground(lifecycleGeneration, connectionGeneration))
                return;

            framesBeforeProbe = Client.ReceivedFrameCount;
            Client.FrameReceived += OnFrame;
            try
            {
                var accepted = await Client.UpdateEventSubscriptionAsync(
                    BuildEventSubscription(), resume.Token, restartOnFailure: false);
                resume.Token.ThrowIfCancellationRequested();
                if (!accepted)
                {
                    await RestartEventStreamAsync(lifecycleGeneration, connectionGeneration,
                        (routeEpoch, Client.ReceivedFrameCount));
                    return;
                }

                await receivedFrame.Task.WaitAsync(resume.Token);
            }
            finally
            {
                Client.FrameReceived -= OnFrame;
            }
        }
        catch (OperationCanceledException)
        {
            if (request.IsCancellationRequested || !IsCurrentForeground(lifecycleGeneration, connectionGeneration))
                return;

            if (!budget.IsCancellationRequested)
                throw;

            if (!background.IsCompleted)
            {
                _ = Interlocked.CompareExchange(ref _backgroundSubscriptionUpdate, Task.CompletedTask, background);
                // A replacement may already have registered during the wait. Apply any staged
                // navigation it missed; a replacement still bootstrapping does this on arrival.
                if (routeEpoch != Client.EventStreamRouteEpoch && Client.State == RemoteLinkState.Connected)
                    QueueSubscriptionUpdate();
            }

            if (!receivedFrame.Task.IsCompleted
                && (framesBeforeProbe is null || Client.ReceivedFrameCount == framesBeforeProbe))
            {
                await RestartEventStreamAsync(lifecycleGeneration, connectionGeneration,
                    (routeEpoch, framesBeforeProbe ?? Client.ReceivedFrameCount));
                return;
            }
        }

        if (IsCurrentForeground(lifecycleGeneration, connectionGeneration)
            && routeEpoch == Client.EventStreamRouteEpoch)
            CatchUpAfterBackground();
    }

    private bool IsCurrentForeground(long lifecycleGeneration, long connectionGeneration) =>
        _isApplicationActive
        && lifecycleGeneration == Volatile.Read(ref _lifecycleGeneration)
        && connectionGeneration == Volatile.Read(ref _connectionGeneration);

    private async Task RestartEventStreamAsync(long lifecycleGeneration, long connectionGeneration,
        (long RouteEpoch, long FrameCount)? resumeProbe = null)
    {
        try
        {
            await _lifecycleGate.WaitAsync(_lifetime.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return;
        }

        Task start;
        try
        {
            if (!IsCurrentForeground(lifecycleGeneration, connectionGeneration))
                return;

            if (resumeProbe is { } probe)
            {
                if (!await Client.TryStopSilentEventStreamAsync(probe.RouteEpoch, probe.FrameCount))
                    return;

                Trace.TraceWarning("[Mobile] Could not restore the kept stream after resuming; reconnecting.");
                BeginConnectionGeneration();
            }
            else
            {
                BeginConnectionGeneration();
                await Client.StopEventStreamAsync();
            }
            start = StartAsync();
        }
        finally
        {
            _lifecycleGate.Release();
        }

        await start;
    }

    /// <summary>The desktop kept the stream quiet while the app was away; read what may have moved.</summary>
    private void CatchUpAfterBackground()
    {
        if (Page == MobilePage.Chat && Chat.ChatId != Guid.Empty)
            _ = RefreshTranscriptAsync();
        if (FollowsChatList && !LoadsUnfilteredListFromStream)
            _ = ChatList.RefreshFromServerAsync();
        if (Page == MobilePage.Search)
            _ = SearchChatList.RefreshFromServerAsync();
        if (Page == MobilePage.Library)
            _ = RefreshSnapshotAsync();
    }

    private void OnNetworkRestored() => _post(() =>
    {
        if (!_isApplicationActive || !IsPaired)
            return;

        if (Client.IsEventStreamActive && Client.State == RemoteLinkState.Connected)
        {
            // The tunnel may survive a network move, but a stream silent since then can be stuck
            // until its silence deadline. A fresh stream is cheap with cached sections.
            if (Client.TimeSinceLastFrame is not { } silent
                || silent >= _connection.StaleStreamAfterNetworkChange)
            {
                _ = RestartEventStreamAsync(
                    Volatile.Read(ref _lifecycleGeneration), Volatile.Read(ref _connectionGeneration));
            }

            return;
        }

        if (!Client.IsEventStreamActive)
            _ = StartAsync();
    });

    private void LogTransportSummary()
    {
        var stats = Client.Stats.Snapshot();
        _post(() => ConnectionDiagnostics = stats.Summary);
        Trace.TraceInformation("[Mobile] Transport " + stats.Details);
    }

    private RemoteEventSubscription BuildEventSubscription(
        bool receiveLatest = false,
        bool reportTranscriptVersion = false) => new()
    {
        WindowId = Client.WindowId,
        Generation = Interlocked.Increment(ref _subscriptionGeneration),
        ChatId = Page == MobilePage.Chat && Chat.ChatId != Guid.Empty
            ? Chat.ChatId
            : null,
        IncludeChatList = FollowsChatList || Page == MobilePage.Search ||
                          Chat.GetPendingSendReconciliations().Any(send => send.ChatId == Guid.Empty),
        IncludeLibrary = Page == MobilePage.Library,
        CompactTranscript = Client.SupportsCompactTranscript,
        IsForeground = _isApplicationActive,
        StreamIntervalMs = RemoteProtocol.MobileStreamIntervalMs,
        CompactStatus = true,
        ChatRowPatches = true,
        ScopedPayloads = Client.SupportsScopedPayloads,
        // Even in a project, opening the drawer primes My Lumi from the all-chats feed.
        LoadUnfilteredChatList = Client.SupportsScopedPayloads && FollowsChatList,
        IncludeLaunchpad = Page == MobilePage.Chat && !Chat.HasChat && !IsDrawerOverlay,
        IsChatCovered = IsTranscriptCovered,
        OpenWork = Client.SupportsWorkCards ? [.. Chat.OpenWork] : null,
        TranscriptInterest = !Client.SupportsScopedPayloads
            ? RemoteTranscriptInterest.Latest
            : IsTranscriptCovered ? RemoteTranscriptInterest.Covered
            : Chat.IsLatestWindow || receiveLatest ? RemoteTranscriptInterest.Latest
            : RemoteTranscriptInterest.History,
        ReportTranscriptVersion = reportTranscriptVersion
    };

    private void QueueSubscriptionUpdate()
    {
        // An open in progress sends the scope it reads its chat under.
        if (!_isApplicationActive || _chatActivationOwnsSubscription)
            return;

        var subscription = BuildEventSubscription();
        _ = UpdateEventSubscriptionForConnectionAsync(subscription);
    }

    /// <summary>
    /// Sends a scope for this connection. Returns the transcript version the desktop reported for it, when one was
    /// asked for and the scope is now confirmed on the live stream.
    /// </summary>
    private async Task<string?> UpdateEventSubscriptionForConnectionAsync(
        RemoteEventSubscription subscription, bool restartOnFailure = true)
    {
        using var request = CreateConnectionRequest();
        try
        {
            if (subscription.IsForeground)
            {
                // The desktop only pings on a background-to-foreground transition. Don't let
                // foreground navigation overtake the background update on a different socket.
                var background = Volatile.Read(ref _backgroundSubscriptionUpdate);
                if (!background.IsCompleted)
                {
                    Client.StageEventSubscription(subscription);
                    return null; // Resume sends the latest scope once the background update finishes.
                }
            }

            var update = await Client.UpdateEventSubscriptionReportingAsync(
                subscription, request.Token, restartOnFailure);
            return update.TranscriptVersion;
        }
        catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested)
        {
            // Navigation, host switching, or Android backgrounding superseded this scope.
            return null;
        }
    }

    private async Task ReacquireVisibleChatAsync(Guid chatId)
    {
        if (_chatActivationOwnsSubscription)
            return; // The open subscribes and reads the chat itself.

        await UpdateEventSubscriptionForConnectionAsync(BuildEventSubscription());
        // Under the list on a single pane the chat is fetched when the list uncovers it.
        if (!_isApplicationActive || Page != MobilePage.Chat || IsTranscriptCovered || Chat.ChatId != chatId)
            return;

        await RefreshTranscriptAsync();
    }

    private void ResetHostScopedState(string previousPairing)
    {
        YieldReadAhead();
        _readAheadDone.Clear();
        _chatListMoved = false;
        // The previous PC's chats leave the phone with it.
        _ = ForgetChatsAsync([previousPairing]);
        _resumeSave?.Dispose();
        _resumeSave = null;
        _savedResume = null;
        _recoveryDrafts = null;
        _pendingReadStateResults.Clear();
        _adoptedChatSummary = null;
        IsWebAppInstallPromptOpen = false;
        IsWebAppUpdateRequested = false;
        IsWebAppUpdateConfirmationOpen = false;
        _sendReconciliationCandidates = [];
        Interlocked.Increment(ref _sendReconciliationVersion);
        _readWatermarks.Clear();
        _pageHistory.Clear();
        ApplyChatDefaults(null);
        ResetMyLumiSetup();
        Client.Stats.Reset();
        // A new PC starts a fresh retry streak instead of inheriting the previous PC's give-up.
        _connection.RetryNow();
        IsConnectionOffline = false;
        IsDisconnectConfirmationOpen = false;
        _canAdoptDesktopActiveChat = true;
        ResetChatFilters();
        ActiveProjectId = null;
        ResetTranscriptNavigation();
        Chat.ResetHostState();
        DrawerInbox = null;
        IsNeedsYouSheetOpen = false;
        ApplyNewChatExperience(null);
        ChatList.SelectedChatId = Guid.Empty;
        ChatList.Clear();
        ChatList.SearchText = "";
        SearchChatList.SelectedChatId = Guid.Empty;
        SearchChatList.Clear();
        SearchChatList.SearchText = "";
        SearchChatList.ProjectFilterId = null;
        ApplyLibrary(new RemoteLibrary(), reconcileSelections: false);
        _hasFullLibrary = false;
        Library.ResetHostState();
        ActionChat = null;
        IsChatActionsOpen = false;
        Page = MobilePage.Chat;
        IsDrawerOpen = false;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack))]
    [NotifyPropertyChangedFor(nameof(CanDragDrawer))]
    [NotifyPropertyChangedFor(nameof(CanApplyWebAppUpdate))]
    [NotifyCanExecuteChangedFor(nameof(ApplyWebAppUpdateCommand))]
    private bool _isDisconnectConfirmationOpen;

    [RelayCommand]
    private void OpenDisconnectConfirmation() => IsDisconnectConfirmationOpen = true;

    [RelayCommand]
    private void CancelDisconnect() => IsDisconnectConfirmationOpen = false;

    [RelayCommand]
    private async Task ForgetPcAsync()
    {
        if (Client.Token is { Length: > 0 })
        {
            try
            {
                var result = await Client.SendCommandAsync(
                    new RemoteCommand(RemoteProtocol.Actions.RevokeDevice),
                    _connectionLifetime.Token);
                if (!result.Ok)
                {
                    ConnectionMessage = result.Error ?? Strings.Get("RevokeFailed");
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                ConnectionMessage = Strings.Get("RevokeFailed");
                return;
            }
        }

        await ClearPairedStateAsync();
    }

    [RelayCommand]
    private Task ForgetPcLocallyAsync() => ClearPairedStateAsync();

    private async Task ClearPairedStateAsync()
    {
        await Client.StopEventStreamAsync();
        ClearPairedState();
    }

    private void ClearPairedState()
    {
        var previous = new RemoteComputer(HostName, _settings.BaseUrl);
        var previousPairing = _settings.Token;
        BeginConnectionGeneration();
        BeginHostGeneration();

        _settings.BaseUrl = "";
        _settings.HostId = null;
        _settings.Token = "";
        _settings.HostName = "";
        _store.Save(_settings);

        Client.PhoneTunnel?.Forget();
        Client.Configure("", null);
        IsPaired = false;
        IsConnected = false;
        IsHostReady = false;
        HostName = "";
        _pcNotificationsEnabled = null;
        _pcAwayMinutes = null;
        _pcWebPushKey = null;
        ApplyNotificationConnection();
        Connect.Reset();
        ResetHostScopedState(previousPairing);
        if (previous.BaseUrl.Length > 0)
            _ = Hub?.OnRevokedAsync(this, previous);
    }

    private Task RestartOnboardingAsync()
    {
        ClearPairedState();
        return Connect.InitializeAsync();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (IsConnectionOffline)
            await RetryConnectionAsync();
        await RefreshSnapshotAsync();
        ConnectionDiagnostics = Client.Stats.Snapshot().Summary;
    }

    public Task RefreshSnapshotAsync() => RefreshSnapshotAsync(catalogsOnly: false);

    private async Task RefreshSnapshotAsync(bool catalogsOnly, bool refreshAgentModels = false)
    {
        var requestVersion = Interlocked.Increment(ref _snapshotRefreshVersion);
        await _snapshotRefreshGate.WaitAsync();
        try
        {
            if (requestVersion != Volatile.Read(ref _snapshotRefreshVersion))
                return;

            var generation = Volatile.Read(ref _connectionGeneration);
            using var request = CreateConnectionRequest();
            RemoteSnapshot? snapshot;
            // The response may be older than chat-list pushes that land while it travels.
            var chatListReadStartedAt = ChatList.BeginFirstPageRead();
            var chatListReadHandedOff = false;
            try
            {
                try
                {
                    // Sections the phone already holds at their current version come back empty,
                    // so a navigation refresh only pays for what actually changed.
                    var scope = BuildEventSubscription();
                    if (catalogsOnly)
                    {
                        scope.IncludeChatList = false;
                        scope.IncludeLaunchpad = false;
                    }
                    snapshot = await Client.GetSnapshotAsync(_copy.KnownSections, request.Token, scope, refreshAgentModels);
                }
                catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested)
                {
                    return;
                }
                if (snapshot is null)
                    return;

                chatListReadHandedOff = true;
                _post(() =>
                {
                    var applied = false;
                    try
                    {
                        if (generation == Volatile.Read(ref _connectionGeneration)
                            && requestVersion == Volatile.Read(ref _snapshotRefreshVersion))
                        {
                            ApplySnapshot(snapshot, SnapshotSource.ManualRefresh);
                            applied = true;
                        }
                    }
                    finally
                    {
                        ChatList.EndFirstPageRead(chatListReadStartedAt, applied);
                    }
                });
            }
            finally
            {
                if (!chatListReadHandedOff)
                    ChatList.EndFirstPageRead(chatListReadStartedAt, applied: false);
            }
        }
        finally
        {
            _snapshotRefreshGate.Release();
        }
    }

    private void ApplySnapshot(RemoteSnapshot snapshot, SnapshotSource source)
    {
        NotifyChatCapabilities();
        if (!snapshot.IsPartial)
            RestoreFilterPreference();
        var shouldAdoptDesktopChat =
            _canAdoptDesktopActiveChat &&
            !Chat.HasChat &&
            !Chat.HasStagedBlankState;
        var didAdoptDesktopChat = false;
        var parts = _copy.Take(snapshot);
        var chats = parts.Chats;

        // Exactly one snapshot gets to choose the launch surface. Reconnects and later catalog
        // refreshes are data updates, not navigation commands.
        _canAdoptDesktopActiveChat = false;

        // A snapshot that omits the host name must not erase the name we paired with.
        if (!string.IsNullOrWhiteSpace(snapshot.HostName))
        {
            HostName = snapshot.HostName;
            if (IsPaired && _settings.HostName != HostName)
            {
                _settings.HostName = HostName;
                _store.Save(_settings);
            }
        }

        // The desktop's own Copilot state is NOT the phone's link state. Assigning it to
        // IsConnected here clobbered the link the instant the first snapshot landed, which left the
        // phone permanently "offline" whenever the PC was still warming up its Copilot session.
        IsHostReady = snapshot.IsConnected;

        // Only the link owner may describe the link; a snapshot can only describe the host.
        if (IsConnected)
            ConnectionMessage = snapshot.ConnectionStatus;

        // A list searched or filtered on the phone while the PC was away is the PC's to answer now.
        var answeredHere = _answeredChatListFromCopy;
        _answeredChatListFromCopy = false;
        if (parts.SettingsChanged && parts.Settings is { } pcSettings)
            ApplyPcNotificationSettings(pcSettings);
        Chat.ApplyRemoteProtocolVersion(snapshot.ProtocolVersion);
        ShowSnapshot(snapshot, answeredHere ? parts with { ChatsChanged = chats is not null } : parts);
        if (parts.ChatsChanged && chats is not null)
        {
            _chatListMoved = false;
            KeepListedChats(chats);
        }
        if ((snapshot.NewChat ?? (parts.SettingsChanged ? parts.Settings?.NewChat : null)) is { } launchpad)
            _copy.StoreLaunchpad(launchpad);

        // Adopt the desktop's active chat on first connect so the phone opens where the PC left off.
        if (!snapshot.IsPartial &&
            shouldAdoptDesktopChat &&
            snapshot.ActiveChatId is { } activeChatId &&
            activeChatId != Guid.Empty)
        {
            var activeChat = snapshot.ActiveChat
                ?? chats?.Groups
                    .SelectMany(group => group.Chats)
                    .FirstOrDefault(chat => chat.Id == activeChatId);

            _adoptedChatSummary = activeChat;
            ResetTranscriptNavigation();
            Chat.Reset(activeChatId, activeChat?.Title ?? Strings.Get("Chat"), activeChat?.LastModelUsed);
            PresentKnownCompanion(activeChatId, activeChat);
            Chat.IsLoading = true;
            ChatList.SelectedChatId = activeChatId;
            didAdoptDesktopChat = true;
        }

        if (source == SnapshotSource.Bootstrap)
        {
            BootstrapSnapshotCount++;
            RefreshNotificationState();
            OfferPhoneSetupIfUseful();
            SendFromNotificationWhenReady();
        }

        if (!snapshot.IsPartial && (parts.ChatsChanged || source == SnapshotSource.Bootstrap))
            UpdateSendReconciliationCandidates(chats ?? new RemoteChatPage(), snapshot.ActiveChatId);
        QueueSubscriptionUpdate();
        QueueReadAhead();

        if (Chat.ChatId != Guid.Empty
            && (source == SnapshotSource.Bootstrap
                || (source == SnapshotSource.ManualRefresh && didAdoptDesktopChat)))
        {
            _ = RefreshTranscriptAsync();
        }
    }

    /// <summary>Shows a snapshot's lists and catalogs, the PC's or the phone's copy of them.</summary>
    private void ShowSnapshot(RemoteSnapshot snapshot, SnapshotParts parts)
    {
        var settings = parts.SettingsChanged ? parts.Settings : null;
        if (settings is not null)
            UserName = settings.UserName;

        if (!snapshot.IsPartial)
        {
            if (parts is { ChatsChanged: true, Chats: { } chats })
            {
                if (ChatList.UsesUnfilteredPage)
                    ChatList.Apply(chats);
                else
                {
                    ChatList.ApplyCompanionPage(chats);
                    _ = ChatList.RefreshFromServerAsync();
                }
            }
            if (Page == MobilePage.Search && parts.ChatsChanged)
                _ = SearchChatList.RefreshFromServerAsync();
            if (parts is { LibraryChanged: true, Library: { } library })
                ApplyLibrary(library, reconcileSelections: false, catalogOnly: snapshot.LibraryCatalogOnly);
        }
        if (settings is not null)
        {
            Chat.ApplyCatalogs(settings);
            ApplyChatDefaults(Client.SupportsChatDefaults ? settings : null);
            ApplyMyLumiCatalog(settings);
            if (!Client.SupportsScopedPayloads || settings.NewChat is not null)
                ApplyNewChatExperience(settings.NewChat);
        }
        if (snapshot.NewChat is { } newChat)
            ApplyNewChatExperience(newChat);
    }

    private void UpdateSendReconciliationCandidates(RemoteChatPage page, Guid? activeChatId = null)
    {
        // These are candidates only. A running sidebar row or the desktop's active chat cannot
        // acknowledge a send; only its matching persisted user-message request ID can.
        _sendReconciliationCandidates = (activeChatId is { } active ? new[] { active } : [])
            .Concat(page.Groups.SelectMany(group => group.Chats)
                .OrderByDescending(chat => chat.UpdatedAt).Select(chat => chat.Id))
            .Concat(_sendReconciliationCandidates)
            .Where(id => id != Guid.Empty && !page.RemovedChatIds.Contains(id))
            .Distinct()
            .Take(8)
            .ToArray();
        _ = ReconcilePendingSendsAsync();
    }

    internal async Task ReconcilePendingSendsAsync()
    {
        if (!_isApplicationActive || !IsConnected || Chat.SendCommand.IsRunning)
            return;

        var version = Interlocked.Increment(ref _sendReconciliationVersion);
        var generation = Volatile.Read(ref _connectionGeneration);
        await _sendReconciliationGate.WaitAsync();
        try
        {
            if (version != Volatile.Read(ref _sendReconciliationVersion) ||
                generation != Volatile.Read(ref _connectionGeneration))
                return;

            var pending = Chat.GetPendingSendReconciliations();
            using var request = CreateConnectionRequest();
            foreach (var send in pending)
            {
                var candidates = send.ChatId == Guid.Empty
                    ? _sendReconciliationCandidates
                    : new[] { send.ChatId };
                foreach (var chatId in candidates)
                {
                    if (version != Volatile.Read(ref _sendReconciliationVersion))
                        return;

                    // Read the send's position, not an arbitrarily large reply's latest tail.
                    // A missing receipt stays ambiguous; this path never posts a command.
                    var transcript = await Client.GetTranscriptAsync(
                        chatId, send.BeforeMessageIndex, maxItems: 1, request.Token);
                    if (transcript?.ChatId != chatId ||
                        !transcript.Turns.SelectMany(turn => turn.Items).Any(item =>
                            item.Kind == RemoteProtocol.ItemKinds.User &&
                            string.Equals(item.RequestId, send.RequestId, StringComparison.Ordinal)))
                        continue;

                    PostForConnection(generation, () =>
                    {
                        if (Chat.TryReconcilePendingSend(send, transcript))
                        {
                            if (string.Equals(ConnectionMessage, send.ErrorText, StringComparison.Ordinal))
                                ConnectionMessage = null;
                            QueueSubscriptionUpdate();
                        }
                    });
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (
            generation != Volatile.Read(ref _connectionGeneration) || _lifetime.IsCancellationRequested)
        {
            // Backgrounding or changing PCs superseded this read-only confirmation pass.
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Mobile] Send receipt reconciliation failed: {ex}");
        }
        finally
        {
            _sendReconciliationGate.Release();
        }
    }

    private void OnChatActivated(Guid chatId, string title, string? model)
    {
        ChatList.SelectedChatId = chatId;
        SearchChatList.SelectedChatId = chatId;
        // What the phone shows about this chat is read now.
        if (chatId != Guid.Empty && IsNotificationsAvailable)
            NotificationPlatform.ClearChat(chatId);
        _ = ActivateChatAsync(chatId, title, model);
    }

    /// <summary>A result may be older than any page the list loaded, so the open chat keeps its summary, parent and all.</summary>
    private void OnSearchResultActivated(Guid chatId, string title, string? model)
    {
        _adoptedChatSummary = SearchChatList.FindLoadedChat(chatId);
        OnChatActivated(chatId, title, model);
    }

    private void PromoteActiveChat(
        Guid chatId,
        string? preview,
        bool isNewChat = false)
    {
        // A chat opened from search may be older than any page the list loaded: its row keeps its family.
        var summary = _adoptedChatSummary?.Id == chatId ? _adoptedChatSummary : null;
        ChatList.PromoteChat(new RemoteChat
        {
            Id = chatId,
            Title = Chat.Title,
            Preview = preview,
            ProjectId = Guid.TryParse(Chat.ProjectValue, out var projectId) ? projectId : null,
            ProjectName = Chat.ProjectName,
            AgentId = Guid.TryParse(Chat.AgentValue, out var agentId) ? agentId : null,
            AgentName = Chat.AgentName,
            AgentGlyph = Chat.AgentGlyph,
            MessageCount = 1,
            UpdatedAt = DateTimeOffset.Now,
            IsRunning = true,
            IsSessionActive = true,
            HasUnreadMessages = Chat.ChatId == chatId && Chat.HasUnreadMessages == true,
            LastModelUsed = Chat.Model,
            Tag = summary?.Tag,
            ParentChatId = summary?.ParentChatId,
            ParentChatTitle = summary?.ParentChatTitle,
            SubChatCount = summary?.SubChatCount ?? 0
        }, isNewChat);
    }

    private string? LatestUserPreview() => Chat.Turns
        .SelectMany(turn => turn.Items)
        .OfType<UserTurnItemViewModel>()
        .LastOrDefault()
        ?.Text;

    private async Task ActivateChatAsync(
        Guid chatId,
        string title,
        string? model,
        bool rememberPage = true,
        bool restoreBlankDraft = false)
    {
        var previous = CaptureNavigation();
        // From this point on the phone owns navigation. A delayed/reconnect snapshot must not jump
        // away from either the selected chat or a deliberately blank New Chat surface.
        _canAdoptDesktopActiveChat = false;
        if (chatId != Guid.Empty && Chat.ChatId == chatId)
        {
            // The fresh read below owns this reopen, not a refresh started before the tap.
            // Keep an explicit history navigation in progress on its chosen page.
            lock (_transcriptRefreshSync)
            {
                if (!HasUserNavigationLocked())
                    _transcriptRequestVersion++;
            }
            _mobileUnreadToAcknowledge = Guid.Empty;
            // A chat restored at launch is laid out as My Lumi once its row says it is.
            PresentKnownCompanion(chatId);
            ShowActivatedChat(ownsSubscription: true);
            if (rememberPage)
                RememberNavigation(previous);
            await ReacquireVisibleChatAsync(chatId);
            return;
        }

        YieldReadAhead();
        ResetTranscriptNavigation();
        if (chatId != Guid.Empty)
            _mobileUnreadToAcknowledge = Guid.Empty;
        var activation = _transcriptSurfaceGeneration;
        var connection = Volatile.Read(ref _connectionGeneration);
        // The open sends the one scope it reads the chat under; what resetting the chat changes is part of it.
        _chatActivationOwnsSubscription = chatId != Guid.Empty;
        try
        {
            // The new chat left on this computer before a switch is still here whole; after a restart only its text is.
            Chat.Reset(chatId, title, model, isLoading: chatId != Guid.Empty,
                restoreBlankDraft: restoreBlankDraft || _recoveryDrafts?.ContainsKey(Guid.Empty) == true);
        }
        finally
        {
            _chatActivationOwnsSubscription = false;
        }
        PresentKnownCompanion(chatId);
        if (TakeRecoveryDraft(chatId) is { } draft)
        {
            Chat.PromptText = draft.Prompt;
            Chat.RestoreChatReferences(draft.References);
        }

        // Picking a chat is the drawer's whole purpose, so get out of the way and show it.
        ShowActivatedChat(ownsSubscription: chatId != Guid.Empty);
        if (rememberPage)
            RememberNavigation(previous);

        // A blank chat has nothing on the PC yet — it is created on first send. Asking the desktop
        // to open Guid.Empty would fail, and flagging it as loading would spin forever.
        if (chatId == Guid.Empty)
        {
            Chat.IsLoading = false;

            // The project lens supplies the default for a fresh draft, not for one that already
            // made a project choice (which can explicitly be No project).
            if (!Chat.HasPendingProjectSelection && ActiveProjectId is { } projectId)
            {
                Chat.ProjectValue = projectId.ToString();
                Chat.ProjectName = ActiveProject;
            }

            if (IsConnected)
            {
                if (Client.SupportsScopedPayloads)
                {
                    await UpdateEventSubscriptionForConnectionAsync(BuildEventSubscription());
                    if (Chat.ChatId == Guid.Empty && connection == Volatile.Read(ref _connectionGeneration))
                        await RefreshSnapshotAsync(catalogsOnly: true);
                }
                else
                    await RefreshSnapshotAsync();
            }
            return;
        }

        var readsEarly = ReadsChatEarly();
        if (readsEarly)
        {
            lock (_transcriptRefreshSync)
                _earlyReadSurface = activation;
        }

        Chat.IsLoading = true;
        var isOffline = false;
        string? subscribedVersion = null;
        try
        {
            // The phone's copy shows the chat at once. A previous visit's unread mark isn't part of this open: only a
            // fresh read can bind it. Storage that is slow to answer doesn't keep the PC from being asked.
            var copy = ShowChatFromCopyAsync(chatId);
            if (!copy.IsCompleted)
                await Task.WhenAny(copy, Task.Delay(CopyAnswerWait, _connection.Time));
            var shown = copy.IsCompleted ? await copy : null;
            if (activation != _transcriptSurfaceGeneration || Chat.ChatId != chatId)
                return;

            isOffline = IsConnectionOffline;
            if (!isOffline)
            {
                // The chat is read while its subscription is on its way rather than after it, unless nothing says that
                // the phone's copy is behind: then the read made after the subscription only has to confirm it.
                var readsFirst = readsEarly
                    && (shown?.TranscriptVersion is null || FindKnownChat(chatId) is { } row && !_copy.IsCurrent(row));
                if (readsFirst)
                {
                    _ = RequestTranscriptRefreshAsync(
                        beforeMessageIndex: null,
                        TranscriptRefreshKind.Refresh,
                        showLoading: false,
                        cancelActive: false);
                }
                subscribedVersion = await UpdateEventSubscriptionForConnectionAsync(
                    BuildEventSubscription(reportTranscriptVersion: readsFirst));
            }
        }
        finally
        {
            if (readsEarly)
            {
                lock (_transcriptRefreshSync)
                {
                    if (_earlyReadSurface == activation)
                        _earlyReadSurface = null;
                }
            }
        }

        if (isOffline)
        {
            // Nothing can be asked now; the chat is read when the PC is back.
            Client.StageEventSubscription(BuildEventSubscription());
            await SettleWithoutPcAsync();
            return;
        }

        if (activation != _transcriptSurfaceGeneration
            || connection != Volatile.Read(ref _connectionGeneration) || Chat.ChatId != chatId)
            return;

        // What was read before the subscription is confirmed by a read after it, once those reads are done, or by
        // the version the desktop reported with the subscription.
        var confirmLater = false;
        if (readsEarly)
        {
            lock (_transcriptRefreshSync)
            {
                confirmLater = IsEarlyReadQueuedLocked(activation);
                if (confirmLater)
                {
                    _confirmAfterEarlyRead = activation;
                    _confirmAfterEarlyReadVersion = subscribedVersion;
                }
            }
        }

        if (!confirmLater && !(readsEarly && TryConfirmEarlyReadLocally(subscribedVersion)))
            await RefreshTranscriptAsync();

        void ShowActivatedChat(bool ownsSubscription)
        {
            _chatActivationOwnsSubscription = ownsSubscription;
            try
            {
                IsMyLumiSetupOpen = false;
                Page = MobilePage.Chat;
                IsDrawerOpen = false;
            }
            finally
            {
                _chatActivationOwnsSubscription = false;
            }
            // Retry must return to this selection even if its first render fails before the typing debounce.
            SaveResumeState();
        }
    }

    private bool IsTranscriptCovered =>
        IsDrawerOverlay || IsFilePreviewCoveringChat;

    private bool IsChatTranscriptVisible => IsPaired && _isApplicationActive && Page == MobilePage.Chat
        && !IsTranscriptCovered;

    private bool CanReadChatTranscript => IsChatTranscriptVisible && !Chat.IsLoading;

    /// <summary>
    /// Binds a deliberate reopen to the mark of the first visible transcript, or to its absence, even when a status
    /// push overtook it. False for a mark that transcript did not show: a later read must not take it.
    /// </summary>
    private bool BindMobileUnreadMark(Guid? mark)
    {
        if (mark is null)
            _mobileUnreadToAcknowledge = null;
        else if (_mobileUnreadToAcknowledge == Guid.Empty)
            _mobileUnreadToAcknowledge = mark;
        else if (_mobileUnreadToAcknowledge != mark)
        {
            _mobileUnreadToAcknowledge = null;
            return false;
        }

        return true;
    }

    /// <summary>
    /// A read made before the subscription acknowledges nothing, but what it shows binds the open: a mark set after
    /// the chat appeared, before the read that confirms it, stays unread.
    /// </summary>
    private void BindShownUnreadMark(RemoteChatStatus status)
    {
        if (CanReadChatTranscript)
            BindMobileUnreadMark(status.MobileUnreadMark);
    }

    private async Task MarkChatReadAsync(RemoteChatStatus status, Guid chatId, long statusVersion, int messageCount,
        bool readAgainIfUnread = false)
    {
        if (!CanReadChatTranscript)
            return;

        var mark = status.MobileUnreadMark;
        if (!BindMobileUnreadMark(mark))
            return;

        // A delayed status can describe an earlier read. Only an exact mark is safe to
        // acknowledge across that race: the desktop checks both its ID and the message count.
        if (statusVersion != Chat.StatusVersion && (mark is null || !Client.SupportsChatReadState))
            return;

        var hasUnreadMessages = status.HasUnreadMessages;
        if (hasUnreadMessages == false
            || (hasUnreadMessages is null
                && _readWatermarks.TryGetValue(chatId, out var acknowledged)
                && acknowledged >= messageCount))
            return;

        var connection = Volatile.Read(ref _connectionGeneration);
        var surface = _transcriptSurfaceGeneration;
        try
        {
            var command = new RemoteCommand(RemoteProtocol.Actions.OpenChat)
                .With("chatId", chatId.ToString())
                .With("readThroughMessageCount", messageCount.ToString(
                    System.Globalization.CultureInfo.InvariantCulture));
            if (Client.SupportsChatReadState)
                command.With("mobileUnreadMark", mark?.ToString());
            var result = await SendCommandAsync(command);
            if (connection != Volatile.Read(ref _connectionGeneration)
                || surface != _transcriptSurfaceGeneration || Chat.ChatId != chatId)
                return;

            if (!result.Ok)
                Trace.TraceWarning($"[Mobile] Could not mark chat {chatId} read: {result.Error}");
            else if (result.HasUnreadMessages != true)
            {
                if (_mobileUnreadToAcknowledge == mark)
                    _mobileUnreadToAcknowledge = null;
                if (hasUnreadMessages is null)
                    _readWatermarks[chatId] = messageCount;
                // Do not clear a newer desktop read-state update that arrived during the request.
                if (Chat.StatusVersion == statusVersion && CanReadChatTranscript
                    && Chat.IsLatestWindow && Chat.ReadThroughMessageCount <= messageCount)
                {
                    if (result.HasUnreadMessages.HasValue)
                        Chat.HasUnreadMessages = false;
                    ChatList.SetUnread(chatId, false);
                    SearchChatList.SetUnread(chatId, false);
                }
            }
            else if (readAgainIfUnread && CanReadChatTranscript && Chat.IsLatestWindow)
            {
                // The desktop holds more than the read that was confirmed without reading again.
                QueueTranscriptRefresh();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            // The shell is shutting down.
        }
    }

    private void OnChatRemoved(Guid chatId)
    {
        _copy.Remove(chatId);
        if (TakeRecoveryDraft(chatId) is not null)
            QueueResumeSave();
        // The deleted chat may be in Back history without being the current transcript.
        if (_pageHistory.Count > 0)
        {
            var remaining = _pageHistory
                .Where(page => page.Page != MobilePage.Chat || page.ChatId != chatId)
                .Reverse()
                .ToArray();
            _pageHistory.Clear();
            foreach (var page in remaining)
                _pageHistory.Push(page);
            OnPropertyChanged(nameof(CanGoBack));
        }

        if (Chat.ChatId != chatId)
            return;

        ResetTranscriptNavigation();
        ChatList.SelectedChatId = Guid.Empty;
        Chat.Reset(Guid.Empty, Strings.Get("NewChat"));
    }

    public Task RefreshTranscriptAsync()
    {
        if (Chat.ChatId == Guid.Empty)
            return Task.CompletedTask;
        if (Client.SupportsScopedPayloads && IsTranscriptCovered)
            return Task.CompletedTask;

        if (TryDeferAutomaticTranscriptUpdate(out var navigation))
            return navigation;

        if (_resumeTranscriptEnd is { } end)
        {
            return RequestTranscriptRefreshAsync(end,
                _resumePosition?.WasLatestWindow == true ? TranscriptRefreshKind.Restore : TranscriptRefreshKind.Earlier,
                showLoading: true, cancelActive: false);
        }

        // Reconnects and catalog snapshots are synchronization hints, not navigation commands. An
        // older-history reader stays on that bounded page and gets a visible freshness cue instead.
        if (!Chat.IsLatestWindow)
        {
            // A page from the phone's copy is asked for again, so what it shows can be acted on.
            if (Chat.IsConfirmingTranscript)
                return RequestTranscriptRefreshAsync(
                    Chat.WindowEndMessageIndex, TranscriptRefreshKind.Page, showLoading: false, cancelActive: false);
            Chat.MarkNewerActivityAvailable();
            return Task.CompletedTask;
        }

        return RequestTranscriptRefreshAsync(
            beforeMessageIndex: null,
            TranscriptRefreshKind.Refresh,
            showLoading: Chat.Turns.Count == 0,
            cancelActive: false);
    }

    [RelayCommand]
    private Task LoadEarlierActivityAsync()
    {
        if (!CanLoadEarlierActivity || !Chat.HasEarlierMessages || Chat.WindowStartMessageIndex <= 0)
            return Task.CompletedTask;
        if (!IsConnected && _copy.HoldsPage(Chat.ChatId, Chat.WindowStartMessageIndex))
            return ShowPageFromCopyAsync(Chat.WindowStartMessageIndex, TranscriptRefreshKind.Earlier);

        return RequestTranscriptRefreshAsync(
            Chat.WindowStartMessageIndex,
            TranscriptRefreshKind.Earlier,
            showLoading: true,
            cancelActive: true);
    }

    [RelayCommand]
    private Task LoadNewerActivityAsync()
    {
        if (!Chat.CanNavigateTranscript || Chat.IsLatestWindow)
            return Task.CompletedTask;

        if (_newerTranscriptCursors.Count == 0)
            return ReturnToLatestAsync();

        var cursor = _newerTranscriptCursors.Peek();
        if (!IsConnected && _copy.Holds(Chat.ChatId))
            return ShowPageFromCopyAsync(cursor, TranscriptRefreshKind.Newer);
        return RequestTranscriptRefreshAsync(
            cursor,
            TranscriptRefreshKind.Newer,
            showLoading: true,
            cancelActive: true);
    }

    [RelayCommand]
    private async Task ReturnToLatestAsync()
    {
        if (!Chat.CanNavigateTranscript || Chat.IsLatestWindow)
            return;

        var chatId = Chat.ChatId;
        if (!IsConnected && _copy.Holds(chatId))
        {
            await ShowPageFromCopyAsync(beforeMessageIndex: null, TranscriptRefreshKind.Latest);
            return;
        }
        if (Client.SupportsScopedPayloads)
        {
            await UpdateEventSubscriptionForConnectionAsync(BuildEventSubscription(receiveLatest: true));
            if (Chat.ChatId != chatId || IsTranscriptCovered || !_isApplicationActive)
                return;
        }

        await RequestTranscriptRefreshAsync(
            beforeMessageIndex: null,
            TranscriptRefreshKind.Latest,
            showLoading: true,
            cancelActive: true);
    }

    private Task RequestTranscriptRefreshAsync(
        int? beforeMessageIndex,
        TranscriptRefreshKind kind,
        bool showLoading,
        bool cancelActive)
    {
        var chatId = Chat.ChatId;
        if (chatId == Guid.Empty)
            return Task.CompletedTask;

        if (kind == TranscriptRefreshKind.Refresh
            && TryDeferAutomaticTranscriptUpdate(out var navigation))
        {
            return navigation;
        }

        if (showLoading)
        {
            Chat.IsLoading = true;
            Chat.TranscriptErrorText = null;
        }

        CancellationTokenSource? activeToCancel = null;
        Task loop;
        lock (_transcriptRefreshSync)
        {
            // A catch-up refresh must not discard the read already arriving for this surface;
            // otherwise continuous invalidations can keep its history empty indefinitely.
            var version = kind == TranscriptRefreshKind.Refresh
                          && IsLatestReadQueuedLocked(chatId, includeApplying: true)
                ? _transcriptRequestVersion
                : ++_transcriptRequestVersion;
            // A read asked for while the open's subscription travels only shows the chat.
            var precedesSubscription = kind == TranscriptRefreshKind.Refresh
                                       && beforeMessageIndex is null
                                       && _earlyReadSurface == _transcriptSurfaceGeneration;
            var request = new TranscriptRefreshRequest(
                chatId,
                beforeMessageIndex,
                Chat.WindowEndMessageIndex,
                kind,
                _transcriptSurfaceGeneration,
                version,
                Chat.StatusVersion,
                Chat.CopilotUsageVersion,
                // An automatic refresh of the window already on screen asks the desktop whether
                // it changed at all; an unchanged answer costs no body, parse or projection.
                kind == TranscriptRefreshKind.Refresh && beforeMessageIndex is null
                    ? Chat.TranscriptVersion
                    : null,
                Chat.StatusDetailsVersion,
                StampOf(chatId),
                precedesSubscription);

            // One pending slot is enough: every trigger asks for the newest known view of one exact
            // chat/window, so replacing it coalesces reconnect and invalidation bursts.
            _pendingTranscriptRefresh = request;

            if (cancelActive)
                activeToCancel = _activeTranscriptRefreshCts;

            _transcriptRefreshLoop ??= Task.Run(RunTranscriptRefreshLoopAsync);
            loop = _transcriptRefreshLoop;
        }

        CancelSafely(activeToCancel);
        return loop;
    }

    private bool TryDeferAutomaticTranscriptUpdate(out Task navigation)
    {
        lock (_transcriptRefreshSync)
        {
            if (!HasUserNavigationLocked())
            {
                navigation = Task.CompletedTask;
                return false;
            }

            _hasDeferredNewerActivity = true;
            navigation = _transcriptRefreshLoop ?? Task.CompletedTask;
        }

        Chat.MarkNewerActivityAvailable();
        return true;
    }

    private bool HasUserNavigationLocked() =>
        _pendingTranscriptRefresh is { IsNavigation: true }
        || _activeTranscriptRefreshRequest is { IsNavigation: true }
        || _applyingTranscriptRefreshRequest is { IsNavigation: true };

    private async Task RunTranscriptRefreshLoopAsync()
    {
        while (true)
        {
            TranscriptRefreshRequest request;
            CancellationTokenSource requestCts;
            long heldWatermark;

            lock (_transcriptRefreshSync)
            {
                if (_pendingTranscriptRefresh is not { } pending)
                {
                    _transcriptRefreshLoop = null;
                    return;
                }

                request = pending;
                _pendingTranscriptRefresh = null;
                var connectionLifetime = _connectionLifetime;
                requestCts = CancellationTokenSource.CreateLinkedTokenSource(
                    _lifetime.Token,
                    connectionLifetime.Token);
                _activeTranscriptRefreshRequest = request;
                _activeTranscriptRefreshCts = requestCts;
                // Deltas held before this read started are older than what it will capture.
                heldWatermark = _heldDeltaSequence;
            }

            RemoteTranscript? transcript = null;
            string? error = null;
            var wasCancelled = false;
            try
            {
                transcript = await Client
                    .GetTranscriptAsync(
                        request.ChatId,
                        request.BeforeMessageIndex,
                        request.Kind is TranscriptRefreshKind.Earlier or TranscriptRefreshKind.Newer or TranscriptRefreshKind.Page
                            ? Client.SupportsCompactTranscript
                                ? RemoteProtocol.CompactTranscriptWindowVisibleItemLimit
                                : RemoteProtocol.TranscriptWindowRawMessageLimit
                            : LatestWindowLimit,
                        request.KnownVersion,
                        requestCts.Token,
                        scoped: true,
                        knownStatusDetails: request.KnownStatusDetails,
                        held: request.KnownVersion is null ? null : _copy.HeldWindow(request.ChatId))
                    .ConfigureAwait(false);

                if (transcript is null)
                    error = Client.StateMessage ?? Strings.Get("LoadActivityFailed");
                else if (transcript.ChatId != request.ChatId)
                {
                    transcript = null;
                    error = Strings.Get("WrongChatActivity");
                }
            }
            catch (OperationCanceledException) when (requestCts.IsCancellationRequested)
            {
                wasCancelled = true;
            }
            catch (Exception ex)
            {
                error = Strings.Get("LoadActivityFailed");
                Trace.TraceWarning($"[Mobile] Transcript refresh failed: {ex}");
            }
            finally
            {
                lock (_transcriptRefreshSync)
                {
                    if (ReferenceEquals(_activeTranscriptRefreshCts, requestCts))
                        _activeTranscriptRefreshCts = null;
                    if (ReferenceEquals(_activeTranscriptRefreshRequest, request))
                        _activeTranscriptRefreshRequest = null;
                    if (!wasCancelled
                        && request.Version == _transcriptRequestVersion
                        && request.SurfaceGeneration == _transcriptSurfaceGeneration)
                    {
                        _applyingTranscriptRefreshRequest = request;
                    }
                }

                requestCts.Dispose();
            }

            if (wasCancelled)
            {
                // A read made before the subscription may still owe the open its confirming read.
                if (request.PrecedesSubscription && !_lifetime.IsCancellationRequested)
                    _post(ConfirmEarlyReadIfDue);
                continue;
            }

            _post(() =>
            {
                var queueTrailingLatestRefresh = false;
                var queueFullRefresh = false;
                try
                {
                    if (!IsCurrentTranscriptRequest(request))
                        return;

                    if (transcript is null)
                    {
                        // The read made after the subscription shows the chat, or why it cannot.
                        if (request.PrecedesSubscription)
                            return;

                        // A reply picked in a notification goes only once a read shows the chat: it stays a draft.
                        KeepNotificationSendAsDraft(request.ChatId);
                        // What the phone has stays readable, and can't be acted on. The PC's word that the chat is gone,
                        // or turns the phone doesn't have, leave nothing to show.
                        var keepsCopy = Chat.IsConfirmingTranscript && _copy.Holds(request.ChatId);
                        if (!keepsCopy)
                            Chat.DiscardUnconfirmedTranscript();
                        Chat.TranscriptErrorText = error;
                        // Storage may yet answer with the chat.
                        if (!IsConnected && Chat.Turns.Count == 0)
                            _ = SettleWithoutPcAsync();
                        else
                            Chat.IsLoading = false;
                        if (keepsCopy && IsConnected)
                            _ = ConfirmLaterAsync(request.SurfaceGeneration);
                        ApplyDeferredNewerActivity(request);
                        if (Client.SupportsScopedPayloads && request.Kind == TranscriptRefreshKind.Latest)
                            QueueSubscriptionUpdate();
                        return;
                    }

                    if (_resumeTranscriptEnd == request.BeforeMessageIndex)
                        _resumeTranscriptEnd = null;

                    if (transcript.IsUnchanged)
                    {
                        if (!Chat.ApplyUnchangedTranscript(transcript, request.StatusVersion, request.CopilotUsageVersion))
                        {
                            // The confirmation no longer describes what is on screen: read it all.
                            Chat.ForgetTranscriptVersion();
                            queueFullRefresh = true;
                        }

                        Chat.IsLoading = false;
                        // A read made before the subscription confirms nothing.
                        if (!queueFullRefresh && request.PrecedesSubscription)
                            BindShownUnreadMark(transcript.Status);
                        else if (!queueFullRefresh)
                        {
                            Chat.IsConfirmingTranscript = false;
                            _ = MarkChatReadAsync(transcript.Status, request.ChatId, request.StatusVersion,
                                Chat.ReadThroughMessageCount);
                        }
                        if (!queueFullRefresh && _copy.HeldWindow(request.ChatId) is { } confirmed)
                            _copy.Confirm(confirmed, request.Stamp);

                        ReplayHeldDeltas(request.ChatId, heldWatermark);
                    }
                    else
                    {
                        ApplyTranscriptNavigation(request.Kind, request.PreviousWindowEndMessageIndex, transcript);
                        Chat.ApplyTranscript(transcript, request.StatusVersion, request.CopilotUsageVersion);
                        // What was read before the subscription is shown, unconfirmed, until a read after it lands.
                        // It is marked so before loading ends: what waits for the chat to load, as a reply picked in a
                        // notification, never goes on its account.
                        Chat.IsConfirmingTranscript = request.PrecedesSubscription;
                        Chat.IsWaitingForPc = false;
                        Chat.IsLoading = false;
                        if (request.PrecedesSubscription && transcript.IsLatestWindow)
                            BindShownUnreadMark(transcript.Status);
                        else if (transcript.IsLatestWindow)
                        {
                            _ = MarkChatReadAsync(transcript.Status, request.ChatId, request.StatusVersion,
                                transcript.ReadThroughMessageCount ?? transcript.TotalRawMessageCount);
                        }

                        if (transcript.IsLatestWindow)
                            ReplayHeldDeltas(request.ChatId, heldWatermark);
                        else
                            ClearHeldDeltas();

                        // The phone keeps what it now shows; the status above has been taken.
                        if (transcript.IsLatestWindow)
                            _copy.Store(transcript, request.Stamp);
                        else if (request.BeforeMessageIndex is { } before)
                            _copy.StorePage(transcript, before);
                    }
                    QueueReadAhead();

                    queueTrailingLatestRefresh = ApplyDeferredNewerActivity(request);
                }
                finally
                {
                    bool confirm;
                    string? subscribedVersion;
                    lock (_transcriptRefreshSync)
                    {
                        if (ReferenceEquals(_applyingTranscriptRefreshRequest, request))
                            _applyingTranscriptRefreshRequest = null;
                        confirm = TakeEarlyReadConfirmationLocked(out subscribedVersion);
                    }

                    // The open's confirming read also covers anything this read asked to read again. Confirmed
                    // without one, those reads are still owed.
                    if (confirm && !TryConfirmEarlyReadLocally(subscribedVersion))
                    {
                        queueTrailingLatestRefresh = false;
                        queueFullRefresh = false;
                        _ = RefreshTranscriptAsync();
                    }
                }

                if (queueTrailingLatestRefresh || queueFullRefresh)
                {
                    _ = RequestTranscriptRefreshAsync(
                        beforeMessageIndex: null,
                        TranscriptRefreshKind.Refresh,
                        showLoading: false,
                        cancelActive: false);
                }
            });
        }
    }

    /// <summary>
    /// A chat shown from the phone's copy can't be acted on until the PC confirms it, so while the PC is there a read
    /// that failed is made again.
    /// </summary>
    private async Task ConfirmLaterAsync(long surface)
    {
        try
        {
            await Task.Delay(ConfirmRetryDelay, _connection.Time, _lifetime.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        _post(() =>
        {
            if (surface == _transcriptSurfaceGeneration && IsConnected && Chat.IsConfirmingTranscript)
                _ = RefreshTranscriptAsync();
        });
    }

    private bool ApplyDeferredNewerActivity(TranscriptRefreshRequest request)
    {
        if (!request.IsNavigation)
            return false;

        lock (_transcriptRefreshSync)
        {
            if (!_hasDeferredNewerActivity)
                return false;

            _hasDeferredNewerActivity = false;
        }

        Chat.MarkNewerActivityAvailable();
        return Chat.IsLatestWindow;
    }

    /// <summary>
    /// Keeps a delta the phone cannot place yet. One latest-window read is enough for all of them:
    /// a read already in flight is followed by a replay, so a busy stream never chains fetches.
    /// </summary>
    private void HoldDeltaForTranscript(RemoteStreamDelta delta)
    {
        bool readCovers;
        var overflowed = false;
        lock (_transcriptRefreshSync)
        {
            if (_heldDeltas.Count >= MaxHeldDeltas)
            {
                _heldDeltas.Clear();
                overflowed = true;
            }

            _heldDeltas.Add(new HeldDelta(++_heldDeltaSequence, delta));
            readCovers = IsLatestReadQueuedLocked(delta.ChatId, includeApplying: true);
        }

        Client.Stats.RecordDelta(readCovers && !overflowed
            ? StreamDeltaDisposition.Held
            : StreamDeltaDisposition.Refetched);
        if (!readCovers || overflowed)
            QueueTranscriptRefresh();
    }

    /// <summary>
    /// Replays held deltas against a transcript that just landed. Those it covers or extends are
    /// done; unresolved ones received before the read started are older than it and dropped; the
    /// rest wait for one more read.
    /// </summary>
    private void ReplayHeldDeltas(Guid chatId, long watermark)
    {
        List<HeldDelta> held;
        lock (_transcriptRefreshSync)
        {
            if (_heldDeltas.Count == 0)
                return;

            held = [.. _heldDeltas];
            _heldDeltas.Clear();
        }

        var unresolved = new List<HeldDelta>();
        foreach (var entry in held)
        {
            if (entry.Delta.ChatId != chatId || chatId != Chat.ChatId)
            {
                Client.Stats.RecordDelta(StreamDeltaDisposition.Dropped);
                continue;
            }

            switch (Chat.ApplyStreamDelta(entry.Delta))
            {
                case StreamDeltaOutcome.Applied:
                    Client.Stats.RecordDelta(StreamDeltaDisposition.Replayed);
                    break;
                case StreamDeltaOutcome.Missing or StreamDeltaOutcome.Gap when entry.Sequence > watermark:
                    unresolved.Add(entry);
                    break;
                default:
                    Client.Stats.RecordDelta(StreamDeltaDisposition.Dropped);
                    break;
            }
        }

        if (unresolved.Count == 0)
            return;

        bool readCovers;
        lock (_transcriptRefreshSync)
        {
            _heldDeltas.InsertRange(0, unresolved);
            readCovers = IsLatestReadQueuedLocked(chatId, includeApplying: false);
        }

        if (!readCovers)
            QueueTranscriptRefresh();
    }

    private void ClearHeldDeltas()
    {
        lock (_transcriptRefreshSync)
            _heldDeltas.Clear();
    }

    /// <summary>
    /// True when a latest-window read for this chat is queued or in flight (and, optionally, being
    /// applied), so a held delta will be replayed without asking for another read.
    /// </summary>
    private bool IsLatestReadQueuedLocked(Guid chatId, bool includeApplying) =>
        _activeTranscriptRefreshRequest is { BeforeMessageIndex: null } active && active.ChatId == chatId
        || _pendingTranscriptRefresh is { BeforeMessageIndex: null } pending && pending.ChatId == chatId
        || includeApplying
           && _applyingTranscriptRefreshRequest is { BeforeMessageIndex: null } applying
           && applying.ChatId == chatId;

    private bool IsEarlyReadQueuedLocked(long surface) =>
        _activeTranscriptRefreshRequest is { PrecedesSubscription: true } active && active.SurfaceGeneration == surface
        || _pendingTranscriptRefresh is { PrecedesSubscription: true } pending && pending.SurfaceGeneration == surface
        || _applyingTranscriptRefreshRequest is { PrecedesSubscription: true } applying
           && applying.SurfaceGeneration == surface;

    /// <summary>
    /// True while the open of this chat still owes its confirmation and no read after its subscription is on its
    /// way. That confirmation marks the chat read, and reads it again when the desktop holds more. One made without
    /// a read is owed until the desktop answers its mark, which then settles an unread status that arrived meanwhile.
    /// </summary>
    private bool OwesOpenConfirmation(Guid chatId)
    {
        lock (_transcriptRefreshSync)
        {
            var surface = _transcriptSurfaceGeneration;
            return chatId == Chat.ChatId
                   && (_earlyReadSurface == surface || _confirmAfterEarlyRead == surface
                       || _earlyReadMarkSurface == surface)
                   && !IsReadAfterSubscriptionQueuedLocked(chatId, surface);
        }
    }

    private bool IsReadAfterSubscriptionQueuedLocked(Guid chatId, long surface)
    {
        return ReadsAfterSubscription(_activeTranscriptRefreshRequest)
               || ReadsAfterSubscription(_pendingTranscriptRefresh)
               || ReadsAfterSubscription(_applyingTranscriptRefreshRequest);

        bool ReadsAfterSubscription(TranscriptRefreshRequest? request) =>
            request is { PrecedesSubscription: false, BeforeMessageIndex: null }
            && request.ChatId == chatId && request.SurfaceGeneration == surface;
    }

    /// <summary>
    /// Takes the read an open still owes once the reads made before its subscription are done. One already on its
    /// way after the subscription confirms the chat itself.
    /// </summary>
    private bool TakeEarlyReadConfirmationLocked(out string? subscribedVersion)
    {
        subscribedVersion = null;
        if (_confirmAfterEarlyRead is not { } surface || IsEarlyReadQueuedLocked(surface))
            return false;

        subscribedVersion = _confirmAfterEarlyReadVersion;
        _confirmAfterEarlyRead = null;
        _confirmAfterEarlyReadVersion = null;
        return surface == _transcriptSurfaceGeneration
               && !(_activeTranscriptRefreshRequest is { PrecedesSubscription: false, BeforeMessageIndex: null } active
                    && active.SurfaceGeneration == surface);
    }

    private void ConfirmEarlyReadIfDue()
    {
        bool confirm;
        string? subscribedVersion;
        lock (_transcriptRefreshSync)
            confirm = TakeEarlyReadConfirmationLocked(out subscribedVersion);
        if (confirm && !TryConfirmEarlyReadLocally(subscribedVersion))
            _ = RefreshTranscriptAsync();
    }

    /// <summary>
    /// Confirms the open chat's early read without reading again when the desktop reported, with its subscription,
    /// the very version that read shows. The desktop took that version once its stream for this phone carried the
    /// chat, so nothing was missed in between and anything newer arrives on the stream. The phone's copy, shown when
    /// that read failed, still needs one: it says neither what the chat waits for nor whether it is unread.
    /// </summary>
    private bool TryConfirmEarlyReadLocally(string? subscribedVersion)
    {
        if (subscribedVersion is null
            || !Chat.IsConfirmingTranscript
            || !Chat.HasAuthoritativeTranscript
            || !IsChatTranscriptVisible
            || !string.Equals(Chat.TranscriptVersion, subscribedVersion, StringComparison.Ordinal)
            || Chat.CurrentStatus is not { } status)
        {
            return false;
        }

        // Taken with the status, before confirming runs a suggestion picked in a notification.
        var statusVersion = Chat.StatusVersion;
        Chat.IsConfirmingTranscript = false;
        if (CanReadChatTranscript)
            _ = MarkConfirmedEarlyReadAsync(status, statusVersion);
        // Reading ahead waits for the open chat, and no other read follows to resume it.
        QueueReadAhead();
        return true;
    }

    /// <summary>
    /// Marks the chat read once an open confirmed it without reading it again. An unread status arriving meanwhile
    /// waits for the mark: the desktop sent it either before the mark reached it, as the status it primed the
    /// subscription with may be, or for something since, such as a reply that finished. Marking once more tells
    /// which without reading the chat; that mark reads it again when the desktop holds more.
    /// </summary>
    private async Task MarkConfirmedEarlyReadAsync(RemoteChatStatus status, long statusVersion)
    {
        var chatId = Chat.ChatId;
        long surface;
        lock (_transcriptRefreshSync)
        {
            surface = _transcriptSurfaceGeneration;
            _earlyReadMarkSurface = surface;
        }

        try
        {
            await MarkChatReadAsync(status, chatId, statusVersion, Chat.ReadThroughMessageCount,
                readAgainIfUnread: true);
        }
        finally
        {
            lock (_transcriptRefreshSync)
            {
                if (_earlyReadMarkSurface == surface)
                    _earlyReadMarkSurface = null;
            }
        }

        if (Chat.StatusVersion == statusVersion
            || Chat.ChatId != chatId
            || !CanReadChatTranscript
            || !Chat.IsLatestWindow
            || Chat.CurrentStatus is not { HasUnreadMessages: true } latest
            || latest.MobileUnreadMark is not null && _mobileUnreadToAcknowledge != Guid.Empty)
            return;
        lock (_transcriptRefreshSync)
        {
            if (surface != _transcriptSurfaceGeneration || IsReadAfterSubscriptionQueuedLocked(chatId, surface))
                return;
        }

        await MarkChatReadAsync(latest, chatId, Chat.StatusVersion, Chat.ReadThroughMessageCount,
            readAgainIfUnread: true);
    }

    /// <summary>
    /// A chat opened fresh is read while its subscription is on its way, not after it. Only on a desktop whose
    /// subscription takes a round trip and that can confirm a read cheaply afterwards.
    /// </summary>
    private bool ReadsChatEarly() =>
        IsConnected
        && Client.SupportsScopedEvents
        && Client.SupportsConditionalTranscript
        && _resumeTranscriptEnd is null
        && Chat.IsLatestWindow
        && !(Client.SupportsScopedPayloads && IsTranscriptCovered);

    private bool IsCurrentTranscriptRequest(TranscriptRefreshRequest request)
    {
        lock (_transcriptRefreshSync)
        {
            return request.Version == _transcriptRequestVersion
                   && request.SurfaceGeneration == _transcriptSurfaceGeneration
                   && Chat.ChatId == request.ChatId;
        }
    }

    private void ApplyTranscriptNavigation(
        TranscriptRefreshKind kind,
        int previousWindowEndMessageIndex,
        RemoteTranscript transcript)
    {
        switch (kind)
        {
            case TranscriptRefreshKind.Earlier:
                if (previousWindowEndMessageIndex > 0)
                    _newerTranscriptCursors.Push(previousWindowEndMessageIndex);
                break;
            case TranscriptRefreshKind.Newer:
                if (_newerTranscriptCursors.Count > 0)
                    _newerTranscriptCursors.Pop();
                break;
            case TranscriptRefreshKind.Refresh:
                break;
            case TranscriptRefreshKind.Latest:
                _newerTranscriptCursors.Clear();
                break;
        }

        if (transcript.IsLatestWindow)
            _newerTranscriptCursors.Clear();
    }

    private void ResetTranscriptNavigation()
    {
        ResetResumedTranscript();
        _mobileUnreadToAcknowledge = null;
        CancellationTokenSource? active;
        lock (_transcriptRefreshSync)
        {
            _transcriptSurfaceGeneration++;
            _transcriptRequestVersion++;
            _pendingTranscriptRefresh = null;
            _activeTranscriptRefreshRequest = null;
            _applyingTranscriptRefreshRequest = null;
            _hasDeferredNewerActivity = false;
            _earlyReadSurface = null;
            _confirmAfterEarlyRead = null;
            _confirmAfterEarlyReadVersion = null;
            _earlyReadMarkSurface = null;
            _heldDeltas.Clear();
            active = _activeTranscriptRefreshCts;
        }

        CancelSafely(active);
        _newerTranscriptCursors.Clear();
    }

    private static void CancelSafely(CancellationTokenSource? cancellation)
    {
        if (cancellation is null)
            return;

        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Completion won the race and already released the per-request source.
        }
    }

    private void OnClientStateChanged(RemoteLinkState state, string? message)
    {
        var generation = Volatile.Read(ref _connectionGeneration);
        PostForConnection(generation, () =>
        {
            Chat.RefreshInteractiveCapabilities();
            Chat.RefreshReplyCapabilities();
            NotifyChatCapabilities();
            ConnectionMessage = message;
            IsGatewaySignInRequired = state == RemoteLinkState.GatewaySignInRequired;

            switch (state)
            {
                case RemoteLinkState.Connected:
                    IsConnected = true;
                    IsConnectionOffline = false;
                    break;
                case RemoteLinkState.Unauthorized:
                    _ = RestartOnboardingAsync();
                    ConnectionMessage = message;
                    break;
                case RemoteLinkState.Offline:
                    IsConnected = false;
                    IsHostReady = false;
                    IsConnectionOffline = true;
                    break;
                default:
                    IsConnected = false;
                    IsHostReady = false;
                    if (state is RemoteLinkState.Error or RemoteLinkState.GatewaySignInRequired)
                        _ = SettleWithoutPcAsync();
                    break;
            }
        });
    }

    private void OnFrameReceived(RemoteEventFrame frame, bool isBootstrapSnapshot)
    {
        var generation = Volatile.Read(ref _connectionGeneration);
        void Post(Action action) => PostForConnection(generation, action);

        // Deserialize off the UI thread; only the (cheap) apply step is posted.
        switch (frame.Event)
        {
            case RemoteProtocol.Events.Ping:
                return;

            case RemoteProtocol.Events.Snapshot:
            {
                if (TryParse(frame.Data, RemoteJsonContext.Default.RemoteSnapshot) is { } snapshot)
                {
                    Post(() => ApplySnapshot(
                        snapshot,
                        isBootstrapSnapshot ? SnapshotSource.Bootstrap : SnapshotSource.CatalogEvent));
                }
                return;
            }

            case RemoteProtocol.Events.Launchpad:
            {
                if (TryParse(frame.Data, RemoteJsonContext.Default.RemoteNewChatExperience) is { } launchpad)
                    Post(() =>
                    {
                        ApplyNewChatExperience(launchpad);
                        _copy.StoreLaunchpad(launchpad);
                    });
                return;
            }

            case RemoteProtocol.Events.Chats:
            {
                if (TryParse(frame.Data, RemoteJsonContext.Default.RemoteChatPage) is { } page)
                {
                    _copy.ForgetVersion(RemoteProtocol.SnapshotSections.Chats);
                    Post(() =>
                    {
                        foreach (var removedChatId in page.RemovedChatIds)
                            OnChatRemoved(removedChatId);
                        UpdateSendReconciliationCandidates(page);
                        if (Chat.HasChat && page.Groups.SelectMany(g => g.Chats).FirstOrDefault(c => c.Id == Chat.ChatId) is { } current)
                            _adoptedChatSummary = current;
                        // The stream always carries All chats, never the phone's filtered window.
                        var replace = page.ReplaceFirstPage && LoadsUnfilteredListFromStream;
                        ChatList.ApplyLive(page, replace: replace);
                        if (page.FilterVersion != _pickerFilterVersion)
                        {
                            _pickerFilterVersion = page.FilterVersion;
                            if (IsProjectPickerOpen)
                                _ = LoadFilterOptionsAsync();
                        }
                        // Opening the drawer switches off transcript status pushes. Its first page
                        // can be the only confirmation of a read-state change during that handoff.
                        if (replace && IsDrawerOverlay && ChatList.FindLoadedChat(Chat.ChatId) is { } covered
                            && Chat.HasUnreadMessages != covered.HasUnreadMessages)
                            ApplyReadState(covered.Id, covered.HasUnreadMessages);
                        if (Page == MobilePage.Search)
                            SearchChatList.ApplyLive(page);
                        if (!page.IsPatch)
                            KeepListedChats(page);
                        OnChatListMoved();
                    });
                }
                return;
            }

            case RemoteProtocol.Events.Library:
            {
                if (TryParse(frame.Data, RemoteJsonContext.Default.RemoteLibrary) is { } library)
                {
                    _copy.ForgetVersion(RemoteProtocol.SnapshotSections.Library);
                    Post(() =>
                    {
                        ApplyLibrary(library);
                        _copy.StoreLibrary(library);
                    });
                }
                return;
            }

            case RemoteProtocol.Events.ChatListState:
            {
                if (TryParse(frame.Data, RemoteJsonContext.Default.RemoteChatListState) is { } state)
                {
                    Post(() =>
                    {
                        ApplyListState(ChatList, state);
                        ApplyListState(SearchChatList, state);
                        if (state.HasUnreadMessages is { } unread)
                            ApplyReadState(state.ChatId, unread);
                    });
                }
                return;

                static void ApplyListState(ChatListViewModel list, RemoteChatListState state)
                {
                    list.SetRunning(state.ChatId, state.IsRunning);
                    list.SetPaused(state.ChatId, state.IsPaused);
                    list.SetSessionActive(state.ChatId, state.IsSessionActive);
                    list.SetAwaitingUser(state.ChatId, state.IsAwaitingInput, state.ReplyAwaitsInput);
                }
            }

            case RemoteProtocol.Events.ChatCopilotUsage:
            {
                if (TryParse(frame.Data, RemoteJsonContext.Default.RemoteChatCopilotUsage) is { } usage)
                {
                    Post(() =>
                    {
                        if (!Client.SupportsScopedPayloads || !IsTranscriptCovered)
                            Chat.ApplyCopilotUsage(usage);
                    });
                }
                return;
            }

            case RemoteProtocol.Events.ChatStatus:
            {
                if (TryParse(frame.Data, RemoteJsonContext.Default.RemoteChatStatus) is { } status)
                {
                    Post(() =>
                    {
                        if (Client.SupportsScopedPayloads && status.ChatId == Chat.ChatId && IsTranscriptCovered)
                            return;
                        Chat.ApplyStatus(status);
                        ChatList.SetRunning(status.ChatId, status.IsBusy || status.IsStreaming);
                        SearchChatList.SetRunning(status.ChatId, status.IsBusy || status.IsStreaming);
                        ChatList.SetPaused(status.ChatId, status.IsPaused);
                        SearchChatList.SetPaused(status.ChatId, status.IsPaused);
                        ChatList.SetSessionActive(
                            status.ChatId,
                            status.IsSessionActive || status.IsBusy || status.IsStreaming);
                        SearchChatList.SetSessionActive(
                            status.ChatId,
                            status.IsSessionActive || status.IsBusy || status.IsStreaming);
                        ChatList.SetAwaitingUser(status.ChatId, status.IsAwaitingInput, status.ReplyAwaitsInput);
                        SearchChatList.SetAwaitingUser(status.ChatId, status.IsAwaitingInput, status.ReplyAwaitsInput);
                        if (status.HasUnreadMessages is { } unread)
                        {
                            _pendingReadStateResults.Remove(status.ChatId);
                            ChatList.SetUnread(status.ChatId, unread);
                            SearchChatList.SetUnread(status.ChatId, unread);
                            // An open still confirming this chat marks it read itself, and reads it again if needed.
                            if (unread && status.ChatId == Chat.ChatId && IsChatTranscriptVisible
                                && (status.MobileUnreadMark is null || _mobileUnreadToAcknowledge == Guid.Empty)
                                && !OwesOpenConfirmation(status.ChatId))
                                QueueTranscriptRefresh();
                        }
                    });
                }
                return;
            }

            case RemoteProtocol.Events.Connection:
            {
                if (TryParse(frame.Data, RemoteJsonContext.Default.RemoteConnectionStatus) is { } connection)
                {
                    Post(() =>
                    {
                        IsHostReady = connection.IsConnected;
                        ConnectionMessage = connection.Status;
                    });
                }
                return;
            }

            case RemoteProtocol.Events.StreamDelta:
            {
                if (TryParse(frame.Data, RemoteJsonContext.Default.RemoteStreamDelta) is { } delta)
                {
                    if (delta.IsWork)
                    {
                        Post(() => Chat.ShowStreamedWork(delta));
                        return;
                    }

                    if (delta.IsReasoning && Client.SupportsCompactTranscript)
                        return;

                    Post(() =>
                    {
                        if (delta.ChatId == Chat.ChatId
                            && Client.SupportsScopedPayloads && IsTranscriptCovered)
                            return;

                        if (delta.ChatId == Chat.ChatId
                            && TryDeferAutomaticTranscriptUpdate(out _))
                        {
                            return;
                        }

                        if (delta.ChatId == Chat.ChatId && !Chat.IsLatestWindow)
                        {
                            Chat.MarkNewerActivityAvailable();
                            return;
                        }

                        switch (Chat.ApplyStreamDelta(delta))
                        {
                            case StreamDeltaOutcome.Applied:
                                Client.Stats.RecordDelta(StreamDeltaDisposition.Applied);
                                break;
                            case StreamDeltaOutcome.Missing or StreamDeltaOutcome.Gap
                                when delta.ChatId == Chat.ChatId:
                                // The row is not here yet, or the text has a hole. Keep the delta
                                // for the transcript that will carry its predecessor instead of
                                // letting every frame of a busy stream request another fetch.
                                HoldDeltaForTranscript(delta);
                                break;
                        }
                    });
                }

                return;
            }

            case RemoteProtocol.Events.TranscriptInvalidated:
            {
                if (TryParse(frame.Data, RemoteJsonContext.Default.RemoteTranscriptInvalidated) is { } invalidated)
                    Post(() =>
                    {
                        if (invalidated.ChatId == Chat.ChatId)
                        {
                            if (TryDeferAutomaticTranscriptUpdate(out _))
                                return;

                            if (Chat.IsLatestWindow)
                                QueueTranscriptRefresh();
                            else
                                Chat.MarkNewerActivityAvailable();
                        }
                    });

                return;
            }
        }
    }

    private void QueueTranscriptRefresh()
    {
        if (Chat.ChatId == Guid.Empty)
            return;
        if (Client.SupportsScopedPayloads && IsTranscriptCovered)
            return;

        Chat.InvalidateTranscriptAuthority();
        if (TryDeferAutomaticTranscriptUpdate(out _))
            return;

        if (!Chat.IsLatestWindow)
        {
            Chat.MarkNewerActivityAvailable();
            return;
        }

        _ = RequestTranscriptRefreshAsync(
            beforeMessageIndex: null,
            TranscriptRefreshKind.Refresh,
            showLoading: false,
            cancelActive: false);
    }

    private static T? TryParse<T>(string json, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        try
        {
            return JsonSerializer.Deserialize(json, typeInfo);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    internal void BeginPendingRemoteAction()
    {
        Interlocked.Increment(ref _commandsInFlight);
        _post(NotifyPendingRemoteActionSafetyChanged);
    }

    internal void EndPendingRemoteAction()
    {
        Interlocked.Decrement(ref _commandsInFlight);
        _post(NotifyPendingRemoteActionSafetyChanged);
    }

    private void NotifyPendingRemoteActionSafetyChanged() => NotifyWebAppUpdateSafetyChanged();

    public async Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command)
    {
        if (Hub is not null)
            command.KeepHostInBackground = true;
        // A read receipt belongs to the old connection and is safe to cancel on a Hub switch.
        var trackAction = Hub is null || command.Action != RemoteProtocol.Actions.OpenChat;
        if (trackAction)
            BeginPendingRemoteAction();
        try
        {
            var generation = Volatile.Read(ref _connectionGeneration);
            // Commands outlive the foreground stream: a message sent just before the phone locks
            // still reaches the PC. Only switching or forgetting the PC abandons it.
            using var request = CreateHostRequest();
            RemoteCommandResult result;
            try
            {
                result = await Client.SendCommandAsync(command, request.Token);
            }
            catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested)
            {
                result = new RemoteCommandResult
                {
                    Error = Strings.Get("ConnectionChangedAction"),
                    RequestId = command.RequestId,
                    IsOutcomeUnknown = true
                };
            }

            if (!result.Ok && result.Error is { Length: > 0 } error)
                PostForConnection(generation, () => ConnectionMessage = error);

            return result;
        }
        finally
        {
            if (trackAction)
                EndPendingRemoteAction();
        }
    }

    public async Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content)
    {
        // An upload the user started keeps going if they switch apps while it runs.
        using var request = CreateHostRequest();
        try
        {
            return await Client.UploadAsync(fileName, content, request.Token);
        }
        catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested)
        {
            return new RemoteUploadResponse { Error = Strings.Get("ConnectionChangedUpload") };
        }
    }

    public async Task<RemoteLibraryItem?> GetLibraryItemAsync(string resource, string identifier)
    {
        using var request = CreateConnectionRequest();
        try
        {
            return await Client.GetLibraryItemAsync(resource, identifier, request.Token);
        }

        catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested)
        {
            return null;
        }
    }

    internal async Task<string?> FindPromptCompletionAsync(string prefix, CancellationToken cancellationToken)
    {
        using var request = CreateConnectionRequest();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(request.Token, cancellationToken);
        var projectId = Guid.TryParse(Chat.ProjectValue, out var project) ? project : (Guid?)null;
        try
        {
            var completion = await Client.FindPromptCompletionAsync(prefix, projectId, linked.Token);
            return linked.IsCancellationRequested ? null : completion;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            return null;
        }
    }

    public async Task<RemoteFileSuggestions?> GetFileSuggestionsAsync(
        Guid? chatId,
        Guid? projectId,
        string query,
        CancellationToken cancellationToken)
    {
        using var request = CreateConnectionRequest();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            request.Token,
            cancellationToken);
        try
        {
            return await Client.GetFileSuggestionsAsync(
                chatId,
                projectId,
                query,
                linked.Token);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    public Task RefreshCatalogsAsync() => RefreshSnapshotAsync();

    IReadOnlyList<ChatListItemViewModel> IRemoteChatPageSink.KnownRecentChats => ChatList.IsWholeList
        ? [.. ChatList.Groups.SelectMany(static group => group.Chats).OrderByDescending(static chat => chat.UpdatedAt)]
        : [];

    public Task<RemoteChatPage?> GetChatPageAsync(
        int offset,
        int limit,
        string? query,
        Guid? projectId,
        CancellationToken cancellationToken) =>
        GetChatPageAsync(offset, limit, query, projectId, default, cancellationToken);

    public async Task<RemoteChatPage?> GetChatPageAsync(
        int offset, int limit, string? query, Guid? projectId, RemoteChatFilter filter, CancellationToken cancellationToken)
    {
#if DEBUG
        if (PreviewChatGroups is { } preview)
            return DesignPreview.Page(preview, query, projectId, filter);
#endif
        if (ReadChatPageFromCopy(offset, query, projectId, filter) is { } known)
            return known;
        using var connectionRequest = CreateConnectionRequest();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            connectionRequest.Token,
            cancellationToken);
        try
        {
            return await Client.GetChatsAsync(offset, limit, query, projectId, filter, linked.Token);
        }
        catch (OperationCanceledException) when (
            connectionRequest.IsCancellationRequested
            && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    public async Task<string?> DownloadMarkdownImageAsync(
        Guid chatId,
        Guid messageId,
        int imageIndex,
        string fileName,
        CancellationToken cancellationToken)
    {
        using var request = CreateConnectionRequest();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            request.Token,
            cancellationToken);
        try
        {
            return await Client.DownloadMarkdownImageAsync(
                chatId,
                messageId,
                imageIndex,
                fileName,
                linked.Token);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    public void ReleaseMarkdownImages(
        Guid chatId,
        Guid messageId,
        IReadOnlyList<RemoteInlineImage> images) =>
        Client.ReleaseMarkdownImages(chatId, messageId, images);

    /// <summary>
    /// The picture of an option an explorer in the open chat shows. The PC finds and sends it, so the
    /// phone never reads the pages an answer links to; the request ends once the answer leaves the
    /// transcript. Null for a block that is not one of the PC's answers.
    /// </summary>
    public async Task<byte[]?> LoadExplorerPictureAsync(
        StrataTheme.Controls.StrataInteractiveBlock block,
        StrataTheme.Controls.InteractiveExplorerItem item,
        CancellationToken cancellationToken)
    {
        var chatId = Chat.ChatId;
        if (chatId == Guid.Empty
            || block.DataContext is not AssistantItemViewModel answer
            || !Guid.TryParseExact(answer.Id, "N", out var messageId)
            || block.Definition is not { } definition)
        {
            return null;
        }

        using var request = CreateConnectionRequest();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            request.Token,
            answer.Lifetime,
            cancellationToken);
        try
        {
            return await Client.DownloadExplorerPictureAsync(chatId, messageId, definition.Id, item.Id, linked.Token);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

#if DEBUG
    /// <summary>DEBUG only: what the design preview's cards hold, as there is no PC behind it.</summary>
    internal WorkReader? DesignPreviewWork { get; set; }
    internal Func<FileDiffSource, RemoteFileDiff?>? DesignPreviewDiff { get; set; }
#endif

    bool IRemoteActivityDetailSink.ShowsLikePc => Client.IsDesktop;

    public async Task<List<RemoteSource>?> GetSourcesAsync(Guid chatId, Guid messageId, CancellationToken cancellationToken)
    {
        using var request = CreateConnectionRequest();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(request.Token, cancellationToken);
        return await Client.GetSourcesAsync(chatId, messageId, linked.Token);
    }

    /// <summary>A quote's source is not in view. Ask for its row once, not the contents of each closed fold.</summary>
    internal async Task<string> RowOfMessageAsync(string messageId)
    {
        if (IsConnected && Client.SupportsWorkCards
            && (await GetActivityDetailsAsync(Chat.ChatId, messageId, messageId))?.Rows
                is [{ Cards: [{ Kind: RemoteProtocol.WorkCardKinds.Fold } fold] }])
            return fold.Id;
        return messageId;
    }

    public async Task<RemoteActivityDetails?> GetActivityDetailsAsync(Guid chatId, string cardId, string? stepId)
    {
#if DEBUG
        if (DesignPreviewWork is { } preview)
            return await preview(cardId, stepId);
#endif
        using var request = CreateConnectionRequest();
        try
        {
            var details = await Client.GetActivityDetailsAsync(chatId, cardId, stepId, request.Token);
            return details is null || Client.SupportsWorkCards ? details : WorkWithoutCards.WithSteps(details);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            return null;
        }
    }

    public async Task<RemoteFileDiff?> GetFileDiffAsync(Guid chatId, FileDiffSource source, CancellationToken cancellationToken)
    {
#if DEBUG
        if (DesignPreviewDiff is { } preview)
            return preview(source);
#endif
        using var request = CreateConnectionRequest();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(request.Token, cancellationToken);
        return await Client.GetFileDiffAsync(chatId, source.CardId, source.StepId, source.Place, linked.Token);
    }

    public async ValueTask DisposeAsync()
    {
        if (ComputerPicker is WebHubViewModel picker)
            await picker.DisposeAsync();
        Connect.Approval.UseCode();
        SaveResumeState();
        Chat.CloseLiveBrowser();
        Client.StreamFrameReceived -= OnFrameReceived;
        Client.StateChanged -= OnClientStateChanged;
        YieldReadAhead();
        StoreChatList();
        await _copy.CloseAsync();
        _connectionSlowDue?.Dispose();
        await _lifetime.CancelAsync();
        await _startGate.WaitAsync();

        Task? transcriptLoop;
        lock (_transcriptRefreshSync)
        {
            _pendingTranscriptRefresh = null;
            _transcriptRequestVersion++;
            transcriptLoop = _transcriptRefreshLoop;
        }

        if (transcriptLoop is not null)
        {
            try
            {
                await transcriptLoop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The lifetime cancellation above is the expected shutdown path.
            }
        }

        ChatList.Dispose();
        SearchChatList.Dispose();
        MyLumiDraft?.Dispose();
        _myLumiPhoto?.Dispose();
        DisposeNotifications();
        _connection.Dispose();
        await Client.DisposeAsync();
        await _connectionLifetime.CancelAsync();
        _connectionLifetime.Dispose();
        await _hostLifetime.CancelAsync();
        _hostLifetime.Dispose();
        _startGate.Dispose();
        _lifecycleGate.Dispose();
        _lifetime.Dispose();
    }

    private void BeginConnectionGeneration()
    {
        CancellationTokenSource previous;
        lock (_transcriptRefreshSync)
        {
            previous = _connectionLifetime;
            _connectionLifetime = new CancellationTokenSource();
            Interlocked.Increment(ref _connectionGeneration);
            // The reads of the previous connection are cancelled; the next one reads the open chat again.
            _earlyReadSurface = null;
            _confirmAfterEarlyRead = null;
            _confirmAfterEarlyReadVersion = null;
            _earlyReadMarkSurface = null;
        }
        try { previous.Cancel(); }
        catch (ObjectDisposedException) { }
        previous.Dispose();
    }

    /// <summary>Abandons user actions that belong to the previous PC.</summary>
    private void BeginHostGeneration()
    {
        CancellationTokenSource previous;
        lock (_transcriptRefreshSync)
        {
            previous = _hostLifetime;
            _hostLifetime = new CancellationTokenSource();
        }
        try { previous.Cancel(); }
        catch (ObjectDisposedException) { }
        previous.Dispose();
    }

    private CancellationTokenSource CreateConnectionRequest()
    {
        lock (_transcriptRefreshSync)
        {
            var connectionLifetime = _connectionLifetime;
            return CancellationTokenSource.CreateLinkedTokenSource(
                _lifetime.Token,
                connectionLifetime.Token);
        }
    }

    private CancellationTokenSource CreateHostRequest()
    {
        lock (_transcriptRefreshSync)
        {
            var hostLifetime = _hostLifetime;
            return CancellationTokenSource.CreateLinkedTokenSource(
                _lifetime.Token,
                hostLifetime.Token);
        }
    }

    private void PostForConnection(long generation, Action action) =>
        _post(() =>
        {
            if (!_lifetime.IsCancellationRequested && generation == Volatile.Read(ref _connectionGeneration))
                action();
        });
}
