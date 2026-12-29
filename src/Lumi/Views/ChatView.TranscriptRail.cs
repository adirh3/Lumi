using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.VisualTree;
using Lumi.ViewModels;
using Lumi.Views.Controls;
using StrataTheme.Controls;

namespace Lumi.Views;

/// <summary>
/// The transcript rail (<see cref="StrataTranscriptRail"/>) in place of the scrollbar: hovered, it maps the
/// user's messages and receipts, and the cards that asked them for something (questions, forms, approvals),
/// as marks at their places in the transcript, previews the nearest one, and lands the one picked as
/// Ctrl+↑/↓ would, building an older exchange that is only in storage first. Marks are measured only while
/// the rail is open.
/// </summary>
public partial class ChatView
{
    private void AttachTranscriptRail()
    {
        if (_chatShell is null)
            return;

        _chatShell.TranscriptMarksRequested -= OnTranscriptMarksRequested;
        _chatShell.TranscriptMarksRequested += OnTranscriptMarksRequested;
        _chatShell.TranscriptMarkInvoked -= OnTranscriptMarkInvoked;
        _chatShell.TranscriptMarkInvoked += OnTranscriptMarkInvoked;
    }

    private void DetachTranscriptRail()
    {
        if (_chatShell is null)
            return;

        _chatShell.TranscriptMarksRequested -= OnTranscriptMarksRequested;
        _chatShell.TranscriptMarkInvoked -= OnTranscriptMarkInvoked;
    }

    private readonly List<TranscriptDocument.Row> _railRows = [];

    private void OnTranscriptMarksRequested(object? sender, StrataTranscriptMarksRequestedEventArgs e)
    {
        if (_transcript?.Surface is not { } surface) return;
        var document = surface.Document;
        var layout = _chatShell?.TranscriptRail?.DocumentLayout ?? default;
        if (!layout.CanScroll) return;
        var travel = Math.Max(1, layout.TrackLength - layout.ThumbLength);
        var dense = document.Count * 2 > travel;
        var start = layout.ReadingInset - _transcript.ContentTop;
        document.GetLandmarks(dense ? 2 * layout.MaxOffset / travel : 0, start, start + layout.MaxOffset, _railRows);
        var now = DateTimeOffset.Now;
        foreach (var row in _railRows) AddMarks(surface, row, e.Marks, now);
        _railRows.Clear();
        if (dense) e.CollectNeighbors = CollectRailNeighbors;
    }

    // Ticks can overlap at rail resolution. Pick from the real document, not the drawing sample.
    private void CollectRailNeighbors(double position, List<StrataTranscriptMark> marks)
    {
        if (_transcript?.Surface is not { } surface) return;
        var document = surface.Document;
        var at = document.AtOffset(position - _transcript.ContentTop)?.Index ?? document.Count;
        var now = DateTimeOffset.Now;
        if (document.FindLandmark(at - 1, -1) is { } before) AddMarks(surface, before, marks, now);
        if (document.FindLandmark(at, 1) is not { } row) return;
        AddMarks(surface, row, marks, now);
        if (row.Index == at && document.FindLandmark(at + 1, 1) is { } after) AddMarks(surface, after, marks, now);
    }

    private void AddMarks(TranscriptSurface surface, TranscriptDocument.Row row,
        IList<StrataTranscriptMark> marks, DateTimeOffset now)
    {
        var top = _transcript!.ContentTop + row.Top;
        if (row.Slot is { } slot)
        {
            var turn = surface[slot];
            if (TranscriptRailMarks.Describe(turn) is { } message)
                marks.Add(new StrataTranscriptMark(top, message.Text, TranscriptRailMarks.FormatSentAt(message.SentAt, now),
                    TranscriptTarget.Mark(turn), label: message.Sender));
            AddInputMarks(marks, turn, _transcript.Find(turn), top, row.Height, now);
            return;
        }

        if (surface.History.FindSegment(row.Range.StartSeq) is not { } segment) return;
        if (segment.StartsWithUserMessage)
            marks.Add(new StrataTranscriptMark(top, TranscriptRailMarks.Preview(segment.FirstMessageStart),
                TranscriptRailMarks.FormatSentAt(segment.FirstMessageAt, now), new TranscriptTarget(segment),
                label: segment.FirstMessageSender));
        var inputs = segment.RailInputs;
        var height = row.Height;

        var startsWithChat = segment.StartSeq == TranscriptHistory.ChatStartSeq;
        double span = Math.Max(1, segment.EndSeq - segment.StartSeq);
        for (var i = 0; i < inputs.Count; i++)
        {
            var input = inputs[i];
            var share = startsWithChat ? (i + 1d) / (inputs.Count + 1) : (input.Seq - segment.StartSeq) / span;
            marks.Add(CreateInputMark(input.Mark, top + height * Math.Clamp(share, 0, 0.95), new TranscriptTarget(segment, input.ItemId), now));
        }
    }

    /// <summary>
    /// The inputs of a built turn, among its items and the steps its "worked for" rows fold, where they show:
    /// exactly while the turn is realized, otherwise as far into the turn as they are among its items. A
    /// folded one is put at the row that folds it while the row is closed.
    /// </summary>
    private static void AddInputMarks(
        IList<StrataTranscriptMark> marks, TranscriptTurn turn, TranscriptTurnControl? container, double top, double height, DateTimeOffset now)
    {
        var items = turn.Items;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (!item.IsItemVisible)
                continue;

            Control? view = null;
            var offset = height * i / items.Count;
            if (container is not null && i < container.Children.Count
                && ReferenceEquals(TranscriptTurnControl.GetHostedItem(container.Children[i]), item))
            {
                view = container.Children[i];
                offset = view.TranslatePoint(default, container)?.Y ?? offset;
            }

            if (TranscriptRailMarks.Describe(item) is { } input)
            {
                marks.Add(CreateInputMark(input, top + offset, TranscriptTarget.Mark(turn, item.StableId), now));
                continue;
            }

            if (item is not TurnSummaryItem summary)
                continue;

            if (summary.HasDeferredItems)
            {
                foreach (var (itemId, mark) in summary.DeferredRailInputs)
                    marks.Add(CreateInputMark(mark, top + offset, TranscriptTarget.Mark(turn, itemId), now));
                continue;
            }

            Dictionary<TranscriptItem, Control>? innerViews = null;
            foreach (var inner in summary.InnerItems)
            {
                if (TranscriptRailMarks.Describe(inner) is not { } folded)
                    continue;

                var innerOffset = offset;
                if (summary.IsExpanded && view is not null)
                {
                    innerViews ??= MapItemViews(view);
                    // The open row scrolls its steps in a bounded area: a step scrolled out of it stays at its edge.
                    if (innerViews.TryGetValue(inner, out var innerView) && innerView.TranslatePoint(default, container!) is { } point)
                        innerOffset = Math.Clamp(point.Y, offset, offset + view.Bounds.Height);
                }

                marks.Add(CreateInputMark(folded, top + innerOffset, TranscriptTarget.Mark(turn, inner.StableId), now));
            }
        }
    }

    private static StrataTranscriptMark CreateInputMark(
        TranscriptRailMarks.InputMark input, double position, TranscriptTarget target, DateTimeOffset now)
        => new(position, input.Text, input.Detail(now), target, input.Kind, input.Label);

    private static Dictionary<TranscriptItem, Control> MapItemViews(Visual root)
    {
        var views = new Dictionary<TranscriptItem, Control>();
        foreach (var visual in root.GetVisualDescendants())
        {
            if (visual is not Control control)
                continue;
            var item = TranscriptTurnControl.GetHostedItem(control)
                ?? (control as ContentPresenter)?.Content as TranscriptItem;
            if (item is not null)
                views.TryAdd(item, control);
        }

        return views;
    }

    private void OnTranscriptMarkInvoked(object? sender, StrataTranscriptMarkInvokedEventArgs e)
    {
        if (e.Mark.Tag is not TranscriptTarget target)
            return;

        e.Handled = true;
        _ = JumpToTargetAsync(target);
    }

    /// <summary>The turn and item showing a rail input, or null when it is not among <paramref name="turns"/>.</summary>
    private static (TranscriptTurn Turn, TranscriptItem Item)? FindRailInput(IEnumerable<TranscriptTurn> turns, string itemId)
    {
        foreach (var turn in turns)
        {
            foreach (var item in turn.EnumerateItems())
            {
                if (item.StableId == itemId)
                    return (turn, item);
            }
        }

        return null;
    }

    /// <summary>
    /// The card an input's view shows, which glows when it is landed: the view itself, or what the presenter
    /// of a folded step shows.
    /// </summary>
    private static Control FlashTargetOf(Control view) => view is ContentPresenter { Child: { } card } ? card : view;
}
