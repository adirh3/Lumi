using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Lumi.Mobile.Layout;

/// <summary>
/// The row of follow-up pills on the composer. Each pill is as wide as its words up to a cap that grows with the
/// row, from 288 dp on a 390 dp phone to far more on a tablet, so a long suggestion reads whole where there is room
/// for it. The row hides its scrollbar, so what says it scrolls is the next pill peeking in, and wide pills must not
/// take that away: where pills wider than a phone's would leave less than the arrow and the start of the words of the
/// first suggestion not in view, the widest give way evenly, never below 288 dp. A row that fits, or that already
/// shows enough of the next pill, keeps its pills as they are; so does a phone's, where no pill is wider than 288 dp.
/// </summary>
public sealed class FollowUpPillsPanel : StackPanel
{
    /// <summary>The row's width, from the screen's edge before the first pill; 0 until the row is laid out.</summary>
    public static readonly StyledProperty<double> RowWidthProperty =
        AvaloniaProperty.Register<FollowUpPillsPanel, double>(nameof(RowWidth));

    /// <summary>From the row's edge to the first pill, in line with the composer: the items' 12 dp margin.</summary>
    private const double Inset = 12;

    /// <summary>
    /// What the first suggestion not in view shows of itself: its arrow, which ends 27 dp in, and the start of its
    /// words. A pill's cap leaves this much of the next one in the row after the 12 dp before the first pill and the
    /// 8 dp gap, 102 dp in all.
    /// </summary>
    private const double NextPillPeek = 82;

    /// <summary>A pill's cap on a phone up to 390 dp, and the narrowest a wide pill gives way to.</summary>
    private const double PhoneCap = 288;

    /// <summary>
    /// How far a pill can run past the row's end and still read whole: its rounded end, 16 dp past its words, and
    /// 3 dp of them, the space after the last letter and a sliver of it. Cut no further, the pill doesn't say the row
    /// goes on, so the one after it has to.
    /// </summary>
    private const double UnnoticedCut = 19;

    static FollowUpPillsPanel() => AffectsMeasure<FollowUpPillsPanel>(RowWidthProperty);

    public double RowWidth
    {
        get => GetValue(RowWidthProperty);
        set => SetValue(RowWidthProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Orientation != Orientation.Horizontal)
            return base.MeasureOverride(availableSize);

        // The part of the row the pills show in. Until the row is laid out it is unknown, and pills keep a phone's cap.
        var view = RowWidth - Inset;
        var known = double.IsFinite(view) && view > 0;
        var cap = known ? Math.Max(PhoneCap, view - Spacing - NextPillPeek) : PhoneCap;
        var pills = new List<Control>(Children.Count);
        foreach (var child in Children)
        {
            child.Measure(new Size(cap, availableSize.Height));
            if (child.IsVisible)
                pills.Add(child);
        }

        if (known)
            KeepNextPillInView(pills, view, availableSize.Height);

        var width = Spacing * Math.Max(0, pills.Count - 1);
        var height = 0d;
        foreach (var pill in pills)
        {
            width += pill.DesiredSize.Width;
            height = Math.Max(height, pill.DesiredSize.Height);
        }

        return new Size(width, height);
    }

    /// <summary>
    /// While the first pill not in view shows less than <see cref="NextPillPeek"/> of itself, the widest pills before
    /// it give way what it lacks. Each round shows enough of it, brings it wholly into view so that a later pill is
    /// the next, or finds no pill left to give way, so the rounds are few; their bound only makes that plain.
    /// </summary>
    private void KeepNextPillInView(List<Control> pills, double view, double height)
    {
        for (var round = 0; round <= pills.Count; round++)
        {
            var (next, start) = FirstPillNotInView(pills, view);
            if (next < 0 || view - start >= NextPillPeek
                || !GiveWay(pills, next, NextPillPeek - (view - start), height))
                return;
        }
    }

    /// <summary>
    /// The first pill cut at the row's end by more than <see cref="UnnoticedCut"/>, and where it starts; -1 when every
    /// pill reads whole.
    /// </summary>
    private (int Index, double Start) FirstPillNotInView(List<Control> pills, double view)
    {
        var start = 0d;
        for (var i = 0; i < pills.Count; i++)
        {
            var width = pills[i].DesiredSize.Width;
            if (start + width - UnnoticedCut > view)
                return (i, start);
            start += width + Spacing;
        }

        return (-1, start);
    }

    /// <summary>
    /// Narrows the pills before <paramref name="next"/> that are wider than a phone's by <paramref name="lack"/> in
    /// all, the widest first, so the ones that give way end the same width, never below a phone's cap. That width is
    /// rounded down to whole dp, so the next pill never falls a fraction short. False when no pill is wider.
    /// </summary>
    private static bool GiveWay(List<Control> pills, int next, double lack, double height)
    {
        var wide = new List<double>();
        for (var i = 0; i < next; i++)
        {
            if (pills[i].DesiredSize.Width > PhoneCap)
                wide.Add(pills[i].DesiredSize.Width);
        }

        if (wide.Count == 0)
            return false;

        // The widest come down together to the first width that leaves the narrower ones as they are.
        wide.Sort((a, b) => b.CompareTo(a));
        var width = PhoneCap;
        var total = 0d;
        for (var j = 0; j < wide.Count; j++)
        {
            total += wide[j];
            var even = (total - lack) / (j + 1);
            if (even >= (j + 1 < wide.Count ? wide[j + 1] : PhoneCap))
            {
                width = Math.Floor(even);
                break;
            }
        }

        for (var i = 0; i < next; i++)
        {
            if (pills[i].DesiredSize.Width > width)
                pills[i].Measure(new Size(width, height));
        }

        return true;
    }
}
