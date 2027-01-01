using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Lumi.Mobile.ViewModels;

namespace Lumi.Mobile.Layout;

/// <summary>
/// The tile of an agent, a project, a job and so on: the item's own emoji when it has one, otherwise its kind's icon in
/// the kind's hue, as on the desktop's Customize rows. It holds only what it shows. A template with every kind's icon
/// would build them all, and hide all but one, in every row of a list.
/// </summary>
public sealed class KindTile : RowTile
{
    public static readonly StyledProperty<LibrarySection> SectionProperty =
        AvaloniaProperty.Register<KindTile, LibrarySection>(nameof(Section));

    public static readonly StyledProperty<string?> GlyphProperty =
        AvaloniaProperty.Register<KindTile, string?>(nameof(Glyph));

    private bool _isStale = true;

    static KindTile() => AffectsMeasure<KindTile>(SectionProperty, GlyphProperty);

    public LibrarySection Section
    {
        get => GetValue(SectionProperty);
        set => SetValue(SectionProperty, value);
    }

    /// <summary>The item's emoji, shown instead of the kind's icon.</summary>
    public string? Glyph
    {
        get => GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SectionProperty || change.Property == GlyphProperty)
            _isStale = true;
    }

    // As late as a template is applied, when both the kind and the emoji are known.
    protected override Size MeasureOverride(Size availableSize)
    {
        if (_isStale)
        {
            _isStale = false;
            ShowKind();
        }

        return base.MeasureOverride(availableSize);
    }

    private void ShowKind()
    {
        if (Glyph is { } glyph)
        {
            if (Child is TextBlock text)
                text.Text = glyph;
            else
                Child = new TextBlock { Text = glyph };
            return;
        }

        var (icon, hue) = Section switch
        {
            LibrarySection.Lumis => ("Sparkle", "Agent"),
            LibrarySection.Skills => ("Bolt", "Skill"),
            LibrarySection.McpServers => ("Plug", "Connector"),
            LibrarySection.Sources => ("Globe", "Connector"),
            LibrarySection.Projects => ("Folder", "Project"),
            LibrarySection.Memories => ("Memory", "Memory"),
            _ => ("Clock", "Job")
        };
        Child = new PathIcon
        {
            [!PathIcon.DataProperty] = new DynamicResourceExtension("Mobile.Icon." + icon),
            [!PathIcon.ForegroundProperty] = new DynamicResourceExtension("Brush.Hue." + hue)
        };
    }
}
