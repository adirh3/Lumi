using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Lumi.Views.Controls;

/// <summary>
/// What a chat's row shows, over an <see cref="Lumi.UI.IChatRow"/>: its title, state, project, tag and pin, the pill
/// that folds its sub-chats, and the branch a sub-chat hangs on. The list that holds the row gives it its commands.
/// </summary>
public sealed partial class ChatRowContent : Panel
{
    public static readonly StyledProperty<bool> IsSelectingProperty =
        AvaloniaProperty.Register<ChatRowContent, bool>(nameof(IsSelecting));

    public static readonly StyledProperty<bool> IsBatchSelectedProperty =
        AvaloniaProperty.Register<ChatRowContent, bool>(nameof(IsBatchSelected));

    public bool IsSelecting { get => GetValue(IsSelectingProperty); set => SetValue(IsSelectingProperty, value); }
    public bool IsBatchSelected { get => GetValue(IsBatchSelectedProperty); set => SetValue(IsBatchSelectedProperty, value); }

    public static readonly StyledProperty<ICommand?> PinCommandProperty =
        AvaloniaProperty.Register<ChatRowContent, ICommand?>(nameof(PinCommand));

    public static readonly StyledProperty<ICommand?> ToggleSubChatsCommandProperty =
        AvaloniaProperty.Register<ChatRowContent, ICommand?>(nameof(ToggleSubChatsCommand));

    public ChatRowContent() => AvaloniaXamlLoader.Load(this);

    public ICommand? PinCommand { get => GetValue(PinCommandProperty); set => SetValue(PinCommandProperty, value); }

    public ICommand? ToggleSubChatsCommand
    {
        get => GetValue(ToggleSubChatsCommandProperty);
        set => SetValue(ToggleSubChatsCommandProperty, value);
    }
}