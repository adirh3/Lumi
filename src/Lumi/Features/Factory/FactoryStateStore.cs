using Lumi.Models;
using Lumi.Services;

namespace Lumi.Features.Factory;

internal static class FactoryStateStore
{
    // Lists and background features need membership, not the contents of every plan.
    private static readonly ChatStateKey<Guid[], FactoryState> Plan = new("factory",
        FactoryJson.Default.GuidArray, FactoryJson.Default.FactoryState, Restore);

    internal static bool IsFactoryManager(this DataStore store, Chat chat) => Plan.Index(store, chat.Id) is not null;

    internal static bool IsFactoryWorker(this DataStore store, Chat chat) => chat.ParentChatId is { } parent
        && Plan.Index(store, parent)?.Contains(chat.Id) == true;

    internal static Guid? FactoryManagerId(this DataStore store, Chat chat) =>
        store.IsFactoryManager(chat) ? chat.Id : store.IsFactoryWorker(chat) ? chat.ParentChatId : null;

    internal static IEnumerable<Chat> FactoryWorkers(this DataStore store, Chat manager) =>
        store.GetSubChats(manager.Id).Where(store.IsFactoryWorker).OrderBy(static chat => chat.CreatedAt);

    internal static Chat? FindParticipant(this DataStore store, Chat caller, string? identifier)
    {
        if (store.FindChat(store.FactoryManagerId(caller)) is not { } manager)
            return null;
        var name = identifier?.Trim();
        return name switch
        {
            "me" => caller,
            "manager" => manager,
            _ => store.FactoryWorkers(manager).Prepend(manager).FirstOrDefault(chat => Guid.TryParse(name, out var id)
                ? chat.Id == id
                : chat.Title.Equals(name, StringComparison.OrdinalIgnoreCase))
        };
    }

    internal static Chat? Teammate(this DataStore store, Chat chat, Guid? senderId) =>
        senderId is { } id && id != chat.Id && store.FactoryManagerId(chat) is { } managerId
        && store.FindChat(id) is { } sender && store.FactoryManagerId(sender) == managerId ? sender : null;

    internal static FactoryState? GetFactory(this DataStore store, Chat manager) => Plan.Read(store, manager);

    private static FactoryState Restore(DataStore store, Chat manager, Guid[] workers, FactoryState saved)
    {
        // Moving or deleting a chat persists even with Auto-Save off. Its work then still has its old owner on disk.
        var plan = saved with { WorkerIds = workers };
        foreach (var id in workers)
            if (store.FindChat(id)?.ParentChatId != manager.Id)
                plan = plan.WithoutWorker(id, manager.Id);

        if (plan.WorkerIds.Length != workers.Length)
            store.SetFactory(manager, plan);
        return plan;
    }

    internal static void SetFactory(this DataStore store, Chat manager, FactoryState plan) =>
        Plan.Set(store, manager, plan.WorkerIds, plan);
}
