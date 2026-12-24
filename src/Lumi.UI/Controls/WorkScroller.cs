using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;

namespace Lumi.Views.Controls;

/// <summary>
/// Keeps long work within a bounded area that scrolls by itself. Left unbounded, as an app for touch leaves it so a
/// thumb is never caught in a page within the page, it is as tall as its content and scrolls with the page.
/// </summary>
public sealed class WorkScroller : ScrollViewer
{
    static WorkScroller() => MaxHeightProperty.Changed.AddClassHandler<WorkScroller>(static (scroller, _) =>
        scroller.VerticalScrollBarVisibility = double.IsInfinity(scroller.MaxHeight) ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);

    public WorkScroller()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
    }

    protected override Type StyleKeyOverride => typeof(ScrollViewer);
}