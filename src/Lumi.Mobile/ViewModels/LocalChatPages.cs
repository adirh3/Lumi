using Lumi.Remote.Protocol;

namespace Lumi.Mobile.ViewModels;

/// <summary>
/// The chat list answered on this phone, among the chats it knows: while the PC can't be reached, and in the design
/// preview, which has none. The PC answers the same questions the same way, among all chats.
/// </summary>
internal static class LocalChatPages
{
    public static RemoteChatPage Page(RemoteChatPage known, string? query, Guid? project, RemoteChatFilter filter)
    {
        var page = new RemoteChatPage
        {
            ProjectId = project,
            Query = query?.Trim(),
            PinnedGroupLabel = known.PinnedGroupLabel,
            TodayGroupLabel = known.TodayGroupLabel
        };
        var rows = known.Groups.SelectMany(group => group.Chats.Select(c => (Chat: c, group.Label)))
            .Where(x => (project is null || x.Chat.ProjectId == project)
                && (filter.TagIds is not { Count: > 0 } ids || x.Chat.Tag is { } tag && ids.Contains(tag.Id))
                && (filter.Status is null || filter.Status == StatusOf(x.Chat) || filter.Retain == x.Chat.Id)
                && (!x.Chat.IsCompanion || !filter.HasFilters)
                && ChatListViewModel.MatchesQuery(x.Chat, page.Query ?? ""));
        if (filter.GroupByStatus)
            rows = rows.OrderBy(x => x.Chat.IsCompanion || x.Chat.IsPinned ? -1 : (int)StatusOf(x.Chat));
        foreach (var row in rows)
        {
            ChatFilterStatus? status = filter.GroupByStatus && !row.Chat.IsPinned && !row.Chat.IsCompanion
                ? filter.Status ?? StatusOf(row.Chat) : null;
            var label = status?.ToString() ?? row.Label;
            if (page.Groups.Count == 0 || page.Groups[^1].Label != label)
                page.Groups.Add(new RemoteChatGroup { Label = label, Status = status });
            page.Groups[^1].Chats.Add(row.Chat);
            page.TotalCount++;
        }
        return page;
    }

    public static RemoteChatFilterOptions FilterOptions(IReadOnlyList<RemoteChatGroup> groups, Guid? project)
    {
        var all = groups.SelectMany(g => g.Chats).Where(c => !c.IsCompanion).ToList();
        var scoped = all.Where(c => project is null || c.ProjectId == project).ToList();
        return new RemoteChatFilterOptions
        {
            Statuses = Counts(scoped),
            RecentProjects = [.. all.Select(c => c.ProjectId).OfType<Guid>().Distinct()],
            Tags = [.. all.Select(c => c.Tag).OfType<RemoteChatTag>().Distinct().OrderBy(t => t.Name)
                .Select(t => new RemoteChatTagCounts(t, Counts(scoped.Where(c => c.Tag == t))))]
        };

        static Dictionary<ChatFilterStatus, int> Counts(IEnumerable<RemoteChat> rows) =>
            rows.GroupBy(StatusOf).ToDictionary(g => g.Key, g => g.Count());
    }

    private static ChatFilterStatus StatusOf(RemoteChat chat) => ChatListItemViewModel.SignalOf(chat) switch
    {
        ChatRowSignal.NeedsYouNow or ChatRowSignal.ReplyNeedsYou => ChatFilterStatus.NeedsYou,
        ChatRowSignal.Working => ChatFilterStatus.Working,
        ChatRowSignal.Unread => ChatFilterStatus.Unread,
        _ when chat.IsSessionActive || chat.IsPaused => ChatFilterStatus.Working,
        _ => ChatFilterStatus.Read
    };
}
