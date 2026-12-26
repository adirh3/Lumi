namespace Lumi.UI;

/// <summary>What a list of chats can be narrowed to: the states, in the order the card shows them, then tags and projects.</summary>
public enum ChatFilterKind { NeedsYou, Working, Unread, Read, Tag, Project }

/// <summary>One project, tag or state. A state has no id.</summary>
public sealed record ChatFilterOption(ChatFilterKind Kind, Guid Id, string Name, string? Color = null)
{
    internal bool IsSameAs(ChatFilterOption? other) => other is not null && Kind == other.Kind && Id == other.Id;
}

/// <param name="Shown">The chats it would show. For a project while no tag or state is chosen, its unread ones.</param>
/// <param name="Chats">All of a project's chats.</param>
/// <param name="IsWorking">A chat of the project is working.</param>
public readonly record struct ChatFilterCount(int Shown, int Chats = 0, bool IsWorking = false);

/// <summary>What a list of chats can be narrowed to, and is. How the card shows it and is worked is the card's own.</summary>
public interface IChatFilter
{
    /// <summary>There are other projects or tags than before.</summary>
    event Action? ChoicesChanged;

    /// <summary>What is chosen changed, or how many chats a choice has.</summary>
    event Action? CountsChanged;

    /// <summary>False where only projects narrow the list, as from an older computer.</summary>
    bool CanFilterByStatus => true;

    bool HasTags { get; }

    /// <summary>A tag or state is chosen, so projects count the chats that match.</summary>
    bool HasChatFilters { get; }

    /// <summary>Anything is chosen, a project included.</summary>
    bool HasChatScope { get; }

    bool ChatListGroupByStatus { get; set; }

    /// <summary>Gathers the projects again, the ones used last first.</summary>
    /// <param name="visible">How many the card shows without scrolling.</param>
    void LoadProjects(int visible);

    IReadOnlyList<ChatFilterOption> FindProjects(string? text);
    IReadOnlyList<ChatFilterOption> FindTags(string? text);
    bool IsChosen(ChatFilterOption option);

    /// <summary>Null until it is known.</summary>
    ChatFilterCount? CountOf(ChatFilterOption option);

    /// <summary>Chooses it, or takes it back when it is chosen. A project is the last choice, so what shows this goes away.</summary>
    void Choose(ChatFilterOption option);

    void ClearAll();

    /// <summary>Projects and tags can be set up here too.</summary>
    bool CanManage => false;
    void AddProject() { }
    void ManageProjects() { }
    void EditProject(Guid id) { }
    void ManageTags() { }
}

/// <summary>
/// Where projects stand in the card. The ones that still fit without scrolling keep their place, however recently others
/// were used, so nothing moves under a hand that knows where to press.
/// </summary>
public sealed class ProjectSlots
{
    private readonly List<Guid> _slots = [];

    public void Settle<T>(List<T> ordered, int visible, Func<T, Guid> idOf)
    {
        var front = ordered.Take(visible).Select(idOf).ToList();
        var additions = new Queue<Guid>(front.Except(_slots));
        for (var i = 0; i < _slots.Count; i++)
        {
            if (!front.Contains(_slots[i]))
                _slots[i] = additions.TryDequeue(out var id) ? id : Guid.Empty;
        }
        _slots.RemoveAll(id => id == Guid.Empty);
        _slots.AddRange(additions);
        ordered.Sort(0, front.Count, Comparer<T>.Create((a, b) => _slots.IndexOf(idOf(a)).CompareTo(_slots.IndexOf(idOf(b)))));
    }
}