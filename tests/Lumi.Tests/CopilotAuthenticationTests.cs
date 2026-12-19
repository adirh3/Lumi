using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using Xunit;

namespace Lumi.Tests;

public sealed class CopilotAuthenticationTests
{
#pragma warning disable GHCP001 // Only stored user identities may be removed via the SDK.
    [Theory]
    [InlineData("user", true, true)]
    [InlineData("token", true, false)]
    [InlineData("env", true, false)]
    [InlineData("gh-cli", true, false)]
    [InlineData("user", false, false)]
    public void SignOutTargetsOnlyTheSelectedStoredAccount(
        string authType, bool authenticated, bool expected)
    {
        var status = new GetAuthStatusResponse
        {
            IsAuthenticated = authenticated,
            AuthType = authType,
            Host = "https://github.com",
            Login = "current-user"
        };
        var target = CopilotService.GetSignOutIdentity(status);

        Assert.Equal(expected, target is not null);
        if (target is not null)
        {
            Assert.Equal(AuthInfoType.User, target.Type);
            Assert.Equal("https://github.com", target.Host);
            Assert.Equal("current-user", target.Login);
        }
    }

    [Fact]
    public void AWindowsVaultFallbackCannotSignOutAnotherEnvironmentIdentity()
    {
        var status = new GetAuthStatusResponse
        {
            IsAuthenticated = true, AuthType = "env", Host = "https://github.com", Login = "personal"
        };
        var stored = new AuthIdentity { Type = AuthInfoType.User, Host = status.Host, Login = "personal" };
        Assert.Same(stored, CopilotService.GetSignOutIdentity(status, stored));
        status.Login = "work";
        Assert.Null(CopilotService.GetSignOutIdentity(status, stored));
    }
#pragma warning restore GHCP001

    [Fact]
    public async Task SharedLoginChangesUpdateSettingsIdentityAndQuota()
    {
        await using var browser = new BrowserService();
        using var settings = new SettingsViewModel(
            new DataStore(new AppData()), TestCopilot.Shared, browser, new UpdateService());
        var login = new GitHubLoginViewModel(TestCopilot.Shared);
        settings.LoginVM = login;

        login.GitHubLogin = "octocat";
        login.IsAuthenticated = true;
        Assert.True(settings.IsAuthenticated);
        Assert.Equal("octocat", settings.GitHubLogin);

        settings.EasyConnect.GitHubUsage = new CopilotAccountUsage(50, 100, 50, DateTimeOffset.UtcNow);
        login.GitHubLogin = "another-user";
        Assert.Equal("another-user", settings.GitHubLogin);
        Assert.Null(settings.EasyConnect.GitHubUsage);

        login.GitHubLogin = "";
        login.IsAuthenticated = false;
        Assert.False(settings.IsAuthenticated);
        Assert.Empty(settings.GitHubLogin);
        Assert.Null(settings.EasyConnect.GitHubUsage);
    }

    [Fact]
    public void CopilotAllowanceSkipsUnlimitedChatAndCompletionsBuckets()
    {
        var quota = new AccountGetQuotaResult
        {
            QuotaSnapshots = new Dictionary<string, AccountQuotaSnapshot>
            {
                ["chat"] = Snapshot(100, 0, unlimited: true),
                ["completions"] = Snapshot(100, 0, unlimited: true),
                ["premium_interactions"] = Snapshot(37.8, 1_000_000, unlimited: false, used: 621_617),
            }
        };

        var usage = Assert.IsType<CopilotAccountUsage>(CopilotAccountUsage.FromQuota(quota));
        Assert.Equal(62.2, usage.UsedPercent, 1);
        Assert.Equal(621_617, usage.Used);
        Assert.Equal(1_000_000, usage.Total);

        quota.QuotaSnapshots.Remove("premium_interactions");
        Assert.Null(CopilotAccountUsage.FromQuota(quota));
    }

    [Fact]
    public void CopilotFreeUsesTheMeteredChatAllowanceWithoutAPremiumBucket()
    {
        var quota = new AccountGetQuotaResult
        {
            QuotaSnapshots = new Dictionary<string, AccountQuotaSnapshot>
            {
                ["chat"] = Snapshot(80, 300, unlimited: false, used: 60),
                ["completions"] = Snapshot(100, 0, unlimited: true),
            }
        };

        var free = Assert.IsType<CopilotAccountUsage>(CopilotAccountUsage.FromQuota(quota));
        Assert.Equal((60L, 300L, 20d), (free.Used, free.Total, free.UsedPercent));

        quota.QuotaSnapshots["premium_interactions"] = Snapshot(90, 1_000, unlimited: false, used: 100);
        var premium = Assert.IsType<CopilotAccountUsage>(CopilotAccountUsage.FromQuota(quota));
        Assert.Equal(1_000, premium.Total);
    }

    [Theory]
    [InlineData(0, 100, false, 100d)]
    [InlineData(100, 100, false, 0d)]
    [InlineData(100, 0, false, null)]
    [InlineData(100, 100, true, null)]
    [InlineData(double.NaN, 100, false, null)]
    public void CopilotAllowanceDistinguishesRealExtremesFromUnavailable(
        double remaining, long entitlement, bool unlimited, double? expectedUsed)
    {
        var quota = new AccountGetQuotaResult
        {
            QuotaSnapshots = new Dictionary<string, AccountQuotaSnapshot>
            {
                ["premium_interactions"] = Snapshot(remaining, entitlement, unlimited),
            }
        };

        Assert.Equal(expectedUsed, CopilotAccountUsage.FromQuota(quota)?.UsedPercent);
    }

    [Theory]
    [InlineData("2026-11-29T20:45:00+02:00", "2026-12-01T00:00:00Z")]
    [InlineData("2027-01-01T01:00:00+02:00", "2027-01-01T00:00:00Z")]
    [InlineData("2027-01-01T02:00:00+02:00", "2027-02-01T00:00:00Z")]
    public void CopilotAllowanceResetsAtTheNextUtcMonthInsteadOfTheObservationDate(
        string observedAt, string expectedReset)
    {
        var now = DateTimeOffset.Parse(observedAt, System.Globalization.CultureInfo.InvariantCulture);
        var snapshot = Snapshot(40, 100, unlimited: false, used: 60);
        snapshot.ResetDate = now.AddSeconds(1);
        var quota = new AccountGetQuotaResult
        {
            QuotaSnapshots = new Dictionary<string, AccountQuotaSnapshot> { ["premium_interactions"] = snapshot }
        };

        var usage = Assert.IsType<CopilotAccountUsage>(CopilotAccountUsage.FromQuota(quota, now));
        Assert.Equal(DateTimeOffset.Parse(expectedReset, System.Globalization.CultureInfo.InvariantCulture), usage.ResetDate);
        Assert.Equal(TimeSpan.Zero, usage.ResetDate.Offset);
    }

    private static AccountQuotaSnapshot Snapshot(double remaining, long entitlement, bool unlimited, long used = 0) => new()
    {
        RemainingPercentage = remaining,
        EntitlementRequests = entitlement,
        IsUnlimitedEntitlement = unlimited,
        UsedRequests = used,
        Overage = 0,
        OverageAllowedWithExhaustedQuota = false,
    };

    [Fact]
    public void ParseStoredCopilotIdentity_SupportsCliConfigCommentsAndCamelCaseKey()
    {
        var identity = CopilotService.ParseStoredCopilotIdentity("""
            // User settings belong in settings.json.
            {
              "lastLoggedInUser": {
                "host": "https://github.com",
                "login": "octocat"
              },
            }
            """);

        Assert.Equal("octocat", identity.Login);
        Assert.Equal("https://github.com", identity.Host);
    }

    [Theory]
    // PROVABLY transient server-side failures: an internal twirp/usersd RPC failure (observed
    // verbatim in ~/.copilot/logs, CLI 1.0.60), or a plain 5xx-style "unavailable"/"timeout" phrase.
    [InlineData("401 unauthorized: authenticating token: twirp error internal: twirp error internal: failed to do request: Post \"http://usersd.usersd-production.svc.cluster.local:8080\"")]
    [InlineData("CAPIError: 401 401 401 unauthorized: authenticating token: twirp error internal")]
    [InlineData("503 service unavailable: 401 unauthorized")]
    [InlineData("401 Unauthorized — backend temporarily unavailable")]
    [InlineData("502 bad gateway: gateway timeout")]
    public void IsTransientServerAuthError_RetriesOnlyProvableServerInternalMarkers(string error)
        => Assert.True(CopilotService.IsTransientServerAuthError(error));

    [Theory]
    // CRITICAL login-path guard: anything that could be a genuine logout / expired-token / SSO /
    // denial — including a BARE 401/403, an empty body, or "AuthenticateToken authentication failed"
    // on its own — must NOT be auto-retried; it has to surface so the user can re-authenticate.
    [InlineData("401 unauthorized: Bad credentials")]
    [InlineData("403 Forbidden: token does not have the required scopes")]
    [InlineData("403 {\"message\":\"You do not have access to this model\",\"code\":\"model_not_supported\"}")]
    [InlineData("403 {\"message\":\"Resource not accessible by integration\",\"code\":\"forbidden\"}")]
    [InlineData("401 unauthorized: unauthorized: AuthenticateToken authentication failed")]
    [InlineData("403 {\"message\":\"\",\"code\":\"forbidden\"}")]
    [InlineData("CAPIError: 403 {\"message\":\"\",\"code\":\"forbidden\"}")]
    [InlineData("401 Unauthorized")]
    [InlineData("403 Forbidden")]
    [InlineData("401 unauthorized: authenticating token: token expired")]
    [InlineData("403 forbidden: SSO authorization required")]
    // Genuine denials that happen to embed a generic "try again later" must NOT be auto-retried:
    // the phrase is not proof of a transient server-internal failure. Regression guard for the
    // string overload, which has no error-category to fall back on (rate-limit/quota/SSO wording).
    [InlineData("403 forbidden: SSO authorization required, please try again later")]
    [InlineData("401 unauthorized: Bad credentials. Please try again later.")]
    [InlineData("You have been rate limited, try again later")]
    [InlineData("Session not found")]
    [InlineData("The operation was canceled.")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void IsTransientServerAuthError_DoesNotRetryGenuineOrUnrelatedFailures(string? error)
        => Assert.False(CopilotService.IsTransientServerAuthError(error));

    [Theory]
    // Structured session.error payloads: retry ONLY when the message carries a provable backend-
    // internal marker, regardless of the auth status/category.
    [InlineData(401, "authentication", "401 unauthorized: authenticating token: twirp error internal")]
    [InlineData(500, "query", "twirp error internal: failed to do request")]
    [InlineData(503, "authentication", "service temporarily unavailable")]
    public void IsTransientServerAuthError_Structured_RetriesOnlyProvableServerInternalMarkers(int? statusCode, string? errorType, string? message)
        => Assert.True(CopilotService.IsTransientServerAuthError(statusCode, errorType, message));

    [Theory]
    // CRITICAL login-path guard (structured): a 401/403 status or an authentication/authorization
    // category is NOT transient on its own. Bare/empty auth errors and genuine denials must surface,
    // and quota/rate-limit/context categories (even when worded like "try again later") are never
    // routed through the auth-retry path.
    [InlineData(403, "authorization", "")]
    [InlineData(401, "authentication", "")]
    [InlineData(403, "authorization", null)]
    [InlineData(null, "authorization", "")]
    [InlineData(403, null, "")]
    [InlineData(401, "authentication", "Unauthorized")]
    [InlineData(401, "authentication", "Bad credentials")]
    [InlineData(401, "authentication", "your token has expired")]
    [InlineData(403, "authorization", "You do not have access to this model")]
    [InlineData(403, "authorization", "Resource not accessible by integration")]
    [InlineData(403, "authorization", "token does not have the required scopes")]
    [InlineData(403, "authorization", "SSO authorization required")]
    // A genuine auth-category denial whose message embeds "try again later" must stay non-transient
    // (it would have wrongly matched the old allow-list and looped the user instead of re-auth):
    [InlineData(403, "authorization", "SSO authorization required. Please try again later.")]
    [InlineData(429, "rate_limit", "You have been rate limited, try again later")]
    [InlineData(402, "quota", "quota_exceeded")]
    [InlineData(413, "context_limit", "context window exceeded")]
    [InlineData(500, "query", "internal server error")]
    public void IsTransientServerAuthError_Structured_DoesNotRetryGenuineOrNonAuthFailures(int? statusCode, string? errorType, string? message)
        => Assert.False(CopilotService.IsTransientServerAuthError(statusCode, errorType, message));

    [Theory]
    [InlineData("Session not found")]
    [InlineData("Session file not found")]
    [InlineData("no persisted or in-memory events found")]
    [InlineData("Session b07261bb-78da-4fc2-9b29-9df36be5ebff has no saved events to resume")]
    public void IsMissingSessionError_MatchesNativeRuntimeMissingHistoryErrors(string message)
        => Assert.True(CopilotService.IsMissingSessionError(null, message));
}
