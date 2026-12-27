using System.IO;
using System.Text;
using Lumi.Models;
using Lumi.Remote.Protocol;

namespace Lumi.Services;

/// <summary>An edit from a plan tool. A value left out stays as it is.</summary>
internal sealed record FactoryChange(string Action, string Type, string? Id = null, string? Title = null,
    string? Details = null, string? Owner = null, string? Status = null, string? Result = null,
    string? Delivery = null, string? Parent = null, string[]? DependsOn = null, string? Kind = null,
    string? Replaces = null, string[]? Files = null);

/// <summary>
/// A Factory: a chat that manages a goal, and the sub-chats that work towards it. This part keeps what they share, the
/// goal and its plan; the other runs the team. Like chat creation, all of it runs on the UI thread.
/// </summary>
internal sealed partial class FactoryService
{
    private const string NotInAFactory = "This chat is not part of a Factory.";

    private readonly DataStore _store;

    public string Read(Chat caller, string section = "overview", string? id = null, string? owner = null,
        string? query = null, int offset = 0)
    {
        if (Manager(caller) is not { } manager || _store.GetFactory(manager) is not { } board)
            return NotInAFactory;
        if (offset < 0)
            return "offset must not be negative.";
        var ownerId = owner is null ? (Guid?)null : FindParticipant(caller, owner)?.Id;
        if (owner is not null && ownerId is null)
            return "Unknown owner. Use me, manager, or a worker's title or chat id.";

        var output = new StringBuilder();
        section = section.ToLowerInvariant();
        if (section is "overview" or "goal")
            output.AppendLine($"Goal: {board.Goal}").AppendLine($"Manager: {manager.Title} ({manager.Id}). You: {caller.Id}.");
        if (section == "goal")
            return output.ToString();
        if (section == "updates" && caller != manager)
            return "Only the manager can read its pending worker reports.";
        if (section == "overview")
        {
            output.AppendLine($"Work items: {board.WorkItems.Count}, done: {board.WorkItems.Count(static item => item.Status == "done")}. " +
                $"Decisions: {board.Decisions.Count}. Deliveries: {board.Deliveries.Count}. Workers:");
        }

        IEnumerable<(string Id, string Text)>? rows = section switch
        {
            "overview" or "workers" => Workers(manager).Select(worker => (worker.Id.ToString(),
                $"{worker.Title} · {(NeedsResume(worker) ? "Interrupted" : worker.ListState)}" + Link("instructions", worker.Instructions))),
            "updates" => manager.WaitingSends.Where(static message => message.JobRun is { IsWorkerUpdate: true })
                .Select(static message => (message.Id.ToString(), $"{RemoteChatSender.TitleOf(message.Author)}: {message.Content}")),
            "work_items" => board.WorkItems.Where(item => ownerId is null || item.Owner == ownerId).Select(static item => (item.Id,
                $"[{item.Status}] {item.Title} · owner {item.Owner}" + Link("delivery", item.Delivery) + Link("parent", item.Parent)
                + Link("depends on", item.DependsOn is { Length: > 0 } links ? string.Join(", ", links) : null)
                + $" {item.Details} {item.Result}")),
            "decisions" => board.Decisions.Select(decision => (decision.Id,
                $"[{decision.Kind}] {decision.Title}: {decision.Details} (by {(decision.Author == manager.Id ? "the manager" : decision.Author)})"
                + Link("replaces", decision.Replaces))),
            "deliveries" => board.Deliveries.Select(static delivery => (delivery.Id,
                $"[{delivery.Status}] {delivery.Title} · {delivery.Details} {delivery.Result}"
                + Link("files", delivery.Files is { Length: > 0 } files ? string.Join(", ", files) : null))),
            _ => null
        };
        if (rows is null)
            return caller == manager
                ? "Use overview, goal, workers, work_items, decisions, deliveries or updates."
                : "Use overview, goal, workers, work_items, decisions or deliveries.";

        var count = 0;
        foreach (var row in rows.Where(row => (id is null || row.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
                     && (query is null || row.Text.Contains(query, StringComparison.OrdinalIgnoreCase))).Skip(offset))
        {
            if (count == 30 || count > 0 && output.Length > 12_000)
            {
                output.AppendLine($"More available: offset={offset + count}");
                break;
            }
            output.AppendLine($"{row.Id} {(id is null ? Brief(row.Text, 800, "… (read it by id for the rest)") : row.Text)}");
            count++;
        }
        return output.Length == 0 ? "No matching entries." : output.ToString();

        static string Link(string label, string? value) => value is null ? "" : $" · {label} {value}";
    }

    public async Task<string> ManageAsync(Chat caller, FactoryChange change)
    {
        if (Manager(caller) is not { } manager || _store.GetFactory(manager) is not { } board)
            return NotInAFactory;
        change = change with { Title = change.Title?.Trim() };
        var creates = change.Action == "create";
        if (!creates && change.Action != "update")
            return "Use create or update.";
        if (change.Title is "" || creates && (change.Title is null || change.Id is not null))
            return "Give a new record a title and no id. A title cannot be empty.";

        var leads = caller == manager;
        var (next, report) = change.Type switch
        {
            "goal" when !leads => (null, "Only the manager changes the goal."),
            "goal" when creates || string.IsNullOrWhiteSpace(change.Details) => (null, "Give the goal in one short sentence."),
            "goal" => (board with { Goal = change.Details.Trim() }, "Updated the goal."),
            "decision" => RecordDecision(board, caller, leads, creates, change),
            "delivery" => SaveDelivery(board, leads, creates, change),
            "work_item" => SaveWorkItem(board, caller, leads, creates, change),
            _ => (null, leads ? "Use goal, work_item, decision or delivery." : "Use work_item or decision.")
        };
        if (next is null)
            return report;
        if (ReferenceEquals(next, board))
            return report;

        _store.SetFactory(manager, next);
        if (!leads)
            WorkerChangedPlan(manager, caller);
        await SaveAsync(manager);
        return report;
    }

    private static (FactoryState?, string) RecordDecision(FactoryState board, Chat caller, bool leads, bool creates, FactoryChange change)
    {
        if (!creates)
            return (null, "Decisions keep their history. Create a new one that replaces the old.");
        var kind = change.Kind ?? "decision";
        if (kind is not ("decision" or "constraint" or "finding" or "assumption" or "reference"))
            return (null, leads ? "Use decision, constraint, finding, assumption or reference."
                : "Use decision, finding, assumption or reference.");
        if (kind == "constraint" && !leads)
            return (null, "Only the manager sets constraints.");
        if (change.Replaces is { } replaced
            && (!board.Decisions.Any(decision => decision.Id == replaced && (leads || decision.Author == caller.Id))
                || board.Decisions.Any(decision => decision.Replaces == replaced)))
            return (null, "That decision can't be replaced. Check its current id and who made it.");

        var recorded = new FactoryDecision($"K{board.Decisions.Count + 1}", change.Title!, change.Details, kind, caller.Id, change.Replaces);
        return (board with { Decisions = [.. board.Decisions, recorded] }, $"Recorded {recorded.Id}.");
    }

    private static (FactoryState?, string) SaveDelivery(FactoryState board, bool leads, bool creates, FactoryChange change)
    {
        if (!leads)
            return (null, "Only the manager plans deliveries. Put your output in your work item's result.");
        var current = creates
            ? new FactoryDelivery($"D{board.Deliveries.Count + 1}", change.Title!, null, "planned", null, null)
            : board.Deliveries.Find(delivery => delivery.Id == change.Id);
        if (current is null)
            return (null, "Unknown delivery. Use its D id.");
        if (current.Status == "delivered")
            return (null, "That one is already delivered. Create a new delivery for its next version.");

        var saved = current with
        {
            Title = change.Title ?? current.Title, Details = change.Details ?? current.Details, Status = change.Status ?? current.Status,
            Result = change.Result ?? current.Result, Files = change.Files ?? current.Files
        };
        if (saved.Status is not ("planned" or "in_progress" or "delivered" or "cancelled"))
            return (null, "Use planned, in_progress, delivered or cancelled.");
        if (saved.Status == "delivered" && string.IsNullOrWhiteSpace(saved.Result))
            return (null, "Say in result what the user got before marking it delivered.");
        if (change.Files?.FirstOrDefault(static file => !Path.IsPathFullyQualified(file) || !File.Exists(file)) is { } missing)
            return (null, $"There is no file at {missing}. Use the full paths of finished files.");
        return (board with { Deliveries = Replace(board.Deliveries, current, saved) }, $"Saved {saved.Id}: {saved.Title} ({saved.Status}).");
    }

    private (FactoryState?, string) SaveWorkItem(FactoryState board, Chat caller, bool leads, bool creates, FactoryChange change)
    {
        var current = creates
            ? new FactoryWorkItem($"W{board.WorkItems.Count + 1}", change.Title!, null, caller.Id, "todo", null, null, null, null)
            : board.WorkItems.Find(item => item.Id == change.Id);
        if (current is null)
            return (null, "Unknown work item. Use its W id.");
        var owner = change.Owner is null ? current.Owner : FindParticipant(caller, change.Owner)?.Id;
        if (owner is null)
            return (null, "Unknown owner. Use me, manager, or a worker's title or chat id.");
        if (!leads && (current.Owner != caller.Id || owner != caller.Id))
            return (null, "Workers change only their own work. Ask the manager to reassign it.");
        if (!leads && current.Status == "cancelled" && change.Status is not (null or "cancelled"))
            return (null, "This work item was cancelled. Ask the manager to reopen it.");

        var saved = current with
        {
            Title = change.Title ?? current.Title, Details = change.Details ?? current.Details, Owner = owner.Value,
            Status = change.Status ?? current.Status, Result = change.Result ?? current.Result,
            Delivery = Link(change.Delivery, current.Delivery), Parent = Link(change.Parent, current.Parent),
            DependsOn = change.DependsOn?.Distinct().ToArray() ?? current.DependsOn
        };
        if (saved.Status is not ("todo" or "in_progress" or "blocked" or "done" or "cancelled"))
            return (null, "Use todo, in_progress, blocked, done or cancelled.");
        if (saved.Delivery is not null && !board.Deliveries.Any(delivery => delivery.Id == saved.Delivery))
            return (null, "Unknown delivery. Use its D id.");
        if ((change.Parent is not null || change.DependsOn is not null) && !LinksHold(board.WorkItems, saved))
            return (null, "Links must name existing work items and can't form a cycle.");

        var report = $"Saved {saved.Id}: {saved.Title} ({saved.Status}).";
        if (!creates)
        {
            if (change.DependsOn is not null && (current.DependsOn ?? []).SequenceEqual(saved.DependsOn ?? []))
                saved = saved with { DependsOn = current.DependsOn };
            if (saved == current)
                return (board, report);
            if (leads)
                NoteAssignmentChange(current, saved);
        }
        return (board with { WorkItems = Replace(board.WorkItems, current, saved) }, report);

        static string? Link(string? value, string? current) => value is "" ? null : value ?? current;
    }

    // Everything a work item leads to exists, and none of it leads back to the item.
    private static bool LinksHold(List<FactoryWorkItem> items, FactoryWorkItem saved)
    {
        var byId = items.ToDictionary(static item => item.Id);
        var seen = new HashSet<string>();
        var pending = new Stack<string>(Links(saved));
        while (pending.TryPop(out var id))
        {
            if (id == saved.Id || !byId.TryGetValue(id, out var linked))
                return false;
            if (!seen.Add(id))
                continue;
            foreach (var next in Links(linked))
                pending.Push(next);
        }
        return true;

        static IEnumerable<string> Links(FactoryWorkItem item)
            => item.Parent is null ? item.DependsOn ?? [] : [item.Parent, .. item.DependsOn ?? []];
    }

    private static List<T> Replace<T>(List<T> records, T current, T saved) where T : class
    {
        var next = new List<T>(records);
        var index = next.IndexOf(current);
        if (index < 0)
            next.Add(saved);
        else
            next[index] = saved;
        return next;
    }

    private async Task SaveAsync(Chat manager)
    {
        RefreshPage(manager);
        if (_store.Data.Settings.AutoSaveChats)
            await _store.SaveChatAsync(manager);
    }

    /// <summary>Whether the Factory is past agreeing on its plan: it has a team, or work on it has begun.</summary>
    public bool HasStarted(Chat manager) => Workers(manager).Any() || _store.GetFactory(manager) is { } board
        && (board.Deliveries.Exists(static delivery => delivery.Status is "in_progress" or "delivered")
            || board.WorkItems.Exists(static item => item.Status is not ("todo" or "cancelled")));

    /// <summary>
    /// Where the Factory stands at the start of a turn. Findings must not push out constraints or decisions.
    /// </summary>
    public string DescribeForPrompt(Chat caller)
    {
        if (Manager(caller) is not { } manager || _store.GetFactory(manager) is not { } board)
            return "";
        var guidance = caller != manager || HasStarted(manager) ? Array.Empty<string>()
            : ["Nothing has started. Agree on the plan with the user first: until they say yes to it, only look, ask and plan. Then hand the work to workers where you can."];
        const int workLimit = 8, decisionLimit = 5;
        var open = board.WorkItems.Where(item => item.IsOpen && (caller == manager || item.Owner == caller.Id)).ToArray();
        var current = board.CurrentDecisions.ToArray();
        var work = open.Reverse().OrderBy(static item => item.Status switch { "blocked" => 0, "in_progress" => 1, _ => 2 })
            .Take(workLimit).Select(static item => $"{item.Id} {item.Status}: {Brief(item.Title, 180)}");
        var decisions = current.Reverse().OrderBy(static d => d.Kind switch { "constraint" => 0, "decision" => 1, _ => 2 })
            .Take(decisionLimit).Select(static d => $"{d.Id} {d.Kind}: {Brief(d.Title, 180)}");
        if (open.Length > workLimit)
            work = work.Append($"{open.Length - workLimit} more open items: read_factory section work_items{(caller == manager ? "" : ", owner me")}.");
        if (current.Length > decisionLimit)
            decisions = decisions.Append($"{current.Length - decisionLimit} more current entries: read_factory section decisions.");
        return $"""


            --- Factory (as it stands now; read_factory has everything) ---
            Manager: {manager.Id}. You: {caller.Id}. Goal: {Brief(board.Goal, 1200)}
            {string.Join('\n', [.. guidance, .. work, .. decisions])}
            """.TrimEnd();
    }

    /// <summary>What a work item or delivery is called, by its id.</summary>
    public string? TitleOf(Chat manager, string? id)
    {
        var plan = _store.GetFactory(manager);
        return plan?.WorkItems.Find(item => item.Id == id)?.Title ?? plan?.Deliveries.Find(delivery => delivery.Id == id)?.Title;
    }

    private static string Brief(string text, int limit, string more = "…") => text.Length > limit ? text[..limit] + more : text;
}
