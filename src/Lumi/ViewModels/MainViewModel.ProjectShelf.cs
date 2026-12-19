using Lumi.Models;
using Lumi.Services;

namespace Lumi.ViewModels;

internal sealed record ProjectShelfEntry(Project Project, int ChatCount, DateTimeOffset? LastActivity);

public sealed record ProjectChatPreviewRow(Chat Chat, string? Heading, ChatTag? Tag, bool Selected)
{
    public bool HasHeading => Heading is not null;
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

    internal IReadOnlyList<ProjectChatPreviewRow> PreviewProjectChats(Guid projectId, int limit)
    {
        var families = SidebarFamilies(projectId);
        var rows = new List<ProjectChatPreviewRow>();
        var selected = SelectedProjectFilter == projectId ? ActiveChatId
            : _shelfPlaces.GetValueOrDefault(projectId).ChatId;
        foreach (var (heading, chats) in GroupFamilies(families, OrderedParents(families).Take(limit)))
        {
            foreach (var chat in chats)
            {
                var tag = chat.TagId is { } id ? _dataStore.Data.ChatTags.FirstOrDefault(t => t.Id == id) : null;
                rows.Add(new(chat, chat == chats[0] ? heading : null, tag, chat.Id == selected));
                if (rows.Count >= limit)
                    return rows;
            }
        }
        return rows;
    }

    // Remember the list even when leaving through a link, notification or Back/Forward.
    // Only an explicit shelf switch should use that place as its destination.
    partial void OnSelectedProjectFilterChanging(Guid? oldValue, Guid? newValue)
        => _shelfPlaces[oldValue ?? Guid.Empty] = (ActiveChatId, _chatLoadLimit);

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
        if ((chat is null && !restoreDraft)
            || (chat is { IsCompanion: false } && to.HasValue && chat.ProjectId != to))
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
        if (place.Limit > _chatLoadLimit && HasMoreChats)
        {
            _chatLoadLimit = place.Limit;
            RebuildChatGroups();
        }
        if (place.ChatId == ActiveChatId)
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
