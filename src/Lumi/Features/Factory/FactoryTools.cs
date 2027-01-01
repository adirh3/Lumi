using System.Text.Json;
using Avalonia.Threading;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using Microsoft.Copilot;
using Microsoft.Extensions.AI;

namespace Lumi.Features.Factory;

/// <summary>Each role gets its own callable operations. FactoryService checks the live team again at invocation.</summary>
internal sealed class FactoryTools(FactoryService factory, Chat chat)
{
    public const string Read = "read_factory";
    public const string Work = "save_factory_work_item";
    public const string Decision = "record_factory_decision";
    public const string Goal = "set_factory_goal";
    public const string Delivery = "save_factory_delivery";

    public static bool IsPlanEdit(string name) => name is Work or Decision or Goal or Delivery;

    internal static readonly ChatToolInfo[] Metadata =
    [
        new(Read, "🗂", TranscriptIcons.Plan, static () => Loc.Factory_Reading, SkipsApproval: true),
        Edit(Work), Edit(Decision), Edit(Goal), Edit(Delivery)
    ];

    private static ChatToolInfo Edit(string name) => new(name, "🗂", TranscriptIcons.Plan, static () => Loc.Factory_Updating,
        static args => ToolDisplayHelper.ExtractJsonField(args, "title") ?? ToolDisplayHelper.ExtractJsonField(args, "id"),
        SkipsApproval: true);

    private const string ReadHelp = "Read the shared plan. Narrow a section by id, words in query, or for work items an owner (me, manager, a title or chat id). offset continues a long list.";
    private const string WorkHelp = "Give a title to create, or a W id to update. Omitted fields stay unchanged. Link to a delivery (D id), parent (W id) or dependsOn (W ids). Empty delivery or parent clears it. Put evidence in result.";
    private const string DecisionHelp = "Record a lasting choice or lesson in the shared plan. Put the choice in title and the reason in details.";
    private const string ChatHelp = "List the team or check status by identifier (title or chat id). Queue a message for the next turn, immediately if idle. Steer a worker's current reply. Replies aren't forwarded.";

    public IEnumerable<AIFunction> ForWorker()
    {
        yield return Tool(Read, ReadHelp, ReadPlan, "section", ["overview", "goal", "workers", "work_items", "decisions", "deliveries"]);
        yield return WorkTool("Track your own work. ", SaveMyWork);
        yield return Tool(Decision, DecisionHelp + " To revise one of your earlier decisions, put its K id in replaces.",
            RecordDecision, "kind", ["decision", "finding", "assumption", "reference"]);
        yield return Tool("manage_chats", ChatHelp + " To report to the manager, queue a message with identifier manager.",
            ContactTeammate, "action", ["list", "status", "queue", "steer"]);
    }

    public IEnumerable<AIFunction> ForManager()
    {
        yield return Tool(Read, ReadHelp + " The updates section shows waiting worker reports without consuming them.",
            ReadPlan, "section", ["overview", "goal", "workers", "work_items", "decisions", "deliveries", "updates"]);
        yield return WorkTool("Assign work with owner (me, a worker's title or chat id). The owner sees it with the next message. ", SaveTeamWork);
        yield return Tool(Decision, DecisionHelp + " To revise an earlier decision, put its K id in replaces.",
            RecordDecision, "kind", ["decision", "finding", "assumption", "reference", "constraint"]);
        yield return Tool(Goal, "Set the lasting outcome the user wants in one short sentence.",
            (string goal) => Change(new("update", "goal", Details: goal)));
        yield return Tool(Delivery,
            "Plan a delivery with a title or update one by D id. To deliver, set status to delivered, result to what the user got, and files to any finished files' full paths.",
            (string? id = null, string? title = null, string? details = null, string? status = null, string? result = null, string[]? files = null) =>
                Change(new(id is null ? "create" : "update", "delivery", id, title, details, Status: status, Result: result, Files: files)),
            "status", ["planned", "in_progress", "delivered", "cancelled"]);
        yield return Tool("manage_chats", ChatHelp + " Create a chat with a title and optional standing instructions. Omit message to start it later. Stop ends a running reply.",
            ManageTeam, "action", ["list", "status", "queue", "steer", "create", "stop"]);
    }

    private async Task<string> ReadPlan(string section = "overview", string? id = null, string? owner = null, string? query = null, int offset = 0)
        => await Dispatcher.UIThread.InvokeAsync(() => factory.Read(chat, section, id, owner, query, offset));

    private Task<string> Change(FactoryChange change) => Dispatcher.UIThread.InvokeAsync(() => factory.ManageAsync(chat, change));

    private Task<string> RecordDecision(string title, string? details = null, string kind = "decision", string? replaces = null)
        => Change(new("create", "decision", Title: title, Details: details, Kind: kind, Replaces: replaces));

    private Task<string> SaveMyWork(string? id = null, string? title = null, string? details = null, string? status = null,
        string? result = null, string? delivery = null, string? parent = null, string[]? dependsOn = null)
        => SaveTeamWork(id, title, details, status, result, delivery, parent, dependsOn);

    private Task<string> SaveTeamWork(string? id = null, string? title = null, string? details = null, string? status = null,
        string? result = null, string? delivery = null, string? parent = null, string[]? dependsOn = null, string? owner = null)
        => Change(new(id is null ? "create" : "update", "work_item", id, title, details, owner, status, result, delivery, parent, dependsOn));

    private Task<string> ContactTeammate(string action, string? identifier = null, string? message = null, CancellationToken cancellationToken = default)
        => ManageTeam(action, identifier, message, cancellationToken: cancellationToken);

    private Task<string> ManageTeam(string action, string? identifier = null, string? message = null, string? title = null, string? instructions = null,
        string? agent = null, string[]? skills = null, string? model = null, string? reasoningEffort = null, bool worktree = false,
        CancellationToken cancellationToken = default)
        => Dispatcher.UIThread.InvokeAsync(() => factory.ManageTeamAsync(
            chat, action, identifier, message, title, instructions, agent, skills, model, reasoningEffort, worktree, cancellationToken));

    private static AIFunction WorkTool(string scope, Delegate run) =>
        Tool(Work, scope + WorkHelp, run, "status", ["todo", "in_progress", "blocked", "done", "cancelled"]);

    private static AIFunction Tool(string name, string description, Delegate run, string? parameter = null, string[]? choices = null)
        => AIFunctionFactory.Create(run, new AIFunctionFactoryOptions
        {
            Name = name,
            Description = description,
            // The team works and reports through these, so a model must never have to look them up first.
            AdditionalProperties = new Dictionary<string, object?> { ["defer"] = CopilotToolDefer.Never },
            SerializerOptions = AppDataJsonContext.Default.Options,
            JsonSchemaCreateOptions = new()
            {
                TransformOptions = new()
                {
                    TransformSchemaNode = (context, node) =>
                    {
                        if (choices is not null && context.PropertyName == parameter)
                            node["enum"] = JsonSerializer.SerializeToNode(choices, AppDataJsonContext.Default.StringArray);
                        return node;
                    }
                }
            }
        });
}
