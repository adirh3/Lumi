using System.ComponentModel;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Lumi.Mobile.ViewModels;
using Lumi.Services;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Views;

public partial class BrowserView
{
    private readonly LiveBrowserViewModel? _liveBrowser;

    // Only the chrome belongs to this window. LiveBrowserView owns the pixels and input;
    // no local browser, profile or native controller is attached.
    internal BrowserView(LiveBrowserViewModel browser) : this()
    {
        _liveBrowser = browser;
        _loadingOverlay!.IsVisible = false;
        var back = this.GetControl<Button>("BackButton");
        var forward = this.GetControl<Button>("ForwardButton");
        var refresh = this.GetControl<Button>("RefreshButton");
        var comment = this.GetControl<ToggleButton>("BrowserCommentToggle");
        back.Command = forward.Command = refresh.Command = browser.NavigateCommand;
        back.CommandParameter = "back";
        forward.CommandParameter = "forward";
        refresh.CommandParameter = "reload";
        forward.IsVisible = true;
        ToolTip.SetTip(forward, Strings.Get("LiveBrowserForward"));
        AutomationProperties.SetName(forward, Strings.Get("LiveBrowserForward"));
        comment.IsVisible = browser.SupportsComments;
        ToolTip.SetTip(comment, Strings.Get("LiveBrowserPick"));

        AttachedToVisualTree += (_, _) =>
        {
            _urlBar!.Classes.Set("motion-disabled", !AnimationsEnabled);
            browser.PropertyChanged += Changed;
            SyncState();
            SyncActions();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            browser.PropertyChanged -= Changed;
            ClearTabChips();
        };

        void Changed(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(browser.State))
                SyncState();
            if (args.PropertyName is nameof(browser.CanManageTabs) or nameof(browser.CanNavigate)
                or nameof(browser.CanInteract) or nameof(browser.Picking))
                SyncActions();
        }

        void SyncState()
        {
            var state = browser.State;
            ShowLocation(state.Address);
            UpdateTabs([.. state.Tabs.Select(tab => new BrowserTabInfo(tab.Id, tab.Title,
                tab.Id == state.TabId ? state.Address : "", tab.Id == state.TabId))]);
        }

        void SyncActions()
        {
            _tabStripRow!.IsEnabled = browser.CanManageTabs;
            back.IsEnabled = browser.CanNavigate && browser.State.CanGoBack;
            forward.IsEnabled = browser.CanNavigate && browser.State.CanGoForward;
            refresh.IsEnabled = browser.CanNavigate;
            comment.IsEnabled = browser.CanInteract;
            comment.IsChecked = browser.Picking;
        }
    }
}
