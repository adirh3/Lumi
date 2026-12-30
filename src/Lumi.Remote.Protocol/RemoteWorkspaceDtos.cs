using System.Text.Json.Serialization;

namespace Lumi.Remote.Protocol;

/// <summary>
/// What a chat's Workspace lists, as on the PC, each kind newest first. A list the device already has (<see cref="Version"/>)
/// is null. One row beyond <see cref="RowLimit"/> indicates that there are more.
/// </summary>
public sealed class RemoteWorkspace
{
    /// <summary>What the lists hold. Asked for again with it (<c>known=</c>), only those that changed since come.</summary>
    public string Version { get; set; } = "";

    /// <summary>Fewer rows fit when the lists together would exceed the chat details byte limit.</summary>
    public int RowLimit { get; set; } = RemoteProtocol.WorkspaceRowLimit;

    /// <summary>Something in it is at work, or the PC still reads the chat: it changes again soon.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsLive { get; set; }

    /// <summary>
    /// The chat's plan, empty when it has none. Its status tells it too (<see cref="RemoteChatStatus.PlanContent"/>), but not to
    /// a phone whose Workspace covers the chat.
    /// </summary>
    public string? Plan { get; set; }

    /// <summary>The same goes for <see cref="RemoteChatStatus.HasBrowser"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasBrowser { get; set; }

    /// <summary>The card leading to this chat's shared page, or null once it leaves.</summary>
    public RemoteStrategyHeader? Strategy { get; set; }

    /// <summary>The agents, those at work first, and their count as the PC puts it: "2 of 12 running".</summary>
    public List<RemoteAgentRun>? Agents { get; set; }
    public string? AgentsSummary { get; set; }

    public List<RemoteWorkspaceJob>? Jobs { get; set; }

    /// <summary>What changed in the repository since the last commit. No files where nothing did, or where there is none.</summary>
    public RemoteGitChanges? Git { get; set; }

    public List<RemoteAttachment>? Files { get; set; }

    /// <summary>The files Lumi changed, each with its <see cref="RemoteFileChange.Id"/>.</summary>
    public List<RemoteFileChange>? Edits { get; set; }

    public List<RemoteMessageSkill>? Skills { get; set; }
    public List<RemoteSource>? Links { get; set; }
    public List<RemoteSource>? Sources { get; set; }
    public List<RemoteWorkspaceMessage>? Messages { get; set; }
    public List<RemoteWorkspaceActivity>? Activity { get; set; }
}

/// <summary>A job attached to the chat.</summary>
/// <param name="Meta">How it stands and when it runs, as the PC says it.</param>
/// <param name="IsActive">It runs, or will.</param>
public sealed record RemoteWorkspaceJob(
    Guid Id,
    string Name,
    string? Description,
    string? Meta,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IsRunning,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IsFailed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IsActive);

/// <summary>A message of the user's, or of another chat's.</summary>
/// <param name="Number">Its place among them, from 1.</param>
/// <param name="Text">How it begins, on one line. Null for one that is only files.</param>
/// <param name="Author">Who it says it is from.</param>
public sealed record RemoteWorkspaceMessage(
    Guid Id,
    int Number,
    string? Text,
    DateTimeOffset? SentAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int FileCount = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int SkillCount = 0,
    string? Author = null);

/// <summary>A step worth finding again: what Lumi set out to do, searched for, handed on or asked, and what went wrong.</summary>
/// <param name="MessageId">The message to locate: the step itself or the launch of its owning agent.</param>
/// <param name="Kind">Intent, Search, Subagent, Question or Error.</param>
public sealed record RemoteWorkspaceActivity(Guid MessageId, string Kind, string Title);
