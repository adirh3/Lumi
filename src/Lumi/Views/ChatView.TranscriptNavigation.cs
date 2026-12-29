using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Localization;
using Lumi.Models;
using Lumi.ViewModels;
using Lumi.Views.Controls;
using StrataTheme.Controls;

namespace Lumi.Views;

public partial class ChatView
{
    // No bookmark means follow the latest. Each window keeps its own place, never a control.
    private readonly ConditionalWeakTable<Chat, ReadingPosition> _readingPositions = new();
    private sealed record ReadingPosition(Guid MessageId, double WithinMessage);

    private static Guid? MessageIdOf(TranscriptItem? item) => item switch
    {
        UserMessageItem user => user.Message.Id,
        AssistantMessageItem answer => answer.MessageId,
        CompanionBubbleItem bubble => bubble.Message.Id,
        _ => null
    };

    protected override void OnDataContextBeginUpdate()
    {
        // Capture before the viewport inherits the new context and discards its document.
        if (!_realizingTranscript && _subscribedVm?.CurrentChat is { } chat && _transcript is { Viewport.Height: > 0 } viewport)
        {
            if (CaptureReadingPosition(viewport) is { } position)
                _readingPositions.AddOrUpdate(chat, position);
            else
                _readingPositions.Remove(chat);
        }
        base.OnDataContextBeginUpdate();
    }

    private ReadingPosition? CaptureReadingPosition(TranscriptViewport viewport)
    {
        if (_chatShell is not { IsFollowingTail: false } shell
            || viewport.LayoutOffset >= viewport.Extent.Height - viewport.Viewport.Height) return null;

        // Anchor the message rather than its turn: earlier work can fold above the answer.
        var line = shell.ReadingLineInset;
        var bottom = viewport.Viewport.Height - viewport.ChromeInsets.Bottom;
        foreach (var row in viewport.Realized)
        {
            if (!row.ShowsContent || row.Bounds.Bottom <= line || row.Bounds.Top >= bottom) continue;
            foreach (var host in row.Children)
            {
                if (!host.IsVisible || host.Bounds.Height <= 0
                    || MessageIdOf(TranscriptTurnControl.GetHostedItem(host)) is not { } id) continue;
                if (host.TranslatePoint(default, viewport) is { } top && top.Y < bottom && top.Y + host.Bounds.Height > line)
                    return new(id, line - top.Y);
            }
        }
        return null;
    }

    // One ticket for the entire trip, including the read from SQLite. Layout compensation
    // doesn't spend a ticket; another destination or native input invalidates it immediately.
    private sealed class TranscriptJump(ChatView owner, ChatViewModel vm, TranscriptViewport viewport,
        StrataChatShell shell, CancellationToken cancellationToken)
    {
        private readonly TranscriptDocument _document = viewport.Surface!.Document;
        public long Generation { get; } = shell.ScrollGeneration;
        public ChatViewModel Model => vm;
        public bool Current => !cancellationToken.IsCancellationRequested && shell.ScrollGeneration == Generation
            && owner._subscribedVm == vm && viewport.Surface?.Document == _document;

        public async Task<(TranscriptTurn Turn, TranscriptItem Item)?> FindMessageAsync(Guid id, bool includeFoldedSteps)
        {
            if (!await vm.EnsureMessageInTranscriptAsync(id, includeFoldedSteps, () => Current) || !Current) return null;
            foreach (var turn in vm.TranscriptTurns)
            {
                var items = includeFoldedSteps ? turn.EnumerateItems() : turn.Items;
                foreach (var item in items)
                    if (MessageIdOf(item) == id) return (turn, item);
            }
            return null;
        }

        public async Task RestoreAsync(ReadingPosition position)
        {
            if (await FindMessageAsync(position.MessageId, includeFoldedSteps: false) is { } target
                && target.Item.IsItemVisible && await RealizeAsync(target.Turn, target.Item) is { } host)
            {
                var withinTurn = host.Bounds.Top + Math.Min(position.WithinMessage, host.Bounds.Height);
                if (viewport.RequestTurn(target.Turn, Generation, withinTurn)) return;
            }
            if (Current) shell.RequestInitialBottom();
        }

        public async Task<Control?> RealizeAsync(TranscriptTurn turn, TranscriptItem? item = null, ToolCallItemBase? step = null)
        {
            if (!Current) return null;
            var folded = item is not null && turn.RevealFoldedItem(item);
            if (item is ReasoningItem reasoning) reasoning.IsExpanded = true;
            if (item is ToolGroupItem group && step is not null) group.IsExpanded = true;
            if (!viewport.RequestTurn(turn, Generation)) return null;
            await AfterLayout();
            if (!Current || viewport.Find(turn) is not { } control) return null;
            if (item is null) return control;
            if (folded)
            {
                var list = control.GetVisualDescendants().OfType<ProgressiveItemsControl>()
                    .FirstOrDefault(steps => steps.Source?.Contains(item) == true);
                if (list is not null)
                {
                    await list.ShowThroughAsync(item, () => Current);
                    if (!Current) return null;
                    await AfterLayout();
                }
                if (!Current) return null;
                if (FindTranscriptItemView(control, item) is { } revealed)
                    foreach (var panel in revealed.GetVisualDescendants().OfType<RevealPanel>()) panel.Settle();
                await AfterLayout();
            }
            if (!Current || FindTranscriptItemView(control, item) is not { } view) return null;
            if (item is AssistantMessageItem or UserMessageItem or CompanionBubbleItem or ReasoningItem
                && view.GetVisualDescendants().OfType<TranscriptTextContent>().FirstOrDefault()?.Content is StrataMarkdown markdown)
            {
                markdown.PrepareForNavigation();
                if (!Current || !viewport.IsVisualAncestorOf(view)) return null;
            }
            return step is null ? view : view.GetVisualDescendants().OfType<ContentPresenter>()
                .FirstOrDefault(presenter => ReferenceEquals(presenter.Content, step) && presenter.IsEffectivelyVisible);
        }

        public async Task<bool> LandAsync(Control target, bool context = false)
        {
            if (!Current || !viewport.IsVisualAncestorOf(target)) return false;
            var rect = new Rect(target.Bounds.Size);
            if (target is SelectableTextBlock text && text.SelectionStart != text.SelectionEnd)
            {
                var caret = text.TextLayout.HitTestTextPosition(Math.Min(text.SelectionStart, text.SelectionEnd));
                rect = new Rect(caret.X + text.Padding.Left, caret.Y + text.Padding.Top, Math.Max(1, caret.Width), caret.Height);
            }

            // Move only the enclosing clips, innermost first, and open a long message whose hidden part holds the target. A routed BringIntoView can
            // escape the last clip and move the transcript itself before the real landing.
            foreach (var ancestor in target.GetVisualAncestors().TakeWhile(node => node != viewport))
            {
                if (ancestor is StrataReadMore message && message.Reveal(target, rect))
                {
                    await AfterLayout();
                    if (!Current || !viewport.IsVisualAncestorOf(target)) return false;
                }
                if (ancestor is ScrollContentPresenter presenter && presenter.BringDescendantIntoView(target, rect))
                {
                    await AfterLayout();
                    if (!Current || !viewport.IsVisualAncestorOf(target)) return false;
                }
            }

            if (target.TranslatePoint(rect.Position, viewport) is not { } point) return false;
            var inset = context ? Math.Max(shell.ReadingLineInset, viewport.Viewport.Height * 0.25) : shell.ReadingLineInset;
            return shell.TryScrollToVerticalOffset(viewport.Offset.Y + point.Y - inset, Generation);
        }

        private async Task AfterLayout()
        {
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Loaded);
            // A read can finish inside a Loaded callback, before the next render tick.
            if (Current && !viewport.IsArrangeValid) viewport.UpdateLayout();
        }
    }

    private TranscriptJump? BeginJump(CancellationToken cancellationToken = default)
    {
        if (_subscribedVm is not { } vm || _transcript is not { Surface: not null } viewport || _chatShell is not { } shell)
            return null;
        ResetUserMessageNavigation();
        StopFlash();
        ClearSearchHighlight();
        shell.PreserveViewport();
        return new TranscriptJump(this, vm, viewport, shell, cancellationToken);
    }

    private async void OnWorkspaceJumpToTurnRequested(string stableId)
    {
        if (BeginJump() is not { } jump || await jump.Model.ResolveWorkspaceJumpAsync(stableId, () => jump.Current) is not { } destination)
            return;
        if (!jump.Current) return;
        if (destination.Item is null && IsUserTurn(destination.Turn))
            await LandOnTargetAsync(jump, new(destination.Turn));
        else if (await jump.RealizeAsync(destination.Turn, destination.Item, destination.Step) is { } target)
            await jump.LandAsync(target);
    }

    private void OnMessageJumpRequested()
    {
        if (_subscribedVm is not { IsLoadingChat: false } vm || _transcript is not { Surface: not null, Viewport.Height: > 0 }
            || _transcriptScrollViewer is null)
            return;
        if (vm.TakePendingMessageJump() is { } id) _ = JumpToMessageAsync(id);
    }

    private async Task JumpToMessageAsync(Guid messageId, string? quote = null, string? blockId = null)
    {
        if (BeginJump() is not { } jump) return;
        if (await jump.FindMessageAsync(messageId, includeFoldedSteps: true) is not { } target)
        {
            if (jump.Current && blockId is not null)
                jump.Model.StatusText = InteractiveLabels.ForLanguage(Loc.Culture.Name)["sourceUnavailable"];
            return;
        }

        if (TranscriptRailMarks.IsUserMessage(target.Item))
        {
            await LandOnTargetAsync(jump, new(target.Turn));
            return;
        }
        if (await jump.RealizeAsync(target.Turn, target.Item) is not { } view) return;
        if (blockId is not null)
        {
            var block = view.GetVisualDescendants().OfType<StrataInteractiveBlock>()
                .FirstOrDefault(control => control.Definition?.Id == blockId);
            if (await jump.LandAsync(block ?? view)) block?.Focus();
            return;
        }
        var message = MessageIn(view) ?? view;
        var selected = quote is not null ? SelectReplyQuote(message, quote) : null;
        if (await jump.LandAsync(selected ?? message, context: quote is not null)) FlashMessage(message);
        else if (selected is not null && _replyHighlightedTextBlock == selected) ClearReplyQuoteHighlight();
    }

    private static Control? MessageIn(Control root) => root is StrataChatMessage or StrataChatBubble ? root
        : root.GetVisualDescendants().OfType<Control>().FirstOrDefault(child => child is StrataChatMessage or StrataChatBubble);
}
