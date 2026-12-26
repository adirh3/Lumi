using System.Diagnostics;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using Lumi.Remote.Protocol;
using Lumi.UI;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

// What waits for the user's approval. The PC lists it with the chat's status, since it is live state of its own rather than
// a message, and this chat puts the cards where the work waits.
public sealed partial class MobileChatViewModel : IApprovalsWaiting
{
    private readonly List<ApprovalItemViewModel> _approvals = [];

    public bool HasPendingPermissionRequests => _approvals.Exists(static approval => approval.IsPending);

    public string ApprovalsWaitingText => _approvals.Count(static approval => approval.IsPending) is > 1 and var count
        ? Strings.Get("Approval_WaitingMany", count)
        : Strings.Get("Approval_WaitingOne");

    public bool CanAllowAllPendingApprovals => _approvals.Count(static approval => approval.CanAllowInBulk) > 1;

    public string AllowAllApprovalsLabel =>
        Strings.Get("Approval_AllowAll", _approvals.Count(static approval => approval.CanAllowInBulk));

    ICommand IApprovalsWaiting.ReviewPendingApprovalsCommand => ReviewPendingApprovalsCommand;
    ICommand IApprovalsWaiting.AllowAllPendingApprovalsCommand => AllowAllPendingApprovalsCommand;

    /// <summary>The cards that wait are to come into view, at the end of the chat.</summary>
    public event Action? ReviewApprovalsRequested;

    [RelayCommand]
    private void ReviewPendingApprovals() => ReviewApprovalsRequested?.Invoke();

    [RelayCommand]
    private async Task AllowAllPendingApprovalsAsync()
    {
        foreach (var approval in _approvals.Where(static approval => approval.CanAllowInBulk).ToList())
            await AnswerApprovalAsync(approval, RemoteProtocol.ApprovalAnswers.Allow);
    }

    /// <summary>
    /// Shows what the PC lists. That includes what this turn got an answer to, so a card shown here folds to the line that
    /// says how it went, wherever it was answered, and stays that line. One this chat never showed waiting has no place here.
    /// </summary>
    private void SyncApprovals(IReadOnlyList<RemoteApproval>? listed)
    {
        listed ??= [];
        var changed = _approvals.RemoveAll(shown => shown is { IsPending: true, IsResponding: false }
            && listed.All(approval => approval.Id != shown.ApprovalId)) > 0;
        foreach (var approval in listed)
        {
            if (_approvals.Find(shown => shown.ApprovalId == approval.Id) is { } shown)
            {
                changed |= shown.Apply(approval);
            }
            else if (approval.State == RemoteApprovalState.Waiting)
            {
                var card = new ApprovalItemViewModel(this, ChatId, approval);
                if (_hasAuthoritativeTranscript && !IsApplyingTranscript)
                    card.RequestEntranceAnimation();
                _approvals.Add(card);
                changed = true;
            }
        }

        if (changed)
            ShowApprovals();
    }

    private void ResetApprovals()
    {
        _approvals.Clear();
        ShowApprovals();
    }

    private void ShowApprovals()
    {
        PlaceApprovals();
        OnPropertyChanged(nameof(HasPendingPermissionRequests));
        OnPropertyChanged(nameof(ApprovalsWaitingText));
        OnPropertyChanged(nameof(CanAllowAllPendingApprovals));
        OnPropertyChanged(nameof(AllowAllApprovalsLabel));
        OnPropertyChanged(nameof(ShowsWorkingIndicator));
    }

    /// <summary>
    /// A card stays with the row it followed, as on the PC, so a message sent meanwhile lands below it. A new one goes to the
    /// end of the chat, which an earlier page of the conversation doesn't show. A live fold takes its rows' receipts with it.
    /// </summary>
    private void PlaceApprovals()
    {
        var places = _approvals.ToLookup(approval => !IsLatestWindow ? null
            : Turns.LastOrDefault(turn => turn.Items.Any(item => item.Id == approval.Follows))
              ?? (approval.IsPending ? Turns.LastOrDefault() : null));
        foreach (var turn in Turns)
            turn.ShowApprovals([.. places[turn]]);
        if (IsLatestWindow)
            _approvals.RemoveAll(approval => !approval.IsPending && places[null].Contains(approval));
    }

    private void RefreshApprovalActions()
    {
        foreach (var approval in _approvals)
            approval.RefreshActions();
    }

    /// <summary>
    /// Gives the PC an answer and shows how the request stands then. One that was answered there first, or ended, says so.
    /// The answer goes to the chat the card belongs to, whichever is open by the time it is sent.
    /// </summary>
    internal async Task AnswerApprovalAsync(ApprovalItemViewModel approval, string answer, string? note = null)
    {
        if (!CanAnswerRequests || approval.IsResponding || !approval.Offers(answer))
            return;

        var host = Volatile.Read(ref _hostGeneration);
        approval.IsResponding = true;
        approval.Error = null;
        var result = await SendApprovalCommandAsync(approval, new RemoteCommand(RemoteProtocol.Actions.AnswerApproval)
            .With("answer", answer).With("note", note));
        approval.IsResponding = false;
        if (!IsCurrentHost(host))
            return;

        if (result.Approval is { } now && approval.Apply(now) && _approvals.Contains(approval))
            ShowApprovals();
        if (approval.IsPending)
            approval.Error = result.Error ?? Strings.Get(result.IsOutcomeUnknown ? "InteractionUnconfirmed" : "InteractionSaveFailed");
    }

    /// <returns>What stands behind the card's Details, or null when it can't be read.</returns>
    internal async Task<string?> ReadApprovalDetailsAsync(ApprovalItemViewModel approval) =>
        (await SendApprovalCommandAsync(approval, new RemoteCommand(RemoteProtocol.Actions.GetApprovalDetails))).Text;

    private async Task<RemoteCommandResult> SendApprovalCommandAsync(ApprovalItemViewModel approval, RemoteCommand command)
    {
        try
        {
            return await _sink.SendCommandAsync(command
                .With("chatId", approval.ChatId.ToString())
                .With("approvalId", approval.ApprovalId));
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Mobile] {command.Action} failed: {ex}");
            return new RemoteCommandResult { IsOutcomeUnknown = true };
        }
    }
}
