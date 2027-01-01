#if WINDOWS
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Lumi.Models;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.Remote;
using Lumi.ViewModels;
using Microsoft.Extensions.AI;
using Microsoft.Web.WebView2.Core;
using SkiaSharp;
using Xunit;

namespace Lumi.Tests;

[Collection(nameof(NativeWindowTestSession))]
public sealed class BrowserBackgroundRenderingTests(NativeWindowTestSession session)
{
    private const string SecureHost = "lumi-test.example";
    private const string SecureOrigin = "https://" + SecureHost;

    // Its background is the colour checked in screenshots. #ready stands in for an app that draws its controls a
    // while after it becomes visible, and #late for one that reacts to a click four seconds later.
    private const string ProbePage = """
        <html><head><style>html,body{margin:0;height:100%;background:rgb(32,160,96)}</style></head><body>
        <button id="now" onclick="__nowClicks++">Now</button><button id="start" onclick="startLate()">Start</button>
        <script>
        window.__frames = 0; window.__hides = 0; window.__generation = 0; window.__nowClicks = 0;
        const loop = () => { __frames++; requestAnimationFrame(loop); };
        requestAnimationFrame(loop);
        function onVisible() {
          window.__visibleAt = performance.now();
          window.__framesAtVisible = __frames;
          const generation = __generation;
          const step = () => {
            if (generation !== __generation) return;
            if (__frames - __framesAtVisible < 12 || performance.now() - __visibleAt < 700) {
              requestAnimationFrame(step);
              return;
            }
            const ready = document.createElement('button');
            ready.id = 'ready'; ready.textContent = 'Ready';
            ready.onclick = () => { window.__readyClickedAfter = performance.now() - __visibleAt; };
            document.body.appendChild(ready);
          };
          requestAnimationFrame(step);
        }
        document.addEventListener('visibilitychange', () => {
          if (document.visibilityState === 'visible') { onVisible(); return; }
          __hides++; __generation++;
          document.getElementById('ready')?.remove();
        });
        function startLate() {
          setTimeout(() => requestAnimationFrame(() => requestAnimationFrame(() => {
            const late = document.createElement('button');
            late.id = 'late'; late.textContent = 'Late';
            late.onclick = () => { window.__lateClicked = true; window.__hidesAtLate = __hides; };
            document.body.appendChild(late);
          })), 4000);
        }
        if (document.visibilityState === 'visible') onVisible();
        </script></body></html>
        """;

    private const string GeolocationPage = """
        <html><body><p>geolocation</p><script>
        function ask() {
          window.__geo = 'pending';
          navigator.geolocation.getCurrentPosition(() => window.__geo = 'granted', error => window.__geo = 'error ' + error.code);
          return 'asked';
        }
        </script></body></html>
        """;

    private const string VisibilityScript = "return document.visibilityState;";

    private static readonly string ProbeUrl = "data:text/html;charset=utf-8," + Uri.EscapeDataString(ProbePage);

    private static readonly FieldInfo RenderingTimerField =
        typeof(BrowserService).GetField("_backgroundRenderingTimer", BindingFlags.NonPublic | BindingFlags.Instance)!;

    [Theory]
    [InlineData(880, 640, 1.0, 880, 640)]
    [InlineData(1540, 1120, 1.75, 1540, 1120)]
    [InlineData(0, 0, 1.0, 1280, 800)]
    [InlineData(0, 0, 1.75, 2240, 1400)]
    [InlineData(100, 80, 2.0, 2560, 1600)]
    [InlineData(600, 900, 2.0, 2560, 1600)]
    public void BackgroundViewportKeepsAUsablePanelSizeOrFallsBackToADesktopViewportAtTheScale(
        int panelWidth, int panelHeight, double scale, int width, int height)
    {
        // Physical pixels: a 600x900 panel at 200% is a 300x450 CSS viewport, too narrow to keep.
        Assert.Equal(new System.Drawing.Size(width, height),
            BrowserService.GetBackgroundViewport(new System.Drawing.Size(panelWidth, panelHeight), scale));
    }

    [SkippableFact]
    public Task HiddenPageKeepsRenderingThroughABrowserCallThatOutlastsTheGracePeriod() =>
        RunWithBrowserAsync(async (_, browser, _) =>
        {
            await OpenAsync(browser, ProbeUrl);
            using var tools = new ChatTools(browser);
            var controller = browser.Controller!;
            browser.BackgroundRenderingGrace = TimeSpan.FromSeconds(2);
            browser.SetControllerVisible(false);
            await WaitUntilAsync(async () => await EvalAsync(browser, "document.visibilityState") == "hidden",
                TimeSpan.FromSeconds(5), "The page did not become hidden with the panel.");
            var hidesBefore = await EvalAsync(browser, "String(__hides)");

            // #late appears four seconds after #start is clicked, and only once the page draws two more frames.
            var elapsed = Stopwatch.StartNew();
            var result = await tools.InvokeAsync(ToolDisplayHelper.BrowserDoToolName, ("action", "steps"), ("value", """
                [{"action":"click","target":"#start"},{"action":"wait","target":"#late","value":"10000"},{"action":"click","target":"#late"}]
                """));
            elapsed.Stop();

            Assert.Contains("Completed 3 of 3 steps", result);
            Assert.True(elapsed.Elapsed > TimeSpan.FromSeconds(3.5), $"The steps took only {elapsed.ElapsedMilliseconds} ms.");
            Assert.Equal("true", await EvalAsync(browser, "String(window.__lateClicked === true)"));
            Assert.Equal(hidesBefore, await EvalAsync(browser, "String(window.__hidesAtLate)"));

            // The grace period starts when the call ends.
            await AssertStaysAsync(() => IsOffscreen(controller), TimeSpan.FromSeconds(1.5),
                "The page stopped rendering before the grace period after the call ended.");
            await WaitUntilAsync(() => !controller.IsVisible, TimeSpan.FromSeconds(8),
                "The page kept rendering after its grace period.");
        });

    [SkippableFact]
    public Task HiddenPageKeepsRenderingUntilTheLastOfSeveralCallsEnds() =>
        RunWithBrowserAsync(async (_, browser, _) =>
        {
            await OpenAsync(browser, ProbeUrl);
            var controller = browser.Controller!;
            browser.BackgroundRenderingGrace = TimeSpan.FromSeconds(1);
            browser.SetControllerVisible(false);

            var first = await HeldCall.StartAsync(browser);
            var second = await HeldCall.StartAsync(browser);
            Assert.True(IsOffscreen(controller), "The page did not render during the calls.");
            Assert.Equal(1, await first.CompleteAsync(1));
            await AssertStaysAsync(() => IsOffscreen(controller), TimeSpan.FromSeconds(2.5),
                "The page stopped rendering while a call was still in flight.");

            var ended = Stopwatch.StartNew();
            Assert.Equal(2, await second.CompleteAsync(2));
            await WaitUntilAsync(() => !controller.IsVisible, TimeSpan.FromSeconds(6),
                "The page kept rendering after the grace period that followed the last call.");
            Assert.True(ended.Elapsed >= TimeSpan.FromSeconds(0.5),
                $"The page stopped rendering {ended.ElapsedMilliseconds} ms after the last call, before its grace period.");
        });

    [SkippableFact]
    public Task AFailedOrCancelledBrowserCallStillEndsItsLease() =>
        RunWithBrowserAsync(async (_, browser, _) =>
        {
            await OpenAsync(browser, ProbeUrl);
            var controller = browser.Controller!;
            browser.BackgroundRenderingGrace = TimeSpan.FromSeconds(1);
            browser.SetControllerVisible(false);

            Func<Task<int>>[] failingCalls =
            [
                () => throw new InvalidOperationException("synchronous failure"),
                async () =>
                {
                    await Task.Yield();
                    throw new InvalidOperationException("asynchronous failure");
                },
                () => Task.FromCanceled<int>(new CancellationToken(canceled: true)),
            ];
            foreach (var call in failingCalls)
            {
                var error = await Record.ExceptionAsync(() => Task.Run(() => browser.KeepRenderingDuringAsync(call)));
                Assert.True(error is InvalidOperationException or OperationCanceledException, $"Unexpected outcome: {error}");
                await WaitUntilAsync(() => !controller.IsVisible, TimeSpan.FromSeconds(5),
                    "A call that failed left the page rendering.");
            }

            // No lease leaked or went missing: a call in flight keeps the page rendering, and its end lets it stop.
            var held = await HeldCall.StartAsync(browser);
            await AssertStaysAsync(() => IsOffscreen(controller), TimeSpan.FromSeconds(1.5),
                "The page stopped rendering while a call was in flight.");
            await held.CompleteAsync(3);
            await WaitUntilAsync(() => !controller.IsVisible, TimeSpan.FromSeconds(5),
                "The page kept rendering after the last call.");
        });

    [SkippableFact]
    public Task ClosingTheTabOrDisposingTheBrowserReleasesTheCallsInFlight() =>
        RunWithBrowserAsync(async (_, browser, _) =>
        {
            await OpenAsync(browser, ProbeUrl);
            var firstTab = browser.Controller!;
            await browser.ManageTabsAsync("new", url: ProbeUrl);
            var secondTabId = browser.ActiveTabId;
            var secondTab = browser.Controller!;
            using var tools = new ChatTools(browser);
            browser.BackgroundRenderingGrace = TimeSpan.FromSeconds(1);
            browser.SetControllerVisible(false);

            // The tab closes while a long call on it is in flight.
            var script = tools.InvokeAsync(ToolDisplayHelper.BrowserJsToolName,
                ("script", "window.__waiting = true; await new Promise(r => setTimeout(r, 20000)); return 'done';"),
                ("timeoutMs", 30000));
            await WaitUntilAsync(async () => IsOffscreen(secondTab) &&
                    await EvalAsync(browser, "String(window.__waiting === true)") == "true",
                TimeSpan.FromSeconds(10), "The call did not start on the second tab.");
            await browser.ManageTabsAsync("close", secondTabId);
            Assert.StartsWith("JS Error", await script.WaitAsync(TimeSpan.FromSeconds(5)));
            await WaitUntilAsync(() => !firstTab.IsVisible, TimeSpan.FromSeconds(6),
                "The remaining tab kept rendering after the call on the closed tab ended.");

            // Disposing the chat's browser drops its leases; calls that end later leave no timer behind.
            var held = await HeldCall.StartAsync(browser);
            await browser.DisposeAsync();
            Assert.False(IsGracePeriodRunning(browser));
            Assert.Equal(7, await held.CompleteAsync(7));
            await Task.Delay(100);
            Assert.False(IsGracePeriodRunning(browser));
            Assert.Equal(8, await Task.Run(() => browser.KeepRenderingDuringAsync(() => Task.FromResult(8))));
            await Task.Delay(100);
            Assert.False(IsGracePeriodRunning(browser));
        });

    [SkippableFact]
    public Task TheEndOfTheTurnEndsTheGracePeriodButNotACallInFlight() =>
        RunWithBrowserAsync(async (_, browser, _) =>
        {
            await OpenAsync(browser, ProbeUrl);
            var controller = browser.Controller!;
            browser.BackgroundRenderingGrace = TimeSpan.FromMinutes(1);
            browser.SetControllerVisible(false);

            var held = await HeldCall.StartAsync(browser);
            browser.EndBackgroundRenderingTail();
            await AssertStaysAsync(() => IsOffscreen(controller), TimeSpan.FromSeconds(1.5),
                "Ending the turn stopped the rendering of a call in flight.");
            await held.CompleteAsync(1);
            await AssertStaysAsync(() => IsOffscreen(controller), TimeSpan.FromSeconds(1),
                "The page stopped rendering before its grace period.");

            await Task.Run(browser.EndBackgroundRenderingTail);
            await WaitUntilAsync(() => !controller.IsVisible, TimeSpan.FromSeconds(2),
                "Ending the turn did not end the grace period.");
        });

    [SkippableFact]
    public Task OnlyAPageThatHasJustResumedWaitsForAFrame() =>
        RunWithBrowserAsync(async (_, browser, _) =>
        {
            await OpenAsync(browser, ProbeUrl);
            browser.SetControllerVisible(false);

            // A call on a page that resumes rendering starts once the page has drawn a frame, not after a fixed delay.
            var entered = new List<long>();
            for (var attempt = 0; attempt < 3; attempt++)
            {
                await SettleHiddenAsync(browser);
                var elapsed = Stopwatch.StartNew();
                var page = await Task.Run(() => browser.KeepRenderingDuringAsync(async () =>
                {
                    entered.Add(elapsed.ElapsedMilliseconds);
                    return await OnUiAsync(() => EvalAsync(browser,
                        "JSON.stringify([document.visibilityState, __frames - __framesAtVisible])"));
                }));
                using var state = JsonDocument.Parse(page);
                Assert.Equal("visible", state.RootElement[0].GetString());
                Assert.True(state.RootElement[1].GetInt32() >= 1, $"The call started before the page drew a frame: {page}.");
            }
            Assert.True(entered.Min() < 250, $"Calls on a resumed page started after {string.Join(", ", entered)} ms.");

            // A page that is already rendering, offscreen or in the panel, isn't delayed at all.
            browser.BackgroundRenderingGrace = TimeSpan.FromMinutes(1);
            await Task.Run(() => browser.KeepRenderingDuringAsync(() => Task.FromResult(0)));
            await WaitUntilAsync(async () => await EvalAsync(browser,
                    "String(document.visibilityState === 'visible' && __frames - __framesAtVisible >= 2)") == "true",
                TimeSpan.FromSeconds(5), "The page did not resume rendering.");
            var offscreen = await MeasureCallStartAsync(browser);
            Assert.True(offscreen < 100, $"A call on a page rendering offscreen started after {offscreen} ms.");
            browser.SetControllerVisible(true);
            var shown = await MeasureCallStartAsync(browser);
            Assert.True(shown < 100, $"A call on a page shown in the panel started after {shown} ms.");
        });

    [SkippableFact]
    public Task ActionsOnAResumedPageWaitOnlyForTheirOwnTarget() =>
        RunWithBrowserAsync(async (_, browser, _) =>
        {
            await OpenAsync(browser, ProbeUrl);
            using var tools = new ChatTools(browser);
            browser.SetControllerVisible(false);

            // #now is ready as soon as the page resumes: clicking it waits for nothing.
            var durations = new List<long>();
            for (var attempt = 0; attempt < 3; attempt++)
            {
                await SettleHiddenAsync(browser);
                var elapsed = Stopwatch.StartNew();
                var result = await tools.InvokeAsync(ToolDisplayHelper.BrowserDoToolName, ("action", "click"), ("target", "#now quiet"));
                durations.Add(elapsed.ElapsedMilliseconds);
                Assert.DoesNotContain("Error", result);
            }
            Assert.Equal("3", await EvalAsync(browser, "String(__nowClicks)"));
            Assert.True(durations.Min() < 250, $"Clicks on a resumed page took {string.Join(", ", durations)} ms.");

            // #ready appears only after the page has rendered for 700 ms: the click's own wait finds it.
            await SettleHiddenAsync(browser);
            var ready = await tools.InvokeAsync(ToolDisplayHelper.BrowserDoToolName, ("action", "click"), ("target", "#ready quiet"));
            Assert.DoesNotContain("Error", ready);
            var clickedAfter = double.Parse(await EvalAsync(browser, "String(window.__readyClickedAfter)"), CultureInfo.InvariantCulture);
            Assert.True(clickedAfter >= 700, $"#ready was clicked {clickedAfter} ms after the page became visible.");
        });

    [SkippableFact]
    public Task HiddenPageRendersOffscreenAtThePanelsSizeAndScale() =>
        RunWithBrowserAsync(async (window, browser, _) =>
        {
            var scale = window.RenderScaling;
            await OpenAsync(browser, ProbeUrl);
            var controller = browser.Controller!;
            var panel = new System.Drawing.Rectangle(0, 0, Scaled(880, scale), Scaled(640, scale));
            Assert.Equal(panel, controller.Bounds);
            await AssertViewportAsync(browser, 880, 640, scale);

            browser.BackgroundRenderingGrace = TimeSpan.FromMilliseconds(500);
            browser.SetControllerVisible(false);
            var held = await HeldCall.StartAsync(browser);
            AssertOffscreen(controller, panel.Width, panel.Height);
            await AssertViewportAsync(browser, 880, 640, scale);
            await AssertScreenshotAsync(browser, panel.Width, panel.Height);

            // The panel takes precedence, and hiding it again returns the page offscreen.
            browser.SetControllerVisible(true);
            Assert.Equal(panel, controller.Bounds);
            browser.SetControllerVisible(false);
            AssertOffscreen(controller, panel.Width, panel.Height);

            // A panel only laid out at a tiny size falls back to a desktop-sized viewport.
            browser.SetBounds(0, 0, 100, 80);
            AssertOffscreen(controller, Scaled(1280, scale), Scaled(800, scale));
            await AssertViewportAsync(browser, 1280, 800, scale);

            await held.CompleteAsync(1);
            await WaitUntilAsync(() => !controller.IsVisible, TimeSpan.FromSeconds(5),
                "The page kept rendering after its grace period.");
            Assert.Equal(new System.Drawing.Rectangle(0, 0, 100, 80), controller.Bounds);
            Assert.False(window.IsActive, "Background rendering activated the window.");
        });

    // A chat whose browser panel was never shown has no panel scale yet. Null is this machine's scale; 1.75 stands in
    // for a 175% monitor, both for Lumi and for WebView2, which renders at the monitor's scale by default.
    [SkippableTheory]
    [InlineData(null)]
    [InlineData(1.75)]
    public Task ChatNeverShownRendersADesktopViewportAtTheHostScale(double? hostScale) =>
        RunWithBrowserAsync(async (window, browser, _) =>
        {
            var scale = hostScale ?? window.RenderScaling;
            browser.HostScaleOverride = hostScale;
            var held = await HeldCall.StartAsync(browser);
            await OpenAsync(browser, ProbeUrl, forcedDeviceScale: hostScale);
            var controller = browser.Controller!;

            AssertOffscreen(controller, Scaled(1280, scale), Scaled(800, scale));
            await AssertViewportAsync(browser, 1280, 800, scale);
            await AssertScreenshotAsync(browser, Scaled(1280, scale), Scaled(800, scale));
            await held.CompleteAsync(1);
        }, layOutPanel: false);

    [SkippableFact]
    public Task PanelScaleHoldsOnAMonitorAtAnotherScale() =>
        RunWithBrowserAsync(async (_, browser, _) =>
        {
            // The panel was laid out at 100% while WebView2 would render at 175%.
            await OpenAsync(browser, ProbeUrl, forcedDeviceScale: 1.75);
            var controller = browser.Controller!;
            Assert.Equal(new System.Drawing.Rectangle(0, 0, 880, 640), controller.Bounds);
            await AssertViewportAsync(browser, 880, 640, 1);

            browser.BackgroundRenderingGrace = TimeSpan.FromMilliseconds(500);
            browser.SetControllerVisible(false);
            var held = await HeldCall.StartAsync(browser);
            AssertOffscreen(controller, 880, 640);
            await AssertViewportAsync(browser, 880, 640, 1);
            await AssertScreenshotAsync(browser, 880, 640);
            await held.CompleteAsync(1);
        }, panelScale: 1);

    [SkippableFact]
    public Task PromptLeftOpenInThePanelKeepsTheTabHiddenUntilItIsAnswered() =>
        RunWithBrowserAsync(async (window, browser, root) =>
        {
            await OpenSecurePageAsync(browser, root, "geo.html", GeolocationPage);
            using var tools = new ChatTools(browser);
            browser.BackgroundRenderingGrace = TimeSpan.FromMinutes(1);
            var controller = browser.Controller!;
            var webView = browser.WebView!;
            var owner = window.TryGetPlatformHandle()!.Handle;
            using var watch = new PromptWatch(owner, webView.BrowserProcessId);
            await ShowGeolocationPromptAsync(browser, owner);
            Assert.True(watch.Shows > 0, "The watch did not see the prompt being shown.");

            // The user switches to another chat without answering, and the agent keeps using the browser.
            browser.SetControllerVisible(false);
            watch.Reset();
            Assert.Equal("hidden", await tools.InvokeAsync(ToolDisplayHelper.BrowserJsToolName, ("script", VisibilityScript)));
            Assert.False(controller.IsVisible, "The tab rendered offscreen with the prompt open.");

            // A decision for the site made elsewhere doesn't close the prompt.
            await webView.Profile.SetPermissionStateAsync(
                CoreWebView2PermissionKind.Geolocation, SecureOrigin, CoreWebView2PermissionState.Deny);
            Assert.Equal("denied", await ReadGeolocationStateAsync(browser));
            Assert.Equal("hidden", await tools.InvokeAsync(ToolDisplayHelper.BrowserJsToolName, ("script", VisibilityScript)));
            Assert.False(controller.IsVisible, "The tab rendered offscreen with the prompt open.");
            Assert.Equal(0, watch.Shows);

            // Back in the chat, the prompt shows again and the user answers it. Its buttons can't be clicked in a
            // test, so closing it stands in for the answer, which the site's blocked state already records.
            browser.SetControllerVisible(true);
            var prompt = IntPtr.Zero;
            await WaitUntilAsync(() => (prompt = FindPromptWindows(owner, webView.BrowserProcessId).FirstOrDefault(IsWindowVisible)) != IntPtr.Zero,
                TimeSpan.FromSeconds(5), "The prompt did not show again in the panel.");
            Assert.True(PostMessage(prompt, WmClose, IntPtr.Zero, IntPtr.Zero));
            await WaitUntilAsync(() => FindPromptWindows(owner, webView.BrowserProcessId).Count == 0,
                TimeSpan.FromSeconds(5), "The prompt did not close.");
            Assert.Equal("denied", await ReadGeolocationStateAsync(browser));

            browser.SetControllerVisible(false);
            watch.Reset();
            Assert.Equal("visible", await tools.InvokeAsync(ToolDisplayHelper.BrowserJsToolName, ("script", VisibilityScript)));
            AssertOffscreen(controller, 880, 640, scale: window.RenderScaling);
            await Task.Delay(200);
            Assert.Equal(0, watch.Shows);
        });

    [SkippableFact]
    public Task NavigatingAwayFromAnUnansweredPromptLetsTheTabRenderOffscreen() =>
        RunWithBrowserAsync(async (window, browser, root) =>
        {
            await OpenSecurePageAsync(browser, root, "geo.html", GeolocationPage);
            using var tools = new ChatTools(browser);
            browser.BackgroundRenderingGrace = TimeSpan.FromMinutes(1);
            var controller = browser.Controller!;
            var processId = browser.WebView!.BrowserProcessId;
            var owner = window.TryGetPlatformHandle()!.Handle;
            using var watch = new PromptWatch(owner, processId);
            await ShowGeolocationPromptAsync(browser, owner);
            browser.SetControllerVisible(false);
            watch.Reset();

            // The prompt belongs to the document it was shown for.
            var opened = await tools.InvokeAsync(ToolDisplayHelper.BrowserOpenToolName, ("url", SecureOrigin + "/geo.html?next"));
            Assert.Contains("geolocation", opened);
            await WaitUntilAsync(() => FindPromptWindows(owner, processId).Count == 0, TimeSpan.FromSeconds(5),
                "The prompt outlived its document.");
            Assert.Equal("visible", await tools.InvokeAsync(ToolDisplayHelper.BrowserJsToolName, ("script", VisibilityScript)));
            AssertOffscreen(controller, 880, 640, scale: window.RenderScaling);
            await Task.Delay(200);
            Assert.Equal(0, watch.Shows);
        });

    [SkippableFact]
    public Task RequestHeldForAReplacedPageDoesNotKeepTheTabHidden() =>
        RunWithBrowserAsync(async (window, browser, root) =>
        {
            await OpenSecurePageAsync(browser, root, "geo.html", GeolocationPage);
            using var tools = new ChatTools(browser);
            browser.BackgroundRenderingGrace = TimeSpan.FromMinutes(1);
            var controller = browser.Controller!;
            var webView = browser.WebView!;
            var owner = window.TryGetPlatformHandle()!.Handle;
            using var watch = new PromptWatch(owner, webView.BrowserProcessId);
            var requests = 0;
            webView.PermissionRequested += (_, _) => requests++;

            // The chat isn't shown when the page asks for the location, and the agent then opens another page.
            browser.SetControllerVisible(false);
            Assert.Equal("asked", await tools.InvokeAsync(ToolDisplayHelper.BrowserJsToolName, ("script", "return ask();")));
            await WaitUntilAsync(() => requests > 0, TimeSpan.FromSeconds(5), "The page's request did not reach the browser.");
            Assert.Contains("geolocation", await tools.InvokeAsync(ToolDisplayHelper.BrowserOpenToolName, ("url", SecureOrigin + "/geo.html?next")));

            // Showing the chat releases the request, which the replaced page can no longer prompt for.
            browser.SetControllerVisible(true);
            await AssertStaysAsync(() => watch.Shows == 0, TimeSpan.FromSeconds(1), "A prompt showed for a replaced page.");

            browser.SetControllerVisible(false);
            Assert.Equal("visible", await tools.InvokeAsync(ToolDisplayHelper.BrowserJsToolName, ("script", VisibilityScript)));
            Assert.Same(controller, browser.Controller);
            AssertOffscreen(controller, 880, 640, scale: window.RenderScaling);
            await Task.Delay(200);
            Assert.Equal(0, watch.Shows);
        });

    [SkippableFact]
    public Task DismissedPromptKeepsTheTabHiddenUntilThePageReloads() =>
        RunWithBrowserAsync(async (window, browser, root) =>
        {
            await OpenSecurePageAsync(browser, root, "geo.html", GeolocationPage);
            using var tools = new ChatTools(browser);
            browser.BackgroundRenderingGrace = TimeSpan.FromMinutes(1);
            var controller = browser.Controller!;
            var owner = window.TryGetPlatformHandle()!.Handle;
            var prompt = await ShowGeolocationPromptAsync(browser, owner);

            // Closing the prompt leaves the permission undecided, as for a prompt WebView2 hasn't shown yet.
            Assert.True(PostMessage(prompt, WmClose, IntPtr.Zero, IntPtr.Zero));
            await WaitUntilAsync(async () => await EvalAsync(browser, "String(window.__geo)") == "error 1",
                TimeSpan.FromSeconds(5), "The page was not told the prompt was dismissed.");
            browser.SetControllerVisible(false);
            Assert.Equal("hidden", await tools.InvokeAsync(ToolDisplayHelper.BrowserJsToolName, ("script", VisibilityScript)));
            Assert.False(controller.IsVisible, "The tab rendered offscreen with its prompt undecided.");

            Assert.Contains("geolocation", await tools.InvokeAsync(ToolDisplayHelper.BrowserOpenToolName, ("url", SecureOrigin + "/geo.html")));
            Assert.Equal("visible", await tools.InvokeAsync(ToolDisplayHelper.BrowserJsToolName, ("script", VisibilityScript)));
        });

    [SkippableFact]
    public Task PermissionRequestsWaitUntilTheTabIsShownInThePanel() =>
        RunWithBrowserAsync(async (_, browser, root) =>
        {
            var requests = 0;
            await OpenSecurePageAsync(browser, root, "permission.html", "<html><body><p>permission</p></body></html>",
                webView =>
                    // Stands in for the user's answer to the prompt, applied once Lumi releases the request.
                    webView.PermissionRequested += (_, e) =>
                    {
                        requests++;
                        e.State = CoreWebView2PermissionState.Allow;
                    });
            var controller = browser.Controller!;
            browser.BackgroundRenderingGrace = TimeSpan.FromMilliseconds(500);

            // A request made while the panel is hidden stays pending while the page renders offscreen, after
            // rendering stops and during the next call.
            browser.SetControllerVisible(false);
            await browser.EvaluateAsync(
                "Notification.requestPermission().then(result => window.__permission = result); return 'requested';");
            Assert.Equal("pending", await ReadPermissionAsync(browser));
            var held = await HeldCall.StartAsync(browser);
            Assert.Equal("pending", await ReadPermissionAsync(browser));
            Assert.True(requests > 0, "The permission request did not reach the browser.");
            await held.CompleteAsync(1);
            await WaitUntilAsync(() => !controller.IsVisible, TimeSpan.FromSeconds(5),
                "The page kept rendering after its grace period.");
            Assert.Equal("pending", await ReadPermissionAsync(browser));
            held = await HeldCall.StartAsync(browser);
            Assert.Equal("pending", await ReadPermissionAsync(browser));

            // Showing the tab in the panel releases the request.
            browser.SetControllerVisible(true);
            var permission = await ReadPermissionAsync(browser);
            for (var shown = Stopwatch.StartNew(); permission == "pending" && shown.Elapsed < TimeSpan.FromSeconds(5);)
                permission = await ReadPermissionAsync(browser);
            Assert.Equal("granted", permission);
            await held.CompleteAsync(2);
        });

    [SkippableFact]
    public Task PhoneRechecksAPanelPromptWithoutShowingItOverAnotherChat() =>
        RunWithBrowserAsync(async (window, browser, root) =>
        {
            await OpenSecurePageAsync(browser, root, "geo.html", GeolocationPage);
            var owner = window.TryGetPlatformHandle()!.Handle;
            var prompt = await ShowGeolocationPromptAsync(browser, owner);
            var page = browser.WebView!;
            browser.SetControllerVisible(false);
            using var stop = new CancellationTokenSource();
            var state = new RemoteBrowserState();
            var hasFrame = false;
            Assert.True(browser.TryStartLiveView(new Chat(), new RemotePairedDevice { AllowLiveBrowser = true },
                (next, frame) => { state = next; hasFrame |= frame is not null; }, stop.Cancel, stop.Token, out var view));
            using var lease = view;
            Assert.Equal("desktop", state.Error);
            Assert.False(browser.Controller!.IsVisible);

            browser.SetControllerVisible(true);
            await page.Profile.SetPermissionStateAsync(
                CoreWebView2PermissionKind.Geolocation, SecureOrigin, CoreWebView2PermissionState.Deny);
            Assert.True(PostMessage(prompt, WmClose, IntPtr.Zero, IntPtr.Zero));
            await WaitUntilAsync(() => FindPromptWindows(owner, page.BrowserProcessId).Count == 0,
                TimeSpan.FromSeconds(5), "The prompt did not close.");
            Assert.Equal("denied", await ReadGeolocationStateAsync(browser));
            browser.SetControllerVisible(false);
            await WaitUntilAsync(() => hasFrame, TimeSpan.FromSeconds(10), "The answered prompt still blocked the phone.");
            Assert.Null(state.Error);
            Assert.True(IsOffscreen(browser.Controller));
        });

    [SkippableFact]
    public Task PhoneFollowsOnlyTheExistingPageAndRejectsInputAfterATabOrLayoutChange() =>
        RunWithBrowserAsync(async (_, browser, root) =>
        {
            await OpenSecurePageAsync(browser, root, "live.html", """
                <!doctype html><style>body{margin:0;background:#208040;height:3000px}
                button,input,select{width:100%;height:72px;display:block;box-sizing:border-box}</style>
                <button onclick="hits++;this.textContent='Done'">Change</button>
                <input id="query"><select id="mode"><option>One</option><option>Two</option></select>
                <input id="attach" type="file">
                <input id="arrival" type="date" value="2027-02-10" min="2027-02-01" max="2027-02-28"
                    onchange="window.pickedDate=this.value">
                <script>let hits=0</script>
                """);
            browser.SetControllerVisible(false);
            var tab = browser.ActiveTabId;
            var chat = new Chat();
            var status = new RemoteBrowserState();
            int drawn = 0;
            byte[]? image = null;
            using var stop = new CancellationTokenSource();
            var device = new RemotePairedDevice { DeviceId = "test", AllowLiveBrowser = true };
            Assert.True(browser.TryStartLiveView(chat, device, (next, bytes) =>
            {
                status = next;
                if (bytes is null) return;
                drawn = next.Epoch;
                image = bytes;
            }, stop.Cancel, stop.Token, out var lease));
            using var view = Assert.IsType<BrowserService.LiveView>(lease);
            Assert.False(browser.TryStartLiveView(chat, device, (_, _) => { }, stop.Cancel, stop.Token, out var second));
            Assert.Null(second);
            await view.HandleAsync(new RemoteBrowserInput { Action = "size", X = 400, Y = 720 });
            await Drawn();
            Assert.True(status.FitsDevice);
            Assert.Equal(tab, status.TabId);
            await AssertViewportAsync(browser, 400, 720, 1.75);
            using (var pixels = SKBitmap.Decode(image))
            {
                Assert.NotNull(pixels);
                Assert.True(pixels.Height > pixels.Width);
                Assert.InRange(pixels.GetPixel(pixels.Width / 2, pixels.Height / 2).Green, 118, 138);
            }

            var tap = Input("tap") with { X = 0.4, Y = 0.05 };
            await view.HandleAsync(tap with { Action = "comment" });
            var picked = Assert.IsType<RemoteBrowserSelection>(status.Selection);
            Assert.Contains("Change", picked.Quote);
            Assert.NotNull(browser.ResolveMobilePick(picked.Id, device)?.BrowserSource?.Selector);
            Assert.Null(browser.ResolveMobilePick(picked.Id, new RemotePairedDevice { AllowLiveBrowser = true }));
            await view.HandleAsync(tap with { Action = "comment", Dx = .25, Dy = .2 });
            Assert.NotNull(browser.ResolveMobilePick(status.Selection!.Id, device)?.BrowserSource?.CropBase64);
            Assert.Equal("0", await EvalAsync(browser, "hits"));
            await view.HandleAsync(tap);
            await view.HandleAsync(Input("tap") with { X = 0.4, Y = 0.15 });
            await view.HandleAsync(Input("text") with { Value = "hello שלום 🙂" });
            Assert.Equal("1", await EvalAsync(browser, "hits"));
            Assert.Equal("hello שלום 🙂", await EvalAsync(browser, "query.value"));
            await view.HandleAsync(Input("tap") with { X = 0.4, Y = 0.25 });
            Assert.Equal(["One", "Two"], status.Options!);
            await view.HandleAsync(Input("select") with { Value = "1" });
            Assert.Equal("1", await EvalAsync(browser, "mode.selectedIndex"));
            await browser.WebView!.ExecuteScriptAsync("""
                for (let i = 2; i < 250; ++i) mode.add(new Option('Country ' + i));
                """);
            await view.HandleAsync(Input("tap") with { X = 0.4, Y = 0.25 });
            Assert.Equal("Country 249", status.Options![^1]);
            await view.HandleAsync(Input("select") with { Value = "249" });
            Assert.Equal("249", await EvalAsync(browser, "mode.selectedIndex"));
            await browser.WebView.ExecuteScriptAsync("""
                for (let i = 0; i < 1200; ++i) mode.add(new Option('X'.repeat(120)));
                """);
            await view.HandleAsync(Input("tap") with { X = 0.4, Y = 0.25 });
            Assert.Empty(status.Options!);
            Assert.Null(status.Error);
            Assert.Equal("249", await EvalAsync(browser, "mode.selectedIndex"));
            await view.HandleAsync(Input("tap") with { X = 0.4, Y = 0.45 });
            Assert.Equal(new RemoteBrowserDate(new DateOnly(2027, 2, 10), new DateOnly(2027, 2, 1),
                new DateOnly(2027, 2, 28)), status.Date);
            await view.HandleAsync(Input("date") with { Value = "2027-02-20" });
            Assert.Null(status.Date);
            Assert.Equal("2027-02-20", await EvalAsync(browser, "window.pickedDate"));
            await view.HandleAsync(Input("tap") with { X = 0.1, Y = 0.33 });
            await WaitUntilAsync(() => status.FileField.HasValue, TimeSpan.FromSeconds(5), "No file selection was requested.");
            var field = status.FileField!.Value;
            var path = Path.Combine(root, "selection.txt");
            await File.WriteAllTextAsync(path, "Test upload");
            await view.HandleAsync(Input("picking"));
            await view.HandleAsync(Input("picked"));
            await Drawn();
            Assert.Equal(field, status.FileField);
            Assert.Null(view.UploadLifetime(Guid.NewGuid()));
            Assert.Equal(stop.Token, view.UploadLifetime(field));
            Assert.False(await view.AttachFileAsync(Guid.NewGuid(), path));
            Assert.True(await view.AttachFileAsync(field, path));
            Assert.Null(view.UploadLifetime(field));
            Assert.Equal("selection.txt", await EvalAsync(browser, "attach.files[0].name"));
            browser.SetControllerVisible(true);
            await Drawn();
            Assert.False(status.FitsDevice);
            await view.HandleAsync(tap);
            Assert.Equal("1", await EvalAsync(browser, "hits"));
            await view.HandleAsync(Input("scroll") with { X = .5, Y = .7, Dy = .4 });
            for (var i = 0; i < 100 && await EvalAsync(browser, "scrollY") == "0"; i++)
                await Task.Delay(20);
            Assert.NotEqual("0", await EvalAsync(browser, "scrollY"));

            chat.IsRunning = true;
            var held = await HeldCall.StartAsync(browser);
            await view.HandleAsync(Input("take"));
            Assert.True(status.TakingControl);
            await held.CompleteAsync(1);
            await Drawn();
            Assert.True(status.InControl);
            var attempted = false;
            var waitingTool = browser.KeepRenderingDuringAsync(() => Task.FromResult(attempted = true));
            Assert.False(waitingTool.IsCompleted);
            await view.HandleAsync(Input("release"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => waitingTool);
            Assert.False(attempted);
            Assert.True(status.Watching);
            chat.IsRunning = false;
            await Drawn();

            await view.HandleAsync(Input("new"));
            await Drawn();
            Assert.NotEqual(tab, status.TabId);
            var otherTab = status.TabId;
            await view.HandleAsync(tap);
            await view.HandleAsync(Input("switch") with { Value = tab });
            await Drawn();
            Assert.Equal(tab, browser.ActiveTabId);
            Assert.Equal("1", await EvalAsync(browser, "hits"));
            var folder = Directory.CreateDirectory(Path.Combine(root, "download")).FullName;
            var page = browser.WebView!;
            page.Profile.DefaultDownloadFolderPath = folder;
            CoreWebView2Deferral? deferred = null;
            CoreWebView2DownloadOperation? operation = null;
            page.DownloadStarting += (_, args) =>
            {
                deferred = args.GetDeferral();
                operation = args.DownloadOperation;
            };
            try
            {
                await page.ExecuteScriptAsync("""
                    {const link=document.createElement('a');link.download='live.txt';
                      link.href=URL.createObjectURL(new Blob(['test download'])); link.click();}
                    """);
                await WaitUntilAsync(() => deferred is not null, TimeSpan.FromSeconds(5), "No download started.");
                await view.HandleAsync(Input("switch") with { Value = otherTab });
                await Drawn();
            }
            finally { deferred?.Complete(); }
            await WaitUntilAsync(() => operation?.State == CoreWebView2DownloadState.Completed,
                TimeSpan.FromSeconds(10), "The background download did not finish.");
            Assert.Null(status.Download);
            await view.HandleAsync(Input("switch") with { Value = tab });
            await Drawn();
            await WaitUntilAsync(() => status.Download is not null, TimeSpan.FromSeconds(10), "The completed download was not offered.");
            Assert.Null(view.GetDownload(Guid.NewGuid()));
            var file = view.GetDownload(status.Download!.Id);
            Assert.NotNull(file);
            Assert.Equal("test download", await File.ReadAllTextAsync(file.Value.Path));
            await view.HandleAsync(Input("picking"));
            await view.HandleAsync(Input("picked"));
            await Drawn();
            Assert.NotNull(status.Download);
            await view.HandleAsync(Input("dismiss-file"));
            Assert.Null(status.Download);
            browser.SetControllerVisible(false);
            browser.EndBackgroundRenderingTail();
            browser.EndLiveView();
            Assert.True(stop.IsCancellationRequested);
            Assert.False(browser.HasLiveView);
            Assert.False(browser.Controller!.IsVisible);

            RemoteBrowserInput Input(string kind) => new() { Action = kind, TabId = status.TabId, Epoch = status.Epoch };
            async Task Drawn()
            {
                for (var i = 0; i < 500 && (drawn == 0 || drawn != status.Epoch || status.IsLoading); i++)
                    await Task.Delay(20);
                Assert.True(drawn == status.Epoch && drawn != 0 && !status.IsLoading, $"Frame {drawn}, state {status}.");
            }
        });

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PairedDeviceStartsOnDemandAndReleasesTheHiddenTabOnDismissOrRevocation(bool desktop) =>
        RunWithBrowserAsync(async (window, _, root) =>
        {
            using var port = new TcpListener(IPAddress.Loopback, 0);
            port.Start();
            var freePort = ((IPEndPoint)port.LocalEndpoint).Port;
            port.Stop();
            var chat = new Chat { Title = "Browser", Messages = [new() { Role = "user", Content = "Sample" }] };
            var other = new Chat { Title = "Leave me open", Messages = [new() { Role = "user", Content = "Other" }] };
            var data = new AppData { Chats = [chat, other], Settings = new UserSettings
            {
                RemoteAccessPort = freePort, RemoteAccessEnabled = true, AutoSaveChats = false, EnableMemoryAutoSave = false
            }};
            var store = new DataStore(data, Path.Combine(root, "skills"));
            using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(), initializeCopilotOnStartup: false);
            Assert.True(await main.OpenChatByIdAsync(chat.Id));
            var owner = main.ChatVM;
            var browser = owner.GetOrCreateBrowserService(chat.Id);
            browser.SetParentHwnd(window.TryGetPlatformHandle()!.Handle);
            await OpenSecurePageAsync(browser, root, "phone.html", """
                <title>Shared page</title><body style="background:#204080">
                <input type="file" style="position:fixed;inset:0;width:100%;height:100%">
                <input id="note" value="Replace this" style="position:fixed;left:0;top:0;width:100%;height:20%">
                """);
            var initialTab = browser.ActiveTabId;
            Assert.True(await main.OpenChatByIdAsync(other.Id));
            await using var server = new LumiRemoteServer(store, main, () => new HashSet<IPAddress>());
            server.Start();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var client = new LumiRemoteClient("browser-test", desktop ? "Test laptop" : "Test phone") { IsDesktop = desktop };
            await using var shell = new MobileShellViewModel(client, store: new MobileSettingsStore(Path.Combine(root, "phone")));
            var url = $"http://127.0.0.1:{server.Port}";
            Assert.Contains(RemoteProtocol.Capabilities.LiveBrowserV1, (await client.HelloAsync(url, deadline.Token))!.Capabilities);
            var code = desktop ? server.BeginComputerPairing() : server.BeginPairing();
            Assert.True((await client.PairAsync(url, code, deadline.Token)).Ok);
            var device = Assert.Single(store.SnapshotRemotePairedDevices());
            if (desktop)
            {
                Assert.False(device.AllowLiveBrowser);
                Assert.True(await server.SetBrowserAccessAsync(device.DeviceId, device.PairedAt, true));
            }
            shell.Chat.Reset(chat.Id, chat.Title);
            shell.Chat.ApplyStatus(RemoteProjector.BuildStatus(store, owner, chat));
            Assert.True(shell.Chat.HasBrowser);
            Assert.Null(shell.Chat.LiveBrowser);
            Assert.False(browser.HasLiveView);
            Assert.False(browser.Controller!.IsVisible);
            shell.Chat.OpenLiveBrowserCommand.Execute(null);
            var phone = Assert.IsType<LiveBrowserViewModel>(shell.Chat.LiveBrowser);
            await WaitUntilAsync(() => phone.HasPicture || phone.HasError, TimeSpan.FromSeconds(15), "No first frame.");
            Assert.True(phone.HasPicture, phone.Error);
            Assert.True(browser.HasLiveView);
            Assert.Equal(initialTab, phone.State.TabId);
            Assert.Equal("Shared page", Assert.Single(phone.State.Tabs).Title);
            if (desktop)
            {
                // A drag can focus the first field without a preceding click. Paste needs that field's type.
                var live = Assert.IsType<BrowserService.LiveView>(browser.GetLiveView(Assert.Single(store.SnapshotRemotePairedDevices())));
                var drag = new RemoteBrowserInput { TabId = initialTab, Epoch = phone.State.Epoch, Y = .1 };
                await live.HandleAsync(drag with { Action = "down", X = .001 });
                await live.HandleAsync(drag with { Action = "move", X = .5 });
                await live.HandleAsync(drag with { Action = "up", X = .5 });
                Assert.Equal("note", await EvalAsync(browser, "document.activeElement.id"));
                await WaitUntilAsync(() => phone.State.Editor == "text", TimeSpan.FromSeconds(3), "Paste did not become available after a drag.");
            }
            await browser.WebView!.ExecuteScriptAsync("""document.title = 'Trip planner ' + 'details '.repeat(30)""");
            await WaitUntilAsync(() => phone.State.Tabs[0].Title.StartsWith("Trip planner", StringComparison.Ordinal),
                TimeSpan.FromSeconds(5), "The phone did not receive the updated title.");
            var title = phone.State.Tabs[0].Title;
            Assert.EndsWith("…", title);
            Assert.DoesNotContain('\n', title);
            Assert.True(phone.HasPicture);
            Assert.Same(other, main.ChatVM.CurrentChat);
            phone.NewTabCommand.Execute(null);
            await WaitUntilAsync(() => phone.State.Tabs.Length == 2 && phone.HasPicture,
                TimeSpan.FromSeconds(10), "New tab did not render.");
            phone.ActivateTabCommand.Execute(phone.State.Tabs.Single(t => t.Id == initialTab));
            await WaitUntilAsync(() => phone.State.TabId == initialTab && phone.HasPicture,
                TimeSpan.FromSeconds(10), "Switch did not return to the original WebView2.");
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
            http.DefaultRequestHeaders.Add(RemoteProtocol.DeviceTokenHeader, client.Token);
            var profile = browser.WebView!.Profile;
            var originalFolder = profile.DefaultDownloadFolderPath;
            string download;
            try
            {
                profile.DefaultDownloadFolderPath = Directory.CreateDirectory(Path.Combine(root, "shared")).FullName;
                await browser.WebView.ExecuteScriptAsync("""
                    {const link=document.createElement('a');link.download='phone.txt';
                     link.href=URL.createObjectURL(new Blob(['from the PC']));link.click();}
                    """);
                await WaitUntilAsync(() => phone.State.Download is not null, TimeSpan.FromSeconds(12),
                    "The browser did not offer its completed file to the phone.");
                var item = phone.State.Download!;
                Assert.Equal(11, item.Length);
                download = $"{url}{RemoteProtocol.Routes.BrowserDownload}?chatId={chat.Id}&id={item.Id}";
                using var response = await http.GetAsync(download, deadline.Token);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Null(response.Content.Headers.ContentDisposition);
                Assert.Equal("from the PC", await response.Content.ReadAsStringAsync(deadline.Token));
                using var wrongChat = await http.GetAsync(download.Replace(chat.Id.ToString(), other.Id.ToString()), deadline.Token);
                Assert.Equal(HttpStatusCode.NotFound, wrongChat.StatusCode);
            }
            finally { profile.DefaultDownloadFolderPath = originalFolder; }
            phone.CloseCommand.Execute(null);
            Assert.Null(phone.Picture);
            await WaitUntilAsync(() => !browser.HasLiveView && !browser.Controller.IsVisible,
                TimeSpan.FromSeconds(5), "The closed phone kept rendering.");
            Assert.Equal(initialTab, browser.ActiveTabId);
            using var ended = await http.GetAsync(download, deadline.Token);
            Assert.Equal(HttpStatusCode.NotFound, ended.StatusCode);

            Assert.True(await server.SetBrowserAccessAsync(device.DeviceId, device.PairedAt, false));
            shell.Chat.OpenLiveBrowserCommand.Execute(null);
            phone = Assert.IsType<LiveBrowserViewModel>(shell.Chat.LiveBrowser);
            await WaitUntilAsync(() => phone.HasError, TimeSpan.FromSeconds(5), "Missing browser consent was not explained.");
            Assert.Contains("Settings", phone.Error);
            Assert.False(browser.HasLiveView);
            Assert.True(await server.SetBrowserAccessAsync(device.DeviceId, device.PairedAt, true));
            phone.RetryCommand.Execute(null);
            await WaitUntilAsync(() => phone.HasPicture, TimeSpan.FromSeconds(10), "No frame on reopen.");
            var open = browser.GetLiveView(Assert.Single(store.SnapshotRemotePairedDevices()));
            Assert.NotNull(open);
            async Task<Guid> RequestFileAsync()
            {
                await open.HandleAsync(new RemoteBrowserInput { Action = "tap", TabId = initialTab,
                    Epoch = phone.State.Epoch, X = 0.5, Y = 0.5 });
                await WaitUntilAsync(() => phone.State.FileField.HasValue, TimeSpan.FromSeconds(5), "No pending file.");
                return phone.State.FileField!.Value;
            }
            var field = await RequestFileAsync();
            using var upload = new HttpRequestMessage(HttpMethod.Post,
                $"{url}{RemoteProtocol.Routes.Upload}?chatId={chat.Id}&browserField={field}")
            {
                Content = new ByteArrayContent("picked by phone"u8.ToArray())
            };
            upload.Headers.Add(RemoteProtocol.UploadFileNameHeader,
                Convert.ToBase64String(Encoding.UTF8.GetBytes(@"folder\Résumé 2027.PDF")));
            using var uploaded = await http.SendAsync(upload, deadline.Token);
            Assert.Equal(HttpStatusCode.OK, uploaded.StatusCode);
            await WaitUntilAsync(() => phone.State.FileField is null, TimeSpan.FromSeconds(5), "The upload did not finish.");
            Assert.Equal("Résumé 2027.PDF", await EvalAsync(browser, "document.querySelector('input').files[0].name"));
            Assert.Equal("picked by phone", await browser.EvaluateAsync("return document.querySelector('input').files[0].text();"));

            var uploading = open.UploadLifetime(await RequestFileAsync());
            Assert.NotNull(uploading);
            Assert.True(await server.SetBrowserAccessAsync(device.DeviceId, device.PairedAt, false));
            Assert.True(uploading.Value.IsCancellationRequested);
            await WaitUntilAsync(() => !browser.HasLiveView && !phone.HasPicture && phone.HasError,
                TimeSpan.FromSeconds(5), "Revocation left an active view.");
            Assert.Same(other, main.ChatVM.CurrentChat);
        });

    private async Task RunWithBrowserAsync(
        Func<Window, BrowserService, string, Task> test, bool layOutPanel = true, double? panelScale = null)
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
            IClassicDesktopStyleApplicationLifetime? lifetime = null;
            Window? mainWindow = null;
            try
            {
                window = new Window
                {
                    Title = "Lumi isolated background rendering test", Width = 900, Height = 700,
                    ShowActivated = false, ShowInTaskbar = false
                };
                window.Show();
                browser = new BrowserService(Path.Combine(root, "profile"));
                if (layOutPanel)
                {
                    var scale = panelScale ?? window.RenderScaling;
                    browser.SetParentHwnd(window.TryGetPlatformHandle()!.Handle);
                    browser.SyncRasterizationScale(scale);
                    browser.SetBounds(0, 0, Scaled(880, scale), Scaled(640, scale));
                    browser.SetControllerVisible(true);
                }
                else
                {
                    // The browser of a chat that was never shown falls back to the main window.
                    lifetime = Assert.IsAssignableFrom<IClassicDesktopStyleApplicationLifetime>(
                        Application.Current!.ApplicationLifetime);
                    mainWindow = lifetime.MainWindow;
                    lifetime.MainWindow = window;
                }
                await test(window, browser, root);
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                if (browser is not null) await browser.DisposeAsync();
                if (lifetime is not null) lifetime.MainWindow = mainWindow;
                window?.Close();
            }
        }, timeout.Token);

        try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static int Scaled(int value, double scale) => (int)Math.Round(value * scale);

    private static async Task OpenAsync(BrowserService browser, string url, double? forcedDeviceScale = null)
    {
        if (forcedDeviceScale is not { } scale)
        {
            await browser.OpenAndSnapshotAsync(url);
            return;
        }
        // WebView2 reads its browser arguments when the first page creates its environment.
        const string arguments = "WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS";
        var previous = Environment.GetEnvironmentVariable(arguments);
        var forced = "--force-device-scale-factor=" + scale.ToString(CultureInfo.InvariantCulture);
        Environment.SetEnvironmentVariable(arguments, string.IsNullOrEmpty(previous) ? forced : previous + " " + forced);
        try { await browser.OpenAndSnapshotAsync(url); }
        finally { Environment.SetEnvironmentVariable(arguments, previous); }
    }

    // Permissions need a secure context, which a data: URL is not.
    private static async Task OpenSecurePageAsync(BrowserService browser, string root, string file, string html,
        Action<CoreWebView2>? beforeLoad = null)
    {
        var site = Directory.CreateDirectory(Path.Combine(root, "site")).FullName;
        await File.WriteAllTextAsync(Path.Combine(site, file), html);
        await browser.OpenAndSnapshotAsync("data:text/html;charset=utf-8," + Uri.EscapeDataString("<p>start</p>"));
        var webView = browser.WebView!;
        webView.SetVirtualHostNameToFolderMapping(SecureHost, site, CoreWebView2HostResourceAccessKind.Deny);
        beforeLoad?.Invoke(webView);
        await browser.OpenAndSnapshotAsync($"{SecureOrigin}/{file}");
    }

    // Asks for the location with the tab shown in the panel; WebView2's prompt is left unanswered.
    private static async Task<IntPtr> ShowGeolocationPromptAsync(BrowserService browser, IntPtr owner)
    {
        Assert.Equal("asked", await EvalAsync(browser, "ask()"));
        var processId = browser.WebView!.BrowserProcessId;
        var prompt = IntPtr.Zero;
        for (var elapsed = Stopwatch.StartNew(); prompt == IntPtr.Zero && elapsed.Elapsed < TimeSpan.FromSeconds(5);)
        {
            await Task.Delay(50);
            prompt = FindPromptWindows(owner, processId).FirstOrDefault(IsWindowVisible);
        }
        Skip.If(prompt == IntPtr.Zero, "WebView2 showed no permission prompt in this session.");
        return prompt;
    }

    // Lets the page stop rendering, as when the chat's last browser call was a while ago.
    private static async Task SettleHiddenAsync(BrowserService browser)
    {
        var grace = browser.BackgroundRenderingGrace;
        browser.BackgroundRenderingGrace = TimeSpan.FromMilliseconds(100);
        try
        {
            await Task.Run(() => browser.KeepRenderingDuringAsync(() => Task.FromResult(0), waitForFrame: false));
            await WaitUntilAsync(async () => !browser.Controller!.IsVisible &&
                    await EvalAsync(browser, "document.visibilityState") == "hidden",
                TimeSpan.FromSeconds(10), "The page kept rendering after its grace period.");
        }
        finally
        {
            browser.BackgroundRenderingGrace = grace;
        }
    }

    private static async Task<long> MeasureCallStartAsync(BrowserService browser)
    {
        var elapsed = Stopwatch.StartNew();
        return await Task.Run(() => browser.KeepRenderingDuringAsync(() => Task.FromResult(elapsed.ElapsedMilliseconds)));
    }

    private static bool IsOffscreen(CoreWebView2Controller controller) =>
        controller.IsVisible && controller.Bounds.Right <= 0;

    private static bool IsGracePeriodRunning(BrowserService browser) =>
        RenderingTimerField.GetValue(browser) is DispatcherTimer { IsEnabled: true };

    // Native controller bounds, in physical pixels.
    private static void AssertOffscreen(CoreWebView2Controller controller, int width, int height, double scale = 1)
    {
        Assert.True(controller.IsVisible, "The page is not rendering.");
        var bounds = controller.Bounds;
        Assert.True(bounds.Right <= 0, $"Background bounds {bounds} overlap the client area.");
        Assert.Equal((Scaled(width, scale), Scaled(height, scale)), (bounds.Width, bounds.Height));
    }

    // CSS pixels and the device pixel ratio, as the page lays itself out.
    private static async Task AssertViewportAsync(BrowserService browser, int width, int height, double ratio)
    {
        for (var elapsed = Stopwatch.StartNew(); ; await Task.Delay(50))
        {
            var viewport = await EvalAsync(browser, "JSON.stringify([innerWidth, innerHeight, devicePixelRatio])");
            var values = JsonSerializer.Deserialize<double[]>(viewport)!;
            if (Math.Abs(values[0] - width) <= 1 && Math.Abs(values[1] - height) <= 1 && Math.Abs(values[2] - ratio) <= 0.01)
                return;
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(5),
                $"Expected a {width}x{height} CSS viewport at device pixel ratio {ratio}, got [width, height, ratio] {viewport}.");
        }
    }

    // Decoded screenshot pixels: the physical viewport, fitted to the screenshot tool's size limit.
    private static async Task AssertScreenshotAsync(BrowserService browser, int physicalWidth, int physicalHeight)
    {
        var screenshot = await browser.CaptureScreenshotAsync();
        var fit = Math.Min(1.0, (double)BrowserService.MaxScreenshotDimension / Math.Max(physicalWidth, physicalHeight));
        using var bitmap = SKBitmap.Decode(screenshot.PngBytes);
        Assert.Equal((screenshot.Width, screenshot.Height), (bitmap.Width, bitmap.Height));
        Assert.InRange(bitmap.Width, Scaled(physicalWidth, fit) - 2, Scaled(physicalWidth, fit) + 2);
        Assert.InRange(bitmap.Height, Scaled(physicalHeight, fit) - 2, Scaled(physicalHeight, fit) + 2);
        var center = bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
        Assert.True(Math.Abs(center.Red - 32) <= 10 && Math.Abs(center.Green - 160) <= 10 && Math.Abs(center.Blue - 96) <= 10,
            $"The screenshot shows {center} rather than the page.");
    }

    // Reads the page directly, without a browser call: script runs in hidden pages too.
    private static async Task<string> EvalAsync(BrowserService browser, string expression)
    {
        using var result = JsonDocument.Parse(await browser.WebView!.ExecuteScriptAsync(expression));
        return result.RootElement.ValueKind == JsonValueKind.String ? result.RootElement.GetString()! : result.RootElement.GetRawText();
    }

    private static async Task<string> ReadPermissionAsync(BrowserService browser)
    {
        // Lets a released request reach the page before reading its answer.
        await Task.Delay(500);
        return await browser.EvaluateAsync("return window.__permission ?? 'pending';");
    }

    private static Task<string> ReadGeolocationStateAsync(BrowserService browser) =>
        browser.EvaluateAsync("return (await navigator.permissions.query({name: 'geolocation'})).state;");

    private static Task<T> OnUiAsync<T>(Func<Task<T>> func)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            try { completion.TrySetResult(await func()); }
            catch (Exception ex) { completion.TrySetException(ex); }
        });
        return completion.Task;
    }

    private static Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, string message) =>
        WaitUntilAsync(() => Task.FromResult(condition()), timeout, message);

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout, string message)
    {
        for (var elapsed = Stopwatch.StartNew(); !await condition(); await Task.Delay(20))
            Assert.True(elapsed.Elapsed < timeout, message);
    }

    private static async Task AssertStaysAsync(Func<bool> condition, TimeSpan duration, string message)
    {
        for (var elapsed = Stopwatch.StartNew(); elapsed.Elapsed < duration; await Task.Delay(20))
            Assert.True(condition(), $"{message} ({elapsed.ElapsedMilliseconds} ms)");
        Assert.True(condition(), message);
    }

    // A browser call of the chat, made from a tool thread like the agent's, in flight until the test completes it.
    private sealed class HeldCall
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<int> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task<int> _call;

        private HeldCall(BrowserService browser) =>
            _call = Task.Run(() => browser.KeepRenderingDuringAsync(() =>
            {
                _entered.TrySetResult();
                return _result.Task;
            }, waitForFrame: false));

        public static async Task<HeldCall> StartAsync(BrowserService browser)
        {
            var call = new HeldCall(browser);
            await call._entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return call;
        }

        public Task<int> CompleteAsync(int result)
        {
            _result.TrySetResult(result);
            return _call.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    // The chat's browser tools, as the agent calls them.
    private sealed class ChatTools : IDisposable
    {
        private readonly ChatViewModel _viewModel;
        private readonly ConcurrentDictionary<Guid, BrowserService> _browsers;
        private readonly Guid _chatId = Guid.NewGuid();
        private readonly Dictionary<string, AIFunction> _tools;

        public ChatTools(BrowserService browser)
        {
            _viewModel = new ChatViewModel(new DataStore(new AppData
            {
                Settings = new UserSettings { AutoSaveChats = false, EnableMemoryAutoSave = false }
            }), TestCopilot.Shared);
            _browsers = (ConcurrentDictionary<Guid, BrowserService>)typeof(ChatViewModel)
                .GetField("_chatBrowserServices", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(_viewModel)!;
            _browsers[_chatId] = browser;
            var tools = (List<AIFunction>)typeof(ChatViewModel)
                .GetMethod("BuildBrowserTools", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(_viewModel, [_chatId])!;
            _tools = tools.ToDictionary(tool => tool.Name);
        }

        public Task<string> InvokeAsync(string name, params (string Name, object? Value)[] arguments) =>
            Task.Run(async () =>
            {
                var values = new AIFunctionArguments();
                foreach (var (key, value) in arguments)
                    values[key] = value;
                try
                {
                    var result = await _tools[name].InvokeAsync(values);
                    return result is JsonElement { ValueKind: JsonValueKind.String } text ? text.GetString()! : result?.ToString() ?? "";
                }
                catch (Exception ex)
                {
                    return $"{ex.GetType().Name}: {ex.Message}";
                }
            });

        public void Dispose()
        {
            // The test owns the browser and disposes it after the chat.
            _browsers.TryRemove(_chatId, out _);
            _viewModel.Dispose();
        }
    }

    // Counts the prompt windows shown from now on: WebView2's prompts are top-level windows of the browser process,
    // owned by the window hosting the page.
    private sealed class PromptWatch : IDisposable
    {
        private readonly IntPtr _owner;
        private readonly uint _processId;
        private readonly WinEventProc _callback; // Referenced while hooked, so it isn't collected.
        private readonly IntPtr _hook;

        public PromptWatch(IntPtr owner, uint processId)
        {
            _owner = owner;
            _processId = processId;
            _callback = OnWinEvent;
            // Out of context: the UI thread's message loop delivers the events.
            _hook = SetWinEventHook(EventObjectShow, EventObjectShow, IntPtr.Zero, _callback, processId, 0, 0);
            Assert.NotEqual(IntPtr.Zero, _hook);
        }

        public int Shows { get; private set; }

        public void Reset() => Shows = 0;

        private void OnWinEvent(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint thread, uint time)
        {
            if (objectId == ObjectIdWindow && IsPromptWindow(window, _owner, _processId))
                Shows++;
        }

        public void Dispose() => UnhookWinEvent(_hook);
    }

    private static List<IntPtr> FindPromptWindows(IntPtr owner, uint processId)
    {
        var windows = new List<IntPtr>();
        EnumWindows((window, _) =>
        {
            if (IsPromptWindow(window, owner, processId))
                windows.Add(window);
            return true;
        }, IntPtr.Zero);
        return windows;
    }

    private static bool IsPromptWindow(IntPtr window, IntPtr owner, uint processId)
    {
        if (GetWindow(window, GetWindowOwner) != owner ||
            GetWindowThreadProcessId(window, out var windowProcessId) == 0 || windowProcessId != processId)
            return false;
        var className = new StringBuilder(64);
        return GetClassName(window, className, className.Capacity) > 0 && className.ToString() == "Chrome_WidgetWin_1";
    }

    private const uint GetWindowOwner = 4;
    private const uint WmClose = 0x0010;
    private const uint EventObjectShow = 0x8002;
    private const int ObjectIdWindow = 0;

    private delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);

    private delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint thread, uint time);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint command);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder className, int maxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module, WinEventProc callback,
        uint processId, uint threadId, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(IntPtr hook);
}
#endif
