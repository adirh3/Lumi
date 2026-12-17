#if DEBUG
using System.Collections.Concurrent;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.MemoryDiagnostics;
using Lumi.ViewModels;
using Lumi.Views.Controls;

namespace Lumi.UiPerf;

/// <summary>
/// Observes the same composition as the transcript. Layout, a Render-priority
/// callback and a rendered batch can all happen without the window actually drawing.
/// Only immutable samples cross to the render thread, never the controls.
/// </summary>
internal sealed class TranscriptFrameProbe : Control, IDisposable
{
    internal readonly record struct Draw(int Request, double Time, double Blank, bool OnTarget)
    {
        internal bool Covered => OnTarget && Blank <= TranscriptViewportProbe.ShownBlankFraction;
    }

    private readonly ScrollViewer _viewer;
    private readonly TranscriptViewport _panel;
    private readonly TranscriptViewportProbe _coverage;
    private readonly AdornerLayer _layer;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly List<double> _sent = [];
    private readonly List<double> _input = [];
    private readonly ConcurrentQueue<Draw> _draws = new();
    private TaskCompletionSource? _landing;
    private int _edge;

    internal TranscriptFrameProbe(ScrollViewer viewer)
    {
        _viewer = viewer;
        _panel = viewer.Content as TranscriptViewport ?? throw new InvalidOperationException("Missing transcript.");
        _coverage = new(viewer);
        _layer = AdornerLayer.GetAdornerLayer(viewer) ?? throw new InvalidOperationException("No window adorner layer.");
        IsHitTestVisible = false;
        Width = Height = 1;
        _layer.Children.Add(this);
        _panel.LayoutUpdated += OnLayout;
    }

    internal double Now => _clock.Elapsed.TotalMilliseconds;

    // An unpaced jump posts a marker at input priority. For a paced drag we
    // already know exactly when the input was due on the independent clock.
    internal void Move(double target, double? due = null)
    {
        var now = Now;
        _sent.Add(due ?? now);
        _landing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _edge = target == 0 ? -1 : target == _viewer.Extent.Height - _viewer.Viewport.Height ? 1 : 0;
        TranscriptViewportProbe.MoveTo(_viewer, target);
        InvalidateVisual();
        if (due is { } sent)
            _input.Add(now - sent);
        else
            Dispatcher.UIThread.Post(() => _input.Add(Now - now), DispatcherPriority.Input);
    }

    private void OnLayout(object? sender, EventArgs e) => InvalidateVisual();

    public override void Render(DrawingContext context)
    {
        if (_landing is null || _panel.Surface is not { } surface) return;
        var edge = _edge switch
        {
            -1 => _panel.Offset.Y == 0 && surface.Document.At(0).Slot is { } first
                && _panel.Find(surface[first]) is { ShowsContent: true, Bounds.Top: >= 0 },
            1 => Math.Abs(_panel.Offset.Y + _panel.Viewport.Height - _panel.Extent.Height) < 1
                && surface.Document.At(surface.Document.Count - 1).Slot is { } last
                && _panel.Find(surface[last]) is { ShowsContent: true } tail && tail.Bounds.Bottom <= _panel.Viewport.Height,
            _ => true,
        };
        var current = edge && !_panel.HasPendingOffset && _panel.IsArrangeValid
            && _panel.LayoutOffset == _viewer.Offset.Y;
        context.Custom(new Stamp(_clock, _draws, new(_sent.Count, 0, _coverage.BlankFraction(), current), _landing));
    }

    private sealed class Stamp(Stopwatch clock, ConcurrentQueue<Draw> draws, Draw sample, TaskCompletionSource landing)
        : ICustomDrawOperation
    {
        private bool _recorded;
        public Rect Bounds => new(0, 0, 1, 1);
        public bool HitTest(Point p) => false;
        public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);
        public void Render(ImmediateDrawingContext context)
        {
            if (_recorded) return;
            _recorded = true;
            draws.Enqueue(sample with { Time = clock.Elapsed.TotalMilliseconds });
            if (sample.Covered) landing.TrySetResult();
        }
        public void Dispose() { }
    }

    // Drive the next jump from the actual covered draw, not a polling timer or a
    // second, unrelated composition batch whose wait would count against cadence.
    internal Task WaitForLandingAsync() => (_landing ?? throw new InvalidOperationException("No jump requested."))
        .Task.WaitAsync(TimeSpan.FromSeconds(5));

    internal void RequireMotion()
    {
        var halfway = _sent.Count / 2;
        if (!_draws.Any(d => d.Covered && d.Request <= halfway)
            || !_draws.Any(d => d.Covered && d.Request > halfway && d.Request < _sent.Count))
            throw new InvalidOperationException("No intermediate covered draw in one or both halves of the gesture.");
    }

    internal async Task<TranscriptFrameRun> FinishAsync()
    {
        await WaitForLandingAsync();
        await _coverage.WaitForContentAsync(requireEnd: _edge > 0);
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
        return Analyze(_sent, _input, _draws.ToArray());
    }

    internal static TranscriptFrameRun Analyze(IReadOnlyList<double> sent, IReadOnlyList<double> input, Draw[] draws)
    {
        if (sent.Count == 0 || input.Count != sent.Count || draws.Length == 0
            || draws[^1].Request != sent.Count || !draws[^1].Covered)
            throw new InvalidOperationException($"Incomplete input or draw evidence ({input.Count}/{sent.Count} inputs, " +
                $"{draws.Length} draws; last: {draws.LastOrDefault()}).");

        var previous = sent[0];
        var lastCovered = previous;
        var blankMs = 0d;
        var offTargetMs = 0d;
        var previousBlank = 0d;
        var offTarget = false;
        var gaps = new List<double>();
        var coveredGaps = new List<double>();
        var fill = new List<double>();
        var latency = new List<double>();
        var seen = 0;
        var covered = 0;
        foreach (var draw in draws)
        {
            var gap = draw.Time - previous;
            gaps.Add(gap);
            // A previous band still on screen is late, not necessarily empty. Count
            // actual holes separately, and only credit a request once it reached layout.
            blankMs += gap * previousBlank;
            if (offTarget) offTargetMs += gap;
            previous = draw.Time;
            previousBlank = draw.Blank;
            offTarget = !draw.OnTarget;
            if (draw.Covered && draw.Request != covered)
            {
                coveredGaps.Add(draw.Time - lastCovered);
                fill.Add(draw.Time - sent[draw.Request - 1]);
                lastCovered = draw.Time;
                covered = draw.Request;
            }
            if (offTarget || draw.Request == seen) continue;
            seen = draw.Request;
            latency.Add(draw.Time - sent[seen - 1]);
        }

        return new(sent.Count, latency.Count, coveredGaps.Count, draws.Count(d => d.Covered),
            draws.Count(d => !d.OnTarget), draws.Length,
            LatencyStats.FromLatencies(input), LatencyStats.FromLatencies(latency), LatencyStats.FromLatencies(gaps),
            LatencyStats.FromLatencies(coveredGaps), LatencyStats.FromLatencies(fill), blankMs, offTargetMs, fill[^1]);
    }

    public void Dispose()
    {
        _panel.LayoutUpdated -= OnLayout;
        _layer.Children.Remove(this);
    }
}
#endif
