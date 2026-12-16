#if DEBUG || MEMORY_CHECK
using Avalonia;
using Avalonia.Controls;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.ViewModels;
using Lumi.Views.Controls;

namespace Lumi.MemoryDiagnostics;

/// <summary>Union of visible content bands, in order. Missing rows count as blank even if they have no container.</summary>
internal struct TranscriptCoverage(double top, double bottom, double spacing)
{
    private double _end;
    private double _covered;

    public void Include(double start, double end)
    {
        if (end <= top || start >= bottom || end <= start)
            return;
        // The normal gap between adjacent turns isn't missing content. Don't forgive a larger hole.
        if (_covered == 0)
            _end = top;
        var gap = start - _end;
        if (gap > 0 && gap <= spacing + 0.5)
            start = _end;
        end = Math.Min(end, bottom);
        _covered += Math.Max(0, end - Math.Max(start, _end));
        _end = Math.Max(_end, end);
    }

    public readonly double BlankFraction => bottom > top && _covered > 0
        ? Math.Clamp(1 - (_covered + (bottom - _end <= spacing + 0.5 ? bottom - _end : 0)) / (bottom - top), 0, 1)
        : 1;
}

/// <summary>Geometry/readiness contract shared by the history and responsiveness harnesses. Not a pixel or scanout probe.</summary>
internal sealed class TranscriptViewportProbe
{
    internal const double ShownBlankFraction = 0.02;
    private readonly ScrollViewer _viewer;
    private readonly TranscriptViewport _transcript;

    public TranscriptViewportProbe(ScrollViewer viewer)
    {
        _viewer = viewer;
        _transcript = viewer.Content as TranscriptViewport
            ?? throw new InvalidOperationException("Missing logical transcript viewport.");
    }

    public static bool IsLoaded(ScrollViewer? viewer, ChatViewModel model)
        => viewer?.FindAncestorOfType<Views.ChatView>() is { IsChatSurfaceLoading: false } view
            && ReferenceEquals(view.DataContext, model);

    public static double MoveTo(ScrollViewer viewer, double target)
    {
        var before = viewer.Offset.Y;
        viewer.Offset = viewer.Offset.WithY(target);
        if (Math.Abs(viewer.Offset.Y - target) > 0.5)
            throw new InvalidOperationException($"Transcript ignored a requested offset of {target:0.0} (actual {viewer.Offset.Y:0.0}).");
        return Math.Abs(viewer.Offset.Y - before);
    }

    public double BlankFraction() => Measure(out _);
    public bool HasPendingOffset => _transcript.HasPendingOffset;

    public double Measure(out long? storedExchange)
    {
        storedExchange = null;
        if (!_transcript.IsEffectivelyVisible || _transcript.Opacity <= 0 || _viewer.Viewport.Height <= 0
            || _transcript.Surface is not { } surface || _transcript.TranslatePoint(default, _viewer) is not { } origin)
            return 1;
        var top = _transcript.ContentTop;
        var bottom = Math.Min(_viewer.Viewport.Height - _transcript.ContentBottom,
            origin.Y + top + surface.Document.Extent - _transcript.LayoutOffset);
        var coverage = new TranscriptCoverage(top, bottom, TranscriptLayoutMetrics.TurnSpacing);
        foreach (var row in _transcript.Children)
        {
            if (origin.Y + row.Bounds.Top >= bottom) break;
            if (row is TranscriptTurnControl { ShowsContent: true, IsEffectivelyVisible: true, Turn: { } turn, Children.Count: > 0 }
                && row.Bounds.Width > 0 && row.TranslatePoint(default, _viewer) is { } point)
            {
                var end = point.Y + row.Bounds.Height;
                coverage.Include(point.Y, end);
                if (end > top && point.Y < bottom && row.Bounds.Height > 0
                    && turn.HistorySegment is TranscriptHistorySegment { IsHydrated: true } segment)
                    storedExchange ??= segment.StartSeq;
            }
        }
        return coverage.BlankFraction;
    }

    public async Task WaitForContentAsync(bool requireEnd = false)
    {
        // A dispatcher drain is not a draw. Confirm a batch rendered with the requested viewport covered.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var blank = 1d;
        try
        {
            while (true)
            {
                var rendered = await Dispatcher.UIThread.InvokeAsync<Task?>(() =>
                {
                    blank = BlankFraction();
                    if (blank > ShownBlankFraction || _transcript.HasPendingOffset
                        || _transcript.Opacity < 1 || !_transcript.IsArrangeValid || !_viewer.IsArrangeValid
                        || _viewer.Presenter is not { IsArrangeValid: true }
                        || requireEnd && _viewer.Extent.Height - _viewer.Viewport.Height - _viewer.Offset.Y > 1)
                        return null;
                    var visual = ElementComposition.GetElementVisual(_transcript)
                        ?? throw new InvalidOperationException("Transcript detached before it was ready.");
                    return visual.Compositor.RequestCompositionBatchCommitAsync().Rendered;
                }, DispatcherPriority.Loaded, timeout.Token);
                if (rendered is not null)
                {
                    await rendered.WaitAsync(timeout.Token);
                    return;
                }
                await Task.Delay(8, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            var state = await Dispatcher.UIThread.InvokeAsync(DescribeBand);
            throw new TimeoutException($"Transcript did not render in 5 s (blank {blank:P1}, require end: {requireEnd}). {state}");
        }
    }

    private string DescribeBand()
    {
        var rows = _transcript.Realized.Take(16).Select(control =>
        {
            var row = _transcript.Surface?.Locate(control.Turn!);
            return $"{row?.Index}@{control.Bounds.Y:0.#}:{control.Bounds.Height:0.#}" +
                $"(ready={control.ShowsContent},desired={control.DesiredSize.Height:0.#},index={row?.Height:0.#})";
        });
        return $"Requested={_viewer.Offset.Y:0.#}, laid out={_transcript.LayoutOffset:0.#}, " +
            $"area={_transcript.ContentTop:0.#}..{_viewer.Viewport.Height - _transcript.ContentBottom:0.#}, " +
            $"pending={_transcript.HasPendingWork}, rows={string.Join(' ', rows)}";
    }
}
#endif
