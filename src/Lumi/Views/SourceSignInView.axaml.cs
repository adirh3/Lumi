using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Lumi.Localization;
using Lumi.Services;
using Lumi.Services.Sources;

namespace Lumi.Views;

/// <summary>
/// A source's own sign-in page. It shares Lumi's browser profile but not a chat's tabs, so no agent can see or use it
/// while the user signs in.
/// </summary>
public partial class SourceSignInView : UserControl
{
    private readonly BrowserService _browser = new();
    private readonly SourceLogin _login = null!;
    private bool _isClosed;

    public SourceSignInView() => InitializeComponent();

    internal SourceSignInView(SourceLogin login, DataStore store) : this()
    {
        _login = login;
        SignInSite.Text = login.Source.Host;
        SignInNotice.IsVisible = login.Source.Manifest.Restricted;
        SignInNotice.Text = Loc.Get("Sources_Restricted", login.Source.Name);
        _browser.SetTheme(ActualThemeVariant == ThemeVariant.Dark);
        _browser.UrlChanged += OnMoved;
        _browser.BrowserReady += OnReady;
        AttachedToVisualTree += (_, _) => SignInPage.SetBrowserService(_browser, store);
        DetachedFromVisualTree += (_, _) => Close();
    }

    private async void OnReady()
    {
        _browser.BrowserReady -= OnReady;
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Loaded);
        if (_isClosed) return;
        SignInPage.RefreshBounds();
        SignInPage.ShowCurrentController();
        await TryAsync(() => SourceBrowser.OpenAsync(_browser, _login.Source.StartPage()));
    }

    // The user can be sent to another site to sign in. Always show whose page they are typing into.
    private void OnMoved() => Dispatcher.UIThread.Post(() =>
    {
        if (_isClosed || !Uri.TryCreate(_browser.CurrentUrl, UriKind.Absolute, out var page)) return;
        SignInSite.Text = page.IdnHost;
        SignInError.IsVisible = false;
    });

    private void OnContinue(object? sender, RoutedEventArgs args) => _ = TryAsync(async () =>
    {
        var (account, path) = await SourceBrowser.IdentifyAsync(_login.Source, _browser);
        await _login.ConfirmAsync(account, path);
    });

    private void OnCancel(object? sender, RoutedEventArgs args) => _login.Cancel();

    // Closing the page can end whatever it was doing in any way.
    private async Task TryAsync(Func<Task> run)
    {
        SignInContinue.IsEnabled = false;
        try
        {
            await run();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SignInError.Text = Loc.Get(ex is SourceException { NeedsSignIn: true } ? "Sources_SignInFirst" : "Sources_Failed");
            SignInError.IsVisible = true;
        }
        SignInContinue.IsEnabled = true;
    }

    private async void Close()
    {
        if (_isClosed) return;
        _isClosed = true;
        _login.Cancel();
        _browser.BrowserReady -= OnReady;
        _browser.UrlChanged -= OnMoved;
        SignInPage.ClearBrowserService();
        await _browser.DisposeAsync();
    }
}
