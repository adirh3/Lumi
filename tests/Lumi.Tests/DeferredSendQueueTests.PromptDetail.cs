using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using Xunit;

namespace Lumi.Tests;

/// <summary>Moving a chat to a model that calls for another prompt &amp; tool detail level than its session has.</summary>
public sealed partial class DeferredSendQueueTests
{
    [Fact]
    public async Task ModelWithAnotherPromptDetailPickedDuringTheModelCheck_StillSends_ThenReopensTheSession()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            var minimal = AddMinimalPromptModel(host);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var rpc = new AbortRpc { LiveModel = RunningModel, HoldNextModelRead = release };
            host.Chat.LastModelUsed = RunningModel;
            host.ViewModel.ApplyModelSelection(RunningModel, null);
            host.AttachSession(rpc);
            host.MarkSessionPromptDetail(PromptDetailLevel.Full);

            var sending = host.SendCoreAsync("follow-up");
            await rpc.ModelReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            host.ViewModel.SelectedModel = ByokConfigHelper.BuildModelToken(minimal);
            release.TrySetResult();
            await sending.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, rpc.SendCount);
            Assert.Equal(ByokConfigHelper.GetSessionModelId(minimal), rpc.ModelAtSend);
            Assert.False(host.IsSessionReadyForUse());
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ModelWithAnotherPromptDetailPickedMidReply_TakesOverWithTheNextMessage_WithoutSwitchNow()
    {
        await TestCopilot.Shared.ConnectAsync();
        using var host = DeferredSendHost.Create();
        var minimal = AddMinimalPromptModel(host);
        using var rpc = StartWorkingTurn(host);
        host.MarkSessionPromptDetail(PromptDetailLevel.Full);

        Assert.False(await host.PickModelAsync(ByokConfigHelper.BuildModelToken(minimal)));

        Assert.Empty(rpc.Operations);
        Assert.True(host.Runtime.PendingModelSwitch!.NeedsNewSession);
        Assert.False(host.ViewModel.CanSwitchModelNow);
    }

    [Fact]
    public async Task EditAfterStop_WithAModelThatCallsForAnotherPromptDetail_KeepsTheSessionsHistory()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            using var inference = new ByokSubagentIntegrationTests.LoopbackResponsesServer();
            var minimal = await OpenFullPromptSessionAsync(host, inference);
            var original = host.CachedSession!;
            host.Chat.Messages.Add(new ChatMessage { Role = "user", Content = "Seed the test session." });
            host.Chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "LOOPBACK_OK" });
            host.RebuildTranscript();

            var answered = inference.Requests.Count;
            var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            inference.BeforeReply = () => reply.Task;
            host.ViewModel.PromptText = "Draft the plan";
            await host.ViewModel.SendMessageCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => inference.Requests.Count > answered);
            Assert.Null(await host.StopGenerationAsync());
            var stopped = host.Chat.Messages.Last(static message => message.Role == "user");
            inference.BeforeReply = null;
            reply.TrySetResult();

            host.BeginEdit(stopped);
            host.ViewModel.SelectedModel = ByokConfigHelper.BuildModelToken(minimal);
            host.ViewModel.PromptText = "Draft the plan in two steps";
            await host.ViewModel.SendMessageCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(30));
            await WaitUntilAsync(() => inference.Requests.Any(request => request.Model == minimal.ModelId));

            Assert.Equal(original.SessionId, host.Chat.CopilotSessionId);
            Assert.Equal(PromptDetailLevel.Minimal, host.Runtime.SessionPromptDetail);
            var resent = inference.Requests.First(request => request.Model == minimal.ModelId).Body;
            Assert.Contains("Seed the test session.", resent);
            Assert.Contains("Draft the plan in two steps", resent);
            await WaitUntilAsync(() => !host.ViewModel.IsBusy);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ResumingAPausedChatThatKeptACommand_ReopensAtThePromptDetailItsNewModelCallsFor()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            using var inference = new ByokSubagentIntegrationTests.LoopbackResponsesServer();
            var minimal = await OpenFullPromptSessionAsync(host, inference);
            var original = host.CachedSession!;
            host.Chat.PauseNeedsContinuation = true;
            host.ViewModel.SetChatPaused(host.Chat, true);
            host.Runtime.IsSessionActive = true;
            host.ViewModel.SelectedModel = ByokConfigHelper.BuildModelToken(minimal);

            var error = await host.ViewModel.TrySetChatPausedAsync(host.Chat, false);

            Assert.True(error is null, error);
            Assert.Equal(original.SessionId, host.CachedSession?.SessionId);
            Assert.NotSame(original, host.CachedSession);
            Assert.Equal(PromptDetailLevel.Minimal, host.Runtime.SessionPromptDetail);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ModelPickedWhileTheSessionOpens_OpensItAtThatModelsPromptDetail()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            await TestCopilot.Shared.ConnectAsync();
            using var host = DeferredSendHost.Create();
            var full = AddOwnAccount(host);
            var minimal = AddMinimalPromptModel(host);
            host.DataStore.Data.Settings.UseBYOKOnly = true;
            host.Chat.LastModelUsed = full;
            host.ViewModel.ApplyModelSelection(full, reasoningEffort: null);

            var opening = host.ViewModel.EnsureSessionAsync(host.Chat, CancellationToken.None);
            Assert.False(opening.IsCompleted);
            host.ViewModel.SelectedModel = ByokConfigHelper.BuildModelToken(minimal);

            Assert.True(await opening);
            Assert.Equal(PromptDetailLevel.Minimal, host.Runtime.SessionPromptDetail);
        }, CancellationToken.None);
    }

    /// <summary>Opens the chat's session with the full prompt and one answered turn. Returns a registered model that
    /// calls for the minimal one.</summary>
    private static async Task<ByokModel> OpenFullPromptSessionAsync(
        DeferredSendHost host, ByokSubagentIntegrationTests.LoopbackResponsesServer inference)
    {
        var full = AddOwnAccount(host);
        var minimal = AddMinimalPromptModel(host);
        var settings = host.DataStore.Data.Settings;
        settings.UseBYOKOnly = true;
        settings.SuggestFollowUps = false;
        foreach (var endpoint in settings.ByokEndpoints)
        {
            endpoint.BaseUrl = inference.BaseUrl;
            endpoint.WireApi = "responses";
        }
        host.Chat.LastModelUsed = full;
        host.ViewModel.ApplyModelSelection(full, reasoningEffort: null);
        Assert.True(await host.ViewModel.EnsureSessionAsync(host.Chat, CancellationToken.None));
        Assert.Equal(PromptDetailLevel.Full, host.Runtime.SessionPromptDetail);
        await SeedSessionAsync(host.CachedSession!, "Seed the test session.");
        return minimal;
    }

    private static ByokModel AddMinimalPromptModel(DeferredSendHost host)
    {
        var settings = host.DataStore.Data.Settings;
        settings.ByokEndpoints.Add(new ByokEndpoint
        {
            Id = "e1", Name = "Local", ProviderType = "openai", BaseUrl = "https://api.example.com/v1",
            WireApi = "completions", ApiKeyMode = ByokApiKeyMode.None, IsEnabled = true
        });
        var model = new ByokModel
        {
            Id = "m1", EndpointId = "e1", ModelId = "local-model", DisplayName = "Local", IsEnabled = true,
            PromptDetail = PromptDetailLevel.Minimal
        };
        settings.ByokModels.Add(model);
        return model;
    }

    private sealed partial class DeferredSendHost
    {
        /// <summary>Records the level the attached session opened with.</summary>
        public void MarkSessionPromptDetail(PromptDetailLevel level)
            => ((ChatRuntimeState)Invoke("GetOrCreateRuntimeState", Chat.Id)!).SessionPromptDetail = level;
    }
}
