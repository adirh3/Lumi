using System.Text.Json.Serialization;

namespace Lumi.Remote.Protocol;

/// <summary>
/// What a chat's header and its Workspace open, one part at a time and only while it is open
/// (<see cref="RemoteProtocol.Routes.ChatDetails"/>). These are facts: each app puts them in its own words.
/// </summary>
public sealed class RemoteChatDetails
{
    public const string FactsPart = "facts";
    public const string ContextPart = "context";
    public const string RunningPart = "running";
    public const string CheckoutPart = "checkout";
    public const string WorkspacePart = "workspace";
    public const string StrategyPart = "strategy";
    public const string EditPart = "edit";
    public const string SkillPart = "skill";

    public Guid ChatId { get; set; }

    public RemoteChatFacts? Facts { get; set; }

    public RemoteContextWindow? Context { get; set; }

    public List<RemoteRunningTask>? Running { get; set; }

    /// <summary>With what runs: why there is nothing to list, or why a command still runs after a stop.</summary>
    public string? RunningNotice { get; set; }

    public RemoteCheckout? Checkout { get; set; }

    public RemoteWorkspace? Workspace { get; set; }
    public RemoteStrategyPage? Strategy { get; set; }

    /// <summary>What changed in one of the Workspace's edits, and the instructions of one of its skills.</summary>
    public RemoteFileDiff? Edit { get; set; }
    public string? Skill { get; set; }
}

/// <summary>When a chat started, how long it is and how many files it holds.</summary>
public sealed record RemoteChatFacts(DateTimeOffset CreatedAt, int MessageCount, int FileCount);

/// <summary>What fills a chat's context window. Its parts are zero until the chat's session told them.</summary>
public sealed class RemoteContextWindow
{
    public long CurrentTokens { get; set; }
    public long TokenLimit { get; set; }

    /// <summary>The chat is compacted by itself once it holds this much. Zero while unknown.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long CompactionThreshold { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long InstructionTokens { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long ConversationTokens { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long ToolTokens { get; set; }

    public string? Model { get; set; }

    /// <summary>The PC still reads it, or compacts the chat: ask again for the outcome.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsBusy { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanRefresh { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanCompact { get; set; }

    public string? Error { get; set; }

    /// <summary>What the last compaction achieved, as the PC says it.</summary>
    public string? LastCompaction { get; set; }
}

/// <summary>
/// What runs in a chat, as its header's pill sums it up. It comes with the chat's status and only while something runs;
/// what each is doing is read when the pill's card opens.
/// </summary>
/// <param name="TaskCount">Everything that still runs once Lumi is ready. Zero until the PC has listed it.</param>
/// <param name="AgentCount">The agents at work.</param>
/// <param name="HasCommands">A command runs in the background.</param>
/// <param name="Faces">The first few agents.</param>
public sealed record RemoteRunningSummary(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int TaskCount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int AgentCount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool HasCommands,
    List<RemoteAgentFace>? Faces);

/// <summary>The letter and the chart colour (from 1) that stand for an agent.</summary>
public sealed record RemoteAgentFace(string Initial, int Accent);

[JsonConverter(typeof(JsonStringEnumConverter<RemoteRunningKind>))]
public enum RemoteRunningKind { Command, Agent, Task }

/// <summary>A command, an agent or another task that still runs, and what it is doing right now.</summary>
public sealed class RemoteRunningTask
{
    public string Id { get; set; } = "";
    public RemoteRunningKind Kind { get; set; }
    public string Title { get; set; } = "";
    /// <summary>Who runs it: the agent's name, or the kind of task.</summary>
    public string Owner { get; set; } = "";
    public string Initial { get; set; } = "";
    public int Accent { get; set; } = 1;
    /// <summary>The command line, the agent's model, or more about the task.</summary>
    public string? Detail { get; set; }
    public string? Activity { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    /// <summary>In percent, when the task reports it.</summary>
    public double? Progress { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasOutput { get; set; }
    /// <summary>Its newest lines, only for a task the phone shows open.</summary>
    public string? Output { get; set; }
    /// <summary>The line this agent has in the chat, which opens its work.</summary>
    public RemoteAgentRun? Agent { get; set; }
}

/// <summary>How a chat whose work stopped short stands: held by Pause, or with a reply that broke off.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<RemoteContinuation>))]
public enum RemoteContinuation { None, Pausing, Paused, Interrupted, Resuming }

/// <summary>Where a chat works on the PC, and what changed there since the last commit.</summary>
public sealed class RemoteCheckout
{
    public string? Branch { get; set; }
    public string? Folder { get; set; }
    public string? Path { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsWorktree { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int ChangedFiles { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int LinesAdded { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int LinesRemoved { get; set; }
}