using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Lumi.Models;

namespace Lumi.Views.Controls;

/// <summary>
/// What a group of chats is called. Where the list is grouped by state, the heading ends with that state's mark, in the
/// column where each row under it has its own.
/// </summary>
public sealed partial class ChatGroupHeading : Grid
{
    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<ChatGroupHeading, string?>(nameof(Text));
    public static readonly StyledProperty<ChatListState?> StateProperty = AvaloniaProperty.Register<ChatGroupHeading, ChatListState?>(nameof(State));

    public ChatGroupHeading() => AvaloniaXamlLoader.Load(this);

    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }

    /// <summary>The state the group's chats are in. Null, and there is no mark, when they are grouped by anything else.</summary>
    public ChatListState? State { get => GetValue(StateProperty); set => SetValue(StateProperty, value); }
}