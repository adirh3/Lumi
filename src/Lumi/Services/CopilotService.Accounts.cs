using System.Runtime.CompilerServices;
using Lumi.Localization;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace Lumi.Services;

public sealed record CopilotAccountInfo(string Id, string Login, string? Host)
{
    internal string DisplayName => (Host?.TrimEnd('/') is { } host
        && !string.Equals(host, "https://github.com", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase)
            ? $"{Login} · {host}" : $"@{Login}");

    internal string PickerGroup => Loc.Get("EasyConnect_GitHubName") + " · " + DisplayName;
}

public partial class CopilotService
{
    private static readonly TimeSpan ManagedSettingsSettlementTimeout = TimeSpan.FromSeconds(5);

    private sealed record AppliedCopilotAccount(string Id, bool Qualified);
    private readonly ConditionalWeakTable<CopilotSession, AppliedCopilotAccount> _sessionAccounts = new();
    private string? _fallbackPrimaryAccountId;

    internal ModelCatalogSnapshot? CachedModelCatalog => _modelCatalog.Cached;

    private string? PrimaryCopilotAccountId => _settingsProvider?.Invoke()?.CopilotPrimaryAccount?.Id;
    private string? EffectivePrimaryCopilotAccountId => PrimaryCopilotAccountId ?? _fallbackPrimaryAccountId;

#pragma warning disable GHCP001, MCPSDK001 // Saved accounts and account-scoped catalogs are native runtime APIs.
    private async Task<ModelCatalogSnapshot> FetchModelCatalogAsync(CancellationToken ct)
    {
        var client = RequireClient();
        var saved = (await client.Rpc.Account.ListAsync(ct).ConfigureAwait(false)).Where(IsGitHubAccount).ToArray();
        var status = await client.GetAuthStatusAsync(ct).ConfigureAwait(false);
        var primaryAccount = ResolvePrimaryAccount(saved, status);
        var primaryId = primaryAccount?.AccountId;

        ModelCatalogSnapshot? ambientCatalog = null;
        async Task<ModelCatalogSnapshot> GetAmbientCatalogAsync()
            => ambientCatalog ??= CopilotModelCatalog.BuildSnapshot(
                await client.Rpc.Models.ListAsync(cancellationToken: ct).ConfigureAwait(false));

        if (saved.Length == 0 && primaryId is null)
            return await GetAmbientCatalogAsync().ConfigureAwait(false);

        var accounts = saved.Select(account => new CopilotAccountInfo(account.AccountId, account.Login!, account.Host)).ToArray();

        // Single-account fast path: keep models unqualified and avoid extra account/model RPCs.
        if (saved.Length == 1 && primaryId == saved[0].AccountId
            && status.IsAuthenticated == true && SameGitHubIdentity(saved[0], status.Login, status.Host))
        {
            _fallbackPrimaryAccountId = null;
            var single = await GetAmbientCatalogAsync().ConfigureAwait(false);
            return single with { Accounts = accounts, DefaultAccountId = primaryId };
        }

        if (saved.Length > 1 && PrimaryCopilotAccountId is null && primaryId is not null)
            _fallbackPrimaryAccountId = primaryId;
        else if (saved.Length <= 1)
            _fallbackPrimaryAccountId = null;

        var primary = primaryId is null
            ? await GetAmbientCatalogAsync().ConfigureAwait(false)
            : new ModelCatalogSnapshot([], ModelCatalogCache.Empty);

        // Fetch every named account explicitly. The runtime's ambient catalog and displayed login
        // can refer to different identities, especially after adding a new credential or switching a session.
        var users = saved.Length == 0 ? [] : await client.Rpc.Account.GetAllUsersAsync(ct).ConfigureAwait(false);
        var sources = new List<(string AccountId, ModelCatalogSnapshot Catalog)>();
        foreach (var account in saved)
        {
            if (account.SupportsInference == false || !IsAccountHealthy(account))
                continue;

            var selection = users.FirstOrDefault(user =>
                SameGitHubIdentity(account, user.AuthInfo?.Login, user.AuthInfo?.Host))?.SelectionId;
            ModelCatalogSnapshot? catalog = null;
            if (!string.IsNullOrEmpty(selection))
            {
                try
                {
                    var models = await client.Rpc.Models.ListAsync(new ModelsListRequest { SelectionId = selection }, ct)
                        .ConfigureAwait(false);
                    catalog = CopilotModelCatalog.BuildSnapshot(models);
                }
                catch (RemoteRpcException ex)
                {
                    // An account without an available catalog stays listed, without offering unverified models.
                    System.Diagnostics.Trace.TraceWarning("[Copilot] Could not list models for a saved account (RPC {0}).", ex.ErrorCode);
                }
            }
            else if (account.AccountId == primaryId
                && status.IsAuthenticated == true
                && SameGitHubIdentity(account, status.Login, status.Host))
            {
                catalog = await GetAmbientCatalogAsync().ConfigureAwait(false);
            }

            if (catalog is null)
                continue;

            sources.Add((account.AccountId, catalog));
            if (account.AccountId == primaryId)
                primary = catalog;
        }

        // Only emit qualified ghcp: copies when multiple accounts (or a distinct ambient identity) need disambiguation.
        if (saved.Length == 1 && primaryId == saved[0].AccountId)
            return primary with { Accounts = accounts, DefaultAccountId = primaryId };

        return CopilotModelCatalog.WithAccounts(primary, accounts, primaryId, sources);
    }

    private static bool IsGitHubAccount(Account account)
        => !string.IsNullOrWhiteSpace(account.Login)
            && (account.Kind == AccountKind.GitHub || account.Kind == AccountKind.GitHubEnterpriseCloud);

    private static bool IsAccountHealthy(Account account)
        => account.Health != AccountHealth.Unavailable && account.Health != AccountHealth.Error;

    private Account? ResolvePrimaryAccount(Account[] saved, GetAuthStatusResponse status)
    {
        if (EffectivePrimaryCopilotAccountId is { } pinnedId
            && saved.FirstOrDefault(account => account.AccountId == pinnedId && IsAccountHealthy(account)) is { } pinned)
            return pinned;

        if (status.IsAuthenticated == true
            && saved.FirstOrDefault(account => IsAccountHealthy(account) && SameGitHubIdentity(account, status.Login, status.Host)) is { } ambient)
            return ambient;

        return saved.FirstOrDefault(IsAccountHealthy);
    }

    private async Task<GetAuthStatusResponse> GetPrimaryGitHubStatusAsync(CopilotClient client, CancellationToken ct)
    {
        var primaryId = EffectivePrimaryCopilotAccountId;
        var status = await client.GetAuthStatusAsync(ct).ConfigureAwait(false);
        if (primaryId is null)
            return status;

        var accounts = (await client.Rpc.Account.ListAsync(ct).ConfigureAwait(false)).Where(IsGitHubAccount).ToArray();
        var primary = ResolvePrimaryAccount(accounts, status);
        if (primary is null)
            return status;
        if (status.IsAuthenticated == true && SameGitHubIdentity(primary, status.Login, status.Host))
            return status;

        var users = await client.Rpc.Account.GetAllUsersAsync(ct).ConfigureAwait(false);
        var identity = users.FirstOrDefault(user => SameGitHubIdentity(primary, user.AuthInfo?.Login, user.AuthInfo?.Host))?.AuthInfo;
        return new GetAuthStatusResponse
        {
            IsAuthenticated = identity is not null,
            AuthType = identity?.Type.Value,
            Login = primary.Login,
            Host = primary.Host
        };
    }

    private static bool SameGitHubIdentity(Account account, string? login, string? host)
        => string.Equals(account.Login, login, StringComparison.OrdinalIgnoreCase)
            && string.Equals(GitHubHost(account.Host), GitHubHost(host), StringComparison.OrdinalIgnoreCase);

    private static string GitHubHost(string? host)
        => Uri.TryCreate(host, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host)
            ? uri.Host : host?.TrimEnd('/') ?? "github.com";

    internal async Task<CopilotSignInResult> AddGitHubAccountAsync(
        Action<string, string> onDeviceCode, CancellationToken ct,
        Models.CopilotPrimaryAccount? primaryBeforeAdd = null)
    {
        if (!IsConnected)
            await ConnectAsync(ct: ct).ConfigureAwait(false);
        // The public SDK presents login on a session. Use one that never runs a prompt,
        // so adding an account cannot change a chat's active account or interrupt its work.
        var session = await RequireClient().CreateSessionAsync(
            SessionConfigBuilder.BuildLightweight(new LightweightSessionOptions { SystemPrompt = "" }), ct)
            .ConfigureAwait(false);
        try
        {
            var login = session.Rpc.Accounts.Login;
            // GitHub chooses the account in the browser after the device code is entered.
            var flow = await login.BeginAsync(LoginProviderKind.GitHub, AuthLoginMethod.DeviceCode,
                cancellationToken: ct).ConfigureAwait(false);
            var completed = false;
            try
            {
                if (flow.Step is not AuthLoginStepDeviceCode code)
                    return CopilotSignInResult.Failed;
                onDeviceCode(code.UserCode, code.VerificationUri);
                OpenBrowser(code.VerificationUri);
                var step = await login.AdvanceAsync(flow.FlowId, cancellationToken: ct).ConfigureAwait(false);
                if (step is AuthLoginStepError error)
                    throw new InvalidOperationException(error.Message);
                completed = step is AuthLoginStepCompleted { Result.Status: var status }
                    && status == AuthLoginResultStatus.Completed;
                if (!completed)
                    return CopilotSignInResult.Failed;

                // Pin the original primary only after the new account actually completed sign-in.
                if (primaryBeforeAdd is not null && _settingsProvider?.Invoke() is { CopilotPrimaryAccount: null } settings)
                    settings.CopilotPrimaryAccount = primaryBeforeAdd;

                await _modelCatalog.ReloadAsync(ct).ConfigureAwait(false);
                return CopilotSignInResult.Success;
            }
            finally
            {
                if (!completed)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try { await login.CancelAsync(flow.FlowId, timeout.Token).ConfigureAwait(false); }
                    catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("[Copilot] Cancel account sign-in: {0}", ex.Message); }
                }
            }
        }
        finally { await DisposeAndDeleteSessionAsync(session).ConfigureAwait(false); }
    }

    internal async Task RemoveGitHubAccountAsync(string accountId, CancellationToken ct = default)
    {
        await RequireClient().Rpc.Account.LogoutWithOptionsAsync(new AccountLogoutRequest { AccountId = accountId }, ct)
            .ConfigureAwait(false);
        if (_fallbackPrimaryAccountId == accountId)
            _fallbackPrimaryAccountId = null;
        if (_settingsProvider?.Invoke() is { } settings)
        {
            if (settings.CopilotPrimaryAccount?.Id == accountId)
                settings.CopilotPrimaryAccount = null;
            var reloaded = await _modelCatalog.ReloadAsync(ct).ConfigureAwait(false);
            if (reloaded.Accounts.Count <= 1)
                settings.CopilotPrimaryAccount = null;
        }
        else
        {
            await _modelCatalog.ReloadAsync(ct).ConfigureAwait(false);
        }
    }

    internal string? GetAppliedAccountId(CopilotSession session)
        => _sessionAccounts.TryGetValue(session, out var account) && account.Qualified ? account.Id : null;

    internal bool HasTrackedAccount(CopilotSession session)
        => _sessionAccounts.TryGetValue(session, out _);

    private string? ResolveTargetAccountId(CopilotSession session, string? model, ModelCatalogSnapshot? catalog)
    {
        if (ByokConfigHelper.IsByokModel(model))
            return null;
        if (CopilotAccountSelection.IsQualified(model))
            return CopilotAccountSelection.AccountOf(model);
        // Only bind unqualified models when multiple accounts exist, a primary is pinned,
        // or this session previously switched accounts (avoiding extra RPCs in single-account use).
        if (EffectivePrimaryCopilotAccountId is { } pinned)
            return pinned;
        if (catalog?.Accounts.Count > 1 || _sessionAccounts.TryGetValue(session, out _))
            return catalog?.DefaultAccountId;
        return null;
    }

    internal bool WouldChangeGitHubAccount(CopilotSession session, string? model)
    {
        if (ByokConfigHelper.IsByokModel(model))
            return false;
        if (CopilotAccountSelection.IsQualified(model) && CopilotAccountSelection.AccountOf(model) is null)
            return true;

        var catalog = CachedModelCatalog;
        var target = ResolveTargetAccountId(session, model, catalog);
        return target is not null && (!_sessionAccounts.TryGetValue(session, out var active) || active.Id != target);
    }

    internal async Task SelectGitHubAccountAsync(CopilotSession session, string? model, CancellationToken ct)
    {
        var explicitSelection = CopilotAccountSelection.IsQualified(model);
        var catalog = CachedModelCatalog;
        if (catalog is null && (explicitSelection || EffectivePrimaryCopilotAccountId is not null || _sessionAccounts.TryGetValue(session, out _)))
            catalog = await GetModelCatalogAsync(ct).ConfigureAwait(false);
        var target = ResolveTargetAccountId(session, model, catalog);
        if (target is null)
        {
            if (explicitSelection || _sessionAccounts.TryGetValue(session, out _))
                throw new CopilotAccountUnavailableException(Loc.Get("CopilotAccount_NotAvailable"));
            return;
        }

        if (catalog is null || !catalog.Accounts.Any(account => account.Id == target))
            throw new CopilotAccountUnavailableException(Loc.Get("CopilotAccount_NotAvailable"));

        var active = await session.Rpc.Accounts.GetActiveAsync(ct).ConfigureAwait(false);
        if (active?.AccountId != target)
        {
            // Let startup/prior managed policy settle before switching, then wait for the new account's
            // policy to apply so concurrent MCP settlements don't supersede each other and pause turns.
            await AwaitManagedSettingsAppliedAsync(session, ct).ConfigureAwait(false);
            try
            {
                await session.Rpc.Accounts.SetActiveAsync(target, ct).ConfigureAwait(false);
            }
            catch (RemoteRpcException ex)
            {
                System.Diagnostics.Trace.TraceWarning("[Copilot] Account switch rejected (RPC {0}): {1}", ex.ErrorCode, ex.Message);
                throw new CopilotAccountUnavailableException(Loc.Get("CopilotAccount_NotAvailable"), ex);
            }
            await AwaitManagedSettingsAppliedAsync(session, ct).ConfigureAwait(false);
            active = await session.Rpc.Accounts.GetActiveAsync(ct).ConfigureAwait(false);
        }

        if (active?.AccountId != target)
            throw new CopilotAccountUnavailableException(Loc.Get("CopilotAccount_NotAvailable"));
        _sessionAccounts.AddOrUpdate(session, new AppliedCopilotAccount(target, explicitSelection));
    }

    private static async Task AwaitManagedSettingsAppliedAsync(CopilotSession session, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ManagedSettingsSettlementTimeout);
        try
        {
            await session.Rpc.ManagedSettings.AwaitAppliedAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (RemoteRpcException ex) when (ex.ErrorCode == -32601)
        {
            // Older runtimes or test fixtures that don't implement managedSettings.awaitApplied.
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            System.Diagnostics.Trace.TraceWarning("[Copilot] Timed out waiting for managed-settings settlement on session {0}.", session.SessionId);
        }
    }

    private string? AccountBoundSelection(SessionOptionsBase options, bool isByokModel)
    {
        if (isByokModel || string.IsNullOrWhiteSpace(options.Model))
            return null;
        if (CopilotAccountSelection.IsQualified(options.Model))
            return options.Model;
        // Switching any session updates the runtime's ambient account, so bind unqualified models too
        // whenever multiple accounts (or a pinned primary) are present.
        if (EffectivePrimaryCopilotAccountId is not null || CachedModelCatalog?.Accounts.Count > 1)
            return CopilotModelCatalog.GetSessionModelSelection(options.Model, options.GitHub.Capi?.AutoTier);
        return null;
    }

    internal static bool IsManagedPolicySettlementRace(Exception ex)
        => ex is RemoteRpcException rpc
            && (rpc.Message.Contains("Managed MCP policy", StringComparison.OrdinalIgnoreCase)
                || rpc.Message.Contains("managed policy", StringComparison.OrdinalIgnoreCase));

    private async Task<CopilotSession> OpenOnGitHubAccountAsync(
        SessionOptionsBase options, string selection, Func<Task<CopilotSession>> open, bool isResume, CancellationToken ct)
    {
        // Fail fast before opening or resuming a session (and spinning up MCP servers) if the target account is gone.
        var catalog = CachedModelCatalog ?? await GetModelCatalogAsync(ct).ConfigureAwait(false);
        var precheckTarget = CopilotAccountSelection.IsQualified(selection)
            ? CopilotAccountSelection.AccountOf(selection)
            : EffectivePrimaryCopilotAccountId ?? (catalog.Accounts.Count > 1 ? catalog.DefaultAccountId : null);
        if (precheckTarget is null
            ? CopilotAccountSelection.IsQualified(selection)
            : !catalog.Accounts.Any(account => account.Id == precheckTarget))
            throw new CopilotAccountUnavailableException(Loc.Get("CopilotAccount_NotAvailable"));

        for (var attempt = 0; ; attempt++)
        {
            var requestedModel = options.Model;
            var capi = options.GitHub.Capi;
            var effort = options.Inference.ReasoningEffort;
            var tier = options.Inference.ContextTier;
            // The target model may not exist on the ambient account. Do not select it until
            // the runtime has bound the session to the account that owns it. Keep explicit
            // Capi.Enabled=true on resume so a session created under BYOK-only re-enables CAPI.
            options.Model = null;
            options.GitHub.Capi = isResume && capi?.Enabled == true
                ? new Microsoft.Copilot.CapiSessionOptions { Enabled = true }
                : null;
            options.Inference.ReasoningEffort = null;
            options.Inference.ContextTier = null;
            CopilotSession session;
            try { session = await open(); }
            finally
            {
                options.Model = requestedModel;
                options.GitHub.Capi = capi;
                options.Inference.ReasoningEffort = effort;
                options.Inference.ContextTier = tier;
            }

            try
            {
                await SelectGitHubAccountAsync(session, selection, ct);
                var result = await SessionModelSwitch.SwitchAsync(
                    session, CopilotModelCatalog.GetWireModelId(selection)!,
                    SessionConfigBuilder.CreateSetModelOptions(selection, effort, tier?.Value), ct);
                if (result.Deferred)
                    throw new InvalidOperationException(Loc.Get("ModelSwitch_CannotUse", CopilotAccountSelection.ModelOf(selection) ?? selection));
                return session;
            }
            catch (Exception ex)
            {
                if (isResume)
                    await ReleaseSessionAsync(session).ConfigureAwait(false);
                else
                    await DisposeAndDeleteSessionAsync(session).ConfigureAwait(false);

                // Switching accounts immediately after open can supersede startup MCP policy settlement
                // in Copilot CLI 1.0.124 (github/copilot-cli#5750). Because SetActiveAsync already moved
                // the runtime's ambient account to the target, reopening once starts directly on it.
                if (attempt == 0 && IsManagedPolicySettlementRace(ex))
                {
                    System.Diagnostics.Trace.TraceWarning(
                        "[Copilot] Retrying session open after managed-policy settlement race: {0}", ex.Message);
                    continue;
                }
                throw;
            }
        }
    }
#pragma warning restore GHCP001, MCPSDK001
}
