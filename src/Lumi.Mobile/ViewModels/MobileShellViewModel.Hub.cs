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
        _settings.DiscoverOnLocalNetwork = network == RemoteNetwork.LocalNetwork;
        _store.Save(_settings);
    }

    /// <summary>Nothing would be cut off or lost by leaving: no command on its way, and no edit left unsaved.</summary>
    internal bool CanSwitchComputer => Volatile.Read(ref _commandsInFlight) == 0 && (IsPaired || !Connect.IsBusy)
        && !Chat.HasPendingOperation && !Chat.IsEditingMessage
        && !Library.HasUnsavedChanges && !Library.IsSaving && !Library.IsActionBusy && !IsChatActionBusy
        && !HasPendingShare && MyLumiDraft?.HasChanges != true;

    // ── Leaving one computer and returning to it, in the desktop and Android apps ───────────

    internal sealed record HubState(Guid? HostId, MobileResumeState Resume, Guid? ProjectId, RemoteChatFilter Filter,
        MobileChatViewModel.ParkedDrafts Drafts);

    internal HubState ParkHubState() => new(Client.PairedHostId, CaptureResume(), ActiveProjectId, _chatFilter, new(Chat));

    internal void RestoreHubState(HubState? previous)
    {
        ShowStartupSurface(previous?.Resume);
        if (previous is null)
            return;
        _chatFilter = previous.Filter;
        _settings.ChatListGroupByStatus = previous.Filter.GroupByStatus;
#pragma warning disable MVVMTK0034 // Restore before bootstrap without starting a project reload.
        _activeProjectId = previous.ProjectId;
#pragma warning restore MVVMTK0034
        ChatList.SetScope(previous.ProjectId, _chatFilter, reload: false);
        // The list the computer was chosen from must not cover a new chat's draft: New chat there starts an empty one.
        if (previous.Drafts.Restore(Chat) && Chat.ChatId == Guid.Empty)
            IsDrawerOpen = false;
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
