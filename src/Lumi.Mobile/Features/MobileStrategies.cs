using System.Collections.ObjectModel;
using Lumi.Features.Factory;
using Lumi.Mobile.ViewModels;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.ViewModels;
using StrataTheme.Controls;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.Features;

/// <summary>The chat strategies this client knows how to offer and display.</summary>
internal static class MobileStrategies
{
    public const string Id = RemoteProtocol.RunOptions.Factory;
    public static readonly string Command = "/" + Id.ToLowerInvariant();
    public static string Unavailable => Strings.Get("Factory_Unavailable");
    public static string RequiresPause => Strings.Get("Factory_RequiresPause");
    public static string InterruptedTitle => Strings.Get("Factory_Interrupted");
    public static string InterruptedDescription => Strings.Get("Factory_InterruptedDescription");

    public static RunOptionBadge Badge => new(Id, Strings.Get("Factory_Title"), TranscriptIcons.Chats);
    public static StrataComposerDraftOption Option(bool selected) =>
        new(Id, Strings.Get("Factory_Title"), Strings.Get("Factory_Strategy"), static () => StrataIcons.People, selected);

    public static ChatWorkspacePage? Show(RemoteStrategyHeader header, ChatWorkspacePage? previous,
        Func<Guid, bool, Task<string?>> pause, RemoteStrategyPage? details)
    {
        if (header.Id != Id)
            return null;

        var page = previous is MobileFactoryPage known && known.Key == header.Key ? known : new MobileFactoryPage(header.Key, pause);
        page.Show(header, details);
        return page;
    }
}

/// <summary>The PC orders the team and selects what to show. Expansion and scroll choices stay on this device.</summary>
internal sealed class MobileFactoryPage(Guid key, Func<Guid, bool, Task<string?>> pause) : FactoryPage
{
    private string? _pauseError;

    public override Guid Key => key;
    public override ObservableCollection<FactoryWorker> Workers { get; } = [];
    public override async Task<string?> SetPausedAsync(bool paused)
    {
        var error = await pause(Key, paused);
        if (error is not null)
            Status = error;
        return error;
    }

    internal void Show(RemoteStrategyHeader header, RemoteStrategyPage? details)
    {
        NeedsUser = header.NeedsUser;
        IsPaused = header.IsPaused;
        SetIfChanged(WorkingFaces, header.WorkingFaces, faces => WorkingFaces = faces);
        if (header.Goal is { } goal)
            Goal = Text(goal)!;

        if (details?.Team is { } team)
        {
            CanResume = team.CanResume;
            ShowPauseControl = team.ShowPauseControl;
            _pauseError = Text(team.PauseError);
            var workers = team.Workers.ToDictionary(static worker => worker.Id);
            Sync(Workers, team.Workers.Select(static worker => worker.Id).ToList(), static row => row.Id,
                id => new FactoryWorker(id, workers[id].Face));
            foreach (var row in Workers)
            {
                var worker = workers[row.Id];
                row.Title = Text(worker.Title)!;
                row.Step = Text(worker.Step);
                row.NeedsResume = worker.NeedsResume;
                row.State = Enum.Parse<ChatListState>(worker.State);
            }
            WorkersChanged();
        }

        if (details?.Plan is { } plan)
            ShowPlan(plan);
        DescribeTeam(header.NeedsResume, header.WorkingCount, _pauseError);
    }

    private void ShowPlan(RemoteFactoryPlan plan)
    {
        Goal = Text(plan.Goal)!;
        Sync(Deliveries, plan.Deliveries.Select(static delivery => delivery.Id).ToList(), static row => row.Id,
            static id => new FactoryDeliveryRow(id));
        for (var index = 0; index < plan.Deliveries.Count; index++)
        {
            var delivery = plan.Deliveries[index];
            Deliveries[index].Update(Text(delivery.Title)!, delivery.Status, Text(delivery.Text),
                delivery.Work.ConvertAll(Work), delivery.Files.ConvertAll(static file => new FactoryFileRow(file.FileName) { Source = file }),
                isLast: index == plan.Deliveries.Count - 1, isAgreeing: !plan.HasStarted);
        }
        SetIfChanged(OtherWork, plan.OtherWork.ConvertAll(Work), rows => OtherWork = rows);
        SetIfChanged(Decisions, plan.Decisions.ConvertAll(static row => new FactoryDecisionRow(row.Id, Text(row.Title)!, row.Face)),
            rows => Decisions = rows);
        PlanChanged(plan.HasStarted);
    }

    private static FactoryWorkRow Work(RemoteFactoryWork row) => new(row.Id, Text(row.Title)!, row.Status, row.Owner, row.Face);
    private static string? Text(string? value) => Strings.LocalizeMobileTruncation(value);
}
