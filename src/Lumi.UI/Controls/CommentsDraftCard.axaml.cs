using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;
using Lumi.UI;
using StrataTheme.Controls;

namespace Lumi.Views.Controls;

/// <summary>
/// The comments the next message carries, inside the composer. One being edited is saved by Enter and by clicking away,
/// and left as it was by Escape; Shift+Enter starts a new line.
/// </summary>
public partial class CommentsDraftCard : Border
{
    public CommentsDraftCard()
    {
        AvaloniaXamlLoader.Load(this);
        AddHandler(KeyDownEvent, OnEditorKeyDown, RoutingStrategies.Tunnel);
        AddHandler(LostFocusEvent, OnEditorLostFocus);
        UIMotion.RiseIn(this);
    }

    protected override Type StyleKeyOverride => typeof(Border);

    private static ICommentDraft? EditedIn(object? source) =>
        source is TextBox { DataContext: ICommentDraft comment } box && box.Classes.Contains("composer-comment-editor")
            ? comment
            : null;

    private void OnEditorLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is not TextBox editor)
            return;
        editor.Focus();
        editor.CaretIndex = editor.Text?.Length ?? 0;
    }

    private void OnEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (EditedIn(e.Source) is not { } comment)
            return;

        if (e is { Key: Key.Escape, KeyModifiers: KeyModifiers.None })
            comment.CancelEditCommand.Execute(null);
        else if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            comment.SaveCommand.Execute(null);
        else
            return;

        e.Handled = true;
        this.FindAncestorOfType<StrataChatComposer>()?.FocusInput();
    }

    private void OnEditorLostFocus(object? sender, RoutedEventArgs e)
    {
        if (EditedIn(e.Source) is { IsEditing: true } comment)
            comment.SaveCommand.Execute(null);
    }
}