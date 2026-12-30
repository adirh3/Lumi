using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Lumi.Mobile.Views;

/// <summary>
/// The chat's Workspace in the pane its pages open in. Built once there is one to show, it stays when that closes, so opened
/// again it is where the user left it.
/// </summary>
public partial class WorkspaceView : UserControl
{
    private bool _initialized;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_initialized || DataContext is null)
            return;
        _initialized = true;
        AvaloniaXamlLoader.Load(this);
    }
}
