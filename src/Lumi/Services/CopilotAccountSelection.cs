namespace Lumi.Services;

/// <summary>Thrown when a chat targets a saved GitHub Copilot account that is no longer available.</summary>
public sealed class CopilotAccountUnavailableException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);

/// <summary>
/// Changing this account requires binding a fresh handle before extensions start.
/// Callers release the cached handle and cold-resume the same session ID.
/// </summary>
internal sealed class CopilotAccountReloadRequiredException()
    : InvalidOperationException("Reloading session to select the GitHub Copilot account.");

/// <summary>Separates Lumi's persisted picker identity from the model id the runtime accepts.</summary>
internal static class CopilotAccountSelection
{
    private const string Prefix = "ghcp:";

    public static bool IsQualified(string? selection)
        => selection?.StartsWith(Prefix, StringComparison.Ordinal) == true;

    public static string For(string accountId, string model)
        => $"{Prefix}{Uri.EscapeDataString(accountId)}:{model}";

    public static string? AccountOf(string? selection)
        => TryParse(selection, out var account, out _) ? account : null;

    public static string? ModelOf(string? selection)
        => TryParse(selection, out _, out var model) ? model : selection;

    private static bool TryParse(string? selection, out string account, out string model)
    {
        if (selection is not null && IsQualified(selection))
        {
            var split = selection.IndexOf(':', Prefix.Length);
            if (split > Prefix.Length && split < selection.Length - 1)
            {
                account = Uri.UnescapeDataString(selection[Prefix.Length..split]);
                model = selection[(split + 1)..];
                return true;
            }
        }

        account = model = "";
        return false;
    }
}
