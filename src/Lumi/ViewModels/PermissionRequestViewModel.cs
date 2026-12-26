using System.Diagnostics;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services.Permissions;
using Lumi.UI;

namespace Lumi.ViewModels;

public enum ApprovalChoice
{
    AllowOnce,
    AllowForChat,
    AllowForProject,
    Deny,
    /// <summary>Answers a sandbox escape by turning the sandbox off for the rest of the chat.</summary>
    TurnOffSandbox
}

public enum ApprovalOutcome
{
    Pending,
    Allowed,
    AllowedForChat,
    AllowedForProject,
    Denied,
    ReviewerApproved,
    Skipped,
    Expired,
    SandboxTurnedOff
}

/// <summary>One of the three modes, as the mode picker, Settings and the welcome step show it.</summary>
public sealed record ApprovalModeOption(ApprovalMode Mode, string Title, string Summary, string Detail, string Badge)
{
    public bool HasBadge => Badge.Length > 0;

    public override string ToString() => Title;

    public static IReadOnlyList<ApprovalModeOption> CreateAll() =>
    [
        new(ApprovalMode.FullAccess, Loc.Get("ApprovalMode_FullAccess"), Loc.Get("ApprovalMode_FullAccess_Summary"),
            Loc.Get("ApprovalMode_FullAccess_Detail"), Loc.Get("ApprovalMode_DefaultBadge")),
        new(ApprovalMode.AutoReview, Loc.Get("ApprovalMode_AutoReview"), Loc.Get("ApprovalMode_AutoReview_Summary"),
            Loc.Get("ApprovalMode_AutoReview_Detail"), Loc.Get("ApprovalMode_PreviewBadge")),
        new(ApprovalMode.AskFirst, Loc.Get("ApprovalMode_AskFirst"), Loc.Get("ApprovalMode_AskFirst_Summary"),
            Loc.Get("ApprovalMode_AskFirst_Detail"), ""),
    ];
}

/// <summary>
/// A native Copilot permission request waiting in one chat, shown as an approval card. The runtime
/// holds the tool call until the card is answered through <c>HandlePendingPermissionRequest</c>.
/// </summary>
public partial class PermissionRequestViewModel : ObservableObject, IApprovalRequest
{
    private Func<PermissionRequestViewModel, ApprovalChoice, string?, CancellationToken, Task<bool>>? _respond;
    private readonly CancellationTokenSource _cancellation = new();

    public Guid ChatId { get; }
    public string SessionId { get; }
    public string RequestId { get; }
    public DateTimeOffset RequestedAt { get; } = DateTimeOffset.UtcNow;
    public ApprovalRequestInfo Info { get; }
    public string? ProjectName { get; }

    public string Title => Info.Title;
    public string IconKey => Info.IconKey;
    public string? Subject => Info.Subject;
    public string? Intention => Info.Intention;
    public string? Detail => Info.Detail;
    public string? Diff => Info.Diff;
    public string? Warning => Info.Warning;
    public string? ReviewerReason => Info.ReviewerReason;
    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);
    public bool HasDiff => !string.IsNullOrWhiteSpace(Diff);
    public bool HasWarning => !string.IsNullOrWhiteSpace(Warning);
    public bool IsCommand => Info.Kind == ApprovalCardKind.Command;
    public bool IsEscalation => Info.IsEscalation;
    public bool IsAlwaysAsk => Info.IsAlwaysAsk;
    public bool CanAllow => Info.IsRecognized;
    public bool CanRemember => Info.CanRemember;
    public bool CanRememberForProject => CanRemember && ProjectName is not null;
    public string AllowForProjectShortLabel => Loc.Get("Approval_AlwaysInProject", ProjectName ?? "");
    public string? AlwaysAskNote => IsAlwaysAsk ? Loc.Get("Approval_AlwaysAskNote") : null;

    /// <summary>A sandbox escape the runtime would settle by letting the sandbox reach one more path.</summary>
    public SandboxPathGrant? SandboxGrant => CanAllow ? Info.Escape?.Grant : null;
    public bool IsSandboxGrant => SandboxGrant is not null;

    /// <summary>Any other escape may also turn the sandbox off for the rest of the chat.</summary>
    public bool CanTurnOffSandbox => CanAllow && Info.Escape is { Grant: null };

    /// <summary>"Allow", or what allowing an escape does: run once outside the sandbox, or retry with fewer limits.</summary>
    public bool ShowAllowOnce => CanAllow && !IsSandboxGrant;
    public string AllowLabel => Info.Escape switch
    {
        { IsRetry: true } => Loc.Get("Approval_SandboxRetryAction"),
        not null when IsCommand => Loc.Get("Approval_SandboxRunOutside"),
        not null => Loc.Get("Approval_SandboxAllowOutside"),
        _ => Loc.Get("Approval_Allow")
    };

    /// <summary>A folder grant is the safe answer, so it leads; remembered approvals stay a quieter choice.</summary>
    public bool ShowAllowForChat => CanRemember || IsSandboxGrant;
    public bool ShowAllowForProject => (CanRemember || IsSandboxGrant) && ProjectName is not null;

    /// <summary>Approve-all leaves escapes to their own card: each one goes past the sandbox.</summary>
    public bool CanAllowInBulk => CanAllow && !IsEscalation;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPending))]
    [NotifyPropertyChangedFor(nameof(IsDecided))]
    [NotifyPropertyChangedFor(nameof(ReceiptText))]
    [NotifyPropertyChangedFor(nameof(CardStatus))]
    [NotifyCanExecuteChangedFor(nameof(AllowOnceCommand))]
    [NotifyCanExecuteChangedFor(nameof(AllowForChatCommand))]
    [NotifyCanExecuteChangedFor(nameof(AllowForProjectCommand))]
    [NotifyCanExecuteChangedFor(nameof(TurnOffSandboxCommand))]
    [NotifyCanExecuteChangedFor(nameof(DenyCommand))]
    [NotifyCanExecuteChangedFor(nameof(SendFeedbackCommand))]
    private ApprovalOutcome _outcome;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AllowOnceCommand))]
    [NotifyCanExecuteChangedFor(nameof(AllowForChatCommand))]
    [NotifyCanExecuteChangedFor(nameof(AllowForProjectCommand))]
    [NotifyCanExecuteChangedFor(nameof(TurnOffSandboxCommand))]
    [NotifyCanExecuteChangedFor(nameof(DenyCommand))]
    [NotifyCanExecuteChangedFor(nameof(SendFeedbackCommand))]
    private bool _isResponding;

    [ObservableProperty] private string? _error;
    [ObservableProperty] private bool _areDetailsOpen;
    [ObservableProperty] private bool _isFeedbackOpen;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendFeedbackCommand))]
    private string _feedback = "";

    public bool IsPending => Outcome == ApprovalOutcome.Pending;
    public bool IsDecided => !IsPending;

    public StrataTheme.Controls.StrataApprovalStatus CardStatus => Outcome switch
    {
        ApprovalOutcome.Pending => StrataTheme.Controls.StrataApprovalStatus.Pending,
        ApprovalOutcome.Denied => StrataTheme.Controls.StrataApprovalStatus.Denied,
        ApprovalOutcome.Skipped => StrataTheme.Controls.StrataApprovalStatus.Skipped,
        ApprovalOutcome.Expired => StrataTheme.Controls.StrataApprovalStatus.Expired,
        _ => StrataTheme.Controls.StrataApprovalStatus.Approved
    };

    /// <summary>The pill while it waits: an Always-ask rule says so, everything else just needs the user.</summary>
    public string StatusText => Loc.Get(IsAlwaysAsk ? "Approval_StatusAlwaysAsk" : "Approval_StatusNeedsYou");

    /// <summary>A sandbox warning wins; an Always-ask request explains why Lumi asked even in Full access.</summary>
    public string? CardWarning => HasWarning ? Warning : AlwaysAskNote;

    public bool HasAnyDetail => HasDiff || HasDetail;

    /// <summary>What remembering covers, stated plainly under the choices; for a folder grant, the folder.</summary>
    public string? RememberHint => SandboxGrant is { } grant
        ? Loc.Get(grant.CanWrite ? "Approval_SandboxGrantHintWrite" : "Approval_SandboxGrantHintRead", grant.Path)
        : !CanRemember ? null
        : Loc.Get(Info.Kind == ApprovalCardKind.Command ? "Approval_RememberHintCommand" : "Approval_RememberHint",
            Info.RememberScope ?? "");
    public bool HasRememberHint => RememberHint is not null;

    public string? ReceiptText => Outcome switch
    {
        ApprovalOutcome.Allowed => Loc.Get("Approval_Receipt_Allowed"),
        ApprovalOutcome.AllowedForChat => Loc.Get("Approval_Receipt_AllowedForChat"),
        ApprovalOutcome.AllowedForProject => Loc.Get("Approval_Receipt_AllowedForProject", ProjectName ?? ""),
        ApprovalOutcome.Denied => Loc.Get("Approval_Receipt_Denied"),
        ApprovalOutcome.ReviewerApproved => Loc.Get("Approval_Receipt_Reviewer"),
        ApprovalOutcome.Skipped => Loc.Get("Approval_Receipt_Skipped"),
        ApprovalOutcome.Expired => Loc.Get("Approval_Receipt_Expired"),
        ApprovalOutcome.SandboxTurnedOff => Loc.Get("Approval_Receipt_SandboxOff"),
        _ => null
    };

    internal PermissionRequestViewModel(
        Guid chatId, string sessionId, string requestId, ApprovalRequestInfo info, string? projectName,
        Func<PermissionRequestViewModel, ApprovalChoice, string?, CancellationToken, Task<bool>> respond)
    {
        ChatId = chatId;
        SessionId = sessionId;
        RequestId = requestId;
        Info = info;
        ProjectName = projectName;
        _respond = respond;
    }

    private bool CanAllowNow() => IsPending && !IsResponding && CanAllow;
    private bool CanRememberNow() => CanAllowNow() && ShowAllowForChat;
    private bool CanRememberForProjectNow() => CanAllowNow() && ShowAllowForProject;
    private bool CanTurnOffSandboxNow() => CanAllowNow() && CanTurnOffSandbox;
    private bool CanDenyNow() => IsPending && !IsResponding;
    private bool CanSendFeedback() => CanDenyNow() && !string.IsNullOrWhiteSpace(Feedback);

    /// <summary>Whether its card has this answer, for one given on another screen.</summary>
    internal bool Offers(ApprovalChoice choice) => IsPending && choice switch
    {
        ApprovalChoice.AllowOnce => ShowAllowOnce,
        ApprovalChoice.AllowForChat => ShowAllowForChat,
        ApprovalChoice.AllowForProject => ShowAllowForProject,
        ApprovalChoice.TurnOffSandbox => CanTurnOffSandbox,
        ApprovalChoice.Deny => true,
        _ => false
    };

    ICommand IApprovalRequest.AllowOnceCommand => AllowOnceCommand;
    ICommand IApprovalRequest.AllowForChatCommand => AllowForChatCommand;
    ICommand IApprovalRequest.AllowForProjectCommand => AllowForProjectCommand;
    ICommand IApprovalRequest.TurnOffSandboxCommand => TurnOffSandboxCommand;
    ICommand IApprovalRequest.DenyCommand => DenyCommand;
    ICommand IApprovalRequest.OpenFeedbackCommand => OpenFeedbackCommand;
    ICommand IApprovalRequest.CancelFeedbackCommand => CancelFeedbackCommand;
    ICommand IApprovalRequest.SendFeedbackCommand => SendFeedbackCommand;

    [RelayCommand(CanExecute = nameof(CanAllowNow))]
    private Task AllowOnce() => RespondAsync(ApprovalChoice.AllowOnce, null);

    [RelayCommand(CanExecute = nameof(CanRememberNow))]
    private Task AllowForChat() => RespondAsync(ApprovalChoice.AllowForChat, null);

    [RelayCommand(CanExecute = nameof(CanRememberForProjectNow))]
    private Task AllowForProject() => RespondAsync(ApprovalChoice.AllowForProject, null);

    [RelayCommand(CanExecute = nameof(CanTurnOffSandboxNow))]
    private Task TurnOffSandbox() => RespondAsync(ApprovalChoice.TurnOffSandbox, null);

    [RelayCommand(CanExecute = nameof(CanDenyNow))]
    private Task Deny() => RespondAsync(ApprovalChoice.Deny, null);

    [RelayCommand]
    private void OpenFeedback() => IsFeedbackOpen = IsPending;

    [RelayCommand]
    private void CancelFeedback()
    {
        IsFeedbackOpen = false;
        Feedback = "";
    }

    [RelayCommand(CanExecute = nameof(CanSendFeedback))]
    private Task SendFeedback() => RespondAsync(ApprovalChoice.Deny, Feedback.Trim());

    internal async Task RespondAsync(ApprovalChoice choice, string? feedback)
    {
        if (!IsPending || IsResponding || _respond is not { } respond)
            return;
        if (choice != ApprovalChoice.Deny && !CanAllow)
            return;
        IsResponding = true;
        Error = null;
        try
        {
            var applied = await respond(this, choice, feedback, _cancellation.Token);
            if (!applied)
                Trace.TraceInformation("[Approvals] Request {0} in session {1} was already settled.", RequestId, SessionId);
            Settle(applied ? choice switch
            {
                ApprovalChoice.AllowForChat => ApprovalOutcome.AllowedForChat,
                ApprovalChoice.AllowForProject => ApprovalOutcome.AllowedForProject,
                ApprovalChoice.Deny => ApprovalOutcome.Denied,
                ApprovalChoice.TurnOffSandbox => ApprovalOutcome.SandboxTurnedOff,
                _ => ApprovalOutcome.Allowed
            } : ApprovalOutcome.Expired);
        }
        catch (OperationCanceledException) when (!IsPending)
        {
        }
        catch (Exception error)
        {
            Trace.TraceWarning("[Approvals] Answering {0} in {1} failed: {2}", RequestId, SessionId, error);
            if (IsPending)
                Error = Loc.Get("Approval_ResponseFailed", error.Message);
        }
        finally
        {
            IsResponding = false;
        }
    }

    /// <summary>Ends the request; the card stays as a receipt of what happened.</summary>
    internal void Settle(ApprovalOutcome outcome)
    {
        if (!IsPending)
            return;
        IsFeedbackOpen = false;
        Outcome = outcome == ApprovalOutcome.Pending ? ApprovalOutcome.Expired : outcome;
        _respond = null;
        _cancellation.Cancel();
        _cancellation.Dispose();
    }
}
