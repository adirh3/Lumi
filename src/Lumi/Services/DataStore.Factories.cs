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

        return entry.Plan ??= _chatStore!.ReadFactory(manager.Id) with { WorkerIds = entry.Workers };
    }

    internal void SetFactory(Chat manager, FactoryState plan) => _factories[manager.Id] = new FactoryEntry(plan.WorkerIds, plan);
}
