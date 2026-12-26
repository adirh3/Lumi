using Lumi.Remote.Protocol;
using Lumi.UI;

namespace Lumi.Mobile.ViewModels;

/// <summary>
/// What another computer's chats can be narrowed to, in the card a desktop window has for it. A choice applies at once,
/// where the phone's sheet gathers several first.
/// </summary>
public sealed partial class MobileShellViewModel : IChatFilter
{
    private readonly ProjectSlots _projectSlots = new();
    private List<ProjectPickViewModel> _shelfProjects = [];
    private Action? _filterChoicesChanged;
    private Action? _filterCountsChanged;

    /// <summary>The phone's sheet. A desktop window has the card beside its list.</summary>
    public bool IsProjectSheetOpen
    {
        get => IsProjectPickerOpen && !IsDesktopHub;
        set
        {
            if (!value && !IsDesktopHub)
                IsProjectPickerOpen = false;
        }
    }

    event Action? IChatFilter.ChoicesChanged
    {
        add => _filterChoicesChanged += value;
        remove => _filterChoicesChanged -= value;
    }

    event Action? IChatFilter.CountsChanged
    {
        add => _filterCountsChanged += value;
        remove => _filterCountsChanged -= value;
    }

    bool IChatFilter.HasTags => _filterOptions is { Tags.Count: > 0 };
    bool IChatFilter.HasChatFilters => _chatFilter.HasFilters;

    bool IChatFilter.ChatListGroupByStatus
    {
        get => _chatFilter.GroupByStatus;
        set
        {
            DraftGroupByStatus = value;
            CommitDraftFilter();
            ApplyChatScope();
        }
    }

    void IChatFilter.LoadProjects(int visible)
    {
        var recent = _filterOptions?.RecentProjects;
        _shelfProjects = [.. Projects.OrderByDescending(project => project.IsActive)
            .ThenBy(project => recent?.IndexOf(project.Id) is >= 0 and var use ? use : int.MaxValue)
            .ThenBy(project => project.Name, StringComparer.CurrentCultureIgnoreCase)];
        // Until the computer says which were used last, they are in no order worth keeping.
        if (recent is not null)
            _projectSlots.Settle(_shelfProjects, visible, static project => project.Id);
    }

    IReadOnlyList<ChatFilterOption> IChatFilter.FindProjects(string? text)
    {
        var query = text?.Trim() ?? "";
        return [.. _shelfProjects.Where(project => project.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase))
            .OrderByDescending(project => query.Length > 0 && project.Name.StartsWith(query, StringComparison.CurrentCultureIgnoreCase))
            .Select(project => new ChatFilterOption(ChatFilterKind.Project, project.Id, project.Name))];
    }

    IReadOnlyList<ChatFilterOption> IChatFilter.FindTags(string? text)
    {
        var query = text?.Trim() ?? "";
        return [.. (_filterOptions?.Tags ?? []).Select(counted => counted.Tag)
            .Where(tag => tag.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase))
            .Select(tag => new ChatFilterOption(ChatFilterKind.Tag, tag.Id, tag.Name, tag.Color))];
    }

    bool IChatFilter.IsChosen(ChatFilterOption option) => option.Kind switch
    {
        ChatFilterKind.Project => ActiveProjectId == option.Id,
        ChatFilterKind.Tag => _draftTagIds.Contains(option.Id),
        var state => _draftStatus == StatusOf(state)
    };

    ChatFilterCount? IChatFilter.CountOf(ChatFilterOption option)
    {
        if (!HasFilterOptions || _filterOptions is not { } options)
            return null;
        return option.Kind switch
        {
            ChatFilterKind.Project => options.Projects?.GetValueOrDefault(option.Id) is { } project
                ? new(project.Shown, project.Chats, project.IsWorking) : null,
            ChatFilterKind.Tag => options.Tags.FirstOrDefault(counted => counted.Tag.Id == option.Id) is { } tag
                ? new(CountTag(tag)) : null,
            var state => new(CountStatus(options, StatusOf(state)))
        };
    }

    void IChatFilter.Choose(ChatFilterOption option)
    {
        if (option.Kind == ChatFilterKind.Project)
        {
            CommitProjectPick(ActiveProjectId == option.Id ? null : option.Id);
            return;
        }

        if (option.Kind == ChatFilterKind.Tag)
            ToggleDraftTag(option.Id);
        else
            _draftStatus = _draftStatus == StatusOf(option.Kind) ? null : StatusOf(option.Kind);
        CommitDraftFilter();
        ApplyChatScope();
        _filterCountsChanged?.Invoke();
        // Projects count what matches now.
        _ = LoadFilterOptionsAsync();
    }

    void IChatFilter.ClearAll() => ClearChatFilters();

    // The states have the same names, in the same order.
    private static ChatFilterStatus StatusOf(ChatFilterKind state) => (ChatFilterStatus)state;
}