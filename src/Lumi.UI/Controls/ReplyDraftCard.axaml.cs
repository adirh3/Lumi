using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;
using Lumi.UI;
using StrataTheme.Controls;

namespace Lumi.Views.Controls;

/// <summary>The answer the next message replies to, inside the composer. Escape there lets it go.</summary>
public partial class ReplyDraftCard : Border
{
    private StrataChatComposer? _composer;

    public ReplyDraftCard()
    {
        AvaloniaXamlLoader.Load(this);
        UIMotion.RiseIn(this);
    }

    protected override Type StyleKeyOverride => typeof(Border);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _composer = this.FindAncestorOfType<StrataChatComposer>();
        _composer?.AddHandler(KeyDownEvent, OnComposerKeyDown);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _composer?.RemoveHandler(KeyDownEvent, OnComposerKeyDown);
        _composer = null;
        base.OnDetachedFromVisualTree(e);
    }

    // The composer's own lists and an edit come first, and keys pressed in what it opens over the chat aren't its own.
    private void OnComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (e is not { Handled: false, Key: Key.Escape, KeyModifiers: KeyModifiers.None, Source: Visual source }
            || _composer is not { IsEditing: false } composer
            || !(source == composer || composer.IsVisualAncestorOf(source))
            || DataContext is not IReplyDraft { HasPendingReply: true } draft)
            return;

        e.Handled = true;
        draft.CancelReplyCommand.Execute(null);
    }
}