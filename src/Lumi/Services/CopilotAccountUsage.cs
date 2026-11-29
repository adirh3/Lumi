using Microsoft.Copilot.Rpc;

namespace Lumi.Services;

public sealed record CopilotAccountUsage(long Used, long Total, double UsedPercent, DateTimeOffset ResetDate)
{
    internal static CopilotAccountUsage? FromQuota(AccountGetQuotaResult? quota, DateTimeOffset? now = null)
    {
        if (quota?.QuotaSnapshots is not { } snapshots)
            return null;

        // Paid plans can report unlimited chat alongside their metered allowance; Free can report it under chat.
        snapshots.TryGetValue("premium_interactions", out var premium);
        snapshots.TryGetValue("chat", out var chat);
        var allowance = Metered(premium) ?? Metered(chat);
        if (allowance is null)
            return null;

        // Both GitHub AI credits and legacy premium requests reset on the first of the month
        // at midnight UTC. The runtime can put the observation time in the reset field instead.
        var utc = (now ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var reset = new DateTimeOffset(utc.Year, utc.Month, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(1);
        return new(allowance.UsedRequests, allowance.EntitlementRequests, 100 - allowance.RemainingPercentage, reset);
    }

    private static AccountQuotaSnapshot? Metered(AccountQuotaSnapshot? snapshot) =>
        snapshot is { IsUnlimitedEntitlement: false, EntitlementRequests: > 0, UsedRequests: >= 0,
            RemainingPercentage: >= 0 and <= 100 } ? snapshot : null;
}
