using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Lumi.Features.Factory;

public sealed partial class FactoryTemplates : ResourceDictionary
{
    public FactoryTemplates() => AvaloniaXamlLoader.Load(this);
}
