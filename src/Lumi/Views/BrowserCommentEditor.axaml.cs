using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Lumi.Localization;
using Lumi.Services;
using StrataTheme.Controls;

namespace Lumi.Views;

// The native page covers Avalonia's in-window popups. Keep typing in an owned popup above it,
// not in a web input the site can read.
internal sealed partial class BrowserCommentEditor : Window
{
    private readonly TextBox _box;
    private string? _original;
    private bool _closing;

    internal bool Remove { get; private set; }
    internal bool ExitMode { get; private set; }
    internal string? SubmittedText { get; private set; }

    public BrowserCommentEditor()
    {
        AvaloniaXamlLoader.Load(this);
        Styles.Add(new CommentEditorStyles());
        _box = this.FindControl<TextBox>("BrowserCommentBox")!;
        _box.MaxLength = MessageCommentFormatter.MaxCommentLength;
        FlowDirection = Loc.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        AddHandler(KeyDownEvent, OnEditorKey, RoutingStrategies.Tunnel);
        Opened += (_, _) =>
        {
            _box.Focus();
            _box.CaretIndex = _box.Text?.Length ?? 0;
        };
        Closing += (_, _) => _closing = true;
        Deactivated += (_, _) =>
        {
            if (IsVisible && !_closing)
                Dismiss();
        };
    }

    internal void ShowAt(Window owner, PixelRect viewport, Rect anchor, string? original)
    {
        _original = original;
        _box.Text = original ?? "";
        this.FindControl<Button>("BrowserCommentRemove")!.IsVisible = original is not null;
        this.FindControl<Button>("BrowserCommentSubmit")!.Content =
            Loc.Get(original is null ? "Chat_Comment" : "Common_Save");
        var card = this.FindControl<Border>("PART_CommentEditor")!;
        void PositionEditor()
        {
            var gap = 8 * owner.RenderScaling;
            var shadow = card.Margin.Top * owner.RenderScaling;
            var width = card.Bounds.Width * owner.RenderScaling;
            var height = card.Bounds.Height * owner.RenderScaling;
            var x = viewport.X + anchor.Center.X * viewport.Width - width / 2;
            var y = viewport.Y + anchor.Bottom * viewport.Height + gap;
            if (y + height > viewport.Bottom)
                y = viewport.Y + anchor.Top * viewport.Height - height - gap;
            Position = new PixelPoint(
                (int)(Math.Clamp(x, viewport.X, Math.Max(viewport.X, viewport.Right - width)) - shadow),
                (int)(Math.Clamp(y, viewport.Y, Math.Max(viewport.Y, viewport.Bottom - height)) - shadow));
        }
        card.SizeChanged += (_, _) => PositionEditor();
        Show(owner);
    }

    private void OnEditorKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            ExitMode = true;
            Close();
        }
        else if (e.Key == Key.Enter && _box.IsKeyboardFocusWithin && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            e.Handled = true;
            Submit();
        }
    }

    private void OnRemove(object? sender, RoutedEventArgs e)
    {
        Remove = true;
        Close();
    }

    private void OnSubmit(object? sender, RoutedEventArgs e) => Submit();
    private void OnCancel(object? sender, RoutedEventArgs e) => Close();

    private void Submit()
    {
        SubmittedText = _box.Text ?? "";
        Close();
    }

    internal void Dismiss()
    {
        if (!string.IsNullOrWhiteSpace(_box.Text) && _box.Text != _original)
            SubmittedText = _box.Text;
        Close();
    }
}
