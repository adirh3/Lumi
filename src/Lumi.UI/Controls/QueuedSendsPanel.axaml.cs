using System.Collections;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Lumi.UI;
using StrataTheme.Controls;

namespace Lumi.Views.Controls;

/// <summary>
/// The messages queued above a composer, and the keyboard for them. On a selected message Enter steers it into the
/// reply now, E edits it (back into the composer), Delete removes it, ↑/↓ move between them, and Escape or ↓ past the
/// last leaves the list.
/// </summary>
public partial class QueuedSendsPanel : Border
{
    private readonly ListBox _list;

    public QueuedSendsPanel()
    {
        AvaloniaXamlLoader.Load(this);
        _list = this.FindControl<ListBox>("QueuedSendsList")!;
        _list.AddHandler(KeyDownEvent, OnListKeyDown, RoutingStrategies.Tunnel);
    }

    protected override Type StyleKeyOverride => typeof(Border);

    private StrataChatComposer? _composer;

    /// <summary>
    /// Joins the list to the composer under it: Alt+↑ (⌥↑ on macOS) there selects the newest message, and leaving the
    /// list, or emptying it, returns to the composer.
    /// </summary>
    public void Serve(StrataChatComposer composer)
    {
        _composer = composer;
        composer.AddHandler(KeyDownEvent, OnComposerKeyDown, RoutingStrategies.Tunnel);
    }

    private void OnComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (e is { Handled: false, Key: Key.Up, KeyModifiers: KeyModifiers.Alt }
            && DataContext is IQueuedSends { QueuedSends.Count: > 0 and var count })
        {
            e.Handled = true;
            Select(count - 1);
        }
    }

    private void ReturnToComposer() => _composer?.FocusInputAtEnd();

    private void OnListKeyDown(object? sender, KeyEventArgs e)
    {
        // The keys act on the row that has the keyboard: a button inside a row can hold focus without
        // that row being the list's selection (clicking a button doesn't select its row).
        if (DataContext is not IQueuedSends { QueuedSends: IList queued }
            || e.KeyModifiers != KeyModifiers.None
            || ((e.Source as StyledElement)?.DataContext as IQueuedSend ?? _list.SelectedItem as IQueuedSend) is not { } item)
            return;

        var index = queued.IndexOf(item);
        switch (e.Key)
        {
            case Key.Enter:
                item.SteerNowCommand.Execute(null);
                AfterOneLeft(queued, index);
                break;
            case Key.E or Key.F2:
                // Editing puts the message in the composer and focuses it.
                item.EditCommand.Execute(null);
                break;
            case Key.Delete or Key.Back:
                item.RemoveCommand.Execute(null);
                AfterOneLeft(queued, index);
                break;
            case Key.Escape:
                ReturnToComposer();
                break;
            case Key.Down when index == queued.Count - 1:
                ReturnToComposer();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    /// <summary>After a message leaves the queue, selects its neighbour, or leaves the list when none is left.</summary>
    private void AfterOneLeft(IList queued, int index)
    {
        if (queued.Count == 0)
            ReturnToComposer();
        else
            Select(Math.Min(index, queued.Count - 1));
    }

    private void Select(int index)
    {
        _list.SelectedIndex = index;
        (_list.ContainerFromIndex(index) as InputElement)?.Focus(NavigationMethod.Directional);
    }
}