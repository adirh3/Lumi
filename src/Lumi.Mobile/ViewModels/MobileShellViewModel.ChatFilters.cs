using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Converters;
using Lumi.Remote.Protocol;
using StrataTheme.Controls;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

public sealed record ProjectPickerRow(IReadOnlyList<ProjectPickViewModel> Projects);

public sealed partial class ChatFilterChoice : ObservableObject
{
    internal ChatFilterChoice(ChatFilterStatus status)
    {
        Status = status;
        Name = Strings.FilterStatus(status);
    }

    internal ChatFilterChoice(RemoteChatTag tag)
    {
        Tag = tag;
        Name = tag.Name;
    }

    public RemoteChatTag? Tag { get; }
    public ChatFilterStatus? Status { get; }
    public string Name { get; }
    public bool IsNeedsYou => Status == ChatFilterStatus.NeedsYou;
    public bool IsRead => Status == ChatFilterStatus.Read;
    public IBrush TagBrush => ChatTagBrushConverter.CreateBrush(Tag?.Color);
    public Geometry Icon => Status switch
    {
        ChatFilterStatus.NeedsYou => StrataIcons.Bell,
        ChatFilterStatus.Working => StrataIcons.Wave,
        ChatFilterStatus.Unread => StrataIcons.Mail,
        ChatFilterStatus.Read => StrataIcons.CheckCircle,
        _ => StrataIcons.Tag
    };

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibilityName))]
    private int _count;
    public string AccessibilityName => $"{Name} · {Count}";
}

public sealed partial class MobileShellViewModel
{
    private RemoteChatFilter _chatFilter;
    private RemoteChatFilterOptions? _filterOptions;
    private Guid? _optionsProject;
    private CancellationTokenSource? _filterOptionsRequest;
    private string? _pickerFilterVersion;
    private readonly List<Guid> _draftTagIds = [];
    private ChatFilterStatus? _draftStatus;

#if DEBUG
    internal IReadOnlyList<RemoteChatGroup>? PreviewChatGroups { get; set; }
#endif

    public bool SupportsChatFilters => Client.SupportsChatFilters;
    public bool HasChatScope => HasActiveProject || _chatFilter.HasFilters;
    public string FilterSheetTitle => Strings.Get(SupportsChatFilters ? "ChatFilters" : "Projects");
    public string FilterSearchHint => Strings.Get(SupportsChatFilters ? "SearchProjectsAndTags" : "SearchProjects");

    [ObservableProperty] private string _filterSearch = "";
    [ObservableProperty] private bool _draftGroupByStatus;
    [ObservableProperty] private bool _filterOptionsLoading;
    [ObservableProperty] private bool _filterOptionsFailed;
    [ObservableProperty] private bool _hasFilterOptions;
    [ObservableProperty] private string _showFilteredChatsLabel = "";
    [ObservableProperty] private IReadOnlyList<ProjectPickerRow> _pickerRows = [];
    [ObservableProperty] private IReadOnlyList<ChatFilterChoice> _pickerTags = [];
    public IReadOnlyList<ChatFilterChoice> PickerStatuses { get; }

    public string ChatScopeDescription { get; private set; }
    private string ChatScopeTitle { get; set; }
    private int HiddenFilterCount { get; set; }

    private void DescribeChatScope()
    {
        var parts = new List<string>();
        if (ActiveProject is { } project)
            parts.Add(project);
        if (_chatFilter.TagIds is { } ids && _filterOptions is { } options)
            foreach (var id in ids)
                if (options.Tags.FirstOrDefault(item => item.Tag.Id == id) is { } item)
                    parts.Add(item.Tag.Name);
        if (_chatFilter.Status is { } status)
            parts.Add(Strings.FilterStatus(status));
        ChatScopeDescription = parts.Count == 0 ? Strings.Get("AllChats") : string.Join(" · ", parts);
        HiddenFilterCount = Math.Max(0, parts.Count - 1);
        ChatScopeTitle = HiddenFilterCount > 0 ? parts[0] : ChatScopeDescription;
    }

    partial void OnIsProjectPickerOpenChanged(bool value)
    {
        _filterOptionsRequest?.Cancel();
        if (!value)
            return;

        _draftTagIds.Clear();
        if (_chatFilter.TagIds is { } ids)
            _draftTagIds.AddRange(ids);
        _draftStatus = _chatFilter.Status;
        DraftGroupByStatus = _chatFilter.GroupByStatus;
        FilterSearch = "";
        HasFilterOptions = SupportsChatFilters && _filterOptions is not null && _optionsProject == ActiveProjectId;
        FilterOptionsFailed = false;
        SearchFilterChoices();
        if (SupportsChatFilters)
            _ = LoadFilterOptionsAsync();
    }

    [RelayCommand]
    private async Task LoadFilterOptionsAsync()
    {
        if (!IsProjectPickerOpen || !SupportsChatFilters)
            return;

        _filterOptionsRequest?.Cancel();
        using var request = CreateConnectionRequest();
        _filterOptionsRequest = request;
        var project = ActiveProjectId;
        FilterOptionsLoading = !HasFilterOptions;
        FilterOptionsFailed = false;
        try
        {
            IReadOnlyList<RemoteChatGroup>? known = IsConnected ? null : _copy.ReadChats()?.Groups;
#if DEBUG
            known = PreviewChatGroups ?? known;
#endif
            var options = known is not null
                ? LocalChatPages.FilterOptions(known, project)
                : await Client.GetChatFilterOptionsAsync(project, IsDesktopHub ? _chatFilter : null, request.Token);
            if (request.IsCancellationRequested || !IsProjectPickerOpen || project != ActiveProjectId)
                return;
            if (options is null)
            {
                FilterOptionsFailed = true;
                return;
            }

            var catalogChanged = _filterOptions is null
                || !_filterOptions.Tags.Select(t => t.Tag).SequenceEqual(options.Tags.Select(t => t.Tag));
            var recentsChanged = _filterOptions is null
                || !_filterOptions.RecentProjects.SequenceEqual(options.RecentProjects);
            _filterOptions = options;
            _optionsProject = project;
            if (catalogChanged)
            {
                var available = options.Tags.Select(t => t.Tag.Id).ToHashSet();
                _draftTagIds.RemoveAll(id => !available.Contains(id));
                if (_chatFilter.TagIds is { } applied && !applied.All(available.Contains))
                {
                    var remaining = applied.Where(available.Contains).ToArray();
                    _chatFilter = _chatFilter with { TagIds = remaining.Length == 0 ? null : remaining };
                    ApplyChatScope();
                }
                else
                    NotifyProjectSwitcherChanged();
            }
            var first = !HasFilterOptions;
            HasFilterOptions = true;
            if (catalogChanged || recentsChanged || first)
                SearchFilterChoices();
            else
                UpdateFilterCounts();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_filterOptionsRequest, request))
            {
                _filterOptionsRequest = null;
                FilterOptionsLoading = false;
            }
        }
    }

    partial void OnFilterSearchChanged(string value) => SearchFilterChoices();

    [RelayCommand]
    private void ClearFilterSearch() => FilterSearch = "";

    private void SearchFilterChoices()
    {
        var text = FilterSearch.Trim();
        bool Matches(string name) => name.Contains(text, StringComparison.CurrentCultureIgnoreCase);
        var recent = _filterOptions?.RecentProjects;
        var projects = Projects.Where(p => Matches(p.Name))
            .OrderByDescending(p => text.Length > 0 && p.Name.StartsWith(text, StringComparison.CurrentCultureIgnoreCase))
            .ThenByDescending(p => p.IsActive)
            .ThenBy(p => recent?.IndexOf(p.Id) is >= 0 and var i ? i : int.MaxValue)
            .ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase);
        PickerRows = projects.Chunk(2).Select(row => new ProjectPickerRow(row)).ToArray();
        PickerTags = HasFilterOptions && _filterOptions is { } options
            ? options.Tags.Where(t => Matches(t.Tag.Name)).Select(t => new ChatFilterChoice(t.Tag)).ToArray()
            : [];
        OnPropertyChanged(nameof(ShowNoFilterChoices));
        UpdateFilterCounts();
        _filterChoicesChanged?.Invoke();
    }

    public bool ShowNoFilterChoices => !string.IsNullOrWhiteSpace(FilterSearch) && PickerRows.Count == 0 && PickerTags.Count == 0;

    [RelayCommand]
    private void ToggleChatFilter(ChatFilterChoice choice)
    {
        if (choice.Tag is { } tag)
            ToggleDraftTag(tag.Id);
        else
            _draftStatus = _draftStatus == choice.Status ? null : choice.Status;
        UpdateFilterCounts();
    }

    private void ToggleDraftTag(Guid id)
    {
        if (!_draftTagIds.Remove(id))
            _draftTagIds.Add(id);
    }

    private int CountTag(RemoteChatTagCounts tag) =>
        _draftStatus is { } status ? tag.Counts.GetValueOrDefault(status) : tag.Counts.Values.Sum();

    private int CountStatus(RemoteChatFilterOptions options, ChatFilterStatus status) => _draftTagIds.Count == 0
        ? options.Statuses.GetValueOrDefault(status)
        : options.Tags.Where(t => _draftTagIds.Contains(t.Tag.Id)).Sum(t => t.Counts.GetValueOrDefault(status));

    // Counts come from the entire project, not just the pages on this phone. Combining chips
    // is local; only the final choice asks the PC for a new page.
    private void UpdateFilterCounts()
    {
        if (!HasFilterOptions || _filterOptions is not { } options)
            return;
        foreach (var choice in PickerTags)
        {
            var id = choice.Tag!.Id;
            choice.Count = CountTag(options.Tags.First(t => t.Tag.Id == id));
            choice.IsSelected = _draftTagIds.Contains(id);
        }
        var matches = 0;
        foreach (var choice in PickerStatuses)
        {
            var status = choice.Status!.Value;
            choice.Count = CountStatus(options, status);
            choice.IsSelected = _draftStatus == status;
            if (_draftStatus is null || choice.IsSelected)
                matches += choice.Count;
        }
        ShowFilteredChatsLabel = matches == 1 ? Strings.Get("ShowOneChat") : Strings.Get("ShowChatCount", matches);
        OnPropertyChanged(nameof(CanClearChatFilters));
        _filterCountsChanged?.Invoke();
    }

    public bool CanClearChatFilters => HasChatScope || _draftTagIds.Count != 0 || _draftStatus.HasValue;

    [RelayCommand]
    private void ShowFilteredChats() => CommitProjectPick(ActiveProjectId, syncDraft: false);

    private void CommitProjectPick(Guid? projectId, bool syncDraft = true)
    {
        if (IsProjectPickerOpen && HasFilterOptions)
            CommitDraftFilter();
        IsProjectPickerOpen = false;
        if (ActiveProjectId != projectId)
            ActiveProjectId = projectId;
        else
        {
            ApplyChatScope();
            if (syncDraft)
                SyncBlankProjectSelection();
        }
    }

    private void CommitDraftFilter()
    {
        var tags = _chatFilter.TagIds;
        if (!_draftTagIds.SequenceEqual(tags ?? []))
            tags = _draftTagIds.Count == 0 ? null : _draftTagIds.ToArray();
        _chatFilter = new RemoteChatFilter(tags, _draftStatus, DraftGroupByStatus);
        if (_settings.ChatListGroupByStatus != DraftGroupByStatus)
        {
            _settings.ChatListGroupByStatus = DraftGroupByStatus;
            _store.Save(_settings);
        }
    }

    [RelayCommand]
    private void ClearChatFilters()
    {
        IsProjectPickerOpen = false;
        _chatFilter = new(GroupByStatus: _chatFilter.GroupByStatus);
        CommitProjectPick(null, syncDraft: false);
    }

    private void ApplyChatScope()
    {
        ChatList.SetScope(ActiveProjectId, _chatFilter);
        // Back can return to an existing search after the drawer changed its scope.
        SearchChatList.SetScope(ActiveProjectId, _chatFilter with { GroupByStatus = false }, reload: IsSearchPage);
        NotifyProjectSwitcherChanged();
    }

    internal void RestoreFilterPreference()
    {
        _chatFilter = SupportsChatFilters ? _chatFilter with { GroupByStatus = _settings.ChatListGroupByStatus } : default;
        ChatList.SetScope(ActiveProjectId, _chatFilter, reload: false);
        OnPropertyChanged(nameof(SupportsChatFilters));
        OnPropertyChanged(nameof(FilterSheetTitle));
        OnPropertyChanged(nameof(FilterSearchHint));
        NotifyProjectSwitcherChanged();
    }

    private void ResetChatFilters()
    {
        IsProjectPickerOpen = false;
        _filterOptions = null;
        _pickerFilterVersion = null;
        _chatFilter = default;
        ChatList.SetScope(ActiveProjectId, default, reload: false);
        SearchChatList.SetScope(SearchChatList.ProjectFilterId, default, reload: false);
        NotifyProjectSwitcherChanged();
    }
}
