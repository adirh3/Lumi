using Avalonia;
using Avalonia.Controls;

namespace Lumi.Views;

/// <summary>
/// Marks a chat-list row that holds a sub-chat, so the sidebar's styles can indent its row under its
/// parent and draw its branch in the indent.
/// </summary>
public sealed class ChatListRow
{
    public static readonly AttachedProperty<bool> IsSubChatProperty =
        AvaloniaProperty.RegisterAttached<ChatListRow, Control, bool>("IsSubChat");

    private ChatListRow()
    {
    }

    public static bool GetIsSubChat(Control control) => control.GetValue(IsSubChatProperty);

    public static void SetIsSubChat(Control control, bool value) => control.SetValue(IsSubChatProperty, value);
}
