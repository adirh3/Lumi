using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Localization;
using Lumi.ViewModels;
using Lumi.Views.Controls;
using StrataTheme.Controls;

namespace Lumi.Views;

public partial class ChatView
{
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

            // Move only the enclosing clips, innermost first. A routed BringIntoView can
            // escape the last clip and move the transcript itself before the real landing.
            foreach (var ancestor in target.GetVisualAncestors().TakeWhile(node => node != viewport))
            {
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
        var vm = jump.Model;
        if (!await vm.EnsureMessageInTranscriptAsync(messageId, includeFoldedSteps: true, () => jump.Current) || !jump.Current)
        {
            if (jump.Current && blockId is not null)
                vm.StatusText = InteractiveLabels.ForLanguage(Loc.Culture.Name)["sourceUnavailable"];
            return;
        }

        foreach (var turn in vm.TranscriptTurns)
        {
            var item = turn.EnumerateItems().FirstOrDefault(child => child switch
            {
                UserMessageItem user => user.Message.Id == messageId,
                AssistantMessageItem answer => answer.MessageId == messageId,
                CompanionBubbleItem bubble => bubble.Message.Id == messageId,
                _ => false
            });
            if (item is null) continue;
            if (TranscriptRailMarks.IsUserMessage(item))
            {
                await LandOnTargetAsync(jump, new(turn));
                return;
            }
            if (await jump.RealizeAsync(turn, item) is not { } view) return;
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
            return;
        }
    }

    private static Control? MessageIn(Control root) => root is StrataChatMessage or StrataChatBubble ? root
        : root.GetVisualDescendants().OfType<Control>().FirstOrDefault(child => child is StrataChatMessage or StrataChatBubble);
}
