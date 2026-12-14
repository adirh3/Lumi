using System.Text.Json.Serialization;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace Lumi.Models;

public sealed record CopilotChatUsage(
    string SessionId,
    double? SessionNanoAiu = null,
    bool SessionPartial = false,
    double? EarlierNanoAiu = null,
    bool EarlierPartial = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? InheritedNanoAiu = 0)
{
    [JsonIgnore]
    public double? ReportedNanoAiu => Add(EarlierNanoAiu, SessionNanoAiu is { } amount && InheritedNanoAiu is { } inherited
        ? Math.Max(0, amount - inherited) : null);

    [JsonIgnore]
    public bool IsPartial => EarlierPartial || SessionPartial;

    internal static bool IsVisibleFor(Chat? chat, bool isCopilotEligible) => chat is not null
        && (chat.CopilotCreditUsage is not null
            || (chat.CopilotSessionId is not null && isCopilotEligible));

    internal static CopilotChatUsage BeginSession(CopilotChatUsage? previous, string sessionId, bool missingEarlierUsage = false)
        => new(sessionId, EarlierNanoAiu: previous?.ReportedNanoAiu,
            EarlierPartial: missingEarlierUsage || previous?.IsPartial == true || previous is { InheritedNanoAiu: null });

    internal CopilotChatUsage Apply(UsageGetMetricsResult metrics, bool beforeForkWork = false)
    {
        double? reported = null;
        var partial = false;
        foreach (var model in metrics.ProviderModelMetrics ?? [])
        {
            if (model.Provider?.Kind != ModelProviderKind.Copilot)
            {
                partial |= model.Provider is null;
                continue;
            }

            var usage = model.Metrics;
            var complete = usage.AiCreditsStatus == AiCreditsStatus.Complete;
            if (usage.TotalNanoAiu is { } amount && double.IsFinite(amount) && amount >= 0
                && (complete || usage.AiCreditsStatus == AiCreditsStatus.Partial))
                reported = Add(reported, amount);
            else
                complete = false;
            partial |= !complete;
        }

        // Old snapshots can have a session subtotal but no provider attribution.
        partial |= metrics.ProviderModelMetrics is not { Length: > 0 }
            && (metrics.ModelMetrics.Count > 0 || metrics.TotalNanoAiu > 0);
        if (InheritedNanoAiu is null)
        {
            if (reported is null && partial)
                return this with { SessionPartial = true };
            // A native fork includes the source's billing history. Its first snapshot is a baseline, not a charge.
            return this with
            {
                InheritedNanoAiu = reported ?? 0,
                SessionNanoAiu = reported,
                SessionPartial = partial,
                EarlierPartial = EarlierPartial || partial || SessionPartial || !beforeForkWork,
            };
        }

        // An incomplete or older read must not erase usage we already observed.
        if (SessionNanoAiu is { } current && (reported is null || reported < current))
            return this with { SessionPartial = true };

        return this with { SessionNanoAiu = reported, SessionPartial = partial };
    }

    private static double? Add(double? left, double? right)
        => left is { } a && right is { } b ? a + b : left ?? right;
}
