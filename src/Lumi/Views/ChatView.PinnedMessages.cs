using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Lumi.Localization;
using Lumi.ViewModels;
using StrataTheme;
using StrataTheme.Controls;

namespace Lumi.Views;

public partial class ChatView
{
    private static readonly IValueConverter PinMenuHeaderConverter =
        new FuncValueConverter<bool, string>(static pinned => pinned ? Loc.Chat_UnpinMessage : Loc.Chat_PinMessage);

    /// <summary>Adds Pin / Unpin to the menu of the user's and the assistant's messages in the transcript.</summary>
    private void OnPreparingPinMenu(object? sender, StrataMessageMenuEventArgs e)
    {
        if (e.Source is not StrataChatMessage { IsEditing: false, DataContext: IMessageActionsHost } message
            || !IsInTranscript(message))
        {
            return;
        }

        AddPinMenuItem(e.Items, message);
    }

    /// <summary>
    /// Puts Pin / Unpin before Fork (or last). The message keeps its menu until its state changes, and a recycled
    /// message keeps it for its next item, so the label follows the message's current item and the click acts on it.
    /// </summary>
    internal static MenuItem AddPinMenuItem(IList<object> items, StrataChatMessage message)
    {
        var item = new MenuItem
        {
            Name = "PinMessageMenuItem",
            Icon = new StrataLineIcon { Data = StrataIcons.Pin, Width = 14, Height = 14 }
        };
        item.Bind(MenuItem.HeaderProperty, new Binding("DataContext.IsPinned")
        {
            Source = message,
            Converter = PinMenuHeaderConverter,
            FallbackValue = Loc.Chat_PinMessage
        });
        item.Click += (_, _) => (message.DataContext as IMessageActionsHost)?.TogglePin();

        var fork = message.CanFork ? IndexOfFork(items, message) : -1;
        // Fork sits after its own separator; Pin joins the group just above it.
        var at = fork > 0 && items[fork - 1] is Separator ? fork - 1 : fork >= 0 ? fork : items.Count;
        items.Insert(at, item);
        if (at > 0 && items[at - 1] is not Separator)
            items.Insert(at, new Separator());
        return item;
    }

    private static int IndexOfFork(IList<object> items, StrataChatMessage message)
    {
        for (var i = items.Count - 1; i >= 0; i--)
        {
            if (items[i] is MenuItem { Header: string header } && header == message.ForkMenuHeader)
                return i;
        }
        return -1;
    }
}
