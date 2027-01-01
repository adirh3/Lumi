using System.Globalization;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using StrataTheme.Controls;

namespace Lumi.UI;

/// <summary>
/// Whose chat it is: its agent's glyph, or its project's initial, on a tint of the project's own hue. Value equality
/// keeps a refresh that changes nothing from repainting it.
/// </summary>
public sealed record ChatMark(string Glyph, Color Hue)
{
    // Mid-tone hues read on both a dark and a light surface, like chat tag colors do. Amber is left out: on the
    // launchpad it means "waiting on you".
    private static readonly Color[] ProjectHues =
    [
        Color.Parse("#818CF8"),
        Color.Parse("#34D399"),
        Color.Parse("#F472B6"),
        Color.Parse("#38BDF8"),
        Color.Parse("#A78BFA"),
        Color.Parse("#2DD4BF"),
    ];

    private static readonly Color AgentOnlyHue = Color.Parse("#9CA3AF");

    /// <summary>No identity: a chat with neither project nor agent, or every chat at once.</summary>
    public static ChatMark Empty { get; } = new("", Colors.Transparent);

    public IBrush Foreground => new ImmutableSolidColorBrush(Hue);

    public IBrush Background => new ImmutableSolidColorBrush(Color.FromArgb(0x2E, Hue.R, Hue.G, Hue.B));

    /// <summary>
    /// The project's own hue, on every surface that shows its identity. Guid hashes are stable across processes, so it
    /// is the same on each of the user's devices.
    /// </summary>
    public static Color HueFor(Guid projectId) =>
        ProjectHues[(int)((uint)projectId.GetHashCode() % (uint)ProjectHues.Length)];

    public static string InitialOf(string name) =>
        name.Trim() is { Length: > 0 } trimmed
            ? TextCasing.ToUpper(StringInfo.GetNextTextElement(trimmed))
            : "•";

    /// <summary>Null when the chat has neither a project nor an agent: its title stands on its own.</summary>
    public static ChatMark? Create(Guid? projectId, string? projectName, string? agentName, string? agentGlyph)
    {
        var hasProject = projectId is not null && !string.IsNullOrWhiteSpace(projectName);
        var hasAgent = !string.IsNullOrWhiteSpace(agentName);
        if (!hasProject && !hasAgent)
            return null;

        var glyph = hasAgent && !string.IsNullOrWhiteSpace(agentGlyph)
            ? agentGlyph
            : InitialOf(hasProject ? projectName! : agentName!);
        return new ChatMark(glyph, hasProject ? HueFor(projectId!.Value) : AgentOnlyHue);
    }
}