using System.Text.RegularExpressions;
using Avalonia.Media;
using Lumi.ViewModels;
using StrataTheme.Controls;

namespace Lumi.UI;

/// <summary>One run of a starter's label: plain words, or a blank the user fills in before sending.</summary>
/// <param name="SpaceBefore">The template has a space before this part; parts are laid out side by side.</param>
public sealed record LaunchpadTemplatePart(string Text, bool IsBlank, bool SpaceBefore);

/// <summary>
/// Starter templates: a blank is a short bracketed label ("Plan a trip to [where?]"). The capsule shows it as a dotted
/// blank, and the composer receives the template as it is and selects each blank in turn for the user to type over.
/// </summary>
public static partial class LaunchpadTemplate
{
    [GeneratedRegex(@"\[[^\[\]\r\n]{1,40}\]")]
    private static partial Regex Blank();

    /// <summary>The template's blanks as they appear in it, brackets included, in order and without repeats.</summary>
    public static IReadOnlyList<string> Blanks(string template)
        => Blank().Matches(template).Select(static match => match.Value).Distinct(StringComparer.Ordinal).ToList();

    public static IReadOnlyList<LaunchpadTemplatePart> Parse(string template)
    {
        var parts = new List<LaunchpadTemplatePart>();
        var position = 0;
        foreach (Match match in Blank().Matches(template))
        {
            AddText(template[position..match.Index]);
            var spaceBefore = parts.Count > 0 && match.Index > 0 && char.IsWhiteSpace(template[match.Index - 1]);
            parts.Add(new LaunchpadTemplatePart(match.Value[1..^1].Trim(), IsBlank: true, spaceBefore));
            position = match.Index + match.Length;
        }

        AddText(template[position..]);
        return parts;

        void AddText(string text)
        {
            var trimmed = text.Trim();
            if (trimmed.Length > 0)
                parts.Add(new LaunchpadTemplatePart(trimmed, IsBlank: false, parts.Count > 0 && char.IsWhiteSpace(text[0])));
        }
    }

    /// <summary>The words as a starter's label shows them: its parts, spaced where the template spaces them.</summary>
    public static string Displayed(IReadOnlyList<LaunchpadTemplatePart> parts)
        => string.Concat(parts.Select(static (part, index) => index > 0 && part.SpaceBefore ? " " + part.Text : part.Text));
}

/// <summary>The icons of starters and setups. A key names one of the line icons wherever it is saved or sent.</summary>
public static class LaunchpadIcons
{
    /// <summary>The key's icon, or a lightbulb for one this version doesn't know.</summary>
    public static Geometry Of(string? key) => Find(key) ?? StrataIcons.Lightbulb;

    /// <summary>The key's own icon, or null for one this version doesn't know.</summary>
    public static Geometry? Find(string? key) => key switch
    {
        "bookmark" => StrataIcons.Bookmark,
        "globe" => StrataIcons.Globe,
        "calendar" => StrataIcons.Calendar,
        "people" => StrataIcons.People,
        "checklist" => StrataIcons.Checklist,
        "target" => StrataIcons.Target,
        "person" => StrataIcons.Person,
        "tag" => StrataIcons.Tag,
        "overlap" => StrataIcons.Overlap,
        "search" => StrataIcons.Search,
        "question" => StrataIcons.Question,
        "gift" => StrataIcons.Gift,
        "chat" => StrataIcons.Chat,
        "check-circle" => StrataIcons.CheckCircle,
        "shield-check" => StrataIcons.ShieldCheck,
        "book" => StrataIcons.Book,
        "mail" => StrataIcons.Mail,
        "reply" => StrataIcons.Reply,
        "wand" => StrataIcons.Wand,
        "share" => StrataIcons.Share,
        "pencil" => StrataIcons.Pencil,
        "document" => StrataIcons.Document,
        "document-plus" => StrataIcons.DocumentPlus,
        "layers" => StrataIcons.Layers,
        "database" => StrataIcons.Database,
        "folder" => StrataIcons.Folder,
        "files" => StrataIcons.Files,
        "wallet" => StrataIcons.Wallet,
        "retry" => StrataIcons.Retry,
        "bolt" => StrataIcons.Bolt,
        "sliders" => StrataIcons.Sliders,
        "plug" => StrataIcons.Plug,
        "shield" => StrataIcons.Shield,
        "copy" => StrataIcons.Copy,
        "bug" => StrataIcons.Bug,
        "beaker" => StrataIcons.Beaker,
        "diff" => StrataIcons.Diff,
        "branch" => StrataIcons.Branch,
        "cube" => StrataIcons.Cube,
        "chats" => StrataIcons.Chats,
        "clock" => StrataIcons.Clock,
        "lightbulb" => StrataIcons.Lightbulb,
        _ => null,
    };
}

/// <summary>
/// How a starter shows where it starts: the line icon the user gave it, else its project's initial on the project's hue,
/// its agent's emoji, or a glyph (an agent without an emoji, or Just chat's sparkle). Two that look the same are equal,
/// so a refresh that changes nothing repaints nothing.
/// </summary>
public sealed record LaunchpadBadge
{
    private ChatMark? _project;
    private string? _iconKey;
    private bool _isAgent;

    private LaunchpadBadge()
    {
    }

    /// <summary>No project and no agent.</summary>
    public static LaunchpadBadge JustChat { get; } = new();

    public static LaunchpadBadge OfProject(Guid id, string initial) => new() { _project = new ChatMark(initial, ChatMark.HueFor(id)) };

    public static LaunchpadBadge OfAgent(string? emoji) =>
        new() { GlyphText = string.IsNullOrWhiteSpace(emoji) ? null : emoji, _isAgent = true };

    /// <summary>The icon its user gave it, by its key (<see cref="LaunchpadIcons"/>), whatever its place.</summary>
    public static LaunchpadBadge OfIcon(string key) => new() { _iconKey = key };

    public bool HasInitial => _project is not null;
    public string Initial => _project?.Glyph ?? "";
    public IBrush? InitialForeground => _project?.Foreground;
    public IBrush? InitialBackground => _project?.Background;

    /// <summary>Its agent's emoji.</summary>
    public string? GlyphText { get; private init; }
    public bool HasGlyphText => GlyphText is not null;

    /// <summary>A filled glyph: an agent's, or Just chat's sparkle.</summary>
    public Geometry? Icon => !HasIcon ? null : _isAgent ? WorkspaceIcons.Agents : WorkspaceIcons.Sparkle;
    public bool HasIcon => !HasInitial && !HasGlyphText && !HasLineIcon;

    /// <summary>The line icon the user chose for it, drawn as Strata's line icons are.</summary>
    public Geometry? LineIcon => HasLineIcon ? LaunchpadIcons.Of(_iconKey) : null;
    public bool HasLineIcon => _iconKey is not null;
}

/// <summary>What fits on the row of setups; the rest gather into its stack.</summary>
public static class LaunchpadRow
{
    /// <summary>
    /// Which setups the row shows within <paramref name="available"/> pixels. All of them when they fit beside
    /// <paramref name="endWidth"/> (the new starter button); otherwise, beside the stack, as many as fit in order. The
    /// draft's own (<paramref name="keepIndex"/>) joins them in the place of learned setups from the row's end, never of
    /// kept ones, which hold their places whatever is lit; without such room it stays in the stack, which then wears its
    /// light. A divider (<paramref name="dividerWidth"/>) separates kept setups from learned ones while both show.
    /// <paramref name="fixedWidth"/> is what the row always shows besides them (the draft's chip, when no setup fits it).
    /// </summary>
    public static bool[] Fit(
        IReadOnlyList<double> widths,
        IReadOnlyList<bool> isKept,
        double available,
        double fixedWidth,
        double endWidth,
        double stackWidth,
        double dividerWidth,
        int keepIndex)
    {
        var count = widths.Count;
        var shown = new bool[count];
        Array.Fill(shown, true);
        if (Width() + fixedWidth + endWidth <= available)
            return shown;

        Array.Fill(shown, false);
        var budget = available - fixedWidth - stackWidth;
        for (var index = 0; index < count; index++)
        {
            shown[index] = true;
            if (Width() <= budget)
                continue;

            shown[index] = false;
            break;
        }

        if (keepIndex >= 0 && keepIndex < count && !shown[keepIndex])
        {
            var fitted = (bool[])shown.Clone();
            shown[keepIndex] = true;
            for (var index = count - 1; index >= 0 && Width() > budget; index--)
            {
                if (index != keepIndex && !isKept[index])
                    shown[index] = false;
            }

            if (Width() > budget)
                Array.Copy(fitted, shown, count);
        }

        return shown;

        double Width()
        {
            var total = 0d;
            bool anyKept = false, anyLearned = false;
            for (var index = 0; index < count; index++)
            {
                if (!shown[index])
                    continue;

                total += widths[index];
                anyKept |= isKept[index];
                anyLearned |= !isKept[index];
            }

            return anyKept && anyLearned ? total + dividerWidth : total;
        }
    }
}
