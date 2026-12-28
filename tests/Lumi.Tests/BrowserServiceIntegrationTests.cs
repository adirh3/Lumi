#if WINDOWS
using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using Lumi.Views;
using Microsoft.Web.WebView2.Core;
using Xunit;
using Xunit.Abstractions;

namespace Lumi.Tests;

[Collection(nameof(NativeWindowTestSession))]
public sealed class BrowserServiceIntegrationTests(ITestOutputHelper output, NativeWindowTestSession session)
{
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrimaryCloseOnlyReparentsBrowsersToSurvivingWindows(bool hasSecondaryWindow)
    {
        Skip.IfNot(Environment.UserInteractive, "Real WebView2 requires an interactive Windows desktop.");
        try
        {
            CoreWebView2Environment.GetAvailableBrowserVersionString();
        }
        catch (WebView2RuntimeNotFoundException)
        {
            Skip.If(true, "WebView2 runtime is not installed.");
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await session.RunAsync(async () =>
        {
            var app = Assert.IsAssignableFrom<App>(Application.Current);
            var desktop = Assert.IsAssignableFrom<IClassicDesktopStyleApplicationLifetime>(app.ApplicationLifetime);
            var previousMainWindow = desktop.MainWindow;
            var storeField = typeof(App).GetField("_chatSessionStore", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var previousStore = storeField.GetValue(app);
            var data = new DataStore(new AppData
            {
                Settings = new UserSettings { AutoSaveChats = false, EnableMemoryAutoSave = false }
            });
            using var registry = new ChatSurfaceRegistry();
            using var store = new ChatSessionStore(data, TestCopilot.Shared, registry);
            var surface = store.AcquireDraft(null);
            var browsers = new[]
            {
                surface.GetOrCreateBrowserService(Guid.NewGuid()),
                surface.GetOrCreateBrowserService(Guid.NewGuid())
            };
            var main = new MainWindow { IsPrimaryWindow = true, Title = "Lumi isolated primary close", Width = 900, Height = 700 };
            var secondary = hasSecondaryWindow
                ? new MainWindow { IsPrimaryWindow = false, Title = "Lumi isolated surviving main", Width = 900, Height = 700 }
                : null;
            var detached = new[]
            {
                new ChatWindow { Title = "Lumi isolated first cascade close", Width = 800, Height = 600 },
                new ChatWindow { Title = "Lumi isolated second cascade close", Width = 800, Height = 600 }
            };
            desktop.MainWindow = main;
            storeField.SetValue(app, store);
            main.Show();
            secondary?.Show();
            foreach (var window in detached)
            {
                window.Closing += (_, args) => app.PrepareForWindowClosing(window, args);
                window.Show();
            }
            var closeObservers = new EventHandler<WindowClosingEventArgs>?[browsers.Length];
            try
            {
                var parents = detached.Select(window => window.TryGetPlatformHandle()!.Handle).ToArray();
                var controllers = new CoreWebView2Controller[browsers.Length];
                var nativeWindows = new IntPtr[browsers.Length];
                var observedParents = new IntPtr[browsers.Length];
                var observedVisibility = new bool[browsers.Length];
                for (var index = 0; index < browsers.Length; index++)
                {
                    var browser = browsers[index];
                    browser.SetBounds(0, 0, 760, 540);
                    browser.SetControllerVisible(true);
                    await browser.InitializeAsync(parents[index]);
                    Assert.Equal("retained", await browser.EvaluateAsync(
                        "document.body.innerHTML = '<input id=\"retained\" value=\"retained\">'; return document.getElementById('retained').value;"));
                    controllers[index] = browser.Controller!;
                    nativeWindows[index] = Assert.Single(GetBrowserWindows(parents[index]));
                    var capturedIndex = index;
                    closeObservers[index] = (_, _) =>
                    {
                        observedParents[capturedIndex] = controllers[capturedIndex].ParentWindow;
                        observedVisibility[capturedIndex] = controllers[capturedIndex].IsVisible;
                    };
                    detached[index].Closing += closeObservers[index];
                }
                var survivingParent = secondary?.TryGetPlatformHandle()!.Handle ?? IntPtr.Zero;

                main.Close();

                Assert.DoesNotContain(main, desktop.Windows);
                Assert.All(detached, window => Assert.DoesNotContain(window, desktop.Windows));
                for (var index = 0; index < browsers.Length; index++)
                {
                    Assert.Equal(hasSecondaryWindow ? survivingParent : parents[index], observedParents[index]);
                    Assert.Equal(!hasSecondaryWindow, observedVisibility[index]);
                    if (hasSecondaryWindow)
                    {
                        Assert.Same(controllers[index], browsers[index].Controller);
                        Assert.Equal(survivingParent, controllers[index].ParentWindow);
                        Assert.Contains(nativeWindows[index], GetBrowserWindows(survivingParent));
                        browsers[index].SetControllerVisible(true);
                        Assert.Equal("retained", await browsers[index].EvaluateAsync(
                            "return document.getElementById('retained').value;"));
                    }
                }
                if (secondary is not null)
                    Assert.Contains(secondary, desktop.Windows);
            }
            finally
            {
                desktop.MainWindow = previousMainWindow;
                storeField.SetValue(app, previousStore);
                for (var index = 0; index < detached.Length; index++)
                    detached[index].Closing -= closeObservers[index];
                foreach (var browser in browsers)
                    await browser.DisposeAsync();
                foreach (var window in detached)
                    window.Close();
                main.Close();
                secondary?.Close();
            }
        }, timeout.Token);
    }

    [SkippableFact]
    public async Task DetachedCloseDoesNotInterfereWithAnotherBrowsersNewTab()
    {
        Skip.IfNot(Environment.UserInteractive, "Real WebView2 requires an interactive Windows desktop.");
        try
        {
            CoreWebView2Environment.GetAvailableBrowserVersionString();
        }
        catch (WebView2RuntimeNotFoundException)
        {
            Skip.If(true, "WebView2 runtime is not installed.");
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await session.RunAsync(async () =>
        {
            var app = Assert.IsAssignableFrom<App>(Application.Current);
            var desktop = Assert.IsAssignableFrom<IClassicDesktopStyleApplicationLifetime>(app.ApplicationLifetime);
            var previousMainWindow = desktop.MainWindow;
            var storeField = typeof(App).GetField("_chatSessionStore", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var previousStore = storeField.GetValue(app);
            var data = new DataStore(new AppData
            {
                Settings = new UserSettings { AutoSaveChats = false, EnableMemoryAutoSave = false }
            });
            using var registry = new ChatSurfaceRegistry();
            using var store = new ChatSessionStore(data, TestCopilot.Shared, registry);
            var surface = store.AcquireDraft(null);
            var transferred = surface.GetOrCreateBrowserService(Guid.NewGuid());
            var unrelated = surface.GetOrCreateBrowserService(Guid.NewGuid());
            var main = new MainWindow { Title = "Lumi isolated overlapping new tab", Width = 900, Height = 700 };
            var detached = new ChatWindow { Title = "Lumi isolated overlapping handoff", Width = 800, Height = 600 };
            desktop.MainWindow = main;
            storeField.SetValue(app, store);
            detached.Closing += (_, args) => app.PrepareForWindowClosing(detached, args);
            main.Show();
            detached.Show();
            try
            {
                var parent = main.TryGetPlatformHandle()!.Handle;
                var detachedParent = detached.TryGetPlatformHandle()!.Handle;
                transferred.SetBounds(0, 0, 760, 540, cornerRadiusPx: 16);
                transferred.SetControllerVisible(true);
                await transferred.InitializeAsync(detachedParent);
                Assert.Equal("handoff retained", await transferred.EvaluateAsync(
                    "document.body.innerHTML = '<input id=\"retained\" value=\"handoff retained\">'; return document.getElementById('retained').value;"));
                var transferredController = transferred.Controller;
                var transferredWindow = Assert.Single(GetBrowserWindows(detachedParent));
                unrelated.SetBounds(0, 0, 420, 320, cornerRadiusPx: 24);
                unrelated.SetControllerVisible(true);
                await unrelated.InitializeAsync(parent);
                var originalController = unrelated.Controller;
                var existingWindows = GetBrowserWindows(parent);
                var creationLock = (SemaphoreSlim)typeof(BrowserService)
                    .GetField("_sharedEnvLock", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

                // The warmed environment reaches the controller-creation await before the handoff.
                var newTab = unrelated.ManageTabsAsync("new");
                Assert.False(newTab.IsCompleted, "The handoff must overlap controller creation.");
                Assert.Equal(0, creationLock.CurrentCount);
                detached.Close();
                await newTab;

                Assert.Equal(2, unrelated.Tabs.Count);
                Assert.NotSame(originalController, unrelated.Controller);
                Assert.True(unrelated.Controller!.IsVisible);
                Assert.Equal(parent, unrelated.Controller.ParentWindow);
                Assert.Same(transferredController, transferred.Controller);
                Assert.Equal(parent, transferred.Controller!.ParentWindow);
                Assert.False(transferred.Controller.IsVisible);
                Assert.Contains(transferredWindow, GetBrowserWindows(parent));
                var newWindow = Assert.Single(GetBrowserWindows(parent)
                    .Except(existingWindows), window => window != transferredWindow);
                AssertRoundedRegion(newWindow, 420, 320, 24);
                AssertRoundedRegion(transferredWindow, 760, 540, 16);
                transferred.SetControllerVisible(true);
                Assert.Equal("handoff retained", await transferred.EvaluateAsync(
                    "return document.getElementById('retained').value;"));
            }
            finally
            {
                desktop.MainWindow = previousMainWindow;
                storeField.SetValue(app, previousStore);
                await transferred.DisposeAsync();
                await unrelated.DisposeAsync();
                detached.Close();
                main.Close();
            }
        }, timeout.Token);
    }

    [SkippableTheory]
    [InlineData(WindowCloseReason.ApplicationShutdown, false)]
    [InlineData(WindowCloseReason.OSShutdown, false)]
    [InlineData(WindowCloseReason.WindowClosing, true)]
    public async Task ShutdownDoesNotReparentBrowsersDuringNestedChatClose(
        WindowCloseReason reason, bool prepareExplicitShutdown)
    {
        Skip.IfNot(Environment.UserInteractive, "Real WebView2 requires an interactive Windows desktop.");
        try
        {
            CoreWebView2Environment.GetAvailableBrowserVersionString();
        }
        catch (WebView2RuntimeNotFoundException)
        {
            Skip.If(true, "WebView2 runtime is not installed.");
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await session.RunAsync(async () =>
        {
            var app = Assert.IsAssignableFrom<App>(Application.Current);
            var desktop = Assert.IsAssignableFrom<IClassicDesktopStyleApplicationLifetime>(app.ApplicationLifetime);
            var previousMainWindow = desktop.MainWindow;
            var storeField = typeof(App).GetField("_chatSessionStore", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var previousStore = storeField.GetValue(app);
            var preparedField = typeof(App).GetField("_shutdownPrepared", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var previousPrepared = preparedField.GetValue(app);
            var data = new DataStore(new AppData
            {
                Settings = new UserSettings { AutoSaveChats = false, EnableMemoryAutoSave = false }
            });
            using var registry = new ChatSurfaceRegistry();
            using var store = new ChatSessionStore(data, TestCopilot.Shared, registry);
            var surface = store.AcquireDraft(null);
            var browser = surface.GetOrCreateBrowserService(Guid.NewGuid());
            var main = new ClosingTestMainWindow { Title = "Lumi isolated shutdown regression", Width = 900, Height = 700 };
            var detached = new ChatWindow { Title = "Lumi isolated nested browser close", Width = 800, Height = 600 };
            desktop.MainWindow = main;
            storeField.SetValue(app, store);
            detached.Closing += (_, args) => app.PrepareForWindowClosing(detached, args);
            main.Show();
            detached.Show();
            EventHandler<WindowClosingEventArgs>? observeClose = null;
            try
            {
                var parent = detached.TryGetPlatformHandle()!.Handle;
                browser.SetParentHwnd(parent);
                browser.SetBounds(0, 0, 760, 540);
                browser.SetControllerVisible(true);
                await browser.InitializeAsync(parent);
                var controller = browser.Controller!;
                Assert.True(controller.IsVisible);
                var observedClose = false;
                CoreWebView2Controller? controllerAtClose = null;
                var parentAtClose = IntPtr.Zero;
                var visibleAtClose = false;
                observeClose = (_, _) =>
                {
                    observedClose = true;
                    controllerAtClose = browser.Controller;
                    parentAtClose = controller.ParentWindow;
                    visibleAtClose = controller.IsVisible;
                };
                detached.Closing += observeClose;
                if (prepareExplicitShutdown)
                    app.PrepareForShutdown();

                var closing = main.RaiseClosing(reason);

                Assert.False(closing.Cancel);
                Assert.True(observedClose);
                Assert.False(detached.IsVisible);
                Assert.Same(controller, controllerAtClose);
                Assert.Equal(parent, parentAtClose);
                Assert.True(visibleAtClose, "Shutdown must not hide/reparent a surviving controller into another closing HWND.");
            }
            finally
            {
                if (observeClose is not null)
                    detached.Closing -= observeClose;
                desktop.MainWindow = previousMainWindow;
                storeField.SetValue(app, previousStore);
                preparedField.SetValue(app, previousPrepared);
                await browser.DisposeAsync();
                detached.Close();
                main.Close();
            }
        }, timeout.Token);
    }

    [SkippableFact]
    public async Task RealWebView2PreservesReferencesSafetyTabsAndNativeLifecycle()
    {
        Skip.IfNot(Environment.UserInteractive, "Real WebView2 requires an interactive Windows desktop.");
        try
        {
            CoreWebView2Environment.GetAvailableBrowserVersionString();
        }
        catch (WebView2RuntimeNotFoundException)
        {
            Skip.If(true, "WebView2 runtime is not installed.");
        }

        var root = Path.Combine(Path.GetTempPath(), "Lumi-browser-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var page = Path.Combine(root, "fixture.html");
        await File.WriteAllTextAsync(page, FixtureHtml);
        var url = new Uri(page).AbsoluteUri;
        Exception? failure = null;
        var completed = false;
        var checkGpu = Environment.GetEnvironmentVariable("LUMI_WEBVIEW_GPU_CHECKS") == "1";
        var processFailures = new List<string>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));

        await session.RunAsync(async () =>
        {
            Window? window = null;
            BrowserService? browser = null;
            try
            {
                Assert.Equal(ApartmentState.STA, Thread.CurrentThread.GetApartmentState());
                window = new Window { Title = "Lumi isolated WebView2 regression tests", Width = 960, Height = 760 };
                window.Show();
                browser = new BrowserService(Path.Combine(root, "profile"));
                browser.SetParentHwnd(window.TryGetPlatformHandle()!.Handle);
                browser.SetBounds(0, 0, 940, 700);
                browser.SetControllerVisible(true);
                var coldOpenTimer = Stopwatch.StartNew();
                var opened = await browser.OpenAndSnapshotAsync(url);
                output.WriteLine($"BENCH cold open/profile initialization: {coldOpenTimer.ElapsedMilliseconds} ms.");
                output.WriteLine("Cold open: " + string.Join(" | ", opened.Split('\n').Take(4)).Trim());
                Assert.Contains("Navigation: completed.", opened);
                Assert.Contains("Readiness: DOM available", opened);
                browser.WebView!.Profile.DefaultDownloadFolderPath = root;
                if (checkGpu)
                {
                    browser.WebView.ProcessFailed += (_, args) =>
                        processFailures.Add(args.ProcessFailedKind.ToString());
                    await VerifyHardwareWebView(browser, "before native transfers");
                }

                await VerifyRoundedClipping(browser, window, root);
                output.WriteLine("PASS: each tab/chat owns its rounded native region, full radius, resize/scale, square reset, and window transfer.");
                if (checkGpu)
                    await VerifyHardwareWebView(browser, "after native transfers");
                await VerifyRoutineActionEfficiency(browser);
                output.WriteLine("PASS: ready/continuously updating four-step batches and quiet clicks stay within the regression budget.");
                await VerifyLegacyDropdownCompatibility(browser);
                output.WriteLine("PASS: legacy dropdown openers/options, natural/numeric targets, controlled option scoping, and no submit mis-targeting.");
                await VerifyCoordinatedFillValidation(browser);
                output.WriteLine("PASS: coordinated fields validate their final state while invalid fills and lost values block submit.");
                await VerifyPageLevelFormErrors(browser);
                output.WriteLine("PASS: visible page-level errors are reported once, hidden errors omitted, and password text redacted.");
                await VerifyElementDescriptions(browser);
                output.WriteLine("PASS: element text keeps rendered word breaks, shadow-root text, a long row's end and whole emoji, without hidden text, repeated attributes, split passwords or passwords typed in shadow roots, and copied text resolves.");
                await VerifyShortenedTargets(browser);
                output.WriteLine("PASS: a target written with ' … ' matches as written first, and shortened text shared by elements or options acts on none, lists their numbers and keeps the list open, unless one element holds the others.");
                await VerifyTargetReadinessAndForms(browser);
                output.WriteLine("PASS: dynamic radio/custom-select/fill/submit batches wait for their targets, disabled/invalid fields stop, and submit runs once.");
                await VerifyBackgroundJavaScriptAndUploads(browser, root);
                output.WriteLine("PASS: bounded async JavaScript, hidden-page timers/DOM waits, explicit failures, and multi-file input/change delivery.");
                await VerifyNavigationAndQueuedValidation(browser, url, root);
                output.WriteLine("PASS: navigation/loading phases, target waits without another look, failed-navigation status, and queued framework edit rejection.");
                await VerifyBlurNotifications(browser);
                output.WriteLine("PASS: unfocused edits notify blur validation once, commit model state, and preserve page-managed focus.");
                await VerifyKeyboardAndClickTargets(browser);
                output.WriteLine("PASS: separate/batched type-Enter retains focus and submits; natural clicks prefer Search buttons; explicit field targets remain valid.");
                await VerifyMultilineEdits(browser);
                output.WriteLine("PASS: LF/CRLF textarea type/fill retain normalized values and continue batches; genuine reset/replacement edits still stop.");
                await VerifyActionSettling(browser);
                output.WriteLine("PASS: explicit expected-state waits capture delayed results, live updates do not hold actions, and clicks are never retried.");
                await browser.OpenAndSnapshotAsync(url);
                await VerifyReferences(browser, url);
                output.WriteLine("PASS: filtered/ranked/limited identities, dialog order, replacement/navigation stale references.");
                await browser.OpenAndSnapshotAsync(url);
                await VerifyFailStopAndRedaction(browser);
                output.WriteLine("PASS: failed steps/partial fill never submit, ordinary values survive, passwords are redacted.");
                await browser.OpenAndSnapshotAsync(url);
                await VerifyTabsAndPopup(browser, url);
                output.WriteLine("PASS: new/list/switch/close preserve forms, references reject wrong tab, popup retains opener.");
                await VerifyCaptureAndDownloads(browser, url, root);
                output.WriteLine("PASS: real PNG dimensions/pixels, hidden-tab failure, tab-specific downloads.");
                await browser.DisposeAsync();
                await browser.DisposeAsync();
                if (checkGpu)
                    Assert.Empty(processFailures);
                browser.SetControllerVisible(true);
                browser.SetBounds(0, 0, 940, 700);
                Assert.False(browser.HasController);
                Assert.Empty(browser.Tabs);
                await Assert.ThrowsAsync<ObjectDisposedException>(() => browser.CaptureScreenshotAsync());
                output.WriteLine("PASS: native controller disposal is idempotent and capture fails after dispose.");
                completed = true;
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                if (browser is not null) await browser.DisposeAsync();
                window?.Close();
            }
        }, timeout.Token);

        // WebView2 may retain profile file locks briefly after controller.Close().
        if (checkGpu)
            output.WriteLine("Preserved isolated GPU diagnostic profile: " + root);
        else
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        Assert.True(completed, "Native test body did not complete.");
    }

    [SkippableFact]
    public Task ClosingAnHtmlPreviewReleasesPendingNavigation() => RunOnIsolatedPageAsync(
        "<p>Ready</p>", async (browser, view) =>
        {
            const string url = "https://lumi-fixture.invalid/report";
            var requested = new TaskCompletionSource<CoreWebView2Deferral>(TaskCreationOptions.RunContinuationsAsynchronously);
            view.AddWebResourceRequestedFilter(url, CoreWebView2WebResourceContext.Document,
                CoreWebView2WebResourceRequestSourceKinds.All);
            view.WebResourceRequested += (_, request) =>
            {
                request.Response = view.Environment.CreateWebResourceResponse(null, 204, "No Content", "");
                requested.SetResult(request.GetDeferral());
            };

            var navigation = browser.NavigateAsync(url);
            using var held = await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await browser.DisposeAsync();
            Assert.Contains("tab closed", await navigation.WaitAsync(TimeSpan.FromSeconds(3)));
        });

    [SkippableFact]
    public async Task UnansweredPageCommandsReleaseTheTabAndExpiredDispatchesDoNotRun()
    {
        Skip.IfNot(Environment.UserInteractive, "Real WebView2 requires an interactive Windows desktop.");
        try { CoreWebView2Environment.GetAvailableBrowserVersionString(); }
        catch (WebView2RuntimeNotFoundException) { Skip.If(true, "WebView2 runtime is not installed."); }

        var root = Path.Combine(Path.GetTempPath(), "Lumi-browser-tests", Guid.NewGuid().ToString("N"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        try
        {
            await session.RunAsync(async () =>
            {
                var window = new Window { Title = "Lumi isolated browser timeout test", Width = 800, Height = 600 };
                window.Show();
                try
                {
                    await using var browser = new BrowserService(root);
                    browser.SetBounds(0, 0, 780, 560);
                    browser.SetControllerVisible(true);
                    await browser.InitializeAsync(window.TryGetPlatformHandle()!.Handle);
                    var first = browser.ActiveTabId;
                    var view = browser.WebView!;
                    var environment = view.Environment;
                    var held = new TaskCompletionSource<CoreWebView2Deferral>(TaskCreationOptions.RunContinuationsAsynchronously);
                    const string url = "https://lumi-fixture.invalid/";
                    view.AddWebResourceRequestedFilter(url + "*", CoreWebView2WebResourceContext.All,
                        CoreWebView2WebResourceRequestSourceKinds.All);
                    view.WebResourceRequested += (_, request) =>
                    {
                        if (request.Request.Uri == url)
                        {
                            const string html = """
                                <button id="count" onclick="window.clicks++">Count</button>
                                <button id="hang" onclick="const xhr=new XMLHttpRequest(); xhr.open('GET','/hold',false); xhr.send()">Hang</button>
                                <script>window.clicks=0;</script>
                                """;
                            request.Response = environment.CreateWebResourceResponse(
                                new MemoryStream(System.Text.Encoding.UTF8.GetBytes(html)), 200, "OK", "Content-Type: text/html");
                        }
                        else
                        {
                            request.Response = environment.CreateWebResourceResponse(null, 204, "No Content", "");
                            if (request.Request.Uri == url + "hold")
                                held.SetResult(request.GetDeferral());
                        }
                    };
                    Assert.Contains("Navigation: completed.", await browser.OpenAndSnapshotAsync(url));

                    string expired;
                    using (var releaseUi = new ManualResetEventSlim())
                    {
                        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        var queued = Task.Run(async () =>
                        {
                            try
                            {
                                await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
                                return await browser.EvaluateAsync("document.querySelector('#count').click();", 200)
                                    .WaitAsync(TimeSpan.FromSeconds(2));
                            }
                            finally { releaseUi.Set(); }
                        });
                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                        {
                            entered.SetResult();
                            releaseUi.Wait(TimeSpan.FromSeconds(4));
                        });
                        expired = await queued;
                    }
                    Assert.Equal("0", await browser.EvaluateAsync("return window.clicks;"));
                    Assert.Contains("No page command was sent", expired);

                    var missing = await browser.DoAsync("steps", value: """
                        [{"action":"wait","target":"#missing","value":"0"},{"action":"click","target":"#count"}]
                        """);
                    Assert.Contains("Unexecuted steps: 2 (click)", missing);
                    Assert.Contains("Page:", missing);

                    var clock = Stopwatch.StartNew();
                    var call = browser.DoAsync("steps", value: """
                        [{"action":"click","target":"#count"},{"action":"click","target":"#hang"},{"action":"click","target":"#count"}]
                        """);
                    using (await held.Task.WaitAsync(TimeSpan.FromSeconds(4)))
                    {
                        var result = await call.WaitAsync(TimeSpan.FromSeconds(12));
                        Assert.InRange(clock.ElapsedMilliseconds, 9000, 12500);
                        Assert.Contains("outcome is unknown", result);
                        Assert.Contains("Completed 1 of 3 steps", result);
                        Assert.Contains("Unexecuted steps: 3 (click)", result);
                        Assert.DoesNotContain("Page:", result);
                    }
                    Assert.Equal("1", await browser.EvaluateAsync("return window.clicks;").WaitAsync(TimeSpan.FromSeconds(3)));

                    held = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    var hanging = browser.DoAsync("click", "#hang quiet");
                    using (await held.Task.WaitAsync(TimeSpan.FromSeconds(4)))
                    {
                        var creation = (SemaphoreSlim)typeof(BrowserService)
                            .GetField("_sharedEnvLock", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
                        Assert.True(await creation.WaitAsync(TimeSpan.FromSeconds(4)));
                        try
                        {
                            var closed = await browser.ManageTabsAsync("close", first).WaitAsync(TimeSpan.FromSeconds(4));
                            Assert.DoesNotContain(first, closed);
                            Assert.False(browser.HasController);
                            var result = await hanging.WaitAsync(TimeSpan.FromSeconds(2));
                            Assert.Contains("tab closed", result);
                            Assert.Contains("outcome is unknown", result);
                        }
                        finally { creation.Release(); }
                    }
                    Assert.NotEqual(first, browser.ActiveTabId);
                    Assert.Equal("replacement", await browser.EvaluateAsync("return 'replacement';").WaitAsync(TimeSpan.FromSeconds(5)));
                }
                finally { window.Close(); }
            }, timeout.Token);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [SkippableFact]
    public async Task APollNearItsDeadlineStillGivesABusyPageTimeToReply()
    {
        Skip.IfNot(Environment.UserInteractive, "Real WebView2 requires an interactive Windows desktop.");
        try { CoreWebView2Environment.GetAvailableBrowserVersionString(); }
        catch (WebView2RuntimeNotFoundException) { Skip.If(true, "WebView2 runtime is not installed."); }

        var root = Path.Combine(Path.GetTempPath(), "Lumi-browser-tests", Guid.NewGuid().ToString("N"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        try
        {
            await session.RunAsync(async () =>
            {
                var window = new Window { Title = "Lumi isolated busy page test", Width = 800, Height = 600 };
                window.Show();
                try
                {
                    await using var browser = new BrowserService(root);
                    browser.SetBounds(0, 0, 780, 560);
                    browser.SetControllerVisible(true);
                    await browser.InitializeAsync(window.TryGetPlatformHandle()!.Handle);
                    var view = browser.WebView!;
                    Assert.Contains("Navigation: completed.", await browser.OpenAndSnapshotAsync(
                        "data:text/html;charset=utf-8," + Uri.EscapeDataString("<p>Busy page</p>")));

                    // The page runs a 100 ms script, so the wait's only poll, sent with at most 10 ms left, is answered late.
                    // A busy page that still answers must end in an ordinary timeout with a snapshot.
                    var busy = view.ExecuteScriptAsync("{ const end = performance.now() + 100; while (performance.now() < end); }");
                    var wait = await browser.DoAsync("wait", "#missing", "10");
                    await busy;
                    Assert.DoesNotContain("did not reply", wait);
                    Assert.Contains("Timeout waiting for a visible, enabled target.", wait);
                    Assert.Contains("Page:", wait);
                }
                finally { window.Close(); }
            }, timeout.Token);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private const string LateButtonPage =
        """<button id="late" onclick="window.clicks++">Late</button><script>Object.assign(window, { clicks: 0, late: 0 });</script>""";

    [SkippableFact]
    public Task ReadinessReportedAfterTheTargetDeadlineDoesNotStartTheAction() => RunOnIsolatedPageAsync(
        LateButtonPage, async (browser, view) =>
        {
            // The first probe sees the button disabled after 2.3 s. The second, sent before the 2.5 s target deadline,
            // sees it enabled at 2.57 s: inside the reply grace, but too late to start the click. A probe that finds
            // the button enabled reads disabled twice; later reads are plain.
            var click = await RetryUntilTheLatePollIsReachedAsync(browser, LateButtonPage, async () =>
            {
                await view.ExecuteScriptAsync("""
                    {
                        let reads = 0, first = 0;
                        Object.defineProperty(document.getElementById('late'), 'disabled', { get() {
                            if (reads > 1) return false;
                            if (reads++ === 0) {
                                first = performance.now();
                                while (performance.now() < first + 2300);
                                return true;
                            }
                            window.late++;
                            while (performance.now() < first + 2570);
                            return false;
                        } });
                    }
                    """);
                var click = await browser.DoAsync("click", "#late");
                Assert.True(await browser.EvaluateAsync("return window.clicks;") == "0", click);
                return click;
            }, reached: async _ => await browser.EvaluateAsync("return window.late;") != "0");
            Assert.DoesNotContain("did not reply", click);
            Assert.Contains("Timeout waiting for a visible, enabled target; no action was executed.", click);
            Assert.Contains("Page:", click);
        });

    [SkippableFact]
    public Task AWaitThatOnlySeesLateReadinessStopsTheBatch() => RunOnIsolatedPageAsync(
        """<p id="ready">Ready</p><button id="submit" onclick="window.clicks++">Submit</button><script>window.clicks = 0;</script>""",
        async (browser, view) =>
        {
            // The page runs a 100 ms script, so a 10 ms wait for an element that is already there only hears back
            // after its deadline. That late answer must not let the batch go on to submit.
            const string busy = "{ const end = performance.now() + 100; while (performance.now() < end); }";
            var running = view.ExecuteScriptAsync(busy);
            var steps = await browser.DoAsync("steps", value: """
                [{"action":"wait","target":"#ready","value":"10"},{"action":"click","target":"#submit"}]
                """);
            await running;
            Assert.DoesNotContain("did not reply", steps);
            Assert.Contains("step 1 failed: Timeout waiting for a visible, enabled target.", steps);
            Assert.Contains("Unexecuted steps: 2 (click)", steps);
            Assert.Contains("Page:", steps);
            Assert.Equal("0", await browser.EvaluateAsync("return window.clicks;"));

            running = view.ExecuteScriptAsync(busy);
            var wait = await browser.DoAsync("wait", "#ready", "10");
            await running;
            Assert.DoesNotContain("did not reply", wait);
            Assert.Contains("Timeout waiting for a visible, enabled target.", wait);
            Assert.Contains("Page:", wait);
        });

    [SkippableFact]
    public Task AnOptionPollAnsweredAfterItsDeadlineGetsNoGraceAndStopsTheBatch() => RunOnIsolatedPageAsync(
        DropdownPage, async (browser, view) =>
        {
            // The first option poll takes 2.3 s and finds no option. The second, sent before the 2.5 s option deadline,
            // adds and picks the option at 2.59 s. Picking clicks, so that poll gets only the time left before the
            // deadline, not the 250 ms read-only grace: its outcome is unknown and the batch stops without a retry.
            // The second poll's hook counts in window.late. The page snapshot after an option timeout runs it too, so
            // a run that timed out before sending that poll is retried rather than counted.
            var steps = await RetryUntilTheLatePollIsReachedAsync(browser, DropdownPage, async () =>
            {
                await view.ExecuteScriptAsync("""
                    window.polls = [
                        () => { window.first = performance.now(); while (performance.now() < window.first + 2300); },
                        () => { window.late++; while (performance.now() < window.first + 2590); addOption(); }];
                    """);
                var steps = await browser.DoAsync("steps", value: """
                    [{"action":"select","target":"#open","value":"Beta"},{"action":"click","target":"#next"}]
                    """);
                Assert.True(await browser.EvaluateAsync("return window.next;") == "0", steps);
                Assert.DoesNotContain("Completed 2 of 2 steps", steps);
                return steps;
            }, reached: async steps => !steps.Contains("did not appear before timeout") &&
                await browser.EvaluateAsync("return window.late;") != "0");
            var budget = Regex.Match(steps, @"did not reply within (\d+) ms");
            Assert.True(budget.Success, steps);
            Assert.InRange(int.Parse(budget.Groups[1].Value), 1, 249);
            Assert.Contains("outcome is unknown", steps);
            Assert.Contains("Unexecuted steps: 2 (click)", steps);
            Assert.DoesNotContain("Page:", steps);
            Assert.True(await browser.EvaluateAsync("return window.picked;") == "1", steps);
        });

    [SkippableFact]
    public Task AnOptionPollQueuedPastItsDeadlineIsNotSent() => RunOnIsolatedPageAsync(
        DropdownPage, async (browser, view) =>
        {
            Assert.Equal("function", await browser.EvaluateAsync("return typeof chrome.webview?.postMessage;"));
            // The first option poll takes 2.3 s and finds no option. 20 ms after it returns, the page asks the test to
            // hold Lumi's UI thread until the batch ends, for at most 250 ms. The delay lets Lumi take that poll's reply
            // first, since WebView2 can deliver the message ahead of it. The hold still starts about 80 ms before the
            // second poll is queued, and its cap ends at least 70 ms after the 2.5 s option deadline. Picking clicks,
            // so that poll must be dropped rather than sent late. With a 250 ms reply grace it was sent when the hold
            // ended, about 80 ms before that grace ran out. The page snapshot after an option timeout runs the second
            // poll's hook too, so window.late is checked only once that poll was reached.
            Task<string>? batch = null;
            view.WebMessageReceived += (_, message) =>
            {
                if (message.TryGetWebMessageAsString() != "hold") return;
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    var held = Stopwatch.StartNew();
                    while (!batch!.IsCompleted && held.ElapsedMilliseconds < 250) Thread.SpinWait(20);
                });
            };
            var steps = await RetryUntilTheLatePollIsReachedAsync(browser, DropdownPage, async () =>
            {
                await view.ExecuteScriptAsync("""
                    window.polls = [
                        () => {
                            const end = performance.now() + 2300;
                            while (performance.now() < end);
                            setTimeout(() => chrome.webview.postMessage('hold'), 20);
                        },
                        () => { window.late++; addOption(); }];
                    """);
                batch = Task.Run(() => browser.DoAsync("steps", value: """
                    [{"action":"select","target":"#open","value":"Beta"},{"action":"click","target":"#next"}]
                    """));
                var steps = await batch;
                foreach (var counter in new[] { "picked", "next" })
                    Assert.True(await browser.EvaluateAsync($"return window.{counter};") == "0", $"window.{counter}: {steps}");
                return steps;
            }, reached: steps => Task.FromResult(!steps.Contains("did not appear before timeout")));
            Assert.Contains("No page command was sent", steps);
            Assert.Contains("Unexecuted steps: 2 (click)", steps);
            Assert.DoesNotContain("Page:", steps);
            Assert.True(await browser.EvaluateAsync("return window.late;") == "0", steps);
        });

    private const string DropdownPage = """
        <button id="open" aria-haspopup="listbox" aria-controls="list" onclick="window.opened = true">Choose</button>
        <ul id="list" role="listbox"></ul>
        <button id="next" onclick="window.next++">Next</button>
        <script>
            Object.assign(window, { opened: false, picked: 0, next: 0, late: 0, polls: [] });
            window.addOption = () => {
                const option = document.createElement('li');
                option.setAttribute('role', 'option');
                option.textContent = 'Beta';
                option.onclick = () => window.picked++;
                document.getElementById('list').append(option);
            };
            {
                // Once the dropdown is open, each option poll reads the opener's isConnected once and runs the next hook.
                const connected = Object.getOwnPropertyDescriptor(Node.prototype, 'isConnected').get;
                Object.defineProperty(document.getElementById('open'), 'isConnected',
                    { get() { if (window.opened) window.polls.shift()?.(); return connected.call(this); } });
            }
        </script>
        """;

    // Opens html in a new real WebView2 browser with its own profile, then runs test against that page.
    private async Task RunOnIsolatedPageAsync(string html, Func<BrowserService, CoreWebView2, Task> test)
    {
        Skip.IfNot(Environment.UserInteractive, "Real WebView2 requires an interactive Windows desktop.");
        try { CoreWebView2Environment.GetAvailableBrowserVersionString(); }
        catch (WebView2RuntimeNotFoundException) { Skip.If(true, "WebView2 runtime is not installed."); }

        var root = Path.Combine(Path.GetTempPath(), "Lumi-browser-tests", Guid.NewGuid().ToString("N"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        try
        {
            await session.RunAsync(async () =>
            {
                var window = new Window { Title = "Lumi isolated late reply test", Width = 800, Height = 600 };
                window.Show();
                try
                {
                    await using var browser = new BrowserService(root);
                    browser.SetBounds(0, 0, 780, 560);
                    browser.SetControllerVisible(true);
                    await browser.InitializeAsync(window.TryGetPlatformHandle()!.Handle);
                    await OpenPageAsync(browser, html);
                    await test(browser, browser.WebView!);
                }
                finally { window.Close(); }
            }, timeout.Token);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task OpenPageAsync(BrowserService browser, string html) =>
        Assert.Contains("Navigation: completed.", await browser.OpenAndSnapshotAsync(
            "data:text/html;charset=utf-8," + Uri.EscapeDataString(html)));

    // These tests need their last poll queued in the ~80 ms left before a 2.5 s deadline once a 2.3 s poll and the
    // 100 ms pause between polls have passed. A slow run can miss that and then proves nothing, so only then reload
    // the page and try again, up to three attempts. Each attempt checks for side effects first, so a retry can't hide
    // one.
    private async Task<string> RetryUntilTheLatePollIsReachedAsync(BrowserService browser, string html,
        Func<Task<string>> attempt, Func<string, Task<bool>> reached)
    {
        for (var i = 1; ; i++)
        {
            var result = await attempt();
            if (await reached(result))
            {
                output.WriteLine($"The late poll was reached on attempt {i}.");
                return result;
            }
            if (i == 3) Assert.Fail("The late poll was not reached in 3 attempts:\n" + result);
            output.WriteLine($"Attempt {i} ended before the late poll; reloading the page:\n{result}");
            await OpenPageAsync(browser, html);
        }
    }

    [SkippableFact]
    public async Task TextCutInsideAnEmojiDoesNotHangBrowserCalls()
    {
        Skip.IfNot(Environment.UserInteractive, "Real WebView2 requires an interactive Windows desktop.");
        try
        {
            CoreWebView2Environment.GetAvailableBrowserVersionString();
        }
        catch (WebView2RuntimeNotFoundException)
        {
            Skip.If(true, "WebView2 runtime is not installed.");
        }

        var root = Path.Combine(Path.GetTempPath(), "Lumi-browser-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Exception? failure = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));

        await session.RunAsync(async () =>
        {
            Window? window = null;
            BrowserService? browser = null;
            try
            {
                window = new Window { Title = "Lumi isolated surrogate test", Width = 800, Height = 600 };
                window.Show();
                browser = new BrowserService(Path.Combine(root, "profile"));
                browser.SetParentHwnd(window.TryGetPlatformHandle()!.Handle);
                browser.SetBounds(0, 0, 780, 560);
                // Without the fix a call that cuts the emoji never answers, so every call gets a deadline.
                var answerWithin = TimeSpan.FromSeconds(20);

                // The text preview keeps 1,500 characters, which ends between the emoji's two halves.
                Assert.Contains("Navigation: completed.", await browser.OpenAndSnapshotAsync(
                    "data:text/html;charset=utf-8," + Uri.EscapeDataString(
                        "<html><body><p>" + new string('a', 1499) + "\U0001F64F thanks</p></body></html>"))
                    .WaitAsync(answerWithin));

                var look = await browser.LookAsync().WaitAsync(answerWithin);
                Assert.Contains(new string('a', 1499) + "\uFFFD", look);

                // Lone halves become U+FFFD wherever they are; a valid pair is kept, even right after a lone half.
                Assert.Equal("\uFFFDa\uFFFD\U0001F64Fb\uFFFD", await browser.EvaluateAsync(
                    "return '\\uDE4Fa\\uD83D\\uD83D\\uDE4Fb\\uD83D'").WaitAsync(answerWithin));

                // Upload lists ambiguous inputs by label, cut at 60 characters (here at an emoji) for the caller
                // to pass back as a target. A page's own label can hold a lone half too.
                await browser.OpenAndSnapshotAsync("data:text/html;charset=utf-8," + Uri.EscapeDataString(
                    "<html><body><label>" + new string('b', 59) + "\U0001F4CE file<input type=file></label>" +
                    "<input type=file aria-label=other></body></html>")).WaitAsync(answerWithin);
                await browser.EvaluateAsync(
                    "document.querySelector('[aria-label=other]').setAttribute('aria-label', 'Other \\uD83D')")
                    .WaitAsync(answerWithin);
                var file = Path.Combine(root, "upload.txt");
                File.WriteAllText(file, "x");
                var upload = await browser.UploadFileAsync(null, file).WaitAsync(answerWithin);
                var shown = new string('b', 59);
                Assert.Contains("label=\"" + shown + "\"", upload);
                Assert.Contains("label=\"Other \uFFFD\"", upload);

                Assert.StartsWith("Uploaded 1 file(s)", await browser.UploadFileAsync(shown, file).WaitAsync(answerWithin));
                Assert.Equal("1,0", await browser.EvaluateAsync(
                    "return Array.from(document.querySelectorAll('input')).map(input => input.files.length).join()")
                    .WaitAsync(answerWithin));
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                if (browser is not null)
                {
                    // Without the fix the stuck call keeps the tab's lock, so closing the tab would wait forever
                    // too; stop waiting for it so the test reports the call that hung.
                    var dispose = browser.DisposeAsync().AsTask();
                    if (failure is null) await dispose;
                    else await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(10)));
                }
                window?.Close();
            }
        }, timeout.Token);

        try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [SkippableFact]
    public async Task ScrollMovesThePanelInViewAndReportsWhatIsOnScreen()
    {
        Skip.IfNot(Environment.UserInteractive, "Real WebView2 requires an interactive Windows desktop.");
        try
        {
            CoreWebView2Environment.GetAvailableBrowserVersionString();
        }
        catch (WebView2RuntimeNotFoundException)
        {
            Skip.If(true, "WebView2 runtime is not installed.");
        }

        var root = Path.Combine(Path.GetTempPath(), "Lumi-browser-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Exception? failure = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));

        await session.RunAsync(async () =>
        {
            Window? window = null;
            BrowserService? browser = null;
            try
            {
                window = new Window { Title = "Lumi isolated scroll test", Width = 800, Height = 600 };
                window.Show();
                var live = browser = new BrowserService(Path.Combine(root, "profile"));
                live.SetParentHwnd(window.TryGetPlatformHandle()!.Handle);
                SetScrollViewport(live);
                async Task Open(string html) => Assert.Contains("Navigation: completed.",
                    await live.OpenAndSnapshotAsync("data:text/html;charset=utf-8," + Uri.EscapeDataString(html)));
                Task<string> Read(string expression) => EvaluateString(live, expression);
                static string From(string text, string marker)
                {
                    Assert.Contains(marker, text);
                    return text[text.IndexOf(marker, StringComparison.Ordinal)..];
                }

                // Like many web apps, the page itself is locked and only the list panel scrolls. The item numbers are
                // inline code set to scroll sideways, which does not clip them. As with Tailwind, whose reset makes every
                // <svg> a block, the badge in the header is drawn in a nested <svg>.
                var rows = string.Concat(Enumerable.Range(1, 60).Select(i =>
                    $"<div class=row><button>Row {i}</button> Item <code>{i}</code></div>"));
                await Open("<!doctype html><html><head><style>html,body{margin:0;height:100%;overflow:hidden}" +
                    "header{height:60px}main{height:400px;overflow:auto}.row{height:50px}code{overflow-x:auto}svg{display:block}" +
                    "</style></head><body><header><svg width=60 height=20><svg><text x=0 y=15>3 new</text></svg></svg>" +
                    "<button>Top action</button> Inbox header</header><main id=list>" + rows + "</main>" +
                    "<script>list.onclick = e => window.clicked = e.target.textContent</script></body></html>");

                var down = await live.DoAsync("scroll", "down", "500");
                output.WriteLine(down);
                Assert.Contains("Scrolled down 500 px in the panel main#list; now showing 500-900 of 3000 px.", down);
                Assert.Equal("500", await Read("String(Math.round(list.scrollTop))"));
                Assert.Equal("0", await Read("String(Math.round(scrollY))"));
                // The snapshot starts where the list now is: rows 1-10 are scrolled out above it.
                var elements = From(down, "--- Elements ---");
                Assert.Contains("text=\"Top action\"", elements);
                Assert.Contains("text=\"Row 11\"",
                    elements.Split('\n').First(line => line.Contains("text=\"Row ", StringComparison.Ordinal)));
                var preview = From(down, "--- Text Preview (from the current scroll position) ---");
                Assert.Contains("---\n3 new Top action Inbox header Row 11 Item 11 Row 12", preview);
                Assert.DoesNotContain("Item 10", preview);

                Assert.Contains("Scrolled down 2100 px in the panel main#list; now showing 2600-3000 of 3000 px. Reached the bottom.",
                    await live.DoAsync("scroll", "down", "10000"));
                var stuck = await live.DoAsync("scroll", "down");
                Assert.Contains("Nothing scrolled: the panel main#list is already at the bottom (showing 2600-3000 of 3000 px).", stuck);
                Assert.DoesNotContain("Error:", stuck);

                // Back at the top, the snapshot is the same as before any scrolling.
                var top = await live.DoAsync("scroll", "up", "10000");
                Assert.Contains("Scrolled up 2600 px in the panel main#list; now showing 0-400 of 3000 px. Reached the top.", top);
                Assert.Contains("--- Text Preview ---\n3 new Top action Inbox header Row 1 Item 1 Row 2", top);

                var quiet = await live.DoAsync("scroll", "down quiet");
                Assert.Contains("Scrolled down 500 px in the panel main#list", quiet);
                Assert.Contains("no snapshot", quiet);
                Assert.DoesNotContain("--- Elements ---", quiet);
                var batch = await live.DoAsync("steps", value: """
                    [{"action":"scroll","target":"down","value":"250"},{"action":"click","target":"Row 16"}]
                    """);
                Assert.Contains("Completed 2 of 2 steps", batch);
                Assert.DoesNotContain("Error:", batch);
                Assert.Equal("750", await Read("String(Math.round(list.scrollTop))"));
                Assert.Equal("Row 16", await Read("window.clicked"));

                // A chat list laid out bottom-up starts at its bottom, where scrollTop is 0 and goes negative upward.
                var messages = string.Concat(Enumerable.Range(1, 40).Reverse().Select(i =>
                    $"<p style=\"height:50px;margin:0;flex:none\">Message {i} <button>Reply {i}</button></p>"));
                await Open("<!doctype html><html><body style=\"margin:0\"><div id=chat style=\"height:400px;" +
                    "overflow:auto;display:flex;flex-direction:column-reverse\"><button style=\"position:fixed;right:10px;bottom:10px\">" +
                    "Jump to newest</button>" + messages + "</div></body></html>");
                Assert.Contains("Nothing scrolled: the panel div#chat is already at the bottom (showing 1600-2000 of 2000 px).",
                    await live.DoAsync("scroll", "down"));
                var older = await live.DoAsync("scroll", "up");
                output.WriteLine(older);
                Assert.Contains("Scrolled up 500 px in the panel div#chat; now showing 1100-1500 of 2000 px.", older);
                Assert.Equal("-500", await Read("String(Math.round(chat.scrollTop))"));
                // On screen are the button floating over the list and messages 23-30. The newer messages come first in the
                // document but are below the view, so they follow.
                var olderElements = From(older, "--- Elements ---").Split('\n');
                Assert.Contains("text=\"Jump to newest\"", olderElements[1]);
                Assert.Contains("text=\"Reply 30\"", olderElements[2]);
                var olderPreview = From(older, "--- Text Preview (from the current scroll position) ---");
                Assert.Contains("---\nJump to newest Message 30 Reply 30 Message 29 Reply 29 ", olderPreview);
                Assert.Contains("Message 23 Reply 23 Message 40 Reply 40 ", olderPreview);
                Assert.DoesNotContain("Message 22", olderPreview);

                // An ordinary long page still scrolls the window.
                await Open("<!doctype html><html><body style=\"margin:0\"><div style=\"height:3000px\">Long page</div></body></html>");
                Assert.Contains("Scrolled down 500 px in the page; now showing 500-", await live.DoAsync("scroll", "down"));
                Assert.Equal("500", await Read("String(Math.round(scrollY))"));

                // A log or plain-text page can be one huge text node; its preview starts at the first line on screen.
                await Open("<!doctype html><html><body style=\"margin:0\"><pre id=log style=\"margin:0;font:10px/12px monospace\"></pre>" +
                    "<script>log.textContent = Array.from({length: 130000}, (_, i) => 'L' + i).join('\\n')</script></body></html>");
                var log = await live.DoAsync("scroll", "down", "600000");
                Assert.Contains("Scrolled down 600000 px in the page; now showing 600000-", log);
                Assert.Contains("--- Text Preview (from the current scroll position) ---\nL50000 L50001 ", log);

                // A wrapper only as tall as the screen ends above the view while its content goes on below it.
                await Open("<!doctype html><html><head><style>html,body,#root{height:100%;margin:0}p{margin:0;height:20px}</style>" +
                    "</head><body><div id=root>" + string.Concat(Enumerable.Range(1, 300).Select(i => $"<p>para-{i:000}</p>")) +
                    "</div></body></html>");
                var wrapped = await live.DoAsync("scroll", "down", "2000");
                Assert.Contains("Scrolled down 2000 px in the page; now showing 2000-", wrapped);
                Assert.Contains("--- Text Preview (from the current scroll position) ---\npara-101 para-102 ", wrapped);

                // Engines that reject behavior 'instant' still move at once, even when the page asks for smooth scrolling.
                await Open("<!doctype html><html style=\"scroll-behavior:smooth\"><body style=\"margin:0\">" +
                    "<script>Element.prototype.scrollBy = () => { throw new TypeError('instant') }</script>" +
                    "<div style=\"height:3000px\">Smooth page</div></body></html>");
                Assert.Contains("Scrolled down 500 px in the page; now showing 500-", await live.DoAsync("scroll", "down"));
                Assert.Equal("scroll-behavior:smooth", await Read("document.documentElement.getAttribute('style')"));

                await Open("<!doctype html><html style=\"overflow:hidden\"><body><div style=\"height:3000px\">Locked</div></body></html>");
                Assert.Contains("Nothing scrolled: the page has scrolling turned off and no visible panel can scroll.",
                    await live.DoAsync("scroll", "down"));
                Assert.Equal("0", await Read("String(Math.round(scrollY))"));

                await Open("<!doctype html><html><body><p>Short page</p></body></html>");
                var none = await live.DoAsync("scroll", "down");
                Assert.Contains("Nothing scrolled: neither the page nor a visible panel is scrollable.", none);
                Assert.DoesNotContain("Error:", none);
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

    [SkippableFact]
    public Task ScrollMovesTheVisiblePanelNotOneClippedOutOfView() => WithIsolatedBrowserAsync("Lumi isolated clipped panel test", async browser =>
    {
        // On this locked page a large panel is clipped away by a wrapper with no height, and a smaller list beside the
        // center of the view is the only panel that can be seen.
        var rows = string.Concat(Enumerable.Range(1, 40).Select(i => $"<div style=\"height:30px\"><button>Side {i}</button></div>"));
        await OpenFixtureAsync(browser, "<!doctype html><html><head><style>html,body{margin:0;height:100%;overflow:hidden}" +
            "#wrap{height:0;overflow:hidden}#hidden{height:400px;overflow:auto}" +
            "#side{position:absolute;left:0;top:0;width:150px;height:150px;overflow:auto}</style></head><body>" +
            "<div id=wrap><main id=hidden><div style=\"height:3000px\">Clipped away</div></main></div>" +
            "<aside id=side>" + rows + "</aside></body></html>");

        var scrolled = await browser.DoAsync("scroll", "down", "500");
        output.WriteLine(scrolled);
        Assert.Contains("Scrolled down 500 px in the panel aside#side;", scrolled);
        Assert.Equal("500", await EvaluateString(browser, "String(Math.round(side.scrollTop))"));
        Assert.Equal("0", await EvaluateString(browser, "String(Math.round(hidden.scrollTop))"));

        // With only the clipped panel left, nothing that can be seen scrolls, and the tool says so instead of moving it.
        Assert.Equal("removed", await EvaluateString(browser, "side.remove(), 'removed'"));
        var none = await browser.DoAsync("scroll", "down", "500");
        output.WriteLine(none);
        Assert.Contains("Nothing scrolled:", none);
        Assert.Contains("visible panel", none);
        Assert.Equal("0", await EvaluateString(browser, "String(Math.round(hidden.scrollTop))"));
    });

    [SkippableFact]
    public Task ScrollMovesThePanelOnTopNotOneCoveredByAnOverlay() => WithIsolatedBrowserAsync("Lumi isolated overlay test", async browser =>
    {
        // A panel as large as the page lies under a veil; only the smaller drawer above the veil can be seen and reached.
        var rows = string.Concat(Enumerable.Range(1, 40).Select(i => $"<div style=\"height:30px\"><button>Side {i}</button></div>"));
        await OpenFixtureAsync(browser, "<!doctype html><html><head><style>html,body{margin:0;height:100%;overflow:hidden}" +
            "#big{position:absolute;inset:0;overflow:auto}#veil{position:fixed;inset:0;z-index:1;background:rgba(0,0,0,.4)}" +
            "#side{position:absolute;right:0;top:0;width:150px;height:150px;overflow:auto;z-index:2;background:#fff}" +
            "</style></head><body><main id=big><p>Behind the veil</p><div style=\"height:3000px\"></div></main>" +
            "<div id=veil></div><aside id=side>" + rows + "</aside></body></html>");

        var scrolled = await browser.DoAsync("scroll", "down", "500");
        output.WriteLine(scrolled);
        Assert.Contains("Scrolled down 500 px in the panel aside#side;", scrolled);
        Assert.Equal("500", await EvaluateString(browser, "String(Math.round(side.scrollTop))"));
        Assert.Equal("0", await EvaluateString(browser, "String(Math.round(big.scrollTop))"));
    });

    [SkippableFact]
    public Task LookListsTheDrawerInFrontBeforeThePanelItCovers() => WithIsolatedBrowserAsync("Lumi isolated drawer test", async browser =>
    {
        // An opaque veil covers a panel as large as the page, which holds a few controls, then only text, then more small
        // controls on screen than are checked for being covered, and the drawer in front of the veil scrolls: what the
        // drawer shows comes before what the veil hides, in the elements and in the text.
        const string head = "<!doctype html><html><head><style>html,body{margin:0;height:100%;overflow:hidden}" +
            ".r{height:50px}#big{position:absolute;inset:0;overflow:auto}#veil{position:fixed;inset:0;background:#333}" +
            "#drawer{position:fixed;right:0;top:0;bottom:0;width:320px;overflow:auto;background:#fff;z-index:2}" +
            ".s{width:20px;height:20px;padding:0;margin:0;font-size:6px}</style></head><body>";
        var drawer = string.Concat(Enumerable.Range(1, 60).Select(i => $"<div class=r>Drawer item {i} <button>Open {i}</button></div>"));
        foreach (var (perRow, size) in new[] { (4, ""), (0, ""), (25, " class=s") })
        {
            var covered = string.Concat(Enumerable.Range(1, 80).Select(i => $"<div class=r>Covered row {i}" + (perRow > 0 ? " " : "") +
                string.Concat(Enumerable.Range(0, perRow).Select(k => $"<button{size}>{(char)('A' + k)}{i}</button>")) + "</div>"));
            await OpenFixtureAsync(browser, head + "<main id=big>" + covered + "</main><div id=veil></div><aside id=drawer>" + drawer +
                "</aside></body></html>");

            var scrolled = await browser.DoAsync("scroll", "down", "500");
            output.WriteLine(scrolled);
            Assert.Contains("Scrolled down 500 px in the panel aside#drawer;", scrolled);
            Assert.Equal("0 500", await EvaluateString(browser, "Math.round(big.scrollTop) + ' ' + Math.round(drawer.scrollTop)"));
            // However small the view, the drawer shows its rows 11 to 15, and their controls come first, in order.
            var elements = Section(scrolled, "--- Elements ---").Split('\n');
            var first = elements.Skip(1).TakeWhile(line => line.Contains("text=\"Open ", StringComparison.Ordinal)).ToList();
            Assert.True(first.Count >= 5, string.Join('\n', elements));
            Assert.Contains("text=\"Open 11\"", first[0]);
            Assert.Contains("text=\"Open 15\"", first[4]);
            Assert.Contains("--- Text Preview (from the current scroll position) ---\nDrawer item 11 Open 11 Drawer item 12 ", scrolled);
        }

        // A drawer of plain text held in what the veil covers comes first in the text too: in the panel, which the tool
        // scrolls through the drawer, and in a page that scrolled itself, where the first control on screen is covered.
        var text = "<aside id=drawer>" + string.Concat(Enumerable.Range(1, 60).Select(i => $"<div class=r>Drawer item {i}</div>")) +
            "</aside>";
        await OpenFixtureAsync(browser, head + "<main id=big>" + string.Concat(Enumerable.Range(1, 80).Select(i =>
            $"<div class=r>Covered row {i}</div>")) + text + "</main><div id=veil></div></body></html>");
        var nested = await browser.DoAsync("scroll", "down", "500");
        output.WriteLine(nested);
        Assert.Contains("Scrolled down 500 px in the panel aside#drawer;", nested);
        Assert.Contains("--- Text Preview (from the current scroll position) ---\nDrawer item 11 Drawer item 12 ", nested);
        await OpenFixtureAsync(browser, "<!doctype html><html><head><style>body{margin:0}.r{height:50px}" +
            "#veil{position:fixed;inset:0;background:#333;z-index:1}" +
            "#drawer{position:fixed;right:0;top:0;bottom:0;width:320px;overflow:auto;background:#fff;z-index:2}</style></head><body>" +
            "<div id=wrap>" + string.Concat(Enumerable.Range(1, 200).Select(i =>
                $"<div class=r>Covered row {i} <a href=\"#r{i}\">Link {i}</a></div>")) + text + "</div><div id=veil></div>" +
            "<script>scrollTo(0, 500)</script></body></html>");
        var look = await browser.LookAsync();
        output.WriteLine(look);
        Assert.Contains("--- Text Preview (from the current scroll position) ---\nDrawer item 1 Drawer item 2 ", look);
    });

    [SkippableFact]
    public Task LookKeepsTheDrawerThatMovedWhenTheFirstControlIsInFront() => WithIsolatedBrowserAsync("Lumi isolated header and drawer test", async browser =>
    {
        // A header outside the veil holds the first controls on screen, so they are not covered, while the veil covers a
        // panel of controls and the drawer in front of it moved: the tool scrolls a drawer held in a wrapper that spans the
        // view and lets clicks through, or the page scrolled a drawer of its own, alone or after the panel behind it, even
        // one of plain text. What the drawer shows comes right after the header, in the elements and in the text.
        const string side = "right:0;top:40px;bottom:0;width:320px;overflow:auto;background:#fff";
        var items = string.Concat(Enumerable.Range(1, 60).Select(i => $"<div class=r>Drawer item {i} <button>Open {i}</button></div>"));
        var plain = $"<aside id=drawer style=\"position:fixed;{side};z-index:2\">" +
            string.Concat(Enumerable.Range(1, 60).Select(i => $"<div class=r>Drawer item {i}</div>")) + "</aside>";
        var page = "<!doctype html><html><head><style>html,body{margin:0;height:100%;overflow:hidden}.r{height:50px}" +
            ".t{height:20px;font-size:12px;white-space:nowrap}#big{position:absolute;inset:0;overflow:auto}" +
            "#veil{position:fixed;inset:0;background:#333;z-index:1}" +
            "header{position:fixed;top:0;left:0;right:0;height:40px;background:#eee;z-index:3}</style></head><body>" +
            "<header><button>Home</button> <button>Menu</button></header><main id=big>" + string.Concat(Enumerable.Range(1, 120).Select(i =>
                $"<div class=t>Background row {i} <button>A{i}</button><button>B{i}</button></div>")) + "</main><div id=veil></div>";
        var wrapped = "<div style=\"position:fixed;inset:0;pointer-events:none;z-index:2\">" +
            $"<aside id=drawer style=\"position:absolute;{side};pointer-events:auto\">{items}</aside></div>";
        var alone = $"<aside id=drawer style=\"position:fixed;{side};z-index:2\">{items}</aside>";
        foreach (var (drawer, script, state) in new[] { (wrapped, "", "0 500"), (alone, "drawer.scrollTop = 500", "0 500"),
            (alone, "big.scrollTop = 300; drawer.scrollTop = 500", "300 500"), (plain, "big.scrollTop = 300; drawer.scrollTop = 500", "300 500") })
        {
            await OpenFixtureAsync(browser, page + drawer + "<script>" + script + "</script></body></html>");
            var look = script.Length == 0 ? await browser.DoAsync("scroll", "down", "500") : await browser.LookAsync();
            output.WriteLine(look);
            if (script.Length == 0) Assert.Contains("Scrolled down 500 px in the panel aside#drawer;", look);
            Assert.Equal(state, await EvaluateString(browser, "Math.round(big.scrollTop) + ' ' + Math.round(drawer.scrollTop)"));
            var elements = Section(look, "--- Elements ---").Split('\n');
            Assert.True(elements.Length > 3, look);
            Assert.Contains("text=\"Home\"", elements[1]);
            Assert.Contains("text=\"Menu\"", elements[2]);
            if (drawer != plain) Assert.Contains("text=\"Open 11\"", elements[3]);
            Assert.Contains("--- Text Preview (from the current scroll position) ---\nHome Menu Drawer item 11 " +
                (drawer == plain ? "" : "Open 11 ") + "Drawer item 12 ", look);
        }
    });

    [SkippableFact]
    public Task LookKeepsATextOnlyDrawerWhenThePageOrAPanelBehindItIsScrolled() => WithIsolatedBrowserAsync("Lumi isolated scrolled document test", async browser =>
    {
        // The page scrolled a drawer of plain text in front of a veil over its records, with the document at the top or
        // scrolled too, so nothing on screen can be listed but the controls of a header in front of the veil. What the drawer
        // shows comes first in the text either way, whether the drawer scrolls itself, a list under its heading, or itself
        // inside a wrapper that spans the view, when a box of records behind the veil is scrolled too, when a grid behind the
        // veil holds more cells than the boxes looked through for a panel, and when the drawer is placed in a body as tall as
        // the view that the document scrolled past. A record partly behind a drawer that reaches the middle of the view can
        // show only a few pixels at the foot of the view, where nothing is hit at its lower corners: it is still covered. With
        // the document at the top, the box behind the veil is the first panel found scrolled, and the drawer still comes
        // first. The records clip their text, so the page does not scroll sideways at any scale.
        var items = string.Concat(Enumerable.Range(1, 60).Select(i => $"<div class=r>Drawer item {i}</div>"));
        var page = "<!doctype html><html><head><style>body{margin:0}.t{height:24px;white-space:nowrap;overflow:hidden}.r{height:42px}" +
            "#veil{position:fixed;inset:0;background:#333;z-index:1}" +
            "header{position:fixed;top:0;left:0;right:0;height:40px;background:#eee;z-index:3}" +
            "aside{position:fixed;top:0;right:0;bottom:0;width:320px;background:#fff;z-index:2}</style></head><body>" +
            string.Concat(Enumerable.Range(1, 300).Select(i =>
                $"<div class=t>Covered record {i}: invoice settled for account {1000 + i}, region west, team billing</div>")) +
            "<div id=veil></div>";
        var drawer = $"<aside id=list style=\"overflow:auto\">{items}</aside>";
        var boxed = string.Concat(Enumerable.Range(1, 40).Select(i => $"<div class=t>Boxed record {i}</div>")) + "</section>" + drawer;
        var headed = "<aside style=\"display:flex;flex-direction:column\"><h2 style=\"margin:0\">Activity</h2>" +
            $"<div id=list style=\"flex:1;overflow:auto\">{items}</div></aside>";
        const string both = "scrollTo(0, 504); list.scrollTop = 420", past = "scrollTo(0, 1500); list.scrollTop = 420",
            foot = "scrollTo(0, 500); list.scrollTop = 420";
        foreach (var (body, script, text) in new[]
        {
            (drawer, "list.scrollTop = 420", "Drawer item 11"),
            (drawer, both, "Drawer item 11"),
            (headed, both, "Activity Drawer item 11"),
            ($"<header><button>Home</button> <button>Menu</button></header><aside id=list style=\"top:40px;overflow:auto\">{items}</aside>",
                both, "Home Menu Drawer item 11"),
            ("<div style=\"position:fixed;inset:0;pointer-events:none;z-index:2\"><aside id=list style=\"position:absolute;" +
                $"overflow:auto;pointer-events:auto\">{items}</aside></div>", both, "Drawer item 11"),
            ("<section id=box style=\"position:absolute;top:520px;left:0;width:300px;height:200px;overflow:auto\">" + boxed,
                both + "; box.scrollTop = 200", "Drawer item 11"),
            ("<div style=\"position:fixed;inset:0;display:grid;grid-template-columns:repeat(20,1fr);grid-auto-rows:14px;" +
                "font-size:9px\">" + string.Concat(Enumerable.Range(1, 2000).Select(i => $"<div>c{i}</div>")) + "</div>" + headed,
                both, "Activity Drawer item 11"),
            ("<style>html,body{height:100%}</style>" + drawer, past, "Drawer item 11"),
            ($"<aside id=list style=\"width:60%;overflow:auto\">{items}</aside>", foot, "Drawer item 11"),
            ("<section id=box style=\"position:absolute;top:0;left:0;width:300px;height:200px;overflow:auto\">" + boxed,
                "box.scrollTop = 200; list.scrollTop = 420", "Drawer item 11"),
        })
        {
            await OpenFixtureAsync(browser, page + body + "<script>" + script + "</script></body></html>");
            var look = await browser.LookAsync();
            output.WriteLine(look);
            Assert.Equal(script.StartsWith(past, StringComparison.Ordinal) ? "1500 420" :
                script.StartsWith(both, StringComparison.Ordinal) ? "504 420" : script == foot ? "500 420" : "0 420",
                await EvaluateString(browser, "Math.round(scrollY) + ' ' + Math.round(list.scrollTop)"));
            Assert.Contains($"--- Text Preview (from the current scroll position) ---\n{text} Drawer item 12 ", look);
        }
    });

    [SkippableFact]
    public Task LookPreviewReadsTheDrawerInFrontBeforeTextLeftUnchecked() => WithIsolatedBrowserAsync("Lumi isolated dense grid test", async browser =>
    {
        // A veil covers the cells of a dense grid but not the space above them, so the grid is not covered as a whole, and
        // more cells are on screen than are checked for being covered. The drawer in front of the veil moved, by the tool or
        // by the page, and its text comes first in the preview, before the cells left unchecked.
        var page = "<!doctype html><html><head><style>html,body{margin:0;height:100%;overflow:hidden}.r{height:50px}" +
            "#big{position:absolute;inset:0;overflow:auto}#veil{position:fixed;inset:80px 0 0;background:#333;z-index:1}" +
            "#grid{display:grid;grid-template-columns:repeat(20,1fr);grid-auto-rows:14px;padding-top:80px;font-size:9px}" +
            "#drawer{position:fixed;right:0;top:0;bottom:0;width:320px;overflow:auto;background:#fff;z-index:2}</style></head>" +
            "<body><main id=big><div id=grid>" + string.Concat(Enumerable.Range(1, 2000).Select(i => $"<div>c{i}</div>")) +
            "</div></main><div id=veil></div><aside id=drawer>" + string.Concat(Enumerable.Range(1, 60).Select(i =>
                $"<div class=r>Drawer item {i} <button>Open {i}</button></div>")) + "</aside>";
        foreach (var script in new[] { "", "drawer.scrollTop = 500" })
        {
            await OpenFixtureAsync(browser, page + "<script>" + script + "</script></body></html>");
            var look = script.Length == 0 ? await browser.DoAsync("scroll", "down", "500") : await browser.LookAsync();
            output.WriteLine(look);
            if (script.Length == 0) Assert.Contains("Scrolled down 500 px in the panel aside#drawer;", look);
            Assert.Equal("0 500", await EvaluateString(browser, "Math.round(big.scrollTop) + ' ' + Math.round(drawer.scrollTop)"));
            Assert.Contains("text=\"Open 11\"", Section(look, "--- Elements ---").Split('\n')[1]);
            Assert.Contains("--- Text Preview (from the current scroll position) ---\nDrawer item 11 Open 11 Drawer item 12 ", look);
        }
    });

    [SkippableFact]
    public Task LookKeepsTheDrawerInFrontOfASparsePage() => WithIsolatedBrowserAsync("Lumi isolated sparse page test", async browser =>
    {
        // Only a few small tools at the top of the page lie under the veil, so beside the drawer the veil lies over nothing.
        // Under a header in front of it, the veil is empty and the page scrolled the drawer; or the veil holds the drawer and
        // a close button, the first tool on screen is covered, and the tool scrolls the drawer. What the drawer shows comes
        // right after what is in front of the veil, in the elements and in the text.
        const string side = "right:0;bottom:0;width:320px;overflow:auto;background:#fff";
        var items = string.Concat(Enumerable.Range(1, 60).Select(i => $"<div class=r>Drawer item {i} <button>Open {i}</button></div>"));
        var tools = "<div style=\"font-size:10px\">" + string.Concat(Enumerable.Range(1, 30).Select(i => $"<button>T{i}</button>")) +
            "</div>";
        var page = "<!doctype html><html><head><style>html,body{margin:0;height:100%;overflow:hidden}.r{height:50px}" +
            "#veil{position:fixed;inset:0;background:#333;z-index:1}</style></head><body>";
        foreach (var (body, script, front) in new[]
        {
            ("<header style=\"position:fixed;top:0;left:0;right:0;height:40px;background:#eee;z-index:3\"><button>Home</button> " +
                $"<button>Menu</button></header><div style=\"height:40px\"></div>{tools}<div id=veil></div>" +
                $"<aside id=drawer style=\"position:fixed;top:40px;{side};z-index:2\">{items}</aside>",
                "drawer.scrollTop = 500", "Home Menu"),
            (tools + "<div id=veil><button style=\"position:absolute;left:8px;bottom:8px\">Close</button>" +
                $"<aside id=drawer style=\"position:absolute;top:0;{side}\">{items}</aside></div>", "", "Close")
        })
        {
            await OpenFixtureAsync(browser, page + body + "<script>" + script + "</script></body></html>");
            var look = script.Length == 0 ? await browser.DoAsync("scroll", "down", "500") : await browser.LookAsync();
            output.WriteLine(look);
            if (script.Length == 0) Assert.Contains("Scrolled down 500 px in the panel aside#drawer;", look);
            Assert.Equal("500", await EvaluateString(browser, "String(Math.round(drawer.scrollTop))"));
            var elements = Section(look, "--- Elements ---").Split('\n');
            var expected = front.Split(' ').Append("Open 11").ToArray();
            Assert.True(elements.Length > expected.Length, look);
            for (var i = 0; i < expected.Length; i++) Assert.Contains($"text=\"{expected[i]}\"", elements[i + 1]);
            Assert.Contains($"--- Text Preview (from the current scroll position) ---\n{front} Drawer item 11 Open 11 Drawer item 12 ", look);
        }
    });

    [SkippableFact]
    public Task LookKeepsTheWholeDrawerInFrontWithAPositionedBodyOrInAShadowRoot() => WithIsolatedBrowserAsync("Lumi isolated drawer layer test", async browser =>
    {
        // The tool scrolls a drawer in front of a veil. A filter drawer over a grid of focusable cells holds a header and a
        // footer around a body that scrolls and is positioned only to place what it holds: all of the drawer comes before the
        // cells. A web component holds the veil and the drawer in its shadow root, under a header in front of them: what the
        // drawer shows comes right after the header. Both show in the elements and in the text.
        var items = string.Concat(Enumerable.Range(1, 60).Select(i => $"<div class=r>Drawer item {i} <button>Open {i}</button></div>"));
        var page = "<!doctype html><html><head><style>html,body{margin:0;height:100%;overflow:hidden}.r{height:50px}" +
            ".t{height:20px;font-size:12px;white-space:nowrap}#big{position:absolute;inset:0;overflow:auto}</style></head><body>";
        var filters = "<main id=big><div style=\"display:grid;grid-template-columns:repeat(20,1fr);grid-auto-rows:14px;font-size:9px\">" +
            string.Concat(Enumerable.Range(1, 2000).Select(i => $"<div role=gridcell tabindex=-1>c{i}</div>")) + "</div></main>" +
            "<div style=\"position:fixed;inset:0;background:#333;z-index:1\"></div><aside style=\"position:fixed;right:0;top:0;" +
            "bottom:0;width:320px;display:flex;flex-direction:column;background:#fff;z-index:2\"><div><button>Close filters</button> " +
            $"Filters</div><div id=dbody style=\"flex:1;overflow:auto;position:relative\">{items}</div><div><button>Apply filters" +
            "</button><button>Reset filters</button></div></aside>";
        var shadow = "<header style=\"position:fixed;top:0;left:0;right:0;height:40px;background:#eee;z-index:3\"><button>Home</button> " +
            "<button>Menu</button></header><main id=big>" + string.Concat(Enumerable.Range(1, 120).Select(i =>
                $"<div class=t>Background row {i} <button>A{i}</button><button>B{i}</button></div>")) + $"</main><x-drawer id=xd>{items}" +
            "</x-drawer><script>customElements.define('x-drawer', class extends HTMLElement { constructor() { super(); " +
            "this.attachShadow({mode:'open'}).innerHTML = '<style>:host{display:contents}.veil{position:fixed;inset:0;background:#333;" +
            "z-index:1}aside{position:fixed;right:0;top:40px;bottom:0;width:420px;overflow:auto;background:#fff;z-index:2}</style>" +
            "<div class=veil></div><aside id=panel><slot></slot></aside>'; } });</script>";
        foreach (var (body, panel, scroller, text, front, footer) in new[]
        {
            (filters, "div#dbody", "dbody", "Close filters Filters", new[] { "Close filters", "Open 11" }, new[] { "Apply filters", "Reset filters" }),
            (shadow, "aside#panel", "xd.shadowRoot.getElementById('panel')", "Home Menu", new[] { "Home", "Menu", "Open 11" }, new string[0])
        })
        {
            await OpenFixtureAsync(browser, page + body + "</body></html>");
            var look = await browser.DoAsync("scroll", "down", "500");
            output.WriteLine(look);
            Assert.Contains($"Scrolled down 500 px in the panel {panel};", look);
            Assert.Equal("0 500", await EvaluateString(browser, $"Math.round(big.scrollTop) + ' ' + Math.round({scroller}.scrollTop)"));
            var elements = Section(look, "--- Elements ---").Split('\n');
            Assert.True(elements.Length > front.Length, look);
            for (var i = 0; i < front.Length; i++) Assert.Contains($"text=\"{front[i]}\"", elements[i + 1]);
            var drawer = elements.TakeWhile(e => !e.Contains(" gridcell ")).ToArray();
            foreach (var control in footer) Assert.Contains(drawer, e => e.Contains($"text=\"{control}\""));
            Assert.Contains($"--- Text Preview (from the current scroll position) ---\n{text} Drawer item 11 Open 11 Drawer item 12 ", look);
        }
    });

    [SkippableFact]
    public Task LookListsRowsOnScreenBeforeControlsClippedAtTheSide() => WithIsolatedBrowserAsync("Lumi isolated clipped toolbar test", async browser =>
    {
        // The toolbar comes first in the document, but it shows only its first few tools and clips the rest at its right
        // edge, so once the list below it scrolls, the rows on screen come before the tools that are cut off.
        var tools = string.Concat(Enumerable.Range(1, 60).Select(i => $"<button>Tool {i}</button>"));
        var rows = string.Concat(Enumerable.Range(1, 200).Select(i => $"<div class=row><button>Row {i}</button></div>"));
        await OpenFixtureAsync(browser, "<!doctype html><html><head><style>html,body{margin:0;height:100%;overflow:hidden}" +
            "#tools{height:40px;width:300px;overflow:hidden;white-space:nowrap}#tools button{width:90px}" +
            "#list{position:absolute;top:40px;bottom:0;left:0;right:0;overflow:auto}.row{height:50px}" +
            "</style></head><body><nav id=tools>" + tools + "</nav><main id=list>" + rows + "</main></body></html>");

        var scrolled = await browser.DoAsync("scroll", "down", "500");
        output.WriteLine(scrolled);
        Assert.Contains("Scrolled down 500 px in the panel main#list;", scrolled);
        var elements = Section(scrolled, "--- Elements ---").Split('\n');
        Assert.Contains(elements, line => line.Contains("text=\"Row 11\"", StringComparison.Ordinal));
        Assert.Contains("text=\"Row 11\"", elements.First(line => line.Contains("text=\"Row ", StringComparison.Ordinal)));
        Assert.Contains("text=\"Tool 1\"", elements[1]);
        var firstRow = Array.FindIndex(elements, line => line.Contains("text=\"Row 11\"", StringComparison.Ordinal));
        var clippedTool = Array.FindIndex(elements, line => line.Contains("text=\"Tool 10\"", StringComparison.Ordinal));
        Assert.True(clippedTool < 0 || clippedTool > firstRow, string.Join('\n', elements));
    });

    [SkippableFact]
    public Task LookStartsAtTheRowsOnScreenOfAPanelThePageScrolled() => WithIsolatedBrowserAsync("Lumi isolated sidebar test", async browser =>
    {
        // The page scrolled its sidebar, beside the center of the view, before the tool scrolled anything: a sidebar of
        // links, then one of plain text, where nothing on screen that look can list shows the scroll.
        foreach (var links in new[] { true, false })
        {
            var rows = string.Concat(Enumerable.Range(1, 100).Select(i =>
                links ? $"<div class=row><a href=#s{i}>Side {i}</a></div>" : $"<div class=row>Side {i}</div>"));
            await OpenFixtureAsync(browser, "<!doctype html><html><head><style>html,body{margin:0;height:100%;overflow:hidden}" +
                "#side{position:absolute;left:0;top:0;bottom:0;width:120px;overflow:auto}.row{height:50px}" +
                "#main{position:absolute;left:120px;right:0;top:0;bottom:0}</style></head><body><aside id=side>" + rows +
                "</aside><main id=main><button>Compose</button> Main content</main><script>side.scrollTop = 500</script></body></html>");
            Assert.Equal("500", await EvaluateString(browser, "String(Math.round(side.scrollTop))"));

            var look = await browser.LookAsync();
            output.WriteLine(look);
            var elements = Section(look, "--- Elements ---").Split('\n');
            Assert.Contains(links ? "text=\"Side 11\"" : "text=\"Compose\"", elements[1]);
            Assert.Contains(elements, line => line.Contains("text=\"Compose\"", StringComparison.Ordinal));
            Assert.Contains("--- Text Preview (from the current scroll position) ---\nSide 11 Side 12 ", look);
        }
    });

    [SkippableFact]
    public Task ScrolledPreviewKeepsInlineTextAsItReads() => WithIsolatedBrowserAsync("Lumi isolated inline text test", async browser =>
    {
        await OpenFixtureAsync(browser, "<!doctype html><html><body style=\"margin:0\"><div style=\"height:1000px\">Intro</div>" +
            "<p>Price: <span>$1</span>,299<sup>.99</sup></p><div>In stock<br>Ships <b>today</b></div><div>Free returns</div>" +
            "<div style=\"height:2000px\">Footer</div></body></html>");

        var scrolled = await browser.DoAsync("scroll", "down", "900");
        output.WriteLine(scrolled);
        Assert.Contains("Scrolled down 900 px in the page;", scrolled);
        // Text split across inline markup reads as it renders, while the end of a block or a line break still separates it.
        Assert.Contains("--- Text Preview (from the current scroll position) ---\n" +
            "Price: $1,299.99 In stock Ships today Free returns Footer", scrolled);
    });

    [SkippableFact]
    public Task ScrolledPreviewKeepsFixedNoticesOfASectionScrolledAway() => WithIsolatedBrowserAsync("Lumi isolated fixed notice test", async browser =>
    {
        await OpenFixtureAsync(browser, "<!doctype html><html><body style=\"margin:0\"><section style=\"height:1500px\">" +
            "<h2 style=\"margin:0\">Section one</h2><div role=alert style=\"position:fixed;left:0;bottom:0\">Session ends soon " +
            "<button>Extend</button></div><div role=status style=\"position:fixed;right:0;top:0\">Draft saved</div></section>" +
            "<section style=\"height:1500px\"><h2 style=\"margin:0\">Section two</h2><p>Later text</p></section></body></html>");

        var scrolled = await browser.DoAsync("scroll", "down", "1500");
        output.WriteLine(scrolled);
        Assert.Contains("Scrolled down 1500 px in the page;", scrolled);
        Assert.Contains("text=\"Extend\"", Section(scrolled, "--- Elements ---"));
        // The notices on screen are read even though the section that holds them scrolled away; its heading is not.
        var preview = Section(scrolled, "--- Text Preview (from the current scroll position) ---");
        Assert.Contains("---\nSession ends soon Extend Draft saved Section two Later text", preview);
        Assert.DoesNotContain("Section one", preview);
    });

    [SkippableFact]
    public Task ScrolledPreviewReadsTextPlacedIntoViewFromALongRunOfRows() => WithIsolatedBrowserAsync("Lumi isolated long run test", async browser =>
    {
        // Among hundreds or thousands of rows, a notice fixed to the window or a label that the list places comes into view
        // while the rows around it in the document are far from the view. Text from far above is read first, and text from
        // far below right after the last row on screen.
        static string Rows(int from, int count) =>
            string.Concat(Enumerable.Range(from, count).Select(i => $"<div class=r>Row {i}</div>"));
        async Task<string> PreviewAsync(int before, string label, int scroll)
        {
            await OpenFixtureAsync(browser, "<!doctype html><html><head><style>body{margin:0}.r{height:24px}#list{position:relative}" +
                "</style></head><body><div id=list>" + Rows(1, before) + label + Rows(before + 1, 250) + "</div></body></html>");
            var scrolled = await browser.DoAsync("scroll", "down", $"{scroll}");
            output.WriteLine(scrolled);
            Assert.Contains($"Scrolled down {scroll} px in the page;", scrolled);
            return Section(scrolled, "--- Text Preview (from the current scroll position) ---");
        }

        Assert.Contains("---\nFixed in run Row 301 Row 302 ",
            await PreviewAsync(150, "<div style=\"position:fixed;right:10px;top:10px\">Fixed in run</div>", 7200));
        Assert.Contains("---\nPositioned label Row 301 Row 302 ",
            await PreviewAsync(150, "<div style=\"position:absolute;left:150px;top:7300px\">Positioned label</div>", 7200));
        var below = await PreviewAsync(1500, "<div style=\"position:absolute;left:150px;top:2500px\">Positioned label</div>", 2400);
        var last = (2400 + int.Parse(await EvaluateString(browser, "String(document.documentElement.clientHeight)")) - 1) / 24 + 1;
        Assert.Contains($" Row {last} Positioned label Row {last + 1} ", below);

        // So it is in a panel of only text that the page scrolled itself, away from the center of the view.
        await OpenFixtureAsync(browser, "<!doctype html><html><head><style>html,body{margin:0;height:100%;overflow:hidden}.r{height:24px}" +
            "#side{position:absolute;left:0;top:0;width:300px;height:200px;overflow:auto}</style></head><body><div id=side>" +
            Rows(1, 2499) + "<div style=\"position:fixed;left:20px;bottom:10px\">Fixed notice</div>" + Rows(2500, 501) +
            "</div><main style=\"margin-left:300px\">Main text</main><script>side.scrollTop = 3000</script></body></html>");
        var look = await browser.LookAsync();
        output.WriteLine(look);
        Assert.Contains("--- Text Preview (from the current scroll position) ---\nRow 126 Row 127 ", look);
        Assert.Contains(" Row 134 Fixed notice Main text Row 135 ", look);
    });

    [SkippableFact]
    public Task ScrollByZeroPixelsMovesNothing() => WithIsolatedBrowserAsync("Lumi isolated zero scroll test", async browser =>
    {
        await OpenFixtureAsync(browser, "<!doctype html><html><body style=\"margin:0\"><div style=\"height:3000px\">Long page</div></body></html>");
        Assert.Contains("Scrolled down 500 px in the page;", await browser.DoAsync("scroll", "down", "500"));

        foreach (var direction in new[] { "down", "up" })
        {
            var still = await browser.DoAsync("scroll", direction, "0");
            output.WriteLine(still);
            Assert.Contains("Nothing scrolled: the requested distance was 0 px.", still);
            Assert.DoesNotContain("Error:", still);
            Assert.Equal("500", await EvaluateString(browser, "String(Math.round(scrollY))"));
        }
        Assert.Contains("Nothing scrolled: the requested distance was 0 px.", await browser.ScrollAsync("down", 0));
        Assert.Equal("500", await EvaluateString(browser, "String(Math.round(scrollY))"));
    });

    [SkippableFact]
    public Task ScrollLeavesAPanelBehindAModalAlone() => WithIsolatedBrowserAsync("Lumi isolated modal test", async browser =>
    {
        // The dialog and the backdrop are in the panel in the document, but they are fixed to the window, so like a mouse
        // wheel over them, scrolling there does not reach the panel behind them.
        var paragraphs = string.Concat(Enumerable.Range(1, 100).Select(i => $"<p>Para {i}</p>"));
        await OpenFixtureAsync(browser, "<!doctype html><html><head><style>html,body{margin:0;height:100%;overflow:hidden}" +
            "#app{height:100%;overflow:auto}</style></head><body><div id=app>" + paragraphs +
            "<dialog id=modal><p>Delete this file?</p><button>Delete</button></dialog></div>" +
            "<script>modal.showModal()</script></body></html>");
        var dialog = await browser.DoAsync("scroll", "down", "300");
        output.WriteLine(dialog);
        Assert.Contains("Nothing scrolled: neither the page nor a visible panel is scrollable.", dialog);
        Assert.Equal("0", await EvaluateString(browser, "String(Math.round(app.scrollTop))"));

        // A modal that scrolls is what moves.
        Assert.Equal("long", await EvaluateString(browser, "modal.style.cssText = 'max-height:200px;overflow:auto', " +
            "modal.insertAdjacentHTML('beforeend', '<p>Term</p>'.repeat(60)), 'long'"));
        var inDialog = await browser.DoAsync("scroll", "down", "300");
        output.WriteLine(inDialog);
        Assert.Contains("Scrolled down 300 px in the panel dialog#modal;", inDialog);
        Assert.Equal("300", await EvaluateString(browser, "String(Math.round(modal.scrollTop))"));
        Assert.Equal("0", await EvaluateString(browser, "String(Math.round(app.scrollTop))"));

        Assert.Equal("backdrop", await EvaluateString(browser, "modal.close(), app.insertAdjacentHTML('beforeend', " +
            "'<div id=backdrop style=\"position:fixed;inset:0;background:rgba(0,0,0,.4)\"></div>'), 'backdrop'"));
        var backdrop = await browser.DoAsync("scroll", "down", "300");
        output.WriteLine(backdrop);
        Assert.Contains("Nothing scrolled: neither the page nor a visible panel is scrollable.", backdrop);
        Assert.Equal("0", await EvaluateString(browser, "String(Math.round(app.scrollTop))"));

        Assert.Equal("removed", await EvaluateString(browser, "backdrop.remove(), 'removed'"));
        Assert.Contains("Scrolled down 300 px in the panel div#app;", await browser.DoAsync("scroll", "down", "300"));
        Assert.Equal("300", await EvaluateString(browser, "String(Math.round(app.scrollTop))"));
    });

    [SkippableFact]
    public Task ScrollMovesTheBodyOfAModalOverAPageThatScrolls() => WithIsolatedBrowserAsync("Lumi isolated modal body test", async browser =>
    {
        // The page behind can scroll and is more than twice the size of the body of the modal, yet like a mouse wheel at the
        // center, scrolling moves that body: in a <dialog> opened with showModal(), in a box on a fixed backdrop, in a
        // popover, then in a dialog scrolled to its end, where the small list at the center still comes before the page.
        var terms = string.Concat(Enumerable.Range(1, 30).Select(i => $"<p style=\"height:40px;margin:0\">Term {i}</p>"));
        var body = "<div id=terms style=\"height:200px;overflow:auto\">" + terms + "</div><button>Accept</button>";
        foreach (var modal in new[]
        {
            "<dialog id=modal style=\"width:400px\">" + body + "</dialog><script>modal.showModal()</script>",
            "<div style=\"position:fixed;inset:0;display:grid;place-items:center;background:rgba(0,0,0,.4)\">" +
                "<div style=\"width:400px;background:#fff\">" + body + "</div></div>",
            "<div id=pop popover style=\"width:400px\">" + body + "</div><script>pop.showPopover()</script>",
            "<dialog id=modal style=\"width:500px;height:400px;padding:0\"><div style=\"height:600px\">Header text</div>" +
                "<div id=terms style=\"height:150px;overflow:auto\">" + terms + "</div><div style=\"height:100px\">Footer</div>" +
                "</dialog><script>modal.showModal(); modal.scrollTop = modal.scrollHeight</script>",
        })
        {
            await OpenFixtureAsync(browser, "<!doctype html><html><body style=\"margin:0\"><div style=\"height:5000px\">" +
                "Page text <button>Behind</button></div>" + modal + "</body></html>");
            var scrolled = await browser.DoAsync("scroll", "down", "300");
            output.WriteLine(scrolled);
            Assert.Contains("Scrolled down 300 px in the panel div#terms;", scrolled);
            Assert.Equal("300 0", await EvaluateString(browser, "Math.round(terms.scrollTop) + ' ' + Math.round(scrollY)"));
        }
    });

    [SkippableFact]
    public Task ScrollMovesThePageWhenTheCenterIsOnTheBackdropOrBorderOfAModal() => WithIsolatedBrowserAsync("Lumi isolated modal backdrop test", async browser =>
    {
        // The center of the view is on the backdrop of a modal drawer at the left, or on its border, not inside it, so like a
        // mouse wheel there, scrolling moves the page behind it, though the drawer can scroll too: a drawer 300 px wide, one
        // exactly half the view wide, whose right edge is at the center and whose area is half the page's, one whose right
        // border is at the center, then a sheet at the top whose bottom border is at the center, where the hit is a term the
        // sheet clips under that border.
        var terms = string.Concat(Enumerable.Range(1, 60).Select(i => $"<p style=\"height:40px;margin:0\">Term {i}</p>"));
        foreach (var style in new[]
        {
            "width:300px",
            "width:50vw;max-width:none;border:0;scrollbar-width:none",
            "box-sizing:border-box;width:calc(50vw + 5px);max-width:none;border-width:0 10px 0 0",
            "box-sizing:border-box;width:600px;max-width:none;height:calc(50vh + 5px);border-width:0 0 10px 0",
        })
        {
            await OpenFixtureAsync(browser, "<!doctype html><html><body style=\"margin:0\"><div style=\"height:5000px\">" +
                "Page text <button>Behind</button></div><dialog id=drawer style=\"margin:0;height:100vh;max-height:none;" +
                "padding:0;" + style + "\">" + terms + "<button>Close</button></dialog>" +
                "<script>drawer.showModal(); drawer.scrollTop = 0</script></body></html>");
            var scrolled = await browser.DoAsync("scroll", "down", "300");
            output.WriteLine(scrolled);
            Assert.Contains("Scrolled down 300 px in the page;", scrolled);
            Assert.Equal("0 300", await EvaluateString(browser, "Math.round(drawer.scrollTop) + ' ' + Math.round(scrollY)"));
        }
    });

    [SkippableFact]
    public Task ScrollStopsAtAPanelThatHoldsItsOverscroll() => WithIsolatedBrowserAsync("Lumi isolated overscroll test", async browser =>
    {
        // The list at the center of a modal dialog is at its end. Like a mouse wheel there, scrolling goes on to the page
        // behind the dialog, unless the list's overscroll-behavior holds it there, and then nothing moves.
        var terms = string.Concat(Enumerable.Range(1, 30).Select(i => $"<p style=\"height:40px;margin:0\">Term {i}</p>"));
        const string held = "Nothing scrolled: the panel div#terms is already at the bottom (showing 1000-1200 of 1200 px). " +
            "Its overscroll-behavior keeps the page behind it from scrolling, as it does for a mouse wheel there.";
        foreach (var (overscroll, expected, state) in new[]
        {
            ("contain", held, "1000 0"),
            ("none", held, "1000 0"),
            ("auto", "Scrolled down 300 px in the page;", "1000 300"),
        })
        {
            await OpenFixtureAsync(browser, "<!doctype html><html><body style=\"margin:0\"><div style=\"height:5000px\">" +
                "Page text <button>Behind</button></div><dialog id=modal style=\"width:400px\"><div id=terms style=\"height:200px;" +
                "overflow:auto;overscroll-behavior:" + overscroll + "\">" + terms + "</div><button>Accept</button></dialog>" +
                "<script>modal.showModal(); terms.scrollTop = 1e6</script></body></html>");
            var scrolled = await browser.DoAsync("scroll", "down", "300");
            output.WriteLine(scrolled);
            Assert.Contains(expected, scrolled);
            Assert.Equal(state, await EvaluateString(browser, "Math.round(terms.scrollTop) + ' ' + Math.round(scrollY)"));
        }

        // At its top, the list holds the page as it scrolls up.
        Assert.Equal("1000", await EvaluateString(browser, "terms.style.overscrollBehavior = 'contain', terms.scrollTop = 0, " +
            "scrollTo(0, 1000), String(Math.round(scrollY))"));
        var up = await browser.DoAsync("scroll", "up", "300");
        output.WriteLine(up);
        Assert.Contains("Nothing scrolled: the panel div#terms is already at the top (showing 0-200 of 1200 px). " +
            "Its overscroll-behavior keeps the page behind it from scrolling", up);
        Assert.Equal("0 1000", await EvaluateString(browser, "Math.round(terms.scrollTop) + ' ' + Math.round(scrollY)"));

        // On a locked page, a panel at the center that holds its overscroll keeps the larger panel around it still.
        await OpenFixtureAsync(browser, "<!doctype html><html><head><style>html,body{margin:0;height:100%;overflow:hidden}" +
            "</style></head><body><main id=outer style=\"position:absolute;inset:0;overflow:auto\"><div style=\"height:40px\">" +
            "Outer top</div><div id=inner style=\"width:300px;height:300px;margin:0 auto;overflow:auto;overscroll-behavior:contain\">" +
            terms + "</div><div style=\"height:3000px\">Outer more <button>More</button></div></main>" +
            "<script>inner.scrollTop = 1e6</script></body></html>");
        var nested = await browser.DoAsync("scroll", "down", "300");
        output.WriteLine(nested);
        Assert.Contains("Nothing scrolled: the panel div#inner is already at the bottom (showing 900-1200 of 1200 px). Its " +
            "overscroll-behavior keeps the panel main#outer behind it from scrolling, as it does for a mouse wheel there.", nested);
        Assert.Equal("900 0", await EvaluateString(browser, "Math.round(inner.scrollTop) + ' ' + Math.round(outer.scrollTop)"));

        // A shell that holds its overscroll still lets the sidebar inside it scroll, when the center of the view is on a
        // map that cannot.
        var side = string.Concat(Enumerable.Range(1, 60).Select(i =>
            $"<div style=\"height:40px\">Side {i} <button>S{i}</button></div>"));
        foreach (var shell in new[]
        {
            "html,body{margin:0;height:100%;overflow:hidden;overscroll-behavior:none}#app{display:flex;height:100%}",
            "body{margin:0}#app{display:flex;height:100vh;overflow:hidden;overscroll-behavior:none}",
        })
        {
            await OpenFixtureAsync(browser, "<!doctype html><html><head><style>" + shell + "</style></head><body><div id=app>" +
                "<div id=map style=\"flex:1\">Map canvas</div><aside id=side style=\"width:120px;overflow:auto\">" + side +
                "</aside></div></body></html>");
            var map = await browser.DoAsync("scroll", "down", "300");
            output.WriteLine(map);
            Assert.Contains("Scrolled down 300 px in the panel aside#side;", map);
            Assert.Equal("300", await EvaluateString(browser, "String(Math.round(side.scrollTop))"));
        }
    });

    [SkippableFact]
    public Task ScrolledPreviewReadsEveryColumnOnScreen() => WithIsolatedBrowserAsync("Lumi isolated columns test", async browser =>
    {
        // The paragraphs are in a wrapper inside the two columns, so in the document the top of the second column comes
        // long after the first column runs on below the view.
        var paragraphs = string.Concat(Enumerable.Range(1, 1200).Select(i => $"<p>Para {i}</p>"));
        await OpenFixtureAsync(browser, "<!doctype html><html><head><style>body{margin:0}p{margin:0;line-height:20px}</style>" +
            "</head><body><div style=\"columns:2\"><div>" + paragraphs + "</div></div></body></html>");

        var scrolled = await browser.DoAsync("scroll", "down", "2000");
        output.WriteLine(scrolled);
        Assert.Contains("Scrolled down 2000 px in the page;", scrolled);
        var preview = Section(scrolled, "--- Text Preview (from the current scroll position) ---");
        Assert.Contains("---\nPara 101 Para 102 ", preview);
        Assert.Contains(" Para 701 Para 702 ", preview);
    });

    [SkippableFact]
    public Task ScrolledPreviewKeepsTheStickyHeaderOfATable() => WithIsolatedBrowserAsync("Lumi isolated sticky header test", async browser =>
    {
        // The header cells stick to the top of the view, or of the panel, while their row scrolls away with the table.
        var rows = string.Concat(Enumerable.Range(1, 300).Select(i => $"<tr><td>Item {i}</td><td>{i}.00</td></tr>"));
        var table = "<table><thead><tr><th>Name</th><th>Price</th></tr></thead><tbody>" + rows + "</tbody></table>";
        const string style = "th{position:sticky;top:0;background:#fff}td,th{height:20px;padding:0}";
        await OpenFixtureAsync(browser, "<!doctype html><html><head><style>body{margin:0}" + style + "</style></head><body>" +
            table + "</body></html>");
        var page = await browser.DoAsync("scroll", "down", "2000");
        output.WriteLine(page);
        Assert.Contains("Scrolled down 2000 px in the page;", page);
        Assert.Contains("--- Text Preview (from the current scroll position) ---\nName Price Item ", page);

        await OpenFixtureAsync(browser, "<!doctype html><html><head><style>html,body{margin:0;height:100%;overflow:hidden}" +
            "header{height:60px}#panel{height:400px;overflow:auto}" + style + "</style></head><body><header>Orders</header>" +
            "<main id=panel>" + table + "</main></body></html>");
        var panel = await browser.DoAsync("scroll", "down", "2000");
        output.WriteLine(panel);
        Assert.Contains("Scrolled down 2000 px in the panel main#panel;", panel);
        Assert.Contains("--- Text Preview (from the current scroll position) ---\nOrders Name Price Item ", panel);
    });

    [SkippableFact]
    public Task ScrollMovesTheHostOfSlottedAbsoluteRows() => WithIsolatedBrowserAsync("Lumi isolated slotted rows test", async browser =>
    {
        // As in a virtual list component, the host scrolls and a box in its shadow root places the rows slotted into it.
        // The rows' offsetParent is the body, which does not reveal the shadow tree, yet the host holds and scrolls them.
        var rows = string.Concat(Enumerable.Range(0, 100).Select(i =>
            $"<div class=row style=\"top:{i * 30}px\"><button>Row {i + 1}</button></div>"));
        foreach (var locked in new[] { true, false })
        {
            await OpenFixtureAsync(browser, "<!doctype html><html><head><style>" +
                (locked ? "html,body{height:100%;overflow:hidden}" : "") + "body{margin:0}header{height:120px}" +
                "#host{display:block;height:360px;overflow-y:auto}.row{position:absolute;left:0;right:0;height:30px}" +
                "</style></head><body><header>Header text</header><div id=host>" + rows + "</div>" +
                (locked ? "" : "<div style=\"height:2000px\">After</div>") + "<script>host.attachShadow({mode:'open'})" +
                ".innerHTML = '<div style=\"position:relative;height:3000px\"><slot></slot></div>'</script></body></html>");

            // Like a mouse wheel over the rows, scrolling moves the host, and not the page around it.
            var scrolled = await browser.DoAsync("scroll", "down", "300");
            output.WriteLine(scrolled);
            Assert.Contains("Scrolled down 300 px in the panel div#host;", scrolled);
            Assert.Equal("300 0", await EvaluateString(browser, "Math.round(host.scrollTop) + ' ' + Math.round(scrollY)"));
            // Rows 7 to 10 are still inside the window, but the host clips them away behind the header.
            Assert.Contains("text=\"Row 11\"", Section(scrolled, "--- Elements ---").Split('\n')[1]);
            Assert.Contains("--- Text Preview (from the current scroll position) ---\nHeader text Row 11 Row 12 ", scrolled);
        }
    });

    // These fixtures place panels and modal borders relative to a 780 x 560 CSS pixel viewport.
    private static void SetScrollViewport(BrowserService browser)
    {
        browser.SyncRasterizationScale(1);
        browser.SetBounds(0, 0, 780, 560);
    }

    // Runs a check in a real WebView2 on its own window and profile, sized like the scroll test above.
    private async Task WithIsolatedBrowserAsync(string title, Func<BrowserService, Task> check)
    {
        Skip.IfNot(Environment.UserInteractive, "Real WebView2 requires an interactive Windows desktop.");
        try
        {
            CoreWebView2Environment.GetAvailableBrowserVersionString();
        }
        catch (WebView2RuntimeNotFoundException)
        {
            Skip.If(true, "WebView2 runtime is not installed.");
        }

        var root = Path.Combine(Path.GetTempPath(), "Lumi-browser-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Exception? failure = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));

        await session.RunAsync(async () =>
        {
            Window? window = null;
            BrowserService? browser = null;
            try
            {
                window = new Window { Title = title, Width = 800, Height = 600 };
                window.Show();
                browser = new BrowserService(Path.Combine(root, "profile"));
                browser.SetParentHwnd(window.TryGetPlatformHandle()!.Handle);
                SetScrollViewport(browser);
                await check(browser);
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

    private async Task OpenFixtureAsync(BrowserService browser, string html)
    {
        Assert.Contains("Navigation: completed.",
            await browser.OpenAndSnapshotAsync("data:text/html;charset=utf-8," + Uri.EscapeDataString(html)));
        // The fixtures are laid out for this viewport; it is logged in case another scale changes it.
        output.WriteLine("Viewport: " + await EvaluateString(browser, "innerWidth + 'x' + innerHeight + ' at ' + devicePixelRatio"));
    }

    private static string Section(string text, string marker)
    {
        Assert.Contains(marker, text);
        return text[text.IndexOf(marker, StringComparison.Ordinal)..];
    }

    private async Task VerifyHardwareWebView(BrowserService browser, string phase)
    {
        var webView = browser.WebView ?? throw new InvalidOperationException("No live WebView for the GPU check.");
        var expression = """
            (async () => {
                const canvas = document.createElement('canvas');
                canvas.width = canvas.height = 128;
                canvas.style.cssText = 'position:fixed;left:0;top:0;width:128px;height:128px;z-index:2147483647';
                document.body.append(canvas);
                const gl = canvas.getContext('webgl', { preserveDrawingBuffer: true });
                if (!gl) throw new Error('WebView2 did not provide a WebGL context');
                try {
                    const info = gl.getExtension('WEBGL_debug_renderer_info');
                    if (!info) throw new Error('The actual WebGL renderer could not be identified');
                    for (let frame = 0; frame < 24; frame++) {
                        await new Promise(resolve => requestAnimationFrame(resolve));
                        gl.clearColor(0.25, 0.5, 0.75, 1);
                        gl.clear(gl.COLOR_BUFFER_BIT);
                        gl.finish();
                    }
                    const pixel = new Uint8Array(4);
                    gl.readPixels(0, 0, 1, 1, gl.RGBA, gl.UNSIGNED_BYTE, pixel);
                    return { renderer: gl.getParameter(info.UNMASKED_RENDERER_WEBGL), frames: 24, pixel: [...pixel] };
                } finally {
                    gl.getExtension('WEBGL_lose_context')?.loseContext();
                    canvas.remove();
                }
            })()
            """;
        var parameters = JsonSerializer.Serialize(new
        {
            expression,
            awaitPromise = true,
            returnByValue = true,
            timeout = 15000
        });
        var response = await webView.CallDevToolsProtocolMethodAsync("Runtime.evaluate", parameters)
            .WaitAsync(TimeSpan.FromSeconds(20));
        using var document = JsonDocument.Parse(response);
        Assert.False(document.RootElement.TryGetProperty("exceptionDetails", out _), response);
        var result = document.RootElement.GetProperty("result").GetProperty("value");
        var renderer = result.GetProperty("renderer").GetString();
        Assert.False(string.IsNullOrWhiteSpace(renderer), response);
        foreach (var software in new[] { "SwiftShader", "Software", "WARP", "Basic Render", "llvmpipe", "softpipe" })
            Assert.DoesNotContain(software, renderer!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(24, result.GetProperty("frames").GetInt32());
        var pixel = result.GetProperty("pixel").EnumerateArray().Select(value => value.GetInt32()).ToArray();
        Assert.Equal(4, pixel.Length);
        Assert.InRange(pixel[0], 60, 68);
        Assert.InRange(pixel[1], 124, 132);
        Assert.InRange(pixel[2], 187, 195);
        Assert.Equal(255, pixel[3]);
        var processes = webView.Environment.GetProcessInfos();
        Assert.Contains(processes, process => process.Kind == CoreWebView2ProcessKind.Gpu);
        output.WriteLine($"GPU {phase}: {renderer}; 24 completed frames; pixel {string.Join(',', pixel)}.");
        output.WriteLine("Owned WebView2 processes: " +
            string.Join(", ", processes.Select(process => $"{process.Kind}:{process.ProcessId}")));
    }

    private static async Task VerifyRoundedClipping(BrowserService browser, Window window, string root)
    {
        var parent = window.TryGetPlatformHandle()!.Handle;
        var detached = new Window { Title = "Lumi isolated rounded browser transfer", Width = 800, Height = 600 };
        try
        {
            browser.SetBounds(10, 20, 420, 320, cornerRadiusPx: 24);
            var first = Assert.Single(GetBrowserWindows(parent));
            var initialTab = browser.ActiveTabId;

            await browser.ManageTabsAsync("new");
            var secondTab = browser.ActiveTabId;
            var second = Assert.Single(GetBrowserWindows(parent).Except([first]));
            AssertRoundedRegion(second, 420, 320, 24);
            AssertRoundedRegion(first, 420, 320, 24);
            await browser.ManageTabsAsync("switch", initialTab);
            AssertRoundedRegion(first, 420, 320, 24);

            await using var otherChat = new BrowserService(Path.Combine(root, "profile"));
            otherChat.SetBounds(450, 20, 300, 240, cornerRadiusPx: 16);
            await otherChat.InitializeAsync(parent);
            var third = Assert.Single(GetBrowserWindows(parent).Except([first, second]));
            AssertRoundedRegion(third, 300, 240, 16);
            AssertRoundedRegion(first, 420, 320, 24);
            AssertRoundedRegion(second, 420, 320, 24);

            var existingWindows = GetBrowserWindows(parent);
            var existingTabs = browser.Tabs.Select(tab => tab.Id).ToHashSet();
            await Task.WhenAll(browser.ManageTabsAsync("new"), browser.ManageTabsAsync("new"));
            var concurrentWindows = GetBrowserWindows(parent).Except(existingWindows).ToArray();
            Assert.Equal(2, concurrentWindows.Length);
            foreach (var child in concurrentWindows)
                AssertRoundedRegion(child, 420, 320, 24);
            foreach (var tab in browser.Tabs.Where(tab => !existingTabs.Contains(tab.Id)))
                await browser.ManageTabsAsync("close", tab.Id);
            await browser.ManageTabsAsync("switch", initialTab);

            browser.SyncRasterizationScale(1.25);
            browser.SetBounds(20, 30, 500, 360, cornerRadiusPx: 30);
            AssertRoundedRegion(first, 500, 360, 30);
            AssertRoundedRegion(second, 500, 360, 30);
            AssertRoundedRegion(third, 300, 240, 16);

            browser.SetBounds(20, 30, 500, 360);
            AssertNoWindowRegion(first);
            AssertNoWindowRegion(second);
            AssertRoundedRegion(third, 300, 240, 16);

            detached.Show();
            var detachedParent = detached.TryGetPlatformHandle()!.Handle;
            browser.SetParentHwnd(detachedParent);
            browser.SetBounds(10, 20, 440, 300, cornerRadiusPx: 20);
            Assert.Equal(2, GetBrowserWindows(detachedParent).Count);
            AssertRoundedRegion(first, 440, 300, 20);
            AssertRoundedRegion(second, 440, 300, 20);
            AssertRoundedRegion(third, 300, 240, 16);

            var transferredController = browser.Controller;
            browser.SetControllerVisible(true);
            Assert.True(transferredController!.IsVisible);
            browser.ReparentFromClosingWindow(parent, parent);
            Assert.Same(transferredController, browser.Controller);
            Assert.Equal(detachedParent, browser.Controller!.ParentWindow);
            Assert.True(browser.Controller.IsVisible, "Closing another window must not hide this browser.");
            browser.ReparentFromClosingWindow(detachedParent, parent);
            Assert.Same(transferredController, browser.Controller);
            Assert.Equal(parent, browser.Controller!.ParentWindow);
            Assert.False(browser.Controller.IsVisible);
            browser.SetControllerVisible(true);
            browser.SetBounds(10, 20, 420, 320, cornerRadiusPx: 24);
            AssertRoundedRegion(first, 420, 320, 24);
            AssertRoundedRegion(second, 420, 320, 24);
            await browser.ManageTabsAsync("close", secondTab);
        }
        finally
        {
            browser.SetParentHwnd(parent);
            browser.SyncRasterizationScale(1);
            browser.SetBounds(0, 0, 940, 700);
            detached.Close();
        }
    }

    private sealed class ClosingTestMainWindow : MainWindow
    {
        public WindowClosingEventArgs RaiseClosing(WindowCloseReason reason)
        {
            var args = (WindowClosingEventArgs)Activator.CreateInstance(
                typeof(WindowClosingEventArgs),
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null,
                args: [reason, true],
                culture: null)!;
            OnClosing(args);
            return args;
        }
    }

    private static HashSet<IntPtr> GetBrowserWindows(IntPtr parent)
    {
        var windows = new HashSet<IntPtr>();
        foreach (var className in new[] { "Chrome_WidgetWin_0", "Chrome_WidgetWin_1" })
        {
            var child = IntPtr.Zero;
            while ((child = FindWindowEx(parent, child, className, null)) != IntPtr.Zero)
                windows.Add(child);
        }
        return windows;
    }

    private static void AssertRoundedRegion(IntPtr window, int width, int height, int radius)
    {
        var region = CreateRectRgn(0, 0, 0, 0);
        Assert.NotEqual(IntPtr.Zero, region);
        try
        {
            Assert.True(ReadWindowRegion(window, region) == 3, $"WebView HWND {window} has no rounded native region.");
            Assert.True(PtInRegion(region, 0, 0));
            Assert.True(PtInRegion(region, width - 1, 0));
            Assert.True(PtInRegion(region, width / 2, height - 1));
            Assert.False(PtInRegion(region, 0, height - 1));
            Assert.False(PtInRegion(region, width - 1, height - 1));
            Assert.False(PtInRegion(region, radius / 4, height - radius / 4));
            Assert.False(PtInRegion(region, width - radius / 4 - 1, height - radius / 4));
            Assert.True(PtInRegion(region, radius / 2, height - radius / 2));
        }
        finally
        {
            DeleteObject(region);
        }
    }

    private static void AssertNoWindowRegion(IntPtr window)
    {
        var region = CreateRectRgn(0, 0, 0, 0);
        Assert.NotEqual(IntPtr.Zero, region);
        try { Assert.Equal(0, GetWindowRgn(window, region)); }
        finally { DeleteObject(region); }
    }

    // Right after WebView2 creates or moves a controller, a single GetWindowRgn call can return
    // ERROR, which also means "no region", while the window keeps its region: a second read, or a
    // read from another thread at the same moment, finds it intact. Only SetBounds applies a region,
    // and this waits without pumping messages, so a region that is really missing still reads ERROR
    // on every attempt and fails the assertion.
    private static int ReadWindowRegion(IntPtr window, IntPtr region)
    {
        var elapsed = Stopwatch.StartNew();
        int type;
        while ((type = GetWindowRgn(window, region)) == 0 && elapsed.ElapsedMilliseconds < 1000)
            Thread.Sleep(1);
        return type;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string? title);

    [DllImport("user32.dll")]
    private static extern int GetWindowRgn(IntPtr window, IntPtr region);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("gdi32.dll")]
    private static extern bool PtInRegion(IntPtr region, int x, int y);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);

    private async Task VerifyBlurNotifications(BrowserService browser)
    {
        Assert.Equal("false", await EvaluateString(browser, "String(document.hasFocus())"));
        var result = await browser.DoAsync("steps", value: """
            [{"action":"type","target":"#query","value":"validated query"},
             {"action":"click","target":"#commit-validation"}]
            """);
        output.WriteLine(result);
        Assert.Equal("1", await EvaluateString(browser, "String(window.queryBlurs)"));
        Assert.Equal("validated query", await EvaluateString(browser, "window.validatedQuery"));
        Assert.Contains("Completed 2 of 2 steps", result);
        Assert.Equal("1", await EvaluateString(browser, "String(window.queryConfirmations)"));
        Assert.Equal("false", await EvaluateString(browser, "String(document.hasFocus())"));

        var filled = await browser.DoAsync("steps", value: """
            [{"action":"fill","value":"{\"#query\":\"filled query\"}"},
             {"action":"click","target":"#commit-validation"}]
            """);
        Assert.Contains("Completed 2 of 2 steps", filled);
        Assert.Equal("2", await EvaluateString(browser, "String(window.queryBlurs)"));
        Assert.Equal("filled query", await EvaluateString(browser, "window.validatedQuery"));
        Assert.Equal("2", await EvaluateString(browser, "String(window.queryConfirmations)"));

        await browser.EvaluateAsync("""
            document.getElementById('query').addEventListener('blur', () => document.getElementById('alpha').focus(), {once:true})
            """);
        Assert.DoesNotContain("Error:", await browser.DoAsync("type", "#query", "redirected query"));
        Assert.Equal("alpha", await EvaluateString(browser, "document.activeElement.id"));
        Assert.Equal("3", await EvaluateString(browser, "String(window.queryBlurs)"));
        Assert.Equal("redirected query", await EvaluateString(browser, "window.validatedQuery"));

        // Exercise the already-notified branch without activating the host window.
        await browser.EvaluateAsync("""
            document.getElementById('query').blur = function() {
                HTMLElement.prototype.blur.call(this);
                this.dispatchEvent(new FocusEvent('blur'));
            }
            """);
        Assert.DoesNotContain("Error:", await browser.DoAsync("type", "#query", "already notified"));
        Assert.Equal("4", await EvaluateString(browser, "String(window.queryBlurs)"));
        Assert.Equal("already notified", await EvaluateString(browser, "window.validatedQuery"));
        await browser.EvaluateAsync("""
            delete document.getElementById('query').blur;
            document.getElementById('query').addEventListener('blur', function() { this.value='rejected'; }, {once:true})
            """);
        var rejected = await browser.DoAsync("steps", value: """
            [{"action":"type","target":"#query","value":"must not be accepted"},
             {"action":"click","target":"#commit-validation"}]
            """);
        AssertError(rejected);
        Assert.Equal("5", await EvaluateString(browser, "String(window.queryBlurs)"));
        Assert.Equal("2", await EvaluateString(browser, "String(window.queryConfirmations)"));
        Assert.Equal("false", await EvaluateString(browser, "String(document.hasFocus())"));
        await browser.EvaluateAsync("window.queryBlurs=0");
        output.WriteLine("Actual blur listeners committed type/fill values exactly once, enabled confirmation, redirected logical focus, and rejected edits without activating the document. Already-delivered event simulation did not duplicate notification.");
    }

    private async Task VerifyRoutineActionEfficiency(BrowserService browser)
    {
        const string steps = """
            [{"action":"click","target":"#tick"},{"action":"click","target":"#followup"},
             {"action":"click","target":"#tick"},{"action":"click","target":"#followup"}]
            """;
        var ready = new List<long>();
        var updating = new List<long>();
        var responseBytes = new List<int>();
        foreach (var timings in new[] { ready, updating })
        {
            if (ReferenceEquals(timings, updating))
                await browser.EvaluateAsync("""
                    document.body.insertAdjacentHTML('beforeend', '<span id="telemetry" role="progressbar">Background telemetry</span>');
                    window.efficiencyNoise = setInterval(() => document.getElementById('live-result').textContent = String(performance.now()), 50);
                    """);
            for (var i = 0; i < 3; i++)
            {
                var timer = Stopwatch.StartNew();
                var result = await browser.DoAsync("steps", value: steps);
                timings.Add(timer.ElapsedMilliseconds);
                responseBytes.Add(System.Text.Encoding.UTF8.GetByteCount(result));
                Assert.Contains("Completed 4 of 4 steps", result);
                Assert.DoesNotContain("Error:", result);
                Assert.Single(Regex.Matches(result, @"(?m)^Page: "));
            }
            var sorted = timings.Order().ToArray();
            output.WriteLine($"BENCH {(ReferenceEquals(timings, ready) ? "ready" : "updating")} four-step batch (n=3): " +
                $"p50={sorted[1]} ms; p95={sorted[2]} ms; samples={string.Join(",", timings)}.");
        }
        var quietTimer = Stopwatch.StartNew();
        var quiet = await browser.DoAsync("click", "#tick quiet");
        var quietMs = quietTimer.ElapsedMilliseconds;
        output.WriteLine($"BENCH updating quiet click: {quietMs} ms; bytes={System.Text.Encoding.UTF8.GetByteCount(quiet)}.");
        output.WriteLine($"BENCH four-step response bytes: {string.Join(",", responseBytes)}.");
        await browser.EvaluateAsync("""
            clearInterval(window.efficiencyNoise); document.getElementById('telemetry').remove();
            window.tickClicks=0; window.followups=0;
            """);

        Assert.DoesNotContain("Page: ", quiet);
        Assert.True(ready.Max() < 1500, $"Already-ready four-step batch took {ready.Max()} ms (budget <1500 ms).");
        Assert.True(updating.Max() < 1500, $"Unrelated live content delayed a four-step batch to {updating.Max()} ms (budget <1500 ms).");
        Assert.True(quietMs < 750, $"Quiet click waited {quietMs} ms (budget <750 ms).");
    }

    private async Task VerifyTargetReadinessAndForms(BrowserService browser)
    {
        await browser.EvaluateAsync("""
            document.body.insertAdjacentHTML('beforeend', `
                <form id="dynamic-form">
                  <label>Branch<input id="dynamic-branch" type="radio" name="branch"></label>
                  <div id="branch-fields" hidden>
                    <button id="dynamic-model" type="button" role="combobox" aria-controls="model-options">Choose model</button>
                    <div id="model-options" role="listbox" hidden><button type="button" role="option">Model B</button></div>
                    <label>Name<input id="dynamic-name" required></label>
                    <label>Email<input id="dynamic-email" type="email"></label>
                    <button id="dynamic-submit" type="submit">Submit dynamic form</button>
                  </div>
                </form>
                <output id="dynamic-ack"></output>
                <button id="enable-next" type="button">Start next control</button>
                <button id="delayed-next" type="button" disabled>Delayed next control</button>
                <button id="never-ready" type="button" disabled>Permanently disabled</button>
                <span id="dynamic-telemetry" role="progressbar">Unrelated telemetry</span>`);
            window.dynamicSubmits=0; window.modelOpens=0; window.nextClicks=0;
            document.getElementById('dynamic-branch').onchange = () =>
                setTimeout(() => document.getElementById('branch-fields').hidden=false, 200);
            document.getElementById('dynamic-model').onclick = () => {
                window.modelOpens++;
                setTimeout(() => document.getElementById('model-options').hidden=false, 200);
            };
            document.querySelector('#model-options button').onclick = () => {
                document.getElementById('dynamic-model').textContent='Model B';
                document.getElementById('model-options').hidden=true;
            };
            document.getElementById('dynamic-form').onsubmit = event => {
                event.preventDefault(); window.dynamicSubmits++;
                setTimeout(() => {
                    document.getElementById('dynamic-ack').textContent='Submission acknowledged';
                    document.getElementById('dynamic-ack').dataset.ready='true';
                }, 400);
            };
            document.getElementById('enable-next').onclick = () =>
                setTimeout(() => document.getElementById('delayed-next').disabled=false, 300);
            document.getElementById('delayed-next').onclick = () => window.nextClicks++;
            """);
        var timer = Stopwatch.StartNew();
        var result = await browser.DoAsync("steps", value: """
            [{"action":"click","target":"#dynamic-branch"},
             {"action":"select","target":"#dynamic-model","value":"Model B"},
             {"action":"fill","value":"{\"#dynamic-name\":\"Fixture user\",\"#dynamic-email\":\"fixture@example.test\"}"},
             {"action":"click","target":"#dynamic-submit"}]
            """, diagnostics: true);
        output.WriteLine($"Dynamic four-step form ({timer.ElapsedMilliseconds} ms): {result}");
        Assert.Contains("Completed 4 of 4 steps", result);
        Assert.Contains("Filled 2 fields.", result);
        Assert.Contains("target-ready=", result);
        Assert.Contains("document-ready", result);
        Assert.DoesNotContain("Error:", result);
        Assert.Single(Regex.Matches(result, @"(?m)^Tab: "));
        Assert.Single(Regex.Matches(result, @"(?m)^Page: "));
        Assert.Equal("1", await EvaluateString(browser, "String(window.modelOpens)"));
        Assert.Equal("Model B", await EvaluateString(browser, "document.getElementById('dynamic-model').textContent"));
        Assert.Equal("Fixture user", await EvaluateString(browser, "document.getElementById('dynamic-name').value"));
        Assert.DoesNotContain("Error:", await browser.DoAsync("wait", "#dynamic-ack[data-ready='true']", "3000"));
        Assert.Equal("1", await EvaluateString(browser, "String(window.dynamicSubmits)"));

        var enabled = await browser.DoAsync("steps", value: """
            [{"action":"click","target":"#enable-next"},{"action":"click","target":"#delayed-next"}]
            """);
        Assert.Contains("Completed 2 of 2 steps", enabled);
        Assert.Equal("1", await EvaluateString(browser, "String(window.nextClicks)"));

        var disabled = await browser.DoAsync("steps", value: """
            [{"action":"click","target":"#never-ready"},{"action":"click","target":"#dynamic-submit"}]
            """);
        Assert.Contains("no action was executed", disabled);
        Assert.Contains("Completed 0 of 2", disabled);
        Assert.Contains("Unexecuted steps: 2 (click)", disabled);
        var invalid = await browser.DoAsync("steps", value: """
            [{"action":"fill","value":"{\"#dynamic-name\":\"Edited name\",\"#dynamic-email\":\"not-an-email\"}"},
             {"action":"click","target":"#dynamic-submit"}]
            """);
        Assert.Contains("Fill validation failed at field 2", invalid);
        Assert.Contains("Completed fields: 2; unexecuted fields: 0", invalid);
        Assert.Equal("1", await EvaluateString(browser, "String(window.dynamicSubmits)"));
        await browser.EvaluateAsync("document.getElementById('dynamic-telemetry').remove()");
    }

    private async Task VerifyLegacyDropdownCompatibility(BrowserService browser)
    {
        await browser.EvaluateAsync("""
            document.body.insertAdjacentHTML('beforeend', `
                <section id="legacy-dropdown-fixture">
                  <button id="legacy-trigger" type="button">Legacy model</button>
                  <div id="legacy-options" hidden><div class="option">Model B</div></div>
                  <div id="decoy-option" class="option">Model B</div>
                  <button id="scoped-trigger" type="button" role="combobox" aria-controls="scoped-options">Scoped model</button>
                  <div id="scoped-options" hidden><div class="Option">Model B</div></div>
                  <button id="list-trigger" type="button">Legacy list</button>
                  <div id="list-option" role="listitem" hidden>Model C</div>
                </section>`);
            window.legacyOpens=0; window.scopedOpens=0; window.listOpens=0; window.decoyClicks=0; window.legacySelection='';
            document.getElementById('legacy-trigger').onclick=() => {
                window.legacyOpens++;
                setTimeout(() => document.getElementById('legacy-options').hidden=false, 150);
            };
            document.querySelector('#legacy-options .option').onclick=() => {
                window.legacySelection='legacy B'; document.getElementById('legacy-options').hidden=true;
            };
            document.getElementById('decoy-option').onclick=() => window.decoyClicks++;
            document.getElementById('scoped-trigger').onclick=() => {
                window.scopedOpens++;
                setTimeout(() => document.getElementById('scoped-options').hidden=false, 150);
            };
            document.querySelector('#scoped-options .Option').onclick=() => {
                window.legacySelection='scoped B'; document.getElementById('scoped-options').hidden=true;
            };
            document.getElementById('list-trigger').onclick=() => {
                window.listOpens++; document.getElementById('list-option').hidden=false;
            };
            document.getElementById('list-option').onclick=() => {
                window.legacySelection='list C'; document.getElementById('list-option').hidden=true;
            };
            """);
        // The generic opener has no ARIA metadata; its options are identified only by a CSS class.
        var generic = await browser.DoAsync("select", "#legacy-trigger", "Model B");
        output.WriteLine("Legacy dropdown: " + generic);
        Assert.DoesNotContain("Error:", generic);
        Assert.Equal("legacy B", await EvaluateString(browser, "window.legacySelection"));
        Assert.Equal("1", await EvaluateString(browser, "String(window.legacyOpens)"));
        await browser.EvaluateAsync("document.getElementById('decoy-option').hidden=false");
        var scopedRef = Reference(await browser.LookAsync(), "name=\"scoped-trigger\"");
        Assert.DoesNotContain("Error:", await browser.DoAsync("select", scopedRef, "Model B"));
        Assert.Equal("scoped B", await EvaluateString(browser, "window.legacySelection"));
        Assert.Equal("1", await EvaluateString(browser, "String(window.scopedOpens)"));
        Assert.Equal("0", await EvaluateString(browser, "String(window.decoyClicks)"));
        Assert.DoesNotContain("Error:", await browser.DoAsync("select", "Legacy list", "Model C"));
        Assert.Equal("list C", await EvaluateString(browser, "window.legacySelection"));
        Assert.Equal("1", await EvaluateString(browser, "String(window.listOpens)"));
        AssertError(await browser.DoAsync("select", "#submit", "Model B"));
        Assert.Equal("0", await EvaluateString(browser, "String(window.submits)"));
        await browser.EvaluateAsync("document.getElementById('legacy-dropdown-fixture').remove()");
    }

    private async Task VerifyCoordinatedFillValidation(BrowserService browser)
    {
        await browser.EvaluateAsync("""
            document.body.insertAdjacentHTML('beforeend', `
                <form id="range-form">
                  <label>Start<input id="range-start" type="date" value="2026-10-08"></label>
                  <label>End<input id="range-end" type="date" value="2026-10-12"></label>
                  <button id="range-submit" type="submit">Save range</button>
                </form>`);
            window.rangeSubmits=0;
            const start=document.getElementById('range-start'), end=document.getElementById('range-end');
            const validate=() => {
                const valid=start.value <= end.value;
                start.setCustomValidity(valid ? '' : 'Start date is after end date.');
                end.setCustomValidity(valid ? '' : 'End date is before start date.');
            };
            start.oninput=validate; start.onchange=validate; end.oninput=validate; end.onchange=validate;
            document.getElementById('range-form').onsubmit=event => { event.preventDefault(); window.rangeSubmits++; };
            """);
        var valid = await browser.DoAsync("steps", value: """
            [{"action":"fill","value":"{\"#range-start\":\"2026-11-01\",\"#range-end\":\"2026-11-05\"}"},
             {"action":"click","target":"#range-submit"}]
            """);
        output.WriteLine("Coordinated date fill: " + valid);
        Assert.Contains("Completed 2 of 2 steps", valid);
        Assert.DoesNotContain("Error:", valid);
        Assert.Equal("2026-11-01", await EvaluateString(browser, "document.getElementById('range-start').value"));
        Assert.Equal("2026-11-05", await EvaluateString(browser, "document.getElementById('range-end').value"));
        Assert.Equal("1", await EvaluateString(browser, "String(window.rangeSubmits)"));
        await browser.EvaluateAsync("""
            const start=document.getElementById('range-start'), end=document.getElementById('range-end');
            const validate=() => {
                const valid=start.value <= end.value;
                start.setCustomValidity(valid ? '' : 'Start date is after end date.');
                end.setCustomValidity(valid ? '' : 'End date is before start date.');
            };
            end.oninput=() => queueMicrotask(validate);
            end.onchange=() => queueMicrotask(validate);
            """);
        var queued = await browser.DoAsync("fill", value: """
            {"#range-start":"2026-12-01","#range-end":"2026-12-05"}
            """);
        output.WriteLine("Queued framework date validation: " + queued);
        Assert.DoesNotContain("Error:", queued);
        Assert.Equal("true", await EvaluateString(browser, "String(document.getElementById('range-start').validity.valid)"));
        Assert.Equal("true", await EvaluateString(browser, "String(document.getElementById('range-end').validity.valid)"));
        var invalid = await browser.DoAsync("steps", value: """
            [{"action":"fill","value":"{\"#range-start\":\"2026-12-08\",\"#range-end\":\"2026-12-04\"}"},
             {"action":"click","target":"#range-submit"}]
            """);
        AssertError(invalid);
        Assert.Contains("Fill validation failed", invalid);
        Assert.Contains("Completed fields: 2; unexecuted fields: 0", invalid);
        Assert.Contains("Unexecuted steps: 2 (click)", invalid);
        Assert.Equal("1", await EvaluateString(browser, "String(window.rangeSubmits)"));
        await browser.EvaluateAsync("""
            document.getElementById('range-start').oninput=function() { this.value='2026-01-01'; };
            """);
        var reset = await browser.DoAsync("steps", value: """
            [{"action":"fill","value":"{\"#range-start\":\"2026-11-01\",\"#range-end\":\"2026-11-05\"}"},
             {"action":"click","target":"#range-submit"}]
            """);
        Assert.Contains("did not retain the requested value", reset);
        Assert.Contains("unexecuted fields: 1", reset);
        Assert.Equal("1", await EvaluateString(browser, "String(window.rangeSubmits)"));
        await browser.EvaluateAsync("document.getElementById('range-form').remove()");
    }

    private async Task VerifyPageLevelFormErrors(BrowserService browser)
    {
        const string secret = "page-alert-password-39172";
        await browser.EvaluateAsync("""
            document.body.insertAdjacentHTML('beforeend', `
                <section id="page-error-fixture">
                  <input id="alert-password" type="password">
                  <div class="error"><div id="server-alert" role="alert"></div></div>
                  <div class="Error">Try again later.</div>
                  <div role="alert" hidden>Hidden server error.</div>
                </section>`);
            """);
        Assert.DoesNotContain("Error:", await browser.DoAsync("type", "#alert-password", secret));
        await browser.EvaluateAsync(
            "document.getElementById('server-alert').textContent='Server rejected '+document.getElementById('alert-password').value;");
        var form = await browser.DoAsync("read_form");
        output.WriteLine("Form page-level errors: " + form);
        Assert.Contains("Page errors:", form);
        Assert.Contains("Server rejected [redacted]", form);
        Assert.Contains("Try again later.", form);
        Assert.Single(Regex.Matches(form, "Server rejected"));
        Assert.DoesNotContain("Hidden server error.", form);
        Assert.DoesNotContain(secret, form);
        await browser.EvaluateAsync("document.getElementById('page-error-fixture').remove()");
    }

    private async Task VerifyElementDescriptions(BrowserService browser)
    {
        await browser.EvaluateAsync("""
            document.body.insertAdjacentHTML('beforeend', `
                <section id="describe-fixture">
                  <div id="describe-row" tabindex="0">Deploy the release candidate to the staging environment and run every smoke test,
                    queued by octocat <span>Failed after 4m 12s</span></div>
                  <button id="describe-tab" type="button" style="display:flex;gap:4px"><span>Pull requests</span><span>16</span></button>
                  <button id="describe-save" type="button">Save draft<span style="display:none">Ctrl+S</span></button>
                  <a id="describe-link" href="#mishnah" title="Mishnah">Mishnah</a>
                  <button id="describe-close" type="button" aria-label="Close panel" title="Close panel">×</button>
                  <button id="describe-source" type="button" title="This page is protected.\nYou can view its source">View source</button>
                  <button id="describe-settings" type="button"
                    aria-label="Open the notification, privacy, language and accessibility settings for this account (Alt+S)">⚙</button>
                  <div id="describe-commit" tabindex="0">Merge pull request #4821 from octocat/fix-login-redirect … Fix the redirect loop after signing in with SSO when the session cookie has expired 3 days ago</div>
                  <input id="describe-password" type="password" value="correct">
                  <button id="describe-echo" type="button" style="display:flex;gap:4px"><span>correct&nbsp;horse</span><span>battery staple</span></button>
                  <button id="describe-split" type="button" title="correct&nbsp;horse battery staple" style="display:flex"><span>correct hor</span><span>se battery staple</span></button>
                  <div id="describe-shadow" tabindex="0">Fix the redirect loop · jesama opened <relative-date>on Dec 8, 2026</relative-date> <x-badge>2</x-badge></div>
                  <div id="describe-shadow-secret" tabindex="0"><secret-card></secret-card></div>
                  <div id="describe-shadow-echo" tabindex="0"><password-echo></password-echo></div>
                  <div id="describe-shadow-password" tabindex="0"><password-reveal></password-reveal></div>
                  <div id="describe-light-echo" tabindex="0"><span style="display:block"></span><span style="display:block"></span></div>
                  <button id="describe-emoji" type="button"></button>
                  <button id="describe-svg" type="button"><svg width="10" height="10"><slot></slot></svg> Export</button>
                  <div id="describe-deep" tabindex="0">Nested 3000 levels deep</div>
                  <div id="describe-note" contenteditable="true">Draft note</div>
                </section>`);
            document.querySelector('#describe-shadow relative-date').attachShadow({mode:'open'}).textContent = '1h ago';
            document.querySelector('#describe-shadow x-badge').attachShadow({mode:'open'}).innerHTML = '<b><slot></slot></b> comments';
            document.querySelector('#describe-shadow-secret secret-card').attachShadow({mode:'open'}).innerHTML =
                '<span style="display:block">correct horse battery sta</span><span style="display:block">ple</span>';
            document.querySelector('#describe-shadow-password password-reveal').attachShadow({mode:'open'}).innerHTML =
                '<input type="password"><span></span>';
            document.querySelector('#describe-shadow-echo password-echo').attachShadow({mode:'open'}).innerHTML =
                '<span></span>';
            document.getElementById('describe-emoji').textContent = 'A' + '\u{1F600}'.repeat(60);
            let deep = document.getElementById('describe-deep');
            for (let i = 0; i < 3000; i++) deep = deep.appendChild(document.createElement('span'));
            deep.attachShadow({mode:'open'}).textContent = 'with a shadow root';
            """);
        // A look while the password is still being typed stores the shorter value as a secret too.
        await browser.LookAsync("describe-password");
        // A password typed in a component's shadow root after the last call stays redacted even when the only element
        // read is another component that repeats it, as every open root is searched before the call redacts any text.
        await browser.EvaluateAsync("""
            const reveal = document.querySelector('#describe-shadow-password password-reveal').shadowRoot;
            const echo = document.querySelector('#describe-shadow-echo password-echo').shadowRoot;
            reveal.querySelector('input').value = 'Shadow-Secret-42';
            reveal.querySelector('span').textContent = echo.querySelector('span').textContent = 'Shadow-Secret-42';
            """);
        var echo = await WaitFor(browser, "#describe-shadow-echo");
        Assert.Contains("text=\"[redacted]\"", echo);
        Assert.DoesNotContain("Shadow-Secret-42", echo);
        // It also stays redacted where the page repeats it outside any shadow root, split across lines, in a call that
        // reads no shadow text at all.
        await browser.EvaluateAsync("""
            document.querySelector('#describe-shadow-password password-reveal').shadowRoot.querySelector('input').value =
                'Shadow-Secret-57';
            const [start, end] = document.querySelectorAll('#describe-light-echo span');
            start.textContent = 'Shadow-Sec';
            end.textContent = 'ret-57';
            """);
        var light = await WaitFor(browser, "#describe-light-echo");
        Assert.Contains("text=\"[redacted]\"", light);
        Assert.DoesNotContain("Shadow-Sec", light);
        await browser.EvaluateAsync("document.getElementById('describe-password').value='correct horse battery staple'");
        var look = await browser.LookAsync("describe-");
        output.WriteLine("Element descriptions: " + look);
        string Line(string name) => look.Split('\n').Single(line => line.Contains("name=\"" + name + "\"", StringComparison.Ordinal));

        // A long row keeps its start and the status that ends it, and shows where it was cut.
        Assert.Contains("text=\"Deploy the release candidate to the staging environment … queued by octocat Failed after 4m 12s\"",
            Line("describe-row"));
        // Rendered text separates blocks that textContent glues together and leaves hidden text out.
        Assert.Contains("text=\"Pull requests 16\"", Line("describe-tab"));
        Assert.Contains("text=\"Save draft\"", Line("describe-save"));
        // An attribute that repeats what the line already shows is left out; a multi-line one stays on its line.
        Assert.DoesNotContain("tooltip=", Line("describe-link"));
        Assert.Contains("aria=\"Close panel\"", Line("describe-close"));
        Assert.DoesNotContain("tooltip=", Line("describe-close"));
        Assert.Contains("tooltip=\"This page is protected. You can view its source\"", Line("describe-source"));
        Assert.Matches("aria=\"Open the notification, privacy,[^\"]* … [^\"]*account \\(Alt\\+S\\)\"", Line("describe-settings"));
        // A typed password stays redacted when the page splits it with no-break spaces, blocks or line breaks, also in a
        // shadow root, and the shorter value stored while it was typed does not break it up before it is found.
        foreach (var name in new[] { "describe-echo", "describe-split", "describe-shadow-secret" })
        {
            Assert.Contains("text=\"[redacted]\"", Line(name));
            Assert.DoesNotContain("horse", Line(name));
        }
        // A password typed in a component's shadow root is found before any text is redacted, so it stays redacted
        // where that component shows it and where another component's shadow root repeats it.
        foreach (var name in new[] { "describe-shadow-password", "describe-shadow-echo" })
            Assert.Contains("text=\"[redacted]\"", Line(name));
        Assert.DoesNotContain("Shadow-Secret-42", look);
        // Text a component renders in its shadow root or through a slot is part of the element's text.
        Assert.Contains("text=\"Fix the redirect loop · jesama opened 1h ago 2 comments\"", Line("describe-shadow"));
        // A slot element inside SVG is no slot, and an element nested thousands of levels deep is still described.
        Assert.Contains("text=\"Export\"", Line("describe-svg"));
        Assert.Contains("text=\"Nested 3000 levels deep", Line("describe-deep"));
        // The kept start never ends with the page's own " … ", so the cut stays unambiguous.
        const string commit = "Merge pull request #4821 from octocat/fix-login-redirect … the session cookie has expired 3 days ago";
        Assert.Contains("text=\"" + commit + "\"", Line("describe-commit"));
        // A target copied from a description resolves to the element it describes.
        Assert.Contains("name=\"describe-row\"", await WaitFor(browser,
            "Deploy the release candidate to the staging environment … queued by octocat Failed after 4m 12s"));
        Assert.Contains("name=\"describe-tab\"", await WaitFor(browser, "Pull requests 16"));
        Assert.Contains("name=\"describe-commit\"", await WaitFor(browser, commit));
        Assert.Contains("name=\"describe-shadow\"", await WaitFor(browser, "jesama opened 1h ago"));
        // A cut never splits an emoji into replacement characters, so its copied text still finds the element.
        var emoji = Regex.Match(Line("describe-emoji"), "text=\"([^\"]*)\"").Groups[1].Value;
        Assert.Contains(" … ", emoji);
        Assert.DoesNotContain("\uFFFD", emoji);
        Assert.Contains("name=\"describe-emoji\"", await WaitFor(browser, emoji));
        // Typing describes the text the field holds afterwards, not the text read while finding it. The snapshot
        // that follows reads the page again, so only the action's own line shows which text it described.
        var typed = (await browser.DoAsync("type", "describe-note", "Final note")).Split('\n')
            .Single(line => line.StartsWith("Typed into ", StringComparison.Ordinal));
        Assert.Contains("text=\"Final note\"", typed);
        await browser.EvaluateAsync("document.getElementById('describe-fixture').remove()");
    }

    private async Task VerifyShortenedTargets(BrowserService browser)
    {
        await browser.EvaluateAsync("""
            const twin = n => 'Pay the Contoso invoice for the consulting work delivered in November, reference INV-2026-' + n +
                ', before the end of this month';
            const longer = "Download last quarter's preliminary export with all regional breakdowns and supporting details for the financial report";
            const april = 'April sales figures and historical comparisons: Download all archived files or the summary, with a report with figures and supporting notes';
            document.body.insertAdjacentHTML('beforeend', `
                <section id="shortened-fixture">
                  <button id="shortened-old" type="button">Download … old draft … report</button>
                  <button id="shortened-long" type="button">${longer}</button>
                  <button id="shortened-april" type="button">${april}</button>
                  <button id="shortened-literal" type="button" hidden>Download … report</button>
                  <button id="shortened-twin-a" type="button">${twin(114)}</button>
                  <button id="shortened-twin-b" type="button">${twin(115)}</button>
                  <div id="shortened-row" tabindex="0"><button id="shortened-row-button" type="button">Archive the Contoso invoice for the hosting work delivered in November, reference INV-2026-116, before the end of this month</button></div>
                  <button id="shortened-secret" type="button">Copy code</button>
                  <button id="shortened-trigger" type="button" role="combobox" aria-controls="shortened-options">Report format</button>
                  <div id="shortened-options" hidden>
                    <div role="option" data-value="old">Download … old draft … report</div>
                    <div role="option" data-value="long">${longer}</div>
                    <div role="option" data-value="april">${april}</div>
                    <div id="shortened-option-new" role="option" data-value="new">Download … report</div>
                    <div id="shortened-option-a" role="option" data-value="a">${twin(114)}</div>
                    <div id="shortened-option-b" role="option" data-value="b">${twin(115)}</div>
                  </div>
                  <input id="shortened-pin" type="password">
                </section>`);
            window.shortenedLog = ''; window.shortenedChoice = '';
            for (const button of document.querySelectorAll('#shortened-fixture button:not([role])'))
                button.onclick = () => window.shortenedLog += button.id + ' ';
            const options = document.getElementById('shortened-options');
            document.getElementById('shortened-trigger').onclick = () => options.hidden = false;
            for (const option of options.children)
                option.onclick = () => { window.shortenedChoice = option.dataset.value; options.hidden = true; };
            // A label written with " … " shows up a second after longer ones with the same words around its " … ".
            window.shortenedLater = id => {
                const label = document.getElementById(id);
                label.hidden = true;
                setTimeout(() => label.hidden = false, 1000);
            };
            """);
        Task<string> Log() => EvaluateString(browser, "window.shortenedLog");
        Task Later(string id) => browser.EvaluateAsync($"shortenedLater('{id}')");
        static string Line(string look, string name) =>
            look.Split('\n').Single(line => line.Contains("name=\"" + name + "\"", StringComparison.Ordinal));
        static string Text(string line) => Regex.Match(line, "text=\"([^\"]*)\"").Groups[1].Value;

        // A target the page itself writes with " … " is matched as written before " … " stands for cut words, and
        // then only in a line that shows the target as a whole value. So while the label has yet to show up, a wait,
        // a click or a dropdown takes no label with more words around its own " … ", no longer one that starts and
        // ends with the same words and no longer one whose line shows "Download … report" inside its text.
        await Later("shortened-literal");
        Assert.Contains("name=\"shortened-literal\"", await WaitFor(browser, "Download … report"));
        await Later("shortened-literal");
        Assert.DoesNotContain("Error:", await browser.DoAsync("click", "Download … report"));
        Assert.Equal("shortened-literal ", await Log());
        await Later("shortened-option-new");
        Assert.DoesNotContain("Error:", await browser.DoAsync("select", "#shortened-trigger", "Download … report"));
        Assert.Equal("new", await EvaluateString(browser, "window.shortenedChoice"));
        // The look filter takes the label as written too, so it lists it without the longer ones.
        var written = await browser.LookAsync("Download … report");
        Assert.Contains("name=\"shortened-literal\"", written);
        Assert.DoesNotContain("name=\"shortened-old\"", written);
        Assert.DoesNotContain("name=\"shortened-long\"", written);
        Assert.DoesNotContain("name=\"shortened-april\"", written);
        // Copied back as look shows it, the longer label's text still finds it, on the page and in the dropdown.
        var longer = Text(Line(await browser.LookAsync("shortened-long"), "shortened-long"));
        Assert.Equal("Download last quarter's preliminary export with all … supporting details for the financial report", longer);
        Assert.DoesNotContain("Error:", await browser.DoAsync("click", longer));
        Assert.Equal("shortened-literal shortened-long ", await Log());
        Assert.DoesNotContain("Error:", await browser.DoAsync("select", "#shortened-trigger", longer));
        Assert.Equal("long", await EvaluateString(browser, "window.shortenedChoice"));
        // So does the whole text of the label whose line shows "Download … report" inside it.
        var april = Text(Line(await browser.LookAsync("shortened-april"), "shortened-april"));
        Assert.Equal("April sales figures and historical comparisons: Download … report with figures and supporting notes", april);
        Assert.DoesNotContain("Error:", await browser.DoAsync("click", april));
        Assert.Equal("shortened-literal shortened-long shortened-april ", await Log());
        Assert.DoesNotContain("Error:", await browser.DoAsync("select", "#shortened-trigger", april));
        Assert.Equal("april", await EvaluateString(browser, "window.shortenedChoice"));

        // Labels that differ only in the words a cut removed show the same text. Copied back, it acts on neither and
        // gives both numbers, also when waiting, as waiting cannot tell which one was meant.
        var look = await browser.LookAsync("shortened-");
        output.WriteLine("Shortened targets: " + look);
        var copied = Text(Line(look, "shortened-twin-a"));
        Assert.Contains(" … ", copied);
        Assert.Equal(copied, Text(Line(look, "shortened-twin-b")));
        // No element shows that text as written, so the look filter reads its " … " as cut words and lists both.
        var both = await browser.LookAsync(copied);
        Assert.Contains("name=\"shortened-twin-a\"", both);
        Assert.Contains("name=\"shortened-twin-b\"", both);
        var second = Reference(look, "name=\"shortened-twin-b\"");
        // The numbers hold no page text, so a typed password they happen to contain leaves them whole.
        await browser.EvaluateAsync($"document.getElementById('shortened-pin').value = '{second[^6..]}'");
        foreach (var action in new[] { "click", "wait" })
        {
            var error = (await browser.DoAsync(action, copied, action == "wait" ? "3000" : null)).Split('\n')[1];
            Assert.StartsWith("Error: More than one element shows this shortened text", error);
            Assert.Contains("[" + Reference(look, "name=\"shortened-twin-a\"") + "], [" + second + "]", error);
        }
        Assert.Equal("shortened-literal shortened-long shortened-april ", await Log());
        Assert.DoesNotContain("Error:", await browser.DoAsync("click", second));
        Assert.Equal("shortened-literal shortened-long shortened-april shortened-twin-b ", await Log());

        // A row that shows the text only through the button inside it is no second element.
        var row = Text(Line(look, "shortened-row-button"));
        Assert.Contains(" … ", row);
        Assert.Equal(row, Text(Line(look, "shortened-row")));
        Assert.DoesNotContain("Error:", await browser.DoAsync("click", row));
        Assert.Equal("shortened-literal shortened-long shortened-april shortened-twin-b shortened-row-button ", await Log());

        // [redacted] lengthens a short typed password, so a label of 80 characters that shows one is cut as well, and
        // the shortened text copied back still finds it.
        await browser.EvaluateAsync("document.getElementById('shortened-secret').setAttribute('aria-label', " +
            $"'Copy the recovery code saved for this phone {second[^6..]} then store it somewhere safe.')");
        var secret = Regex.Match(Line(await browser.LookAsync("shortened-secret"), "shortened-secret"), "aria=\"([^\"]*)\"");
        Assert.Equal("Copy the recovery code saved for this phone … then store it somewhere safe.", secret.Groups[1].Value);
        Assert.DoesNotContain("Error:", await browser.DoAsync("click", secret.Groups[1].Value));
        Assert.Equal("shortened-literal shortened-long shortened-april shortened-twin-b shortened-row-button shortened-secret ", await Log());

        // Options sharing a shortened text are not selected either, and the list stays open on the numbers given.
        var select = (await browser.DoAsync("select", "#shortened-trigger", copied)).Split('\n')[1];
        Assert.StartsWith("Error: More than one option shows this shortened text", select);
        var open = await browser.LookAsync("shortened-option");
        var optionB = Reference(open, "name=\"shortened-option-b\"");
        Assert.Contains("[" + Reference(open, "name=\"shortened-option-a\"") + "], [" + optionB + "]", select);
        Assert.Equal("april", await EvaluateString(browser, "window.shortenedChoice"));
        Assert.DoesNotContain("Error:", await browser.DoAsync("click", optionB));
        Assert.Equal("b", await EvaluateString(browser, "window.shortenedChoice"));
        await browser.EvaluateAsync("document.getElementById('shortened-fixture').remove()");
    }

    private async Task VerifyBackgroundJavaScriptAndUploads(BrowserService browser, string root)
    {
        Assert.Equal("visible", await browser.EvaluateAsync(
            "return await new Promise(resolve => setTimeout(() => resolve(document.visibilityState), 20));"));
        Assert.Equal("promise result", await browser.EvaluateAsync("return Promise.resolve('promise result');"));
        var objectResult = await browser.EvaluateAsync("return {number:42, text:'quotes \" and \\\\ and newline\\n'};");
        using (var doc = JsonDocument.Parse(objectResult))
            Assert.Equal(42, doc.RootElement.GetProperty("number").GetInt32());
        Assert.StartsWith("JS Error:", await browser.EvaluateAsync("throw new Error('fixture synchronous error');"));
        Assert.StartsWith("JS Error:", await browser.EvaluateAsync("return Promise.reject(new Error('fixture async error'));"));
        Assert.StartsWith("JS Error:", await browser.EvaluateAsync("const = invalid;"));
        Assert.StartsWith("JS Error:", await browser.EvaluateAsync("return 'must not execute';", timeoutMs: 0));

        browser.SetControllerVisible(false);
        await UntilAsync(async () => await EvaluateString(browser, "document.visibilityState") == "hidden");
        Assert.Contains("visibility: hidden", await browser.LookAsync());
        Assert.Equal("hidden timer", await browser.EvaluateAsync(
            "return new Promise(resolve => setTimeout(() => resolve('hidden timer'), 200));", timeoutMs: 3000));
        var timeoutTimer = Stopwatch.StartNew();
        var timedOut = await browser.EvaluateAsync("return new Promise(() => {});", timeoutMs: 300);
        Assert.StartsWith("JS Error:", timedOut);
        Assert.Contains("not retried", timedOut);
        Assert.Contains("may still finish", timedOut);
        Assert.InRange(timeoutTimer.ElapsedMilliseconds, 0, 1500);
        output.WriteLine("Hidden unresolved Promise: " + timedOut);
        var paintTimer = Stopwatch.StartNew();
        var paint = await browser.EvaluateAsync(
            "return new Promise(resolve => requestAnimationFrame(() => resolve('paint available')));", timeoutMs: 300);
        Assert.True(paint == "paint available" || paint.StartsWith("JS Error:", StringComparison.Ordinal), paint);
        Assert.InRange(paintTimer.ElapsedMilliseconds, 0, 1500);
        output.WriteLine("Hidden animation-frame availability: " + paint);
        await browser.EvaluateAsync("""
            setTimeout(() => {
                const button=document.createElement('button'); button.id='hidden-ready'; button.textContent='Hidden DOM ready';
                document.body.append(button);
            }, 200);
            return 'scheduled';
            """);
        Assert.DoesNotContain("Error:", await browser.DoAsync("wait", "#hidden-ready", "3000"));
        Assert.Equal("false", await EvaluateString(browser, "String(document.hasFocus())"));
        browser.SetControllerVisible(true);

        var first = Path.Combine(root, "upload-a.txt");
        var second = Path.Combine(root, "upload-b,1.txt");
        await File.WriteAllTextAsync(first, "First fixture file");
        await File.WriteAllTextAsync(second, "Second fixture file");
        await browser.EvaluateAsync("""
            document.body.insertAdjacentHTML('beforeend',
                '<input id="fixture-files" type="file" multiple><span id="upload-telemetry" role="progressbar">Unrelated upload telemetry</span>');
            window.uploadInputs=0; window.uploadChanges=0;
            document.getElementById('fixture-files').oninput=() => window.uploadInputs++;
            document.getElementById('fixture-files').onchange=() => window.uploadChanges++;
            """);
        var files = "[" + JsonSerializer.Serialize(first, Lumi.Models.AppDataJsonContext.Default.String) + "," +
            JsonSerializer.Serialize(second, Lumi.Models.AppDataJsonContext.Default.String) + "]";
        var uploadTimer = Stopwatch.StartNew();
        var uploaded = await browser.DoAsync("upload", "#fixture-files", files);
        output.WriteLine($"Multi-file upload ({uploadTimer.ElapsedMilliseconds} ms): {uploaded}");
        Assert.Contains("Uploaded 2 file(s)", uploaded);
        Assert.DoesNotContain("Error:", uploaded);
        Assert.Single(Regex.Matches(uploaded, @"(?m)^Page: "));
        Assert.Equal("upload-a.txt|upload-b,1.txt", await EvaluateString(browser,
            "Array.from(document.getElementById('fixture-files').files).map(file => file.name).join('|')"));
        Assert.Equal("1", await EvaluateString(browser, "String(window.uploadInputs)"));
        Assert.Equal("1", await EvaluateString(browser, "String(window.uploadChanges)"));
        Assert.True(uploadTimer.ElapsedMilliseconds < 1500, "Unrelated telemetry delayed an otherwise-ready upload.");

        var confirmation = Path.Combine(root, "upload-confirmation.html");
        await File.WriteAllTextAsync(confirmation, "<title>Upload accepted</title>");
        var confirmationUrl = new Uri(confirmation).AbsoluteUri;
        await browser.EvaluateAsync(
            $"document.querySelector('#fixture-files').onchange = () => location.href = {JsonSerializer.Serialize(confirmationUrl)};");
        Assert.StartsWith("Uploaded 1 file(s)", await browser.UploadFileAsync("#fixture-files", first));
        await UntilAsync(() => browser.CurrentUrl == confirmationUrl);
    }

    private async Task VerifyNavigationAndQueuedValidation(BrowserService browser, string url, string root)
    {
        var loadingPage = Path.Combine(root, "loading.html");
        await File.WriteAllTextAsync(loadingPage, """
            <!doctype html><html><head><title>Delayed application fixture</title></head><body>Loading...
            <script>
            window.arrivalClicks=0;
            setTimeout(() => {
                document.body.insertAdjacentHTML('beforeend', '<button id="app-ready">Continue when app is ready</button>');
                document.getElementById('app-ready').onclick=() => window.arrivalClicks++;
            }, 400);
            </script></body></html>
            """);
        var opened = await browser.OpenAndSnapshotAsync(new Uri(loadingPage).AbsoluteUri, diagnostics: true);
        output.WriteLine("Delayed application navigation: " + opened);
        Assert.Contains("Navigation: completed.", opened);
        Assert.Contains("Readiness: DOM available", opened);
        Assert.Contains("navigation=", opened);
        if (!opened.Contains("Continue when app is ready", StringComparison.Ordinal))
            Assert.Contains("no interactive elements yet", opened);
        var clicked = await browser.DoAsync("click", "#app-ready quiet");
        Assert.DoesNotContain("Error:", clicked);
        Assert.Equal("1", await EvaluateString(browser, "String(window.arrivalClicks)"));
        var hashNavigation = await browser.NavigateAsync(new Uri(loadingPage).AbsoluteUri + "#same-document");
        Assert.StartsWith("Navigated to ", hashNavigation);
        Assert.DoesNotContain("Error:", await browser.DoAsync("click", "#app-ready quiet"));
        Assert.Equal("2", await EvaluateString(browser, "String(window.arrivalClicks)"));
        var failed = await browser.OpenAndSnapshotAsync(new Uri(Path.Combine(root, "missing.html")).AbsoluteUri);
        AssertError(failed);
        Assert.DoesNotContain("Navigation: completed.", failed);

        await browser.OpenAndSnapshotAsync(url);
        await browser.EvaluateAsync("""
            document.getElementById('notes').oninput = function() {
                queueMicrotask(() => this.value='rejected asynchronously');
            };
            """);
        var rejected = await browser.DoAsync("steps", value: """
            [{"action":"type","target":"#notes","value":"must not be accepted"},
             {"action":"click","target":"#confirm-notes"}]
            """);
        AssertError(rejected);
        Assert.Contains("did not retain the requested value", rejected);
        Assert.Contains("Unexecuted steps: 2 (click)", rejected);
        Assert.Equal("0", await EvaluateString(browser, "String(window.confirmations)"));
        await browser.EvaluateAsync("document.getElementById('notes').oninput=null");
    }

    private async Task VerifyKeyboardAndClickTargets(BrowserService browser)
    {
        Assert.DoesNotContain("Error:", await browser.DoAsync("type", "#query", "local query"));
        Assert.Equal("query", await EvaluateString(browser, "document.activeElement.id"));
        Assert.DoesNotContain("Error:", await browser.DoAsync("press", "Enter"));
        Assert.Equal("1", await EvaluateString(browser, "String(window.searches)"));

        var batch = await browser.DoAsync("steps", value: """
            [{"action":"type","target":"#query","value":"batched query"},
             {"action":"press","target":"Enter"}]
            """);
        Assert.Contains("Completed 2 of 2 steps", batch);
        Assert.DoesNotContain("Error:", batch);
        Assert.Equal("2", await EvaluateString(browser, "String(window.searches)"));
        Assert.Equal("2", await EvaluateString(browser, "String(window.queryBlurs)"));

        var natural = await browser.DoAsync("click", "Search");
        Assert.Contains("button", natural);
        Assert.Equal("3", await EvaluateString(browser, "String(window.searches)"));

        await browser.EvaluateAsync("""
            const query = document.getElementById('query');
            query.insertAdjacentHTML('beforebegin', '<label for="query">Search</label>');
            query.setAttribute('onclick', 'this.select();window.fieldClicks++');
            window.fieldClicks=0;
            """);
        var labeled = await browser.DoAsync("click", "Search");
        output.WriteLine("Labeled Search input with inline click handler: " + labeled);
        output.WriteLine("Submissions: " + await EvaluateString(browser, "String(window.searches)") +
            "; input callbacks: " + await EvaluateString(browser, "String(window.fieldClicks)"));
        Assert.Matches(@"(?m)^Clicked \[\d+\] button\b", labeled);
        Assert.Equal("4", await EvaluateString(browser, "String(window.searches)"));
        Assert.Equal("0", await EvaluateString(browser, "String(window.fieldClicks)"));

        Assert.DoesNotContain("Error:", await browser.DoAsync("click", "#query"));
        Assert.Equal("query", await EvaluateString(browser, "document.activeElement.id"));
        var queryRef = Reference(await browser.LookAsync(), "name=\"search\"");
        Assert.DoesNotContain("Error:", await browser.DoAsync("click", queryRef));
        Assert.Equal("query", await EvaluateString(browser, "document.activeElement.id"));
        Assert.DoesNotContain("Error:", await browser.DoAsync("click", "query"));
        Assert.Equal("query", await EvaluateString(browser, "document.activeElement.id"));
        Assert.Equal("4", await EvaluateString(browser, "String(window.searches)"));
        Assert.Equal("3", await EvaluateString(browser, "String(window.fieldClicks)"));
        await browser.EvaluateAsync("""
            document.querySelector('main').insertAdjacentHTML('beforeend',
                '<div onclick="window.genericClicks++">Custom action</div>');
            window.genericClicks=0;
            """);
        Assert.DoesNotContain("Error:", await browser.DoAsync("click", "Custom action"));
        Assert.Equal("1", await EvaluateString(browser, "String(window.genericClicks)"));
        output.WriteLine("Search submitted exactly four times, including the labeled/onclick case with zero field callbacks; CSS/numeric/field-name clicks ran the input handler exactly once each.");
    }

    private async Task VerifyMultilineEdits(BrowserService browser)
    {
        var confirmations = 0;
        foreach (var newline in new[] { "\n", "\r\n" })
        {
            var text = "First line" + newline + "Second line";
            foreach (var action in new[] { "type", "fill" })
            {
                var value = action == "type" ? text : new System.Text.Json.Nodes.JsonObject { ["#notes"] = text }.ToJsonString();
                var steps = new System.Text.Json.Nodes.JsonArray
                {
                    new System.Text.Json.Nodes.JsonObject { ["action"] = action, ["target"] = "#notes", ["value"] = value },
                    new System.Text.Json.Nodes.JsonObject { ["action"] = "click", ["target"] = "#confirm-notes" }
                };
                var result = await browser.DoAsync("steps", value: steps.ToJsonString());
                Assert.Contains("Completed 2 of 2 steps", result);
                Assert.DoesNotContain("Error:", result);
                Assert.Equal("First line\nSecond line", await EvaluateString(browser, "document.getElementById('notes').value"));
                Assert.Equal((++confirmations).ToString(), await EvaluateString(browser, "String(window.confirmations)"));
            }
        }

        foreach (var behavior in new[] { "reset", "replace" })
        {
            await browser.EvaluateAsync(behavior == "reset"
                ? "document.getElementById('notes').oninput = function() { this.value = 'rejected'; }"
                : "document.getElementById('notes').oninput = function() { this.replaceWith(this.cloneNode(true)); }");
            var failed = await browser.DoAsync("steps", value: """
                [{"action":"type","target":"#notes","value":"must not be accepted"},
                 {"action":"click","target":"#confirm-notes"}]
                """);
            AssertError(failed);
            Assert.Equal("4", await EvaluateString(browser, "String(window.confirmations)"));
        }
        output.WriteLine("All four LF/CRLF type/fill batches confirmed once; reset/replacement failures prevented later confirmation.");
    }

    private async Task VerifyActionSettling(BrowserService browser)
    {
        var timer = Stopwatch.StartNew();
        var delayed = await browser.DoAsync("steps", value: """
            [{"action":"click","target":"#delayed"},{"action":"wait","target":"#delayed-result[data-ready='true']","value":"3000"}]
            """);
        var delayedMs = timer.ElapsedMilliseconds;
        var delayedClicks = await EvaluateString(browser, "String(window.delayedClicks)");

        await browser.EvaluateAsync("""
            window.noise = setInterval(() => document.getElementById('marker').dataset.tick = String(performance.now()), 50)
            """);
        timer.Restart();
        var noisy = await browser.DoAsync("steps", value: """
            [{"action":"click","target":"#tick quiet"},{"action":"click","target":"#followup quiet"}]
            """);
        var noisyMs = timer.ElapsedMilliseconds;
        var tickClicks = await EvaluateString(browser, "String(window.tickClicks)");
        var followups = await EvaluateString(browser, "String(window.followups)");
        await browser.EvaluateAsync("clearInterval(window.noise)");

        await browser.EvaluateAsync("""
            window.animation = setInterval(() => document.getElementById('live-result').textContent = String(performance.now()), 50)
            """);
        timer.Restart();
        var changing = await browser.DoAsync("click", "#tick");
        var changingMs = timer.ElapsedMilliseconds;
        var totalTickClicks = await EvaluateString(browser, "String(window.tickClicks)");
        await browser.EvaluateAsync("clearInterval(window.animation)");

        output.WriteLine($"Delayed click ({delayedMs} ms): {delayed}");
        output.WriteLine($"Attribute-noise batch ({noisyMs} ms): {noisy}");
        output.WriteLine($"Continuously changing page ({changingMs} ms): {changing}");
        Assert.Contains("Result arrived", delayed);
        Assert.DoesNotContain("Error:", delayed);
        Assert.Equal("1", delayedClicks);
        Assert.Contains("Completed 2 of 2 steps", noisy);
        Assert.DoesNotContain("Error:", noisy);
        Assert.Equal("1", tickClicks);
        Assert.Equal("1", followups);
        Assert.DoesNotContain("Error:", changing);
        Assert.DoesNotContain("time limit", changing);
        Assert.Contains("Readiness: DOM available", changing);
        Assert.Equal("2", totalTickClicks);
        Assert.InRange(changingMs, 0, 1500);
    }

    private static async Task VerifyReferences(BrowserService browser, string url)
    {
        var all = await browser.LookAsync();
        var original = Reference(all, "name=\"alpha\"");
        var filtered = await browser.LookAsync("alpha");
        Assert.Equal(original, Reference(filtered, "name=\"alpha\""));
        var ranked = await browser.FindElementsAsync("alpha", 1);
        Assert.Equal(original, Reference(ranked, "name=\"alpha\""));
        Assert.Single(Regex.Matches(ranked, @"(?m)^\[\d+\]"));
        await browser.DoAsync("type", original, "identity retained");
        Assert.Equal("identity retained", await EvaluateString(browser, "document.getElementById('alpha').value"));

        // Opening a dialog changes ordering, not any existing node's identity.
        await browser.EvaluateAsync("document.getElementById('dialog').show()");
        var dialog = await browser.LookAsync();
        Assert.Equal(original, Reference(dialog, "name=\"alpha\""));
        Assert.True(dialog.IndexOf("name=\"dialog-action\"", StringComparison.Ordinal) <
                    dialog.IndexOf("name=\"alpha\"", StringComparison.Ordinal), dialog);
        await browser.EvaluateAsync("document.getElementById('dialog').close()");

        // Replacing with identical markup must not silently retarget an old numeric identity.
        await browser.EvaluateAsync("const old = document.getElementById('alpha'); old.replaceWith(old.cloneNode(true))");
        AssertError(await browser.DoAsync("type", original, "wrong replacement"));
        Assert.Equal("identity retained", await EvaluateString(browser, "document.getElementById('alpha').value"));
        var replacement = Reference(await browser.LookAsync(), "name=\"alpha\"");
        Assert.NotEqual(original, replacement);
        await browser.OpenAndSnapshotAsync(url + "?navigated=1");
        AssertError(await browser.DoAsync("type", replacement, "wrong document"));
        Assert.Equal("ordinary seed", await EvaluateString(browser, "document.getElementById('alpha').value"));
    }

    private static async Task VerifyFailStopAndRedaction(BrowserService browser)
    {
        var failedBatch = await browser.DoAsync("steps", value: """
            [{"action":"type","target":"#does-not-exist","value":"missing"},
             {"action":"click","target":"#submit"}]
            """);
        AssertError(failedBatch);
        Assert.Equal("0", await EvaluateString(browser, "String(window.submits)"));
        var partialFill = await browser.DoAsync("steps", value: """
            [{"action":"fill","value":"{\"#alpha\":\"ordinary edited\",\"#locked\":\"cannot edit\"}"},
             {"action":"click","target":"#submit"}]
            """);
        AssertError(partialFill);
        Assert.Equal("0", await EvaluateString(browser, "String(window.submits)"));
        Assert.Equal("ordinary edited", await EvaluateString(browser, "document.getElementById('alpha').value"));

        const string secret = "private-password-78123";
        var typed = await browser.DoAsync("type", "#password", secret);
        var form = await browser.DoAsync("read_form");
        var look = await browser.LookAsync();
        var found = await browser.FindElementsAsync("password", 5);
        foreach (var text in new[] { typed, form, look, found })
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        Assert.Contains("ordinary edited", form);
        Assert.Contains("redacted", form, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(secret, await EvaluateString(browser, "document.getElementById('password').value"));
    }

    private static async Task VerifyTabsAndPopup(BrowserService browser, string url)
    {
        var first = browser.ActiveTabId;
        var firstRef = Reference(await browser.LookAsync(), "name=\"alpha\"");
        await browser.DoAsync("type", firstRef, "tab one retained");
        await browser.ManageTabsAsync("new");
        Assert.StartsWith("Navigated to ", await browser.NavigateAsync(url));
        Assert.Equal(url, browser.CurrentUrl);
        var second = browser.ActiveTabId;
        Assert.NotEqual(first, second);
        Assert.Equal(2, browser.Tabs.Count);
        Assert.Contains(first, await browser.ManageTabsAsync("list"));
        AssertError(await browser.DoAsync("type", firstRef, "wrong tab"));
        await browser.DoAsync("type", "#alpha", "tab two retained");
        await browser.ManageTabsAsync("switch", first);
        Assert.Equal("tab one retained", await EvaluateString(browser, "document.getElementById('alpha').value"));
        await browser.ManageTabsAsync("switch", second);
        Assert.Equal("tab two retained", await EvaluateString(browser, "document.getElementById('alpha').value"));
        var secondWebView = browser.WebView!;
        var pinnedBatch = browser.DoAsync("steps", value: """
            [{"action":"wait","target":"#arriving","value":"5000"},
             {"action":"type","target":"#alpha","value":"pinned to tab two"}]
            """);
        await browser.ManageTabsAsync("switch", first);
        await secondWebView.ExecuteScriptAsync(
            "const arriving = document.createElement('button'); arriving.id='arriving'; arriving.textContent='Ready'; document.body.append(arriving)");
        Assert.DoesNotContain("Error:", await pinnedBatch);
        Assert.Equal("tab one retained", await EvaluateString(browser, "document.getElementById('alpha').value"));
        await browser.ManageTabsAsync("switch", second);
        Assert.Equal("pinned to tab two", await EvaluateString(browser, "document.getElementById('alpha').value"));
        var interruptedBatch = browser.DoAsync("steps", value: """
            [{"action":"wait","target":"#never-arrives","value":"5000"},
             {"action":"click","target":"#submit"}]
            """);
        await browser.ManageTabsAsync("close", second);
        AssertError(await interruptedBatch);
        Assert.Equal(first, browser.ActiveTabId);
        Assert.Equal("tab one retained", await EvaluateString(browser, "document.getElementById('alpha').value"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => browser.ManageTabsAsync("switch", second));

        // A related WebView is required: navigating a normal independent tab is insufficient.
        await browser.DoAsync("click", "#popup quiet");
        await UntilAsync(() => browser.Tabs.Count == 2 && browser.ActiveTabId != first);
        Assert.Equal("true", await EvaluateString(browser, "String(window.opener !== null)"));
        await browser.EvaluateAsync("window.opener.postMessage('popup-related', '*')");
        var popup = browser.ActiveTabId;
        await browser.ManageTabsAsync("switch", first);
        await UntilAsync(async () => await EvaluateString(browser, "window.popupReply || ''") == "popup-related");
        await browser.ManageTabsAsync("switch", popup);
        await browser.EvaluateAsync("window.close()");
        await UntilAsync(() => browser.Tabs.Count == 1 && browser.ActiveTabId == first);
    }

    private async Task VerifyCaptureAndDownloads(BrowserService browser, string url, string root)
    {
        var first = browser.ActiveTabId;
        output.WriteLine("Screenshot fixture scroll before setup: " + await EvaluateString(browser, "String(window.scrollY)"));
        Assert.DoesNotContain("Error:", await browser.DoAsync("scroll", "up", "10000"));
        Assert.Equal("0", await EvaluateString(browser, "String(window.scrollY)"));
        var image = await browser.CaptureScreenshotAsync();
        Assert.Equal("0", await EvaluateString(browser, "String(window.scrollY)"));
        Assert.Equal(first, image.TabId);
        Assert.True(image.Width > 100 && image.Height > 100);
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, image.PngBytes[..8]);
        using (var stream = new MemoryStream(image.PngBytes))
        using (var bitmap = new System.Drawing.Bitmap(stream))
        {
            Assert.Equal(image.Width, bitmap.Width);
            Assert.Equal(image.Height, bitmap.Height);
            // The fixture paints a solid magenta marker. This detects a blank/fabricated PNG.
            var pixel = bitmap.GetPixel(10, 10);
            Assert.True(pixel.R > 180 && pixel.B > 130 && pixel.G < 100, $"Unexpected screenshot pixel: {pixel}");
        }

        var formBeforeCapture = await browser.DoAsync("read_form");
        browser.SetBounds(0, 0, 3840, 2160);
        var scaledImage = await browser.CaptureScreenshotAsync();
        Assert.Equal(2048, scaledImage.Width);
        Assert.Equal(1152, scaledImage.Height);
        Assert.InRange(scaledImage.PngBytes.Length, 1, BrowserService.MaxScreenshotPngBytes);
        Assert.Equal(image.TabId, scaledImage.TabId);
        Assert.Equal(image.Url, scaledImage.Url);
        using (var stream = new MemoryStream(scaledImage.PngBytes))
        using (var bitmap = new System.Drawing.Bitmap(stream))
        {
            Assert.Equal(scaledImage.Width, bitmap.Width);
            Assert.Equal(scaledImage.Height, bitmap.Height);
        }
        Assert.Equal(formBeforeCapture, await browser.DoAsync("read_form"));
        Assert.Equal(new System.Drawing.Rectangle(0, 0, 3840, 2160), browser.Controller!.Bounds);
        browser.SetBounds(0, 0, 940, 700);

        await browser.ManageTabsAsync("new", url: url);
        var second = browser.ActiveTabId;
        var hidden = await Assert.ThrowsAsync<InvalidOperationException>(() => browser.CaptureScreenshotAsync(first));
        Assert.Contains("hidden", hidden.Message, StringComparison.OrdinalIgnoreCase);
        var captureTool = Lumi.ViewModels.ChatViewModel.BuildBrowserScreenshotTool(browser.CaptureScreenshotAsync);
        var failure = Assert.IsType<Microsoft.Copilot.ToolResultAIContent>(await captureTool.InvokeAsync(
            new Microsoft.Extensions.AI.AIFunctionArguments { ["tabId"] = first }));
        Assert.Equal("failure", failure.Result.ResultType);
        Assert.Contains("Switch to this tab and show the browser panel", failure.Result.TextResultForLlm);
        Assert.Null(failure.Result.BinaryResultsForLlm);
        Assert.Equal(second, browser.ActiveTabId);
        await browser.ManageTabsAsync("switch", first);
        browser.WebView!.DownloadStarting += (_, args) => args.Handled = true;
        await browser.DoAsync("click", "#download quiet");
        var download = await browser.DoAsync("download", "*.txt");
        Assert.Contains("lumi-isolated-download.txt", download);
        await UntilAsync(() => File.Exists(Path.Combine(root, "lumi-isolated-download.txt")));
        Assert.Equal("isolated download contents", await File.ReadAllTextAsync(Path.Combine(root, "lumi-isolated-download.txt")));
        await browser.ManageTabsAsync("switch", second);
        var otherTab = await browser.DoAsync("download", "*.txt");
        Assert.DoesNotContain(Path.Combine(root, "lumi-isolated-download.txt"), otherTab);
        await browser.ManageTabsAsync("close", second);
        await browser.ManageTabsAsync("close", first);
        var blank = Assert.Single(browser.Tabs);
        Assert.NotEqual(first, blank.Id);
        Assert.Equal("about:blank", blank.Url);
        Assert.True(blank.IsActive);
        await UntilAsync(() => browser.HasController);
    }

    private static string Reference(string result, string marker)
    {
        var line = result.Split('\n').FirstOrDefault(line => line.Contains(marker, StringComparison.Ordinal));
        Assert.True(line is not null, $"No element containing '{marker}' in:\n{result}");
        var match = Regex.Match(line!, @"\[(\d+)\]");
        Assert.True(match.Success, line);
        return match.Groups[1].Value;
    }

    // A failed action is followed by a snapshot that lists the page's elements, so only the action's own line shows
    // which element a wait found.
    private static async Task<string> WaitFor(BrowserService browser, string target)
    {
        var line = (await browser.DoAsync("wait", target, "3000")).Split('\n')[1];
        Assert.StartsWith("Element ready: ", line);
        return line;
    }

    private static void AssertError(string result) =>
        Assert.Contains("Error", result, StringComparison.OrdinalIgnoreCase);

    private static async Task<string> EvaluateString(BrowserService browser, string expression) =>
        JsonSerializer.Deserialize(await browser.WebView!.ExecuteScriptAsync(expression),
            Lumi.Models.AppDataJsonContext.Default.String)!;

    private static Task UntilAsync(Func<bool> condition) => UntilAsync(() => Task.FromResult(condition()));

    private static async Task UntilAsync(Func<Task<bool>> condition)
    {
        var deadline = Environment.TickCount64 + 10000;
        while (!await condition())
        {
            Assert.True(Environment.TickCount64 < deadline, "Timed out waiting for native browser state.");
            await Task.Delay(50);
        }
    }

    // In inactive #if blocks, lines starting with '#' are still parsed as C# directives.
    private const string FixtureHtml = """
        <!doctype html><html><head><meta charset="utf-8"><title>Lumi isolated browser fixture</title>
        <style>body{margin:0;background:#fff;color:#111;font:16px sans-serif}
        div#marker{width:100%;height:35px;background:#e000d0}main{padding:16px}
        input,button{margin:8px;padding:8px}dialog{position:fixed;top:350px}</style></head>
        <body><div id="marker"></div><main><h1>Browser regression fixture</h1>
        <form onsubmit="event.preventDefault();window.submits++">
        <label>Alpha<input id="alpha" name="alpha" value="ordinary seed"></label>
        <label>Password<input id="password" type="password"></label>
        <input id="locked" value="read only" readonly>
        <button id="submit" type="submit">Submit fixture</button></form>
        <button id="alpha-help" type="button">Alpha help</button>
        <form onsubmit="event.preventDefault();window.searches++">
        <input id="query" type="search" name="search" placeholder="Search">
        <button id="search-submit" type="submit">Search</button></form>
        <button id="commit-validation" type="button" disabled onclick="window.queryConfirmations++">Accept validation</button>
        <textarea id="notes"></textarea>
        <button id="confirm-notes" type="button" onclick="window.confirmations++">Confirm notes</button>
        <button id="delayed" type="button" onclick="window.delayedClicks++;setTimeout(()=>{const result=document.getElementById('delayed-result');result.textContent='Result arrived';result.dataset.ready='true'},500)">Delayed result</button>
        <output id="delayed-result">Result pending</output>
        <button id="tick" type="button" onclick="window.tickClicks++">Count click</button>
        <button id="followup" type="button" onclick="window.followups++">Follow-up</button>
        <output id="live-result"></output>
        <button id="popup" type="button" onclick="window.open('about:blank','related-popup')">Open related popup</button>
        <button id="download" type="button" onclick="downloadFixture()">Download isolated file</button>
        <dialog id="dialog"><button id="dialog-action" type="button">Dialog action</button></dialog>
        </main><script>
        window.submits=0;window.popupReply='';window.delayedClicks=0;window.tickClicks=0;window.followups=0;
        window.searches=0;window.queryBlurs=0;window.confirmations=0;
        window.validatedQuery='';window.queryConfirmations=0;
        document.getElementById('query').addEventListener('blur', function() {
          window.queryBlurs++;window.validatedQuery=this.value;
          document.getElementById('commit-validation').disabled=false;
        });
        window.addEventListener('message', e => window.popupReply=e.data);
        function downloadFixture(){
          const a=document.createElement('a');
          a.href=URL.createObjectURL(new Blob(['isolated download contents'],{type:'text/plain'}));
          a.download='lumi-isolated-download.txt';a.click();
        }
        </script></body></html>
        """;
}
#endif
