using System.Collections.Concurrent;
using Lumi.Models;

namespace Lumi.Services;

public partial class DataStore
{
    // Lists and background features need membership, not the contents of every plan.
    private sealed class FactoryEntry(Guid[] workers, FactoryState? plan = null)
    {
        public Guid[] Workers { get; } = workers;
        public FactoryState? Plan { get; set; } = plan;
        public volatile bool Changed = plan is not null;
    }

    private readonly ConcurrentDictionary<Guid, FactoryEntry> _factories = new();

    private void LoadFactoryTeams()
    {
        foreach (var (id, workers) in _chatStore!.LoadFactoryTeams())
            _factories.TryAdd(id, new FactoryEntry(workers));
    }

    internal bool IsFactoryManager(Chat chat) => _factories.ContainsKey(chat.Id);

    internal bool IsFactoryWorker(Chat chat) => chat.ParentChatId is { } parent
        && _factories.TryGetValue(parent, out var team) && team.Workers.Contains(chat.Id);

    internal Guid? FactoryManagerId(Chat chat) => IsFactoryManager(chat) ? chat.Id : IsFactoryWorker(chat) ? chat.ParentChatId : null;

    internal FactoryState? GetFactory(Chat manager)
    {
        if (!_factories.TryGetValue(manager.Id, out var entry))
            return null;

        if (entry.Plan is not null)
            return entry.Plan;

        // Moving or deleting a chat persists even with Auto-Save off. Its work then still has its old owner on disk.
        var plan = _chatStore!.ReadFactory(manager.Id) with { WorkerIds = entry.Workers };
        foreach (var id in entry.Workers)
            if (FindChat(id)?.ParentChatId != manager.Id)
                plan = plan.WithoutWorker(id, manager.Id);

        if (plan.WorkerIds.Length != entry.Workers.Length)
            SetFactory(manager, plan);
        else
            entry.Plan = plan;
        return plan;
    }

    internal void SetFactory(Chat manager, FactoryState plan) => _factories[manager.Id] = new FactoryEntry(plan.WorkerIds, plan);
}
