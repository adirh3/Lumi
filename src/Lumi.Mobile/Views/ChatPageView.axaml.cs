using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Lumi.Mobile.Views;

/// <summary>The chat's plan, or what one agent did, beside it in a desktop window.</summary>
public partial class ChatPageView : UserControl
{
    public ChatPageView() => AvaloniaXamlLoader.Load(this);
}
