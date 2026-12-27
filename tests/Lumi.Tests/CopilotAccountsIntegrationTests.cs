using System.Collections;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Threading;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.Acp;
using Lumi.Services.Capabilities;
using Lumi.Services.Remote;
using Lumi.Services.Storage;
using Lumi.ViewModels;
using Lumi.Views.Controls;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using StreamJsonRpc;
using Xunit;
using JsonRpc = StreamJsonRpc.JsonRpc;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class CopilotAccountsIntegrationTests
{
    [Fact]
    public async Task BundledRuntimeSupportsAccountDiscoveryAndSessionIdentityWithoutSigningIn()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        var home = Path.Combine(TestProfile.Root, "copilot-account-contract");
        Directory.CreateDirectory(home);
        var options = CopilotService.BuildClientOptions(TestCopilot.BundledRuntimePath);
        var runtime = (ChildProcessRuntimeConnection)options.Runtime!;
        runtime.BaseDirectory = home;
        var env = Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
            .Where(entry => !((string)entry.Key).Contains("TOKEN", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.OrdinalIgnoreCase);
        env["COPILOT_HOME"] = home;
        env["GH_CONFIG_DIR"] = home;
        env["COPILOT_TELEMETRY_DISABLED"] = "true";
        runtime.Environment = env;
        options.GitHub = new ClientGitHubOptions { UseLoggedInUser = false };
        await using var client = new CopilotClient(options);
        await client.StartAsync(ct);
        Assert.Empty(await client.Rpc.Account.ListAsync(ct));
        await using var session = await client.CreateSessionAsync(
            SessionConfigBuilder.BuildLightweight(new LightweightSessionOptions { SystemPrompt = "" }), ct);
        Assert.Null(await session.Rpc.Account.GetActiveAsync(ct));
        var unavailable = await Assert.ThrowsAsync<Microsoft.Copilot.RemoteRpcException>(
            () => session.Rpc.Account.SetActiveAsync("lumi-fixture-unavailable", ct));
        Assert.NotEqual(-32601, unavailable.ErrorCode); // The runtime rejected the account, not the RPC.
    }

    [Fact]
    public async Task AgentServiceKeepsTheSelectedAccountAcrossDetachAndResume()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        await using var runtime = new AccountRuntime(startWithWorkSaved: true);
        await runtime.StartAsync(ct);
        await using var connection = new TestCopilot.SimulatedConnection(runtime.Client);
        IAgentService service = TestCopilot.Shared;
        var model = CopilotAccountSelection.For("github:work", AccountRuntime.SharedModel);
        var settings = new UserSettings { PreferredModel = model };
        TestCopilot.Shared.SetSettingsProvider(() => settings);
        try
        {
            await service.GetModelsAsync(ct);
            string id;
            await using (var session = await service.CreateSessionAsync(SessionConfigBuilder.Build(
                null, model, TestProfile.Root, null, null, null, null, null, null, null, null,
                enableCapabilityDiscovery: false), ct))
            {
                id = session.SessionId;
                await session.SendAsync(new MessageOptions { Prompt = "first" }, ct);
                await session.AbortAsync(ct);
            }
            Assert.Equal(1, runtime.Aborts);
            Assert.Equal(id, Assert.Single(runtime.DestroyedSessions));
            await using var resumed = await service.ResumeSessionAsync(id, SessionConfigBuilder.BuildForResume(
                null, model, TestProfile.Root, null, null, null, null, null, null, null, null,
                enableCapabilityDiscovery: false), ct);
            await resumed.SendAsync(new MessageOptions { Prompt = "second" }, ct);
            Assert.Equal(id, resumed.SessionId);
            Assert.Equal(("github:work", AccountRuntime.SharedModel), runtime.Sent["first"]);
            Assert.Equal(runtime.Sent["first"], runtime.Sent["second"]);
        }
        finally
        {
            TestCopilot.Shared.SetSettingsProvider(null);
        }
    }

    [SkippableFact]
    public async Task ParallelDesktopChatsStopAndReleaseOnlyTheirOwnRuntime()
    {
        var service = AcpPeer.Service();
        using var ui = HeadlessTestSession.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        await ui.Dispatch(async () =>
        {
            await using var sdk = new AccountRuntime(startWithWorkSaved: true);
            await sdk.StartAsync(ct);
            await using var connection = new TestCopilot.SimulatedConnection(sdk.Client);
            var copilot = TestCopilot.Shared;
            await copilot.GetModelCatalogAsync(ct);
            var work = CopilotAccountSelection.For("github:work", AccountRuntime.SharedModel);
            var cli = new AgentRuntime("local", "Local CLI", service);
            var data = new DataStore(new AppData
            {
                Settings = new()
                {
                    PreferredModel = work, AutoSaveChats = false, NotificationsEnabled = false,
                    AutoGenerateTitles = false, EnableMemoryAutoSave = false, SuggestFollowUps = false
                }
            });
            using var catalog = new CapabilityCatalog(new LumiCapabilityProvider(data));
            using var surfaces = new ChatSurfaceRegistry();
            using var store = new ChatSessionStore(data, copilot, surfaces, static (vm, chat) => vm.LoadChatAsync(chat),
                capabilityCatalog: catalog, agentRuntimes: new AgentRuntimeRegistry(copilot, cli));
            var native = store.AcquireDraft(null);
            var external = store.AcquireDraft(null);
            external.SelectedModel = cli.Selection();
            external.PromptText = "js{say('Waiting'); await sleep(60000)}js";
            var waiting = external.SendMessageCommand.ExecuteAsync(null);
            while (!external.Messages.Any(m => m.IsStreaming))
                await Task.Delay(10, ct);
            var chat = Assert.IsType<Chat>(external.CurrentChat);
            var session = Assert.IsAssignableFrom<IAgentSession>(external.CachedSession(chat.Id));
            Assert.Same(cli.Service, session.Service);
            Assert.Equal(0, sdk.CreatedSessions);

            native.PromptText = "native only";
            await native.SendMessageCommand.ExecuteAsync(null).WaitAsync(ct);
            Assert.True(native.IsBusy);
            Assert.True(external.IsBusy);
            Assert.Equal(("github:work", AccountRuntime.SharedModel), sdk.Sent["native only"]);
            await native.StopGenerationCommand.ExecuteAsync(null).WaitAsync(ct);
            Assert.Equal(1, sdk.Aborts);
            Assert.True(external.IsBusy);
            Assert.Same(session, external.CachedSession(chat.Id));
            Assert.True(session.IsConnected);

            await external.StopGenerationCommand.ExecuteAsync(null).WaitAsync(ct);
            await waiting.WaitAsync(ct);
            external.PromptText = "js{say(state.model+':'+state.effort)}js";
            await external.SendMessageCommand.ExecuteAsync(null).WaitAsync(ct);
            while (external.IsBusy || external.OwnsLiveChat(chat.Id))
                await Task.Delay(10, ct);
            Assert.Equal("flash:low", chat.Messages.Last().Content);
            store.CleanupChat(chat.Id);
            await external.AwaitPendingSessionReleaseAsync(chat.Id, ct);
            Assert.False(session.IsConnected);
            Assert.Equal(1, sdk.Aborts);
            Assert.Single(sdk.Sent);
            Assert.Equal(1, sdk.CreatedSessions);
            Assert.Empty(sdk.DestroyedSessions);
            var nativeChat = Assert.IsType<Chat>(native.CurrentChat);
            Assert.Same(copilot, native.CachedSession(nativeChat.Id)?.Service);
            store.Dispose();
            await native.AwaitPendingSessionReleaseAsync(nativeChat.Id, ct);
            Assert.Equal(nativeChat.CopilotSessionId, Assert.Single(sdk.DestroyedSessions));
        }, ct);
    }

    [Fact]
    public async Task AddAccountListsBothAndRoutesSameModelToThePickedAccountOnSwitchAndResume()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            Loc.Load("en");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            await using var runtime = new AccountRuntime();
            await runtime.StartAsync(ct);
            await using var connection = new TestCopilot.SimulatedConnection(runtime.Client);
            var copilot = TestCopilot.Shared;
            var store = new DataStore(new AppData { Settings = new UserSettings
            {
                PreferredModel = AccountRuntime.SharedModel, EnableMemoryAutoSave = false, AutoSaveChats = false
            } });
            copilot.SetSettingsProvider(() => store.Data.Settings);
            using var main = new MainViewModel(store, copilot, new UpdateService(),
                startBackgroundJobs: false, initializeCopilotOnStartup: false);
            var vm = main.SettingsVM.EasyConnect;
            main.LoginVM.GitHubLogin = "personal";
            main.LoginVM.IsAuthenticated = true;
            Assert.Single((await copilot.GetModelCatalogAsync(ct)).Accounts);
            var view = new EasyConnectView { DataContext = vm };
            var window = new Window { Width = 620, Height = 680, Content = view };
            window.Show();
            try
            {
                vm.OpenGalleryCommand.Execute(null);
                vm.Providers.Single(card => card.Profile.IsCopilot).OpenCommand.Execute(null);
                var signingIn = main.LoginVM.AddAccountCommand.ExecutionTask;
                Assert.NotNull(signingIn);
                Assert.True(await Task.WhenAny(runtime.LoginWaiting.Task, signingIn).WaitAsync(ct)
                    == runtime.LoginWaiting.Task, vm.GitHubError);
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
                Assert.True(view.FindControl<Border>("GitHubSignInPanel")!.IsEffectivelyVisible);
                Assert.Equal("ABCD-1234", vm.GitHubDeviceCode);
                runtime.ApproveLogin.TrySetResult();
                await signingIn.WaitAsync(ct);
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
                Assert.False(vm.HasGitHubError, vm.GitHubError);
                Assert.Equal("personal", (await runtime.Client.GetAuthStatusAsync(ct)).Login);
                Assert.Equal("github:personal", store.Data.Settings.CopilotPrimaryAccount?.Id);
                Assert.Equal(AccountRuntime.SharedModel, store.Data.Settings.PreferredModel);
                Assert.Contains("personal", vm.GitHubDescription);
                var secondaryCard = Assert.Single(vm.GitHubAccounts);
                Assert.Equal("GitHub Copilot", secondaryCard.Name);
                Assert.Contains("work", secondaryCard.Description);
                await main.SettingsVM.RefreshQuotaAsync();
                Assert.Equal(100L, vm.GitHubUsage?.Total);
                Assert.Equal(20L, secondaryCard.Usage?.Total);
                Assert.Contains("github:personal", runtime.QuotaAccountIds);
                Assert.Contains("github:work", runtime.QuotaAccountIds);

                var personalModel = CopilotAccountSelection.For("github:personal", AccountRuntime.SharedModel);
                var workModel = CopilotAccountSelection.For("github:work", AccountRuntime.SharedModel);
                var rows = main.ChatVM.ModelOptions.Where(model => model.DisplayName == "GPT 6 Luna").ToArray();
                Assert.Equal([personalModel, workModel], rows.Select(model => model.Id));
                Assert.Equal(["GitHub Copilot · @personal", "GitHub Copilot · @work"], rows.Select(model => model.ProviderName));
                Assert.Contains(AccountRuntime.SharedModel, rows[0].SelectionAliases);
                Assert.Contains("claude-haiku-5.5", main.ChatVM.AvailableModels);
                Assert.DoesNotContain("gpt-5.5", main.ChatVM.AvailableModels);
                Assert.Contains(CopilotAccountSelection.For("github:work", "gpt-5.5"), main.ChatVM.AvailableModels);
                var phone = RemoteProjector.BuildSettings(store, main.ChatVM.AvailableModels.ToArray(), main.ChatVM);
                Assert.Equal(rows.Select(row => row.ProviderName),
                    phone.ModelOptions.Where(row => row.DisplayName == "GPT 6 Luna").Select(row => row.Account));

                CreateSessionOptions Create(string model) => SessionConfigBuilder.Build(
                    null, model, TestProfile.Root, null, null, null, null, null, null, null, null,
                    enableCapabilityDiscovery: false);
                var personal = await copilot.CreateSessionAsync(Create(AccountRuntime.SharedModel), ct);
                Assert.False(copilot.WouldChangeGitHubAccount(personal, AccountRuntime.SharedModel));
                Assert.False(copilot.WouldChangeGitHubAccount(personal, personalModel));
                Assert.True(copilot.WouldChangeGitHubAccount(personal, workModel));
                // Simulate a managed-policy settlement race on the first open:
                // OpenOnGitHubAccountAsync deletes the poisoned session and retries cleanly once.
                runtime.FailNextAwaitApplied = true;
                var work = await copilot.CreateSessionAsync(Create(workModel), ct);
                await personal.SendAsync(new MessageOptions { Prompt = "personal" }, ct);
                await work.SendAsync(new MessageOptions { Prompt = "work" }, ct);

                // Picking the other account for the same model settles managed policy before and after switching,
                // without creating a new session or affecting sibling sessions.
                runtime.SessionOps.Clear();
                await copilot.SelectGitHubAccountAsync(personal, workModel, ct);
                Assert.Equal(["awaitApplied", "setActive:github:work", "awaitApplied"], runtime.SessionOps);
                await personal.SendAsync(new MessageOptions { Prompt = "switched" }, ct);
                Assert.Equal(3, runtime.CreatedSessions); // personal + failed work + clean retry (authenticate uses no session).
                Assert.Equal(("github:work", AccountRuntime.SharedModel), runtime.Sent["switched"]);
                await copilot.SelectGitHubAccountAsync(personal, AccountRuntime.SharedModel, ct);
                await personal.SendAsync(new MessageOptions { Prompt = "switch back" }, ct);
                Assert.Equal(("github:personal", AccountRuntime.SharedModel), runtime.Sent["switch back"]);

                await copilot.ReleaseSessionAsync(work);
                var resumed = await copilot.ResumeSessionAsync(work.SessionId, SessionConfigBuilder.BuildForResume(
                    null, workModel, TestProfile.Root, null, null, null, null, null, null, null, null,
                    enableCapabilityDiscovery: false), ct);
                Assert.Equal(work.SessionId, resumed.SessionId);
                Assert.True(copilot.HasTrackedAccount(resumed));
                await resumed.SendAsync(new MessageOptions { Prompt = "resumed" }, ct);

                Assert.Equal(("github:personal", AccountRuntime.SharedModel), runtime.Sent["personal"]);
                Assert.Equal(("github:work", AccountRuntime.SharedModel), runtime.Sent["work"]);
                Assert.Equal(("github:work", AccountRuntime.SharedModel), runtime.Sent["resumed"]);
                runtime.IgnoreAccountSwitch = true;
                await Assert.ThrowsAsync<CopilotAccountUnavailableException>(
                    () => copilot.SelectGitHubAccountAsync(resumed, personalModel, ct));
                runtime.IgnoreAccountSwitch = false;
                await Assert.Single(vm.GitHubAccounts).SignOutCommand.ExecuteAsync(null).WaitAsync(ct);
                Assert.Empty(vm.GitHubAccounts);
                Assert.Null(store.Data.Settings.CopilotPrimaryAccount);
                var sessionsBeforeUnavailable = runtime.CreatedSessions;
                await Assert.ThrowsAsync<CopilotAccountUnavailableException>(() => copilot.CreateSessionAsync(Create(workModel), ct));
                Assert.Equal(sessionsBeforeUnavailable, runtime.CreatedSessions);
                await Assert.ThrowsAsync<CopilotAccountUnavailableException>(
                    () => copilot.SelectGitHubAccountAsync(resumed, workModel, ct));
                await copilot.SelectGitHubAccountAsync(personal, personalModel, ct);
                await personal.SendAsync(new MessageOptions { Prompt = "still connected" }, ct);
                Assert.Equal(("github:personal", AccountRuntime.SharedModel), runtime.Sent["still connected"]);
                await copilot.ReleaseSessionAsync(resumed);
                await copilot.ReleaseSessionAsync(personal);
            }
            finally
            {
                window.Close();
                copilot.SetSettingsProvider(null);
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MultiProviderCatalog_BindsGitHubAccountModelsAndSkipsBindingForByokModels(bool extensions)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        await using var runtime = new AccountRuntime { WorkSaved = true, AllowModelOnCreate = true };
        await runtime.StartAsync(ct);
        await using var connection = new TestCopilot.SimulatedConnection(runtime.Client);
        var copilot = TestCopilot.Shared;

        var endpoint = new ByokEndpoint
        {
            Id = "own-ep", Name = "Own account", ProviderType = "openai", BaseUrl = "https://own.example/v1",
            WireApi = "responses", ApiKeyMode = ByokApiKeyMode.None, IsEnabled = true
        };
        var byokModel = new ByokModel
        {
            Id = "own-model", EndpointId = endpoint.Id, ModelId = "gpt-wire", DisplayName = "Own Model", IsEnabled = true
        };
        var settings = new UserSettings
        {
            PreferredModel = AccountRuntime.SharedModel,
            CopilotPrimaryAccount = new CopilotPrimaryAccount("github:personal", "personal", "https://github.com"),
            ByokEndpoints = [endpoint],
            ByokModels = [byokModel],
        };
        copilot.SetSettingsProvider(() => settings);
        try
        {
            _ = await copilot.GetModelCatalogAsync(ct);
            var catalog = await ByokConfigHelper.BuildSessionCatalogAsync(settings, ct: ct);
            var workModel = CopilotAccountSelection.For("github:work", AccountRuntime.SharedModel);
            var byokSessionModel = ByokConfigHelper.GetSessionModelId(byokModel);

            // Opening on a qualified GitHub account with a populated BYOK catalog must still bind the account.
            var workConfig = SessionConfigBuilder.Build(
                null, workModel, TestProfile.Root, null, null, null, null, null, null, null, null,
                enableCapabilityDiscovery: extensions, byokCatalog: catalog, disableGitHubCapi: false);
            workConfig.Extensions.Enabled = extensions;
            var workSession = await copilot.CreateSessionAsync(workConfig, ct);
            Assert.True(copilot.HasTrackedAccount(workSession));
            Assert.Equal("github:work", copilot.GetAppliedAccountId(workSession));
            Assert.Equal(extensions ? "github:work" : null, runtime.ExtensionOwners.GetValueOrDefault(workSession.SessionId));
            await workSession.SendAsync(new MessageOptions { Prompt = "work-with-catalog" }, ct);
            Assert.Equal(("github:work", AccountRuntime.SharedModel), runtime.Sent["work-with-catalog"]);

            // Resuming on a qualified GitHub account must keep explicit Capi.Enabled=true so a session
            // created under BYOK-only mode re-enables Copilot inference.
            await copilot.ReleaseSessionAsync(workSession);
            var resumeConfig = SessionConfigBuilder.BuildForResume(
                null, workModel, TestProfile.Root, null, null, null, null, null, null, null, null,
                enableCapabilityDiscovery: extensions, byokCatalog: catalog, disableGitHubCapi: false);
            resumeConfig.Extensions.Enabled = extensions;
            var resumed = await copilot.ResumeSessionAsync(workSession.SessionId, resumeConfig, ct);
            Assert.True(runtime.LastResumeCapiEnabled);
            Assert.Equal(workSession.SessionId, resumed.SessionId);
            Assert.Equal(extensions ? "github:work" : null, runtime.ExtensionOwners.GetValueOrDefault(resumed.SessionId));
            Assert.Equal("github:work", copilot.GetAppliedAccountId(resumed));
            if (extensions)
                await Assert.ThrowsAsync<CopilotAccountReloadRequiredException>(
                    () => copilot.SelectGitHubAccountAsync(resumed, AccountRuntime.SharedModel, ct));
            await copilot.ReleaseSessionAsync(resumed);

            // Opening on a BYOK model must NOT run GitHub account binding even when multiple GitHub accounts exist.
            runtime.SessionOps.Clear();
            var byokConfig = SessionConfigBuilder.Build(
                null, byokSessionModel, TestProfile.Root, null, null, null, null, null, null, null, null,
                enableCapabilityDiscovery: false, byokCatalog: catalog, disableGitHubCapi: false);
            var byokSession = await copilot.CreateSessionAsync(byokConfig, ct);
            Assert.False(copilot.HasTrackedAccount(byokSession));
            Assert.Empty(runtime.SessionOps);
            Assert.Equal(byokSessionModel, runtime.LastCreatedModel);
            // An untracked BYOK-started session may sit on any ambient GitHub account, so switching to
            // any GitHub account model (including the primary) must be treated as an account change.
            var personalModel = CopilotAccountSelection.For("github:personal", AccountRuntime.SharedModel);
            Assert.True(copilot.WouldChangeGitHubAccount(byokSession, personalModel));
            Assert.True(copilot.WouldChangeGitHubAccount(byokSession, AccountRuntime.SharedModel));
            Assert.True(copilot.WouldChangeGitHubAccount(byokSession, workModel));
            Assert.False(copilot.WouldChangeGitHubAccount(byokSession, ByokConfigHelper.BuildModelToken(byokModel)));
            await copilot.ReleaseSessionAsync(byokSession);
        }
        finally
        {
            copilot.SetSettingsProvider(null);
        }
    }

    [Fact]
    public void SessionModelSelectionPreservesAccountPrefixForFusionTiers()
    {
        var qualifiedAuto = CopilotAccountSelection.For("github:work", "auto");
        Assert.Equal(
            CopilotAccountSelection.For("github:work", "auto:hydrafusion"),
            CopilotModelCatalog.GetSessionModelSelection(qualifiedAuto, new AutoTier("hydrafusion")));
        Assert.Equal(
            "auto:hydrafusion",
            CopilotModelCatalog.GetSessionModelSelection("auto", new AutoTier("hydrafusion")));
    }

    [Fact]
    public void SignOutIdentityNormalizesGitHubHostScheme()
    {
        var stored = new Microsoft.Copilot.Rpc.AuthIdentity
        {
            Type = Microsoft.Copilot.Rpc.AuthInfoType.User,
            Host = "https://github.com",
            Login = "adirh3"
        };
        var matched = CopilotService.GetSignOutIdentity(
            new GetAuthStatusResponse { IsAuthenticated = true, AuthType = "env", Login = "adirh3", Host = "github.com" },
            stored);
        Assert.Same(stored, matched);

        var userWithoutHost = CopilotService.GetSignOutIdentity(
            new GetAuthStatusResponse { IsAuthenticated = true, AuthType = "user", Login = "adirh3", Host = null });
        Assert.NotNull(userWithoutHost);
        Assert.Equal("https://github.com", userWithoutHost.Host);
    }

    [Fact]
    public void ManagedPolicyPausedWarningClassifierMatchesOnlyPausedManagedPolicyWarnings()
    {
        Assert.True(ChatViewModel.IsManagedPolicyPausedWarning(new SessionWarningEvent
        {
            Data = new SessionWarningData
            {
                WarningType = "managed_plugins",
                Message = "Managed policy application failed. Queued turns remain paused. Managed MCP policy could not be applied"
            }
        }));
        Assert.False(ChatViewModel.IsManagedPolicyPausedWarning(new SessionWarningEvent
        {
            Data = new SessionWarningData
            {
                WarningType = "telemetry",
                Message = "OpenTelemetry could not be initialized and is disabled for this session."
            }
        }));
        Assert.False(ChatViewModel.IsManagedPolicyPausedWarning(new SessionWarningEvent
        {
            Data = new SessionWarningData
            {
                WarningType = "managed_plugins",
                Message = "Optional plugin refreshed."
            }
        }));
    }

    [Fact]
    public void SessionWarningFilterSuppressesTelemetryNoiseOnly()
    {
        Assert.True(ChatViewModel.ShouldIgnoreSessionWarning(new SessionWarningEvent
        {
            Data = new SessionWarningData
            {
                WarningType = "telemetry",
                Message = "OpenTelemetry could not be initialized and is disabled for this session. You can continue using the session."
            }
        }));
        Assert.False(ChatViewModel.ShouldIgnoreSessionWarning(new SessionWarningEvent
        {
            Data = new SessionWarningData
            {
                WarningType = "managed_plugins",
                Message = "Managed policy application failed. Queued turns remain paused."
            }
        }));
    }

    [Fact]
    public async Task AmbientAccountCoexistsWithSavedAccountForCatalogQuotaAndSessionReload()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        await using var runtime = new AccountRuntime(ambientOnlyPersonal: true, startWithWorkSaved: true);
        await runtime.StartAsync(ct);
        await using var connection = new TestCopilot.SimulatedConnection(runtime.Client);
        var copilot = TestCopilot.Shared;
        var store = new DataStore(new AppData
        {
            Settings = new UserSettings
            {
                PreferredModel = AccountRuntime.SharedModel, EnableMemoryAutoSave = false, AutoSaveChats = false
            }
        });
        copilot.SetSettingsProvider(() => store.Data.Settings);
        try
        {
            var catalog = await copilot.GetModelCatalogAsync(ct);
            Assert.Equal(2, catalog.Accounts.Count);
            var ambient = catalog.Accounts.Single(account => account.Login == "personal");
            var saved = catalog.Accounts.Single(account => account.Login == "work");
            Assert.Equal("https://github.com:personal", ambient.Id);
            Assert.False(ambient.IsSaved);
            Assert.Equal("github:work", saved.Id);
            Assert.True(saved.IsSaved);
            Assert.Equal(ambient.Id, catalog.DefaultAccountId);

            // Ambient account catalog comes from ambient models.list; saved account catalog from selectionId.
            Assert.Contains(catalog.Models, model => model.Id == "claude-haiku-5.5");
            Assert.Contains(catalog.Models, model => model.Id == CopilotAccountSelection.For(ambient.Id, "claude-haiku-5.5"));
            Assert.Contains(catalog.Models, model => model.Id == CopilotAccountSelection.For(saved.Id, "gpt-5.5"));

            // Ambient quota uses no-arg account.getQuota; saved quota passes accountId.
            var ambientQuota = await copilot.GetAccountQuotaAsync(ct);
            var savedQuota = await copilot.GetAccountQuotaAsync(saved.Id, ct);
            Assert.Equal(100L, CopilotAccountUsage.FromQuota(ambientQuota)?.Total);
            Assert.Equal(20L, CopilotAccountUsage.FromQuota(savedQuota)?.Total);
            Assert.Contains("<ambient>", runtime.QuotaAccountIds);
            Assert.Contains(saved.Id, runtime.QuotaAccountIds);

            CreateSessionOptions Create(string model) => SessionConfigBuilder.Build(
                null, model, TestProfile.Root, null, null, null, null, null, null, null, null,
                enableCapabilityDiscovery: false);

            var workModel = CopilotAccountSelection.For(saved.Id, AccountRuntime.SharedModel);
            var personalModel = CopilotAccountSelection.For(ambient.Id, AccountRuntime.SharedModel);

            // Opening on ambient account inherits it without calling setActive; opening on saved calls setActive
            // only on that session without disturbing the ambient sibling.
            var ambientSession = await copilot.CreateSessionAsync(Create(personalModel), ct);
            Assert.DoesNotContain(runtime.SessionOps, op => op.StartsWith("setActive:", StringComparison.Ordinal));
            var workSession = await copilot.CreateSessionAsync(Create(workModel), ct);
            await ambientSession.SendAsync(new MessageOptions { Prompt = "ambient-concurrent" }, ct);
            await workSession.SendAsync(new MessageOptions { Prompt = "work-concurrent" }, ct);
            Assert.Equal((ambient.Id, AccountRuntime.SharedModel), runtime.Sent["ambient-concurrent"]);
            Assert.Equal((saved.Id, AccountRuntime.SharedModel), runtime.Sent["work-concurrent"]);

            // Switching a live session from saved back to ambient-only requests a cold same-ID resume.
            await Assert.ThrowsAsync<CopilotAccountReloadRequiredException>(
                () => copilot.SelectGitHubAccountAsync(workSession, personalModel, ct));

            // Verify ChatViewModel's picker switch releases the cached handle (sending session.detach)
            // while preserving CopilotSessionId for a cold same-ID resume on the next send.
            var chat = new Chat { CopilotSessionId = workSession.SessionId, LastModelUsed = workModel };
            store.Data.Chats.Add(chat);
            using var chatVm = new ChatViewModel(store, copilot);
            chatVm.CurrentChat = chat;
            TestCopilot.CacheSession(chatVm, chat.Id, workSession, copilot);
            chatVm.SelectedModel = personalModel;
            var switchMethod = typeof(ChatViewModel)
                .GetMethod("SwitchChatModelMidSessionAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task<bool>)switchMethod.Invoke(chatVm, [chat, personalModel, null, null, ct, false])!;
            Assert.Equal(workSession.SessionId, chat.CopilotSessionId);
            Assert.Null(chatVm.CachedSession(chat.Id));
            var awaitRelease = typeof(CopilotService)
                .GetMethod("AwaitPendingReleaseAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)awaitRelease.Invoke(copilot, [workSession.SessionId, ct])!;
            Assert.Contains(workSession.SessionId, runtime.DestroyedSessions);

            var sessionId = workSession.SessionId;
            runtime.SessionOps.Clear();
            var resumedOnAmbient = await copilot.ResumeSessionAsync(sessionId, SessionConfigBuilder.BuildForResume(
                null, personalModel, TestProfile.Root, null, null, null, null, null, null, null, null,
                enableCapabilityDiscovery: false), ct);
            Assert.Equal(sessionId, resumedOnAmbient.SessionId);
            Assert.DoesNotContain(runtime.SessionOps, op => op.StartsWith("setActive:", StringComparison.Ordinal));
            await resumedOnAmbient.SendAsync(new MessageOptions { Prompt = "resumed-ambient" }, ct);
            Assert.Equal((ambient.Id, AccountRuntime.SharedModel), runtime.Sent["resumed-ambient"]);

            await copilot.ReleaseSessionAsync(resumedOnAmbient);
            await copilot.ReleaseSessionAsync(ambientSession);
        }
        finally
        {
            copilot.SetSettingsProvider(null);
        }
    }

    [Fact]
    public async Task MissingPinnedLoginLeavesTheRemainingAccountSelectableWithoutRedirectingOldChats()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        await using var runtime = new AccountRuntime();
        await runtime.StartAsync(ct);
        await using var connection = new TestCopilot.SimulatedConnection(runtime.Client);
        var copilot = TestCopilot.Shared;
        var original = new CopilotPrimaryAccount("https://github.com:temporary", "temporary", "https://github.com");
        var settings = new UserSettings { CopilotPrimaryAccount = original, PreferredModel = AccountRuntime.SharedModel };
        copilot.SetSettingsProvider(() => settings);
        try
        {
            var catalog = await copilot.GetModelCatalogAsync(ct);
            var remaining = Assert.Single(catalog.Accounts);
            var rows = new ObservableCollection<ModelOption>();
            ModelOptionCatalog.SyncOptions(rows, catalog.Models.Select(model => model.Id), settings,
                ModelOptionCatalog.BuildMetadata(catalog.Models, catalog.Accounts, catalog.DefaultAccountId));
            var pick = Assert.Single(rows, option => option.DisplayName == "GPT 6 Luna");
            Assert.Equal(CopilotAccountSelection.For(remaining.Id, AccountRuntime.SharedModel), pick.Id);
            Assert.DoesNotContain(settings.PreferredModel, pick.SelectionAliases);
            Assert.Contains("@personal", pick.ProviderName);

            CreateSessionOptions Create(string model) => SessionConfigBuilder.Build(
                null, model, TestProfile.Root, null, null, null, null, null, null, null, null,
                enableCapabilityDiscovery: false);
            await Assert.ThrowsAsync<CopilotAccountUnavailableException>(() => copilot.CreateSessionAsync(Create(settings.PreferredModel), ct));
            await Assert.ThrowsAsync<CopilotAccountUnavailableException>(() => copilot.CreateSessionAsync(
                Create(CopilotAccountSelection.For(original.Id, AccountRuntime.SharedModel)), ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => copilot.GetBackgroundModelIdAsync(ct));
            Assert.Equal(0, runtime.CreatedSessions);
            await using var session = await copilot.CreateSessionAsync(Create(pick.Id), ct);
            await session.SendAsync(new MessageOptions { Prompt = "explicit" }, ct);
            Assert.Equal((remaining.Id, AccountRuntime.SharedModel), runtime.Sent["explicit"]);
            await copilot.GetAccountQuotaAsync(ct);
            Assert.Equal(remaining.Id, Assert.Single(runtime.QuotaAccountIds));

            using var accounts = new EasyConnectViewModel(new DataStore(new AppData { Settings = settings }),
                copilot, new FakeSecureKeyStore(), () => { })
            {
                LoginVM = new GitHubLoginViewModel(copilot) { GitHubLogin = remaining.Login, IsAuthenticated = true }
            };
            Assert.True(accounts.CanMakeGitHubDefault);
            await accounts.MakeGitHubDefaultCommand.ExecuteAsync(null);
            Assert.Equal(remaining.Id, CopilotAccountSelection.AccountOf(settings.PreferredModel));
            Assert.True(accounts.IsGitHubDefault);
            Assert.Equal(original, settings.CopilotPrimaryAccount);

            var helper = await copilot.BuildLightweightSessionConfigAsync(new() { SystemPrompt = "Helper" }, ct);
            Assert.Equal(pick.Id, helper.Model);
            await using var helperSession = await copilot.CreateSessionAsync(helper, ct);
            await helperSession.SendAsync(new MessageOptions { Prompt = "automatic" }, ct);
            Assert.Equal((remaining.Id, AccountRuntime.SharedModel), runtime.Sent["automatic"]);
            await Assert.ThrowsAsync<CopilotAccountUnavailableException>(() => copilot.CreateSessionAsync(Create(AccountRuntime.SharedModel), ct));
        }
        finally
        {
            copilot.SetSettingsProvider(null);
        }
    }

    [Fact]
    public async Task RemovingAnotherLoginKeepsTheExplicitReplacementForAMissingPrimary()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        await using var runtime = new AccountRuntime { WorkSaved = true };
        await runtime.StartAsync(ct);
        await using var connection = new TestCopilot.SimulatedConnection(runtime.Client);
        var copilot = TestCopilot.Shared;
        var preferred = CopilotAccountSelection.For("github:personal", AccountRuntime.SharedModel);
        var settings = new UserSettings
        {
            CopilotPrimaryAccount = new("https://github.com:temporary", "temporary", "https://github.com"),
            PreferredModel = preferred
        };
        copilot.SetSettingsProvider(() => settings);
        try
        {
            await copilot.GetModelCatalogAsync(ct);
            using var accounts = new EasyConnectViewModel(new DataStore(new AppData { Settings = settings }),
                copilot, new FakeSecureKeyStore(), () => { })
            {
                LoginVM = new GitHubLoginViewModel(copilot) { GitHubLogin = "personal", IsAuthenticated = true }
            };
            await Assert.Single(accounts.GitHubAccounts).SignOutCommand.ExecuteAsync(null).WaitAsync(ct);
            Assert.Empty(accounts.GitHubAccounts);
            Assert.Equal(preferred, settings.PreferredModel);
            Assert.Contains((await copilot.GetModelCatalogAsync(ct)).Models, m => m.Id == settings.PreferredModel);
        }
        finally
        {
            copilot.SetSettingsProvider(null);
        }
    }

    [Fact]
    public async Task EditingEarlierAmbientTurnAfterUsingSavedAccountKeepsTheRewoundSession()
    {
        using var ui = HeadlessTestSession.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        await ui.Dispatch(async () =>
        {
            await using var runtime = new AccountRuntime(ambientOnlyPersonal: true, startWithWorkSaved: true);
            await runtime.StartAsync(ct);
            await using var connection = new TestCopilot.SimulatedConnection(runtime.Client);
            var copilot = TestCopilot.Shared;
            var catalog = await copilot.GetModelCatalogAsync(ct);
            var ambient = catalog.Accounts.Single(account => !account.IsSaved);
            var personal = CopilotAccountSelection.For(ambient.Id, AccountRuntime.SharedModel);
            var work = CopilotAccountSelection.For(catalog.Accounts.Single(account => account.IsSaved).Id, AccountRuntime.SharedModel);
            var edited = new ChatMessage { Role = "user", Content = "original", Model = personal };
            var chat = new Chat
            {
                LastModelUsed = work,
                Messages = [new() { Role = "user", Content = "retained", Model = personal }, edited]
            };
            var store = new DataStore(new AppData
            {
                Chats = [chat],
                Settings = new UserSettings { AutoSaveChats = false, AutoGenerateTitles = false, EnableMemoryAutoSave = false }
            });
            using var capabilities = new CapabilityCatalog(new LumiCapabilityProvider(store));
            using var vm = new ChatViewModel(store, copilot, capabilityCatalog: capabilities) { CurrentChat = chat };
            Assert.True(await vm.EnsureSessionAsync(chat, ct));
            var sessionId = chat.CopilotSessionId;
            Assert.NotNull(sessionId);
            edited.Content = "corrected";
            await vm.ResendFromMessageAsync(edited, wasEdited: true).WaitAsync(ct);

            Assert.Equal(sessionId, runtime.RewoundSessionId);
            Assert.Equal(sessionId, chat.CopilotSessionId);
            Assert.Equal(1, runtime.CreatedSessions);
            Assert.Equal((ambient.Id, AccountRuntime.SharedModel), runtime.Sent["corrected"]);
        }, ct);
    }

    private static async Task WithSavedAccountChatAsync(
        Func<ChatViewModel, Chat, AccountRuntime, string, CancellationToken, Task> exercise, AgentRuntime? companionAgent = null)
    {
        using var ui = HeadlessTestSession.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        await ui.Dispatch(async () =>
        {
            await using var runtime = new AccountRuntime(ambientOnlyPersonal: true, startWithWorkSaved: true);
            await runtime.StartAsync(ct);
            await using var connection = new TestCopilot.SimulatedConnection(runtime.Client);
            var copilot = TestCopilot.Shared;
            var catalog = await copilot.GetModelCatalogAsync(ct);
            var ambient = catalog.Accounts.Single(account => !account.IsSaved);
            var personal = CopilotAccountSelection.For(ambient.Id, AccountRuntime.SharedModel);
            var work = CopilotAccountSelection.For(catalog.Accounts.Single(account => account.IsSaved).Id, AccountRuntime.SharedModel);
            var chat = new Chat { LastModelUsed = work, IsCompanion = companionAgent is not null };
            var store = new DataStore(new AppData
            {
                Chats = [chat],
                Settings = new UserSettings { AutoSaveChats = false, AutoGenerateTitles = false, EnableMemoryAutoSave = false }
            });
            if (companionAgent is not null)
                store.Data.Settings.MyLumi = new() { Enabled = true, ChatId = chat.Id };
            using var capabilities = new CapabilityCatalog(new LumiCapabilityProvider(store));
            using var vm = new ChatViewModel(new VoiceInputService(), store, copilot, capabilityCatalog: capabilities,
                agentRuntimes: companionAgent is null ? null : new AgentRuntimeRegistry(copilot, companionAgent)) { CurrentChat = chat };
            vm.ApplyModelSelection(work, null);
            Assert.True(await vm.EnsureSessionAsync(chat, ct));
            await exercise(vm, chat, runtime, personal, ct);
        }, ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MyLumiReplaysStoredHistoryWhenCopilotReplacesItsSession(bool external)
    {
        using var ui = HeadlessTestSession.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        await ui.Dispatch(async () =>
        {
            await using var runtime = new AccountRuntime(startWithWorkSaved: true);
            await runtime.StartAsync(ct);
            await using var connection = new TestCopilot.SimulatedConnection(runtime.Client);
            var copilot = TestCopilot.Shared;
            await copilot.GetModelCatalogAsync(ct);
            var work = CopilotAccountSelection.For("github:work", AccountRuntime.SharedModel);
            var chat = new Chat { IsCompanion = true, LastModelUsed = work, CopilotSessionId = "lost" };
            for (var i = 1; i <= 25; i++)
            {
                chat.Messages.Add(new() { Role = "user", Content = $"Question {i}." });
                chat.Messages.Add(new() { Role = "assistant", Content = $"Answer {i}." });
            }
            chat.Messages.Add(new() { Role = "error", Content = "Session not found", FailureDisposition = SessionFailureDisposition.RebuildSession });
            using var storage = new ChatStore(Path.Combine(TestProfile.Root, $"companion-{chat.Id}.db"));
            var store = new DataStore(new AppData
            {
                Chats = [chat],
                Settings = new() { PreferredModel = work, MyLumi = new() { Enabled = true, ChatId = chat.Id } }
            }, storage);
            await store.SaveChatAsync(chat, ct);
            Assert.True(store.TryReleaseChatMessages(chat));
            using var capabilities = new CapabilityCatalog(new LumiCapabilityProvider(store));
            using var vm = new ChatViewModel(store, copilot, capabilityCatalog: capabilities);
            await vm.LoadChatAsync(chat, ct);
            Assert.DoesNotContain(chat.Messages, message => message.Content == "Question 1.");

            if (external)
                await vm.SendExternalMessageAsync(chat, "Continue", "Phone", ct);
            else
            {
                vm.PromptText = "Continue";
                await vm.SendMessageCommand.ExecuteAsync(null).WaitAsync(ct);
            }

            var prompt = Assert.Single(runtime.Sent).Key;
            Assert.Equal(50, prompt.Split('\n').Count(line => line.StartsWith("User: ", StringComparison.Ordinal)
                || line.StartsWith("Assistant: ", StringComparison.Ordinal)));
            Assert.Contains("User: Question 1.", prompt);
            Assert.Contains("Assistant: Answer 25.", prompt);
            Assert.Contains("Latest user message:\nContinue", prompt);
        }, ct);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MyLumiKeepsAnAcceptedCopilotSendWhenTheNextAgentChanges(bool reopen)
        => WithSavedAccountChatAsync(async (vm, chat, runtime, _, ct) =>
        {
            if (reopen)
                vm.RefreshCompanionProfile(chat);
            var account = CopilotAccountSelection.AccountOf(chat.LastModelUsed);
            await vm.SendExternalMessageAsync(chat, "First", "Phone", ct, onAccepted: () =>
            {
                chat.LastModelUsed = "agent:local:flash";
                vm.ApplyCompanionModel(chat);
            });
            Assert.Equal((account, AccountRuntime.SharedModel), Assert.Single(runtime.Sent).Value);
            Assert.Null(chat.AgentRuntimeId);
            Assert.Equal("agent:local:flash", chat.LastModelUsed);
            Assert.Equal("agent:local:flash", vm.SelectedModel);
        }, new("local", "Local", AcpPeer.Service()));

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MyLumisQueuedPhoneMessageKeepsItsCopilotAccountWhenAnAgentReportsBack(bool returnToAgent)
        => WithSavedAccountChatAsync(async (vm, chat, runtime, personal, ct) =>
        {
            var copilot = chat.LastModelUsed!;
            void Pick(string model)
            {
                chat.LastModelUsed = model;
                chat.LastReasoningEffortUsed = null;
                vm.ApplyCompanionModel(chat);
            }

            Pick("agent:local:flash");
            vm.PromptText = """js{await call('task',{description:'Watch',mode:'background',prompt:"js{await sleep(2000); say('Done.')}js"}); say('Started.')}js""";
            await vm.SendMessageCommand.ExecuteAsync(null).WaitAsync(ct);
            while (vm.IsBusy || vm.RunningSessionActivities.Count != 1)
                await Task.Delay(10, ct);

            Pick(copilot);
            await vm.SendExternalMessageAsync(chat, "For Copilot", "Phone", ct, remoteDeviceId: "phone", remoteRequestId: "one");
            var queued = Assert.Single(chat.Messages, message => message.RemoteRequestId == "one");
            Assert.Equal(MessageSteerState.Queued, queued.SteerDelivery);
            var next = returnToAgent ? "agent:local:flash" : personal;
            Pick(next);
            while (runtime.Sent.IsEmpty && vm.OwnsLiveChat(chat.Id) && chat.Messages[^1].Role != "error")
                await Task.Delay(10, ct);

            Assert.DoesNotContain(chat.Messages, message => message.Role == "error");
            Assert.DoesNotContain(chat.Messages, message => message.Role == "assistant" && message.Content.Contains("For Copilot"));
            var sent = Assert.Single(runtime.Sent);
            Assert.Contains("For Copilot", sent.Key);
            Assert.Equal(CopilotAccountSelection.AccountOf(copilot), sent.Value.Account);
            Assert.Equal((next, next), (vm.SelectedModel, chat.LastModelUsed));
        }, new("local", "Local", AcpPeer.Service()));

    [SkippableFact]
    public Task MyLumiLeavesCopilotAccountSettingsBehindWhenItMovesToAnAgent()
        => WithSavedAccountChatAsync(async (vm, chat, _, _, ct) =>
        {
            chat.LastModelUsed = "agent:local:flash";
            vm.ApplyCompanionModel(chat);
            async Task SendAsync(string prompt)
            {
                vm.PromptText = prompt;
                await vm.SendMessageCommand.ExecuteAsync(null).WaitAsync(ct);
                while (vm.IsBusy)
                    await Task.Delay(10, ct);
                Assert.Equal("assistant", chat.Messages.Last().Role);
                Assert.EndsWith(prompt, chat.Messages.Last().Content.TrimEnd());
            }
            await SendAsync("First");
            var session = vm.CachedSession(chat.Id);
            Assert.Equal("local", chat.AgentRuntimeId);
            vm.OnByokConfigurationChanged();
            await SendAsync("Second");
            Assert.Same(session, vm.CachedSession(chat.Id));
        }, new("local", "Local", AcpPeer.Service()));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task StopDuringAccountReloadDoesNotWaitForDetachOrReopenToAbortUnsentWork(bool switchNow)
        => WithSavedAccountChatAsync(async (vm, chat, runtime, personal, ct) =>
        {
            var sessionId = chat.CopilotSessionId;
            if (switchNow)
            {
                vm.PromptText = "first";
                await vm.SendMessageCommand.ExecuteAsync(null).WaitAsync(ct);
                Assert.True(vm.IsBusy);
                await vm.ConfigureBackgroundModelAsync(chat, personal, null, null);
                Assert.True(vm.CanSwitchModelNow);
            }
            else
            {
                vm.ApplyModelSelection(personal, null);
                vm.PromptText = "cancel before sending";
            }

            var release = runtime.HoldDetach = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var switching = switchNow ? vm.TrySwitchModelNowAsync(chat, personal) : null;
            var pending = switching ?? vm.SendMessageCommand.ExecuteAsync(null);
            try
            {
                await runtime.DetachStarted.Task.WaitAsync(ct);
                Assert.Null(await vm.TryStopGenerationAsync().WaitAsync(TimeSpan.FromSeconds(5), ct));
                await pending.WaitAsync(ct);
                if (switching is not null)
                    Assert.Null(await switching);
                Assert.Null(vm.PauseError);
                Assert.False(vm.IsBusy);
                Assert.False(chat.IsPaused);
                Assert.False(chat.IsSessionActive);
                Assert.Equal(switchNow ? 1 : 0, runtime.Aborts);
                Assert.Equal(0, runtime.Continuations);
                Assert.DoesNotContain("cancel before sending", runtime.Sent.Keys);
            }
            finally
            {
                release.TrySetResult();
            }

            vm.ApplyModelSelection(personal, null);
            vm.PromptText = "next";
            await vm.SendMessageCommand.ExecuteAsync(null).WaitAsync(ct);
            Assert.Equal(sessionId, chat.CopilotSessionId);
            Assert.Equal(1, runtime.CreatedSessions);
            Assert.Equal((CopilotAccountSelection.AccountOf(personal), AccountRuntime.SharedModel), runtime.Sent["next"]);
        });

    [Fact]
    public Task PauseDuringAccountReloadHoldsTheOriginalPromptUntilResume()
        => WithSavedAccountChatAsync(async (vm, chat, runtime, personal, ct) =>
        {
            var sessionId = chat.CopilotSessionId;
            vm.ApplyModelSelection(personal, null);
            vm.PromptText = "do not lose this request";
            var release = runtime.HoldDetach = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var sending = vm.SendMessageCommand.ExecuteAsync(null);
            try
            {
                await runtime.DetachStarted.Task.WaitAsync(ct);
                Assert.Null(await vm.TrySetChatPausedAsync(chat, true).WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.False(chat.PauseNeedsContinuation);
                release.TrySetResult();
                while (chat.IsPausePending)
                    await Task.Delay(10, ct);
                Assert.Empty(runtime.Sent);
                Assert.False(sending.IsCompleted);
                Assert.Null(await vm.TrySetChatPausedAsync(chat, false).WaitAsync(ct));
                await sending.WaitAsync(ct);
            }
            finally
            {
                release.TrySetResult();
            }

            Assert.Equal(sessionId, chat.CopilotSessionId);
            Assert.Equal(0, runtime.Aborts);
            Assert.Equal(0, runtime.Continuations);
            Assert.Equal("do not lose this request", Assert.Single(runtime.Sent).Key);
            Assert.Equal(CopilotAccountSelection.AccountOf(personal), runtime.Sent["do not lose this request"].Account);
        });

    [Fact]
    public Task SendStartingDuringAnIdleAccountPickOwnsTheReload()
        => WithSavedAccountChatAsync(async (vm, chat, runtime, personal, ct) =>
        {
            var sessionId = chat.CopilotSessionId;
            var releasePick = runtime.HoldAccountRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseHistory = runtime.HoldHistoryRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var picking = vm.ConfigureBackgroundModelAsync(chat, personal, null, null);
                await runtime.AccountReadStarted.Task.WaitAsync(ct);
                vm.ApplyModelSelection(personal, null);
                vm.PromptText = "send immediately";
                var sending = vm.SendMessageCommand.ExecuteAsync(null);
                await runtime.HistoryReadStarted.Task.WaitAsync(ct);
                releasePick.TrySetResult();
                await picking.WaitAsync(ct);
                Assert.True(vm.HasLiveRuntimeForCurrentChat());
                releaseHistory.TrySetResult();
                await sending.WaitAsync(ct);
            }
            finally
            {
                releasePick.TrySetResult();
                releaseHistory.TrySetResult();
            }

            Assert.Equal(sessionId, chat.CopilotSessionId);
            Assert.Equal(sessionId, Assert.Single(runtime.DestroyedSessions));
            Assert.Equal(CopilotAccountSelection.AccountOf(personal), runtime.Sent["send immediately"].Account);
            Assert.DoesNotContain(chat.Messages, message => message.Role == "error");
        });

    [Fact]
    public async Task CancellingAccountSignInLeavesTheOriginalAccountAndAllowsRetry()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        await using var runtime = new AccountRuntime();
        await runtime.StartAsync(ct);
        await using var connection = new TestCopilot.SimulatedConnection(runtime.Client);
        var copilot = TestCopilot.Shared;
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var pending = copilot.AddGitHubAccountAsync((_, _) => { }, attempt.Token);
        await runtime.LoginWaiting.Task.WaitAsync(ct);
        attempt.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(ct));
        Assert.Equal("add-work", runtime.CancelledFlowId);
        Assert.Equal("personal", Assert.Single((await copilot.GetModelCatalogAsync(ct)).Accounts).Login);

        runtime.ApproveLogin.TrySetResult();
        Assert.Equal(CopilotSignInResult.Success, await copilot.AddGitHubAccountAsync((_, _) => { }, ct));
        Assert.Equal(2, (await copilot.GetModelCatalogAsync(ct)).Accounts.Count);
    }

    [Fact]
    public async Task NativeAuthenticateSupportsWebFlowAndDeclinesPlaintextStorageWithoutConsent()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        await using var runtime = new AccountRuntime();
        await runtime.StartAsync(ct);
        await using var connection = new TestCopilot.SimulatedConnection(runtime.Client);
        var copilot = TestCopilot.Shared;

        // Browser OAuth flow completes cleanly without requiring a device-code callback.
        runtime.ApproveLogin.TrySetResult();
        var webResult = await copilot.AuthenticateGitHubAccountAsync(AuthenticateMethod.Web, onDeviceCode: null, ct);
        Assert.Equal(CopilotSignInResult.Success, webResult);
        Assert.Equal(AuthenticateMethod.Web.Value, runtime.LastAuthMethod);

        // When secure storage is unavailable, Lumi declines plaintext persistence explicitly instead of saving plaintext.
        runtime.RequirePlaintextConsent = true;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            copilot.AuthenticateGitHubAccountAsync(AuthenticateMethod.DeviceCode, (_, _) => { }, ct));
        Assert.Contains("plaintext", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(false, runtime.LastAllowPlaintext);
    }

    // The real SDK talks to this server; its account, model and session RPCs are the test boundary.
    private sealed class AccountRuntime : IAsyncDisposable
    {
        internal const string SharedModel = "gpt-6-luna";
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly ConcurrentDictionary<string, (string Account, string Model)> _sessions = new();
        private readonly bool _ambientOnlyPersonal;
        private readonly string _personalId;
        private TcpClient? _socket;
        private JsonRpc? _rpc;
        private bool _workSaved;
        private int _authAdvanceCount;

        public AccountRuntime(bool ambientOnlyPersonal = false, bool startWithWorkSaved = false)
        {
            _ambientOnlyPersonal = ambientOnlyPersonal;
            _personalId = ambientOnlyPersonal ? "https://github.com:personal" : "github:personal";
            _workSaved = startWithWorkSaved;
            _ambientAccount = _personalId;
        }

        public CopilotClient Client { get; private set; } = null!;
        public TaskCompletionSource LoginWaiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ApproveLogin { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DetachStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? HoldDetach { get; set; }
        public TaskCompletionSource AccountReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? HoldAccountRead { get; set; }
        public TaskCompletionSource HistoryReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? HoldHistoryRead { get; set; }
        public int Aborts { get; private set; }
        public int Continuations { get; private set; }
        public ConcurrentDictionary<string, (string Account, string Model)> Sent { get; } = new();
        public ConcurrentDictionary<string, string> ExtensionOwners { get; } = new();
        public int CreatedSessions { get; private set; }
        public bool IgnoreAccountSwitch { get; set; }
        public bool FailNextAwaitApplied { get; set; }
        public bool AllowModelOnCreate { get; set; }
        public bool WorkSaved { get => _workSaved; set => _workSaved = value; }
        public bool RequirePlaintextConsent { get; set; }
        public string? CancelledFlowId { get; private set; }
        public string? LastAuthMethod { get; private set; }
        public bool? LastAllowPlaintext { get; private set; }
        public string? LastCreatedModel { get; private set; }
        public string? RewoundSessionId { get; private set; }
        public bool? LastResumeCapiEnabled { get; private set; }
        public ConcurrentQueue<string> QuotaAccountIds { get; } = new();
        public ConcurrentQueue<string> DestroyedSessions { get; } = new();
        public List<string> SessionOps { get; } = [];
        private readonly string _ambientAccount;

        public async Task StartAsync(CancellationToken ct)
        {
            _listener.Start();
            Client = new CopilotClient(new CopilotClientOptions
            {
                Mode = CopilotClientMode.CodingAgent,
                Runtime = RuntimeConnection.ForTcp("127.0.0.1", ((IPEndPoint)_listener.LocalEndpoint).Port)
            });
            var starting = Client.StartAsync(ct);
            _socket = await _listener.AcceptTcpClientAsync(ct);
            var stream = _socket.GetStream();
            _rpc = new JsonRpc(new HeaderDelimitedMessageHandler(stream, stream, new JsonMessageFormatter()));
            _rpc.AddLocalRpcTarget(this);
            _rpc.StartListening();
            await starting;
        }

        private object AccountFor(string accountId)
        {
            var login = accountId.EndsWith(":personal", StringComparison.Ordinal) ? "personal" : "work";
            return new
            {
                accountId, login, host = "https://github.com",
                kind = AccountKind.GitHub.Value,
                authSource = _ambientOnlyPersonal && login == "personal" ? "COPILOT_GITHUB_TOKEN" : "user",
                health = "available", supportsInference = true,
            };
        }

        [JsonRpcMethod("ping", UseSingleObjectParameterDeserialization = true)]
        public object Ping(object _) => new { protocolVersion = 4 };

        [JsonRpcMethod("auth.getStatus")]
        public object Auth() => new
        {
            isAuthenticated = true, login = "personal", host = "https://github.com",
            authType = _ambientOnlyPersonal ? "env" : "user"
        };

        [JsonRpcMethod("models.list", UseSingleObjectParameterDeserialization = true)]
        public object Models(Dictionary<string, object>? request = null)
        {
            var selector = request?.GetValueOrDefault("selectionId") as string;
            var extra = selector is null || selector == "personal-credential" ? "claude-haiku-5.5" : "gpt-5.5";
            return new { models = new[] { new { id = SharedModel, name = "GPT 6 Luna" }, new { id = extra, name = extra } } };
        }

        [JsonRpcMethod("account.list")]
        public object Accounts()
        {
            var list = new List<object>();
            if (!_ambientOnlyPersonal)
                list.Add(AccountFor(_personalId));
            if (_workSaved)
                list.Add(AccountFor("github:work"));
            return list.ToArray();
        }

        [JsonRpcMethod("account.getAllUsers")]
        public object AllUsers()
        {
            var list = new List<object>
            {
                new
                {
                    selectionId = "personal-credential",
                    authInfo = new { type = _ambientOnlyPersonal ? "env" : "user", login = "personal", host = "https://github.com" }
                }
            };
            if (_workSaved)
            {
                list.Add(new
                {
                    selectionId = "work-credential",
                    authInfo = new { type = "user", login = "work", host = "https://github.com" }
                });
            }
            return list.ToArray();
        }

        [JsonRpcMethod("account.getQuota", UseSingleObjectParameterDeserialization = true)]
        public object Quota(Dictionary<string, object>? request = null)
        {
            var accountId = request?.GetValueOrDefault("accountId") as string;
            if (accountId is not null)
            {
                if (_ambientOnlyPersonal && accountId == _personalId)
                    throw new InvalidOperationException("Selected authentication is no longer available");
                QuotaAccountIds.Enqueue(accountId);
            }
            else
            {
                QuotaAccountIds.Enqueue("<ambient>");
            }
            var isPersonal = accountId is null || accountId == _personalId;
            return new AccountGetQuotaResult
            {
                QuotaSnapshots = new Dictionary<string, AccountQuotaSnapshot>
                {
                    ["premium_interactions"] = new()
                    {
                        EntitlementRequests = isPersonal ? 100 : 20,
                        UsedRequests = 5, RemainingPercentage = 75, IsUnlimitedEntitlement = false,
                        Overage = 0, OverageAllowedWithExhaustedQuota = false, UsageAllowedWithExhaustedQuota = false
                    }
                }
            };
        }

        [JsonRpcMethod("account.authenticate.begin", UseSingleObjectParameterDeserialization = true)]
        public object Begin(Dictionary<string, object> request)
        {
            Assert.Equal("gitHub", request["kind"]);
            LastAuthMethod = (string)request["method"];
            Assert.True(LastAuthMethod == AuthenticateMethod.DeviceCode.Value
                || LastAuthMethod == AuthenticateMethod.Web.Value);
            _authAdvanceCount = 0;
            return new { flowId = "add-work" };
        }

        [JsonRpcMethod("account.authenticate.advance", UseSingleObjectParameterDeserialization = true)]
        public async Task<object> Advance(Dictionary<string, object> request, CancellationToken ct)
        {
            Assert.Equal("add-work", request["flowId"]);
            if (request.TryGetValue("allowPlaintext", out var rawPlaintext) && rawPlaintext is bool decision)
            {
                LastAllowPlaintext = decision;
                if (!decision)
                    return new { kind = "failed", reason = AccountAuthenticateFailure.StorageDeclined.Value, message = "Plaintext credential storage declined." };
            }
            var stepIndex = Interlocked.Increment(ref _authAdvanceCount);
            if (stepIndex == 1)
            {
                return LastAuthMethod == AuthenticateMethod.Web.Value
                    ? new { kind = "open-url", url = "" }
                    : new { kind = "device-code", userCode = "ABCD-1234", verificationUri = "", expiresIn = 900, interval = 5 };
            }
            if (RequirePlaintextConsent && stepIndex == 2)
                return new { kind = "plaintext-consent-required" };
            LoginWaiting.TrySetResult();
            await ApproveLogin.Task.WaitAsync(ct);
            _workSaved = true;
            return new { kind = "completed", account = AccountFor("github:work") };
        }

        [JsonRpcMethod("account.authenticate.cancel", UseSingleObjectParameterDeserialization = true)]
        public object Cancel(Dictionary<string, object> request)
        {
            CancelledFlowId = (string)request["flowId"];
            return new { };
        }

        [JsonRpcMethod("account.logout", UseSingleObjectParameterDeserialization = true)]
        public object? Logout(Dictionary<string, object> request)
        {
            Assert.Equal("github:work", request["accountId"]);
            _workSaved = false;
            return null;
        }

        [JsonRpcMethod("session.create", UseSingleObjectParameterDeserialization = true)]
        public object Create(Dictionary<string, object> request)
        {
            var model = request.TryGetValue("model", out var rawModel) ? rawModel as string : null;
            if (!AllowModelOnCreate)
                Assert.Null(model);
            LastCreatedModel = model;
            CreatedSessions++;
            var id = (string)request["sessionId"];
            _sessions[id] = (_ambientAccount, model ?? SharedModel);
            if (request.GetValueOrDefault("extensions") is Newtonsoft.Json.Linq.JObject extensions
                && (bool?)extensions["enabled"] == true)
                ExtensionOwners[id] = _ambientAccount;
            return new { sessionId = id };
        }

        [JsonRpcMethod("session.resume", UseSingleObjectParameterDeserialization = true)]
        public object Resume(Newtonsoft.Json.Linq.JObject request)
        {
            LastResumeCapiEnabled = (bool?)request.SelectToken("github.capi.enabled")
                ?? (bool?)request.SelectToken("capi.enabled");
            var id = (string)request["sessionId"]!;
            // Cold resume (after session.detach) starts on the ambient account; warm resume keeps its binding.
            _sessions.TryAdd(id, (_ambientAccount, SharedModel));
            if ((bool?)request.SelectToken("extensions.enabled") == true)
                ExtensionOwners[id] = _sessions[id].Account;
            return new { sessionId = id };
        }

        [JsonRpcMethod("session.account.getActive", UseSingleObjectParameterDeserialization = true)]
        public async Task<object> Active(Dictionary<string, object> request)
        {
            if (HoldAccountRead is { } hold)
            {
                AccountReadStarted.TrySetResult();
                await hold.Task;
            }
            return AccountFor(_sessions[(string)request["sessionId"]].Account);
        }

        [JsonRpcMethod("session.extensions.list", UseSingleObjectParameterDeserialization = true)]
        public object Extensions(Dictionary<string, object> request)
            => new { configured = ExtensionOwners.ContainsKey((string)request["sessionId"]), extensions = Array.Empty<object>() };

        [JsonRpcMethod("session.managedSettings.awaitApplied", UseSingleObjectParameterDeserialization = true)]
        public object AwaitApplied(object _)
        {
            SessionOps.Add("awaitApplied");
            if (FailNextAwaitApplied && SessionOps.Count >= 2 && SessionOps[^2].StartsWith("setActive:", StringComparison.Ordinal))
            {
                FailNextAwaitApplied = false;
                throw new InvalidOperationException("GenericFailure, Managed MCP policy could not be applied");
            }
            return new { };
        }

        [JsonRpcMethod("session.account.setActive", UseSingleObjectParameterDeserialization = true)]
        public object Select(Dictionary<string, object> request)
        {
            var id = (string)request["sessionId"];
            var account = (string)request["accountId"];
            if (_ambientOnlyPersonal && account == _personalId)
                throw new InvalidOperationException("Selected authentication is no longer available");
            Assert.True(account == _personalId || (account == "github:work" && _workSaved));
            SessionOps.Add($"setActive:{account}");
            if (!IgnoreAccountSwitch)
                _sessions[id] = (account, _sessions[id].Model);
            return new { };
        }

        [JsonRpcMethod("session.model.switchTo", UseSingleObjectParameterDeserialization = true)]
        public object Switch(Dictionary<string, object> request)
        {
            var id = (string)request["sessionId"];
            var model = (string)request["modelId"];
            Assert.Equal(SharedModel, model);
            _sessions[id] = (_sessions[id].Account, model);
            return new { modelId = model, status = "changed" };
        }

        [JsonRpcMethod("session.plan.read", UseSingleObjectParameterDeserialization = true)]
        public object ReadPlan(object _) => new { exists = false };

        [JsonRpcMethod("session.getMessages", UseSingleObjectParameterDeserialization = true)]
        public async Task<object> Messages(object _)
        {
            if (HoldHistoryRead is { } hold)
            {
                HistoryReadStarted.TrySetResult();
                await hold.Task;
            }
            return new
            {
                events = new[] { "retained", "original" }.Select(content => new
                {
                    id = Guid.NewGuid(), type = "user.message", timestamp = DateTimeOffset.UtcNow, data = new { content }
                })
            };
        }

        [JsonRpcMethod("session.history.rewind", UseSingleObjectParameterDeserialization = true)]
        public object Rewind(Dictionary<string, object> request)
        {
            RewoundSessionId = (string)request["sessionId"];
            return new { outcome = "success", restoredFiles = Array.Empty<object>(), skippedFiles = Array.Empty<object>() };
        }

        [JsonRpcMethod("session.permissions.setRequired", UseSingleObjectParameterDeserialization = true)]
        public object SetRequired(object _) => new { success = true };

        [JsonRpcMethod("session.permissions.setMode", UseSingleObjectParameterDeserialization = true)]
        public object SetMode(Dictionary<string, object> request) => new { success = true, mode = request["mode"] };

        [JsonRpcMethod("session.permissions.resetSessionApprovals", UseSingleObjectParameterDeserialization = true)]
        public object ResetApprovals(object _) => new { success = true };

        [JsonRpcMethod("session.permissions.configure", UseSingleObjectParameterDeserialization = true)]
        public object ConfigurePermissions(object _) => new { success = true };

        [JsonRpcMethod("session.permissions.pendingRequests", UseSingleObjectParameterDeserialization = true)]
        public object PendingRequests(object _) => new { items = Array.Empty<object>() };

        [JsonRpcMethod("session.model.getCurrent", UseSingleObjectParameterDeserialization = true)]
        public object GetCurrentModel(Dictionary<string, object> request)
        {
            var id = (string)request["sessionId"];
            return new { modelId = _sessions.TryGetValue(id, out var state) ? state.Model : SharedModel };
        }

        [JsonRpcMethod("session.options.update", UseSingleObjectParameterDeserialization = true)]
        public object UpdateOptions(object _) => new { success = true };

        [JsonRpcMethod("session.send", UseSingleObjectParameterDeserialization = true)]
        public object Send(Dictionary<string, object> request)
        {
            Sent[(string)request["prompt"]] = _sessions[(string)request["sessionId"]];
            return new { messageId = Guid.NewGuid().ToString() };
        }

        [JsonRpcMethod("session.abort", UseSingleObjectParameterDeserialization = true)]
        public object Abort(object _)
        {
            Aborts++;
            return new { success = true };
        }

        [JsonRpcMethod("session.tasks.list", UseSingleObjectParameterDeserialization = true)]
        public object Tasks(object _) => new { tasks = Array.Empty<object>() };

        [JsonRpcMethod("session.queue.setDrainPaused", UseSingleObjectParameterDeserialization = true)]
        public object SetDrainPaused(object _) => new { };

        [JsonRpcMethod("session.sendMessages", UseSingleObjectParameterDeserialization = true)]
        public object Continue(object _)
        {
            Continuations++;
            return new { messageIds = Array.Empty<string>() };
        }

        [JsonRpcMethod("session.detach", UseSingleObjectParameterDeserialization = true)]
        public async Task<object> Detach(Dictionary<string, object> request)
        {
            if (HoldDetach is { } hold)
            {
                DetachStarted.TrySetResult();
                await hold.Task;
            }
            if (request.TryGetValue("sessionId", out var raw) && raw is string id)
            {
                _sessions.TryRemove(id, out _);
                ExtensionOwners.TryRemove(id, out _);
                DestroyedSessions.Enqueue(id);
            }
            return new { };
        }

        [JsonRpcMethod("session.delete", UseSingleObjectParameterDeserialization = true)]
        public object Delete(object _) => new { success = true };

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            _rpc?.Dispose();
            _socket?.Dispose();
            if (Client is not null)
                await Client.DisposeAsync();
        }
    }
}
