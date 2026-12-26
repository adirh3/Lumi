using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;

namespace Lumi.Views.Controls;

/// <summary>
/// The answers to a request: from the start those that allow it, wrapping as they need, and at the end the last child, which
/// refuses it. It keeps the end of the first row to itself or, with <see cref="WrapsFullWidth"/>, leaves the others the whole
/// width and stands at the end of their last row, or of one below it when that is full.
/// </summary>
public sealed class AnswersPanel : Panel
{
    public static readonly StyledProperty<double> SpacingProperty =
        AvaloniaProperty.Register<AnswersPanel, double>(nameof(Spacing), 8);

    public static readonly StyledProperty<bool> WrapsFullWidthProperty =
        AvaloniaProperty.Register<AnswersPanel, bool>(nameof(WrapsFullWidth));

    // Widths that add up to exactly the room there is still fit it.
    private const double Tolerance = 0.01;

    static AnswersPanel() => AffectsMeasure<AnswersPanel>(SpacingProperty, WrapsFullWidthProperty);

    /// <summary>What keeps the others off the last one on its row.</summary>
    public double Spacing { get => GetValue(SpacingProperty); set => SetValue(SpacingProperty, value); }

    public bool WrapsFullWidth { get => GetValue(WrapsFullWidthProperty); set => SetValue(WrapsFullWidthProperty, value); }

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children)
            child.Measure(availableSize.WithHeight(double.PositiveInfinity));

        var size = new Size();
        foreach (var place in Place(availableSize.Width))
            size = new Size(Math.Max(size.Width, place.Right), Math.Max(size.Height, place.Bottom));
        return size;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var places = Place(finalSize.Width);
        for (var index = 0; index < places.Count; index++)
            Children[index].Arrange(places[index]);
        return finalSize;
    }

    private IReadOnlyList<Rect> Place(double width)
    {
        if (Children.Count == 0)
            return [];

        var last = Children[^1].DesiredSize;
        var beside = Spacing + last.Width;
        var room = (WrapsFullWidth ? width : width - beside) + Tolerance;
        var places = new List<Rect>(Children.Count);
        double x = 0, y = 0, row = 0;
        for (var index = 0; index < Children.Count - 1; index++)
        {
            var size = Children[index].DesiredSize;
            if (x > 0 && x + size.Width > room)
            {
                (x, y) = (0, y + row);
                row = 0;
            }
            places.Add(new Rect(new Point(x, y), size));
            x += size.Width;
            row = Math.Max(row, size.Height);
        }

        var top = !WrapsFullWidth ? 0 : x + beside > width + Tolerance ? y + row : y;
        var end = double.IsFinite(width) ? Math.Max(0, width - last.Width) : x + Spacing;
        places.Add(new Rect(new Point(end, top), last));
        return places;
    }
}
