using System.Globalization;

namespace Lumi.UI;

/// <summary>
/// The words the shared UI shows itself. Each app sets these once, before it loads its first view, to
/// its own translations; the names are the desktop's.
/// </summary>
public static class UIText
{
    public static Func<string, string> Lookup { get; set; } = static key => key;

    /// <summary>The language the app is shown in, as a culture name.</summary>
    public static Func<string> Language { get; set; } = static () => "en";

    public static string Format(string key, params object?[] values) =>
        string.Format(CultureInfo.CurrentCulture, Lookup(key), values);

    /// <summary>"8s", "1m 42s", "2m", "1h 5m".</summary>
    public static string Duration(TimeSpan duration)
    {
        var totalSeconds = Math.Max(1, (long)Math.Round(duration.TotalSeconds));
        if (totalSeconds < 60)
            return Format("Chat_DurationSeconds", totalSeconds);

        var minutes = totalSeconds / 60;
        var seconds = totalSeconds % 60;
        if (minutes < 60)
            return seconds == 0 ? Format("Chat_DurationMinutes", minutes) : Format("Chat_DurationMinutesSeconds", minutes, seconds);

        var hours = minutes / 60;
        minutes %= 60;
        return minutes == 0 ? Format("Chat_DurationHours", hours) : Format("Chat_DurationHoursMinutes", hours, minutes);
    }

    /// <summary>"Just now", "9m ago", "3h ago", "2d ago", then the day.</summary>
    public static string Ago(DateTimeOffset timestamp)
    {
        var age = DateTimeOffset.Now - timestamp;
        if (age < TimeSpan.FromMinutes(1))
            return Lookup("Library_Time_JustNow");
        if (age < TimeSpan.FromHours(1))
            return Format("Library_Time_MinutesAgo", (int)age.TotalMinutes);
        if (age < TimeSpan.FromDays(1))
            return Format("Library_Time_HoursAgo", (int)age.TotalHours);
        if (age < TimeSpan.FromDays(7))
            return Format("Library_Time_DaysAgo", (int)age.TotalDays);
        return timestamp.ToString(age < TimeSpan.FromDays(365) ? "MMM d" : "MMM d, yyyy", CultureInfo.CurrentCulture);
    }
}

/// <summary>A shared template's text: <c>{ui:Str ShowDiff}</c>.</summary>
public sealed class StrExtension(string key)
{
    public string Key { get; } = key;

    public object ProvideValue(IServiceProvider services) => UIText.Lookup(Key);
}