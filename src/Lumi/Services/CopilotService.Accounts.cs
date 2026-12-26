using System.Runtime.CompilerServices;
using Lumi.Localization;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace Lumi.Services;

public sealed record CopilotAccountInfo(string Id, string Login, string? Host)
{
    internal bool IsSaved { get; init; } = true;
    internal bool IsStartupAccount { get; init; }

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
    private readonly record struct DiscoveredGitHubAccount(CopilotAccountInfo Info, bool IsHealthy, bool SupportsInference);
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
        var entries = CombineGitHubAccounts(saved, status);
        var primaryAccount = ResolvePrimaryAccount(entries, status);
        var primaryId = primaryAccount?.Info.Id;

        ModelCatalogSnapshot? ambientCatalog = null;
        async Task<ModelCatalogSnapshot> GetAmbientCatalogAsync()
            => ambientCatalog ??= CopilotModelCatalog.BuildSnapshot(
                await client.Rpc.Models.ListAsync(cancellationToken: ct).ConfigureAwait(false));

        if (entries.Count == 0 && primaryId is null)
            return await GetAmbientCatalogAsync().ConfigureAwait(false);

        var accounts = entries.Select(entry => entry.Info).ToArray();
        // Bare model IDs still belong to the original login, even if its env / gh credential
        // disappeared between launches. Offer the remaining accounts only by explicit selection.
        var missingPrimary = PrimaryCopilotAccountId is { } pinned && pinned != primaryId;
        var singleDefault = !missingPrimary && entries.Count == 1 && primaryId == entries[0].Info.Id;

        // Single-account fast path: keep models unqualified and avoid extra account/model RPCs.
        if (singleDefault && accounts[0].IsStartupAccount)
        {
            _fallbackPrimaryAccountId = null;
            var single = await GetAmbientCatalogAsync().ConfigureAwait(false);
            return single with { Accounts = accounts, DefaultAccountId = primaryId };
        }

        if (entries.Count > 1 && PrimaryCopilotAccountId is null && primaryId is not null)
            _fallbackPrimaryAccountId = primaryId;
        else if (entries.Count <= 1)
            _fallbackPrimaryAccountId = null;

        var primary = primaryId is null
            ? await GetAmbientCatalogAsync().ConfigureAwait(false)
            : new ModelCatalogSnapshot([], ModelCatalogCache.Empty);

        // Fetch every named account explicitly. Ambient-only accounts (env / gh CLI) use the
        // client's ambient catalog; saved accounts use their explicit selectionId.
        var users = entries.Any(entry => entry.Info.IsSaved)
            ? await client.Rpc.Account.GetAllUsersAsync(ct).ConfigureAwait(false)
            : [];
        var sources = new List<(string AccountId, ModelCatalogSnapshot Catalog)>();
        foreach (var (info, isHealthy, supportsInference) in entries)
        {
            if (!supportsInference || !isHealthy)
                continue;

            ModelCatalogSnapshot? catalog = null;
            if (!info.IsSaved)
            {
                catalog = await GetAmbientCatalogAsync().ConfigureAwait(false);
            }
            else
            {
                var selection = FindUserSelectionId(users, info);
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
                else if (info.Id == primaryId && info.IsStartupAccount)
                {
                    catalog = await GetAmbientCatalogAsync().ConfigureAwait(false);
                }
            }

            if (catalog is null)
                continue;

            sources.Add((info.Id, catalog));
            if (info.Id == primaryId)
                primary = catalog;
        }

        if (singleDefault)
            return primary with { Accounts = accounts, DefaultAccountId = primaryId };

        if (missingPrimary)
            primary = primary with { Models = [] };
        return CopilotModelCatalog.WithAccounts(primary, accounts, primaryId, sources);
    }

    private static List<DiscoveredGitHubAccount> CombineGitHubAccounts(Account[] saved, GetAuthStatusResponse status)
    {
        var entries = new List<DiscoveredGitHubAccount>(saved.Length + 1);
        // account.list returns saved accounts only and omits ambient env / gh-cli credentials.
        // Surface an ambient startup identity alongside saved accounts so it stays selectable in the picker.
        if (TryCreateAmbientAccount(status, saved) is { } ambient)
            entries.Add(new DiscoveredGitHubAccount(ambient, IsHealthy: true, SupportsInference: true));
        foreach (var account in saved)
        {
            entries.Add(new DiscoveredGitHubAccount(
                new CopilotAccountInfo(account.AccountId, account.Login!, account.Host)
                {
                    IsStartupAccount = status.IsAuthenticated == true && SameGitHubIdentity(account, status.Login, status.Host)
                },
                IsAccountHealthy(account),
                account.SupportsInference != false));
        }
        return entries;
    }

    private static CopilotAccountInfo? TryCreateAmbientAccount(GetAuthStatusResponse status, IReadOnlyList<Account> saved)
    {
        if (status.IsAuthenticated != true || string.IsNullOrWhiteSpace(status.Login))
            return null;
        if (saved.Any(account => SameGitHubIdentity(account, status.Login, status.Host)))
            return null;

        var host = NormalizeGitHubHostUrl(status.Host);
        return new CopilotAccountInfo($"{host}:{status.Login}", status.Login, host)
            { IsSaved = false, IsStartupAccount = true };
    }

    private static string? FindUserSelectionId(IList<AccountAllUsers> users, CopilotAccountInfo info)
        => users.FirstOrDefault(user => user.AuthInfo?.Type == AuthInfoType.User
                && SameGitHubIdentity(info, user.AuthInfo.Login, user.AuthInfo.Host))?.SelectionId
            ?? users.FirstOrDefault(user => SameGitHubIdentity(info, user.AuthInfo?.Login, user.AuthInfo?.Host))?.SelectionId;

    private static bool IsGitHubAccount(Account account)
        => !string.IsNullOrWhiteSpace(account.Login)
            && (account.Kind == AccountKind.GitHub || account.Kind == AccountKind.GitHubEnterpriseCloud);

    private static bool IsAccountHealthy(Account account)
        => account.Health != AccountHealth.Unavailable && account.Health != AccountHealth.Error;

    private DiscoveredGitHubAccount? ResolvePrimaryAccount(
        IReadOnlyList<DiscoveredGitHubAccount> entries, GetAuthStatusResponse status)
    {
        if (EffectivePrimaryCopilotAccountId is { } pinnedId)
        {
            foreach (var entry in entries)
            {
                if (entry.IsHealthy && entry.Info.Id == pinnedId)
                    return entry;
            }
        }

        if (status.IsAuthenticated == true)
        {
            foreach (var entry in entries)
            {
                if (entry.IsHealthy && SameGitHubIdentity(entry.Info, status.Login, status.Host))
                    return entry;
            }
        }

        foreach (var entry in entries)
        {
            if (entry.IsHealthy)
                return entry;
        }
        return null;
    }

    private async Task<GetAuthStatusResponse> GetPrimaryGitHubStatusAsync(CopilotClient client, CancellationToken ct)
    {
        var primaryId = EffectivePrimaryCopilotAccountId;
        var status = await client.GetAuthStatusAsync(ct).ConfigureAwait(false);
        if (primaryId is null)
            return status;

        var saved = (await client.Rpc.Account.ListAsync(ct).ConfigureAwait(false)).Where(IsGitHubAccount).ToArray();
        var primary = ResolvePrimaryAccount(CombineGitHubAccounts(saved, status), status);
        if (primary is null)
            return status;
        if (status.IsAuthenticated == true && SameGitHubIdentity(primary.Value.Info, status.Login, status.Host))
            return status;

        var users = await client.Rpc.Account.GetAllUsersAsync(ct).ConfigureAwait(false);
        var identity = users.FirstOrDefault(user => SameGitHubIdentity(primary.Value.Info, user.AuthInfo?.Login, user.AuthInfo?.Host))?.AuthInfo;
        return new GetAuthStatusResponse
        {
            IsAuthenticated = identity is not null,
            AuthType = identity?.Type.Value,
            Login = primary.Value.Info.Login,
            Host = primary.Value.Info.Host
        };
    }

    private static bool SameGitHubIdentity(Account account, string? login, string? host)
        => string.Equals(account.Login, login, StringComparison.OrdinalIgnoreCase)
            && string.Equals(GitHubHost(account.Host), GitHubHost(host), StringComparison.OrdinalIgnoreCase);

    private static bool SameGitHubIdentity(CopilotAccountInfo account, string? login, string? host)
        => string.Equals(account.Login, login, StringComparison.OrdinalIgnoreCase)
            && string.Equals(GitHubHost(account.Host), GitHubHost(host), StringComparison.OrdinalIgnoreCase);

    private static bool MatchesAccount(Account? active, CopilotAccountInfo target)
        => active is not null
            && (string.Equals(active.AccountId, target.Id, StringComparison.Ordinal)
                || (!target.IsSaved && SameGitHubIdentity(active, target.Login, target.Host)));

    private static string NormalizeGitHubHostUrl(string? host)
    {
        var trimmed = host?.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(trimmed) || string.Equals(trimmed, "github.com", StringComparison.OrdinalIgnoreCase))
            return "https://github.com";
        return Uri.TryCreate(trimmed, UriKind.Absolute, out _) ? trimmed : "https://" + trimmed;
    }

    private static string GitHubHost(string? host)
        => Uri.TryCreate(host, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host)
            ? uri.Host : host?.TrimEnd('/') ?? "github.com";

    internal async Task<CopilotSignInResult> AddGitHubAccountAsync(
        Action<string, string> onDeviceCode, CancellationToken ct,
        Models.CopilotPrimaryAccount? primaryBeforeAdd = null)
    {
        if (!IsConnected)
            await ConnectAsync(ct: ct).ConfigureAwait(false);

        var result = await AuthenticateGitHubAccountAsync(AuthenticateMethod.DeviceCode, onDeviceCode, ct)
            .ConfigureAwait(false);
        if (result != CopilotSignInResult.Success)
            return result;

        // Pin the original primary only after the new account actually completed sign-in.
        if (primaryBeforeAdd is not null && _settingsProvider?.Invoke() is { CopilotPrimaryAccount: null } settings)
            settings.CopilotPrimaryAccount = primaryBeforeAdd;

        await _modelCatalog.ReloadAsync(ct).ConfigureAwait(false);
        return CopilotSignInResult.Success;
    }

    internal async Task<CopilotSignInResult> AuthenticateGitHubAccountAsync(
        AuthenticateMethod method, Action<string, string>? onDeviceCode, CancellationToken ct)
    {
        var authenticate = RequireClient().Rpc.Account.Authenticate;
        // GitHub chooses the account in the browser; account.authenticate saves it without
        // mutating any live session's active account.
        var flow = await authenticate.BeginAsync(
            new AccountAuthenticateBeginRequestGitHub { Method = method }, ct)
            .ConfigureAwait(false);
        var completed = false;
        bool? allowPlaintext = null;
        try
        {
            while (true)
            {
                var step = await authenticate.AdvanceAsync(flow.FlowId, allowPlaintext, ct)
                    .ConfigureAwait(false);
                allowPlaintext = null;
                switch (step)
                {
                    case AccountAuthenticateStepDeviceCode code:
                        onDeviceCode?.Invoke(code.UserCode, code.VerificationUri);
                        OpenBrowser(code.VerificationUri);
                        break;
                    case AccountAuthenticateStepOpenUrl open:
                        OpenBrowser(open.Url);
                        break;
                    case AccountAuthenticateStepPlaintextConsentRequired:
                        // Never silently persist credentials in plaintext without explicit user consent.
                        allowPlaintext = false;
                        break;
                    case AccountAuthenticateStepCompleted:
                        completed = true;
                        return CopilotSignInResult.Success;
                    case AccountAuthenticateStepFailed failed:
                        if (failed.Reason == AccountAuthenticateFailure.Cancelled)
                            return CopilotSignInResult.Failed;
                        throw new InvalidOperationException(failed.Message);
                    default:
                        return CopilotSignInResult.Failed;
                }
            }
        }
        finally
        {
            if (!completed)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await authenticate.CancelAsync(flow.FlowId, timeout.Token).ConfigureAwait(false); }
                catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("[Copilot] Cancel account sign-in: {0}", ex.Message); }
            }
        }
    }

    internal async Task RemoveGitHubAccountAsync(string accountId, CancellationToken ct = default)
    {
        var client = RequireClient();
        var account = CachedModelCatalog?.Accounts.FirstOrDefault(candidate => candidate.Id == accountId);
        if (account is { IsSaved: false })
        {
            if (_legacyStoredUser is not { } legacy
                || !SameGitHubIdentity(account, legacy.Login, legacy.Host))
                throw new InvalidOperationException(Loc.Status_GitHubSignOutFailed);

            await client.Rpc.Account.LogoutAsync(authInfo: legacy, cancellationToken: ct)
                .ConfigureAwait(false);
            ClearPrimaryAccountIfRemoved(accountId);
            await DisconnectAsync().ConfigureAwait(false);
            await ReconnectForCredentialChangeAsync(ct).ConfigureAwait(false);
            await ReloadCatalogAfterRemovalAsync(ct).ConfigureAwait(false);
            return;
        }

        await client.Rpc.Account.LogoutWithOptionsAsync(new AccountLogoutRequest { AccountId = accountId }, ct)
            .ConfigureAwait(false);
        ClearPrimaryAccountIfRemoved(accountId);
        await ReloadCatalogAfterRemovalAsync(ct).ConfigureAwait(false);
    }

    private void ClearPrimaryAccountIfRemoved(string accountId)
    {
        if (_fallbackPrimaryAccountId == accountId)
            _fallbackPrimaryAccountId = null;
        if (_settingsProvider?.Invoke() is { } settings && settings.CopilotPrimaryAccount?.Id == accountId)
            settings.CopilotPrimaryAccount = null;
    }

    private async Task ReloadCatalogAfterRemovalAsync(CancellationToken ct)
    {
        var reloaded = await _modelCatalog.ReloadAsync(ct).ConfigureAwait(false);
        if (reloaded.Accounts.Count <= 1 && _settingsProvider?.Invoke() is { } settings
            && settings.CopilotPrimaryAccount?.Id == reloaded.DefaultAccountId)
            settings.CopilotPrimaryAccount = null;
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

        var targetAccount = catalog?.Accounts.FirstOrDefault(account => account.Id == target);
        if (targetAccount is null)
            throw new CopilotAccountUnavailableException(Loc.Get("CopilotAccount_NotAvailable"));

        var active = await session.Rpc.Account.GetActiveAsync(ct).ConfigureAwait(false);
        if (!MatchesAccount(active, targetAccount))
        {
            // An inherited credential can't be selected by setActive. A live extension host
            // can race the new account's managed policy; bind it before starting extensions.
            if (!targetAccount.IsSaved || (await session.Rpc.Extensions.ListAsync(ct).ConfigureAwait(false)).Configured == true)
                throw new CopilotAccountReloadRequiredException();

            // Let startup/prior managed policy settle before switching, then wait for the new account's
            // policy to apply so concurrent MCP settlements don't supersede each other and pause turns.
            await AwaitManagedSettingsAppliedAsync(session, ct).ConfigureAwait(false);
            try
            {
                await session.Rpc.Account.SetActiveAsync(target, ct).ConfigureAwait(false);
            }
            catch (RemoteRpcException ex)
            {
                System.Diagnostics.Trace.TraceWarning("[Copilot] Account switch rejected (RPC {0}): {1}", ex.ErrorCode, ex.Message);
                throw new CopilotAccountUnavailableException(Loc.Get("CopilotAccount_NotAvailable"), ex);
            }
            await AwaitManagedSettingsAppliedAsync(session, ct).ConfigureAwait(false);
            active = await session.Rpc.Account.GetActiveAsync(ct).ConfigureAwait(false);
        }

        if (!MatchesAccount(active, targetAccount))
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
        // The pinned primary account can differ from the runtime's startup ambient account,
        // so bind unqualified models explicitly whenever multiple accounts (or a pinned primary) exist.
        if (EffectivePrimaryCopilotAccountId is not null || CachedModelCatalog?.Accounts.Count > 1)
            return CopilotModelCatalog.GetSessionModelSelection(options.Model, options.GitHub.Capi?.AutoTier);
        return null;
    }

    internal static bool IsManagedPolicySettlementRace(Exception ex)
        => ex is RemoteRpcException rpc
            && (rpc.Message.Contains("Managed MCP policy", StringComparison.OrdinalIgnoreCase)
                || rpc.Message.Contains("managed policy", StringComparison.OrdinalIgnoreCase));

    private async Task<CopilotSession> OpenOnGitHubAccountAsync(
        CopilotClient client, SessionOptionsBase options, string selection, Func<Task<CopilotSession>> open,
        bool isResume, CancellationToken ct)
    {
        // Fail fast before opening or resuming a session (and spinning up MCP servers) if the target account is gone.
        var catalog = CachedModelCatalog ?? await GetModelCatalogAsync(ct).ConfigureAwait(false);
        var precheckTarget = CopilotAccountSelection.IsQualified(selection)
            ? CopilotAccountSelection.AccountOf(selection)
            : EffectivePrimaryCopilotAccountId ?? (catalog.Accounts.Count > 1 ? catalog.DefaultAccountId : null);
        var target = catalog.Accounts.FirstOrDefault(account => account.Id == precheckTarget);
        if (target is null && (precheckTarget is not null || CopilotAccountSelection.IsQualified(selection)))
            throw new CopilotAccountUnavailableException(Loc.Get("CopilotAccount_NotAvailable"));

        // On a non-startup account the runtime can supersede its own extension policy
        // application during setActive. Start extensions on the already-bound session instead.
        var extensions = options.Extensions;
        var attachAfterSelection = extensions.Enabled == true && target is { IsStartupAccount: false };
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
            if (attachAfterSelection)
                options.Extensions = new SessionExtensionOptions { Enabled = false };
            CopilotSession session;
            try { session = await open(); }
            finally
            {
                options.Extensions = extensions;
                options.Model = requestedModel;
                options.GitHub.Capi = capi;
                options.Inference.ReasoningEffort = effort;
                options.Inference.ContextTier = tier;
            }

            try
            {
                await SelectGitHubAccountAsync(session, selection, ct);
                if (attachAfterSelection)
                {
                    // Keep the native session and its selected account alive. Only replace the
                    // SDK handle, as for a warm session refresh; disposing it here loses the login.
                    var resume = SessionConfigBuilder.ForExtensionAttachment(options);
                    if (!TryDetachSessionFromSdkRegistry(session))
                        throw new InvalidOperationException(Loc.Status_OriginalSessionUnavailable);
                    session = await client.ResumeSessionAsync(session.SessionId, resume, ct);
                    await AwaitManagedSettingsAppliedAsync(session, ct);
                    await SelectGitHubAccountAsync(session, selection, ct);
                }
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

                // A fresh session that still can't bind the account cannot be fixed by another reload.
                if (ex is CopilotAccountReloadRequiredException)
                    throw new CopilotAccountUnavailableException(Loc.Get("CopilotAccount_NotAvailable"), ex);

                // Switching accounts immediately after open can race with startup MCP policy settlement
                // (github/copilot-cli#5750). Retry once on a clean session handle.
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
