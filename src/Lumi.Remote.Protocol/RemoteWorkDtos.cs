using System.Text.Json.Serialization;

namespace Lumi.Remote.Protocol;

/// <summary>
/// A piece of Lumi's work as the desktop's transcript shows it: its reasoning, one step, or steps taken
/// together. The grouping, words and icons are what the desktop's own transcript made of the same messages,
/// so a phone draws the same card. What a card holds is read when it is opened
/// (<see cref="RemoteActivityDetails.Steps"/>, <see cref="RemoteActivityDetails.Text"/>).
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
    /// <summary>A step failed, whether or not others are still at work.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasFailures { get; set; }
    /// <summary>How far along a group is, in percent. Null when unknown.</summary>
    public double? Progress { get; set; }

    /// <summary>
    /// The steps a group at work is taking now (at most three), or the only step of a card in view, so it opens at
    /// once. A finished one leaves out what the card already says: its name, detail and icon.
    /// </summary>
    public List<RemoteWorkStep>? Steps { get; set; }
    /// <summary>"+2 more running", when more steps are at work than <see cref="Steps"/> lists.</summary>
    public string? MoreRunning { get; set; }
    /// <summary>The plan a group at work follows: the steps around the current one.</summary>
    public List<RemotePlanStep>? Plan { get; set; }

    /// <summary>
    /// Changes whenever what the card holds does, so an open card reads it again. Zero once its turn ended.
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

    /// <summary>The steps of a plan. Null for any other step.</summary>
    public List<RemotePlanStep>? Plan { get; set; }

    /// <summary>Some of what the step was given or reported was left out; reading it alone brings that.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasMore { get; set; }
}

public sealed class RemotePlanStep
{
    public string Title { get; set; } = "";
    /// <summary>done | current | failed | blocked. Null for a step still to come.</summary>
    public string? State { get; set; }
}

/// <summary>
/// The desktop's history row over earlier work, "Worked for 2m 14s · 1 failed". It covers the rows that name
/// it (<see cref="RemoteTranscriptItem.FoldId"/>).
/// </summary>
public sealed class RemoteWorkFold
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasFailures { get; set; }
}
