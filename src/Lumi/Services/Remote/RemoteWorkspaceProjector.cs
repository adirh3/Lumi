using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.ViewModels;

namespace Lumi.Services.Remote;

/// <summary>The strategy owns what its page can show and which files it offers to this chat.</summary>
internal interface IRemoteWorkspacePage
{
    RemoteStrategyHeader Header(bool overview = false);
    RemoteStrategyPage ReadPage(string? known);
    string? FindFile(Guid id);
}

/// <summary>
/// A chat's Workspace for another device: the rows this PC's own overview lists (<see cref="WorkspaceOverviewViewModel"/>),
/// from the surface that has the chat. So both list the same things, in the same order.
/// </summary>
internal static class RemoteWorkspaceProjector
{
    public static IRemoteWorkspacePage? PageFor(ChatViewModel surface, Chat chat) =>
        surface.Strategies?.Configuration(chat)?.Workspace?.Invoke() as IRemoteWorkspacePage;

    public static RemoteWorkspace Describe(ChatViewModel surface, RemoteGitScope scope)
    {
        var overview = surface.Workspace;
        Dictionary<string, Guid>? runs = null;
        return new RemoteWorkspace
        {
            IsLive = surface.IsBusy || surface.HasBackgroundActivity || surface.IsFillingWorkspace
                || overview.Agents.IsLive || overview.Jobs.IsLive,
            Plan = RemoteProtocol.TruncateForMobile(surface.PlanContent, RemoteProtocol.MobilePlanTextLimit) ?? "",
            HasBrowser = surface.HasBrowserService(scope.ChatId),
            Strategy = (surface.StrategyPage as IRemoteWorkspacePage)?.Header(overview: true),
            Agents = Rows(overview.Agents.All.OfType<SubagentToolCallItem>(), ToRun),
            AgentsSummary = overview.AgentsSummary,
            Jobs = Rows(overview.Jobs.All.OfType<WorkspaceJobItem>(), static job => new RemoteWorkspaceJob(
                job.JobId, Clip(job.Name) ?? "", Clip(job.Description), Clip(job.MetaText), job.IsRunning, job.IsFailed, job.IsActiveTile)),
            Git = DescribeGit(overview, scope),
            Files = Rows(overview.Files.All.OfType<FileAttachmentItem>(), static file =>
                RemoteProjector.DeliveredFile(file.FilePath, file.MessageId, file.FileSize ?? "")),
            Edits = Rows(overview.Edits.All.OfType<FileChangeItem>(), edit => new RemoteFileChange
            {
                Id = IdOf(edit),
                Path = RemoteProjector.BuildDisplayFileChangePath(edit.FilePath, scope.Directory),
                FileName = edit.FileName,
                Operation = OperationOf(edit),
                LinesAdded = edit.LinesAdded,
                LinesRemoved = edit.LinesRemoved
            }),
            Skills = Rows(overview.Skills.All, static skill => new RemoteMessageSkill(skill.Name, Clip(skill.Description))),
            Links = Rows(overview.Links.All, ToSource),
            Sources = Rows(overview.Sources.All, ToSource),
            Messages = Rows(overview.Messages.All, static row => row.Message),
            Activity = Rows(overview.Activity.All, row =>
                new RemoteWorkspaceActivity(TargetOf(row), row.Kind.ToString(), Clip(row.Title) ?? ""))
        };

        // The device locates a row one exchange at a time. A background run can take a step several
        // exchanges after the one holding its card. My Lumi instead jumps to the next visible bubble.
        Guid TargetOf(WorkspaceActivityItem row)
        {
            if (row.ParentToolCallId is not { Length: > 0 } parent || surface.IsCompanionChat)
                return row.MessageId;
            if (runs is null)
            {
                runs = new(StringComparer.Ordinal);
                foreach (var run in overview.Agents.All.OfType<SubagentToolCallItem>())
                    if (run.ToolCallId is { Length: > 0 } call)
                        runs.TryAdd(call, run.MessageId);
            }
            return runs.GetValueOrDefault(parent, row.MessageId);
        }
    }

    /// <summary>Leaves out the lists a device has already, which it says with the version it got them with.</summary>
    public static RemoteWorkspace Since(string? known, RemoteWorkspace workspace)
    {
        var had = known?.Split('.') ?? [];
        // Count the same UTF-8 bytes we hash, including unchanged lists. A refresh and a fresh read must agree on
        // what fits. Keep whole rows (in particular whole URLs) and leave room for the envelope and version string.
        const int envelopeBytes = 1024;
        for (var limit = RemoteProtocol.WorkspaceRowLimit; limit > 0; limit /= 2)
        {
            var versions = new List<string>();
            var bytes = envelopeBytes + (workspace.Strategy is { } header
                ? JsonSerializer.SerializeToUtf8Bytes(header, RemoteJsonContext.Default.RemoteStrategyHeader).Length : 0);
            if (workspace.Git is { } git && git.Files.Count > limit)
            {
                git.Files.RemoveRange(limit, git.Files.Count - limit);
                git.IsTruncated = true;
            }
            var result = new RemoteWorkspace
            {
                RowLimit = limit, IsLive = workspace.IsLive, HasBrowser = workspace.HasBrowser,
                Strategy = workspace.Strategy,
                Plan = Changed(workspace.Plan),
                Agents = ChangedRows(workspace.Agents, workspace.AgentsSummary),
                Jobs = ChangedRows(workspace.Jobs),
                Git = Changed(workspace.Git),
                Files = ChangedRows(workspace.Files),
                Edits = ChangedRows(workspace.Edits),
                Skills = ChangedRows(workspace.Skills),
                Links = ChangedRows(workspace.Links),
                Sources = ChangedRows(workspace.Sources),
                Messages = ChangedRows(workspace.Messages),
                Activity = ChangedRows(workspace.Activity)
            };
            if (bytes <= RemoteProtocol.MaxChatDetailsJsonBytes)
            {
                result.Version = string.Join('.', versions);
                result.AgentsSummary = result.Agents is null ? null : workspace.AgentsSummary;
                return result;
            }

            List<T>? ChangedRows<T>(List<T>? rows, string? summary = null)
            {
                if (rows?.Count > limit + 1)
                    rows.RemoveRange(limit + 1, rows.Count - limit - 1);
                // The last row may have gone from visible to a marker without the list itself changing.
                return Changed(rows, rows?.Count > limit, summary);
            }

            T? Changed<T>(T? value, bool hasMore = false, string? summary = null) where T : class
            {
                var hash = new RemoteContentHash();
                var json = JsonSerializer.SerializeToUtf8Bytes(value, typeof(T), RemoteJsonContext.Default);
                bytes += json.Length;
                hash.Add(json);
                hash.Add(hasMore);
                if (summary is not null)
                {
                    var label = JsonSerializer.SerializeToUtf8Bytes(summary, RemoteJsonContext.Default.String);
                    bytes += label.Length;
                    hash.Add(label);
                }
                var version = RemoteContentHash.Format(hash.Value);
                versions.Add(version);
                return had.ElementAtOrDefault(versions.Count - 1) == version ? null : value;
            }
        }

        throw new InvalidDataException("The Workspace exceeds the chat details byte limit.");
    }

    /// <summary>What changed in one of the files Lumi edited, as its row opens it here. Null when it is no longer listed.</summary>
    public static async Task<RemoteFileDiff?> ReadEditAsync(
        ChatViewModel surface, string? workingDirectory, string? id, CancellationToken cancellationToken) =>
        surface.Workspace.Edits.All.OfType<FileChangeItem>().FirstOrDefault(edit => IdOf(edit) == id) is { } edit
            ? await Task.Run(() => RemoteWorkCards.DiffOf(
                RemoteProjector.BuildDisplayFileChangePath(edit.FilePath, workingDirectory), OperationOf(edit), edit.BuildDiff()), cancellationToken)
            : null;

    /// <summary>A skill's instructions, as its row opens them here. Null when it is no longer listed.</summary>
    public static string? ReadSkill(ChatViewModel surface, string? name) =>
        surface.Workspace.Skills.All.OfType<SkillChipItem>().FirstOrDefault(skill => skill.Name == name) is { } chip
            ? RemoteProtocol.TruncateForMobile(surface.ResolveSkillMarkdown(chip.Skill), RemoteProtocol.MobileAssistantTextLimit)
            : null;

    /// <summary>One row more than a device shows tells it that there are others.</summary>
    private static List<TRow> Rows<TItem, TRow>(IEnumerable<TItem> items, Func<TItem, TRow> project) =>
        items.Take(RemoteProtocol.WorkspaceRowLimit + 1).Select(project).ToList();

    private static RemoteAgentRun ToRun(SubagentToolCallItem agent)
    {
        var run = RemoteWorkCards.ToRun(agent);
        run.MessageId = agent.MessageId;
        run.Model = Clip(agent.ModelDisplayName);
        if (agent.IsActive)
        {
            run.Activity = Clip(agent.LatestActivityText);
            run.Progress = agent.ProgressValue >= 0 ? agent.ProgressValue : null;
        }

        return run;
    }

    private static RemoteGitChanges DescribeGit(WorkspaceOverviewViewModel overview, RemoteGitScope scope)
    {
        // The local chat can fall back to the project when a worktree disappears. Remote inspection never does.
        if (scope.Repository is null || overview.Git is not { } git || !ChatViewModel.PathsEqual(scope.Repository, git.RootPath))
            return new RemoteGitChanges();

        return new RemoteGitChanges
        {
            IsRepository = true,
            UsesWorktree = scope.UsesWorktree,
            Root = scope.Repository,
            Branch = git.BranchLabel,
            Files = overview.GitFiles.All.Take(RemoteProtocol.GitFileLimit)
                .Select(static file => RemoteGitChangesService.ToRemote(file.Change)).ToList(),
            IsTruncated = overview.GitFiles.TotalCount > RemoteProtocol.GitFileLimit
        };
    }

    private static RemoteSource ToSource(UI.IAnswerSource source) => new()
    {
        Title = Clip(source.Title) ?? "",
        Url = RemoteProtocol.TruncateForMobile(source.Url, RemoteProtocol.MobileUrlLimit)
    };

    private static string OperationOf(FileChangeItem edit) => edit.IsCreate ? "Created" : "Modified";

    private static string IdOf(FileChangeItem edit)
    {
        var hash = new RemoteContentHash();
        hash.Add(edit.FilePath);
        return RemoteContentHash.Format(hash.Value);
    }

    private static string? Clip(string? text) => RemoteWorkCards.Clip(text, RemoteProtocol.MobileStatusValueLimit);
}
