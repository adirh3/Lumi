using System.Text.Json.Serialization;

namespace Lumi.Remote.Protocol;

/// <summary>
/// A piece of Lumi's work as the desktop's transcript shows it: its reasoning, one step, or steps taken
/// together. The grouping, words and icons are what the desktop's own transcript made of the same messages,
/// so a phone draws the same card. What a card holds is read when it is opened (<see cref="RemoteActivityDetails"/>).
/// </summary>
public sealed class RemoteWorkCard
{
    public string Id { get; set; } = "";
    /// <summary>One of <see cref="RemoteProtocol.WorkCardKinds"/>.</summary>
    public string Kind { get; set; } = RemoteProtocol.WorkCardKinds.Group;
    /// <summary>What the card is called. Null for reasoning, which each app names in its own language.</summary>
    public string? Label { get; set; }
    public string? Meta { get; set; }
    public string? Icon { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsActive { get; set; }
    /// <summary>
    /// The PC's own transcript has it open by itself: a thought while it is written, a command left running or a fold
    /// showing a live plan. Another desktop opens it too; a phone leaves that to the user.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsOpen { get; set; }
    /// <summary>A step failed, whether or not others are still at work.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasFailures { get; set; }
    /// <summary>How far along a group is, in percent. Null when unknown.</summary>
    public double? Progress { get; set; }

    /// <summary>
    /// The steps a group at work is taking now (at most three), or the step that stands as its own row while it is at
    /// work. A finished card says only what it is called.
    /// </summary>
    public List<RemoteWorkStep>? Steps { get; set; }
    /// <summary>"+2 more running", when more steps are at work than <see cref="Steps"/> lists.</summary>
    public string? MoreRunning { get; set; }
    /// <summary>The plan a group at work follows: the steps around the current one.</summary>
    public List<RemotePlanStep>? Plan { get; set; }

    /// <summary>Who works on it: the one agent of an <c>agent</c> card, or all those of an <c>agents</c> card.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<RemoteAgentRun>? Agents { get; set; }
    /// <summary>The chat a <c>chat</c> chip opens.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ChatId { get; set; }

    /// <summary>The file a finished step edited, whose <see cref="RemoteActivityDetails.Diff"/> can be read.</summary>
    public string? EditedFile { get; set; }

    /// <summary>
    /// Changes whenever what the card holds does, so an open card reads it again. Not with the text of a thought being
    /// written or a command still running, which is streamed instead (<see cref="RemoteEventSubscription.OpenWork"/>).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long DetailVersion { get; set; }
}

/// <summary>One step of a card, as its row shows it.</summary>
public sealed class RemoteWorkStep
{
    public string Id { get; set; } = "";
    /// <summary>What it did: "Reading file", or the purpose Lumi gave a command.</summary>
    public string? Name { get; set; }
    /// <summary>What it worked on: the file, query or page.</summary>
    public string? Detail { get; set; }
    public string? Icon { get; set; }
    /// <summary>InProgress | Failed | Stopped. Null once it completed.</summary>
    public string? Status { get; set; }
    public double? DurationMs { get; set; }
    /// <summary>When it started, while it is still at work.</summary>
    public DateTimeOffset? StartedAt { get; set; }
    /// <summary>A quick read or search, drawn a little tighter so a run of them stays short.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsCompact { get; set; }

    /// <summary>What it was given, as <c>**Key:** value</c> lines or markdown.</summary>
    public string? Parameters { get; set; }
    /// <summary>What it reported beyond its detail, such as an error.</summary>
    public string? Result { get; set; }

    /// <summary>The command line of a command, which opens onto its console. Null for any other step.</summary>
    public string? Command { get; set; }
    public string? Output { get; set; }
    /// <summary>The call returned, but the command it started still runs.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsInBackground { get; set; }
    /// <summary>As <see cref="RemoteWorkCard.IsOpen"/>, for a command in a card of several steps.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsOpen { get; set; }

    /// <summary>As <see cref="RemoteWorkCard.EditedFile"/>.</summary>
    public string? EditedFile { get; set; }

    /// <summary>The steps of a plan. Null for any other step.</summary>
    public List<RemotePlanStep>? Plan { get; set; }

    /// <summary>For an agent read whole, how it stands by then.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RemoteAgentRun? Agent { get; set; }

    /// <summary>Some of what the step was given or reported was left out; reading it alone brings that.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasMore { get; set; }
}

/// <summary>An agent Lumi gave part of the work, as its line shows it. What it was asked and what it answered is read by its id.</summary>
public sealed class RemoteAgentRun
{
    public string Id { get; set; } = "";
    /// <summary>What kind of agent: "Code review".</summary>
    public string Name { get; set; } = "";
    /// <summary>What it works on.</summary>
    public string Title { get; set; } = "";
    /// <summary>The letter and the chart colour (from 1) that stand for its kind.</summary>
    public string Initial { get; set; } = "";
    public int Accent { get; set; } = 1;
    /// <summary>InProgress | Failed | Stopped. Null once it completed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Status { get; set; }
    public string StatusText { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? DurationMs { get; set; }
    /// <summary>When it started, while it is still at work.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? StartedAt { get; set; }

    /// <summary>
    /// The message that gave it the work, what it is doing right now and how far it got, in percent. Only in a chat's
    /// <see cref="RemoteWorkspace"/>, whose agents need not be among the rows a phone has.
    /// </summary>
    public Guid? MessageId { get; set; }
    public string? Activity { get; set; }
    public double? Progress { get; set; }

    /// <summary>The model it runs on. Only in a Workspace, or with a run that is read whole.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; set; }
    /// <summary>Its size and start ("2 steps · Started 10:03"). Only with a run that is read whole.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Facts { get; set; }
}

/// <summary>What a step, or a whole turn, changed in a file.</summary>
public sealed class RemoteFileDiff
{
    public string Path { get; set; } = "";
    /// <summary>As <see cref="RemoteFileChange.Operation"/>.</summary>
    public string Operation { get; set; } = "Modified";
    /// <summary>The diff to draw, or in words why there is none.</summary>
    public string UnifiedDiff { get; set; } = "";
    /// <summary>This is only the beginning of it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsTruncated { get; set; }
}

public sealed class RemotePlanStep
{
    public string Title { get; set; } = "";
    /// <summary>done | current | failed | blocked. Null for a step still to come.</summary>
    public string? State { get; set; }
}
