using Avalonia;
using Avalonia.Controls;
using StrataTheme.Animation;

namespace Lumi.Views.Controls;

/// <summary>How a chat's header shares its row, and how its pills arrive.</summary>
public static class ChatHeaderLayout
{
    /// <summary>
    /// Below this width the pills take less room: the title and live pill narrow, the running pill shows
    /// only its faces, and the git pill only its branch and counts.
    /// </summary>
    private const double CompactWidth = 760;

    /// <param name="island">What the header spans.</param>
    /// <param name="layer">Holds the pills. Its classes say how much room they have.</param>
    /// <param name="bar">The title and the live step, with the actions docked beside or below them.</param>
    public static void Attach(Control island, Panel layer, DockPanel bar, WrapPanel actions)
    {
        island.SizeChanged += (_, e) => layer.Classes.Set("compact", e.NewSize.Width < CompactWidth);
        bar.SizeChanged += Fit;
        actions.SizeChanged += Fit;

        void Fit(object? sender, SizeChangedEventArgs e)
        {
            // The actions measure first in either dock. Reserve a usable title, ring and jump button
            // even before scrolling away, so revealing the live step never moves the transcript.
            var remaining = bar.Bounds.Width - actions.Bounds.Width - bar.HorizontalSpacing;
            var stacked = remaining < 210;
            DockPanel.SetDock(actions, stacked ? Dock.Bottom : Dock.Right);
            var titleSpace = stacked ? bar.Bounds.Width : remaining;
            layer.Classes.Set("tight", titleSpace < 384);
            layer.Classes.Set("plain-title", titleSpace < 240);
        }
    }

    /// <summary>A pill that appears mid-chat drops in rather than pops.</summary>
    public static void DropIn(Control pill, Func<bool> isAnimated) => pill.PropertyChanged += (_, e) =>
    {
        if (e.Property == Visual.IsVisibleProperty && pill.IsVisible && isAnimated())
            SlideFadeEntrance.Play(pill, offsetY: -6);
    };
}
