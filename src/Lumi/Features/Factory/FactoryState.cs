using System.Text.Json.Serialization;

namespace Lumi.Features.Factory;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(FactoryState))]
[JsonSerializable(typeof(Guid[]))]
internal partial class FactoryJson : JsonSerializerContext;

/// <summary>
/// The plan belongs to one manager chat. Each edit replaces it whole (<see cref="FactoryService"/>).
/// </summary>
public sealed record FactoryState(string Goal)
{
    /// <summary>Stored separately from the plan so identifying a worker never needs to read the plan.</summary>
    [JsonIgnore]
    public Guid[] WorkerIds { get; init; } = [];

    /// <summary>Which pauses the manager can cancel. Resuming a worker releases it from that pause.</summary>
    [JsonInclude]
    internal Guid[]? PausedWorkers { get; init; }

    public List<FactoryWorkItem> WorkItems { get; init; } = [];
    public List<FactoryDecision> Decisions { get; init; } = [];
    public List<FactoryDelivery> Deliveries { get; init; } = [];

    /// <summary>The decisions no newer one replaced.</summary>
    [JsonIgnore]
    public IEnumerable<FactoryDecision> CurrentDecisions
        => Decisions.Where(decision => !Decisions.Any(newer => newer.Replaces == decision.Id));

    internal FactoryState WithoutWorker(Guid workerId, Guid managerId) => this with
    {
        WorkerIds = Array.FindAll(WorkerIds, id => id != workerId),
        PausedWorkers = PausedWorkers?.Where(id => id != workerId).ToArray(),
        WorkItems = WorkItems.ConvertAll(item => item.Owner == workerId && item.IsOpen ? item with { Owner = managerId } : item)
    };
}

/// <summary>A piece of work and the chat that owns it. Status: todo, in_progress, blocked, done or cancelled.</summary>
public sealed record FactoryWorkItem(string Id, string Title, string? Details, Guid Owner, string Status,
    string? Delivery, string? Parent, string[]? DependsOn, string? Result)
{
    [JsonIgnore]
    public bool IsOpen => Status is not ("done" or "cancelled");
}

/// <summary>
/// Something settled or learned, and by whom. Kind: decision, constraint, finding, assumption or reference. One that no
/// longer holds is replaced by a newer one, never edited.
/// </summary>
public sealed record FactoryDecision(string Id, string Title, string? Details, string Kind, Guid Author,
    string? Replaces);

/// <summary>Something the user gets, in the order they get it. Status: planned, in_progress, delivered or cancelled.</summary>
public sealed record FactoryDelivery(string Id, string Title, string? Details, string Status, string? Result,
    string[]? Files);
