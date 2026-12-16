using System.Collections;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Avalonia.Controls;
using Avalonia.Threading;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.Remote;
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
        Assert.Null(await session.Rpc.Accounts.GetActiveAsync(ct));
        var unavailable = await Assert.ThrowsAsync<Microsoft.Copilot.RemoteRpcException>(
            () => session.Rpc.Accounts.SetActiveAsync("lumi-fixture-unavailable", ct));
        Assert.NotEqual(-32601, unavailable.ErrorCode); // The runtime rejected the account, not the RPC.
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
                Assert.Equal("work", (await runtime.Client.GetAuthStatusAsync(ct)).Login);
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
                // Simulate Copilot CLI 1.0.124's managed-policy settlement race on the first open:
                // OpenOnGitHubAccountAsync deletes the poisoned session and retries cleanly once.
                runtime.FailNextAwaitApplied = true;
                var work = await copilot.CreateSessionAsync(Create(workModel), ct);
                await personal.SendAsync(new MessageOptions { Prompt = "personal" }, ct);
                await work.SendAsync(new MessageOptions { Prompt = "work" }, ct);

                // Picking the other account for the same model settles managed policy before and after switching,
                // without creating a new session.
                runtime.SessionOps.Clear();
                await copilot.SelectGitHubAccountAsync(personal, workModel, ct);
                Assert.Equal(["awaitApplied", "setActive:github:work", "awaitApplied"], runtime.SessionOps);
                await personal.SendAsync(new MessageOptions { Prompt = "switched" }, ct);
                Assert.Equal(4, runtime.CreatedSessions); // Sign-in + personal + failed work + clean retry.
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

    [Fact]
    public async Task MultiProviderCatalog_BindsGitHubAccountModelsAndSkipsBindingForByokModels()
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
                enableCapabilityDiscovery: false, byokCatalog: catalog, disableGitHubCapi: false);
            var workSession = await copilot.CreateSessionAsync(workConfig, ct);
            Assert.True(copilot.HasTrackedAccount(workSession));
            Assert.Equal("github:work", copilot.GetAppliedAccountId(workSession));
            await workSession.SendAsync(new MessageOptions { Prompt = "work-with-catalog" }, ct);
            Assert.Equal(("github:work", AccountRuntime.SharedModel), runtime.Sent["work-with-catalog"]);

            // Resuming on a qualified GitHub account must keep explicit Capi.Enabled=true so a session
            // created under BYOK-only mode re-enables Copilot inference.
            await copilot.ReleaseSessionAsync(workSession);
            var resumeConfig = SessionConfigBuilder.BuildForResume(
                null, workModel, TestProfile.Root, null, null, null, null, null, null, null, null,
                enableCapabilityDiscovery: false, byokCatalog: catalog, disableGitHubCapi: false);
            var resumed = await copilot.ResumeSessionAsync(workSession.SessionId, resumeConfig, ct);
            Assert.True(runtime.LastResumeCapiEnabled);
            Assert.Equal("github:work", copilot.GetAppliedAccountId(resumed));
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

    // The real SDK talks to this server; its account, model and session RPCs are the test boundary.
    private sealed class AccountRuntime : IAsyncDisposable
    {
        internal const string SharedModel = "gpt-6-luna";
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly ConcurrentDictionary<string, (string Account, string Model)> _sessions = new();
        private TcpClient? _socket;
        private JsonRpc? _rpc;
        private bool _workSaved;

        public CopilotClient Client { get; private set; } = null!;
        public TaskCompletionSource LoginWaiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ApproveLogin { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentDictionary<string, (string Account, string Model)> Sent { get; } = new();
        public int CreatedSessions { get; private set; }
        public bool IgnoreAccountSwitch { get; set; }
        public bool FailNextAwaitApplied { get; set; }
        public bool AllowModelOnCreate { get; set; }
        public bool WorkSaved { get => _workSaved; set => _workSaved = value; }
        public string? LastCreatedModel { get; private set; }
        public bool? LastResumeCapiEnabled { get; private set; }
        public ConcurrentQueue<string> QuotaAccountIds { get; } = new();
        public List<string> SessionOps { get; } = [];
        private string _ambientAccount = "github:personal";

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

        private static object Account(string login) => new
        {
            accountId = "github:" + login, login, host = "https://github.com",
            kind = AccountKind.GitHub.Value, authSource = "user", health = "available", supportsInference = true,
        };

        [JsonRpcMethod("ping", UseSingleObjectParameterDeserialization = true)]
        public object Ping(object _) => new { protocolVersion = 4 };

        [JsonRpcMethod("auth.getStatus")]
        public object Auth() => new { isAuthenticated = true, login = _workSaved ? "work" : "personal", host = "https://github.com", authType = "user" };

        [JsonRpcMethod("models.list", UseSingleObjectParameterDeserialization = true)]
        public object Models(Dictionary<string, object>? request = null)
        {
            var selector = request?.GetValueOrDefault("selectionId");
            var extra = Equals(selector, "personal-credential") ? "claude-haiku-5.5" : "gpt-5.5";
            return new { models = new[] { new { id = SharedModel, name = "GPT 6 Luna" }, new { id = extra, name = extra } } };
        }

        [JsonRpcMethod("account.list")]
        public object Accounts() => _workSaved ? new[] { Account("personal"), Account("work") } : new[] { Account("personal") };

        [JsonRpcMethod("account.getAllUsers")]
        public object AllUsers() => (_workSaved ? new[] { "personal", "work" } : new[] { "personal" }).Select(login => new
        {
            selectionId = $"{login}-credential", authInfo = new { type = "user", login, host = "https://github.com" }
        }).ToArray();

        [JsonRpcMethod("account.getQuota", UseSingleObjectParameterDeserialization = true)]
        public object Quota(Dictionary<string, object>? request = null)
        {
            var accountId = request?.GetValueOrDefault("accountId") as string;
            if (accountId is not null)
                QuotaAccountIds.Enqueue(accountId);
            return new AccountGetQuotaResult
            {
                QuotaSnapshots = new Dictionary<string, AccountQuotaSnapshot>
                {
                    ["premium_interactions"] = new()
                    {
                        EntitlementRequests = accountId == "github:personal" ? 100 : 20,
                        UsedRequests = 5, RemainingPercentage = 75, IsUnlimitedEntitlement = false,
                        Overage = 0, OverageAllowedWithExhaustedQuota = false, UsageAllowedWithExhaustedQuota = false
                    }
                }
            };
        }

        [JsonRpcMethod("session.accounts.login.begin", UseSingleObjectParameterDeserialization = true)]
        public object Begin(Dictionary<string, object> request)
        {
            Assert.Equal(LoginProviderKind.GitHub.Value, request["kind"]);
            Assert.Equal(AuthLoginMethod.DeviceCode.Value, request["method"]);
            Assert.False(request.TryGetValue("mode", out var mode) && Equals(mode, AuthLoginMode.SelectAccount.Value),
                "This login provider does not support identity selection.");
            return new
            {
                flowId = "add-work",
                step = new { kind = "device-code", userCode = "ABCD-1234", verificationUri = "", expiresIn = 900, interval = 5 }
            };
        }

        [JsonRpcMethod("session.accounts.login.advance", UseSingleObjectParameterDeserialization = true)]
        public async Task<object> Advance(object _, CancellationToken ct)
        {
            LoginWaiting.TrySetResult();
            await ApproveLogin.Task.WaitAsync(ct);
            _workSaved = true;
            _ambientAccount = "github:work";
            return new { kind = "completed", result = new { status = "completed", login = "work" } };
        }

        [JsonRpcMethod("account.logout", UseSingleObjectParameterDeserialization = true)]
        public object Logout(Dictionary<string, object> request)
        {
            Assert.Equal("github:work", request["accountId"]);
            _workSaved = false;
            return new { hasMoreUsers = true };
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
            return new { sessionId = id };
        }

        [JsonRpcMethod("session.resume", UseSingleObjectParameterDeserialization = true)]
        public object Resume(Newtonsoft.Json.Linq.JObject request)
        {
            LastResumeCapiEnabled = (bool?)request.SelectToken("github.capi.enabled")
                ?? (bool?)request.SelectToken("capi.enabled");
            var id = (string)request["sessionId"]!;
            _sessions[id] = (_ambientAccount, SharedModel);
            return new { sessionId = id };
        }

        [JsonRpcMethod("session.accounts.getActive", UseSingleObjectParameterDeserialization = true)]
        public object Active(Dictionary<string, object> request) => Account(_sessions[(string)request["sessionId"]].Account[7..]);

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

        [JsonRpcMethod("session.accounts.setActive", UseSingleObjectParameterDeserialization = true)]
        public object Select(Dictionary<string, object> request)
        {
            var id = (string)request["sessionId"];
            var account = (string)request["accountId"];
            Assert.True(account == "github:personal" || (account == "github:work" && _workSaved));
            SessionOps.Add($"setActive:{account}");
            if (!IgnoreAccountSwitch)
            {
                _sessions[id] = (account, _sessions[id].Model);
                _ambientAccount = account;
            }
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

        [JsonRpcMethod("session.options.update", UseSingleObjectParameterDeserialization = true)]
        public object UpdateOptions(object _) => new { success = true };

        [JsonRpcMethod("session.send", UseSingleObjectParameterDeserialization = true)]
        public object Send(Dictionary<string, object> request)
        {
            Sent[(string)request["prompt"]] = _sessions[(string)request["sessionId"]];
            return new { messageId = Guid.NewGuid().ToString() };
        }

        [JsonRpcMethod("session.destroy", UseSingleObjectParameterDeserialization = true)]
        public object Destroy(object _) => new { };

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
