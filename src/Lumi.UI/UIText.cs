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

    public static string Format(string key, params ReadOnlySpan<object?> values) =>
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
}

/// <summary>A shared template's text: <c>{ui:Str ShowDiff}</c>.</summary>
public sealed class StrExtension(string key)
{
    public string Key { get; } = key;

    public object ProvideValue(IServiceProvider services) => UIText.Lookup(Key);
}