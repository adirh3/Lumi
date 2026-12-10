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
