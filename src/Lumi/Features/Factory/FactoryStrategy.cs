using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.ViewModels;
using StrataTheme.Controls;

namespace Lumi.Features.Factory;

internal sealed partial class FactoryService
{
    private static readonly ChatUsage ManagerUsage = new(VisibleHistoryOnly: true);
    private static readonly ChatUsage WorkerUsage = new(Personal: false, ReferenceParent: false, VisibleHistoryOnly: true);

    public static readonly ChatStrategyDefinition Definition = new(
        Id: "Factory", Activation: (ChatRunOptions)8,
        ComposerOption: static selected => new("Factory", Loc.Factory_Title, Loc.Factory_Strategy, static () => StrataIcons.People, selected),
        Usage: static (store, chat) => store.IsFactoryManager(chat) ? ManagerUsage : store.IsFactoryWorker(chat) ? WorkerUsage : null,
        RuntimeBlock: static capabilities => capabilities.CanPause ? null : Loc.Factory_RequiresPause,
        Create: static (store, sessions) => new FactoryService(store, sessions))
    {
        Tools = FactoryTools.Metadata,
        Activities = [WorkerUpdates.Kind]
    };

    public string? StartError(Chat? chat) =>
        chat is null || chat is { ParentChatId: null, IsCompanion: false, LocalApiKeyId: null } && !_store.IsFactoryManager(chat)
            ? null : Loc.Factory_Unavailable;

    public void Start(Chat chat, string prompt)
    {
        _store.SetFactory(chat, new FactoryState(prompt));
        chat.IsSubChatsFolded = true;
        _store.MarkChatChanged(chat);
    }

    public ChatConfiguration Configure(Chat chat)
    {
        var leads = _store.IsFactoryManager(chat);
        var tools = new FactoryTools(this, chat);
        return new ChatConfiguration
        {
            Orchestration = leads ? FactorySkills.Manager : FactorySkills.Worker,
            Tools = leads ? tools.ForManager : tools.ForWorker,
            TurnContext = () => DescribeForPrompt(chat),
            NextToolContext = leads ? null : () => TakeAssignmentChanges(chat.Id),
            FormatPrompt = (message, text) => NameTeamSender(_store, chat, message) + text,
            Incoming = leads ? null : sender => DeliveryFor(chat, sender),
            ExecutionHold = !leads && Manager(chat) is { } manager ? new(manager, static () => Loc.Factory_ResumeTeam) : null,
            PauseTarget = leads ? PageFor(chat) : null,
            Workspace = () => PageFor(chat),
        };
    }

    private ChatDelivery DeliveryFor(Chat chat, Guid sender)
    {
        if (_store.Teammate(chat, sender) is null)
            return default;
        if (_startingAssignments.GetValueOrDefault(chat.Id).Cancelled)
            throw new OperationCanceledException("The Factory cancelled this assignment.");
        return new(ReplyToSender: true, DeferWhileHeld: true);
    }

    internal static string NameTeamSender(DataStore store, Chat chat, ChatMessage message)
    {
        if (RemoteChatSender.TitleOf(message.Author) is not { } title)
            return "";

        // The role of a queued report survives its worker being renamed or leaving the team.
        var sender = store.Teammate(chat, message.SenderChatId) is { } member
            ? $"{(store.IsFactoryManager(member) ? "manager" : "worker")} \"{member.Title}\" ({member.Id})"
            : $"{(message.Activity is not null ? "worker" : "chat")} \"{title}\"";
        return $"[From the {sender}, not the user]\n";
    }
}
