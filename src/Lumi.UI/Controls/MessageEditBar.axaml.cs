using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Lumi.Views.Controls;

/// <summary>What sending the edit of an earlier message does, over the composer that edits it.</summary>
public partial class MessageEditBar : Border
{
    public MessageEditBar() => AvaloniaXamlLoader.Load(this);

    protected override Type StyleKeyOverride => typeof(Border);
}