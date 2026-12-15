using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.Capabilities;
using StrataSearch;

namespace Lumi.ViewModels;

/// <summary>
/// The Skills page. Skills live as folders in the <see cref="SkillLibrary"/>; this page lists them,
/// edits a skill's <c>SKILL.md</c> and manages the other files in its folder.
/// </summary>
public partial class SkillsViewModel : ObservableObject, IDisposable
{
    private readonly DataStore _dataStore;

    // Skill instances are immutable and replaced whenever their SKILL.md changes, so the
    // instructions read for one instance stay valid for as long as that instance lives.
    private readonly ConditionalWeakTable<Skill, string> _instructions = new();

    private IReadOnlyList<Skill> _library = [];
    private int _refreshPending;
    private bool _disposed;

    public event Action? SkillsChanged;

    /// <summary>
    /// Raised to open the share sheet for a skill; the shell owns the sheet. The flag is true when the
    /// open editor holds edits that the shared (saved) version does not include.
    /// </summary>
    public event Action<Skill, bool>? ShareRequested;

    /// <summary>Raised for one-click "Copy for chat"; the flag has the same meaning as for <see cref="ShareRequested"/>.</summary>
    public event Action<Skill, bool>? CopyForChatRequested;

    /// <summary>Raised when an agent in "Used by" is clicked; the shell switches to the Agents page.</summary>
    public event Action<Guid>? OpenAgentRequested;

    private string? _editorBaseline;

    // The listed skill the editor was last filled from. The library hands out a new instance when
    // SKILL.md changes on disk, so a different instance at save time means someone else edited it.
    private Skill? _editorSource;
    private bool _restoringSelection;
    private bool _syncingEditor;
    private int _savedToastVersion;

    /// <summary>Raised to open the import sheet; the shell owns the sheet.</summary>
    public event Action? ImportRequested;

    [ObservableProperty] private Skill? _selectedSkill;
    [ObservableProperty] private bool _isEditing;
    [ObservableProperty] private string _editName = "";
    [ObservableProperty] private string _editDescription = "";
    [ObservableProperty] private string _editContent = "";
    [ObservableProperty] private string _editIconGlyph = SkillLibrary.DefaultIcon;
    [ObservableProperty] private string _searchQuery = "";

    /// <summary>The open skill differs from what is stored.</summary>
    [ObservableProperty] private bool _hasUnsavedChanges;

    /// <summary>Instructions are shown rendered rather than as editable markdown.</summary>
    [ObservableProperty] private bool _isPreviewingContent;

    [ObservableProperty] private bool _isConfirmingDelete;
    [ObservableProperty] private bool _showSavedToast;

    /// <summary>0 sorts by name, 1 puts the newest first.</summary>
    [ObservableProperty] private int _sortIndex;

    /// <summary>
    /// The open skill's <c>SKILL.md</c> can't be parsed, so the editor shows the whole file as text
    /// for the user to fix instead of separate name, description and instructions fields.
    /// </summary>
    [ObservableProperty] private bool _isRawEditor;

    /// <summary>SKILL.md changed on disk after the editor loaded it, and the editor has edits of its own.</summary>
    [ObservableProperty] private bool _hasDiskConflict;

    /// <summary>Why the last save, delete or file operation failed; null when it didn't.</summary>
    [ObservableProperty] private string? _errorText;

    [RelayCommand]
    private void ClearSearch() => SearchQuery = "";

    public ObservableCollection<Skill> Skills { get; } = [];

    /// <summary>The overview gallery: the same filtered list as <see cref="Skills"/>, with usage.</summary>
    public ObservableCollection<SkillCard> SkillCards { get; } = [];

    /// <summary>Lumis that include the open skill.</summary>
    public ObservableCollection<RelatedItem> UsedByAgents { get; } = [];

    /// <summary>The files the open skill's folder holds besides <c>SKILL.md</c>, relative to the folder.</summary>
    public ObservableCollection<string> SkillFiles { get; } = [];

    public SkillsViewModel(DataStore dataStore)
    {
        _dataStore = dataStore;
        External.Opened += OnExternalOpened;
        External.CopyRequested += CopyExternal;
        External.PropertyChanged += OnExternalPropertyChanged;
        _dataStore.SkillLibrary.Changed += OnLibraryChanged;
        ReloadLibrary();
        RefreshList();
    }

    /// <summary>Skills from plugins and the GitHub Copilot folder: listed, usable, read-only.</summary>
    public ExternalCapabilitiesViewModel External { get; } = new(CapabilityKind.Skill);

    /// <summary>The front page shows: not a Lumi skill's editor, not a read-only skill.</summary>
    public bool ShowOverview => !IsEditing && !External.IsViewing;

    /// <summary>Lumi's own skills get a "Yours" heading when other sections follow them.</summary>
    public bool ShowYoursHeading => External.HasGroups && (HasResults || ShowCompactEmpty);

    /// <summary>No skills of the user's own yet, while plugins or Copilot provide some.</summary>
    public bool ShowCompactEmpty => !HasAnySkills && External.HasAnyItems && !IsSearching;

    public bool ShowStats => HasAnySkills || External.HasAnyItems;
    public bool HasExternal => External.HasAnyItems;
    public string ExternalCountText => External.TotalCountText;

    /// <summary>Every skill a chat can use, Lumi's and those from plugins and Copilot, for the Customize row.</summary>
    public string SectionCountText => (TotalCount + External.TotalCount).ToString(CultureInfo.CurrentCulture);

    [ObservableProperty] private string _savedToastText = Loc.Mg_Saved;

    /// <summary>Raised to open Customize → Discover.</summary>
    public event Action? DiscoverRequested;

    [RelayCommand]
    private void FindInDiscover() => DiscoverRequested?.Invoke();

    private void OnExternalOpened(ExternalCapabilityItem item)
    {
        IsConfirmingDelete = false;
        _restoringSelection = true;
        try
        {
            SelectedSkill = null;
        }
        finally
        {
            _restoringSelection = false;
        }

        IsEditing = false;
    }

    private void OnExternalPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ExternalCapabilitiesViewModel.IsViewing):
                OnPropertyChanged(nameof(ShowOverview));
                break;
            case nameof(ExternalCapabilitiesViewModel.HasGroups):
            case nameof(ExternalCapabilitiesViewModel.HasAnyItems):
            case nameof(ExternalCapabilitiesViewModel.TotalCountText):
                NotifyOverviewChanged();
                break;
        }
    }

    /// <summary>Makes an editable Lumi skill from a read-only one, files included, and opens it.</summary>
    private void CopyExternal(ExternalCapabilityItem item)
    {
        if (ExternalCapabilityCopier.CopySkill(_dataStore, item.Descriptor) is not { } skill)
            return;

        External.Close();
        if (!string.IsNullOrEmpty(SearchQuery))
            SearchQuery = "";
        ReloadLibrary();
        RefreshList();
        SelectedSkill = Listed(skill) ?? skill;
        FlashSaved(Loc.External_CopiedToast);
        SkillsChanged?.Invoke();
    }

    public bool IsNewSkill => IsEditing && SelectedSkill is null;
    public bool ShowSaveBar => IsEditing && (HasUnsavedChanges || IsNewSkill) && !IsConfirmingDelete && !HasDiskConflict;
    public bool CanSave => IsRawEditor || !string.IsNullOrWhiteSpace(EditName);
    public string SaveButtonText => IsNewSkill ? Loc.Skills_Create : Loc.Mg_SaveChanges;
    public string SaveBarText => !CanSave ? Loc.Mg_NameFirst : IsNewSkill ? Loc.Mg_NotSavedYet : Loc.Mg_Unsaved;
    public string DiscardButtonText => IsNewSkill ? Loc.Common_Cancel : Loc.Mg_Discard;
    public string DetailTitle => IsRawEditor && SelectedSkill is { } invalid
        ? invalid.DisplayName
        : string.IsNullOrWhiteSpace(EditName) ? Loc.Skills_NewTitle : EditName;
    public bool HasAnySkills => _library.Count > 0;
    public bool HasResults => SkillCards.Count > 0;
    public bool IsSearching => !string.IsNullOrWhiteSpace(SearchQuery);
    public bool ShowNoResults => IsSearching && !HasResults && !External.HasGroups;
    public bool ShowEmptyState => !HasAnySkills && !External.HasAnyItems;
    public string NoResultsText => string.Format(CultureInfo.CurrentCulture, Loc.Mg_NoResults, SearchQuery.Trim());
    public int TotalCount => _library.Count;
    public int InUseCount => _library.Count(skill => _dataStore.Data.Agents.Any(agent => Includes(agent.SkillNames, skill)));
    public string TotalCountText => TotalCount.ToString(CultureInfo.CurrentCulture);
    public string InUseCountText => InUseCount.ToString(CultureInfo.CurrentCulture);
    public string ContentSizeLabel => ManagementText.Size(EditContent);
    public bool HasContent => !string.IsNullOrWhiteSpace(EditContent);

    /// <summary>Only feeds the markdown renderer while the preview is showing, so typing never re-renders it.</summary>
    public string PreviewContent => IsPreviewingContent ? EditContent : "";
    public string DeleteConfirmText => string.Format(CultureInfo.CurrentCulture, Loc.Mg_DeleteConfirm, DetailTitle);

    /// <summary>A long rendered preview has been unfolded.</summary>
    [ObservableProperty] private bool _isPreviewExpanded;

    public bool IsPreviewLong => ManagementText.IsLongMarkdown(EditContent);
    public bool IsPreviewClipped => IsPreviewLong && !IsPreviewExpanded;
    public string PreviewToggleText => IsPreviewExpanded ? Loc.Mg_ShowLess : Loc.Mg_ShowMore;

    [RelayCommand]
    private void TogglePreviewExpanded() => IsPreviewExpanded = !IsPreviewExpanded;

    partial void OnIsPreviewExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsPreviewClipped));
        OnPropertyChanged(nameof(PreviewToggleText));
    }
    public bool HasUsedBy => UsedByAgents.Count > 0;
    public bool IsBuiltInSkill => SelectedSkill?.IsBuiltIn == true;
    public string CreatedLabel => SelectedSkill is { } skill
        ? string.Format(CultureInfo.CurrentCulture, Loc.Mg_Created, ManagementText.Date(skill.CreatedAt))
        : "";
    public string UsedByLabel => HasUsedBy
        ? ManagementText.Count(UsedByAgents.Count, Loc.Skills_UsedByOne, Loc.Skills_UsedByMany)
        : Loc.Skills_NotUsed;
    public int ActiveChatCount => SelectedSkill is { } skill
        ? _dataStore.Data.Chats.Count(chat => Includes(chat.ActiveSkillNames, skill))
        : 0;
    public bool HasActiveChats => ActiveChatCount > 0;
    public string ActiveChatsLabel => ManagementText.Count(ActiveChatCount, Loc.Skills_ActiveInChatsOne, Loc.Skills_ActiveInChatsMany);
    public bool IsSortedByName => SortIndex == 0;
    public bool IsSortedByRecent => SortIndex == 1;

    /// <summary>The name agents and chats use for the open skill; also its folder's name when Lumi made it.</summary>
    public string SkillIdentity => SelectedSkill?.Name ?? "";

    /// <summary>Where the open skill lives on disk.</summary>
    public string SkillFolderPath => SelectedSkill?.FolderPath ?? "";

    /// <summary>Why the open skill can't be used, when its SKILL.md can't be parsed.</summary>
    public string InvalidError => SelectedSkill is { State: SkillState.Invalid } skill ? skill.Error ?? "" : "";
    public bool IsInvalidSkill => SelectedSkill?.State == SkillState.Invalid;
    public bool HasFiles => SkillFiles.Count > 0;
    public string FilesCountText => ManagementText.Count(SkillFiles.Count, Loc.Skills_FilesCountOne, Loc.Skills_FilesCountMany);

    /// <summary>Files can be added to a skill once it exists and is valid.</summary>
    public bool CanAddFiles => SelectedSkill is { State: SkillState.Ok };
    public bool HasError => !string.IsNullOrEmpty(ErrorText);

    /// <summary>True when a library skill (of any state) has this name.</summary>
    public bool ContainsSkill(string? name) => FindListed(name) is not null;

    public void RefreshFromStore()
    {
        // Rebuilding the list clears the sidebar's selection, and through its two-way binding the
        // open skill. Put it back quietly afterwards: the editor stays attached, stays open or closed
        // as it was, and keeps edits in progress. Without edits it shows what is stored now.
        var open = SelectedSkill;
        var hasUnsavedEdits = IsEditing && CaptureEditor() != _editorBaseline;
        ReloadLibrary();
        RefreshList();

        if (open is null)
            return;

        var stored = Listed(open);
        if (stored is null)
        {
            SelectedSkill = null;
            IsEditing = false;
            HasDiskConflict = false;
            return;
        }

        RestoreSelection(stored);
        if (!hasUnsavedEdits)
            SyncEditorFromSkill(stored);
        RefreshRelations(stored);
    }

    private void OnLibraryChanged()
    {
        // Raised on the writer's thread, possibly before the writer finished its own bookkeeping
        // (agent links, chat selections). Refresh once, later, on the UI thread.
        if (Interlocked.Exchange(ref _refreshPending, 1) == 1)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _refreshPending, 0);
            if (!_disposed)
                RefreshFromStore();
        });
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _dataStore.SkillLibrary.Changed -= OnLibraryChanged;
    }

    private void ReloadLibrary() => _library = _dataStore.SkillLibrary.List();

    private string InstructionsOf(Skill skill) => _instructions.GetValue(skill, SkillLibrary.ReadInstructions);

    private Skill? Listed(Skill skill)
        => _library.FirstOrDefault(listed => string.Equals(listed.FolderPath, skill.FolderPath, StringComparison.OrdinalIgnoreCase));

    private Skill? FindListed(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;

        var trimmed = name.Trim();
        return _library
                   .Where(skill => string.Equals(skill.Name, trimmed, StringComparison.OrdinalIgnoreCase))
                   .OrderBy(static skill => skill.State == SkillState.Ok ? 0 : 1)
                   .FirstOrDefault()
               ?? _library.FirstOrDefault(skill => string.Equals(skill.DisplayName, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    private static bool Includes(IEnumerable<string> names, Skill skill)
        => names.Contains(skill.Name, StringComparer.OrdinalIgnoreCase);

    private static bool IsSameSkill(Skill? left, Skill? right)
        => left is not null && right is not null
           && string.Equals(left.FolderPath, right.FolderPath, StringComparison.OrdinalIgnoreCase);

    private void RestoreSelection(Skill skill)
    {
        _restoringSelection = true;
        try
        {
            SelectedSkill = skill;
        }
        finally
        {
            _restoringSelection = false;
        }
    }

    private void RefreshList()
    {
        Skills.Clear();
        var hasQuery = !string.IsNullOrWhiteSpace(SearchQuery);
        var items = hasQuery
            ? SearchPipeline.Rank(
                _library,
                SearchQuery,
                skill =>
                [
                    SearchField.Primary(skill.DisplayName, 3.4),
                    new SearchField(skill.Name, 2.2),
                    new SearchField(skill.DisplayDescription, 1.8),
                    SearchField.Content(InstructionsOf(skill), 0.95)
                ],
                static skill => new SearchSortMetadata(Text: skill.DisplayName))
            : SortIndex == 1
                ? _library.OrderByDescending(skill => skill.CreatedAt).ToArray()
                : _library.OrderBy(skill => skill.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToArray();

        foreach (var skill in items)
            Skills.Add(skill);

        SkillCards.Clear();
        foreach (var skill in Skills)
        {
            var usedBy = _dataStore.Data.Agents.Count(agent => Includes(agent.SkillNames, skill));
            SkillCards.Add(new SkillCard(skill, InstructionsOf(skill), usedBy, EditSkill));
        }

        // The sidebar follows the open skill one way; re-announcing it re-selects the row after a rebuild.
        OnPropertyChanged(nameof(SelectedSkill));
        NotifyOverviewChanged();
    }

    private void NotifyOverviewChanged()
    {
        OnPropertyChanged(nameof(HasAnySkills));
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(IsSearching));
        OnPropertyChanged(nameof(ShowNoResults));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(NoResultsText));
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(TotalCountText));
        OnPropertyChanged(nameof(InUseCount));
        OnPropertyChanged(nameof(InUseCountText));
        OnPropertyChanged(nameof(ShowYoursHeading));
        OnPropertyChanged(nameof(ShowCompactEmpty));
        OnPropertyChanged(nameof(ShowStats));
        OnPropertyChanged(nameof(HasExternal));
        OnPropertyChanged(nameof(ExternalCountText));
        OnPropertyChanged(nameof(SectionCountText));
    }

    [RelayCommand]
    private void NewSkill()
    {
        SelectedSkill = null;
        _syncingEditor = true;
        try
        {
            IsRawEditor = false;
            EditName = "";
            EditDescription = "";
            EditContent = "";
            EditIconGlyph = SkillLibrary.DefaultIcon;
        }
        finally
        {
            _syncingEditor = false;
        }

        _editorBaseline = CaptureEditor();
        _editorSource = null;
        HasDiskConflict = false;
        ErrorText = null;
        IsPreviewingContent = false;
        IsPreviewExpanded = false;
        IsConfirmingDelete = false;
        UsedByAgents.Clear();
        SkillFiles.Clear();
        NotifySkillDetails();
        External.Close();
        IsEditing = true;
        UpdateDirtyState();
    }

    [RelayCommand]
    private void EditSkill(Skill skill)
    {
        SelectedSkill = Listed(skill) ?? skill;
    }

    /// <summary>Opens a skill by name (or display name), clearing a search that would hide it from the list.</summary>
    public void OpenByName(string name)
    {
        ReloadLibrary();
        if (FindListed(name) is not { } skill)
        {
            RefreshList();
            return;
        }

        if (!Skills.Any(listed => IsSameSkill(listed, skill)))
        {
            if (string.IsNullOrEmpty(SearchQuery))
                RefreshList();
            else
                SearchQuery = "";
        }

        if (IsSameSkill(SelectedSkill, skill))
        {
            IsEditing = true;
            return;
        }

        SelectedSkill = skill;
    }

    /// <summary>Back to the overview.</summary>
    [RelayCommand]
    private void CloseDetail()
    {
        IsConfirmingDelete = false;
        HasDiskConflict = false;
        ErrorText = null;
        SelectedSkill = null;
        IsEditing = false;
        External.Close();
    }

    partial void OnSelectedSkillChanged(Skill? value)
    {
        NotifySkillDetails();
        if (value is null || _restoringSelection) return;
        External.Close();
        HasDiskConflict = false;
        ErrorText = null;
        SyncEditorFromSkill(value);
        IsPreviewingContent = !IsRawEditor && !string.IsNullOrWhiteSpace(EditContent);
        IsPreviewExpanded = false;
        IsConfirmingDelete = false;
        RefreshRelations(value);
        IsEditing = true;
    }

    private void NotifySkillDetails()
    {
        OnPropertyChanged(nameof(SkillIdentity));
        OnPropertyChanged(nameof(SkillFolderPath));
        OnPropertyChanged(nameof(InvalidError));
        OnPropertyChanged(nameof(IsInvalidSkill));
        OnPropertyChanged(nameof(CanAddFiles));
    }

    private void SyncEditorFromSkill(Skill skill)
    {
        var raw = skill.State == SkillState.Invalid;
        _syncingEditor = true;
        try
        {
            IsRawEditor = raw;
            EditName = skill.DisplayName;
            EditDescription = skill.Description;
            EditContent = raw ? SkillLibrary.TryReadAllText(skill.FilePath) ?? "" : InstructionsOf(skill);
            EditIconGlyph = string.IsNullOrWhiteSpace(skill.IconGlyph) ? SkillLibrary.DefaultIcon : skill.IconGlyph;
        }
        finally
        {
            _syncingEditor = false;
        }

        if (raw)
            IsPreviewingContent = false;
        _editorSource = skill;
        _editorBaseline = CaptureEditor();
        UpdateDirtyState();
    }

    private void RefreshRelations(Skill skill)
    {
        UsedByAgents.Clear();
        foreach (var agent in _dataStore.Data.Agents
                     .Where(agent => Includes(agent.SkillNames, skill))
                     .OrderBy(agent => agent.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            UsedByAgents.Add(new RelatedItem(agent.Id, agent.Name, string.IsNullOrWhiteSpace(agent.IconGlyph) ? "✦" : agent.IconGlyph));
        }

        RefreshFiles(skill);
        OnPropertyChanged(nameof(HasUsedBy));
        OnPropertyChanged(nameof(UsedByLabel));
        OnPropertyChanged(nameof(ActiveChatCount));
        OnPropertyChanged(nameof(HasActiveChats));
        OnPropertyChanged(nameof(ActiveChatsLabel));
        OnPropertyChanged(nameof(CreatedLabel));
        OnPropertyChanged(nameof(IsBuiltInSkill));
        NotifySkillDetails();
    }

    private void RefreshFiles(Skill skill)
    {
        SkillFiles.Clear();
        foreach (var file in SkillLibrary.ListFiles(skill))
            SkillFiles.Add(file);
        OnPropertyChanged(nameof(HasFiles));
        OnPropertyChanged(nameof(FilesCountText));
    }

    private string CaptureEditor() => string.Join('\u001F', EditName, EditDescription, EditContent, EditIconGlyph);

    private void UpdateDirtyState()
    {
        if (_syncingEditor)
            return;

        HasUnsavedChanges = IsEditing && CaptureEditor() != _editorBaseline;
        NotifyEditorState();
    }

    private void NotifyEditorState()
    {
        OnPropertyChanged(nameof(IsNewSkill));
        OnPropertyChanged(nameof(ShowSaveBar));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(SaveButtonText));
        OnPropertyChanged(nameof(SaveBarText));
        OnPropertyChanged(nameof(DiscardButtonText));
        OnPropertyChanged(nameof(DetailTitle));
        OnPropertyChanged(nameof(ContentSizeLabel));
        OnPropertyChanged(nameof(HasContent));
        OnPropertyChanged(nameof(IsPreviewLong));
        OnPropertyChanged(nameof(IsPreviewClipped));
        if (IsPreviewingContent)
            OnPropertyChanged(nameof(PreviewContent));
    }

    partial void OnEditNameChanged(string value) => UpdateDirtyState();
    partial void OnEditDescriptionChanged(string value) => UpdateDirtyState();
    partial void OnEditContentChanged(string value) => UpdateDirtyState();
    partial void OnEditIconGlyphChanged(string value) => UpdateDirtyState();
    partial void OnIsEditingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowOverview));
        UpdateDirtyState();
    }
    partial void OnHasUnsavedChangesChanged(bool value) => OnPropertyChanged(nameof(ShowSaveBar));
    partial void OnHasDiskConflictChanged(bool value) => OnPropertyChanged(nameof(ShowSaveBar));
    partial void OnErrorTextChanged(string? value) => OnPropertyChanged(nameof(HasError));
    partial void OnIsRawEditorChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(DetailTitle));
    }
    partial void OnIsConfirmingDeleteChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowSaveBar));
        OnPropertyChanged(nameof(DeleteConfirmText));
    }

    partial void OnIsPreviewingContentChanged(bool value) => OnPropertyChanged(nameof(PreviewContent));

    [RelayCommand]
    private void SaveSkill() => Save(overwrite: false);

    /// <summary>Saves over a SKILL.md that changed on disk since the editor loaded it.</summary>
    [RelayCommand]
    private void OverwriteDiskChanges() => Save(overwrite: true);

    /// <summary>Drops the editor's edits and shows the SKILL.md that is on disk now.</summary>
    [RelayCommand]
    private void ReloadFromDisk()
    {
        HasDiskConflict = false;
        ErrorText = null;
        ReloadLibrary();
        RefreshList();
        if (SelectedSkill is not { } open || Listed(open) is not { } current)
        {
            CloseDetail();
            return;
        }

        RestoreSelection(current);
        SyncEditorFromSkill(current);
        RefreshRelations(current);
    }

    private void Save(bool overwrite)
    {
        if (!CanSave)
            return;

        ErrorText = null;
        var library = _dataStore.SkillLibrary;
        var open = SelectedSkill;
        Skill? current = null;
        if (open is not null)
        {
            ReloadLibrary();
            current = Listed(open);
            if (current is null)
            {
                ErrorText = string.Format(CultureInfo.CurrentCulture, Loc.FeatureManager_SkillWriteFailed, Loc.Skills_FolderMissing);
                return;
            }

            if (!overwrite && !ReferenceEquals(current, _editorSource) && HasUnsavedChanges)
            {
                HasDiskConflict = true;
                return;
            }
        }

        var displayName = EditName.Trim();
        var description = EditDescription.Trim();
        if (!IsRawEditor && (current is null || !string.Equals(displayName, current.DisplayName, StringComparison.Ordinal))
            && HasConflictingLabel(displayName, current))
        {
            ErrorText = string.Format(CultureInfo.CurrentCulture, Loc.FeatureManager_SkillDuplicateName, displayName);
            return;
        }

        Skill? saved;
        try
        {
            if (current is null)
            {
                saved = library.Create(new SkillDraft(displayName, description, EditContent.Trim(), EditIconGlyph));
            }
            else if (IsRawEditor)
            {
                saved = library.SaveSkillFile(current, EditContent);
            }
            else
            {
                var draft = new SkillDraft(displayName, description, EditContent.Trim(), EditIconGlyph, current.IsBuiltIn);
                // A skill that became unparseable on disk while being edited gets a fresh SKILL.md.
                saved = current.State == SkillState.Ok
                    ? library.Save(current.Name, draft)
                    : library.SaveSkillFile(current, SkillLibrary.BuildSkillFile(current.Name, draft));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            ErrorText = string.Format(CultureInfo.CurrentCulture, Loc.FeatureManager_SkillWriteFailed, ex.Message);
            return;
        }

        HasDiskConflict = false;
        ReloadLibrary();
        RefreshList();
        saved = saved is null ? null : Listed(saved) ?? saved;
        if (saved is null)
        {
            CloseDetail();
            return;
        }

        // Saving keeps the skill open: the page now shows what was stored.
        RestoreSelection(saved);
        SyncEditorFromSkill(saved);
        RefreshRelations(saved);
        IsEditing = true;
        UpdateDirtyState();
        FlashSaved(Loc.Mg_Saved);
        SkillsChanged?.Invoke();
    }

    /// <summary>
    /// True when <paramref name="label"/> is another skill's display name or name. Either would make the
    /// label resolve to that other skill, since chats and agents match names first.
    /// </summary>
    private bool HasConflictingLabel(string label, Skill? exclude)
        => _library.Any(skill =>
            !IsSameSkill(skill, exclude)
            && (string.Equals(skill.DisplayName, label, StringComparison.OrdinalIgnoreCase)
                || string.Equals(skill.Name, label, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Throws away edits: an existing skill goes back to what is stored, a new one is dropped.</summary>
    [RelayCommand]
    private void DiscardChanges()
    {
        HasDiskConflict = false;
        ErrorText = null;
        if (SelectedSkill is null)
        {
            IsEditing = false;
            return;
        }

        ReloadFromDisk();
    }

    private async void FlashSaved(string text)
    {
        var version = ++_savedToastVersion;
        SavedToastText = text;
        ShowSavedToast = true;
        await Task.Delay(1800);
        if (version == _savedToastVersion)
            ShowSavedToast = false;
    }

    [RelayCommand]
    private void CancelEdit()
    {
        IsEditing = false;
    }

    [RelayCommand]
    private void ShowPreview() => IsPreviewingContent = true;

    [RelayCommand]
    private void ShowEditor() => IsPreviewingContent = false;

    [RelayCommand]
    private void DismissError() => ErrorText = null;

    /// <summary>Shows the open skill's folder in the file manager.</summary>
    [RelayCommand]
    private void OpenSkillFolder()
    {
        if (SelectedSkill is not { } skill || !Directory.Exists(skill.FolderPath))
            return;

        try
        {
            Process.Start(new ProcessStartInfo(skill.FolderPath) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Debug.WriteLine($"[Skills] Could not open '{skill.FolderPath}': {ex.Message}");
            ErrorText = string.Format(CultureInfo.CurrentCulture, Loc.Skills_OpenFolderFailed, ex.Message);
        }
    }

    /// <summary>Copies files the user picked into the open skill's folder.</summary>
    public void AddFiles(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0 || SelectedSkill is not { State: SkillState.Ok } skill)
            return;

        ErrorText = null;
        IReadOnlyList<string> added;
        try
        {
            added = _dataStore.SkillLibrary.AddFiles(skill.Name, paths);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ErrorText = string.Format(CultureInfo.CurrentCulture, Loc.Skills_AddFilesFailed, ex.Message);
            RefreshFiles(skill);
            return;
        }

        RefreshFiles(skill);
        if (added.Count > 0)
            FlashSaved(ManagementText.Count(added.Count, Loc.Skills_FilesAddedOne, Loc.Skills_FilesAddedMany));
    }

    [RelayCommand]
    private void RequestDelete()
    {
        if (SelectedSkill is not null)
            IsConfirmingDelete = true;
    }

    [RelayCommand]
    private void CancelDelete() => IsConfirmingDelete = false;

    [RelayCommand]
    private void ConfirmDelete()
    {
        IsConfirmingDelete = false;
        if (SelectedSkill is { } skill)
            DeleteSkill(skill);
    }

    [RelayCommand]
    private void DeleteSkill(Skill skill)
    {
        // The feature manager also unlinks the skill from agents and chats.
        var result = new LumiFeatureManager(_dataStore).ManageSkills("delete", identifier: skill.Name);
        if (!result.DataChanged)
        {
            ErrorText = result.Message;
            return;
        }

        _ = _dataStore.SaveAsync();
        if (IsSameSkill(SelectedSkill, skill))
        {
            HasDiskConflict = false;
            ErrorText = null;
            SelectedSkill = null;
            IsEditing = false;
        }
        ReloadLibrary();
        RefreshList();
        SkillsChanged?.Invoke();
    }

    [RelayCommand]
    private void OpenAgent(RelatedItem? item)
    {
        if (item is not null)
            OpenAgentRequested?.Invoke(item.Id);
    }

    [RelayCommand]
    private void SortByName() => SortIndex = 0;

    [RelayCommand]
    private void SortByRecent() => SortIndex = 1;

    partial void OnSortIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsSortedByName));
        OnPropertyChanged(nameof(IsSortedByRecent));
        RefreshList();
    }

    [RelayCommand]
    private void ShareSkill(Skill? skill)
    {
        skill ??= SelectedSkill;
        if (skill is not { State: SkillState.Ok })
            return;

        var hasUnsavedEdits = IsEditing && IsSameSkill(skill, SelectedSkill) && CaptureEditor() != _editorBaseline;
        ShareRequested?.Invoke(skill, hasUnsavedEdits);
    }

    [RelayCommand]
    private void CopySkillForChat(Skill? skill)
    {
        skill ??= SelectedSkill;
        if (skill is not { State: SkillState.Ok })
            return;

        var hasUnsavedEdits = IsEditing && IsSameSkill(skill, SelectedSkill) && CaptureEditor() != _editorBaseline;
        CopyForChatRequested?.Invoke(skill, hasUnsavedEdits);
    }

    [RelayCommand]
    private void Import() => ImportRequested?.Invoke();

    partial void OnSearchQueryChanged(string value)
    {
        External.ApplySearch(value);
        RefreshList();
    }
}
