using System.Collections;
using System.Globalization;
using System.Windows.Input;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Remote.Protocol;
using Lumi.UI;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>
/// The new chat's launchpad, as the PC projects it (<see cref="RemoteNewChatExperience"/>): the greeting and the line
/// under it, For you and a tab per kind of task with their starters, and the setups on the composer. The row holds the
/// setups the user kept, by their names, then the places Lumi learned they start in, Just chat among them. The most
/// specific one that fits the draft is lit; those the screen has no room for gather into a stack; and a draft no setup
/// fits shows where it starts, dashed, with a pin that keeps it. A PC from before the launchpad still gets its three
/// setups and starters.
/// </summary>
public sealed partial class LaunchpadViewModel : ObservableObject, ILaunchpad, ILaunchpadSetups
{
    internal const string ForYouTabId = "for-you";

    private readonly MobileShellViewModel _shell;
    private RemoteNewChatExperience? _experience;
    private IReadOnlyList<LaunchpadPlaceItem> _places = [];
    private bool _keepingDraft;

    /// <summary>The chat list's project when a setup was first applied to the draft.</summary>
    private Guid? _projectBeforeSetup;

    internal LaunchpadViewModel(MobileShellViewModel shell)
    {
        _shell = shell;
        Editor = new LaunchpadStarterEditor(this, shell);
        Subtitle = Strings.Get("NewChatBrief");
        SetupsTitle = Strings.Get("UsualSetups");
        // The phone's own starters until a PC sends its new chat.
        RefreshSuggestions();
    }

    private MobileChatViewModel Chat => _shell.Chat;

    /// <summary>The PC projects the launchpad: its tabs, its starters and a setup's card.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCategories))]
    [NotifyPropertyChangedFor(nameof(ShowsSetups))]
    [NotifyPropertyChangedFor(nameof(ShowsNewStarterButton))]
    private bool _isSupported;

    /// <summary>The PC sent a new chat, with at least its setups.</summary>
    [ObservableProperty] private bool _hasNewChat;

    /// <summary>What a setup on the default model starts with now ("GPT-6.1 Sol").</summary>
    internal string DefaultModelName => _experience?.DefaultModel ?? "";

    /// <summary>The icons a setup can wear, by their keys.</summary>
    internal IReadOnlyList<string> StarterIcons => _experience?.StarterIcons ?? [];

    // ── The greeting ──

    /// <summary>The PC's, for the user and the hour, else the phone's own.</summary>
    public string Greeting
    {
        get
        {
            if (_experience?.Greeting is { } greeting && !string.IsNullOrWhiteSpace(greeting))
                return greeting;

            var part = DateTime.Now.Hour switch
            {
                < 5 => Strings.Get("GreetingLateNight"),
                < 12 => Strings.Get("GreetingMorning"),
                < 18 => Strings.Get("GreetingAfternoon"),
                _ => Strings.Get("GreetingEvening")
            };
            return string.IsNullOrWhiteSpace(_shell.UserName)
                ? Strings.Get("GreetingWithoutName", part)
                : Strings.Get("GreetingWithName", part, _shell.UserName);
        }
    }

    private WelcomeGreeting GreetingParts => WelcomeGreeting.Split(Greeting, _shell.UserName);
    public string GreetingLead => GreetingParts.Lead;
    public string GreetingName => GreetingParts.Name;
    public string GreetingTrail => GreetingParts.Trail;

    /// <summary>The line under the greeting: the project brief's opening sentence, or the invitation.</summary>
    [ObservableProperty] private string _subtitle = "";

    internal void RefreshGreeting()
    {
        OnPropertyChanged(nameof(Greeting));
        OnPropertyChanged(nameof(GreetingLead));
        OnPropertyChanged(nameof(GreetingName));
        OnPropertyChanged(nameof(GreetingTrail));
    }

    // ── What to start ──

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCategories))]
    private IReadOnlyList<LaunchpadCategoryItem> _categories = [];

    public bool HasCategories => IsSupported && Categories.Count > 1;

    [ObservableProperty] private LaunchpadCategoryItem? _selectedCategory;

    /// <summary>The open tab's starters; For you follows the project the new chat starts in.</summary>
    [ObservableProperty] private IReadOnlyList<LaunchpadStarterItem> _suggestions = [];

    /// <summary>
    /// The words of every tab's starters where the new chat starts (For you, then each tab), as their capsules show
    /// them, so the view keeps room for the tab needing the most lines and switching tabs moves nothing. Empty for an
    /// older PC, which has no tabs.
    /// </summary>
    [ObservableProperty] private IReadOnlyList<IReadOnlyList<string>> _suggestionTexts = [];

    /// <summary>Asks the view to begin a starter's fill-in on the composer: its blanks, in order.</summary>
    internal event Action<IReadOnlyList<string>>? StarterApplied;

    partial void OnSelectedCategoryChanged(LaunchpadCategoryItem? value) => RefreshSuggestions();

    // ── The setups ──

    [ObservableProperty] private string _setupsTitle = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSetups))]
    [NotifyPropertyChangedFor(nameof(ShowsSetups))]
    private IReadOnlyList<LaunchpadSetupItem> _setups = [];

    public bool HasSetups => Setups.Count > 0;

    /// <summary>The setups row: the launchpad's (Just chat at least), or an older PC's.</summary>
    public bool ShowsSetups => IsSupported || HasSetups;

    /// <summary>The draft's setup: the most specific one that fits it.</summary>
    [ObservableProperty] private LaunchpadSetupItem? _activeSetup;

    /// <summary>No setup fits the draft (a project picked in the composer, say), so the row shows where it starts, dashed, with a pin.</summary>
    [ObservableProperty] private bool _hasUnsavedDraft;

    /// <summary>Where the draft starts, as a setup shows it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DraftAccessibleName))]
    private LaunchpadSetupItem _draftPlace = LaunchpadSetupItem.None;

    /// <summary>The dashed chip as a screen reader says it: "This chat's setup: Travel".</summary>
    public string DraftAccessibleName => $"{Strings.Get("Launchpad_DraftSetup")}: {DraftPlace.Title}";

    /// <summary>What the dashed chip's pin keeps, in words.</summary>
    public string KeepDraftTooltip
    {
        get
        {
            var isDefault = Chat.IsPreferredModel(Chat.Model);
            var parts = new[]
            {
                DraftPlace.PlaceTitle,
                DraftPlace.ProjectId is not null ? DraftPlace.Source.AgentName : null,
                DraftPlace.IsWorktree ? Strings.Get("Git_Worktree") : null,
                isDefault ? Strings.Get("Launchpad_StarterDefaultModel") : Chat.ModelDisplayName,
                isDefault ? null : Chat.Quality
            };
            return Strings.Get("Launchpad_KeepSetupTooltip", string.Join(" · ", parts.Where(static part => !string.IsNullOrEmpty(part))));
        }
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(KeepDraftCommand))]
    private bool _canKeepDraft;

    /// <summary>How many setups the row has no room for, gathered into its stack.</summary>
    public int OverflowCount => Overflow.Count;
    public bool HasOverflow => OverflowCount > 0;
    public string OverflowLabel => "+" + OverflowCount.ToString(CultureInfo.CurrentCulture);
    public string OverflowAccessibleName => OverflowCount == 1
        ? Strings.Get("Launchpad_StarterStackOne")
        : Strings.Get("Launchpad_StarterStack", OverflowCount);

    /// <summary>Those setups, in the row's order.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverflowCount))]
    [NotifyPropertyChangedFor(nameof(HasOverflow))]
    [NotifyPropertyChangedFor(nameof(OverflowLabel))]
    [NotifyPropertyChangedFor(nameof(OverflowAccessibleName))]
    [NotifyPropertyChangedFor(nameof(ShowsNewStarterButton))]
    private IReadOnlyList<LaunchpadSetupItem> _overflow = [];

    /// <summary>The first three of them, as the stack's overlapping badges.</summary>
    [ObservableProperty] private IReadOnlyList<LaunchpadBadge> _overflowPreview = [];

    /// <summary>The lit setup is in the stack (the row's room went to kept ones), so the stack wears its light.</summary>
    [ObservableProperty] private bool _isOverflowActive;

    /// <summary>Every setup fits, so the row ends with a round "+".</summary>
    public bool ShowsNewStarterButton => IsSupported && !HasOverflow;

    /// <summary>What the stack's shelf holds in a desktop's window. A phone raises <see cref="IsDialOpen"/>.</summary>
    [ObservableProperty] private IReadOnlyList<object> _shelfItems = [];

    /// <summary>The stack's speed dial on a phone: the setups the row has no room for, risen above it over a scrim.</summary>
    [ObservableProperty] private bool _isDialOpen;

    /// <summary>A setup's card: the desktop's beside it, a phone's sheet.</summary>
    public LaunchpadStarterEditor Editor { get; }

    /// <summary>A setup's card should open beside it, in a desktop's window.</summary>
    public event Action<ILaunchpadSetup>? EditorRequested;

    /// <summary>The setups changed, so the view fits the row again.</summary>
    public event Action? RowChanged;

    // ── Needs you ──

    /// <summary>"2 chats need you", while any do.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNeedsYou))]
    private string _needsYouLabel = "";

    public bool HasNeedsYou => NeedsYouLabel.Length > 0;

    [ObservableProperty] private IReadOnlyList<LaunchpadChatItem> _needsYouItems = [];

    // ── What the PC sends ──

    internal void Apply(RemoteNewChatExperience? experience)
    {
        _experience = experience;
        HasNewChat = experience is not null;
        // A PC from before the launchpad sends no tabs, and one with the earlier launchpad no starter icons: either one's
        // three setups and starters for the hour show.
        IsSupported = experience is { Tabs.Count: > 0, StarterIcons.Count: > 0 };
        SetupsTitle = experience?.SetupsTitle ?? Strings.Get("UsualSetups");

        // A refresh that shows the same setups keeps their capsules, and one that stays keeps its place until the view
        // fits the row again.
        List<RemoteChatSetup> setups = experience is null ? [] : IsSupported ? experience.Setups : experience.Setups.Take(3).ToList();
        if (Setups.Count != setups.Count || Setups.Where((setup, index) => !setup.LooksLike(setups[index])).Any())
        {
            var previous = Setups;
            Setups = setups.Select(setup => new LaunchpadSetupItem(setup, this)
            {
                IsInRow = previous.FirstOrDefault(old => old.Id == setup.Id)?.IsInRow ?? true
            }).ToArray();
            ApplyRowFit(Setups.Select(static setup => setup.IsInRow).ToArray());
            RowChanged?.Invoke();
        }

        _places = experience?.Places.Select(place => new LaunchpadPlaceItem(place, Editor.PickPlace)).ToArray() ?? [];
        NeedsYouLabel = experience?.NeedsYou ?? "";
        NeedsYouItems = experience?.NeedsYouChats.Select(chat => new LaunchpadChatItem(chat, _shell.OpenWaitingChat)).ToArray() ?? [];

        Chat.ApplyNewChatStarters(experience?.Starters);
        RefreshCategories();
        RefreshScope();
        RefreshActiveSetup();
        Editor.Refresh();
        RefreshGreeting();
    }

    private void RefreshCategories()
    {
        IReadOnlyList<LaunchpadCategoryItem> categories = IsSupported && _experience is { } experience
            ?
            [
                new LaunchpadCategoryItem(ForYouTabId, Strings.Get("Launchpad_CategoryForYou")),
                .. experience.Tabs.Select(tab => new LaunchpadCategoryItem(tab.Id, tab.Title))
            ]
            : [];
        if (categories.SequenceEqual(Categories))
            return;

        var selectedId = SelectedCategory?.Id ?? ForYouTabId;
        Categories = categories;
        SelectedCategory = categories.FirstOrDefault(tab => tab.Id == selectedId) ?? categories.FirstOrDefault();
    }

    /// <summary>For you and the line under the greeting for the project the new chat starts in, or for none.</summary>
    private RemoteLaunchpadScope? CurrentScope()
    {
        if (_experience is not { Scopes.Count: > 0 } experience)
            return null;

        var projectId = ParseId(Chat.ProjectValue);
        return (projectId is null ? null : experience.Scopes.FirstOrDefault(scope => scope.ProjectId == projectId))
               ?? experience.Scopes.FirstOrDefault(static scope => scope.ProjectId is null)
               ?? experience.Scopes[0];
    }

    /// <summary>The new chat starts in another project: its brief and its For you.</summary>
    internal void RefreshScope()
    {
        Subtitle = _experience is null
            ? Strings.Get("NewChatBrief")
            : CurrentScope()?.Subtitle is { Length: > 0 } subtitle ? subtitle : _experience.Brief;

        IReadOnlyList<IReadOnlyList<string>> texts = IsSupported && _experience is { } experience
            ? [Texts(CurrentScope()?.ForYou ?? []), .. experience.Tabs.Select(tab => Texts(tab.Starters))]
            : [];
        if (texts.Count != SuggestionTexts.Count
            || texts.Where((set, index) => !set.SequenceEqual(SuggestionTexts[index], StringComparer.Ordinal)).Any())
        {
            SuggestionTexts = texts;
        }

        RefreshSuggestions();

        static IReadOnlyList<string> Texts(IEnumerable<RemoteLaunchpadStarter> starters)
            => starters.Select(starter => LaunchpadTemplate.Displayed(LaunchpadTemplate.Parse(starter.Label))).ToArray();
    }

    internal void RefreshSuggestions()
    {
        IReadOnlyList<LaunchpadStarterItem> starters;
        if (!IsSupported || _experience is not { } experience)
        {
            // Before the launchpad: the PC's starters for the hour, or the phone's own.
            starters = Chat.Starters.Select(starter => new LaunchpadStarterItem(
                null, LegacyIconKey(starter.IconKey), starter.Text, starter.EffectivePrompt, null, isFromBrief: false, Use, starter.Glyph)).ToArray();
        }
        else if (SelectedCategory is not { } tab || tab.Id == ForYouTabId)
        {
            starters = (CurrentScope()?.ForYou ?? []).Select(ToStarter).ToArray();
        }
        else
        {
            starters = (experience.Tabs.FirstOrDefault(candidate => candidate.Id == tab.Id)?.Starters ?? []).Select(ToStarter).ToArray();
        }

        if (starters.Count != Suggestions.Count || starters.Where((starter, index) => !starter.LooksLike(Suggestions[index])).Any())
            Suggestions = starters;

        LaunchpadStarterItem ToStarter(RemoteLaunchpadStarter starter) => new(
            starter.Id, starter.Icon, starter.Label, starter.Prompt, starter.Reason, isFromBrief: starter.Id is null, Use);
    }

    /// <summary>The phone's own starters name transcript icons; these are their launchpad equivalents.</summary>
    private static string LegacyIconKey(string key) => key switch
    {
        "plan" => "checklist",
        "create" => "document-plus",
        "search" or "chat" => key,
        _ => "lightbulb"
    };

    /// <summary>Puts a starter in the composer and selects its first blank; the PC hears which one, to learn the user's habits.</summary>
    private void Use(LaunchpadStarterItem starter)
    {
        if (string.IsNullOrWhiteSpace(starter.Prompt))
            return;

        Chat.PromptText = starter.Prompt;
        StarterApplied?.Invoke(starter.Blanks);
        if (IsSupported && starter.Id is { Length: > 0 } id)
        {
            _ = _shell.SendLaunchpadCommandAsync(new RemoteCommand(RemoteProtocol.Actions.UseStarter)
                .With("id", id)
                .With("projectId", ParseId(Chat.ProjectValue)?.ToString()),
                reportFailure: false);
        }
    }

    internal static Guid? ParseId(string? value) => Guid.TryParse(value, out var id) ? id : null;

    // ── The draft's setup ──

    /// <summary>
    /// Lights the draft's setup: the most specific one that fits it (a chosen model over the default one), the first in
    /// the row on a tie. Without one, the row shows where the draft starts, dashed, with a pin that keeps it.
    /// </summary>
    internal void RefreshActiveSetup()
    {
        var projectId = ParseId(Chat.ProjectValue);
        var agentId = ParseId(Chat.AgentValue);
        var worktree = projectId is not null && Chat.UseWorktree;

        // A Copilot agent (one without a Lumi agent's id) is no place a setup holds: nothing is lit or offered to keep.
        var hasDraft = !Chat.HasChat && (agentId is not null || string.IsNullOrWhiteSpace(Chat.AgentName));
        LaunchpadSetupItem? lit = null;
        var best = -1;
        if (hasDraft)
        {
            foreach (var setup in Setups)
            {
                var score = setup.MatchScore(projectId, agentId, worktree, Chat.Model, Chat.Quality);
                if (score > best)
                    (lit, best) = (setup, score);
            }
        }

        foreach (var setup in Setups)
        {
            setup.IsActive = ReferenceEquals(setup, lit);
            setup.CanUndo = Chat.HasDraftBeforeSetup;
            setup.ShowsMore = IsSupported && setup.IsActive;
        }

        ActiveSetup = lit;
        IsOverflowActive = lit is { IsInRow: false };
        var canKeep = IsSupported && hasDraft;
        HasUnsavedDraft = canKeep && lit is null;
        CanKeepDraft = HasUnsavedDraft && !_keepingDraft;
        if (!canKeep)
            return;

        var draft = DescribePlace("draft", projectId, agentId, worktree);
        if (!DraftPlace.LooksLike(draft))
            DraftPlace = new LaunchpadSetupItem(draft);
        OnPropertyChanged(nameof(KeepDraftTooltip));
    }

    /// <summary>
    /// A place as a setup shows it: its name and badge as the PC's places name it, else as the draft does (one the PC's
    /// list leaves out); no project or agent is Just chat.
    /// </summary>
    internal RemoteChatSetup DescribePlace(string id, Guid? projectId, Guid? agentId, bool worktree)
    {
        var listedProject = projectId is null ? null : _places.FirstOrDefault(place => place.ProjectId == projectId);
        var listedAgent = agentId is null ? null : _places.FirstOrDefault(place => place.AgentId == agentId);
        var draftProject = projectId is not null && projectId == ParseId(Chat.ProjectValue);
        var draftAgent = agentId is not null && agentId == ParseId(Chat.AgentValue);
        var projectName = listedProject?.Title ?? (draftProject ? Chat.ProjectName : null);
        var agentName = listedAgent?.Title ?? (draftAgent ? Chat.AgentName : null);
        var title = projectId is not null ? projectName : agentId is not null ? agentName : JustChatTitle;
        return new RemoteChatSetup
        {
            Id = id,
            Title = title ?? "",
            PlaceTitle = title,
            Glyph = projectId is not null ? ChatMark.InitialOf(projectName ?? "") : "",
            ProjectId = projectId,
            ProjectName = projectName,
            AgentId = agentId,
            AgentName = agentName,
            AgentGlyph = listedAgent?.Setup.Source.AgentGlyph ?? (draftAgent ? Chat.AgentGlyph : null),
            UseWorktree = worktree,
            CanUseWorktree = listedProject?.Setup.CanUseWorktree ?? (draftProject && Chat.CanChooseWorktree)
        };
    }

    private string JustChatTitle => Setups.FirstOrDefault(static setup => setup.IsJustChat)?.PlaceTitle is { Length: > 0 } title
        ? title
        : Strings.Get("Launchpad_JustChat");

    /// <summary>The places a new setup can start in: Just chat, the projects (most recently used first), the agents.</summary>
    internal IReadOnlyList<LaunchpadPlaceItem> Places() =>
    [
        new LaunchpadPlaceItem(new RemoteLaunchpadPlace
        {
            Title = JustChatTitle,
            Setup = DescribePlace("just-chat", null, null, false)
        }, Editor.PickPlace, isJustChat: true),
        .. _places
    ];

    /// <summary>The dashed chip's pin: keeps the draft's setup, as the composer has it, after the user's others.</summary>
    [RelayCommand(CanExecute = nameof(CanKeepDraft))]
    private async Task KeepDraftAsync()
    {
        _keepingDraft = true;
        CanKeepDraft = false;
        try
        {
            // The draft as its pickers show it. An empty effort is a model without any, which still marks it as the
            // draft: the PC keeps one on its default model on the default model.
            var projectId = ParseId(Chat.ProjectValue);
            await _shell.SendLaunchpadCommandAsync(new RemoteCommand(RemoteProtocol.Actions.KeepSetup)
                .With("projectId", projectId?.ToString())
                .With("agentId", ParseId(Chat.AgentValue)?.ToString())
                .With("worktree", projectId is not null && Chat.UseWorktree ? "true" : "false")
                .With("model", Chat.Model)
                .With("quality", Chat.Quality ?? "")
                .With("kept", "true"));
        }
        finally
        {
            _keepingDraft = false;
            RefreshActiveSetup();
        }
    }

    // ── Starting in a setup ──

    internal bool CanSelect => !Chat.HasChat && !Chat.IsLoading && Chat.CanChangeProjectSelection;

    internal void NotifyCanSelect()
    {
        foreach (var setup in Setups)
            setup.SelectCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Applies a setup to the draft (its project, agent, checkout, model and effort; the prompt and attachments stay);
    /// the lit one again puts back the draft it replaced, as on the desktop. One from the speed dial folds it.
    /// </summary>
    internal void Select(LaunchpadSetupItem setup)
    {
        IsDialOpen = false;
        if (!CanSelect)
        {
            Chat.ErrorText = Strings.Get("SetupsBeforeFirstMessage");
            return;
        }
        if (!Setups.Contains(setup))
        {
            Chat.ErrorText = Strings.Get("SetupUnavailable");
            return;
        }

        // Only switch between projects. Set the filter first because it also sets a blank chat's
        // project; the setup or restored draft has the last word.
        if (!setup.IsActive)
        {
            if (!Chat.HasDraftBeforeSetup)
            {
                _projectBeforeSetup = _shell.ActiveProjectId;
                Chat.RememberDraftBeforeSetup();
            }
            if (_shell.ActiveProjectId.HasValue && setup.ProjectId.HasValue)
                _shell.ActiveProjectId = setup.ProjectId;
            Chat.ApplyStartSetup(setup.Source);
        }
        else if (Chat.HasDraftBeforeSetup)
        {
            // A draft that simply matches a setup has nothing to put back.
            if (_shell.ActiveProjectId.HasValue)
                _shell.ActiveProjectId = _projectBeforeSetup;
            Chat.RestoreDraftBeforeSetup();
        }

        RefreshActiveSetup();
        Chat.ErrorText = null;
    }

    // ── Which setups the row shows ──

    /// <summary>
    /// Shows on a phone's row the setups that fit its width (<paramref name="widths"/>, as the view measured each capsule
    /// with its margins), in order, and the lit one always; the rest gather into the stack.
    /// </summary>
    internal void FitRow(IReadOnlyList<double> widths, double available, double draftWidth, double newStarterWidth, double stackWidth)
    {
        if (widths.Count != Setups.Count)
            return;

        var lit = -1;
        for (var index = 0; index < Setups.Count; index++)
        {
            if (ReferenceEquals(Setups[index], ActiveSetup))
                lit = index;
        }

        ApplyRowFit(LaunchpadRow.Fit(
            widths,
            Setups.Select(static setup => setup.IsKept).ToArray(),
            available,
            HasUnsavedDraft ? draftWidth : 0,
            IsSupported ? newStarterWidth : 0,
            stackWidth,
            dividerWidth: 0,
            lit));
    }

    public void ApplyRowFit(IReadOnlyList<bool> shown)
    {
        if (shown.Count != Setups.Count)
            return;

        var overflow = new List<LaunchpadSetupItem>();
        bool keptShown = false, isDivided = false;
        for (var index = 0; index < Setups.Count; index++)
        {
            var setup = Setups[index];
            setup.IsInRow = shown[index];
            setup.HasDividerBefore = shown[index] && !setup.IsKept && keptShown && !isDivided;
            isDivided |= setup.HasDividerBefore;
            keptShown |= shown[index] && setup.IsKept;
            if (!shown[index])
                overflow.Add(setup);
        }

        if (!overflow.SequenceEqual(Overflow))
            Overflow = overflow;
        var preview = overflow.Take(3).Select(static setup => setup.Badge).ToArray();
        if (!preview.SequenceEqual(OverflowPreview))
            OverflowPreview = preview;
        IsOverflowActive = ActiveSetup is { IsInRow: false };
        if (overflow.Count == 0)
            IsDialOpen = false;
    }

    public void OpenShelf() => ShelfItems = [.. Overflow, LaunchpadNewStarterTile.Instance];

    /// <summary>The stack on a phone: its speed dial rises with the setups the row has no room for, or folds back.</summary>
    [RelayCommand]
    private void ToggleDial() => IsDialOpen = !IsDialOpen && HasOverflow;

    [RelayCommand]
    private void CloseDial() => IsDialOpen = false;

    // ── A setup's card ──

    /// <summary>A setup's card: held or its ⋯ on a phone, a right-click or its ⋯ in a desktop's window.</summary>
    internal void OpenEditor(LaunchpadSetupItem setup)
    {
        IsDialOpen = false;
        if (!IsSupported || !Setups.Contains(setup))
            return;

        Editor.Show(setup);
        EditorRequested?.Invoke(setup);
    }

    /// <summary>
    /// The card for a setup that isn't kept yet, filled from the draft (its place and checkout, and its model unless that
    /// is the PC's default), with no name yet. Nothing is kept until Add, and the draft stays as it is.
    /// </summary>
    [RelayCommand]
    private void OpenNewStarter()
    {
        IsDialOpen = false;
        if (IsSupported)
            Editor.ShowNew();
    }

    internal void Close()
    {
        IsDialOpen = false;
        Editor.Close();
    }

    IEnumerable ILaunchpad.Categories => Categories;
    object? ILaunchpad.SelectedCategory
    {
        get => SelectedCategory;
        // The launchpad always shows one tab.
        set => SelectedCategory = value as LaunchpadCategoryItem ?? SelectedCategory;
    }
    IEnumerable ILaunchpad.Suggestions => Suggestions;
    IEnumerable ILaunchpad.NeedsYouItems => NeedsYouItems;
    IReadOnlyList<ILaunchpadSetup> ILaunchpadSetups.Setups => Setups;
    ILaunchpadSetup? ILaunchpadSetups.ActiveSetup => ActiveSetup;
    ILaunchpadSetup? ILaunchpadSetups.DraftPlace => DraftPlace;
    ICommand ILaunchpadSetups.KeepDraftCommand => KeepDraftCommand;
    IEnumerable ILaunchpadSetups.OverflowPreview => OverflowPreview;
    IEnumerable ILaunchpadSetups.ShelfItems => ShelfItems;
    ICommand ILaunchpadSetups.OpenNewStarterCommand => OpenNewStarterCommand;
    ILaunchpadEditor ILaunchpadSetups.Editor => Editor;
}

/// <summary>A tab of the launchpad: For you, or a kind of task.</summary>
public sealed record LaunchpadCategoryItem(string Id, string Title) : ILaunchpadCategory;

/// <summary>
/// A conversation starter. Picking it puts its prompt in the composer with its first blank selected; nothing is sent.
/// </summary>
public sealed class LaunchpadStarterItem : ILaunchpadStarter
{
    internal LaunchpadStarterItem(string? id, string iconKey, string label, string prompt, string? reason, bool isFromBrief,
        Action<LaunchpadStarterItem> use, string? glyph = null)
    {
        Id = id;
        IconKey = iconKey;
        Label = label;
        Prompt = prompt;
        Reason = reason ?? "";
        IsFromBrief = isFromBrief;
        Glyph = glyph;
        Parts = LaunchpadTemplate.Parse(label);
        Blanks = LaunchpadTemplate.Blanks(prompt);
        UseCommand = new RelayCommand(() => use(this));
    }

    /// <summary>Its catalog id, which the PC learns the user's habits by; null for a plan from a brief.</summary>
    public string? Id { get; }

    /// <summary>Its line icon (<see cref="RemoteProtocol.LaunchpadIcons"/>).</summary>
    public string IconKey { get; }
    public Geometry Icon => LaunchpadIcons.Of(IconKey);

    /// <summary>The emoji an older PC sends instead of an icon.</summary>
    public string? Glyph { get; }
    public bool HasGlyph => !string.IsNullOrWhiteSpace(Glyph);

    public string Label { get; }
    public string Prompt { get; }
    public string Reason { get; }
    public bool HasReason => Reason.Length > 0;
    public bool IsFromBrief { get; }
    public IReadOnlyList<LaunchpadTemplatePart> Parts { get; }

    /// <summary>The prompt's blanks, brackets included, which the composer selects in turn.</summary>
    public IReadOnlyList<string> Blanks { get; }

    /// <summary>The label with its blanks spoken as they read ("Plan a trip to where?").</summary>
    public string AccessibleName => string.Join(" ", Parts.Select(static part => part.Text));
    public ICommand UseCommand { get; }

    internal bool LooksLike(LaunchpadStarterItem other) =>
        (Id, IconKey, Glyph, Label, Prompt, Reason, IsFromBrief)
        == (other.Id, other.IconKey, other.Glyph, other.Label, other.Prompt, other.Reason, other.IsFromBrief);
}

/// <summary>A chat waiting on the user, on the launchpad or in the list's notifications.</summary>
public sealed class LaunchpadChatItem : ObservableObject, ILaunchpadChat, IInboxChat
{
    private readonly RemoteLaunchpadChat _chat;

    internal LaunchpadChatItem(RemoteLaunchpadChat chat, Action<LaunchpadChatItem> open)
    {
        _chat = chat;
        OpenCommand = new RelayCommand(() => open(this));
    }

    public Guid ChatId => _chat.ChatId;
    public string Title => _chat.Title;
    internal RemoteChat? Summary => _chat.Summary;
    public bool IsWaiting => _chat.IsWaiting;
    public bool IsReply => !_chat.IsWaiting;
    public string StateLabel => _chat.StateLabel;
    public string Meta => _chat.Meta;
    public bool HasMeta => _chat.Meta.Length > 0;
    public string TimeLabel => _chat.At is { } moment ? UIText.Ago(moment) : _chat.TimeLabel;
    public ICommand OpenCommand { get; }

    /// <summary>Its list shows again, maybe minutes after the PC last said anything.</summary>
    internal void RefreshTime() => OnPropertyChanged(nameof(TimeLabel));

    public bool StartsUnreadSection { get; init; }
    bool IInboxChat.NeedsInput => IsWaiting;
    // A new chat's waiting chats come without their project, which the PC names in what they say.
    string? IInboxChat.AskHint => IsReply && Summary is not null ? null : HasMeta ? Meta : StateLabel;
    public bool HasProject => Summary?.ProjectId is not null;
    public string? ProjectName => Summary?.ProjectName;
    public string? ProjectColor => Summary?.ProjectId is { } project ? ChatMark.HueFor(project).ToString() : null;
    public string AccessibleName => $"{Title} · {StateLabel}";
    public string AccessibleDetails => HasMeta ? $"{StateLabel}\n{Meta}" : StateLabel;
}

/// <summary>
/// A setup on the new chat: one the user kept (under its name, maybe with an icon and a chosen model), or a place Lumi
/// learned they start in, Just chat among them; from a PC before the launchpad, one of its usual setups.
/// </summary>
public sealed partial class LaunchpadSetupItem : ObservableObject, ILaunchpadSetup
{
    /// <summary>What shows while there is none, so what binds to one always has something.</summary>
    internal static LaunchpadSetupItem None { get; } = new(new RemoteChatSetup());

    internal LaunchpadSetupItem(RemoteChatSetup setup, LaunchpadViewModel? owner = null)
    {
        Source = setup;
        PlaceBadge = setup.ProjectId is { } project ? LaunchpadBadge.OfProject(project, setup.Glyph)
            : setup.AgentId is not null ? LaunchpadBadge.OfAgent(setup.AgentGlyph)
            : LaunchpadBadge.JustChat;
        Badge = string.IsNullOrWhiteSpace(setup.Icon) ? PlaceBadge : LaunchpadBadge.OfIcon(setup.Icon);
        SelectCommand = new RelayCommand(() => owner?.Select(this), () => owner?.CanSelect == true);
        EditCommand = new RelayCommand(() => owner?.OpenEditor(this));
    }

    internal RemoteChatSetup Source { get; }
    public string Id => Source.Id;
    public Guid? ProjectId => Source.ProjectId;
    public Guid? AgentId => Source.AgentId;

    /// <summary>The model it starts with: for one on the default model, the default model now.</summary>
    public string? Model => Source.Model;

    /// <summary>Its name: the one the user gave it, else its place's.</summary>
    public string Title => Source.Title;

    /// <summary>Its place's name ("Lumi", "Just chat"), which a name of its own replaces.</summary>
    public string PlaceTitle => string.IsNullOrWhiteSpace(Source.PlaceTitle) ? Source.Title : Source.PlaceTitle;

    /// <summary>Everything it starts with: "Lumi · Worktree · Default model".</summary>
    public string Meta => Source.Description;

    public LaunchpadBadge Badge { get; }

    /// <summary>Its place's badge, whatever icon it wears.</summary>
    public LaunchpadBadge PlaceBadge { get; }

    /// <summary>It starts with the user's default model, whatever that is when it's used, so it is named back without one.</summary>
    public bool IsDefaultModel => Source.IsDefaultModel;

    /// <summary>The user kept it, rather than Lumi learning it from where they start.</summary>
    public bool IsKept => Source.IsKept;

    /// <summary>Lumi can stop suggesting it: a learned place other than Just chat.</summary>
    public bool CanHide => Source.CanHide;
    public bool IsWorktree => Source.UseWorktree;
    public bool CanUseWorktree => Source.CanUseWorktree;
    public bool TellsWorktree => Source.TellsWorktree;
    public string TellText => Source.Detail ?? "";
    public bool HasTellText => TellText.Length > 0;

    /// <summary>How often the user starts there, or for a kept one that its model was retired.</summary>
    public string Note => Source.Note ?? "";

    /// <summary>Its name as a screen reader says it, with what tells it from another of its name.</summary>
    public string AccessibleName => string.Join(" · ",
        new[] { Title, TellsWorktree ? Strings.Get("Git_Worktree") : "", TellText }.Where(static part => part.Length > 0));

    internal bool IsJustChat => ProjectId is null && AgentId is null;

    /// <summary>It is the draft's setup, lit on the row.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolTip))]
    private bool _isActive;

    /// <summary>Clicking it while it is lit puts back the draft it replaced.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolTip))]
    private bool _canUndo;

    /// <summary>It has room on the row; the others gather into its stack.</summary>
    [ObservableProperty] private bool _isInRow = true;

    [ObservableProperty] private bool _hasDividerBefore;

    /// <summary>On a phone the lit one carries the ⋯ that opens its sheet, once the PC has one to show.</summary>
    [ObservableProperty] private bool _showsMore;

    public string ToolTip => IsActive
        ? Strings.Get(CanUndo ? "Launchpad_SetupActiveTooltip" : "Launchpad_SetupAppliedTooltip")
        : Meta;

    public RelayCommand SelectCommand { get; }
    public ICommand EditCommand { get; }
    ICommand ILaunchpadSetup.SelectCommand => SelectCommand;

    /// <summary>
    /// How closely it fits the draft, as the desktop's planner decides: -1 when it starts elsewhere, or its chosen model or
    /// effort isn't the draft's; otherwise how much it pins down (a chosen model counts more than a chosen effort), so the
    /// most specific setup is lit. One on the default model fits whatever model the draft has.
    /// </summary>
    internal int MatchScore(Guid? projectId, Guid? agentId, bool useWorktree, string? model, string? quality)
    {
        var hasModel = !IsDefaultModel && !string.IsNullOrEmpty(Source.Model);
        var hasEffort = !IsDefaultModel && !string.IsNullOrEmpty(Source.Quality);
        if (ProjectId != projectId
            || AgentId != agentId
            || (ProjectId is not null && IsWorktree) != useWorktree
            || (hasModel && !string.Equals(Source.Model, model, StringComparison.Ordinal))
            || (hasEffort && !string.Equals(Source.Quality, quality, StringComparison.Ordinal)))
        {
            return -1;
        }

        return (hasModel ? 2 : 0) + (hasEffort ? 1 : 0);
    }

    /// <summary>Whether the PC would show this setup the same way, so a refreshed row can keep this one.</summary>
    internal bool LooksLike(RemoteChatSetup other) =>
        (Source.Id, Source.Title, Source.PlaceTitle, Source.Description, Source.Glyph, Source.Icon, Source.ProjectId,
            Source.ProjectName, Source.AgentId, Source.AgentName, Source.AgentGlyph, Source.UseWorktree)
        == (other.Id, other.Title, other.PlaceTitle, other.Description, other.Glyph, other.Icon, other.ProjectId,
            other.ProjectName, other.AgentId, other.AgentName, other.AgentGlyph, other.UseWorktree)
        && (Source.Model, Source.Quality, Source.Effort, Source.IsDefaultModel, Source.TellsWorktree, Source.Detail,
            Source.IsKept, Source.CanHide, Source.Note, Source.CanUseWorktree)
        == (other.Model, other.Quality, other.Effort, other.IsDefaultModel, other.TellsWorktree, other.Detail,
            other.IsKept, other.CanHide, other.Note, other.CanUseWorktree);
}
