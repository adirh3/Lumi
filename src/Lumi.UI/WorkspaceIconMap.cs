using Avalonia.Media;

namespace Lumi.ViewModels;

/// <summary>Which of <see cref="WorkspaceIcons"/> each of the Workspace's kinds and activities wears.</summary>
public static class WorkspaceIconMap
{
    public static Geometry For(WorkspaceCategory category) => category switch
    {
        WorkspaceCategory.Plan => WorkspaceIcons.Plan,
        WorkspaceCategory.Agents => WorkspaceIcons.Agents,
        WorkspaceCategory.Jobs => WorkspaceIcons.Clock,
        WorkspaceCategory.Changes => WorkspaceIcons.Changes,
        WorkspaceCategory.Files => WorkspaceIcons.Files,
        WorkspaceCategory.Edits => WorkspaceIcons.Edits,
        WorkspaceCategory.Skills => WorkspaceIcons.Skills,
        WorkspaceCategory.Links => WorkspaceIcons.Links,
        WorkspaceCategory.Sources => WorkspaceIcons.Sources,
        WorkspaceCategory.Messages => WorkspaceIcons.Messages,
        WorkspaceCategory.Activity => WorkspaceIcons.Activity,
        WorkspaceCategory.Browser => WorkspaceIcons.Browser,
        WorkspaceCategory.Desktop => WorkspaceIcons.Desktop,
        WorkspaceCategory.Apps => WorkspaceIcons.Apps,
        _ => WorkspaceIcons.Workspace,
    };

    public static Geometry For(WorkspaceActivityKind kind) => kind switch
    {
        WorkspaceActivityKind.Intent => WorkspaceIcons.Intent,
        WorkspaceActivityKind.Search => WorkspaceIcons.Search,
        WorkspaceActivityKind.Subagent => WorkspaceIcons.Agents,
        WorkspaceActivityKind.Question => WorkspaceIcons.Question,
        WorkspaceActivityKind.Error => WorkspaceIcons.Error,
        _ => WorkspaceIcons.Activity,
    };
}
