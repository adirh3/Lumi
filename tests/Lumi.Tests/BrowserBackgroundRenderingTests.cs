#if WINDOWS
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Avalonia.Controls;
using Lumi.Services;
using Microsoft.Web.WebView2.Core;
using Xunit;

namespace Lumi.Tests;

[Collection(nameof(NativeWindowTestSession))]
public sealed class BrowserBackgroundRenderingTests(NativeWindowTestSession session)
{
    // Long enough not to lapse during the assertions; expiry is tested with a short renewal.
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ShortGrace = TimeSpan.FromSeconds(2);

    private const string ProbePage = """
        <html><body><p>probe</p><script>
        window.__frames = 0;
        const loop = () => { window.__frames++; requestAnimationFrame(loop); };
        requestAnimationFrame(loop);
        </script></body></html>
        """;

    [SkippableFact]
    public Task HiddenPanelKeepsActiveTabRenderingOffscreenOnlyWhileBrowserIsInUse() =>
        RunWithBrowserAsync(async (window, browser, _) =>
        {
            await browser.OpenAndSnapshotAsync("data:text/html;charset=utf-8," + Uri.EscapeDataString(ProbePage));
            var controller = browser.Controller!;

            // A hidden panel without browser use keeps today's behavior: the page is hidden and idle.
            browser.SetControllerVisible(false);
            var hidden = await MeasureAsync(browser);
            Assert.Equal(("hidden", 0), (hidden.State, hidden.Frames));

            // Browser use, renewed from a tool thread, renders the page at the last panel size outside the
            // window's client area.
            var resumed = await Task.Run(() => browser.RenewBackgroundRenderingAsync(Lease));
            var background = await MeasureAsync(browser);
            Assert.Equal("visible", background.State);
            Assert.True(background.Frames > 0, "requestAnimationFrame did not run while rendering in the background.");
            Assert.True(resumed, "The first renewal did not report that the page resumed rendering.");
            Assert.False(await browser.RenewBackgroundRenderingAsync(Lease), "A renewal while rendering reported a resume.");
            Assert.Equal((880, 640), (background.Width, background.Height));
            Assert.True(controller.IsVisible);
            Assert.True(controller.Bounds.Right <= 0, $"Background bounds {controller.Bounds} overlap the client area.");
            var screenshot = await browser.CaptureScreenshotAsync();
            Assert.Equal((880, 640), (screenshot.Width, screenshot.Height));

            // The panel takes precedence, and hiding it again returns the page offscreen.
            browser.SetControllerVisible(true);
            Assert.Equal(new System.Drawing.Rectangle(0, 0, 880, 640), controller.Bounds);
            browser.SetControllerVisible(false);
            Assert.True(controller.IsVisible);
            Assert.True(controller.Bounds.Right <= 0, $"Background bounds {controller.Bounds} overlap the client area.");

            // A panel that was only laid out at a tiny size falls back to a desktop-sized viewport.
            browser.SetBounds(0, 0, 100, 80);
            var fallback = await MeasureAsync(browser);
            Assert.Equal(("visible", 1280, 800), (fallback.State, fallback.Width, fallback.Height));
            Assert.True(controller.Bounds.Right <= 0, $"Background bounds {controller.Bounds} overlap the client area.");

            // After the grace period the page returns to the hidden state.
            Assert.False(await browser.RenewBackgroundRenderingAsync(ShortGrace));
            await WaitUntilHiddenAsync(controller);
            var expired = await MeasureAsync(browser);
            Assert.Equal(("hidden", 0), (expired.State, expired.Frames));
            Assert.Equal(new System.Drawing.Rectangle(0, 0, 100, 80), controller.Bounds);
            Assert.False(window.IsActive, "Background rendering activated the window.");
        });

    [SkippableFact]
    public Task PermissionRequestsWaitUntilTheTabIsShownInThePanel() =>
        RunWithBrowserAsync(async (_, browser, root) =>
        {
            // Notifications need a secure context, which a data: URL is not.
            var site = Directory.CreateDirectory(Path.Combine(root, "site")).FullName;
            await File.WriteAllTextAsync(Path.Combine(site, "permission.html"), "<html><body><p>permission</p></body></html>");
            await browser.OpenAndSnapshotAsync("data:text/html;charset=utf-8," + Uri.EscapeDataString("<p>start</p>"));
            var webView = browser.WebView!;
            webView.SetVirtualHostNameToFolderMapping("lumi-test.example", site, CoreWebView2HostResourceAccessKind.Deny);
            // Stands in for the user's answer to the prompt, applied once Lumi releases the request.
            var requests = 0;
            webView.PermissionRequested += (_, e) =>
            {
                requests++;
                e.State = CoreWebView2PermissionState.Allow;
            };
            await browser.OpenAndSnapshotAsync("https://lumi-test.example/permission.html");
            var controller = browser.Controller!;

            // A request made while the panel is hidden stays pending while the page renders offscreen, after the
            // lease lapses and during the next one.
            browser.SetControllerVisible(false);
            await browser.EvaluateAsync(
                "Notification.requestPermission().then(result => window.__permission = result); return 'requested';");
            Assert.Equal("pending", await ReadPermissionAsync(browser));
            Assert.True(await browser.RenewBackgroundRenderingAsync(Lease));
            Assert.Equal("pending", await ReadPermissionAsync(browser));
            Assert.True(requests > 0, "The permission request did not reach the browser.");
            Assert.False(await browser.RenewBackgroundRenderingAsync(ShortGrace));
            await WaitUntilHiddenAsync(controller);
            Assert.Equal("pending", await ReadPermissionAsync(browser));
            Assert.True(await browser.RenewBackgroundRenderingAsync(Lease));
            Assert.Equal("pending", await ReadPermissionAsync(browser));

            // Showing the tab in the panel releases the request.
            browser.SetControllerVisible(true);
            var permission = await ReadPermissionAsync(browser);
            for (var shown = Stopwatch.StartNew(); permission == "pending" && shown.Elapsed < TimeSpan.FromSeconds(5);)
                permission = await ReadPermissionAsync(browser);
            Assert.Equal("granted", permission);
        });

    private async Task RunWithBrowserAsync(Func<Window, BrowserService, string, Task> test)
    {
        Skip.IfNot(Environment.UserInteractive, "Real WebView2 requires an interactive Windows desktop.");
        try { CoreWebView2Environment.GetAvailableBrowserVersionString(); }
        catch (WebView2RuntimeNotFoundException) { Skip.If(true, "WebView2 runtime is not installed."); }

        var root = Path.Combine(Path.GetTempPath(), "Lumi-browser-tests", Guid.NewGuid().ToString("N"));
        Exception? failure = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await session.RunAsync(async () =>
        {
            Window? window = null;
            BrowserService? browser = null;
            try
            {
                window = new Window
                {
                    Title = "Lumi isolated background rendering test", Width = 900, Height = 700,
                    ShowActivated = false, ShowInTaskbar = false
                };
                window.Show();
                browser = new BrowserService(Path.Combine(root, "profile"));
                browser.SetParentHwnd(window.TryGetPlatformHandle()!.Handle);
                browser.SyncRasterizationScale(1);
                browser.SetBounds(0, 0, 880, 640);
                browser.SetControllerVisible(true);
                await test(window, browser, root);
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                if (browser is not null) await browser.DisposeAsync();
                window?.Close();
            }
        }, timeout.Token);

        try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static async Task WaitUntilHiddenAsync(CoreWebView2Controller controller)
    {
        var expiry = Stopwatch.StartNew();
        while (controller.IsVisible && expiry.Elapsed < ShortGrace + TimeSpan.FromSeconds(10))
            await Task.Delay(100);
        Assert.False(controller.IsVisible, "Background rendering did not stop after its grace period.");
    }

    private static async Task<string> ReadPermissionAsync(BrowserService browser)
    {
        // Lets a released request reach the page before reading its answer.
        await Task.Delay(500);
        return await browser.EvaluateAsync("return window.__permission ?? 'pending';");
    }

    private static async Task<(string State, int Frames, int Width, int Height)> MeasureAsync(BrowserService browser)
    {
        // Let a visibility change reach the renderer, then count animation frames over one second.
        await Task.Delay(300);
        var raw = await browser.EvaluateAsync("""
            const frames = window.__frames;
            await new Promise(resolve => setTimeout(resolve, 1000));
            return JSON.stringify({ state: document.visibilityState, frames: window.__frames - frames,
                width: innerWidth, height: innerHeight });
            """);
        using var json = JsonDocument.Parse(raw);
        var result = json.RootElement;
        return (result.GetProperty("state").GetString()!, result.GetProperty("frames").GetInt32(),
            result.GetProperty("width").GetInt32(), result.GetProperty("height").GetInt32());
    }
}
#endif
