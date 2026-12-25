using System.Collections;
using System.ComponentModel;
using System.Windows.Input;
using Avalonia.Media;

namespace Lumi.UI;

// The launchpad, what a new chat offers, as the shared pieces bind to it. Each app's own view models implement these,
// with the desktop's names.

/// <summary>What a new chat offers over its composer: a greeting, what to start, and the chats that wait on the user.</summary>
public interface ILaunchpad : INotifyPropertyChanged
{
    string GreetingLead { get; }
    string GreetingName { get; }
    string GreetingTrail { get; }

    /// <summary>One line under the greeting: where the project stands, or the invitation.</summary>
    string Subtitle { get; }

    /// <summary>For you, then a tab per kind of task, as <see cref="ILaunchpadCategory"/>.</summary>
    IEnumerable Categories { get; }
    object? SelectedCategory { get; set; }

    /// <summary>The open tab's starters, as <see cref="ILaunchpadStarter"/>.</summary>
    IEnumerable Suggestions { get; }

    bool HasNeedsYou { get; }
    string NeedsYouLabel { get; }

    /// <summary>The chats that wait on the user, as <see cref="ILaunchpadChat"/>.</summary>
    IEnumerable NeedsYouItems { get; }
}

/// <summary>One of the launchpad's tabs.</summary>
public interface ILaunchpadCategory
{
    string Title { get; }
}

/// <summary>A conversation starter, which goes into the composer when picked. Nothing is sent.</summary>
public interface ILaunchpadStarter
{
    Geometry Icon { get; }

    /// <summary>Its label as words and blanks.</summary>
    IReadOnlyList<LaunchpadTemplatePart> Parts { get; }

    /// <summary>Why For you offers it. Empty in the other tabs.</summary>
    string Reason { get; }
    bool HasReason { get; }

    /// <summary>A plan from the project's brief, which wears the accent among the starters.</summary>
    bool IsFromBrief { get; }
    string AccessibleName { get; }
    ICommand UseCommand { get; }
}

/// <summary>A chat that waits on the user.</summary>
public interface ILaunchpadChat : INotifyPropertyChanged
{
    string Title { get; }
    string StateLabel { get; }

    /// <summary>Its project, and what it asks or said last.</summary>
    string Meta { get; }
    string TimeLabel { get; }

    /// <summary>A question waits for an answer; otherwise a reply waits to be read.</summary>
    bool IsWaiting { get; }
    bool IsReply { get; }
    ICommand OpenCommand { get; }
}

/// <summary>
/// Where a new chat starts, on the composer it configures: the setups the user kept, then the places Lumi learned they
/// start in. The draft's own is lit; what doesn't fit the row gathers into a stack.
/// </summary>
public interface ILaunchpadSetups : INotifyPropertyChanged
{
    /// <summary>In the row's order.</summary>
    IReadOnlyList<ILaunchpadSetup> Setups { get; }

    /// <summary>The draft's own.</summary>
    ILaunchpadSetup? ActiveSetup { get; }

    /// <summary>No setup fits the draft, so the row shows where it starts, with a pin that keeps it.</summary>
    bool HasUnsavedDraft { get; }
    ILaunchpadSetup? DraftPlace { get; }
    ICommand KeepDraftCommand { get; }
    string KeepDraftTooltip { get; }

    /// <summary>Some have no room on the row.</summary>
    bool HasOverflow { get; }
    string OverflowLabel { get; }
    string OverflowAccessibleName { get; }

    /// <summary>The first few of those, as <see cref="LaunchpadBadge"/>.</summary>
    IEnumerable OverflowPreview { get; }

    /// <summary>The draft's own is among them, so the stack wears its light.</summary>
    bool IsOverflowActive { get; }

    /// <summary>What the stack's shelf holds while it is open: those setups, then <see cref="LaunchpadNewStarterTile"/>.</summary>
    IEnumerable ShelfItems { get; }
    void OpenShelf();

    /// <summary>Which of <see cref="Setups"/> have room on the row, in their order.</summary>
    void ApplyRowFit(IReadOnlyList<bool> shown);

    /// <summary>Puts a setup that isn't kept yet on the card, filled from the draft.</summary>
    ICommand OpenNewStarterCommand { get; }

    /// <summary>The card a setup opens.</summary>
    ILaunchpadEditor Editor { get; }

    /// <summary>A setup's card should open beside it.</summary>
    event Action<ILaunchpadSetup>? EditorRequested;

    /// <summary>The setups changed, or what the draft starts with, so the row has to be fitted again.</summary>
    event Action? RowChanged;
}

/// <summary>A setup: one click starts the draft there.</summary>
public interface ILaunchpadSetup : INotifyPropertyChanged
{
    string Title { get; }
    LaunchpadBadge Badge { get; }

    /// <summary>Everything it starts with.</summary>
    string Meta { get; }

    /// <summary><see cref="Meta"/>, or for the draft's own what a click does.</summary>
    string ToolTip { get; }
    string AccessibleName { get; }

    bool IsKept { get; }
    bool IsWorktree { get; }

    /// <summary>Another setup has its name and stays in the project's folder.</summary>
    bool TellsWorktree { get; }

    /// <summary>What else tells it from another of its name: its agent, model or effort.</summary>
    string TellText { get; }
    bool HasTellText { get; }

    bool IsActive { get; }
    bool IsInRow { get; }

    /// <summary>It is the first learned one the row shows after kept ones.</summary>
    bool HasDividerBefore { get; }

    ICommand SelectCommand { get; }
    ICommand EditCommand { get; }
}

/// <summary>The new setup's "+", which a full row's stack folds into its shelf after the setups it holds.</summary>
public sealed class LaunchpadNewStarterTile
{
    public static LaunchpadNewStarterTile Instance { get; } = new();

    private LaunchpadNewStarterTile()
    {
    }
}

/// <summary>
/// A setup's card. A learned one says how often the user starts there, to keep, rename or dismiss it. A kept one, or one
/// that isn't kept yet, is a form.
/// </summary>
public interface ILaunchpadEditor : INotifyPropertyChanged
{
    /// <summary>It has a setup to show.</summary>
    bool IsOpen { get; }

    /// <summary>What it shows isn't kept until <see cref="AddCommand"/>.</summary>
    bool IsNew { get; }
    bool IsKept { get; }
    bool IsLearned { get; }
    bool ShowsForm { get; }

    // A learned one.
    string Heading { get; }
    string UsesText { get; }
    bool HasUsesText { get; }
    bool CanHide { get; }
    ICommand HideCommand { get; }
    ICommand RenameCommand { get; }
    ICommand KeepCommand { get; }

    // The form.
    LaunchpadBadge? Badge { get; }

    /// <summary>The name being typed.</summary>
    string Name { get; set; }

    /// <summary>Its place's name, which it has until it is given one.</summary>
    string NamePlaceholder { get; }
    ICommand CommitNameCommand { get; }
    bool IsChoosingIcon { get; }
    ICommand ToggleIconsCommand { get; }

    /// <summary>As <see cref="ILaunchpadIconChoice"/>.</summary>
    IEnumerable Icons { get; }
    LaunchpadBadge? PlaceBadge { get; }
    bool CanUseWorktree { get; }
    bool IsWorktree { get; }
    ICommand ToggleWorktreeCommand { get; }

    /// <summary>Its model is gone, so it starts with the default one.</summary>
    string RetiredModelNote { get; }
    bool HasRetiredModelNote { get; }

    /// <summary>The default model, then the others, as <see cref="ILaunchpadChoice"/>.</summary>
    IEnumerable Models { get; }

    /// <summary>The efforts of a model of its own, as <see cref="ILaunchpadChoice"/>.</summary>
    IEnumerable Qualities { get; }
    bool HasQualities { get; }
    ICommand RemoveCommand { get; }
    ICommand AddCommand { get; }

    // Where a new one starts, in place of its form.
    string PlaceAccessibleName { get; }
    ICommand ChoosePlaceCommand { get; }
    bool IsChoosingPlace { get; }
    ICommand BackToFormCommand { get; }
    string PlaceQuery { get; set; }
    ILaunchpadPlace? JustChatPlace { get; }
    bool HasJustChatPlace { get; }

    /// <summary>As <see cref="ILaunchpadPlace"/>.</summary>
    IEnumerable PlaceProjects { get; }
    bool HasPlaceProjects { get; }

    /// <summary>As <see cref="ILaunchpadPlace"/>.</summary>
    IEnumerable PlaceAgents { get; }
    bool HasPlaceAgents { get; }
    bool HasNoPlaceMatch { get; }

    /// <summary>Picks the first place the search shows.</summary>
    void SelectFirstPlace();

    /// <summary>Lets go of the setup once the card is gone.</summary>
    void Close();

    /// <summary>The name should take the keyboard, to be typed over.</summary>
    event Action? NameFocusRequested;
}

/// <summary>Something to choose on a setup's card: a model, or an effort.</summary>
public interface ILaunchpadChoice
{
    string Title { get; }

    /// <summary>For the default model, what it is now.</summary>
    string Hint { get; }
    bool HasHint { get; }
    bool IsCurrent { get; }
    ICommand SelectCommand { get; }
}

/// <summary>An icon a setup can wear: its place's badge, or a line icon.</summary>
public interface ILaunchpadIconChoice
{
    LaunchpadBadge Badge { get; }
    bool IsCurrent { get; }
    ICommand SelectCommand { get; }
}

/// <summary>A place a new setup can start in: a project, an agent, or neither.</summary>
public interface ILaunchpadPlace : INotifyPropertyChanged
{
    string Title { get; }
    LaunchpadBadge Badge { get; }

    /// <summary>When the user last worked there.</summary>
    string Meta { get; }
    bool HasMeta { get; }
    bool IsCurrent { get; }
    ICommand SelectCommand { get; }
}
