namespace Lumi.Remote.Protocol;

/// <summary>The task an agent was given, as its page folds it: its opening lines as plain text, the rest on demand.</summary>
public static class TaskPreview
{
    private const int FoldLength = 320;
    private const int FoldLines = 5;
    private const int MaxLength = 1200;

    /// <summary>Whether the page folds it.</summary>
    public static bool IsLong(string? task) =>
        task is not null && (task.Length > FoldLength || task.AsSpan().Count('\n') >= FoldLines);

    /// <summary>
    /// Its opening without the markdown markers. Bounded, so a task of several pages costs a few lines of text until the
    /// reader asks for the rest.
    /// </summary>
    public static string Of(string? task)
    {
        if (string.IsNullOrWhiteSpace(task))
            return "";

        var lines = QuotePreview.StripMarkdown(task.Length > MaxLength * 2 ? task[..(MaxLength * 2)] : task)
            .Split('\n')
            .Select(static line => line.Trim())
            .Where(static line => line.Length > 0);
        var preview = string.Join("\n", lines);
        return preview.Length > MaxLength ? preview[..MaxLength] : preview;
    }
}