using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

#if LUMI_MOBILE
namespace Lumi.Mobile.Layout;
#else
namespace Lumi.Views;

/// <summary>
/// Marks a chat-list row that holds a sub-chat, so the sidebar's styles can indent its row under its
/// parent and draw its branch in the indent.
/// </summary>
public sealed class ChatListRow
{
    public static readonly AttachedProperty<bool> IsSubChatProperty =
        AvaloniaProperty.RegisterAttached<ChatListRow, Control, bool>("IsSubChat");

    private ChatListRow()
    {
    }

    public static bool GetIsSubChat(Control control) => control.GetValue(IsSubChatProperty);

    public static void SetIsSubChat(Control control, bool value) => control.SetValue(IsSubChatProperty, value);
}
#endif

/// <summary>Use the end of the title's last line for its labels. A row never needs a third line.</summary>
public sealed class ChatRowContent : Panel
{
    private const double Gap = 5;
    private const double LineGap = 4;
    private bool _below;

    protected override Size MeasureOverride(Size availableSize)
    {
        var title = (ChatRowTitle)Children[0];
        var labels = Children[1];
        title.Measure(availableSize);
        var text = title.DesiredSize;
        var lines = title.TextLayout.TextLines;
        var lastWidth = lines.Count == 0 ? 0 : lines[^1].Width;

        // Leave the first line intact. On a crowded second line, keep at least a
        // third for the title and let the project and tag share the rest.
        var room = Math.Max(0, availableSize.Width - Gap);
        labels.Measure(lines.Count > 1
            ? availableSize.WithWidth(Math.Max(room - lastWidth, room * 2 / 3))
            : availableSize);
        var meta = labels.DesiredSize;
        _below = meta.Width > 0 && lines.Count <= 1 && lastWidth + meta.Width > room;
        if (meta.Width == 0)
            return text;
        return _below
            ? new Size(Math.Max(text.Width, meta.Width), text.Height + LineGap + meta.Height)
            : new Size(Math.Max(text.Width, lastWidth + Gap + meta.Width), Math.Max(text.Height, meta.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var title = (ChatRowTitle)Children[0];
        var labels = Children[1];
        var meta = labels.DesiredSize;
        title.ReserveEnd(_below || meta.Width == 0 ? 0 : Gap + meta.Width);
        title.Arrange(new Rect(0, 0, finalSize.Width, _below ? title.DesiredSize.Height : finalSize.Height));
        labels.Arrange(new Rect(_below ? 0 : finalSize.Width - meta.Width, finalSize.Height - meta.Height, meta.Width, meta.Height));
        return finalSize;
    }
}

public sealed class ChatRowTitle : TextBlock
{
    private double _reserved;
    protected override Type StyleKeyOverride => typeof(TextBlock);

    internal void ReserveEnd(double width)
    {
        if (_reserved == width)
            return;
        _reserved = width;
        InvalidateVisual();
    }

    // A collapsed line owns its shaped runs separately from the full text layout.
    internal TextLine? CreateTrimmedLastLine()
    {
        var width = Math.Max(0, Bounds.Width - _reserved);
        if (_reserved == 0 || TextLayout.TextLines is not [_, var last] || last.Width <= width
            || last.TextRuns is not [{ Properties: { } properties }, ..])
            return null;

        return last.Collapse(new TextTrailingCharacterEllipsis("…", width, properties, FlowDirection));
    }

    protected override void RenderTextLayout(DrawingContext context, Point origin)
    {
        using var end = CreateTrimmedLastLine();
        if (end is null)
        {
            base.RenderTextLayout(context, origin);
            return;
        }

        var first = TextLayout.TextLines[0];
        first.Draw(context, origin);
        end.Draw(context, new Point(origin.X, origin.Y + first.Height));
    }
}
