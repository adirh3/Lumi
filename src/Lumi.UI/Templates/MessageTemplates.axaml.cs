using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;

namespace Lumi.UI;

/// <summary>
/// The messages of a chat besides answers, whose text each app draws with its own control: what the user wrote,
/// errors, agents, job wakes, and the chips and files that go with any message.
/// </summary>
public sealed partial class MessageTemplates : DataTemplates
{
    public MessageTemplates() => AvaloniaXamlLoader.Load(this);
}

/// <summary>
/// The theme the user's messages wear: Strata's with its toolbar (copy, edit, retry) beside the bubble under the
/// pointer, unless the app has its own actions, as one for touch does.
/// </summary>
public sealed class UserMessageThemeExtension
{
    public static string Key { get; set; } = "StrataChatMessage.Prompt";

    public object? ProvideValue(IServiceProvider services) => Application.Current?.FindResource(Key) as ControlTheme;
}
