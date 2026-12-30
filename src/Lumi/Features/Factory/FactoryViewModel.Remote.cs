using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lumi.Remote.Protocol;
using Lumi.Services.Remote;

namespace Lumi.Features.Factory;

/// <summary>Project the displayed rows, not the manager's private plan or the desktop's expansion choices.</summary>
public sealed partial class FactoryViewModel : IRemoteWorkspacePage
{
    private (RemoteFactoryPlan Plan, string Version, bool Cut)? _remotePlan;

    RemoteStrategyHeader IRemoteWorkspacePage.Header(bool overview) => Header(overview);

    private RemoteStrategyHeader Header(bool overview) => new(FactoryService.Definition.Id, Key, WorkingFaces.Count, NeedsUser,
        WorkingFaces.Take(6).ToList(), NeedsResume, IsPaused, overview ? Clip(Goal) : null);

    RemoteStrategyPage IRemoteWorkspacePage.ReadPage(string? known)
    {
        RefreshTeam();
        var (plan, planVersion, cut) = _remotePlan ??= CapturePlan();
        var team = new RemoteFactoryTeam(CanResume, ShowPauseControl, Clip(PauseError),
            Workers.Take(RemoteProtocol.WorkspaceRowLimit).Select(static worker => new RemoteFactoryWorker(
                worker.Id, worker.Face, Clip(worker.Title)!, worker.State.ToString(), Clip(worker.Step), worker.NeedsResume)).ToList());
        var bytes = JsonSerializer.SerializeToUtf8Bytes(team, RemoteJsonContext.Default.RemoteFactoryTeam);
        while (bytes.Length > RemoteProtocol.MaxChatDetailsJsonBytes / 2 - 4096)
        {
            team.Workers.RemoveRange(team.Workers.Count / 2, (team.Workers.Count + 1) / 2);
            bytes = JsonSerializer.SerializeToUtf8Bytes(team, RemoteJsonContext.Default.RemoteFactoryTeam);
        }

        var teamVersion = RemoteContentVersions.Version(bytes);
        var held = known?.Split('.');
        return new(Header(overview: false), $"{teamVersion}.{planVersion}",
            held?.ElementAtOrDefault(0) == teamVersion ? null : team,
            held?.ElementAtOrDefault(1) == planVersion ? null : plan,
            cut || team.Workers.Count < Workers.Count);
    }

    // Only changes to the plan invalidate this snapshot. The workers' current steps change much more often.
    private (RemoteFactoryPlan, string, bool) CapturePlan()
    {
        for (var limit = RemoteProtocol.WorkspaceRowLimit; limit > 0; limit /= 2)
        {
            var workLeft = limit;
            var filesLeft = limit;
            var cut = Deliveries.Count > limit || Decisions.Count > limit;
            var deliveries = new List<RemoteFactoryDelivery>();
            foreach (var row in Deliveries.Take(limit))
            {
                var work = Work(row.Work.Concat(row.Done));
                var files = new List<RemoteAttachment>();
                foreach (var file in row.Files)
                {
                    if (filesLeft == 0)
                    {
                        cut = true;
                        break;
                    }
                    if (!new RemoteAttachmentFiles.Entry(file.Path).TryResolve(out var path))
                        continue;
                    filesLeft--;
                    files.Add(new RemoteAttachment
                    {
                        WorkspaceFileId = FileId(path), FileName = Path.GetFileName(path), Extension = Path.GetExtension(path)
                    });
                }
                deliveries.Add(new(row.Id, Clip(row.Title)!, row.IsDelivered ? "delivered" : row.IsMaking ? "in_progress" : "planned",
                    RemoteProtocol.TruncateForMobile(row.Text, RemoteProtocol.WorkStepTextLimit), work, files));
            }
            var plan = new RemoteFactoryPlan(RemoteProtocol.TruncateForMobile(Goal, RemoteProtocol.MobilePlanTextLimit)!,
                HasStarted, deliveries, Work(OtherWork), Decisions.Take(limit)
                    .Select(static row => new RemoteFactoryDecision(row.Id, Clip(row.Title)!, row.Face)).ToList());
            var bytes = JsonSerializer.SerializeToUtf8Bytes(plan, RemoteJsonContext.Default.RemoteFactoryPlan);
            if (bytes.Length <= RemoteProtocol.MaxChatDetailsJsonBytes / 2)
                return (plan, RemoteContentVersions.Version(bytes), cut);

            List<RemoteFactoryWork> Work(IEnumerable<FactoryWorkRow> rows)
            {
                var result = new List<RemoteFactoryWork>();
                foreach (var row in rows)
                {
                    if (workLeft == 0)
                    {
                        cut = true;
                        break;
                    }
                    workLeft--;
                    result.Add(new(row.Id, Clip(row.Title)!, row.Status, row.Owner, row.Face));
                }
                return result;
            }
        }
        throw new InvalidDataException("The plan exceeds the chat details byte limit.");
    }

    string? IRemoteWorkspacePage.FindFile(Guid id)
    {
        foreach (var file in Deliveries.SelectMany(static delivery => delivery.Files))
            if (new RemoteAttachmentFiles.Entry(file.Path).TryResolve(out var path) && FileId(path) == id)
                return path;
        return null;
    }

    private static Guid FileId(string path) => new(SHA256.HashData(Encoding.UTF8.GetBytes(path)).AsSpan(0, 16));
    private static string? Clip(string? text) => RemoteProtocol.TruncateForMobile(text, RemoteProtocol.MobileStatusValueLimit);
}
