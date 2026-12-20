using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;

namespace Lumi.ViewModels;

internal sealed record ProjectShelfEntry(Project Project, int ChatCount, DateTimeOffset? LastActivity);

public sealed record ProjectChatPreviewRow(Chat Chat, string? Heading, ChatTag? Tag, bool Selected)
{
    internal Project? Project { get; init; }
    internal ChatFilterStatus? HeadingStatus { get; init; }
    public bool HasProject => Project is not null;
    public string? ProjectName => Project?.Name;
    public bool HasHeading => Heading is not null && !Chat.IsPinned;
    public bool HasHeadingStatus => HeadingStatus.HasValue;
    public bool IsNeedsYou => HeadingStatus == ChatFilterStatus.NeedsYou;
    public bool IsWorking => HeadingStatus == ChatFilterStatus.Working;
    public bool IsRead => HeadingStatus == ChatFilterStatus.Read;
    public bool HasTag => Tag is not null;
    public string? TagName => Tag?.Name;
    public string TagColor => Tag?.Color ?? ChatTag.DefaultColor;
}

public partial class MainViewModel
{
    private readonly List<Guid> _shelfSlots = [];
    private readonly Dictionary<Guid, (Guid? ChatId, int Limit)> _shelfPlaces = [];
    private readonly Dictionary<Guid, DateTimeOffset> _shelfVisits = [];

    // Gather activity once per opening, not once per project or on each keystroke. Keep the
    // positions of projects that still fit at the top, even as their recency changes.
    internal IReadOnlyList<ProjectShelfEntry> GetProjectShelf(int visibleSlots)
    {
        var activity = _dataStore.Data.Chats.Where(c => c.ProjectId.HasValue && !c.IsCompanion)
            .GroupBy(c => c.ProjectId!.Value)
            .ToDictionary(g => g.Key, g => (Count: g.Count(), Latest: g.Max(c => c.UpdatedAt)));
        var ordered = Projects.Select(project => activity.TryGetValue(project.Id, out var info)
                ? new ProjectShelfEntry(project, info.Count, info.Latest)
                : new ProjectShelfEntry(project, 0, null))
            .OrderByDescending(entry => entry.Project.Id == SelectedProjectFilter)
            .ThenByDescending(entry => LastUse(entry))
            .ToList();

        var front = ordered.Take(visibleSlots).Select(entry => entry.Project.Id).ToList();
        var additions = new Queue<Guid>(front.Except(_shelfSlots));
        for (var i = 0; i < _shelfSlots.Count; i++)
        {
            if (!front.Contains(_shelfSlots[i]))
                _shelfSlots[i] = additions.TryDequeue(out var id) ? id : Guid.Empty;
        }
        _shelfSlots.RemoveAll(id => id == Guid.Empty);
        _shelfSlots.AddRange(additions);
        ordered.Sort(0, front.Count, Comparer<ProjectShelfEntry>.Create((a, b) =>
            _shelfSlots.IndexOf(a.Project.Id).CompareTo(_shelfSlots.IndexOf(b.Project.Id))));
        return ordered;

        DateTimeOffset LastUse(ProjectShelfEntry entry)
        {
            var activityAt = entry.LastActivity ?? entry.Project.CreatedAt;
            return _shelfVisits.TryGetValue(entry.Project.Id, out var visit) && visit > activityAt ? visit : activityAt;
        }
    }

    internal static IReadOnlyList<ProjectShelfEntry> SearchProjectShelf(IReadOnlyList<ProjectShelfEntry> entries, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return entries;

        var query = text.Trim();
        return entries.Select(entry => (Entry: entry, Score: FuzzySearch.Score(query,
                entry.Project.Name, entry.Project.WorkingDirectory, entry.Project.Instructions)))
            .Where(match => match.Score > 0)
            .OrderByDescending(match => string.Equals(match.Entry.Project.Name, query, StringComparison.CurrentCultureIgnoreCase))
            .ThenByDescending(match => match.Score)
            .Select(match => match.Entry).ToList();
    }

    internal IReadOnlyList<ChatTag> SearchShelfTags(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return ChatTagsVM.Tags;

        var query = text.Trim();
        return ChatTagsVM.Tags.Select(tag => (Tag: tag, Score: FuzzySearch.Score(query, tag.Name)))
            .Where(match => match.Score > 0)
            .OrderByDescending(match => string.Equals(match.Tag.Name, query, StringComparison.CurrentCultureIgnoreCase))
            .ThenByDescending(match => match.Score)
            .Select(match => match.Tag).ToList();
    }

    internal IReadOnlyList<ProjectChatPreviewRow> PreviewProjectChats(Guid? projectId, ChatListFilter filter, int limit)
    {
        var families = SidebarFamilies(projectId);
        var rows = new List<ProjectChatPreviewRow>();
        var selected = SelectedProjectFilter == projectId || filter != default ? ActiveChatId
            : _shelfPlaces.GetValueOrDefault(projectId ?? Guid.Empty).ChatId;
        var parents = OrderedParents(families, filter, ChatListGroupByStatus).Take(limit);
        foreach (var (heading, status, chats) in GroupFamilies(families, parents, filter))
        {
            foreach (var chat in chats)
            {
                var tag = chat.TagId is { } id ? _dataStore.Data.ChatTags.FirstOrDefault(t => t.Id == id) : null;
                var project = projectId is null && !chat.IsSubChat && chat.ProjectId is { } pid
                    ? Projects.FirstOrDefault(p => p.Id == pid) : null;
                var isFirst = chat == chats[0];
                rows.Add(new(chat, isFirst ? heading : null, tag, chat.Id == selected)
                {
                    Project = project,
                    HeadingStatus = isFirst ? status : null
                });
                if (rows.Count >= limit)
                    return rows;
            }
        }
        return rows;
    }

    // Remember the unfiltered list before either narrowing it or leaving the project.
    // Only an explicit shelf switch should use that place as its destination.
    private void RememberShelfPlace(Guid? projectId) =>
        _shelfPlaces[projectId ?? Guid.Empty] = (ActiveChatId, _chatLoadLimit);

    partial void OnSelectedProjectFilterChanging(Guid? oldValue, Guid? newValue)
    {
        _retainedStatusMatch = null;
        if (!HasChatFilters)
            RememberShelfPlace(oldValue);
    }

    internal void SwitchShelfProject(Project? project)
    {
        var to = project?.Id;
        if (to == SelectedProjectFilter || (project is not null && !Projects.Contains(project)))
            return;

        if (to is { } id)
            _shelfVisits[id] = DateTimeOffset.Now;

        var known = _shelfPlaces.TryGetValue(to ?? Guid.Empty, out var place);
        var chat = _dataStore.FindChat(place.ChatId);
        // An empty New Chat is not a destination once there is no draft to return to.
        var restoreDraft = known && place.ChatId is null && (ActiveChatId is null || _parkedNewChat is not null);
        if (!HasChatFilters && ((chat is null && !restoreDraft)
            || (chat is { IsCompanion: false } && to.HasValue && chat.ProjectId != to)))
        {
            if (project is null) ClearProjectFilter();
            else SelectProjectFilter(project);
            return;
        }

        _isRevealingChat = true;
        try
        {
            SelectedProjectFilter = to;
        }
        finally
        {
            _isRevealingChat = false;
        }
        if (!HasChatFilters && place.Limit > _chatLoadLimit && HasMoreChats)
        {
            _chatLoadLimit = place.Limit;
            RebuildChatGroups();
        }
        // Refining a list (especially Unread) must not open and acknowledge one of its results.
        if (HasChatFilters || place.ChatId == ActiveChatId)
        {
            ApplyFilterToCurrentChat();
            QueueNavigationRecord();
        }
        else if (chat is not null)
            _ = OpenChat(chat);
        else
            OpenNewChat(restoreDraftProject: true);
    }
}
