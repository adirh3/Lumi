using System.Diagnostics;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;

namespace Lumi.ViewModels;

/// <summary>A worker wherever its Factory names it: the first letter of its title, in a colour of its own.</summary>
public sealed record FactoryFace(string Letter, int Hue)
{
    private static readonly int[] Hues = [258, 204, 158, 330, 48, 284, 180, 226];

    /// <summary>The faces of a manager's sub-chats, which keep their colours as others join.</summary>
    internal static Dictionary<Guid, FactoryFace> ForTeam(IEnumerable<Chat> subChats)
        => subChats.OrderBy(static chat => chat.CreatedAt).Select(static (chat, index) => (chat, index))
            .ToDictionary(static entry => entry.chat.Id, static entry => new FactoryFace(
                StringInfo.GetNextTextElement(entry.chat.Title.Trim()).ToUpper(Loc.Culture), Hues[entry.index % Hues.Length]));
}

/// <summary>One line of an opened worker updates row: what a worker wrote, or what Lumi did about it (<see cref="TranscriptIcons"/>).</summary>
public sealed record WorkerUpdateLine(string Text, string? Worker = null, FactoryFace? Face = null, string? IconKey = null)
{
    /// <summary>The line with its worker's name, for where no face says whose it is.</summary>
    public string NamedText => Worker is null ? Text : $"{Worker}: {Text}";

    public string DisplayText => Face is null ? NamedText : Text;
}

/// <summary>
/// A Factory's worker updates since Lumi last had something for the user, in one row that counts up. It says what Lumi is
/// reading while it works on one, and opens to list what the workers wrote and what Lumi did about it.
/// </summary>
public sealed partial class WorkerUpdatesItem : TranscriptItem
{
    private readonly WorkerUpdatesReader? _reader;

    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private IReadOnlyList<WorkerUpdateLine> _lines = [];

    /// <summary>How many lines came before those listed, or null when all of them are.</summary>
    [ObservableProperty] private string? _earlierText;

    internal WorkerUpdatesItem(ChatMessage wake, JobRunRow row, WorkerUpdatesReader? reader)
        : base($"message:worker-updates:{wake.Id}")
    {
        FirstWakeId = row.FirstWakeId;
        LastWakeId = wake.Id;
        IsReading = row.IsPending;
        Label = Describe(wake, row);
        _reader = reader;
        IsExpanded = reader?.IsOpen(this) == true;
    }

    internal Guid FirstWakeId { get; }
    internal Guid LastWakeId { get; }

    public string Label { get; }

    /// <summary>Lumi is still working on the latest update.</summary>
    public bool IsReading { get; }

    /// <summary>The row's words, here and on a phone.</summary>
    internal static string Describe(ChatMessage wake, JobRunRow row) => row switch
    {
        { IsPending: true } => Reading(wake),
        { RunCount: 1 } => Loc.Factory_OneUpdate,
        _ => Loc.Get(nameof(Loc.Factory_Updates), row.RunCount)
    };

    internal static string Reading(ChatMessage wake) => wake.JobRun is { AdditionalReportCount: > 0 } run
        ? Loc.Get(nameof(Loc.Factory_Updates), 1 + run.AdditionalReportCount)
        : Loc.Get(nameof(Loc.Factory_ReadingUpdate), RemoteChatSender.TitleOf(wake.Author) ?? "");

    partial void OnIsExpandedChanged(bool value) => _ = _reader?.ShowAsync(this, value);
}

/// <summary>Lists what a worker updates row stands for when it opens, from the chat's messages, live or stored.</summary>
internal sealed class WorkerUpdatesReader(DataStore store, ChatViewModel owner)
{
    private const int MaxLines = 40;

    // By the first update a row stands for: the row is laid out again, at another message, with each update it takes.
    private readonly HashSet<Guid> _open = [];

    public bool IsOpen(WorkerUpdatesItem row) => _open.Contains(row.FirstWakeId);

    public async Task ShowAsync(WorkerUpdatesItem row, bool open)
    {
        if (!open)
        {
            _open.Remove(row.FirstWakeId);
            return;
        }

        _open.Add(row.FirstWakeId);
        if (owner.CurrentChat is not { } chat || owner.FactoryService is not { } factory)
            return;
        try
        {
            var lines = await ReadAsync(store, factory, chat, row.FirstWakeId, row.LastWakeId).ConfigureAwait(true);
            row.EarlierText = lines.Count > MaxLines ? Loc.Get(nameof(Loc.Factory_EarlierUpdates), lines.Count - MaxLines) : null;
            row.Lines = lines.TakeLast(MaxLines).ToList();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceWarning("[Factory] Listing worker updates failed: {0}", ex);
        }
    }

    /// <summary>
    /// Every line of the updates from one wake through another, oldest first: in the chat that manages the Factory, or in
    /// a fork of it. UI thread.
    /// </summary>
    internal static async Task<List<WorkerUpdateLine>> ReadAsync(
        DataStore store, FactoryService factory, Chat chat, Guid firstWakeId, Guid lastWakeId)
    {
        var lines = new List<WorkerUpdateLine>();
        var faces = FactoryFace.ForTeam(store.GetSubChats(chat.Id));
        var inUpdate = false;
        foreach (var message in await store.ReadWorkerUpdatesAsync(chat, firstWakeId, lastWakeId).ConfigureAwait(true))
        {
            if (message.Role == "user")
                inUpdate = message.JobRun is { IsWorkerUpdate: true };
            if (!inUpdate)
                continue;

            if (message.Role == "user")
            {
                AddReport(message);
                foreach (var report in message.JobRun!.AdditionalReports ?? [])
                    AddReport(report);
            }
            else if (message is { Role: "tool", ToolName: { } tool } && DescribeAction(factory, chat, tool, message.Content) is { } action)
                lines.Add(new(action, IconKey: ToolDisplayHelper.GetToolIconKey(tool)));
        }

        return lines;

        void AddReport(ChatMessage report) => lines.Add(new(DescribeMessage(report.Content), RemoteChatSender.TitleOf(report.Author),
            faces.GetValueOrDefault(factory.SenderOf(chat, report)?.Id ?? default)));
    }

    private static string DescribeMessage(string content) => content switch
    {
        FactoryService.StoppedNotice => Loc.Factory_Stopped,
        FactoryService.FailedNotice => Loc.Factory_Failed,
        _ => ManagementText.PlainPreview(content, 400)
    };

    private static string? DescribeAction(FactoryService factory, Chat chat, string tool, string arguments)
    {
        string? Read(string field) => ToolDisplayHelper.ExtractJsonField(arguments, field) is { Length: > 0 } value ? value : null;

        var title = Read("title");
        if (FactoryTools.IsPlanEdit(tool))
        {
            var changed = tool == FactoryTools.Goal ? Loc.Factory_Goal : title ?? factory.TitleOf(chat, Read("id"));
            return changed is null ? null : Loc.Get(nameof(Loc.Factory_PlanChanged), changed);
        }

        return tool != "manage_chats" ? null : Read("action") switch
        {
            "create" when title is not null => Loc.Get(nameof(Loc.Factory_WorkerAdded), title),
            "queue" or "send" or "steer" when factory.FindParticipant(chat, Read("identifier")) is { } worker =>
                Loc.Get(nameof(Loc.Factory_ToldWorker), worker.Title, ManagementText.PlainPreview(Read("message"), 400)),
            _ => null
        };
    }
}
