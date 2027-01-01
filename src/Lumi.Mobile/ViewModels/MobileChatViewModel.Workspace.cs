using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Features;
using Lumi.Remote.Protocol;
using Lumi.ViewModels;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

// The chat's Workspace, in the pane a file opens in: beside the chat when there is room, over it otherwise. What its rows
// open lies on it, and leads back to it.
public sealed partial class MobileChatViewModel
{
    /// <summary>The Workspace while it is open, also beneath a page.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreview))]
    private ChatWorkspaceViewModel? _workspace;

    /// <summary>
    /// The user keeps the Workspace open beside every chat. Only a desktop window does, which remembers it as for the
    /// chats of its own computer.
    /// </summary>
    [ObservableProperty] private bool _keepsWorkspace;

    /// <summary>
    /// The Workspace has a place of its own beside the chat, as in a desktop window that is wide enough. Without one it is a
    /// page over the chat, or for as long as the user looks at it beside it, that Back leads out of.
    /// </summary>
    [ObservableProperty] private bool _hasWorkspacePlace;

    private bool StaysOpen => KeepsWorkspace && HasWorkspacePlace && StrategyPage is null;

    // Opened again, it shows at once what it had.
    private ChatWorkspaceViewModel? _lastWorkspace;
    private ChatWorkspacePage? _lastStrategy;
    private readonly HashSet<Guid> _closedStrategyPages = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowHeaderStrategy), nameof(WorkspaceLabel))]
    private ChatWorkspacePage? _strategyPage;

    public bool ShowHeaderStrategy => StrategyPage is not null && (HasPage || Workspace?.Page is null);
    public string WorkspaceLabel => StrategyPage?.Title ?? Strings.Get("Workspace_Title");

    /// <summary>
    /// The PC lists what is in the Workspace. My Lumi's header is a messaging app's and has no button for it; in a desktop
    /// window it can stay open beside any chat, a new one too.
    /// </summary>
    public bool CanOpenWorkspace => _sink is IRemoteChatDetailsSink { SupportsWorkspace: true } && (ShowsLikePc || HasChat && !IsCompanion);

    /// <summary>The overview itself is in view.</summary>
    internal bool IsOverviewShown => Workspace is { Page: null } && !HasPage;

    /// <summary>What the pane shows belongs to the Workspace's button. The browser has one of its own.</summary>
    public bool IsWorkspaceActive => HasPreview && LiveBrowser is null;

    /// <summary>The page in the pane leads back to the Workspace, which is always behind it where it has its own place.</summary>
    internal bool LeadsToWorkspace => Workspace?.Page is not null || HasPage && (Workspace is not null || HasWorkspacePlace && CanOpenWorkspace);

    /// <summary>There is a step back in the pane. In its own place the overview itself stays until a button closes it.</summary>
    internal bool CanLeavePane => HasPage || Workspace is { } workspace && (!HasWorkspacePlace || workspace.CanStepBack);

    private bool HasPage => IsFilePreviewOpen || IsGitChangesOpen || LiveBrowser is not null || Page is not null;

    partial void OnWorkspaceChanged(ChatWorkspaceViewModel? oldValue, ChatWorkspaceViewModel? newValue)
    {
        oldValue?.SetOpen(false);
        newValue?.SetOpen(true);
    }

    [RelayCommand]
    private void ToggleWorkspace()
    {
        if (IsWorkspaceActive)
        {
            CloseWorkspace();
            return;
        }

        if (StrategyPage is not null)
        {
            OpenStrategy();
            return;
        }

        // From the browser it only brings the overview back.
        if (HasWorkspacePlace && LiveBrowser is null)
            KeepsWorkspace = true;
        OpenWorkspace();
    }

    /// <summary>Closes the pane with all it holds, and keeps it closed.</summary>
    [RelayCommand]
    private void CloseWorkspace()
    {
        if (StrategyPage is { } page)
            _closedStrategyPages.Add(page.Key);
        else
            KeepsWorkspace = false;
        CloseFilePreview();
    }

    [RelayCommand]
    private void LeavePane() => StepBackInPane();

    /// <summary>
    /// One step back: from a page to the Workspace, from one kind to everything and, unless it has a place of its own, from there
    /// to the chat. False when there is none.
    /// </summary>
    private bool StepBackInPane()
    {
        if (HasPage && LeadsToWorkspace)
            OpenWorkspace();
        else if (HasPage)
            CloseFilePreview();
        else if (Workspace?.StepBack() != true)
        {
            if (!CanLeavePane)
                return false;
            CloseFilePreview();
        }
        return true;
    }

    /// <summary>Shows the overview. It is there first, so its pane is never empty between it and a page that closes.</summary>
    private void OpenWorkspace()
    {
        if (CanOpenWorkspace)
            Workspace ??= WorkspaceOf(ChatId);
        ClosePages();
    }

    [RelayCommand]
    private void OpenStrategy()
    {
        if (!CanOpenWorkspace || StrategyPage is not { } page)
            return;

        _closedStrategyPages.Remove(page.Key);
        var workspace = Workspace ?? WorkspaceOf(ChatId);
        workspace.ShowPage(page);
        Workspace = workspace;
        ClosePages();
    }

    internal void WorkspacePageChanged() => OnPropertyChanged(nameof(HasPreview));

    [RelayCommand(CanExecute = nameof(CanOpenParticipant))]
    private void OpenParticipant(Guid id) => LinkedChatOpenRequested?.Invoke(id, Strings.Get("Chat"));

    private bool CanOpenParticipant(Guid id) => id != Guid.Empty && id != ChatId && !AwaitsPc;

    internal void ApplyStrategy(RemoteStrategyHeader? header, RemoteStrategyPage? details = null)
    {
        var page = header is null || !CanOpenWorkspace ? null
            : MobileStrategies.Show(header, _lastStrategy, SetWorkspacePausedAsync, details);
        if (page is not null)
            _lastStrategy = page;
        if (StrategyPage == page)
            return;

        StrategyPage = page;
        if (Workspace is { } workspace)
        {
            workspace.Overview.StrategyPage = page;
            if (workspace.Page is not null)
                workspace.ShowPage(page);
        }
        // Only a desktop window can open a page without covering the conversation.
        if (page is not null && HasWorkspacePlace && !HasPage)
        {
            if (_closedStrategyPages.Contains(page.Key))
                Workspace = null;
            else
                OpenStrategy();
        }
    }

    private async Task<string?> SetWorkspacePausedAsync(Guid key, bool paused)
    {
        if (AwaitsPc || Workspace is not { Page: { } page } workspace || page.Key != key)
            return Strings.Get("ActionIncomplete");

        var host = Volatile.Read(ref _hostGeneration);
        var activation = _surfaceActivationGeneration;
        var error = await AskPcAsync(new RemoteCommand(RemoteProtocol.Actions.SetChatPaused)
            .With("workspace", key.ToString()).With("paused", paused ? "true" : "false"));
        if (!IsCurrentHost(host) || !IsCurrentActivation(activation) || Workspace != workspace || workspace.Page != page)
            return null;
        workspace.Refresh();
        return error;
    }

    private void ClosePages()
    {
        ClosePane();
        LeavePages();
    }

    /// <summary>Another chat is open, or the PC is there: where the user keeps the Workspace open, this chat's shows.</summary>
    private void FollowWorkspace()
    {
        OnPropertyChanged(nameof(CanOpenWorkspace));
        if (Workspace is null ? StaysOpen : Workspace.ChatId != ChatId)
            Workspace = StaysOpen && CanOpenWorkspace ? WorkspaceOf(ChatId) : null;
    }

    private ChatWorkspaceViewModel WorkspaceOf(Guid chatId) => _lastWorkspace?.ChatId == chatId
        ? _lastWorkspace
        : _lastWorkspace = new ChatWorkspaceViewModel(this, chatId, (IRemoteChatDetailsSink)_sink);

    partial void OnKeepsWorkspaceChanged(bool value) => FollowWorkspace();

    partial void OnHasWorkspacePlaceChanged(bool value)
    {
        // A window that gets too narrow for both keeps the chat.
        if (!value)
            Workspace = null;
        FollowWorkspace();
    }

    /// <summary>The app left the screen, or is back on it. What asks the PC for itself does so only while it can be seen.</summary>
    internal void SetAppActive(bool isActive)
    {
        Header.SetAppActive(isActive);
        Workspace?.SetVisible(isActive);
    }

    private void NotifyWorkspace(string? changed)
    {
        switch (changed)
        {
            case nameof(HasPreview):
                OnPropertyChanged(nameof(IsWorkspaceActive));
                OnPropertyChanged(nameof(ShowHeaderStrategy));
                break;
            case nameof(AwaitsPc):
                OpenParticipantCommand.NotifyCanExecuteChanged();
                OpenLiveBrowserCommand.NotifyCanExecuteChanged();
                break;
            case nameof(ChatId) or nameof(IsCompanion) or nameof(IsConnected):
                if (changed == nameof(ChatId))
                {
                    StrategyPage = null;
                    OpenParticipantCommand.NotifyCanExecuteChanged();
                }
                FollowWorkspace();
                break;
        }
    }
}
