using System;
using System.Collections.Generic;
using System.Linq;
using Lumi.Remote.Protocol;
using Lumi.ViewModels;
using StrataTheme.Controls;

namespace Lumi.Services.Remote;

/// <summary>
/// What waits for the user's approval, as a phone or another PC shows it: the words of the PC's card and the answers it
/// offers. A diff or a tool's arguments can be long, so they are read only once the user opens them.
/// </summary>
internal static class RemoteApprovals
{
    private static readonly (string Answer, ApprovalChoice Choice)[] Answers =
    [
        (RemoteProtocol.ApprovalAnswers.Allow, ApprovalChoice.AllowOnce),
        (RemoteProtocol.ApprovalAnswers.AllowForChat, ApprovalChoice.AllowForChat),
        (RemoteProtocol.ApprovalAnswers.AllowForProject, ApprovalChoice.AllowForProject),
        (RemoteProtocol.ApprovalAnswers.TurnOffSandbox, ApprovalChoice.TurnOffSandbox),
        (RemoteProtocol.ApprovalAnswers.Deny, ApprovalChoice.Deny),
    ];

    /// <summary>A resumed session may number its requests anew, so an answer names the session too.</summary>
    public static string IdOf(PermissionRequestViewModel request) => $"{request.SessionId}/{request.RequestId}";

    public static ApprovalChoice? ChoiceOf(string? answer) =>
        Answers.Where(known => known.Answer == answer).Select(static known => (ApprovalChoice?)known.Choice).FirstOrDefault();

    public static List<RemoteApproval>? Project(IReadOnlyList<PermissionRequestViewModel> requests) =>
        requests.Count == 0 ? null : [.. requests.TakeLast(RemoteProtocol.MobileStatusCollectionCountLimit).Select(Project)];

    public static RemoteApproval Project(PermissionRequestViewModel request)
    {
        var approval = new RemoteApproval
        {
            Id = IdOf(request),
            State = request.CardStatus switch
            {
                StrataApprovalStatus.Pending => RemoteApprovalState.Waiting,
                StrataApprovalStatus.Approved => RemoteApprovalState.Allowed,
                StrataApprovalStatus.Denied => RemoteApprovalState.Denied,
                StrataApprovalStatus.Skipped => RemoteApprovalState.Skipped,
                _ => RemoteApprovalState.Ended
            },
            Title = Words(request.Title) ?? "",
            IconKey = request.IconKey,
            // The rest is behind its details, so it needs no more than an ellipsis.
            Subject = IsCut(request) ? CutSubject(request.Subject!) : request.Subject,
            IsCommand = request.IsCommand,
            Receipt = request.ReceiptText
        };
        if (request.IsDecided)
            return approval;

        approval.Intention = Words(request.Intention);
        approval.ReviewerReason = Words(request.ReviewerReason);
        approval.Warning = Words(request.CardWarning);
        approval.IsEscalation = request.IsEscalation;
        approval.StatusText = request.StatusText;
        approval.Details = request.HasDiff ? RemoteApprovalDetails.Diff
            : request.HasDetail || IsCut(request) ? RemoteApprovalDetails.Text
            : RemoteApprovalDetails.None;
        approval.Answers = [.. Answers.Where(known => request.Offers(known.Choice)).Select(static known => known.Answer)];
        approval.AllowLabel = request.AllowLabel;
        approval.AllowForProjectLabel = request.ShowAllowForProject ? Words(request.AllowForProjectShortLabel) : null;
        approval.IsSandboxGrant = request.IsSandboxGrant;
        approval.RememberHint = Words(request.RememberHint);
        approval.CanAllowInBulk = request.CanAllowInBulk;
        return approval;
    }

    /// <summary>What stands behind the card's Details. A command its card cuts leads, so all of it can be read first.</summary>
    public static string? ReadDetails(PermissionRequestViewModel request) => RemoteProtocol.TruncateForMobile(
        request.HasDiff ? request.Diff
        : !IsCut(request) || request.Detail == request.Subject ? request.Detail ?? request.Subject
        : request.HasDetail ? $"{request.Subject}\n\n{request.Detail}"
        : request.Subject,
        RemoteProtocol.MobileToolOutputLimit);

    private static bool IsCut(PermissionRequestViewModel request) =>
        request.Subject?.Length > RemoteProtocol.MobileApprovalSubjectLimit;

    private static string CutSubject(string subject)
    {
        var end = RemoteProtocol.MobileApprovalSubjectLimit;
        return subject[..(char.IsHighSurrogate(subject[end - 1]) ? end - 1 : end)] + "…";
    }

    private static string? Words(string? text) => RemoteProtocol.TruncateForMobile(text, RemoteProtocol.MobileMetadataTextLimit);
}
