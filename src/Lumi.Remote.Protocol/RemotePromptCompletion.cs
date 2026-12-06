namespace Lumi.Remote.Protocol;

public sealed record RemotePromptCompletion(string Prefix, Guid? ProjectId)
{
    public const int MaxPromptLength = 160;
    public const int MaxJsonBytes = 2048;

    public static bool CanComplete(string? prefix)
    {
        if (prefix is not { Length: > 0 and < MaxPromptLength }
            || prefix.AsSpan().Trim().Length < 3
            || prefix.IndexOfAny(['\r', '\n', '[', ']']) >= 0)
            return false;

        var token = prefix.AsSpan(prefix.LastIndexOf(' ') + 1);
        return token.IsEmpty || token[0] is not ('#' or '@' or '/' or '$');
    }

    public static bool Extends(string prompt, string prefix) =>
        prompt.Length > prefix.Length && prompt.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
}
