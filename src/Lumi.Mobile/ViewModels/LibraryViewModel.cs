using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>The library tabs, in the order they appear in the segmented picker.</summary>
public enum LibrarySection
{
    Projects,
    Skills,
    Lumis,
    Memories,
    McpServers,
    Jobs,
    Sources
}

/// <summary>
/// Which of the desktop's places the Library page is serving. Customize gathers agents, skills,
/// connectors and projects; Jobs and Memories (a Settings page) show one section each. All keeps
/// every section, the shape the page had before it was split into places.
/// </summary>
public enum LibraryScope
{
    All,
    Customize,
    Jobs,
    Memories
}

/// <summary>One section chip in the current scope, with its live item count.</summary>
public sealed partial class LibrarySectionOption : ObservableObject
{
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private int _count;

    public required LibrarySection Section { get; init; }

    public required string Name { get; init; }
}

/// <summary>
/// One editable library row. A single view model covers every resource because the desktop's
/// <c>LumiFeatureManager</c> already exposes a uniform CRUD shape — the phone just fills the fields
/// the selected resource uses.
/// </summary>
public sealed partial class LibraryEntryViewModel : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionsLabel))]
    private string _name = "";
    [ObservableProperty] private string? _description;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TileGlyph))]
    private string _glyph = "•";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBadge), nameof(ShowBadge))]
    private string? _badge;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit), nameof(HasActions))]
    private bool _isBuiltIn;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EnabledStateText))]
    private bool _isEnabled = true;

    /// <summary>Open in the editor beside the list, so its row reads as the selected one.</summary>
    [ObservableProperty] private bool _isOpen;

    /// <summary>The row's second line: what it does, or when a job runs and how it last went.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSubtitle))]
    private string? _subtitle;

    /// <summary>What the item is, under its name on its own page ("Agent · Built in").</summary>
    [ObservableProperty] private string? _kind;

    /// <summary>The label for the item's full content on its page ("Instructions", "Command").</summary>
    [ObservableProperty] private string _bodyLabel = Strings.Get("Details");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFacts))]
    private IReadOnlyList<LibraryFact> _facts = [];

    /// <summary>A job's own chat on the PC, which its page can open.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOpenChat))]
    private Guid? _chatId;

    /// <summary>Set on the first row of each group, such as Yours, Built in, On or Paused.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGroupLabel))]
    private string? _groupLabel;

    /// <summary>The row opens its group, so a card rounds its top and draws no divider above it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRowDivider))]
    private bool _isGroupStart;

    /// <summary>The row closes its group, so a card rounds its bottom.</summary>
    [ObservableProperty] private bool _isGroupEnd;

    /// <summary>The switch is waiting for the PC to confirm a change.</summary>
    [ObservableProperty] private bool _isSwitchBusy;

    public bool HasSubtitle => !string.IsNullOrWhiteSpace(Subtitle);

    public bool HasGroupLabel => !string.IsNullOrEmpty(GroupLabel);

    public bool HasFacts => Facts.Count > 0;

    public bool CanOpenChat => ChatId is { } id && id != Guid.Empty;

    /// <summary>Connectors and jobs are switched on and off right on their row.</summary>
    public bool HasSwitch => Section is LibrarySection.McpServers or LibrarySection.Jobs;

    public bool ShowRowDivider => HasSwitch && !IsGroupStart;

    public bool ShowBadge => HasBadge && !HasSwitch;

    public string SwitchLabel => HasSwitch
        ? Strings.Get("SwitchState", Name, Strings.Get(IsEnabled ? "SwitchOn" : "SwitchOff"))
        : "";

    /// <summary>Agents and skills wear their own emoji; the other sections their icon.</summary>
    public string? TileGlyph => Section is LibrarySection.Skills or LibrarySection.Lumis ? Glyph : null;

    public bool IsJob => Section == LibrarySection.Jobs;

    /// <summary>Why an item that opens read-only can't be edited here.</summary>
    public string? ReadOnlyNote => CanEdit ? null
        : IsBuiltIn ? Strings.Get("LibraryBuiltInNote")
        : Section switch
        {
            LibrarySection.McpServers => Strings.Get("LibraryConnectorNote"),
            LibrarySection.Jobs => Strings.Get("LibraryJobNote"),
            LibrarySection.Sources => Strings.Get("SourceNote"),
            _ => null
        };

    /// <summary>Puts the switch back where the PC says it is, after a change the PC refused.</summary>
    internal void RefreshEnabled() => OnPropertyChanged(nameof(IsEnabled));

    partial void OnIsEnabledChanged(bool value) => OnPropertyChanged(nameof(SwitchLabel));

    partial void OnNameChanged(string value) => OnPropertyChanged(nameof(SwitchLabel));

    private LibrarySection _entrySection;
    public required LibrarySection Section
    {
        get => _entrySection;
        init => _entrySection = value;
    }

    private string _entryIdentifier = "";
    public required string Identifier
    {
        get => _entryIdentifier;
        init => _entryIdentifier = value;
    }

    public bool CanEdit =>
        !IsBuiltIn
        && Section is LibrarySection.Projects
            or LibrarySection.Skills
            or LibrarySection.Lumis
            or LibrarySection.Memories;

    public bool HasBadge => !string.IsNullOrWhiteSpace(Badge);

    public bool HasActions => CanEdit || Section is LibrarySection.McpServers or LibrarySection.Jobs;

    public string ActionsLabel => Strings.Get("ActionsForNamed", Name);

    public bool HasEnabledState => Section is LibrarySection.McpServers or LibrarySection.Jobs;

    public string EnabledStateText => Strings.Get(IsEnabled ? "Enabled" : "Disabled");

    internal void UpdateFrom(LibraryEntryViewModel source)
    {
        var previousSection = _entrySection;
        _entrySection = source.Section;
        _entryIdentifier = source.Identifier;
        Name = source.Name;
        Description = source.Description;
        Glyph = source.Glyph;
        Badge = source.Badge;
        IsBuiltIn = source.IsBuiltIn;
        if (!IsSwitchBusy || previousSection != source.Section)
        {
            IsSwitchBusy = false;
            IsEnabled = source.IsEnabled;
        }
        Subtitle = source.Subtitle;
        Kind = source.Kind;
        BodyLabel = source.BodyLabel;
        Facts = source.Facts;
        ChatId = source.ChatId;

        if (previousSection != source.Section)
        {
            OnPropertyChanged(nameof(Section));
            OnPropertyChanged(nameof(HasSwitch));
            OnPropertyChanged(nameof(ShowRowDivider));
            OnPropertyChanged(nameof(ShowBadge));
            OnPropertyChanged(nameof(SwitchLabel));
            OnPropertyChanged(nameof(TileGlyph));
            OnPropertyChanged(nameof(IsJob));
            OnPropertyChanged(nameof(CanEdit));
            OnPropertyChanged(nameof(HasActions));
            OnPropertyChanged(nameof(HasEnabledState));
            OnPropertyChanged(nameof(ReadOnlyNote));
        }
    }
}

/// <summary>One labelled fact on an item's page, such as a job's schedule.</summary>
public sealed record LibraryFact(string Label, string Value, bool IsFirst);

/// <summary>
/// Projects / Skills / Lumis / Memories / MCP servers / Jobs, backed entirely by
/// <c>configure_feature</c> so the phone reuses the desktop's real CRUD path.
/// </summary>
public sealed partial class LibraryViewModel : ObservableObject
{
    private readonly IRemoteCommandSink _sink;
    private RemoteLibrary _library = new();
    private long _editorGeneration;
    private long _actionGeneration;
    private LibrarySection _section = LibrarySection.Projects;
    private LibrarySection? _pendingSection;
    private (string Name, string Description, string Body, string Glyph, string Workspace) _originalDraft =
        ("", "", "", "", "");

    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private LibraryEntryViewModel? _selectedEntry;

    partial void OnSelectedEntryChanged(LibraryEntryViewModel? oldValue, LibraryEntryViewModel? newValue)
    {
        if (oldValue is not null)
            oldValue.IsOpen = false;
        if (newValue is not null)
            newValue.IsOpen = true;
    }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenSurface), nameof(PageTitle), nameof(ShowCreateButton),
        nameof(CanEditFields), nameof(HasUnsavedChanges), nameof(IsDetailOpen))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(BeginCreateCommand))]
    private bool _isEditing;

    // ── Read-only pages: built-in agents and skills, connectors and jobs ──────────────────────

    private long _viewGeneration;

    /// <summary>An item open on its own read-only page. Every row opens something.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsViewing), nameof(IsDetailOpen), nameof(HasOpenSurface))]
    private LibraryEntryViewModel? _viewedEntry;

    partial void OnViewedEntryChanged(LibraryEntryViewModel? oldValue, LibraryEntryViewModel? newValue)
    {
        if (oldValue is not null && !ReferenceEquals(oldValue, SelectedEntry))
            oldValue.IsOpen = false;
        if (newValue is not null)
            newValue.IsOpen = true;
    }

    /// <summary>The item's full content, loaded from the PC when its page opens.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasViewBody))]
    private string? _viewBody;

    [ObservableProperty] private bool _isViewLoading;
    [ObservableProperty] private string? _viewStatus;

    public bool IsViewing => ViewedEntry is not null;

    public bool HasViewBody => !string.IsNullOrWhiteSpace(ViewBody);

    /// <summary>Something is open in the detail pane: the editor or a read-only page.</summary>
    public bool IsDetailOpen => IsEditing || IsViewing;

    /// <summary>Raised when an item's page asks to open its chat, such as a job's.</summary>
    public event Action<Guid, string>? ChatRequested;
    [ObservableProperty] private string? _statusMessage;

    // Editor fields — reused across resources, only the relevant ones are shown.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnsavedChanges), nameof(DiscardDescription))]
    private string _editName = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnsavedChanges))]
    private string _editDescription = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnsavedChanges))]
    private string _editBody = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnsavedChanges))]
    private string _editGlyph = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnsavedChanges))]
    private string _editWorkingDirectory = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EditorTitle), nameof(PageTitle))]
    private bool _isCreating;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditFields), nameof(HasUnsavedChanges))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(RetryEditorCommand))]
    private bool _isEditorLoading;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditFields))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(RetryEditorCommand))]
    private bool _hasEditorLoadFailed;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenSurface))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private bool _isDiscardConfirmationOpen;

    public LibraryViewModel(IRemoteCommandSink sink)
    {
        _sink = sink;
        SaveCommand.PropertyChanged += OnOperationStateChanged;
        ToggleEnabledCommand.PropertyChanged += OnOperationStateChanged;
        ConfirmDeleteActionEntryCommand.PropertyChanged += OnOperationStateChanged;
        RebuildScopeSections();
    }

    // ── Scope: the place this page is serving ────────────────────────────────────────────────

    private LibraryScope _scope = LibraryScope.All;
    private LibraryScope? _pendingScope;
    private readonly Dictionary<LibraryScope, LibrarySection> _lastSectionByScope = [];

    public LibraryScope Scope => _scope;

    public bool IsJobsPlace => _scope == LibraryScope.Jobs;

    /// <summary>Raised after the scope changes, including one applied once unsaved edits are discarded.</summary>
    public event Action? ScopeChanged;

    /// <summary>The sections of the current scope, in the desktop's Customize order.</summary>
    public ObservableCollection<LibrarySectionOption> ScopeSections { get; } = [];

    public bool ShowSectionChips => SectionsFor(_scope).Count > 1;

    public string ScopeTitle => _scope switch
    {
        LibraryScope.Customize => Strings.Get("Customize"),
        LibraryScope.Jobs => Strings.Get("Jobs"),
        LibraryScope.Memories => Strings.Get("Memories"),
        _ => Strings.Get("Library")
    };

    /// <summary>The line under Jobs' title, as on the desktop's Jobs page: how many run and how many wait.</summary>
    public string? ScopeSummary => _scope == LibraryScope.Jobs && _library.Jobs.Count > 0
        ? Strings.Get("JobsSummary", _library.Jobs.Count(job => job.IsEnabled), _library.Jobs.Count(job => !job.IsEnabled))
        : null;

    /// <summary>
    /// Moves the page to another place. Unsaved edits are never dropped silently: the discard
    /// confirmation opens instead and the scope follows only if the user discards.
    /// </summary>
    public bool RequestScope(LibraryScope scope)
    {
        if (scope == _scope)
            return true;

        if (HasUnsavedChanges)
        {
            _pendingScope = scope;
            IsDiscardConfirmationOpen = true;
            return false;
        }

        if (IsActionBusy)
            return false;

        ApplyScope(scope);
        return true;
    }

    private IReadOnlyList<LibrarySection> SectionsFor(LibraryScope scope) => scope switch
    {
        // Only a PC whose browser can run sources sends any.
        LibraryScope.Customize when _library.Sources.Count > 0 =>
            [LibrarySection.Lumis, LibrarySection.Skills, LibrarySection.McpServers, LibrarySection.Sources, LibrarySection.Projects],
        LibraryScope.Customize =>
            [LibrarySection.Lumis, LibrarySection.Skills, LibrarySection.McpServers, LibrarySection.Projects],
        LibraryScope.Jobs => [LibrarySection.Jobs],
        LibraryScope.Memories => [LibrarySection.Memories],
        _ =>
        [
            LibrarySection.Projects, LibrarySection.Skills, LibrarySection.Lumis,
            LibrarySection.Memories, LibrarySection.McpServers, LibrarySection.Jobs
        ]
    };

    private bool _suppressSearchRebuild;

    private void ApplyScope(LibraryScope scope)
    {
        _lastSectionByScope[_scope] = Section;
        _scope = scope;
        _pendingScope = null;
        _wantedJob = null;
        EndEdit();
        CloseView();
        IsRowActionsOpen = false;
        ClearSearchWithoutRebuild();
        RebuildScopeSections();

        var sections = SectionsFor(scope);
        var target = _lastSectionByScope.TryGetValue(scope, out var remembered) && sections.Contains(remembered)
            ? remembered
            : sections[0];
        if (Section != target)
            Section = target;
        else
            OnSectionChanged();

        OnPropertyChanged(nameof(Scope));
        OnPropertyChanged(nameof(IsJobsPlace));
        OnPropertyChanged(nameof(Entries));
        OnPropertyChanged(nameof(ScopeTitle));
        OnPropertyChanged(nameof(PageTitle));
        OnPropertyChanged(nameof(ShowSectionChips));
        OnPropertyChanged(nameof(ShowBackButton));
        OnPropertyChanged(nameof(ShowPlaces));
        OnPropertyChanged(nameof(ScopeSectionIndex));
        ScopeChanged?.Invoke();
    }

    private void RebuildScopeSections()
    {
        var sections = SectionsFor(_scope);
        // Single-section places hide the picker, so keep a multi-section scope's rows ready in place.
        if (sections.Count <= 1 && ScopeSections.Count > 1)
        {
            foreach (var option in ScopeSections)
            {
                option.IsSelected = false;
                option.Count = CountOf(option.Section);
            }
            return;
        }

        while (ScopeSections.Count > sections.Count)
            ScopeSections.RemoveAt(ScopeSections.Count - 1);

        for (var i = 0; i < sections.Count; i++)
        {
            var section = sections[i];
            var name = SectionNames[(int)section];
            var count = CountOf(section);
            var selected = section == _section;
            if (i < ScopeSections.Count && ScopeSections[i].Section == section)
            {
                var existing = ScopeSections[i];
                existing.IsSelected = selected;
                existing.Count = count;
            }
            else
            {
                var option = new LibrarySectionOption
                {
                    Section = section,
                    Name = name,
                    IsSelected = selected,
                    Count = count
                };
                if (i < ScopeSections.Count)
                    ScopeSections[i] = option;
                else
                    ScopeSections.Add(option);
            }
        }
    }

    private int CountOf(LibrarySection section) => section switch
    {
        LibrarySection.Projects => _library.Projects.Count,
        LibrarySection.Skills => _library.Skills.Count,
        LibrarySection.Lumis => _library.Lumis.Count,
        LibrarySection.Memories => _library.Memories.Count,
        LibrarySection.McpServers => _library.McpServers.Count,
        LibrarySection.Jobs => _library.Jobs.Count,
        LibrarySection.Sources => _library.Sources.Count,
        _ => 0
    };

    public LibrarySection Section
    {
        get => _section;
        set
        {
            if (_section == value || !Enum.IsDefined(value) || IsActionBusy)
                return;

            if (HasUnsavedChanges)
            {
                _pendingSection = value;
                IsDiscardConfirmationOpen = true;
                OnPropertyChanged(nameof(SectionIndex));
                OnPropertyChanged(nameof(ScopeSectionIndex));
                return;
            }

            EndEdit();
            CloseView();
            IsRowActionsOpen = false;
            SetProperty(ref _section, value);
            OnSectionChanged();
        }
    }

    public string EditorTitle => Strings.Get(IsCreating ? "LibraryNewItem" : "LibraryEditItem", SingularName(Section));
    public string PageTitle => IsEditing ? EditorTitle : ScopeTitle;
    public bool ShowCreateButton => CanCreate && !IsEditing;
    public bool IsSaving => SaveCommand.IsRunning;
    public string SaveButtonText => Strings.Get(IsSaving ? "Saving" : "Save");
    public bool CanEditFields => IsEditing && !IsEditorLoading && !HasEditorLoadFailed && !IsSaving;
    public bool HasUnsavedChanges => IsEditing && !IsEditorLoading && CurrentDraft != _originalDraft;

    public string DiscardDescription =>
        Strings.Get("LibraryDiscardDescription", string.IsNullOrWhiteSpace(EditName) ? EditorTitle : EditName);

    private (string, string, string, string, string) CurrentDraft =>
        (EditName, EditDescription, EditBody, EditGlyph, EditWorkingDirectory);

    private bool CanBeginCreate => CanCreate && !IsEditing && !IsRowActionsOpen;
    private bool CanSave => CanEditFields && !IsDiscardConfirmationOpen && CanCreate &&
                            (IsCreating || SelectedEntry?.CanEdit == true);
    private bool CanRetryEditor => IsEditing && HasEditorLoadFailed && !IsEditorLoading;

    private void OnOperationStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(IAsyncRelayCommand.IsRunning))
            return;

        OnPropertyChanged(nameof(IsSaving));
        OnPropertyChanged(nameof(SaveButtonText));
        OnPropertyChanged(nameof(CanEditFields));
        OnPropertyChanged(nameof(IsActionBusy));
        SaveCommand.NotifyCanExecuteChanged();
        ConfirmDeleteActionEntryCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Raised when no library-local surface remains and the host should navigate back.</summary>
    public event Action? CloseRequested;

    [RelayCommand]
    private void Close()
    {
        if (!DismissTopmostSurface())
            CloseRequested?.Invoke();
    }

    // ── Row actions and their explicit destructive confirmation ──────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenSurface))]
    private bool _isRowActionsOpen;

    [ObservableProperty] private LibraryEntryViewModel? _actionEntry;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionSheetTitle))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmDeleteActionEntryCommand))]
    private bool _isConfirmingDelete;

    public string ActionEntryName => ActionEntry?.Name ?? "";
    public string ActionSheetTitle => IsConfirmingDelete ? Strings.Get("LibraryDeleteQuestion") : ActionEntryName;
    public bool CanEditActionEntry => ActionEntry?.CanEdit == true;
    public bool CanDeleteActionEntry => ActionEntry?.CanEdit == true;
    public bool IsActionBusy => ToggleEnabledCommand.IsRunning || ConfirmDeleteActionEntryCommand.IsRunning;
    public string ToggleActionText =>
        Strings.Get(ActionEntry?.IsEnabled == true ? "LibraryDisableItem" : "LibraryEnableItem", SingularName(ActionEntry?.Section ?? Section));
    public string DeleteConfirmationDescription =>
        Strings.Get("LibraryDeleteDescription", ActionEntryName);

    /// <summary>Only MCP servers and jobs have an enabled state worth toggling.</summary>
    public bool CanToggleActionEntry =>
        ActionEntry?.Section is LibrarySection.McpServers or LibrarySection.Jobs;

    partial void OnActionEntryChanged(LibraryEntryViewModel? oldValue, LibraryEntryViewModel? newValue)
    {
        if (oldValue is not null)
            oldValue.PropertyChanged -= OnActionEntryPropertyChanged;
        if (newValue is not null)
            newValue.PropertyChanged += OnActionEntryPropertyChanged;

        _actionGeneration++;
        NotifyActionEntry();
    }

    private void OnActionEntryPropertyChanged(object? sender, PropertyChangedEventArgs e) => NotifyActionEntry();

    private void NotifyActionEntry()
    {
        OnPropertyChanged(nameof(ActionEntryName));
        OnPropertyChanged(nameof(ActionSheetTitle));
        OnPropertyChanged(nameof(CanEditActionEntry));
        OnPropertyChanged(nameof(CanDeleteActionEntry));
        OnPropertyChanged(nameof(CanToggleActionEntry));
        OnPropertyChanged(nameof(ToggleActionText));
        OnPropertyChanged(nameof(DeleteConfirmationDescription));
        ConfirmDeleteActionEntryCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsRowActionsOpenChanged(bool value)
    {
        if (!value)
        {
            IsConfirmingDelete = false;
            ActionEntry = null;
        }
        BeginCreateCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void OpenRowActions(LibraryEntryViewModel? entry)
    {
        if (entry is null || !entry.HasActions || IsEditing || IsActionBusy)
            return;

        ActionEntry = entry;
        IsConfirmingDelete = false;
        StatusMessage = null;
        IsRowActionsOpen = true;
    }

    [RelayCommand]
    private async Task EditActionEntryAsync()
    {
        if (ActionEntry is not { CanEdit: true } entry || IsActionBusy)
            return;

        IsRowActionsOpen = false;
        await BeginEditCommand.ExecuteAsync(entry);
    }

    [RelayCommand]
    private async Task ToggleActionEntryAsync()
    {
        if (!IsConfirmingDelete && ActionEntry is { } entry)
            await ToggleEnabledCommand.ExecuteAsync(entry);
    }

    [RelayCommand]
    private async Task DeleteActionEntryAsync()
    {
        if (ActionEntry is { } entry)
            await DeleteCommand.ExecuteAsync(entry);
    }

    [RelayCommand]
    private void CancelDeleteConfirmation()
    {
        if (!IsActionBusy)
            IsConfirmingDelete = false;
    }

    [RelayCommand]
    private void CloseRowActions()
    {
        if (!IsActionBusy)
            IsRowActionsOpen = false;
    }

    /// <summary>Whether Back should dismiss library-local UI before leaving the page.</summary>
    public bool HasOpenSurface => IsDiscardConfirmationOpen || IsRowActionsOpen || IsEditing || IsViewing;

    internal bool DismissTopmostSurface()
    {
        if (IsDiscardConfirmationOpen)
        {
            KeepEditing();
            return true;
        }

        if (IsRowActionsOpen)
        {
            if (IsConfirmingDelete)
                CancelDeleteConfirmation();
            else
                CloseRowActions();
            return true;
        }

        if (IsEditing)
        {
            CancelEdit();
            return true;
        }

        if (IsViewing)
        {
            CloseView();
            return true;
        }

        return false;
    }

    /// <summary>Jobs' rows. They are its own, so that going to Customize and back rebuilds neither place's list.</summary>
    [ObservableProperty] private ObservableCollection<LibraryEntryViewModel> _jobRows = [];

    /// <summary>The rows of every other place, reused in place from one section to the next.</summary>
    [ObservableProperty] private ObservableCollection<LibraryEntryViewModel> _rows = [];

    /// <summary>The rows of the place being shown.</summary>
    public ObservableCollection<LibraryEntryViewModel> Entries => IsJobsPlace ? JobRows : Rows;

    public ObservableCollection<string> SectionNames { get; } =
        [Strings.Get("Projects"), Strings.Get("Skills"), Strings.Get("Agents"),
         Strings.Get("Memories"), Strings.Get("Connectors"), Strings.Get("Jobs"), Strings.Get("Sources")];

    public int SectionIndex
    {
        get => (int)Section;
        set
        {
            if (value >= 0 && value < SectionNames.Count && (int)Section != value)
                Section = (LibrarySection)value;
        }
    }

    /// <summary>The selected section's position among the current scope's sections.</summary>
    public int ScopeSectionIndex
    {
        get
        {
            for (var i = 0; i < ScopeSections.Count; i++)
            {
                if (ScopeSections[i].Section == Section)
                    return i;
            }

            return -1;
        }
        set
        {
            if (value >= 0 && value < ScopeSections.Count && ScopeSections[value].Section != Section)
                Section = ScopeSections[value].Section;
        }
    }

    /// <summary>The All scope and Memories step back; Jobs and Customize are places, reached from the places.</summary>
    public bool ShowBackButton => _scope is LibraryScope.All or LibraryScope.Memories;

    /// <summary>Memories is a Settings page and keeps its back step; the other places show the places.</summary>
    public bool ShowPlaces => _scope is not (LibraryScope.All or LibraryScope.Memories);

    public bool IsEmpty => Entries.Count == 0;
    public bool HasSearchQuery => !string.IsNullOrWhiteSpace(SearchText);
    public bool IsNoResults => IsEmpty && HasSearchQuery;
    public string EmptyTitle => Strings.Get(IsNoResults ? "LibraryNoResults" : "LibraryEmptyYet", PluralName);
    public string EmptyDescription => IsNoResults
        ? Strings.Get("LibrarySearchHelp", PluralName)
        : Section switch
        {
            LibrarySection.McpServers => Strings.Get("LibraryAddConnectors"),
            LibrarySection.Jobs => Strings.Get("LibraryAddJobs"),
            _ => Strings.Get(Section == LibrarySection.Lumis ? "LibraryAddAgent" : "LibraryAddItem", SingularName(Section))
        };

    /// <summary>The selected section's own name, shown over its list.</summary>
    public string SectionTitle => SectionNames[(int)Section];

    /// <summary>The filter field's prompt, in sentence case like the desktop's ("Search agents").</summary>
    public string SearchPlaceholder => Strings.Get("LibrarySearch", PluralName);

    /// <summary>A short line for the detail pane while nothing is open in it.</summary>
    public string DetailPlaceholder => Section switch
    {
        LibrarySection.McpServers => Strings.Get("LibraryChooseConnector"),
        LibrarySection.Jobs => Strings.Get("LibraryChooseJob"),
        _ => Strings.Get(Section == LibrarySection.Lumis ? "LibraryChooseAgent" : "LibraryChooseItem", SingularName(Section))
    };

    private string PluralName => SectionNames[SectionIndex].ToLowerInvariant();

    private static string SingularName(LibrarySection section) => section switch
    {
        LibrarySection.Projects => Strings.Get("ProjectSingular"),
        LibrarySection.Skills => Strings.Get("SkillSingular"),
        LibrarySection.Lumis => Strings.Get("AgentSingular"),
        LibrarySection.Memories => Strings.Get("MemorySingular"),
        LibrarySection.McpServers => Strings.Get("ConnectorSingular"),
        LibrarySection.Jobs => Strings.Get("JobSingular"),
        _ => Strings.Get("ItemSingular")
    };

    /// <summary>Only resources with a meaningful phone editor allow creating from mobile.</summary>
    public bool CanCreate => Section is LibrarySection.Projects or LibrarySection.Skills
        or LibrarySection.Lumis or LibrarySection.Memories;

    public string BodyLabel => Section switch
    {
        LibrarySection.Projects => Strings.Get("Instructions"),
        LibrarySection.Skills => Strings.Get("SkillContent"),
        LibrarySection.Lumis => Strings.Get("SystemPrompt"),
        LibrarySection.Memories => Strings.Get("Content"),
        _ => Strings.Get("Details")
    };

    public bool ShowGlyphEditor => Section is LibrarySection.Skills or LibrarySection.Lumis;

    public bool ShowDescriptionEditor => Section is LibrarySection.Skills or LibrarySection.Lumis;

    public bool ShowProjectWorkingDirectory => Section == LibrarySection.Projects;

    public void Apply(RemoteLibrary library)
    {
        _library = library;
        RebuildScopeSections();
        if (Section == LibrarySection.Sources && library.Sources.Count == 0)
            Section = LibrarySection.Lumis;
        OnPropertyChanged(nameof(ScopeSectionIndex));
        MemoryCount = library.CatalogMemoryCount ?? library.Memories.Count;
        Rebuild();
        OpenWantedJob();
    }

    /// <summary>How many memories Lumi keeps, shown with the profile in Settings.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(MemoryCountLabel))]
    private int _memoryCount;

    public string MemoryCountLabel => MemoryCount == 1 ? Strings.Get("MemoryCountOne") : Strings.Get("MemoryCountMany", MemoryCount);

    internal void ResetHostState()
    {
        EndEdit();
        CloseView();
        _actionGeneration++;
        IsRowActionsOpen = false;
        ActionEntry = null;
        ClearSearchWithoutRebuild();
        StatusMessage = null;
        JobRows.Clear();
        Rows.Clear();
        Apply(new RemoteLibrary());
    }

    private void ClearSearchWithoutRebuild()
    {
        _suppressSearchRebuild = true;
        try
        {
            SearchText = "";
        }
        finally
        {
            _suppressSearchRebuild = false;
        }
    }

    private void OnSectionChanged()
    {
        StatusMessage = null;
        foreach (var option in ScopeSections)
            option.IsSelected = option.Section == _section;
        OnPropertyChanged(nameof(SectionIndex));
        OnPropertyChanged(nameof(ScopeSectionIndex));
        OnPropertyChanged(nameof(SectionTitle));
        OnPropertyChanged(nameof(SearchPlaceholder));
        OnPropertyChanged(nameof(DetailPlaceholder));
        OnPropertyChanged(nameof(CanCreate));
        OnPropertyChanged(nameof(ShowCreateButton));
        OnPropertyChanged(nameof(EditorTitle));
        OnPropertyChanged(nameof(PageTitle));
        OnPropertyChanged(nameof(BodyLabel));
        OnPropertyChanged(nameof(ShowGlyphEditor));
        OnPropertyChanged(nameof(ShowDescriptionEditor));
        OnPropertyChanged(nameof(ShowProjectWorkingDirectory));
        BeginCreateCommand.NotifyCanExecuteChanged();
        Rebuild();
    }

    partial void OnSearchTextChanged(string value)
    {
        _wantedJob = null;
        if (!_suppressSearchRebuild)
            Rebuild();
    }

    [RelayCommand]
    private void ClearSearch() => SearchText = "";

    private void Rebuild()
    {
        var query = SearchText.Trim();
        var entries = Project().ToList();
        if (!IsActionBusy && ActionEntry is { } action
            && entries.FirstOrDefault(entry => entry.Section == action.Section
                && entry.Identifier == action.Identifier) is { } latest)
        {
            action.IsEnabled = latest.IsEnabled;
        }
        if (ViewedEntry is { } viewed)
        {
            var current = entries.FirstOrDefault(entry => entry.Section == viewed.Section
                && entry.Identifier == viewed.Identifier);
            if (current is null)
                CloseView();
            else
                viewed.UpdateFrom(current);
        }
        var projected = entries.Where(Matches).ToList();

        var previous = Entries.ToDictionary(entry => (entry.Section, entry.Identifier));
        for (var i = 0; i < projected.Count; i++)
        {
            var incoming = projected[i];
            if (!previous.TryGetValue((incoming.Section, incoming.Identifier), out var existing))
                continue;
            if (!IsActionBusy || !ReferenceEquals(existing, ActionEntry))
                existing.UpdateFrom(incoming);
            projected[i] = existing;
        }

        for (var i = 0; i < projected.Count; i++)
        {
            var entry = projected[i];
            var group = GroupOf(entry);
            var starts = i == 0 || group != GroupOf(projected[i - 1]);
            entry.GroupLabel = starts ? group : null;
            entry.IsGroupStart = starts;
            entry.IsGroupEnd = i == projected.Count - 1 || group != GroupOf(projected[i + 1]);
        }

        // Reuse live row instances in place when switching sections: replacing an item in
        // ObservableCollection detaches and re-styles its entire visual subtree, whereas updating
        // the row's bindable properties keeps every realized container attached.
        if (!Entries.SequenceEqual(projected))
        {
            var countDelta = Math.Abs(Entries.Count - projected.Count);
            if (projected.Count == 0)
            {
                Entries.Clear();
            }
            else if ((Entries.Count == 0 && projected.Count > 64) || countDelta > 128)
            {
                var rows = new ObservableCollection<LibraryEntryViewModel>(projected);
                if (IsJobsPlace)
                    JobRows = rows;
                else
                    Rows = rows;
                OnPropertyChanged(nameof(Entries));
            }
            else
            {
                var targetSet = projected.ToHashSet(ReferenceEqualityComparer.Instance);
                var sharedCount = Math.Min(Entries.Count, projected.Count);
                for (var i = 0; i < sharedCount; i++)
                {
                    var current = Entries[i];
                    var desired = projected[i];
                    if (ReferenceEquals(current, desired))
                        continue;

                    if (!current.IsSwitchBusy
                        && !targetSet.Contains(current)
                        && !ReferenceEquals(current, SelectedEntry)
                        && !ReferenceEquals(current, ViewedEntry)
                        && !ReferenceEquals(current, ActionEntry))
                    {
                        current.UpdateFrom(desired);
                        current.GroupLabel = desired.GroupLabel;
                        current.IsGroupStart = desired.IsGroupStart;
                        current.IsGroupEnd = desired.IsGroupEnd;
                        current.IsOpen = false;
                    }
                    else
                    {
                        Entries[i] = desired;
                    }
                }

                while (Entries.Count > projected.Count)
                    Entries.RemoveAt(Entries.Count - 1);
                for (var i = Entries.Count; i < projected.Count; i++)
                    Entries.Add(projected[i]);
            }
        }

        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasSearchQuery));
        OnPropertyChanged(nameof(IsNoResults));
        OnPropertyChanged(nameof(EmptyTitle));
        OnPropertyChanged(nameof(EmptyDescription));
        OnPropertyChanged(nameof(ScopeSummary));
        return;

        static string? GroupOf(LibraryEntryViewModel entry) => entry.Section switch
        {
            LibrarySection.Lumis or LibrarySection.Skills => Strings.Get(entry.IsBuiltIn ? "BuiltIn" : "Yours"),
            LibrarySection.Jobs => Strings.Get(entry.IsEnabled ? "On" : "Paused"),
            LibrarySection.McpServers => Strings.Get(entry.IsEnabled ? "On" : "Off"),
            _ => null
        };

        bool Matches(LibraryEntryViewModel entry) =>
            query.Length == 0 ||
            entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            (entry.Description?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private IEnumerable<LibraryEntryViewModel> Project() => Section switch
    {
        LibrarySection.Projects => _library.Projects.Select(p => new LibraryEntryViewModel
        {
            Section = LibrarySection.Projects,
            Identifier = p.Id.ToString(),
            Name = p.Name,
            Description = p.Instructions,
            Subtitle = p.Instructions,
            Glyph = "◆",
            Kind = Strings.Get("Project"),
            BodyLabel = Strings.Get("Instructions"),
            Badge = p.ChatCount > 0 ? Strings.Get(p.ChatCount == 1 ? "ChatCountOne" : "ChatCountMany", p.ChatCount) : null
        }),

        // Yours first, then Lumi's own, each in the PC's order.
        LibrarySection.Skills => _library.Skills.OrderBy(s => s.IsBuiltIn).Select(s => new LibraryEntryViewModel
        {
            Section = LibrarySection.Skills,
            Identifier = s.Id.ToString(),
            Name = s.Name,
            Description = s.Description,
            Subtitle = s.Description,
            Glyph = s.IconGlyph,
            IsBuiltIn = s.IsBuiltIn,
            Kind = Strings.Get(s.IsBuiltIn ? "SkillBuiltIn" : "Skill"),
            BodyLabel = Strings.Get("SkillContent")
        }),

        LibrarySection.Lumis => _library.Lumis.OrderBy(l => l.IsBuiltIn).Select(l => new LibraryEntryViewModel
        {
            Section = LibrarySection.Lumis,
            Identifier = l.Id.ToString(),
            Name = l.Name,
            Description = l.Description,
            Subtitle = l.Description,
            Glyph = l.IconGlyph,
            IsBuiltIn = l.IsBuiltIn,
            Kind = Strings.Get(l.IsBuiltIn ? "AgentBuiltIn" : "Agent"),
            BodyLabel = Strings.Get("Instructions"),
            Badge = l.SkillCount > 0 ? Strings.Get(l.SkillCount == 1 ? "SkillCountOne" : "SkillCountMany", l.SkillCount) : null,
            Facts = FactList(
                (Strings.Get("Skills"), l.SkillCount > 0 ? l.SkillCount.ToString(System.Globalization.CultureInfo.CurrentCulture) : null),
                (Strings.Get("Tools"), l.ToolCount > 0 ? l.ToolCount.ToString(System.Globalization.CultureInfo.CurrentCulture) : null))
        }),

        LibrarySection.Memories => _library.Memories.Select(m => new LibraryEntryViewModel
        {
            Section = LibrarySection.Memories,
            Identifier = m.Id.ToString(),
            Name = m.Key,
            Description = m.Content,
            Subtitle = m.Content,
            Glyph = "◇",
            Kind = Strings.Get("Memory"),
            BodyLabel = Strings.Get("Content"),
            Badge = m.Category
        }),

        LibrarySection.McpServers => _library.McpServers.OrderBy(s => !s.IsEnabled).Select(s => new LibraryEntryViewModel
        {
            Section = LibrarySection.McpServers,
            Identifier = s.Id.ToString(),
            Name = s.Name,
            Description = s.Description,
            Subtitle = s.Description ?? Strings.Get(IsLocalServer(s) ? "RunsOnPc" : "OnlineService"),
            Glyph = "⬡",
            IsEnabled = s.IsEnabled,
            Kind = Strings.Get(IsLocalServer(s) ? "ConnectorOnPc" : "ConnectorOnline"),
            BodyLabel = Strings.Get(IsLocalServer(s) ? "Command" : "Address"),
            Badge = s.ToolCount > 0 ? Strings.Get("ToolCount", s.ToolCount) : null,
            Facts = FactList((Strings.Get("Tools"), s.ToolCount > 0 ? s.ToolCount.ToString(System.Globalization.CultureInfo.CurrentCulture) : null))
        }),

        LibrarySection.Sources => _library.Sources.Select(s =>
        {
            var state = s.NeedsSignIn || s.Accounts == 0 ? Strings.Get("SourceFinish")
                : s.Accounts is { } accounts ? Strings.Get("SourceConnected", accounts) : null;
            return new LibraryEntryViewModel
            {
                Section = LibrarySection.Sources,
                Identifier = s.Id,
                Name = s.Name,
                Description = s.Host,
                Subtitle = JoinParts(state, s.Host),
                Kind = Strings.Get("Sources"),
                Facts = FactList((Strings.Get("Connection"), state))
            };
        }),

        LibrarySection.Jobs => _library.Jobs.OrderBy(j => !j.IsEnabled).Select(j => new LibraryEntryViewModel
        {
            Section = LibrarySection.Jobs,
            Identifier = j.Id.ToString(),
            Name = j.Name,
            Description = j.Description,
            Subtitle = JoinParts(j.ScheduleSummary ?? j.Description, j.LastRunStatus),
            Glyph = "◷",
            IsEnabled = j.IsEnabled,
            Kind = Strings.Get("JobTrigger", TriggerLabel(j.TriggerType)),
            BodyLabel = Strings.Get("Prompt"),
            Badge = j.LastRunStatus,
            ChatId = j.ChatId == Guid.Empty ? null : j.ChatId,
            Facts = FactList(
                (Strings.Get("Runs"), j.ScheduleSummary),
                (Strings.Get("LastRun"), j.LastRunStatus),
                (Strings.Get("Watches"), j.WatchedSources ?? j.SourceChatTitle))
        }),

        _ => []
    };

    private static bool IsLocalServer(RemoteMcpServer server) =>
        string.Equals(server.ServerType, "local", StringComparison.OrdinalIgnoreCase);

    private static string TriggerLabel(string? trigger) => trigger?.ToLowerInvariant() switch
    {
        "time" => Strings.Get("Scheduled"),
        "script" => Strings.Get("WakeScript"),
        "source" => Strings.Get("Sources"),
        "chat_event" or "chatevent" or "chat-event" => Strings.Get("FollowsChat"),
        _ => Strings.Get("Automation")
    };

    private static string? JoinParts(params string?[] parts)
    {
        var present = parts.Where(part => !string.IsNullOrWhiteSpace(part)).ToArray();
        return present.Length == 0 ? null : string.Join(" · ", present);
    }

    private static IReadOnlyList<LibraryFact> FactList(params (string Label, string? Value)[] facts)
    {
        var present = facts.Where(fact => !string.IsNullOrWhiteSpace(fact.Value)).ToArray();
        return present.Select((fact, index) => new LibraryFact(fact.Label, fact.Value!, index == 0)).ToArray();
    }

    private static string ResourceName(LibrarySection section) => section switch
    {
        LibrarySection.Projects => RemoteProtocol.Resources.Projects,
        LibrarySection.Skills => RemoteProtocol.Resources.Skills,
        LibrarySection.Lumis => RemoteProtocol.Resources.Lumis,
        LibrarySection.Memories => RemoteProtocol.Resources.Memories,
        LibrarySection.McpServers => RemoteProtocol.Resources.Mcps,
        LibrarySection.Jobs => RemoteProtocol.Resources.Jobs,
        _ => RemoteProtocol.Resources.Projects
    };

    [RelayCommand(CanExecute = nameof(CanBeginCreate))]
    private void BeginCreate()
    {
        if (!CanBeginCreate)
            return;

        _editorGeneration++;
        CloseView();
        IsCreating = true;
        IsEditing = true;
        IsEditorLoading = false;
        HasEditorLoadFailed = false;
        SelectedEntry = null;
        EditName = "";
        EditDescription = "";
        EditBody = "";
        EditGlyph = Section == LibrarySection.Lumis ? "✦" : "⚡";
        EditWorkingDirectory = "";
        StatusMessage = null;
        RememberDraft();
    }

    [RelayCommand]
    private async Task BeginEditAsync(LibraryEntryViewModel? entry)
    {
        if (entry is null || !entry.CanEdit || IsEditorLoading || HasUnsavedChanges || IsActionBusy || IsRowActionsOpen
            || IsDiscardConfirmationOpen)
            return;

        Section = entry.Section;
        IsRowActionsOpen = false;
        await LoadEditorAsync(entry);
    }

    /// <summary>A tap on any row: editable items open in the editor, the rest on their own page.</summary>
    [RelayCommand]
    private async Task OpenEntryAsync(LibraryEntryViewModel? entry)
    {
        if (entry is null)
            return;

        _wantedJob = null;
        if (entry.CanEdit)
            await BeginEditAsync(entry);
        else
            await ViewEntryAsync(entry);
    }

    private static readonly TimeSpan JobsArriveWithin = TimeSpan.FromSeconds(15);
    private (string? Id, string Name, Guid ChatId, long Until)? _wantedJob;

    /// <summary>
    /// Opens a Workspace job by id. Only a wake needs to match by name, preferring the job in its own chat.
    /// The page may only now ask for its jobs, so look again as they arrive. A deleted job leaves the list open.
    /// </summary>
    internal void OpenJob(string name, Guid chatId, Guid? jobId = null)
    {
        // Edits not saved yet keep the page.
        if (Scope != LibraryScope.Jobs)
            return;

        SearchText = "";
        _wantedJob = (jobId?.ToString(), name, chatId, Environment.TickCount64 + (long)JobsArriveWithin.TotalMilliseconds);
        OpenWantedJob();
    }

    private void OpenWantedJob()
    {
        if (_wantedJob is not var (id, name, chatId, until))
            return;

        if (Environment.TickCount64 > until)
        {
            _wantedJob = null;
            return;
        }

        var jobs = Entries.Where(entry => entry.IsJob);
        var job = id is not null
            ? jobs.FirstOrDefault(entry => entry.Identifier == id)
            : jobs.Where(entry => entry.Name == name).OrderByDescending(entry => entry.ChatId == chatId).FirstOrDefault();
        if (job is not null)
            OpenEntryCommand.Execute(job);
    }

    private async Task ViewEntryAsync(LibraryEntryViewModel entry)
    {
        if (IsEditorLoading || HasUnsavedChanges || IsActionBusy || IsRowActionsOpen || IsDiscardConfirmationOpen)
            return;

        if (IsEditing)
            EndEdit();

        var generation = ++_viewGeneration;
        ViewedEntry = entry;
        ViewBody = null;
        ViewStatus = null;
        IsViewLoading = true;
        try
        {
            if (entry.Section == LibrarySection.Sources || _sink is not IRemoteLibraryDetailSink detailSink)
                return;

            var detail = await detailSink.GetLibraryItemAsync(ResourceName(entry.Section), entry.Identifier);
            if (generation != _viewGeneration || !ReferenceEquals(ViewedEntry, entry))
                return;

            if (detail is null)
            {
                ViewStatus = Strings.Get("LibraryFullDetailsFailed");
                return;
            }

            ViewBody = detail.Body;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or JsonException)
        {
            if (generation == _viewGeneration)
                ViewStatus = Strings.Get("LibraryFullDetailsFailedReason", ex.Message);
        }
        finally
        {
            if (generation == _viewGeneration)
                IsViewLoading = false;
        }
    }

    [RelayCommand]
    private void CloseView()
    {
        _viewGeneration++;
        ViewedEntry = null;
        ViewBody = null;
        ViewStatus = null;
        IsViewLoading = false;
    }

    /// <summary>Opens the chat a job runs in.</summary>
    [RelayCommand]
    private void OpenViewedChat()
    {
        if (ViewedEntry is { CanOpenChat: true, ChatId: { } chatId } entry)
            ChatRequested?.Invoke(chatId, entry.Name);
    }

    /// <summary>
    /// The switch on a connector's or job's row. It turns the item on or off on the PC without
    /// opening anything; a refused change puts the switch back.
    /// </summary>
    [RelayCommand]
    private async Task ToggleEntryAsync(LibraryEntryViewModel? entry)
    {
        if (entry is not { HasSwitch: true } || entry.IsSwitchBusy)
            return;

        var enabled = !entry.IsEnabled;
        entry.IsSwitchBusy = true;
        StatusMessage = null;
        try
        {
            var result = await _sink.SendCommandAsync(
                new RemoteCommand(RemoteProtocol.Actions.ConfigureFeature)
                    .With("resource", ResourceName(entry.Section))
                    .With("featureAction", "update")
                    .With("identifier", entry.Identifier)
                    .With("isEnabled", enabled.ToString()));
            if (!result.Ok)
            {
                StatusMessage = result.Error ?? result.Message ?? Strings.Get("LibraryChangeFailed");
                entry.RefreshEnabled();
                return;
            }

            entry.IsEnabled = enabled;
            var done = Strings.Get("DonePeriod");
            var message = await RefreshAfterSuccessAsync(done);
            if (message != done)
                StatusMessage = message;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or JsonException)
        {
            StatusMessage = Strings.Get("LibraryChangeFailedReason", ex.Message);
            entry.RefreshEnabled();
        }
        finally
        {
            entry.IsSwitchBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRetryEditor))]
    private async Task RetryEditorAsync()
    {
        if (CanRetryEditor && SelectedEntry is { } entry)
            await LoadEditorAsync(entry);
    }

    private async Task LoadEditorAsync(LibraryEntryViewModel entry)
    {
        CloseView();
        var generation = ++_editorGeneration;
        IsCreating = false;
        IsEditing = true;
        IsEditorLoading = true;
        HasEditorLoadFailed = false;
        SelectedEntry = entry;
        EditName = entry.Name;
        EditDescription = "";
        EditBody = "";
        EditGlyph = "";
        EditWorkingDirectory = "";
        RememberDraft();
        StatusMessage = Strings.Get("LibraryLoadingFullDetails");

        try
        {
            if (_sink is not IRemoteLibraryDetailSink detailSink)
            {
                HasEditorLoadFailed = true;
                StatusMessage = Strings.Get("LibraryCannotEdit");
                return;
            }

            var detail = await detailSink.GetLibraryItemAsync(
                ResourceName(entry.Section),
                entry.Identifier);
            if (generation != _editorGeneration
                || SelectedEntry?.Identifier != entry.Identifier
                || SelectedEntry.Section != entry.Section)
            {
                return;
            }

            if (detail is null)
            {
                HasEditorLoadFailed = true;
                StatusMessage = Strings.Get("LibraryFullItemFailed");
                return;
            }

            EditName = detail.Name;
            EditDescription = detail.Description ?? "";
            EditBody = detail.Body ?? "";
            EditGlyph = detail.Glyph ?? entry.Glyph;
            EditWorkingDirectory = detail.WorkingDirectory ?? "";
            RememberDraft();
            StatusMessage = null;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or JsonException)
        {
            if (generation == _editorGeneration)
            {
                HasEditorLoadFailed = true;
                StatusMessage = Strings.Get("LibraryLoadItemFailedReason", ex.Message);
            }
        }
        finally
        {
            if (generation == _editorGeneration)
                IsEditorLoading = false;
        }
    }

    [RelayCommand]
    private void CancelEdit()
    {
        if (HasUnsavedChanges)
        {
            _pendingSection = null;
            IsDiscardConfirmationOpen = true;
            return;
        }

        EndEdit();
    }

    [RelayCommand]
    private void KeepEditing() => IsDiscardConfirmationOpen = false;

    partial void OnIsDiscardConfirmationOpenChanged(bool value)
    {
        if (!value)
        {
            _pendingSection = null;
            _pendingScope = null;
        }
    }

    [RelayCommand]
    private void DiscardChanges()
    {
        if (!IsDiscardConfirmationOpen || IsSaving)
            return;

        var section = _pendingSection;
        var scope = _pendingScope;
        EndEdit();
        StatusMessage = null;
        if (scope is { } requestedScope)
            ApplyScope(requestedScope);
        else if (section is { } requestedSection)
            Section = requestedSection;
    }

    private void RememberDraft()
    {
        _originalDraft = CurrentDraft;
        OnPropertyChanged(nameof(HasUnsavedChanges));
    }

    private void EndEdit()
    {
        _editorGeneration++;
        IsDiscardConfirmationOpen = false;
        _pendingSection = null;
        IsEditing = false;
        IsCreating = false;
        IsEditorLoading = false;
        HasEditorLoadFailed = false;
        SelectedEntry = null;
        StatusMessage = null;
        EditName = "";
        EditDescription = "";
        EditBody = "";
        EditGlyph = "";
        EditWorkingDirectory = "";
        RememberDraft();
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        if (!CanSave)
            return;

        if (EditName.Trim().Length == 0)
        {
            StatusMessage = Strings.Get("LibraryNameRequired");
            return;
        }

        var generation = _editorGeneration;
        var section = Section;
        var isCreating = IsCreating;
        var selectedIdentifier = SelectedEntry?.Identifier;
        var command = new RemoteCommand(RemoteProtocol.Actions.ConfigureFeature)
            .With("resource", ResourceName(section))
            .With("featureAction", isCreating ? "create" : "update");

        if (!isCreating && selectedIdentifier is { Length: > 0 })
            command.With("identifier", selectedIdentifier);

        switch (section)
        {
            case LibrarySection.Projects:
                command.With("name", EditName)
                    .With("instructions", EditBody)
                    .With("workingDirectory", EditWorkingDirectory);
                break;
            case LibrarySection.Skills:
                command.With("name", EditName)
                    .With("description", EditDescription)
                    .With("content", EditBody)
                    .With("iconGlyph", EditGlyph);
                break;
            case LibrarySection.Lumis:
                command.With("name", EditName)
                    .With("description", EditDescription)
                    .With("systemPrompt", EditBody)
                    .With("iconGlyph", EditGlyph);
                break;
            case LibrarySection.Memories:
                command.With("key", EditName).With("content", EditBody);
                break;
        }

        StatusMessage = null;
        try
        {
            var result = await _sink.SendCommandAsync(command);
            if (!IsCurrentEditor())
                return;

            if (!result.Ok)
            {
                StatusMessage = result.Error ?? result.Message ?? Strings.Get("LibrarySaveFailed");
                return;
            }

            var message = await RefreshAfterSuccessAsync(result.Message ?? Strings.Get("LibrarySavedOnPcMessage"));
            if (!IsCurrentEditor())
                return;

            EndEdit();
            StatusMessage = message;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or JsonException)
        {
            if (IsCurrentEditor())
                StatusMessage = Strings.Get("LibrarySaveFailedReason", ex.Message);
        }

        bool IsCurrentEditor() => generation == _editorGeneration
            && Section == section
            && IsCreating == isCreating
            && (isCreating || SelectedEntry?.Identifier == selectedIdentifier);
    }

    [RelayCommand]
    private Task DeleteAsync(LibraryEntryViewModel? entry)
    {
        if (entry is not { CanEdit: true } || IsEditing || IsActionBusy)
            return Task.CompletedTask;

        if (!ReferenceEquals(ActionEntry, entry))
            OpenRowActions(entry);

        IsConfirmingDelete = true;
        StatusMessage = null;
        return Task.CompletedTask;
    }

    private bool CanConfirmDelete => IsRowActionsOpen && IsConfirmingDelete && CanDeleteActionEntry && !IsActionBusy;

    [RelayCommand(CanExecute = nameof(CanConfirmDelete))]
    private async Task ConfirmDeleteActionEntryAsync()
    {
        if (!CanConfirmDelete || ActionEntry is not { } entry)
            return;

        var generation = _actionGeneration;
        StatusMessage = null;
        try
        {
            var result = await _sink.SendCommandAsync(
                new RemoteCommand(RemoteProtocol.Actions.ConfigureFeature)
                    .With("resource", ResourceName(entry.Section))
                    .With("featureAction", "delete")
                    .With("identifier", entry.Identifier));
            if (generation != _actionGeneration)
                return;

            if (!result.Ok)
            {
                StatusMessage = result.Error ?? result.Message ?? Strings.Get("LibraryDeleteFailed");
                return;
            }

            var message = await RefreshAfterSuccessAsync(Strings.Get("LibraryDeleted"));
            if (generation != _actionGeneration)
                return;

            IsRowActionsOpen = false;
            StatusMessage = message;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or JsonException)
        {
            if (generation == _actionGeneration)
                StatusMessage = Strings.Get("LibraryDeleteFailedReason", ex.Message);
        }
    }

    [RelayCommand]
    private async Task ToggleEnabledAsync(LibraryEntryViewModel? entry)
    {
        if (entry is null || entry.Section is not (LibrarySection.McpServers or LibrarySection.Jobs)
            || IsEditing || IsActionBusy || IsConfirmingDelete)
            return;

        if (!ReferenceEquals(ActionEntry, entry))
            OpenRowActions(entry);

        var generation = _actionGeneration;
        var enabled = !entry.IsEnabled;
        StatusMessage = null;
        try
        {
            var result = await _sink.SendCommandAsync(
                new RemoteCommand(RemoteProtocol.Actions.ConfigureFeature)
                    .With("resource", ResourceName(entry.Section))
                    .With("featureAction", "update")
                    .With("identifier", entry.Identifier)
                    .With("isEnabled", enabled.ToString()));
            if (generation != _actionGeneration)
                return;

            if (!result.Ok)
            {
                StatusMessage = result.Error ?? result.Message ?? Strings.Get("LibraryChangeFailed");
                return;
            }

            entry.IsEnabled = enabled;
            var message = await RefreshAfterSuccessAsync(Strings.Get(enabled ? "EnabledOnPc" : "DisabledOnPc"));
            if (generation != _actionGeneration)
                return;

            IsRowActionsOpen = false;
            StatusMessage = message;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or JsonException)
        {
            if (generation == _actionGeneration)
                StatusMessage = Strings.Get("LibraryChangeFailedReason", ex.Message);
        }
    }

    private async Task<string> RefreshAfterSuccessAsync(string message)
    {
        try
        {
            if (_sink is IRemoteCatalogRefreshSink refreshSink)
                await refreshSink.RefreshCatalogsAsync();
            return message;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or JsonException)
        {
            return Strings.Get("LibraryRefreshFailed", message);
        }
    }
}
