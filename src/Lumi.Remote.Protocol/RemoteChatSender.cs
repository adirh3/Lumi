namespace Lumi.Remote.Protocol;

/// <summary>
/// A message one chat sent another with <c>manage_chats</c>, which carries the sender as its author ("Lumi Manager · its
/// title"). My Lumi shows such a message as a quiet line rather than as words of the user's, on the PC and the phone.
/// </summary>
public static class RemoteChatSender
{
    public const string AuthorPrefix = "Lumi Manager";
    private const string Separator = " · ";
    private const string ComputerPrefix = AuthorPrefix + " (computer)" + Separator;

    public static string AuthorFor(string? chatTitle) =>
        string.IsNullOrWhiteSpace(chatTitle) ? AuthorPrefix : $"{AuthorPrefix}{Separator}{chatTitle.Trim()}";

    // Older clients still recognize a relayed message. A computer never links to a same-named local chat.
    public static string AuthorForComputer(string name) => $"{ComputerPrefix}Lumi{Separator}{name.Trim()}";

    public static bool IsFromComputer(string? author) => author?.StartsWith(ComputerPrefix, StringComparison.Ordinal) == true;

    /// <summary>The title of the chat that sent a message, "" when that chat had none, or null when no chat sent it.</summary>
    public static string? TitleOf(string? author)
    {
        if (author is null || !author.StartsWith(AuthorPrefix, StringComparison.Ordinal))
            return null;

        var separator = author.IndexOf(Separator, AuthorPrefix.Length, StringComparison.Ordinal);
        return separator < 0 ? "" : author[(separator + Separator.Length)..].Trim();
    }
}
