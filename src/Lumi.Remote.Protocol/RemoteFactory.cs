namespace Lumi.Remote.Protocol;

/// <summary>A chat's initial on a tint of its colour.</summary>
public record ChatBadge(string Letter, int Hue);

/// <summary>What a chat's header shows without opening the page. Only the Workspace card needs the goal.</summary>
public sealed record RemoteStrategyHeader(string Id, Guid Key, int WorkingCount, bool NeedsUser, List<ChatBadge> WorkingFaces,
    bool NeedsResume = false, bool IsPaused = false, string? Goal = null);

/// <summary>Only while looking at the page. A worker's next step needn't send the plan again.</summary>
public sealed record RemoteStrategyPage(RemoteStrategyHeader Header, string Version, RemoteFactoryTeam? Team,
    RemoteFactoryPlan? Plan, bool IsTruncated);

public sealed record RemoteFactoryTeam(bool CanResume, bool ShowPauseControl, string? PauseError, List<RemoteFactoryWorker> Workers);

public sealed record RemoteFactoryWorker(Guid Id, ChatBadge Face, string Title, string State, string? Step, bool NeedsResume = false);

/// <summary>Only the plan as displayed, never the internal instructions, replaced decisions or local paths.</summary>
public sealed record RemoteFactoryPlan(string Goal, bool HasStarted, List<RemoteFactoryDelivery> Deliveries,
    List<RemoteFactoryWork> OtherWork, List<RemoteFactoryDecision> Decisions);

public sealed record RemoteFactoryDelivery(string Id, string Title, string Status, string? Text,
    List<RemoteFactoryWork> Work, List<RemoteAttachment> Files);

public sealed record RemoteFactoryWork(string Id, string Title, string Status, Guid Owner, ChatBadge? Face);

public sealed record RemoteFactoryDecision(string Id, string Title, ChatBadge? Face);
