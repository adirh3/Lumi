namespace Lumi.ChatUI;

/// <summary>
/// The words the shared chat UI shows itself. Each app sets these once, before it loads its first view, to
/// its own translations; the names are the desktop's.
/// </summary>
public static class ChatText
{
    public static Func<string, string> Lookup { get; set; } = static key => key;

    /// <summary>The language the app is shown in, as a culture name.</summary>
    public static Func<string> Language { get; set; } = static () => "en";
}

/// <summary>A shared template's text: <c>{ui:Str ShowDiff}</c>.</summary>
public sealed class StrExtension(string key)
{
    public string Key { get; } = key;

    public object ProvideValue(IServiceProvider services) => ChatText.Lookup(Key);
}