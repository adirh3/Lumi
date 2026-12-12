namespace Lumi.Models;

/// <summary>
/// Chats as the chat list lays them out: each sub-chat under its parent, newest first, and each family dated by its
/// latest activity, so a sub-chat at work brings its parent up. The desktop's sidebar and the phone's list
/// (<c>RemoteProjector.BuildChatPage</c>) both lay chats out with it, so they never disagree about where a chat lives.
/// </summary>
internal sealed class ChatFamilies
{
    private readonly List<Chat> _roots = [];
    private readonly Dictionary<Guid, List<Chat>> _subChats = [];

    /// <param name="chats">The chats the list shows. A sub-chat whose parent isn't among them stands on its own.</param>
    public ChatFamilies(IReadOnlyCollection<Chat> chats)
    {
        var listed = chats.Select(static chat => chat.Id).ToHashSet();
        foreach (var chat in chats)
        {
            if (chat.ParentChatId is { } parentId && listed.Contains(parentId))
            {
                if (!_subChats.TryGetValue(parentId, out var subChats))
                    _subChats[parentId] = subChats = [];
                subChats.Add(chat);
            }
            else
            {
                _roots.Add(chat);
            }
        }

        foreach (var subChats in _subChats.Values)
            subChats.Sort(static (a, b) => b.UpdatedAt.CompareTo(a.UpdatedAt));
    }

    /// <summary>The chats that head a family or stand alone, in the order they were given.</summary>
    public IReadOnlyList<Chat> Roots => _roots;

    /// <summary>The sub-chats listed under <paramref name="parent"/>, newest first.</summary>
    public IReadOnlyList<Chat> SubChatsOf(Chat parent)
        => _subChats.TryGetValue(parent.Id, out var subChats) ? subChats : [];

    /// <summary>When the family last moved: its parent's activity, or its newest sub-chat's when that is later.</summary>
    public DateTimeOffset LatestActivity(Chat root)
        => _subChats.TryGetValue(root.Id, out var subChats) && subChats[0].UpdatedAt > root.UpdatedAt
            ? subChats[0].UpdatedAt
            : root.UpdatedAt;
}
