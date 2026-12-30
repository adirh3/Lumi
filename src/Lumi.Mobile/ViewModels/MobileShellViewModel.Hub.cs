using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>
/// A session's part in Devices, where the computer it shows may be one of several. The desktop and Android apps
/// replace the whole session to change computers; the web app leaves its page.
/// </summary>
public sealed partial class MobileShellViewModel
{
    private readonly Func<string, bool>? _openComputerWebApp = MobilePlatformServices.HostEnvironment.OpenComputerWebApp;
    private bool _leavingForAnotherComputer;

    /// <summary>What replaces this session with another computer's; null in the web app.</summary>
    public HubViewModel? Hub { get; }

    /// <summary>The session fills a desktop window, which has its own title bar, appearance and network settings.</summary>
    public bool IsDesktopHub => Hub is { IsDesktop: true };

    /// <summary>The docked chat list stands in for the desktop window's sidebar, which has New chat and the button that hides it.</summary>
    public bool HasDesktopSidebar => IsDesktopHub && IsDrawerDocked;

    /// <summary>A desktop window whose chat list is hidden has a rail of places in its stead, which counts the unread chats too.</summary>
    public bool ShowSidebarRail => IsDesktopHub && CanDockDrawer && IsSidebarCollapsed;

    /// <summary>What the rail takes beside the chat.</summary>
    private const double SidebarRailWidth = 54;

    /// <summary>The user hid the chat list or brought it back. The desktop window does the same with its own.</summary>
    public event Action<bool>? SidebarToggled;

    /// <summary>The width the user gave the desktop window's own sidebar.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DrawerWidth), nameof(NavigationLeadingWidth), nameof(ProjectPickerSheetMargin))]
    private double? _preferredDrawerWidth;

    private SettingsSection FirstSettingsSection => !IsDesktopHub ? SettingsSection.Appearance
        : HasChatDefaults ? SettingsSection.ChatDefaults : SettingsSection.Connection;

    /// <summary>The picker opened from this screen. A desktop window has it in the title bar instead.</summary>
    public HubPickerViewModel? ComputerPicker { get; }
    public bool HasComputerPicker => ComputerPicker is not null;
    public IRelayCommand? OpenHubCommand => ComputerPicker?.OpenCommand;
    public bool ShowDrawerTitle => !IsDesktopHub && !HasComputerPicker;
    public bool HasOtherComputers => Hub is { IsDesktop: false } && _settings.OtherComputers is { Count: > 0 };

    internal void NotifyComputerPickerChanged() => OnPropertyChanged(nameof(CanGoBack));

    internal void SetDiscoveryNetwork(RemoteNetwork network)
    {
        _settings.DiscoveryNetwork = network;
        _store.Save(_settings);
    }

    /// <summary>Nothing would be cut off or lost by leaving: no command on its way, and no edit left unsaved.</summary>
    internal bool CanSwitchComputer => Volatile.Read(ref _commandsInFlight) == 0 && (IsPaired || !Connect.IsBusy)
        && !Chat.HasPendingOperation && !Chat.IsEditingMessage
        && !Library.HasUnsavedChanges && !Library.IsSaving && !Library.IsActionBusy && !IsChatActionBusy
        && !HasPendingShare && !(IsMyLumiSetupOpen && MyLumiDraft?.HasChanges == true);

    // ── Leaving one computer and returning to it, in the desktop and Android apps ───────────

    private bool _resumeHubStream;

    internal sealed record HubState(Guid? HostId, string PairingScope, MobileResumeState Resume, Guid? ProjectId,
        RemoteChatFilter Filter, MobileChatViewModel.ParkedDrafts Drafts, string[]? StreamCapabilities)
    {
        internal long ParkedAt { get; } = Environment.TickCount64;
        internal PhoneCopy? Preview { get; set; }
    }

    // The parked drafts have the open chat's, whole. The screen's copy of it would come back once more in the next new chat.
    internal HubState ParkHubState()
    {
        StoreChatList();
        return new(Client.PairedHostId, PhoneCopy.ScopeOf(_settings.Token), CaptureResume() with { Draft = "" },
            ActiveProjectId, _chatFilter, new(Chat), Client.StreamCapabilities)
        {
            Preview = IsDesktopHub ? _copy.ForComputerSwitch(Chat.ChatId) : null
        };
    }

    /// <summary>The app is still running, on another computer: what it suggested in this run isn't suggested again.</summary>
    internal void ContinueRunOf(MobileShellViewModel previous) =>
        (_setupSuggested, _notificationsSuggested, _notificationsPermissionPrompted) =
        (previous._setupSuggested, previous._notificationsSuggested, previous._notificationsPermissionPrompted);

    /// <summary>Opens where the user left this computer: in this run or, on a phone, in an earlier one.</summary>
    internal void RestoreHubState(HubState? previous)
    {
        if (previous is null)
        {
            ShowStartupSurface();
            return;
        }
        // First, since the phone's own copy of the list is shown through them.
        _chatFilter = previous.Filter;
        _settings.ChatListGroupByStatus = previous.Filter.GroupByStatus;
#pragma warning disable MVVMTK0034 // Restore before bootstrap without starting a project reload.
        _activeProjectId = previous.ProjectId;
#pragma warning restore MVVMTK0034
        ChatList.SetScope(previous.ProjectId, _chatFilter, reload: false);
        ShowStartupSurface(previous.Resume);
        if (previous.StreamCapabilities is { } capabilities)
        {
            // This only shapes the request. The new client still blocks commands until the PC answers.
            Client.RestoreCapabilities(capabilities);
            _resumeHubStream = true;
        }
        // The list the computer was chosen from must not cover a new chat's draft: New chat there starts an empty one.
        if (previous.Drafts.Restore(Chat) && Chat.ChatId == Guid.Empty)
            IsDrawerOpen = false;
    }

    /// <summary>
    /// Completes once the computer's chats are listed, or its connection needs the user, and after
    /// <paramref name="limit"/> at the latest.
    /// </summary>
    internal async Task WaitForChatsAsync(TimeSpan limit)
    {
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ChatList.Rebuilt += Check;
        PropertyChanged += OnChanged;
        Check();
        await Task.WhenAny(settled.Task, Task.Delay(limit));
        ChatList.Rebuilt -= Check;
        PropertyChanged -= OnChanged;

        void OnChanged(object? sender, PropertyChangedEventArgs e) => Check();
        void Check()
        {
            if (ChatList.HasFirstPage || IsConnectionOffline || IsGatewaySignInRequired || Client.RequiresUpdate || !IsPaired)
                settled.TrySetResult();
        }
    }

    // ── Leaving this page for another computer's web app ────────────────────────────────────

    internal void OpenWebComputer(string origin)
    {
        if (!IsPaired || !_isApplicationActive || !CanSwitchComputer)
            throw new InvalidOperationException(Strings.Get("HubBusy"));
        if (Chat.HasWorkOutsideWebResume || !TrySaveResumeState() && Chat.HasUnsentWork)
            throw new InvalidOperationException(Strings.Get("HubWebDraft"));
        if (_openComputerWebApp?.Invoke(origin) != true)
            throw new InvalidOperationException(Strings.Get("HubWebOpenFailed"));
        _leavingForAnotherComputer = true;
    }
}
