namespace Lumi.ChatUI;

/// <summary>A file's folder beside its name. The path is the PC's, whatever this runs on.</summary>
public static class FilePaths
{
    public static string? DirectoryOf(string path) =>
        path.LastIndexOfAny(['\\', '/']) is > 0 and var separator ? path[..separator] : null;

    /// <summary>The folder, shortened to its last two levels.</summary>
    public static string? CompactDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return null;

        var parts = directory.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 2)
            return directory;

        var separator = directory.Contains('\\') ? "\\" : "/";
        return "\u2026" + separator + string.Join(separator, parts[^2..]);
    }
}