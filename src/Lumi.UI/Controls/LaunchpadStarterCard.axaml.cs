using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Lumi.UI;

namespace Lumi.Views.Controls;

/// <summary>
/// A setup's card. A learned one's says how often the user starts there, and keeps, renames or dismisses it. A kept one's
/// edits its name, icon, checkout and model, or removes it. A new one's is that form, with a list of places to start in;
/// nothing is kept until Add.
/// </summary>
public partial class LaunchpadStarterCard : StackPanel
{
    private readonly TextBox _name;
    private readonly TextBox _placeSearch;
    private ILaunchpadEditor? _followed;
    private bool _isAttached;

    public LaunchpadStarterCard()
    {
        AvaloniaXamlLoader.Load(this);
        _name = this.FindControl<TextBox>("LaunchpadStarterName")!;
        _placeSearch = this.FindControl<TextBox>("LaunchpadPlaceSearch")!;
        _name.AddHandler(KeyDownEvent, OnNameKeyDown, RoutingStrategies.Tunnel);
        _name.LostFocus += (_, _) => Editor?.CommitNameCommand.Execute(null);
        _placeSearch.AddHandler(KeyDownEvent, OnPlaceSearchKeyDown, RoutingStrategies.Tunnel);
    }

    protected override Type StyleKeyOverride => typeof(StackPanel);

    private ILaunchpadEditor? Editor => DataContext as ILaunchpadEditor;

    /// <summary>Puts the keyboard in the name, at its end or over all of it.</summary>
    public void FocusName(bool selectAll)
    {
        if (!_name.IsEffectivelyVisible)
            return;

        _name.Focus();
        if (selectAll)
            _name.SelectAll();
        else
            _name.CaretIndex = _name.Text?.Length ?? 0;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        Follow();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _isAttached = false;
        Follow();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Follow();
    }

    // Only while it is open: what it shows outlives it.
    private void Follow()
    {
        var editor = _isAttached ? Editor : null;
        if (ReferenceEquals(editor, _followed))
            return;

        if (_followed is { } old)
        {
            old.PropertyChanged -= OnEditorChanged;
            old.NameFocusRequested -= OnNameFocusRequested;
        }

        _followed = editor;
        if (editor is null)
            return;

        editor.PropertyChanged += OnEditorChanged;
        editor.NameFocusRequested += OnNameFocusRequested;
    }

    /// <summary>A new one's places take the keyboard to their search as they open, and back to its name as they close.</summary>
    private void OnEditorChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ILaunchpadEditor.IsChoosingPlace) || _followed is not { IsNew: true } editor)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (editor.IsChoosingPlace)
                _placeSearch.Focus();
            else
                FocusName(selectAll: false);
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Rename keeps a learned one and puts its name in the field, selected, to type over.</summary>
    private void OnNameFocusRequested() => Dispatcher.UIThread.Post(() => FocusName(selectAll: true), DispatcherPriority.Loaded);

    /// <summary>Enter adds a new one as the card has it, or keeps a kept one's name.</summary>
    private void OnNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Editor is not { } editor)
            return;

        e.Handled = true;
        (editor.IsNew ? editor.AddCommand : editor.CommitNameCommand).Execute(null);
    }

    /// <summary>
    /// Among the places, Enter picks the first match, so "type a few letters, Enter" chooses without the mouse, and Escape
    /// goes back to the form rather than closing the card.
    /// </summary>
    private void OnPlaceSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (Editor is not { } editor)
            return;

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            editor.SelectFirstPlace();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            editor.BackToFormCommand.Execute(null);
        }
    }
}
