using System.Text.Json;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.Remote;
using Lumi.ViewModels;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Xunit;
using static Lumi.Remote.Protocol.RemoteProtocol;

namespace Lumi.Tests;

/// <summary>What waits for approval on this PC, shown and answered on a phone or another PC.</summary>
[Collection("Headless UI")]
public sealed class RemoteApprovalTests
{
    [Fact]
    public Task AnAnswerFromAnotherScreenIsTheCardsOwn() => RunAsync(async (main, router, chat, project) =>
    {
        var answers = new List<PermissionDecision>();
        var card = Ask(main, chat, Command("git push origin main", "git push"), answers);

        var shown = Assert.Single(Status(main, chat).Approvals!);
        Assert.Equal((RemoteApprovalState.Waiting, card.Title, "git push origin main", true),
            (shown.State, shown.Title, shown.Subject, shown.IsCommand));
        Assert.Equal([ApprovalAnswers.Allow, ApprovalAnswers.AllowForChat, ApprovalAnswers.AllowForProject, ApprovalAnswers.Deny],
            shown.Answers);

        var result = await Answer(router, chat, shown.Id, ApprovalAnswers.AllowForProject);

        Assert.True(result.Ok, result.Error);
        Assert.IsType<PermissionDecisionApproveForSession>(Assert.Single(answers));
        Assert.Equal("git push", Assert.Single(project.ApprovalRules).Target);
        Assert.Equal((RemoteApprovalState.Allowed, card.ReceiptText), (result.Approval!.State, result.Approval.Receipt));

        // Every screen that shows the card hears how it went, until the next turn begins.
        Assert.Equal(result.Approval.Receipt, Assert.Single(Status(main, chat).Approvals!).Receipt);
        main.ChatVM.MarkTurnAttended(chat.Id);
        Assert.Null(Status(main, chat).Approvals);
    });

    [Fact]
    public Task OnlyWhatTheCardOffersIsTaken_AndALateAnswerHearsHowItWent() => RunAsync(async (main, router, chat, _) =>
    {
        var answers = new List<PermissionDecision>();
        var card = Ask(main, chat, Command("git push", "git push"), answers, alwaysAsk: true);
        var id = Assert.Single(Status(main, chat).Approvals!).Id;

        Assert.False((await Answer(router, chat, id, ApprovalAnswers.AllowForChat)).Ok);
        Assert.True(card.IsPending);
        Assert.Empty(answers);
        Assert.Empty(chat.ApprovalRules);

        await card.DenyCommand.ExecuteAsync(null);
        var late = await Answer(router, chat, id, ApprovalAnswers.Allow);

        Assert.False(late.Ok);
        Assert.Equal(RemoteApprovalState.Denied, late.Approval!.State);
        Assert.IsType<PermissionDecisionReject>(Assert.Single(answers));
        Assert.False((await Answer(router, chat, "session/unknown", ApprovalAnswers.Allow)).Ok);
    });

    [Fact]
    public Task ADenialCarriesItsNote() => RunAsync(async (main, router, chat, _) =>
    {
        var answers = new List<PermissionDecision>();
        Ask(main, chat, Command("rm -r build", "rm"), answers);

        await Answer(router, chat, Assert.Single(Status(main, chat).Approvals!).Id, ApprovalAnswers.Deny, "Use the clean script");

        Assert.Equal("Use the clean script", Assert.IsType<PermissionDecisionReject>(Assert.Single(answers)).Feedback);
    });

    [Fact]
    public Task WhatIsLongIsReadOnlyWhenOpened_AndThenWhole() => RunAsync(async (main, router, chat, _) =>
    {
        var command = "echo " + new string('a', 5_000) + " && rm -r /everything";
        Ask(main, chat, new PermissionPromptRequestWrite
        {
            FileName = "notes.md", Intention = "Write", Diff = "+a secret line", CanOfferSessionApproval = true
        }, []);
        Ask(main, chat, Command(command, "echo"), []);

        var status = Status(main, chat);
        Assert.Equal([RemoteApprovalDetails.Diff, RemoteApprovalDetails.Text], status.Approvals!.Select(shown => shown.Details));
        var json = JsonSerializer.Serialize(status, RemoteJsonContext.Default.RemoteChatStatus);
        Assert.DoesNotContain("a secret line", json);
        Assert.DoesNotContain("everything", json);

        Assert.Equal("+a secret line", await Read(status.Approvals![0].Id));
        Assert.Equal(command, await Read(status.Approvals![1].Id));

        async Task<string?> Read(string id) => (await router.ExecuteAsync(
            new RemoteCommand(Actions.GetApprovalDetails).With("chatId", chat.Id.ToString()).With("approvalId", id),
            CancellationToken.None)).Text;
    });

    private static Task<RemoteCommandResult> Answer(RemoteCommandRouter router, Chat chat, string id, string answer, string? note = null) =>
        router.ExecuteAsync(new RemoteCommand(Actions.AnswerApproval).With("chatId", chat.Id.ToString())
            .With("approvalId", id).With("answer", answer).With("note", note), CancellationToken.None);

    private static PermissionRequestViewModel Ask(
        MainViewModel main, Chat chat, PermissionPromptRequest request, List<PermissionDecision> answers, bool alwaysAsk = false) =>
        main.ChatVM.PresentPermissionRequest(chat, "session", Guid.NewGuid().ToString("N"), request, alwaysAsk, (decision, _, _) =>
        {
            answers.Add(decision);
            return Task.FromResult(true);
        })!;

    private static PermissionPromptRequestCommands Command(string text, string identifier) => new()
    {
        FullCommandText = text, Intention = "Publish the branch", CommandIdentifiers = [identifier], CanOfferSessionApproval = true
    };

    private static RemoteChatStatus Status(MainViewModel main, Chat chat) =>
        RemoteProjector.BuildStatus(main.DataStore, RemoteProjector.ResolveChatOwner(main, chat.Id)!, chat);

    private static async Task RunAsync(Func<MainViewModel, RemoteCommandRouter, Chat, Project, Task> test)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            Loc.Load("en");
            var project = new Project { Name = "Site" };
            var chat = new Chat
            {
                Title = "Release", ProjectId = project.Id, ApprovalMode = ApprovalMode.AskFirst,
                Messages = [new() { Role = "user", Content = "Push it" }]
            };
            var store = new DataStore(new AppData
            {
                Settings = new UserSettings { AutoGenerateTitles = false, SuggestFollowUps = false, AutoSaveChats = false },
                Projects = [project], Chats = [chat]
            });
            using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
                startBackgroundJobs: false, initializeCopilotOnStartup: false);
            await main.OpenChatByIdAsync(chat.Id);
            await test(main, new RemoteCommandRouter(store, main), chat, project);
        }, CancellationToken.None);
    }
}
