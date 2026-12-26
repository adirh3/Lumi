using System;
using System.Linq;
using System.Threading.Tasks;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.ViewModels;

namespace Lumi.Services.Remote;

// What waits for approval, read and answered from another screen.
internal sealed partial class RemoteCommandRouter
{
    /// <summary>
    /// Gives a request the answer its card on this PC would, and hands it back as it stands then: an answer that came too
    /// late shows how it went instead.
    /// </summary>
    private async Task<RemoteCommandResult> AnswerApprovalAsync(RemoteCommand command)
    {
        if (ResolveExplicitChat(command) is not { } chat)
            return Fail(Loc.Remote_ChatNotFound);
        if (RemoteApprovals.ChoiceOf(command.Get("answer")) is not { } choice)
            return Fail(Loc.Get("Remote_ArgumentInvalid", "answer"), chat.Id);
        var note = command.Get("note")?.Trim();
        if (note?.Length > RemoteProtocol.MobileApprovalNoteLimit)
            return Fail(Loc.Get("Remote_ArgumentInvalid", "note"), chat.Id);
        if (FindApproval(chat, command) is not { } request)
            return Fail(Loc.Get("Approval_Receipt_Expired"), chat.Id);

        var isOffered = request.Offers(choice);
        if (isOffered)
            await request.RespondAsync(choice, note is { Length: > 0 } ? note : null).ConfigureAwait(true);

        var isTaken = isOffered && request.IsDecided && request.Outcome != ApprovalOutcome.Expired;
        return new RemoteCommandResult
        {
            Ok = isTaken,
            Error = isTaken ? null : request.Error ?? request.ReceiptText ?? Loc.Get("Remote_ArgumentInvalid", "answer"),
            ChatId = chat.Id,
            Approval = RemoteApprovals.Project(request)
        };
    }

    private RemoteCommandResult GetApprovalDetails(RemoteCommand command)
    {
        if (ResolveExplicitChat(command) is not { } chat)
            return Fail(Loc.Remote_ChatNotFound);
        return FindApproval(chat, command) is { IsPending: true } request
            ? new RemoteCommandResult { Ok = true, ChatId = chat.Id, Text = RemoteApprovals.ReadDetails(request) }
            : Fail(Loc.Get("Approval_Receipt_Expired"), chat.Id);
    }

    private PermissionRequestViewModel? FindApproval(Chat chat, RemoteCommand command) =>
        RemoteProjector.ResolveChatOwner(_main, chat.Id)?.GetPermissionRequests(chat.Id)
            .FirstOrDefault(request => RemoteApprovals.IdOf(request) == command.Get("approvalId"));
}
