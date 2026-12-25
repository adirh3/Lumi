using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.UI;
using Lumi.ViewModels;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>
/// The chat's plan, or what one agent did, on a page of its own beside the chat in a desktop window. A page keeps what it
/// shows until its pane is gone.
/// </summary>
public sealed partial class ChatPageViewModel(ICommand close) : ObservableObject
{
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string? _subtitle;
    [ObservableProperty] private string? _plan;
    [ObservableProperty] private AgentRunViewModel? _run;

    public ICommand CloseCommand { get; } = close;

    internal ChatPageViewModel Show(string? plan)
    {
        var summary = WorkspacePlanSummary.Parse(plan);
        Title = summary.Title ?? Strings.Get("Plan");
        Subtitle = summary.HasTasks ? UIText.Format("Workspace_PlanProgress", summary.CompletedCount, summary.TaskCount) : null;
        Plan = Strings.LocalizeMobileTruncation(plan);
        return this;
    }

    internal ChatPageViewModel Show(AgentRunViewModel run)
    {
        Title = run.DisplayName;
        Subtitle = UIText.Lookup("Workspace_Agents");
        Run = run;
        return this;
    }
}

/// <summary>The chat's plan, after its last answer.</summary>
public sealed class PlanCardViewModel(ICommand open) : TranscriptItemViewModel("plan", "plan"), IPlanCard
{
    public string StatusText => Strings.Get("Plan");
    public ICommand? OpenCommand { get; } = open;
}

// The chat's plan and what an agent did: a sheet over the chat on a phone, a panel beside it where two panes fit, and in a
// desktop window a page where a file opens, as in the window's own Workspace.
public sealed partial class MobileChatViewModel
{
    [ObservableProperty] private string? _planContent;

    /// <summary>The plan is open. Chat-level state, opened from the chat's title, its details or the plan's chip.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenSheet), nameof(HasSidePanelOpen), nameof(IsPlanSheetOpen))]
    private bool _isPlanOpen;

    /// <summary>What an agent was asked and what it answered is open.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenSheet), nameof(HasSidePanelOpen), nameof(IsAgentSheetOpen))]
    private bool _isAgentOpen;

    /// <summary>The agent that is open. It stays while its sheet slides away.</summary>
    [ObservableProperty] private AgentRunViewModel? _selectedAgent;

    /// <summary>
    /// With room for two panes, the plan and an agent's work open as a panel beside the chat rather than a sheet
    /// over it, so the conversation stays readable and the composer usable.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenSheet), nameof(HasSidePanelOpen))]
    private bool _useSidePanels;

    /// <summary>In a desktop window, the one of the two that is open.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreview))]
    private ChatPageViewModel? _page;

    private PlanCardViewModel? _planCard;

    /// <summary>A supporting panel is open beside the chat.</summary>
    public bool HasSidePanelOpen => UseSidePanels && (IsPlanSheetOpen || IsAgentSheetOpen);

    /// <summary>The plan's and the agent's sheets, which a desktop window never opens.</summary>
    public bool IsPlanSheetOpen
    {
        get => IsPlanOpen && !ShowsLikePc;
        set => IsPlanOpen = value;
    }

    public bool IsAgentSheetOpen
    {
        get => IsAgentOpen && !ShowsLikePc;
        set => IsAgentOpen = value;
    }

    public bool HasPlan => !string.IsNullOrWhiteSpace(PlanContent);

    [RelayCommand]
    private void OpenPlan() => IsPlanOpen = true;

    partial void OnPlanContentChanged(string? value)
    {
        OnPropertyChanged(nameof(HasPlan));
        PlacePlan();

        // A plan that disappears must not leave an empty sheet hanging over the conversation.
        if (!HasPlan)
            IsPlanOpen = false;
        else if (Page is { Run: null } page)
            page.Show(value);
    }

    partial void OnIsPlanOpenChanged(bool value)
    {
        if (value)
            OpenPage(() => new ChatPageViewModel(CloseFilePreviewCommand).Show(PlanContent), other: () => IsAgentOpen = false);
        else if (Page is { Run: null })
            Page = null;
    }

    partial void OnIsAgentOpenChanged(bool value)
    {
        if (value)
            OpenPage(() => SelectedAgent is { } run ? new ChatPageViewModel(CloseFilePreviewCommand).Show(run) : null, other: () => IsPlanOpen = false);
        else
        {
            SelectedAgent?.SetOpen(false);
            if (Page is { Run: not null })
                Page = null;
        }
    }

    partial void OnSelectedAgentChanged(AgentRunViewModel? value)
    {
        if (value is not null && Page is { Run: not null } page)
            page.Show(value);
    }

    /// <summary>
    /// Beside the chat there is room for one thing, as on the desktop: what opens takes the other's place, so neither lands
    /// hidden underneath. The page is there first, so its pane is never empty between the two.
    /// </summary>
    private void OpenPage(Func<ChatPageViewModel?> page, Action other)
    {
        if (ShowsLikePc)
            Page = page();
        else if (!UseSidePanels)
            return;

        other();
        ClosePane();
    }

    /// <summary>What opens in the pane takes the place of the plan or the agent beside the chat.</summary>
    private void LeavePages()
    {
        if (UseSidePanels || ShowsLikePc)
            IsPlanOpen = IsAgentOpen = false;
    }

    private void OpenAgent(AgentRunViewModel agent)
    {
        SelectedAgent?.SetOpen(false);
        SelectedAgent = agent;
        IsAgentOpen = true;
        agent.SetOpen(true);
    }

    /// <summary>The open agent stays the one its line shows, though that is drawn anew or folds with the work around it.</summary>
    private void FollowOpenAgent()
    {
        if (!IsAgentOpen || SelectedAgent is not { } open)
            return;

        var line = FindAgent(open.Id);
        if (line is null)
            open.ReadAgain();
        else if (!ReferenceEquals(line, open))
        {
            line.OpenInPlaceOf(open);
            SelectedAgent = line;
        }
    }

    private void ResetAgent()
    {
        IsAgentOpen = false;
        SelectedAgent = null;
    }

    /// <summary>
    /// As on the desktop, a chip after the chat's last answer opens its plan. While Lumi works on the next one it stays
    /// where it is. An earlier page of the conversation has none.
    /// </summary>
    private void PlacePlan()
    {
        var place = !HasPlan || !IsLatestWindow || IsCompanion ? null
            : Turns.LastOrDefault(static turn => turn.HasFinalAnswer) ?? (IsBusy ? null : Turns.LastOrDefault());
        foreach (var turn in Turns)
            turn.PlanCard = ReferenceEquals(turn, place) ? _planCard ??= new PlanCardViewModel(OpenPlanCommand) : null;
    }
}
