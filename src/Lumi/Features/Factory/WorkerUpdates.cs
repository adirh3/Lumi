using System.Globalization;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.ViewModels;
using StrataTheme.Controls;

namespace Lumi.Features.Factory;

/// <summary>A worker wherever its Factory names it: the first letter of its title, in a colour of its own.</summary>
public sealed record FactoryFace(string Letter, int Hue) : ChatBadge(Letter, Hue)
{
    private static readonly int[] Hues = [258, 204, 158, 330, 48, 284, 180, 226];

    /// <summary>The faces of a manager's sub-chats, which keep their colours as others join.</summary>
    internal static Dictionary<Guid, FactoryFace> ForTeam(IEnumerable<Chat> subChats)
        => subChats.OrderBy(static chat => chat.CreatedAt).Select(static (chat, index) => (chat, index))
            .ToDictionary(static entry => entry.chat.Id, static entry => new FactoryFace(
                StringInfo.GetNextTextElement(entry.chat.Title.Trim()).ToUpper(Loc.Culture), Hues[entry.index % Hues.Length]));
}

/// <summary>The same reports and plan changes appear in the desktop transcript and on other devices.</summary>
internal static class WorkerUpdates
{
    internal static readonly ChatActivityKind Kind = new("worker_update", "worker-updates", "worker-update",
        TranscriptIcons.Chats, static () => StrataIcons.People, Describe,
        static count => Loc.Get(nameof(Loc.Factory_EarlierUpdates), count), FormatPrompt, ReadAsync);

    public static ChatActivity For(Chat manager) => new() { Kind = Kind.Id, GroupKey = manager.Id };

    private static string FormatPrompt(DataStore store, Chat chat, ChatMessage message, string text)
    {
        var first = FactorySkills.WorkerUpdate + FactoryService.NameTeamSender(store, chat, message) + text;
        return message.Activity?.AdditionalInputs is not { } reports ? first
            : first + "\n\n" + string.Join("\n\n", reports.Select(report => FactoryService.NameTeamSender(store, chat, report) + report.Content));
    }

    internal static readonly string[] Steps = ["manage_chats", FactoryTools.Work, FactoryTools.Decision, FactoryTools.Goal, FactoryTools.Delivery];

    private static string Describe(ChatMessage wake, ChatRunRow? row) => row switch
    {
        null or { IsPending: true } => Reading(wake),
        { RunCount: 1 } => Loc.Factory_OneUpdate,
        _ => Loc.Get(nameof(Loc.Factory_Updates), row.RunCount)
    };

    private static string Reading(ChatMessage wake) => wake.Activity is { AdditionalInputCount: > 0 } run
        ? Loc.Get(nameof(Loc.Factory_Updates), 1 + run.AdditionalInputCount)
        : Loc.Get(nameof(Loc.Factory_ReadingUpdate), RemoteChatSender.TitleOf(wake.Author) ?? "");

    /// <summary>
    /// Every line of the updates from one wake through another, oldest first: in the chat that manages the Factory, or in
    /// a fork of it. UI thread.
    /// </summary>
    internal static async Task<List<ChatActivityLine>> ReadAsync(DataStore store, Chat chat, Guid firstWakeId, Guid lastWakeId)
    {
        var lines = new List<ChatActivityLine>();
        var faces = FactoryFace.ForTeam(store.GetSubChats(chat.Id));
        var inUpdate = false;
        foreach (var message in await store.ReadActivityAsync(chat, firstWakeId, lastWakeId, Steps).ConfigureAwait(true))
        {
            if (message.Role == "user")
                inUpdate = message.Activity?.Kind == Kind.Id;
            if (!inUpdate)
                continue;

            if (message.Role == "user")
            {
                AddReport(message);
                foreach (var report in message.Activity!.AdditionalInputs ?? [])
                    AddReport(report);
            }
            else if (message is { Role: "tool", ToolName: { } tool } && DescribeAction(store, chat, tool, message.Content) is { } action)
                lines.Add(new(action, IconKey: ToolDisplayHelper.GetToolIconKey(tool)));
        }

        return lines;

        void AddReport(ChatMessage report) => lines.Add(new(DescribeMessage(report.Content), RemoteChatSender.TitleOf(report.Author),
            faces.GetValueOrDefault(store.Teammate(chat, report.SenderChatId)?.Id ?? default)));
    }

    private static string DescribeMessage(string content) => content switch
    {
        FactoryService.StoppedNotice => Loc.Factory_Stopped,
        FactoryService.FailedNotice => Loc.Factory_Failed,
        _ => ManagementText.PlainPreview(content, 400)
    };

    private static string? DescribeAction(DataStore store, Chat chat, string tool, string arguments)
    {
        string? Read(string field) => ToolDisplayHelper.ExtractJsonField(arguments, field) is { Length: > 0 } value ? value : null;

        var title = Read("title");
        if (FactoryTools.IsPlanEdit(tool))
        {
            var changed = tool == FactoryTools.Goal ? Loc.Factory_Goal : title ?? TitleOf(Read("id"));
            return changed is null ? null : Loc.Get(nameof(Loc.Factory_PlanChanged), changed);
        }

        string? TitleOf(string? id)
        {
            var plan = store.GetFactory(chat);
            return plan?.WorkItems.Find(item => item.Id == id)?.Title ?? plan?.Deliveries.Find(delivery => delivery.Id == id)?.Title;
        }

        return tool != "manage_chats" ? null : Read("action") switch
        {
            "create" when title is not null => Loc.Get(nameof(Loc.Factory_WorkerAdded), title),
            "queue" or "send" or "steer" when store.FindParticipant(chat, Read("identifier")) is { } worker =>
                Loc.Get(nameof(Loc.Factory_ToldWorker), worker.Title, ManagementText.PlainPreview(Read("message"), 400)),
            _ => null
        };
    }
}
