using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.ViewModels;
using StrataTheme.Controls;
using Row = Lumi.ViewModels.TranscriptDocument.Row;
using Slot = Lumi.ViewModels.TranscriptDocument.Slot;

namespace Lumi.Views.Controls;

/// <summary>
/// A finite, native ScrollViewer child. One logical unit is one DIP. The panel owns only this
/// layout root's intersecting turns, a short runway, and any turns held by a selection.
/// </summary>
public sealed class TranscriptViewport : Panel, IStrataTranscriptViewport
{
    private const double VerticalPadding = 12;
    private const double SliceMilliseconds = 4;
    private const double SeekSliceMilliseconds = 16;
    private readonly Dictionary<TranscriptTurn, TranscriptTurnControl> _controls = [];
    private readonly List<Row> _rows = [];
    private readonly HashSet<TranscriptTurn> _keep = [];
    private readonly List<TranscriptTurn> _missing = [];
    private HashSet<TranscriptHistorySegment> _entered = [];
    private HashSet<TranscriptHistorySegment> _needed = [];
    private ChatViewModel? _vm;
    private StrataChatShell? _shell;
    private TranscriptSurface? _surface;
    private TranscriptDocument.Anchor? _anchor;
    private TranscriptTurn? _requested;
    private long _requestGeneration;
    private Slot? _landing;
    private double? _landingOffset;
    private DispatcherOperation? _continuation;
    private Task? _seekCommit;
    private bool _moved;
    private int _direction;
    private long _upwardInputGeneration = -1;
    private Thickness _chrome;
    private double _laidOutTop;
    private Vector _offset;
    private double _layoutOffset;
    private bool _publishing;

    internal double ContentTop => _chrome.Top + VerticalPadding;
    internal double ContentBottom => _chrome.Bottom + VerticalPadding;
    internal TranscriptSurface? Surface => _surface;
    internal bool HasPendingWork => _moved || _continuation is not null || HasPendingVisibleWork && !IsMeasureValid;
    internal bool HasPendingOffset => _moved;
    internal bool ReadingUp => _shell?.ScrollGeneration == _upwardInputGeneration;
    internal double LayoutOffset => _layoutOffset;
    internal bool PreparingFirstScreen { get; set; }
    internal bool HasPendingVisibleWork { get; private set; }
    internal TranscriptTurnControl? Find(TranscriptTurn turn) => _controls.GetValueOrDefault(turn);
    internal IEnumerable<TranscriptTurnControl> Realized => Children.Cast<TranscriptTurnControl>();
    public Thickness ChromeInsets
    {
        get => _chrome;
        set
        {
            if (_chrome == value) return;
            RememberAnchor();
            _chrome = value;
            InvalidateMeasure();
        }
    }

    public bool IsLogicalScrollEnabled => true;
    public bool CanHorizontallyScroll { get; set; }
    public bool CanVerticallyScroll { get; set; }
    public Size ScrollSize => new(50, 50);
    public Size PageScrollSize => new(Viewport.Width, Math.Max(0, Viewport.Height - _chrome.Top - _chrome.Bottom));
    public Size Viewport { get; private set; }
    public Size Extent { get; private set; }
    public Vector Offset
    {
        get => _offset;
        set
        {
            // The presenter publishes Viewport, Extent, Offset in sequence. Ignore its intermediate
            // coerced offset while returning our measured geometry to it.
            if (_publishing || !double.IsFinite(value.Y)) return;
            var y = Math.Clamp(value.Y, 0, Math.Max(0, Extent.Height - Viewport.Height));
            if (_offset.Y == y) return;
            if (_shell is { } shell)
            {
                // Only native input advances the generation here, not a jump or a restored bookmark.
                var before = shell.ScrollGeneration;
                shell.OnViewportInput(reachedEnd: y == Extent.Height - Viewport.Height);
                _upwardInputGeneration = y < _offset.Y && shell.ScrollGeneration != before ? shell.ScrollGeneration : -1;
            }
            _direction = y > _offset.Y ? 1 : -1;
            _offset = new Vector(0, y);
            _moved = true;
            _anchor = null;
            _requested = null;
            // Render runs ahead of Input. Take the newest seek behind pending input,
            // without delaying movement inside a band we can already show.
            if (NeedsSeek())
                QueueLayout(DispatcherPriority.Input);
            else
                InvalidateMeasure();
        }
    }

    private bool NeedsSeek()
    {
        var delta = _offset.Y - _layoutOffset;
        var page = PageScrollSize.Height;
        if (_surface is null || page <= 0 || Math.Abs(delta) < page) return false;
        // Full-page moves may overlap only behind chrome. Still move immediately
        // when the middle of the new page is ready (runway or one tall answer).
        var middle = _offset.Y - _laidOutTop + _chrome.Top + page / 2;
        return _surface.Document.AtOffset(middle) is not { Slot: { } slot } || !Shown(slot);
    }

    void IStrataTranscriptViewport.RequestFollow() => InvalidateMeasure();

    public event EventHandler? ScrollInvalidated;
    public void RaiseScrollInvalidated(EventArgs e) => ScrollInvalidated?.Invoke(this, e);
    public Control? GetControlInDirection(NavigationDirection direction, Control? from) => null;

    public bool BringIntoView(Control target, Rect targetRect)
    {
        if (NeedsSeek() || target.TranslatePoint(targetRect.Position, this) is not { } point || _shell is null) return false;
        var dy = point.Y < 0 ? Math.Min(0, point.Y + targetRect.Height - Viewport.Height) :
            Math.Max(0, Math.Min(point.Y, point.Y + targetRect.Height - Viewport.Height));
        if (point.Y < 0 && targetRect.Height <= Viewport.Height) dy = point.Y;
        if (Math.Abs(dy) < 0.01) return false;
        var previous = Offset;
        _shell.PreserveViewport();
        _shell.ScrollToVerticalOffset(Offset.Y + dy);
        return Offset != previous;
    }

    internal bool RequestTurn(TranscriptTurn turn)
    {
        if (_shell is null) return false;
        _shell.PreserveViewport();
        return RequestTurn(turn, _shell.ScrollGeneration);
    }

    internal bool RequestTurn(TranscriptTurn turn, long generation, double? withinTurn = null)
    {
        if (_shell is null || _surface?.Locate(turn) is not { Height: > 0 } row
            || !_shell.TryScrollToVerticalOffset(row.Top + ContentTop - _shell.ReadingLineInset + (withinTurn ?? 0), generation)) return false;
        _requestGeneration = generation;
        _landing = row.Slot;
        _landingOffset = withinTurn;
        _requested = turn;
        _anchor = null;
        InvalidateMeasure();
        return true;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _shell = this.FindAncestorOfType<StrataChatShell>();
        Bind(DataContext as ChatViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Bind(null);
        _shell = null;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (this.IsAttachedToVisualTree()) Bind(DataContext as ChatViewModel);
    }

    private void Bind(ChatViewModel? vm)
    {
        if (ReferenceEquals(vm, _vm)) return;
        if (_vm is not null) _vm.PropertyChanged -= OnSourceChanged;
        _vm = vm;
        if (_vm is not null) _vm.PropertyChanged += OnSourceChanged;
        ReplaceSurface(opening: true);
    }

    private void OnSourceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ChatViewModel.TranscriptTurns)) return;
        if (_vm is { IsLoadingChat: false } vm && _surface?.TryReplaceTail(vm.TranscriptTurns) == true)
        {
            // A change of transcript settings can also release active exchanges.
            // Renew demand at the next measure, without dropping the old band.
            ReleaseHistoryDemand();
            return;
        }
        ReplaceSurface(opening: _vm?.IsLoadingChat == true);
    }

    private void ReplaceSurface(bool opening)
    {
        ClearBand();
        _surface?.Dispose();
        _surface = _vm is null ? null : new TranscriptSurface(_vm, Changing, MoveTurn);
        _landing = null;
        _anchor = null;
        _requested = null;
        // Publish the new extent and take history demand in the selection pass.
        // Give input a turn before inflating the first (often cold) template.
        if (opening && _surface is { Document.Count: > 0 } && _vm?.CurrentChat is not null)
            QueueLayout(DispatcherPriority.Background);
        _shell?.InvalidateTranscriptMarks();
        InvalidateMeasure();
    }

    private void ClearBand()
    {
        _continuation?.Abort();
        _continuation = null;
        _seekCommit = null;
        _moved = false;
        _direction = 0;
        _upwardInputGeneration = -1;
        HasPendingVisibleWork = false;
        Children.Clear();
        _controls.Clear();
        _keep.Clear();
        _missing.Clear();
        _rows.Clear();
        ReleaseHistoryDemand();
    }

    private void ReleaseHistoryDemand()
    {
        foreach (var segment in _entered) _surface!.History.Leave(segment);
        _entered.Clear();
        _needed.Clear();
    }

    private void Changing()
    {
        RememberAnchor();
        _shell?.InvalidateTranscriptMarks();
        // A history completion or a simultaneous tail splice must not promote a
        // queued seek to Render priority and put it ahead of the next input.
        if (!_moved || _continuation is null) InvalidateMeasure();
    }

    private void RememberAnchor()
    {
        if (_anchor is not null || _surface is null || Viewport.Height <= 0 || _shell?.IsFollowingTail == true) return;
        var document = _surface.Document;
        // A jump anchors its measured destination, not a sliver of the preceding turn
        // under the header. No asynchronous retries when neighboring exchanges arrive.
        if (_landing is not null && _shell?.ScrollGeneration == _requestGeneration
            && document.Locate(_landing) is { IsMeasured: true } row && Shown(_landing)
            && Intersects(row, _offset.Y, Viewport.Height))
        {
            _anchor = new(_offset.Y, row, null, 0, 0);
            return;
        }
        // At Home the document origin is the anchor. A later exchange can
        // finish first; compensating against it would hide the first message.
        if (_offset.Y == 0) return;
        document.GetVisible(_offset.Y - _laidOutTop, Viewport.Height, _rows);
        _anchor = document.Capture(_offset.Y, _rows, Shown);
    }

    private bool Shown(Slot slot) => Find(_surface![slot]) is { ShowsContent: true, Bounds.Height: > 0 };

    protected override Size MeasureOverride(Size availableSize)
    {
        var size = new Size(double.IsFinite(availableSize.Width) ? availableSize.Width : 0,
            double.IsFinite(availableSize.Height) ? availableSize.Height : 0);
        if (_surface is null || size.Width <= 0 || size.Height <= 0)
        {
            RememberAnchor();
            ClearBand();
            Publish(size, 0, 0);
            return size;
        }

        RememberAnchor();
        var document = _surface.Document;
        document.SetColumnWidth(size.Width);
        var following = _shell?.IsFollowingTail == true;
        var requestCurrent = _shell?.ScrollGeneration == _requestGeneration;
        var requested = requestCurrent ? _requested : null;
        // The estimated end can clamp a bookmark short until the rest of the visible band is measured.
        var destination = requestCurrent && (requested is not null || _landingOffset.HasValue) ? _landing : null;
        var offset = Position();
        // Hydrate ahead of realization. A row between these two edges can supply the
        // incoming template without a detach or a separate pool of hidden controls.
        var buffer = size.Height * 0.65;
        var before = size.Height * (_direction > 0 ? 0.04 : 0.40);
        var after = size.Height * (_direction < 0 ? 0.04 : 0.40);
        // Every moving layout gets a slice, even when native input starves background jobs.
        // For more work at the same offset, yield to input before taking the next slice.
        var seeking = _moved && NeedsSeek();
        // A cold history page can yield between groups even when its read
        // completed after the seek. Keep ordinary glides and live seeks immediate.
        var fillingHistory = !following && (seeking || !_moved && HasPendingVisibleWork);
        if (_moved && _continuation is not null)
        {
            // A resize, reversal or explicit landing got here before queued work.
            _continuation.Abort();
            _continuation = null;
        }
        var canBuild = _continuation is null;
        var start = Stopwatch.GetTimestamp();
        var built = 0;
        // A seek replaces the entire screen. Spend at most a frame starting
        // visible rows, then let pending input supersede any remaining work.
        var budget = seeking ? SeekSliceMilliseconds : SliceMilliseconds;
        var constraint = new Size(size.Width, double.PositiveInfinity);
        document.GetVisible(offset - ContentTop - buffer, size.Height + 2 * buffer, _rows);
        if (seeking && requested is null && !following && size == Viewport && WaitForStoredBand(offset))
            return size;
        _moved = false;
        _keep.Clear();
        foreach (var row in _rows)
            if (row.Slot is { } slot && Intersects(row, offset - before, size.Height + before + after))
                _keep.Add(_surface[slot]);
        if (requested is not null) _keep.Add(requested);
        if (requested is not null && _surface.Locate(requested) is { Height: > 0 } target)
            MeasureTurn(target, visible: true);
        _requested = null;

        // Visible first. The tail is measured bottom-up, so the newest answer isn't queued
        // behind overscan. Never wait for the scroll gesture to end to continue this work.
        var passes = seeking ? 1 : 2;
        for (var pass = 0; pass < passes; pass++)
        {
            for (var i = 0; i < _rows.Count; i++)
            {
                var row = _rows[following ? _rows.Count - i - 1 : i];
                if (row.Slot is null) continue;
                // In a cold band every preceding estimate may have changed. Don't
                // build a table pushed out of view, or miss text that just came in.
                if (seeking && built > 0)
                {
                    if (document.Locate(row.Slot) is not { } current) continue;
                    row = current;
                    offset = Position();
                }
                var visible = InReadingArea(row, offset, size.Height);
                if (!seeking && visible != (pass == 0)) continue;
                MeasureTurn(row, visible);
            }
        }

        offset = Position();
        _anchor = null;
        _laidOutTop = ContentTop;
        ReconcileBand(offset, size.Height, buffer, before, after);
        Publish(size, document.Extent + ContentTop + ContentBottom, offset);
        if (seeking) _seekCommit = ElementComposition.GetElementVisual(this)?.Compositor.RequestCommitAsync();
        if (following) _shell!.OnViewportFollowed();
        return size;

        double Position()
        {
            var limit = Math.Max(0, document.Extent + ContentTop + ContentBottom - size.Height);
            if (following) return limit;
            if (destination is not null && document.Locate(destination) is { } landing)
                return Math.Clamp(landing.Top + ContentTop - _shell!.ReadingLineInset + (_landingOffset ?? 0), 0, limit);
            var y = _anchor is { } anchor ? document.RestoreOffset(anchor) + ContentTop - _laidOutTop : _offset.Y;
            return Math.Clamp(y, 0, limit);
        }

        void MeasureTurn(Row row, bool visible)
        {
            var turn = _surface[row.Slot!];
            var traceStart = TranscriptHistoryDiagnostics.TraceToConsole ? Stopwatch.GetTimestamp() : 0;
            var mayYield = turn != requested && (PreparingFirstScreen || !Intersects(row, offset, size.Height)
                || fillingHistory && row.Range.IsStored);
            if (!_controls.TryGetValue(turn, out var control))
            {
                if (!visible && (seeking || !_keep.Contains(turn))) return;
                if (turn != requested && !CanStartWork()) return;
                _keep.Add(turn);
                control = Mount(turn, row.Index, prepare: mayYield);
                _controls.Add(turn, control);
                built++;
            }
            else if (control.IsPreparing)
            {
                if (mayYield && !CanStartWork()) return;
                built++;
            }
            // Avalonia can remeasure an invalid child before it invalidates its parent. The child
            // is then valid, but its new desired size has not reached the document yet.
            var traceMeasure = traceStart != 0 ? Stopwatch.GetTimestamp() : 0;
            if (control.IsPreparing)
            {
                do { control.PrepareNext(constraint); }
                while (control.IsPreparing && (!mayYield || Stopwatch.GetElapsedTime(start).TotalMilliseconds < budget));
            }
            else control.Measure(constraint);
            var height = control.DesiredSize.Height;
            if (traceStart != 0 && Stopwatch.GetElapsedTime(traceStart).TotalMilliseconds >= SliceMilliseconds)
                Console.WriteLine($"[viewport] row={row.Index} seq={row.Range.StartSeq} " +
                    $"attach={Stopwatch.GetElapsedTime(traceStart, traceMeasure).TotalMilliseconds:0.00} " +
                    $"measure={Stopwatch.GetElapsedTime(traceMeasure).TotalMilliseconds:0.00} height={height:0} " +
                    $"preparing={control.IsPreparing} items={string.Join(',', turn.Items.Select(i => i.GetType().Name))}");
            if (control.IsPreparing) return;
            if (!row.IsMeasured || Math.Abs(row.Height - height) > 0.001)
                document.Measure(row.Slot!, document.WidthVersion, height);
            if (height == 0) _surface.WatchHidden(turn);
        }

        bool CanStartWork() => canBuild && (built == 0 || Stopwatch.GetElapsedTime(start).TotalMilliseconds < budget);
    }

    private bool Intersects(Row row, double y, double height)
        => row.Top + ContentTop < y + height && row.Top + ContentTop + row.Height > y;

    private bool InReadingArea(Row row, double y, double height)
        => Intersects(row, y + _chrome.Top, height - _chrome.Top - _chrome.Bottom);

    // Don't replace the last drawn screen with an entirely empty one during a
    // SQLite seek. Request only the destination; the first real row, a failed
    // read or new input re-enters measurement. No second band of controls.
    private bool WaitForStoredBand(double y)
    {
        if (Children.Count == 0) return false;
        var history = _surface!.History;
        for (var i = _rows.Count - 1; i >= 0; i--)
        {
            var row = _rows[i];
            if (!InReadingArea(row, y, Viewport.Height)) continue;
            if (row.Slot is not null || history.FindSegment(row.Range.StartSeq) is not { } segment
                || _entered.Contains(segment) && !history.IsPending(segment))
            {
                _needed.Clear();
                return false;
            }
            _needed.Add(segment);
        }
        if (_needed.Count == 0) return false;
        foreach (TranscriptTurnControl control in Children)
            if (control.Turn?.HistorySegment is TranscriptHistorySegment held) _needed.Add(held);
        UpdateHistoryDemand(history);
        HasPendingVisibleWork = true;
        return true;
    }

    private void MoveTurn(TranscriptTurn turn)
    {
        if (Find(turn) is not { } control || _surface?.Locate(turn) is not { } row) return;
        // Selection and hit testing follow visual order, not arranged coordinates.
        var from = Children.IndexOf(control);
        var to = 0;
        foreach (TranscriptTurnControl other in Children)
            if (_surface.Locate(other.Turn!) is { } position && position.Index < row.Index) to++;
        if (from != to) Children.Move(from, to);
    }

    private TranscriptTurnControl Mount(TranscriptTurn turn, int index, bool prepare)
    {
        var insert = Children.Count;
        var reuse = -1;
        // Take a compatible shell from the departing edge first. The opposite
        // edge is the most likely to come back into view on a small reversal.
        for (var step = 0; step < Children.Count; step++)
        {
            var i = _direction < 0 ? Children.Count - 1 - step : step;
            var candidate = (TranscriptTurnControl)Children[i];
            if (_surface!.Locate(candidate.Turn!) is not { } row) continue;
            if (i < insert && row.Index > index) insert = i;
            if (reuse >= 0 || candidate.Turn is not { } previous || _keep.Contains(previous))
                continue;
            if (candidate.TryRebind(turn, prepare))
            {
                _controls.Remove(previous);
                reuse = i;
            }
        }
        if (reuse >= 0)
        {
            var control = (TranscriptTurnControl)Children[reuse];
            if (reuse < insert) insert--;
            if (reuse != insert) Children.Move(reuse, insert);
            return control;
        }
        var created = new TranscriptTurnControl
        {
            IsPreparing = prepare && turn.Items.Count > 0, Turn = turn, DataContext = turn,
        };
        Children.Insert(insert, created);
        return created;
    }

    private void ReconcileBand(double y, double height, double buffer, double before, double after)
    {
        var surface = _surface!;
        var history = surface.History;
        surface.Document.GetVisible(y - ContentTop - buffer, height + 2 * buffer, _rows);
        _keep.Clear();
        _needed.Clear();
        HasPendingVisibleWork = false;
        var pending = false;
        foreach (var row in _rows)
        {
            if (row.Range.IsStored && history.FindSegment(row.Range.StartSeq) is { } segment)
                _needed.Add(segment);
            var inRunway = Intersects(row, y - before, height + before + after);
            if (row.Slot is { } slot)
            {
                var turn = surface[slot];
                _keep.Add(turn);
                if (_controls.TryGetValue(turn, out var mounted))
                {
                    if (!mounted.IsPreparing) continue;
                }
                else
                {
                    if (!inRunway) continue;
                    _missing.Add(turn);
                }
                pending = true;
            }
            if (InReadingArea(row, y, height)) HasPendingVisibleWork = true;
        }

        var selecting = StrataTextSelection.HasActiveSelection(this);
        for (var i = Children.Count - 1; i >= 0; i--)
        {
            var control = (TranscriptTurnControl)Children[i];
            var turn = control.Turn!;
            if (_keep.Contains(turn)) continue;
            if ((selecting || _missing.Count > 0) && surface.Locate(turn) is not null)
            {
                // A long jump can take more than one layout slice. Only keep a
                // departing shell if a specific unbuilt row can take it next.
                var match = !selecting && _missing.Count > 0 ? _missing.FindIndex(control.CanRebind) : -1;
                if (match >= 0 || selecting && StrataTextSelection.ContainsSelection(control))
                {
                    if (match >= 0) _missing.RemoveAt(match);
                    if (turn.HistorySegment is TranscriptHistorySegment held) _needed.Add(held);
                    continue;
                }
            }
            _controls.Remove(turn);
            Children.RemoveAt(i);
        }
        _missing.Clear();
        UpdateHistoryDemand(history);
        // Once the landing is filled, later expansions belong to the visible reader.
        if (!pending && !HasPendingVisibleWork) _landing = null;
        if (pending) QueueLayout(DispatcherPriority.Background);
    }

    private void UpdateHistoryDemand(TranscriptHistory history)
    {
        foreach (var segment in _entered)
            if (!_needed.Contains(segment)) history.Leave(segment);
        foreach (var segment in _needed)
            if (!_entered.Contains(segment)) history.Enter(segment);
        (_entered, _needed) = (_needed, _entered);
        _needed.Clear();
    }

    private void QueueLayout(DispatcherPriority priority)
    {
        if (_continuation is null)
            _continuation = Dispatcher.UIThread.InvokeAsync(ContinueLayout, priority);
        else if (priority > _continuation.Priority)
            _continuation.Priority = priority;
    }

    private void ContinueLayout()
    {
        // Only pace a second seek if the renderer hasn't yet taken the first page.
        // Sample the newest destination before layout, not in a task continuation
        // that could run just after that frame was composed.
        if (_moved && _seekCommit is { IsCompleted: false } && TopLevel.GetTopLevel(this) is { } top)
        {
            var ticket = _continuation;
            top.RequestAnimationFrame(_ =>
            {
                if (_continuation == ticket) ResumeLayout();
            });
            return;
        }
        ResumeLayout();
    }

    private void ResumeLayout()
    {
        _continuation = null;
        InvalidateMeasure();
    }

    private void Publish(Size viewport, double height, double offset)
    {
        _layoutOffset = offset;
        var extent = new Size(viewport.Width, height);
        if (Extent == extent && Viewport == viewport && _offset.Y == offset) return;
        Extent = extent;
        Viewport = viewport;
        _offset = new Vector(0, offset);
        _publishing = true;
        try { RaiseScrollInvalidated(EventArgs.Empty); }
        finally { _publishing = false; }
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var origin = ContentTop - _layoutOffset;
        var scale = UseLayoutRounding ? LayoutHelper.GetLayoutScale(this) : 0;
        // Snap the band's translation once. Rounding each child independently at a
        // half pixel moves odd and even rows apart, turning an 8 px gap into 7 or 9.
        if (!_moved && scale > 0 && _surface?.Document.AtOffset(_chrome.Top - origin) is { } first)
            origin = LayoutHelper.RoundLayoutValue(first.Top + origin, scale) - first.Top;

        foreach (TranscriptTurnControl control in Children)
            if (_moved && control.Bounds.Height > 0)
                control.Arrange(control.Bounds);
            else if (_surface?.Locate(control.Turn!) is { } row)
            {
                // The index separates fixed and wrapping height; recombining them can
                // leave a subpixel residue that Arrange would ceil to a whole extra pixel.
                var height = scale > 0 && row.IsMeasured ? LayoutHelper.RoundLayoutValue(row.Height, scale) : row.Height;
                control.Arrange(new Rect(0, origin + row.Top, finalSize.Width, height));
            }
        return finalSize;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new TranscriptLeafPeer(this);
}
