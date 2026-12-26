using System.Collections;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Remote.Protocol;
using Lumi.UI;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>
/// A setup's card: beside it in a desktop's window, a sheet on a phone. A learned one says how often the user starts there
/// and that it follows the default model, and is kept, renamed or no longer suggested. A kept one's name, icon, checkout,
/// model and effort change on the PC, whose row then shows it as it is. A new one is that form for a setup not kept yet,
/// its place chosen from a list too, and nothing is kept until Add.
/// </summary>
public sealed partial class LaunchpadStarterEditor : ObservableObject, ILaunchpadEditor
{
    /// <summary>
    /// The new setup as the card has it so far: its place and checkout, its model as a picker row (null: the default
    /// model) and its effort as the picker names it, and its icon (null: its place's badge).
    /// </summary>
    private sealed record NewStarter(Guid? ProjectId, Guid? AgentId, bool UseWorktree, string? Model, string? Quality, string? Icon);

    private readonly LaunchpadViewModel _owner;
    private readonly MobileShellViewModel _shell;
    private NewStarter _new = new(null, null, false, null, null, null);

    /// <summary>
    /// How to find the setup once the PC sends the row back with a change the card asked for: keeping one names it anew.
    /// </summary>
    private Func<LaunchpadSetupItem, bool>? _follow;

    /// <summary>The name the field last showed or sent, so a refresh never overwrites one the user is typing.</summary>
    private string _shownName = "";

    /// <summary>Rename kept the setup: its name takes the keyboard once the card shows it kept.</summary>
    private bool _focusNameWhenKept;

    internal LaunchpadStarterEditor(LaunchpadViewModel owner, MobileShellViewModel shell)
    {
        _owner = owner;
        _shell = shell;
    }

    private MobileChatViewModel Chat => _shell.Chat;

    /// <summary>It has a setup to show.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSheetOpen))]
    private bool _isOpen;

    /// <summary>A phone shows it as a sheet, and closing the sheet lets go of the setup.</summary>
    public bool IsSheetOpen
    {
        get => IsOpen && !_shell.IsDesktopHub;
        set
        {
            if (!value && !_shell.IsDesktopHub)
                Close();
        }
    }

    /// <summary>What the card shows, which stays as the card leaves.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsKept), nameof(IsLearned), nameof(ShowsForm), nameof(SheetName), nameof(Heading), nameof(UsesText),
        nameof(HasUsesText), nameof(CanHide), nameof(FollowsDefaultModel), nameof(Badge), nameof(PlaceBadge), nameof(NamePlaceholder),
        nameof(PlaceAccessibleName), nameof(CanUseWorktree), nameof(RetiredModelNote), nameof(HasRetiredModelNote))]
    private LaunchpadSetupItem _starter = LaunchpadSetupItem.None;

    /// <summary>The card makes a new one: <see cref="Starter"/> is the one Add keeps, as the card has it so far.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLearned), nameof(ShowsForm), nameof(SheetTitle), nameof(SheetName), nameof(CanUseWorktree))]
    private bool _isNew;

    /// <summary>A change is on its way; the card takes no other until the PC sends the row back.</summary>
    [ObservableProperty] private bool _isBusy;

    public bool IsKept => Starter.IsKept;
    public bool IsLearned => !IsNew && !Starter.IsKept;

    /// <summary>The form a kept one and a new one share: name, icon, place, checkout and model.</summary>
    public bool ShowsForm => (IsNew || Starter.IsKept) && !IsChoosingPlace;

    /// <summary>A phone's sheet is headed while it makes a new one. The others are headed by the setup itself.</summary>
    public string? SheetTitle => IsNew ? Strings.Get("Launchpad_NewStarter") : null;

    /// <summary>What a phone's sheet is about, as a screen reader says it.</summary>
    public string SheetName => SheetTitle ?? Starter.Title;

    // ── A learned one ──

    /// <summary>Its place in words: "Lumi, in a worktree".</summary>
    public string Heading => Starter.IsWorktree
        ? Strings.Get("Launchpad_StarterInWorktree", Starter.PlaceTitle)
        : Starter.PlaceTitle;

    /// <summary>"174 of your chats in the last 30 days."</summary>
    public string UsesText => IsLearned ? Starter.Note : "";
    public bool HasUsesText => UsesText.Length > 0;
    public bool CanHide => Starter.CanHide;

    /// <summary>It moves when the user's default model does. An older PC's setups may not.</summary>
    public bool FollowsDefaultModel => Starter.IsDefaultModel;

    [RelayCommand]
    private void Keep() => KeepLearned(focusName: false);

    /// <summary>Keeps a learned one, and gives its name the keyboard.</summary>
    [RelayCommand]
    private void Rename() => KeepLearned(focusName: true);

    private void KeepLearned(bool focusName)
    {
        if (!IsOpen || !IsLearned || IsBusy)
            return;

        var starter = Starter;
        _focusNameWhenKept = focusName;
        Send(Command(RemoteProtocol.Actions.KeepSetup, starter).With("kept", "true"),
            setup => setup.IsKept && setup.ProjectId == starter.ProjectId && setup.AgentId == starter.AgentId
                     && setup.IsWorktree == starter.IsWorktree && setup.IsDefaultModel == starter.IsDefaultModel
                     && (starter.IsDefaultModel || (setup.Model == starter.Model && setup.Source.Effort == starter.Source.Effort)));
    }

    /// <summary>Stops suggesting its place.</summary>
    [RelayCommand]
    private Task HideAsync()
    {
        if (!IsOpen || !CanHide)
            return Task.CompletedTask;

        var command = Command(RemoteProtocol.Actions.HideSetup, Starter);
        LetGo();
        return _shell.SendLaunchpadCommandAsync(command);
    }

    // ── The form ──

    public LaunchpadBadge Badge => Starter.Badge;
    public LaunchpadBadge PlaceBadge => Starter.PlaceBadge;
    public string NamePlaceholder => Starter.PlaceTitle;

    /// <summary>The name being typed: kept on Done and as the card closes, or a new one's on Add.</summary>
    [ObservableProperty] private string _name = "";

    /// <summary>The icons show under the name while the user picks one. A phone's sheet always shows them.</summary>
    [ObservableProperty] private bool _isChoosingIcon;

    [ObservableProperty] private IReadOnlyList<LaunchpadIconChoice> _icons = [];
    [ObservableProperty] private IReadOnlyList<LaunchpadModelChoice> _models = [];

    /// <summary>The efforts of a model of its own (none on the default model, which brings the default's).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasQualities))]
    private IReadOnlyList<LaunchpadQualityChoice> _qualities = [];

    public bool HasQualities => Qualities.Count > 1;

    /// <summary>What those efforts are called: Copilot Fusion's tiers, or reasoning effort.</summary>
    [ObservableProperty] private string _qualityName = "";

    public bool CanUseWorktree => (IsNew || IsKept) && Starter.CanUseWorktree;

    /// <summary>It starts in a worktree, as last asked for.</summary>
    [ObservableProperty] private bool _isWorktree;

    public string RetiredModelNote => IsKept ? Starter.Note : "";
    public bool HasRetiredModelNote => RetiredModelNote.Length > 0;

    [RelayCommand]
    private void ToggleIcons() => IsChoosingIcon = !IsChoosingIcon;

    /// <summary>Gives it an icon, or its place's badge back.</summary>
    internal void PickIcon(LaunchpadIconChoice choice)
    {
        if (choice.IsCurrent)
            return;

        if (IsNew)
            Change(_new with { Icon = choice.Key });
        else if (Retune(command => command.With("toIcon", choice.Key ?? ""), follow: null))
            Icons = Icons.Select(icon => new LaunchpadIconChoice(this, icon.Key, icon.Badge, ReferenceEquals(icon, choice), icon.AccessibleName)).ToArray();
    }

    /// <summary>
    /// Starts it with another model from now on, or with the default model, whatever that is when it's used. A new one
    /// takes the effort a new chat on that model starts at.
    /// </summary>
    internal void PickModel(LaunchpadModelChoice choice)
    {
        if (choice.IsCurrent)
            return;

        var model = choice.ModelId;
        if (IsNew)
        {
            Change(_new with { Model = model, Quality = Chat.DefaultQualityOf(model) });
            return;
        }

        // The card waits for the PC's row to show it (by its id, which the change keeps) on that model.
        var id = Starter.Id;
        if (!Retune(
                command => model is null ? command.With("toDefaultModel", "true") : command.With("toModel", model),
                setup => setup.Id == id
                         && (model is null ? setup.IsDefaultModel : !setup.IsDefaultModel && Chat.IsPickerModel(model, setup.Model))))
        {
            return;
        }

        Models = Models.Select(option => new LaunchpadModelChoice(this, option.ModelId, option.Title, option.Hint, ReferenceEquals(option, choice))).ToArray();
        ShowQualities(model, current: null);
    }

    /// <summary>Works its own model at another effort from now on (a Copilot Fusion tier among them).</summary>
    internal void PickQuality(LaunchpadQualityChoice choice)
    {
        if (choice.IsCurrent || Models.FirstOrDefault(static option => option.IsCurrent)?.ModelId is not { } model)
            return;

        if (IsNew)
        {
            Change(_new with { Model = Chat.ModelAtQuality(model, choice.Title), Quality = choice.Title });
            return;
        }

        var id = Starter.Id;
        if (Retune(
                command => command.With("toModel", model).With("toQuality", choice.Title),
                setup => setup.Id == id && !setup.IsDefaultModel
                         && string.Equals(Chat.TierQualityOf(setup.Model) ?? setup.Source.Quality, choice.Title, StringComparison.Ordinal)))
        {
            Qualities = Qualities.Select(option => new LaunchpadQualityChoice(this, option.Title, ReferenceEquals(option, choice))).ToArray();
        }
    }

    [RelayCommand]
    private void ToggleWorktree()
    {
        if (!CanUseWorktree)
            return;

        var worktree = !IsWorktree;
        IsWorktree = worktree;
        if (IsNew)
        {
            Change(_new with { UseWorktree = worktree });
            return;
        }

        var id = Starter.Id;
        if (!Retune(command => command.With("toWorktree", worktree ? "true" : "false"), setup => setup.Id == id && setup.IsWorktree == worktree))
            IsWorktree = Starter.IsWorktree;
    }

    /// <summary>Keeps the name typed, if it changed: on Done, and as the card closes.</summary>
    [RelayCommand]
    private void CommitName()
    {
        if (!IsOpen || IsBusy || TypedName() is not { } name)
            return;

        _shownName = name;
        Send(Command(RemoteProtocol.Actions.RetuneSetup, Starter).With("toName", name), follow: null);
    }

    /// <summary>The name typed for a kept one, trimmed, when it isn't the one the card last showed or sent.</summary>
    private string? TypedName()
    {
        var name = Name.Trim();
        return Starter.IsKept && !string.Equals(name, _shownName, StringComparison.Ordinal) ? name : null;
    }

    /// <summary>Lets a kept one go; its place comes back as a learned one if the user still starts there.</summary>
    [RelayCommand]
    private Task RemoveAsync()
    {
        if (!IsOpen || !IsKept)
            return Task.CompletedTask;

        var command = Command(RemoteProtocol.Actions.KeepSetup, Starter).With("kept", "false");
        LetGo();
        return _shell.SendLaunchpadCommandAsync(command);
    }

    // ── A new one ──

    internal void ShowNew()
    {
        // A Copilot agent has no id, so the setup starts without it.
        var projectId = LaunchpadViewModel.ParseId(Chat.ProjectValue);
        var model = Chat.IsPreferredModel(Chat.Model) ? null : Chat.Model;
        _new = new NewStarter(
            projectId,
            LaunchpadViewModel.ParseId(Chat.AgentValue),
            projectId is not null && Chat.UseWorktree,
            model,
            model is null ? null : Chat.Quality,
            null);
        Reset(isNew: true);
        Fill(NewSetup(), resetName: true);
        IsOpen = true;
    }

    /// <summary>The new one as a setup shows it, so the card draws it as it draws a kept one; its name is the one typed.</summary>
    private LaunchpadSetupItem NewSetup()
    {
        var setup = _owner.DescribePlace("new", _new.ProjectId, _new.AgentId, _new.UseWorktree);
        setup.Title = "";
        setup.Icon = _new.Icon;
        setup.Model = _new.Model;
        setup.Quality = _new.Quality;
        setup.IsDefaultModel = _new.Model is null;
        return new LaunchpadSetupItem(setup);
    }

    /// <summary>Changes what the new one starts with, in its card; nothing is kept until Add.</summary>
    private void Change(NewStarter changed)
    {
        _new = changed;
        Fill(NewSetup(), resetName: false);
    }

    /// <summary>Keeps the new one as the card has it, after the user's others, under the name typed.</summary>
    [RelayCommand]
    private Task AddAsync()
    {
        if (!IsOpen || !IsNew)
            return Task.CompletedTask;

        var command = new RemoteCommand(RemoteProtocol.Actions.KeepSetup)
            .With("projectId", _new.ProjectId?.ToString())
            .With("agentId", _new.AgentId?.ToString())
            .With("worktree", _new.ProjectId is not null && _new.UseWorktree ? "true" : "false")
            .With("kept", "true")
            .With("name", Name.Trim())
            .With("icon", _new.Icon ?? "");
        if (_new.Model is { } model)
            command = command.With("model", model).With("quality", _new.Quality ?? "").With("ownModel", "true");

        LetGo();
        return _shell.SendLaunchpadCommandAsync(command);
    }

    // ── Where a new one starts ──

    public string PlaceAccessibleName => $"{Strings.Get("Launchpad_StarterStartsIn")}, {NamePlaceholder}";

    /// <summary>The places show in place of the form.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsForm))]
    private bool _isChoosingPlace;

    [ObservableProperty] private string _placeQuery = "";

    /// <summary>Just chat, first among the places while the search allows it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasJustChatPlace), nameof(HasNoPlaceMatch))]
    private LaunchpadPlaceItem? _justChatPlace;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPlaceProjects), nameof(HasNoPlaceMatch))]
    private IReadOnlyList<LaunchpadPlaceItem> _placeProjects = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPlaceAgents), nameof(HasNoPlaceMatch))]
    private IReadOnlyList<LaunchpadPlaceItem> _placeAgents = [];

    public bool HasJustChatPlace => JustChatPlace is not null;
    public bool HasPlaceProjects => PlaceProjects.Count > 0;
    public bool HasPlaceAgents => PlaceAgents.Count > 0;
    public bool HasNoPlaceMatch => !HasJustChatPlace && !HasPlaceProjects && !HasPlaceAgents;

    /// <summary>Opens the places, its own checked, in place of the form.</summary>
    [RelayCommand]
    private void ChoosePlace()
    {
        if (!IsNew)
            return;

        PlaceQuery = "";
        FilterPlaces();
        IsChoosingPlace = true;
    }

    /// <summary>Back to the form, where it starts unchanged.</summary>
    [RelayCommand]
    private void BackToForm() => IsChoosingPlace = false;

    partial void OnPlaceQueryChanged(string value) => FilterPlaces();

    private void FilterPlaces()
    {
        var query = PlaceQuery.Trim();
        var places = _owner.Places();
        foreach (var place in places)
            place.IsCurrent = place.ProjectId == _new.ProjectId && place.AgentId == _new.AgentId;

        var found = places.Where(place => query.Length == 0 || place.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        JustChatPlace = found.FirstOrDefault(static place => place.IsJustChat);
        PlaceProjects = found.Where(static place => place.ProjectId is not null).ToArray();
        PlaceAgents = found.Where(static place => place.AgentId is not null).ToArray();
    }

    /// <summary>Picks the first place the search shows, as Enter in it does.</summary>
    public void SelectFirstPlace()
    {
        if ((JustChatPlace ?? PlaceProjects.FirstOrDefault() ?? PlaceAgents.FirstOrDefault()) is { } place)
            PickPlace(place);
    }

    /// <summary>Starts the new one in another place, with that place's checkout; its own place leaves it as it is.</summary>
    internal void PickPlace(LaunchpadPlaceItem place)
    {
        if (!IsNew)
            return;

        IsChoosingPlace = false;
        if (!place.IsCurrent)
        {
            Change(_new with
            {
                ProjectId = place.ProjectId,
                AgentId = place.AgentId,
                UseWorktree = place.ProjectId is not null && place.Setup.IsWorktree
            });
        }
    }

    // ── Showing and following a setup ──

    /// <summary>The name should take the keyboard, once Rename has kept the setup.</summary>
    public event Action? NameFocusRequested;

    internal void Show(LaunchpadSetupItem setup)
    {
        Reset(isNew: false);
        Fill(setup, resetName: true);
        IsOpen = true;
    }

    private void Reset(bool isNew)
    {
        _follow = null;
        _focusNameWhenKept = false;
        IsBusy = false;
        IsChoosingPlace = false;
        IsChoosingIcon = false;
        IsNew = isNew;
    }

    /// <summary>Fills the card: for a kept or a new one, its name, its icons and its models, the current ones marked.</summary>
    private void Fill(LaunchpadSetupItem setup, bool resetName)
    {
        // The field shows the setup's name, unless the user has typed another since it last did.
        if (resetName || Name.Trim() == _shownName)
            Name = setup.Title;
        _shownName = setup.Title;
        Starter = setup;
        IsWorktree = setup.IsWorktree;
        if (!setup.IsKept && !IsNew)
        {
            Icons = [];
            Models = [];
            Qualities = [];
            return;
        }

        // A list that shows the same keeps its rows, so a click that moved the keyboard out of the name still lands on one.
        var icon = string.IsNullOrWhiteSpace(setup.Source.Icon) ? null : setup.Source.Icon;
        LaunchpadIconChoice[] icons =
        [
            new(this, null, setup.PlaceBadge, icon is null, setup.PlaceTitle),
            .. _owner.StarterIcons.Select(key => new LaunchpadIconChoice(this, key, LaunchpadBadge.OfIcon(key), key == icon, key))
        ];
        if (!icons.Select(static choice => choice.Look).SequenceEqual(Icons.Select(static choice => choice.Look)))
            Icons = icons;

        // The models as the composer's picker lists them: Copilot Fusion once, its tiers being its efforts.
        var model = setup.IsDefaultModel ? null : setup.Model;
        LaunchpadModelChoice[] models =
        [
            new(this, null, Strings.Get("Launchpad_StarterDefaultModel"), _owner.DefaultModelName, model is null),
            .. Chat.PickerModels().Select(row => new LaunchpadModelChoice(this, row, Chat.PickerModelName(row), Chat.PickerModelAgent(row), Chat.IsPickerModel(row, model)))
        ];
        if (!models.Select(static choice => choice.Look).SequenceEqual(Models.Select(static choice => choice.Look)))
            Models = models;
        ShowQualities(model, Chat.TierQualityOf(model) ?? setup.Source.Quality);
    }

    private void ShowQualities(string? model, string? current)
    {
        var levels = Chat.QualityLevelsOf(model);
        QualityName = Chat.EffortNameOf(model);
        LaunchpadQualityChoice[] qualities = levels.Count > 1
            ? [.. levels.Select(level => new LaunchpadQualityChoice(this, level, string.Equals(level, current, StringComparison.Ordinal)))]
            : [];
        if (!qualities.Select(static choice => choice.Look).SequenceEqual(Qualities.Select(static choice => choice.Look)))
            Qualities = qualities;
    }

    /// <summary>
    /// Keeps the open card on its setup once the PC sends the row again: the one a change it asked for made, else the same
    /// one, shown afresh. It closes once its setup is gone. A new one is shown afresh, as its places and the models may
    /// have changed.
    /// </summary>
    internal void Refresh()
    {
        FilterPlaces();
        if (!IsOpen)
            return;

        if (!_owner.IsSupported)
        {
            LetGo();
            return;
        }

        if (IsNew)
        {
            Fill(NewSetup(), resetName: false);
            return;
        }

        LaunchpadSetupItem? next = null;
        if (_follow is { } follow)
        {
            // A name survives a change to what it starts with, so it tells two candidates apart.
            next = _owner.Setups.Where(follow).OrderBy(setup => setup.Title == _shownName ? 0 : 1).FirstOrDefault();
            if (next is not null)
            {
                _follow = null;
                IsBusy = false;
            }
        }

        next ??= _owner.Setups.FirstOrDefault(setup => setup.Id == Starter.Id);
        if (next is null)
        {
            LetGo();
            return;
        }

        if (!ReferenceEquals(next, Starter))
            Fill(next, resetName: false);
        if (_focusNameWhenKept && next.IsKept && !IsBusy)
        {
            _focusNameWhenKept = false;
            NameFocusRequested?.Invoke();
        }
    }

    /// <summary>Closes the card, keeping the name typed in it.</summary>
    public void Close()
    {
        CommitName();
        LetGo();
    }

    private void LetGo()
    {
        if (!IsOpen)
            return;

        IsOpen = false;
        Reset(isNew: false);
    }

    /// <summary>Back out of the places first. False when the card itself should close.</summary>
    internal bool GoBack()
    {
        if (!IsChoosingPlace)
            return false;

        IsChoosingPlace = false;
        return true;
    }

    // ── Asking the PC ──

    /// <summary>
    /// A setup named whole, as the PC holds it: its place and checkout, and its model and effort unless it starts with the
    /// default model, whatever that is when it's used; a kept one by its own id too, which picks it out from another kept
    /// the same way and holds through changes to what it starts with.
    /// </summary>
    private static RemoteCommand Command(string action, LaunchpadSetupItem setup)
    {
        var command = new RemoteCommand(action)
            .With("projectId", setup.ProjectId?.ToString())
            .With("agentId", setup.AgentId?.ToString())
            .With("worktree", setup.IsWorktree ? "true" : "false")
            .With("id", setup.IsKept ? setup.Id : null);
        return setup.IsDefaultModel ? command : command.With("model", setup.Model).With("effort", setup.Source.Effort);
    }

    /// <summary>
    /// Asks the PC to change a kept setup from now on, with the name typed in the card if it changed. The card takes no
    /// other change until the PC sends the row back and the card finds the setup again (<paramref name="follow"/>). False
    /// when it can't ask now.
    /// </summary>
    private bool Retune(Func<RemoteCommand, RemoteCommand> change, Func<LaunchpadSetupItem, bool>? follow)
    {
        if (!IsOpen || !IsKept || IsBusy)
            return false;

        var command = change(Command(RemoteProtocol.Actions.RetuneSetup, Starter));
        if (TypedName() is { } name)
        {
            command = command.With("toName", name);
            _shownName = name;
        }

        Send(command, follow);
        return true;
    }

    private void Send(RemoteCommand command, Func<LaunchpadSetupItem, bool>? follow)
    {
        if (follow is not null)
        {
            _follow = follow;
            IsBusy = true;
        }

        _ = SendAsync();

        async Task SendAsync()
        {
            if (await _shell.SendLaunchpadCommandAsync(command))
                return;

            // The PC refused: the card shows the setup as it still is.
            if (follow is not null && ReferenceEquals(_follow, follow))
            {
                _follow = null;
                _focusNameWhenKept = false;
                IsBusy = false;
            }

            if (IsOpen)
                Fill(IsNew ? NewSetup() : Starter, resetName: false);
        }
    }

    IEnumerable ILaunchpadEditor.Icons => Icons;
    IEnumerable ILaunchpadEditor.Models => Models;
    IEnumerable ILaunchpadEditor.Qualities => Qualities;
    ILaunchpadPlace? ILaunchpadEditor.JustChatPlace => JustChatPlace;
    IEnumerable ILaunchpadEditor.PlaceProjects => PlaceProjects;
    IEnumerable ILaunchpadEditor.PlaceAgents => PlaceAgents;
    ICommand ILaunchpadEditor.HideCommand => HideCommand;
    ICommand ILaunchpadEditor.RenameCommand => RenameCommand;
    ICommand ILaunchpadEditor.KeepCommand => KeepCommand;
    ICommand ILaunchpadEditor.CommitNameCommand => CommitNameCommand;
    ICommand ILaunchpadEditor.ToggleIconsCommand => ToggleIconsCommand;
    ICommand ILaunchpadEditor.ToggleWorktreeCommand => ToggleWorktreeCommand;
    ICommand ILaunchpadEditor.RemoveCommand => RemoveCommand;
    ICommand ILaunchpadEditor.AddCommand => AddCommand;
    ICommand ILaunchpadEditor.ChoosePlaceCommand => ChoosePlaceCommand;
    ICommand ILaunchpadEditor.BackToFormCommand => BackToFormCommand;
}

/// <summary>A model a setup can start with: the default model, or a chosen one.</summary>
public sealed class LaunchpadModelChoice : ILaunchpadChoice
{
    internal LaunchpadModelChoice(LaunchpadStarterEditor owner, string? modelId, string title, string hint, bool isCurrent)
    {
        ModelId = modelId;
        Title = title;
        Hint = hint;
        IsCurrent = isCurrent;
        SelectCommand = new RelayCommand(() => owner.PickModel(this));
    }

    /// <summary>The model, or null for the user's default, whatever that is when the setup is used.</summary>
    public string? ModelId { get; }
    public string Title { get; }
    public string Hint { get; }
    public bool HasHint => Hint.Length > 0;
    public bool IsCurrent { get; }
    public ICommand SelectCommand { get; }
    internal object Look => (ModelId, Title, Hint, IsCurrent);
}

/// <summary>An effort a setup's own model works at, as the model picker names it (a Fusion tier among them).</summary>
public sealed class LaunchpadQualityChoice : ILaunchpadChoice
{
    internal LaunchpadQualityChoice(LaunchpadStarterEditor owner, string title, bool isCurrent)
    {
        Title = title;
        IsCurrent = isCurrent;
        SelectCommand = new RelayCommand(() => owner.PickQuality(this));
    }

    public string Title { get; }
    public string Hint => "";
    public bool HasHint => false;
    public bool IsCurrent { get; }
    public ICommand SelectCommand { get; }
    internal object Look => (Title, IsCurrent);
}

/// <summary>An icon a setup can wear: its place's badge, or a line icon.</summary>
public sealed class LaunchpadIconChoice : ILaunchpadIconChoice
{
    internal LaunchpadIconChoice(LaunchpadStarterEditor owner, string? key, LaunchpadBadge badge, bool isCurrent, string accessibleName)
    {
        Key = key;
        Badge = badge;
        IsCurrent = isCurrent;
        AccessibleName = accessibleName;
        SelectCommand = new RelayCommand(() => owner.PickIcon(this));
    }

    /// <summary>The icon's key (<see cref="RemoteNewChatExperience.StarterIcons"/>), or null for the place's badge.</summary>
    public string? Key { get; }
    public LaunchpadBadge Badge { get; }
    public bool IsCurrent { get; }
    public string AccessibleName { get; }
    public ICommand SelectCommand { get; }
    internal object Look => (Key, Badge, IsCurrent);
}

/// <summary>
/// A place a new setup can start in: Just chat, a project (with the checkout the user last worked there in) or an agent.
/// </summary>
public sealed partial class LaunchpadPlaceItem : ObservableObject, ILaunchpadPlace
{
    internal LaunchpadPlaceItem(RemoteLaunchpadPlace place, Action<LaunchpadPlaceItem> select, bool isJustChat = false)
    {
        Title = place.Title;
        Meta = place.Hint ?? "";
        IsJustChat = isJustChat;
        ProjectId = !isJustChat && place.IsProject ? place.Id : null;
        AgentId = !isJustChat && !place.IsProject ? place.Id : null;
        Setup = new LaunchpadSetupItem(place.Setup);
        SelectCommand = new RelayCommand(() => select(this));
    }

    public bool IsJustChat { get; }
    internal Guid? ProjectId { get; }
    internal Guid? AgentId { get; }
    public string Title { get; }

    /// <summary>When the user last worked there ("40m ago").</summary>
    public string Meta { get; }
    public bool HasMeta => Meta.Length > 0;
    public LaunchpadBadge Badge => Setup.PlaceBadge;

    /// <summary>It is where the new setup starts.</summary>
    [ObservableProperty] private bool _isCurrent;

    /// <summary>How a setup there starts.</summary>
    public LaunchpadSetupItem Setup { get; }
    public ICommand SelectCommand { get; }
}
