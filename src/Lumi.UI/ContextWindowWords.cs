using System.Globalization;
using Lumi.Remote.Protocol;

namespace Lumi.UI;

/// <summary>How the context window's ring and card put its numbers.</summary>
public static class ContextWindowWords
{
    /// <summary>The parts that fill the window, by the words that name them.</summary>
    public const string Conversation = "Chat_ContextWindow_Conversation";
    public const string Instructions = "Chat_ContextWindow_System";
    public const string Tools = "Chat_ContextWindow_Tools";

    /// <summary>From here on the window is filling up.</summary>
    private const int HighPercent = 75;

    public static int Percent(long current, long limit) =>
        current <= 0 || limit <= 0 ? 0 : (int)Math.Clamp(Math.Round(100.0 * current / limit), 0, 100);

    public static double Sweep(long current, long limit) =>
        current > 0 && limit > 0 ? Math.Min(Percent(current, limit), 99.9) * 3.6 : 0;

    public static bool IsHigh(long current, long limit) => Percent(current, limit) >= HighPercent;

    public static string? Cost(SessionCost? cost) => cost is null ? null : $"{cost.Amount} {cost.Currency}";

    /// <summary>"950", "12.4K", "1.05M", as the language writes them.</summary>
    public static string Tokens(long tokens) => tokens switch
    {
        < 1_000 => $"{tokens}",
        < 1_000_000 => UIText.Format("ModelPicker_CompactThousands", (tokens / 1_000.0).ToString("0.#", CultureInfo.CurrentCulture)),
        _ => UIText.Format("ModelPicker_CompactMillions", (tokens / 1_000_000.0).ToString("0.##", CultureInfo.CurrentCulture))
    };

    public static string Used(long current, long limit) =>
        current > 0 && limit > 0 ? UIText.Format("Chat_ContextWindow_UsedFormat", Tokens(current), Tokens(limit)) : "";

    public static string Remaining(long current, long limit) =>
        current > 0 && limit > 0 ? UIText.Format("Chat_ContextWindow_RemainingFormat", Tokens(Math.Max(limit - current, 0))) : "";

    /// <summary>"12K / 100K".</summary>
    public static string OfLimit(long current, long limit) =>
        current > 0 && limit > 0 ? $"{Tokens(current)} / {Tokens(limit)}" : "";

    public static string RingTip(long current, long limit) => current > 0 && limit > 0
        ? UIText.Format("Chat_ContextWindow_RingToolTip", Percent(current, limit), OfLimit(current, limit))
        : UIText.Lookup("Chat_ContextWindow_Title");

    /// <summary>How the chat stands in one word or two. It is compacted by itself once it reaches the threshold.</summary>
    public static string Health(long current, long limit, long threshold)
    {
        if (current <= 0 || limit <= 0)
            return "";

        return UIText.Lookup(threshold > 0 && current >= threshold ? "Chat_ContextWindow_HealthThreshold"
            : threshold > 0 && threshold - current <= Math.Max(threshold / 10, 1) ? "Chat_ContextWindow_HealthCompactionSoon"
            : Percent(current, limit) switch
            {
                < 60 => "Chat_ContextWindow_HealthPlenty",
                < 80 => "Chat_ContextWindow_HealthHealthy",
                _ => "Chat_ContextWindow_HealthFilling"
            });
    }

    public static string Headroom(long current, long threshold) => threshold <= 0 ? ""
        : current >= threshold ? UIText.Lookup("Chat_ContextWindow_AutoCompactionReached")
        : UIText.Format("Chat_ContextWindow_UntilAutoCompaction", Tokens(threshold - Math.Max(current, 0)));

    public static string Tier(bool isLong) => UIText.Lookup(isLong ? "ContextWindow_Long" : "ContextWindow_Default");

    /// <summary>The parts that fill the window. Their shares add up to a hundred.</summary>
    public static IReadOnlyList<ContextShare> Breakdown(long systemTokens, long conversationTokens, long toolDefinitionTokens)
    {
        long[] tokens = [Math.Max(conversationTokens, 0), Math.Max(systemTokens, 0), Math.Max(toolDefinitionTokens, 0)];
        var shares = SharePercents(tokens);
        return
        [
            new(Conversation, tokens[0], shares[0]),
            new(Instructions, tokens[1], shares[1]),
            new(Tools, tokens[2], shares[2])
        ];
    }

    /// <summary>Whole percentages that add up to a hundred: what rounding down leaves goes to the largest remainders.</summary>
    public static int[] SharePercents(params long[] tokenCounts)
    {
        var tokens = tokenCounts.Select(static count => Math.Max(count, 0)).ToArray();
        var total = tokens.Sum();
        if (total <= 0)
            return new int[tokens.Length];

        var exact = tokens.Select(count => 100.0 * count / total).ToArray();
        var shares = exact.Select(static share => (int)Math.Floor(share)).ToArray();
        foreach (var index in Enumerable.Range(0, tokens.Length)
                     .OrderByDescending(index => exact[index] - Math.Floor(exact[index]))
                     .ThenByDescending(index => tokens[index])
                     .ThenBy(static index => index)
                     .Take(100 - shares.Sum()))
            shares[index]++;
        return shares;
    }
}

/// <inheritdoc cref="IContextShare"/>
public sealed record ContextShare(string LabelKey, long Tokens, int SharePercent) : IContextShare
{
    public string Label => UIText.Lookup(LabelKey);
    public string ShareDisplay => $"{SharePercent}%";
    public string TokensDisplay => ContextWindowWords.Tokens(Tokens);
}