using Lumi.Mobile.ViewModels;
using Lumi.Remote.Protocol;
using Lumi.UI;
using StrataTheme.Controls;
using Xunit;
using static Lumi.Remote.Protocol.RemoteProtocol;

namespace Lumi.Mobile.Tests;

/// <summary>What waits for approval on the PC, as the phone and another PC's window show and answer it.</summary>
public sealed class ApprovalTests
{
    private readonly Guid _chatId = Guid.NewGuid();
    private readonly Pc _pc = new();
    private readonly MobileChatViewModel _chat;
    private RemoteApproval[] _listed = [];

    public ApprovalTests()
    {
        _chat = new MobileChatViewModel(_pc) { IsConnected = true };
        _chat.Reset(_chatId, "Release");
        Show(1, "ask", "step-1");
        _chat.IsConfirmingTranscript = false;
    }

    [Fact]
    public void TheCardStandsWhereTheWorkWaits_AndFoldsToHowItWent()
    {
        Say(Waiting("one"));
        var card = Assert.IsType<ApprovalItemViewModel>(Rows[^1]);
        Assert.True(_chat.HasPendingPermissionRequests);
        Assert.False(_chat.ShowsWorkingIndicator);
        Assert.Equal((StrataApprovalStatus.Pending, "git push", true, false),
            (card.CardStatus, card.Subject, card.ShowAllowForChat, card.ShowAllowForProject));

        // Work that goes on beside it lands above, and what comes once it is answered below.
        Show(2, "ask", "step-1", "step-2");
        Assert.Same(card, Rows[^1]);
        Say(Waiting("one") with { State = RemoteApprovalState.Allowed, Answers = [], Receipt = "Allowed by you" });
        Show(3, "ask", "step-1", "step-2", "step-3");
        Assert.Equal(["ask", "step-1", "step-2", "approval:one", "step-3"], Rows.Select(row => row.Id));
        Assert.Equal((StrataApprovalStatus.Approved, "Allowed by you"), (card.CardStatus, card.ReceiptText));
        Assert.False(_chat.HasPendingPermissionRequests);
        Assert.True(_chat.ShowsWorkingIndicator);
        // Its line stays though the PC no longer lists it, as it does on the PC.
        Say();
        Assert.Contains(card, Rows);

        // The work folds, and its receipt with it.
        Show(4, "ask", "fold", "answer");
        Assert.Equal(["ask", "fold", "answer"], Rows.Select(row => row.Id));
    }

    [Fact]
    public async Task AnAnswerGoesToThePcOnce_AndAnOldStatusDoesNotReopenIt()
    {
        Say(Waiting("one"));
        var card = Assert.IsType<ApprovalItemViewModel>(Rows[^1]);
        var reply = new TaskCompletionSource<RemoteCommandResult>();
        _pc.Reply = _ => reply.Task;

        var answering = card.AllowOnceCommand.ExecuteAsync(null);
        Assert.False(card.DenyCommand.CanExecute(null));
        Assert.Equal((_chatId.ToString(), "one", ApprovalAnswers.Allow),
            (Assert.Single(_pc.Commands).Get("chatId"), _pc.Commands[0].Get("approvalId"), _pc.Commands[0].Get("answer")));

        reply.SetResult(new RemoteCommandResult
        {
            Ok = true, Approval = Waiting("one") with { State = RemoteApprovalState.Allowed, Answers = [], Receipt = "Allowed by you" }
        });
        await answering;
        Say(Waiting("one"));

        Assert.Equal((StrataApprovalStatus.Approved, null), (card.CardStatus, card.Error));
        Assert.False(_chat.HasPendingPermissionRequests);
    }

    [Fact]
    public async Task ARefusedAnswerKeepsTheCard_AndOneThatCameTooLateShowsWhatHappened()
    {
        Say(Waiting("one"), Waiting("two"));
        var (first, second) = ((ApprovalItemViewModel)Rows[^2], (ApprovalItemViewModel)Rows[^1]);

        _pc.Reply = _ => Task.FromResult(new RemoteCommandResult { Error = "Can't reach your PC" });
        await first.DenyCommand.ExecuteAsync(null);
        Assert.Equal((true, "Can't reach your PC"), (first.IsPending, first.Error));
        Assert.True(first.DenyCommand.CanExecute(null));

        _pc.Reply = _ => Task.FromResult(new RemoteCommandResult
        {
            Error = "Denied by you", Approval = Waiting("two") with { State = RemoteApprovalState.Denied, Answers = [], Receipt = "Denied by you" }
        });
        await second.AllowOnceCommand.ExecuteAsync(null);
        Assert.Equal((StrataApprovalStatus.Denied, "Denied by you", null), (second.CardStatus, second.ReceiptText, second.Error));
    }

    [Fact]
    public async Task AllowAllLeavesOutWhatNeedsItsOwnAnswer()
    {
        Say(Waiting("one"), Waiting("escape") with { CanAllowInBulk = false }, Waiting("two"));
        Assert.True(_chat.CanAllowAllPendingApprovals);

        await _chat.AllowAllPendingApprovalsCommand.ExecuteAsync(null);

        Assert.Equal(["one", "two"], _pc.Commands.Select(command => command.Get("approvalId")));
    }

    [Fact]
    public void ALongCommandCanBeReadInFullInADevicesWindowWithoutAnotherRequest()
    {
        _pc.ShowsLikePc = true;
        var command = "dotnet test " + string.Join(' ', Enumerable.Repeat("--filter Category=Unit", 12));
        Say(Waiting("one") with { Subject = command });
        var card = Assert.IsType<ApprovalItemViewModel>(Rows[^1]);
        Assert.True(card.HasAnyDetail);
        card.AreDetailsOpen = true;
        Assert.Equal(command, card.Detail);
        Assert.Empty(_pc.Commands);
    }

    [Fact]
    public async Task DetailsAreReadOnceOpened()
    {
        Say(Waiting("one") with { Details = RemoteApprovalDetails.Diff });
        IApprovalRequest card = Assert.IsType<ApprovalItemViewModel>(Rows[^1]);
        Assert.True(card.HasAnyDetail);
        Assert.Empty(_pc.Commands);

        _pc.Reply = _ => Task.FromResult(new RemoteCommandResult { Ok = true, Text = "+hello" });
        card.AreDetailsOpen = true;
        await Task.Yield();
        card.AreDetailsOpen = false;
        card.AreDetailsOpen = true;

        Assert.Equal(Actions.GetApprovalDetails, Assert.Single(_pc.Commands).Action);
        Assert.Equal((true, "+hello"), (card.HasDiff, card.Diff));
    }

    [Fact]
    public void NothingIsAnsweredBeforeThePcConfirmsTheChat_AndACardThatIsOverLeaves()
    {
        Say(Waiting("one"));
        var card = Assert.IsType<ApprovalItemViewModel>(Rows[^1]);

        _chat.IsConfirmingTranscript = true;
        Assert.False(card.AllowOnceCommand.CanExecute(null));
        _chat.IsConfirmingTranscript = false;
        Assert.True(card.AllowOnceCommand.CanExecute(null));

        Say();
        Assert.DoesNotContain(card, Rows);
        Assert.False(_chat.HasPendingPermissionRequests);
    }

    [Fact]
    public void WhatTheUserOpenedAndWroteStaysWhileTheChatGoesOn()
    {
        Say(Waiting("one") with { Subject = new string('a', 200) });
        var card = Assert.IsType<ApprovalItemViewModel>(Rows[^1]);
        card.AreDetailsOpen = true;
        card.OpenFeedbackCommand.Execute(null);
        card.Feedback = "Use the clean script";
        Assert.True(_chat.HasUnsentWork);

        // Another request arrives, the work goes on beside them, and the phone reads the chat again.
        Say(_listed[0], Waiting("two"));
        Show(2, "ask", "step-1", "step-2");
        _chat.IsConfirmingTranscript = true;
        Show(3, "ask", "step-1", "step-2", "step-3");
        _chat.IsConfirmingTranscript = false;

        Assert.Same(card, Rows[^2]);
        Assert.Equal((true, true, "Use the clean script"), (card.AreDetailsOpen, card.IsFeedbackOpen, card.Feedback));
    }

    private IReadOnlyList<TranscriptItemViewModel> Rows => _chat.Turns[^1].DisplayItems;

    private static RemoteApproval Waiting(string id) => new()
    {
        Id = id, Title = "Run a command", Subject = "git push", IsCommand = true, AllowLabel = "Allow", CanAllowInBulk = true,
        Answers = [ApprovalAnswers.Allow, ApprovalAnswers.AllowForChat, ApprovalAnswers.Deny]
    };

    private void Say(params RemoteApproval[] approvals)
    {
        _listed = approvals;
        _chat.ApplyStatus(new RemoteChatStatus
        {
            ChatId = _chatId, IsBusy = true, IsSessionActive = true,
            IsAwaitingInput = approvals.Any(approval => approval.State == RemoteApprovalState.Waiting),
            Approvals = approvals.Length == 0 ? null : [.. approvals]
        });
    }

    private void Show(long revision, params string[] rows) => _chat.ApplyTranscript(new RemoteTranscript
    {
        ChatId = _chatId, Revision = revision, IsLatestWindow = true, TotalRawMessageCount = rows.Length,
        Status = new RemoteChatStatus
        {
            ChatId = _chatId, IsBusy = true, IsSessionActive = true, Approvals = [.. _listed]
        },
        Turns =
        [
            new RemoteTranscriptTurn
            {
                Id = "turn",
                Items = [.. rows.Select((id, index) => new RemoteTranscriptItem
                {
                    Id = id, Kind = index == 0 ? ItemKinds.User : ItemKinds.Assistant, Text = id
                })]
            }
        ]
    });

    private sealed class Pc : IRemoteCommandSink, IRemoteActivityDetailSink
    {
        public bool ShowsLikePc { get; set; }
        public Task<RemoteActivityDetails?> GetActivityDetailsAsync(Guid chatId, string cardId, string? stepId) =>
            throw new NotSupportedException();

        public List<RemoteCommand> Commands { get; } = [];
        public Func<RemoteCommand, Task<RemoteCommandResult>>? Reply { get; set; }

        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command)
        {
            Commands.Add(command);
            return Reply?.Invoke(command) ?? Task.FromResult(new RemoteCommandResult { Ok = true });
        }

        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) =>
            Task.FromResult(new RemoteUploadResponse { Ok = true });
    }
}
