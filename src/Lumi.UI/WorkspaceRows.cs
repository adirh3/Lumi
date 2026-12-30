using Avalonia.Media;
using CommunityToolkit.Mvvm.Input;
using Lumi.Remote.Protocol;
using Lumi.UI;

namespace Lumi.ViewModels;

/// <summary>A row of the Workspace that leads to a place in the chat.</summary>
public abstract partial class WorkspaceJumpRow
{
    private readonly Action? _jump;

    /// <param name="jump">Shows it in the chat. Null when it can't be found there.</param>
    private protected WorkspaceJumpRow(Action? jump) => _jump = jump;

    public bool CanJump => _jump is not null;

    [RelayCommand]
    private void Jump() => _jump?.Invoke();
}

/// <summary>A single user prompt indexed in the Workspace so long chats can jump between asks.</summary>
public sealed class WorkspaceUserMessageItem(RemoteWorkspaceMessage message, Action? jump) : WorkspaceJumpRow(jump)
{
    private const int PreviewLimit = 150;

    public RemoteWorkspaceMessage Message => message;

    public string NumberLabel { get; } = $"#{message.Number}";

    public string Preview { get; } = message.Text
        ?? (message.FileCount == 0 ? UIText.Lookup("Workspace_EmptyMessage")
            : message.FileCount == 1 ? UIText.Lookup("Workspace_OneAttachedFile")
            : UIText.Format("Workspace_AttachedFiles", message.FileCount));

    public string MetaText { get; } = BuildMetaText(message);

    /// <summary>How a message begins, on one line. Null for one without words.</summary>
    public static string? BeginningOf(string? content)
    {
        var words = string.Join(' ', (content ?? "").Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
        return words.Length == 0 ? null : words.Length > PreviewLimit ? words[..PreviewLimit] + "…" : words;
    }

    private static string BuildMetaText(RemoteWorkspaceMessage message)
    {
        var parts = new List<string>();
        if (message.SentAt is { } sentAt)
            parts.Add(sentAt.ToString("HH:mm"));
        if (MessageWords.SentFrom(message.Author) is { } sender)
            parts.Add(sender);
        if (message.FileCount > 0)
            parts.Add(message.FileCount == 1 ? UIText.Lookup("Workspace_OneFile") : UIText.Format("Workspace_FileCount", message.FileCount));
        if (message.SkillCount > 0)
            parts.Add(message.SkillCount == 1 ? UIText.Lookup("Workspace_OneSkill") : UIText.Format("Workspace_SkillCount", message.SkillCount));

        return parts.Count > 0 ? string.Join(" · ", parts) : UIText.Lookup("Workspace_UserMessage");
    }
}

/// <summary>What kind of step an activity timeline row represents.</summary>
public enum WorkspaceActivityKind
{
    Intent,
    Search,
    Subagent,
    Question,
    Error,
}

/// <summary>
/// A single row in the Workspace activity timeline: a meaningful step Lumi took this chat
/// (stated an intent, ran a web search, delegated to a subagent, asked the user, or hit an error).
/// Every row can jump to the matching point in the transcript.
/// </summary>
public sealed class WorkspaceActivityItem(Guid messageId, WorkspaceActivityKind kind, string title, Action? jump) : WorkspaceJumpRow(jump)
{
    private Geometry? _kindGeometry;

    /// <summary>The original step, even when the transcript shows it on another row.</summary>
    public Guid MessageId => messageId;
    /// <summary>The run that owns this step, which may have started in an earlier exchange.</summary>
    public string? ParentToolCallId { get; init; }
    public WorkspaceActivityKind Kind => kind;
    public string Title { get; } = title.Trim();
    public string Subtitle { get; } = KindLabel(kind);

    /// <summary>Per-kind glyph. Icon and tile colors are applied in XAML via theme-token style
    /// classes (see WorkspaceOverview.axaml) so they track live theme switches; semantic color
    /// (accent / warning / danger) is reserved for the kinds that carry real meaning, so the
    /// timeline stays calm and professional rather than a rainbow of tiles.</summary>
    public Geometry KindGeometry => _kindGeometry ??= WorkspaceIconMap.For(Kind);

    public bool IsIntent => Kind == WorkspaceActivityKind.Intent;
    public bool IsQuestion => Kind == WorkspaceActivityKind.Question;
    public bool IsError => Kind == WorkspaceActivityKind.Error;

    private static string KindLabel(WorkspaceActivityKind kind) => kind switch
    {
        WorkspaceActivityKind.Intent => UIText.Lookup("Workspace_ActivityIntent"),
        WorkspaceActivityKind.Search => UIText.Lookup("Workspace_ActivitySearch"),
        WorkspaceActivityKind.Subagent => UIText.Lookup("Workspace_ActivitySubagent"),
        WorkspaceActivityKind.Question => UIText.Lookup("Workspace_ActivityQuestion"),
        WorkspaceActivityKind.Error => UIText.Lookup("Workspace_ActivityError"),
        _ => "",
    };
}
