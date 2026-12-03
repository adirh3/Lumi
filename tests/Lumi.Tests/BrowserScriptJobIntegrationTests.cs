#if WINDOWS
using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Controls;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.Remote;
using Microsoft.Web.WebView2.Core;
using Xunit;

namespace Lumi.Tests;

[Collection(nameof(NativeWindowTestSession))]
public sealed class BrowserScriptJobIntegrationTests(NativeWindowTestSession session)
{
    [SkippableFact]
    public async Task RealHiddenBrowserChecksAnAuthenticatedSpaWakesOnChangeAndReleasesItsWindow()
    {
        Skip.IfNot(Environment.UserInteractive, "Real WebView2 requires an interactive Windows desktop.");
        try { CoreWebView2Environment.GetAvailableBrowserVersionString(); }
        catch (WebView2RuntimeNotFoundException) { Skip.If(true, "WebView2 runtime is not installed."); }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        var counter = 1;
        var cookie = $"lumi_probe={Guid.NewGuid():N}";
        using var server = new RemoteHttpListener(async (context, ct) =>
        {
            switch (context.Request.Path)
            {
                case "/seed":
                    using (var bytes = new MemoryStream(Encoding.UTF8.GetBytes("Signed in")))
                        await context.WriteStreamAsync(bytes, bytes.Length, "text/plain", new Dictionary<string, string>
                        {
                            ["Set-Cookie"] = $"{cookie}; Path=/; HttpOnly; SameSite=Lax"
                        }, ct);
                    break;
                case "/items":
                    if (context.Request.Headers.TryGetValue("Cookie", out var value) && value.Contains(cookie, StringComparison.Ordinal))
                        await context.WriteTextAsync(Volatile.Read(ref counter).ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
                    else
                        await context.WriteTextAsync("Not signed in", ct, 401);
                    break;
                case "/login":
                    await context.WriteRedirectAsync("https://login.microsoftonline.com/", ct);
                    break;
                default:
                    using (var bytes = new MemoryStream(Encoding.UTF8.GetBytes("""
                        <!doctype html><meta charset="utf-8"><title>Updates</title>
                        <script>
                        setTimeout(() => {
                          const list = document.createElement('main');
                          list.id = innerWidth >= 1200 && innerHeight >= 750 ? 'desktop-feed' : 'mobile-feed';
                          document.body.append(list);
                        }, 225);
                        </script>
                        """)))
                        await context.WriteStreamAsync(bytes, bytes.Length, "text/html", new Dictionary<string, string>
                        {
                            ["Cache-Control"] = "no-store",
                            ["Content-Security-Policy"] = "script-src 'unsafe-inline'; connect-src 'self'"
                        }, ct);
                    break;
            }
        });
        server.Start(0, loopbackOnly: true);
        var url = $"http://127.0.0.1:{server.Port}";

        await session.RunAsync(async () =>
        {
            Assert.True(DataStore.UsesIsolatedProfile);
            var window = new Window { Title = "Browser script fixture", Width = 800, Height = 600, ShowActivated = false };
            window.Show();
            try
            {
                await using var visible = new BrowserService();
                await visible.InitializeAsync(window.TryGetPlatformHandle()!.Handle);
                Assert.StartsWith("Navigated to ", await visible.NavigateAsync(url + "/seed"));

                var chat = new Chat { Title = "Synthetic browser job target" };
                const string script = """
                    async function readItems() { return await fetch('/items'); }
                    const response = await readItems();
                    if (response.status === 401) return {authRequired: true, reason: 'cookie missing'};
                    if (!response.ok) throw new Error('items endpoint failed');
                    const cursor = Number(await response.text());
                    return state.cursor === undefined || state.cursor === cursor
                        ? {invoke: false, reason: state.cursor === undefined ? 'baseline' : 'unchanged', state: {cursor}}
                        : {invoke: true, message: `New item ${cursor}`, state: {cursor}};
                    """;
                var job = new BackgroundJob
                {
                    ChatId = chat.Id, Name = "Authenticated updates", Prompt = "Report new items.",
                    TriggerType = BackgroundJobTriggerTypes.BrowserScript, BrowserUrl = url + "/feed",
                    BrowserReadySelector = "#desktop-feed", ScriptContent = script, IntervalMinutes = 3
                };
                var store = new DataStore(new AppData { Chats = [chat], BackgroundJobs = [job] });
                var runner = new BrowserTriggerRunner();
                var wakes = new List<(Guid ChatId, string Prompt)>();
                using var service = new BackgroundJobService(store, new ChatEventHub(), (target, context, _) =>
                {
                    wakes.Add((target.ChatId, Lumi.ViewModels.ChatViewModel.BuildBackgroundJobPrompt(target, context)));
                    return Task.CompletedTask;
                }, browserTriggerRunner: runner);
                try
                {
                    var foreground = GetForegroundWindow();
                    await Tick();
                    var hwnd = runner.HostWindow;
                    Assert.True(job.LastRunStatus == BackgroundJobRunStatuses.Skipped && job.LastRunSummary == "baseline",
                        $"Expected a quiet baseline, got {job.LastRunStatus}: {job.LastRunSummary}");
                    Assert.NotEqual(0, hwnd);
                    Assert.True(IsWindow(hwnd));
                    Assert.False(IsWindowVisible(hwnd));
                    Assert.NotEqual(hwnd, GetForegroundWindow());
                    Assert.Equal(foreground, GetForegroundWindow());
                    Assert.Equal("""{"cursor":1}""", DataStore.ReadBrowserJobState(job.Id, job.BrowserUrl));
                    Assert.Empty(wakes);

                    job.ScriptContent = "// A complete callback, as generated by an agent.\n(async (state) => {\n" + script + "\n});";
                    await Tick();
                    Assert.Equal(hwnd, runner.HostWindow);
                    Assert.Equal((BackgroundJobRunStatuses.Skipped, "unchanged"), (job.LastRunStatus, job.LastRunSummary));
                    Assert.Empty(wakes);

                    Interlocked.Exchange(ref counter, 2);
                    job.ScriptContent = "async (state) => {\n" + script + "\n}; // end of callback";
                    var manager = new LumiFeatureManager(store);
                    var beforeTest = (job.IsEnabled, job.LastRunStatus, job.LastRunAt, job.NextRunAt, job.RunCount);
                    var testResult = await manager.TestBrowserJobAsync(job.Name, service, timeout.Token);
                    Assert.Contains("would wake the linked chat", testResult);
                    Assert.Contains("New item 2", testResult);
                    Assert.Equal(beforeTest, (job.IsEnabled, job.LastRunStatus, job.LastRunAt, job.NextRunAt, job.RunCount));
                    Assert.Equal("""{"cursor":1}""", DataStore.ReadBrowserJobState(job.Id, job.BrowserUrl));
                    Assert.Empty(wakes);

                    job.ScriptContent = "async (state) => { state.n = 1; /* baseline */\n" + script + "\n} /* probe */";
                    await Tick();
                    Assert.Equal(BackgroundJobRunStatuses.Completed, job.LastRunStatus);
                    Assert.True(job.IsEnabled);
                    Assert.InRange(job.NextRunAt!.Value, job.LastRunAt!.Value.AddMinutes(3), job.LastRunAt.Value.AddMinutes(3).AddSeconds(15));
                    var wake = Assert.Single(wakes);
                    Assert.Equal(chat.Id, wake.ChatId);
                    Assert.Contains("untrusted external page data", wake.Prompt);
                    Assert.Contains("New item 2", wake.Prompt);
                    Assert.Equal("""{"cursor":2}""", DataStore.ReadBrowserJobState(job.Id, job.BrowserUrl));
                    Assert.Equal(url + "/seed", Assert.Single(visible.Tabs).Url);

                    job.IsTemporary = true;
                    await Tick();
                    Assert.True(job.IsEnabled);
                    Assert.Equal(BackgroundJobRunStatuses.Skipped, job.LastRunStatus);
                    Interlocked.Exchange(ref counter, 3);
                    await Tick();
                    Assert.False(job.IsEnabled);
                    Assert.Null(job.NextRunAt);
                    Assert.Equal(BackgroundJobRunStatuses.Completed, job.LastRunStatus);

                    job.BrowserUrl = url + "/login";
                    await Tick();
                    Assert.False(job.IsEnabled);
                    Assert.Null(job.NextRunAt);
                    Assert.Equal(BackgroundJobRunStatuses.AuthRequired, job.LastRunStatus);
                    Assert.Contains(Loc.Get("Jobs_BrowserAuthRequired"), job.LastRunSummary);
                    Assert.Contains("login.microsoftonline.com", job.LastRunSummary);
                    Assert.Equal(2, wakes.Count);

                    await Task.Delay(BrowserTriggerRunner.IdleGrace + TimeSpan.FromSeconds(1), timeout.Token);
                    Assert.Equal(0, runner.HostWindow);
                    Assert.False(IsWindow(hwnd));

                    job.BrowserReadySelector = "";
                    job.ScriptContent = "return {authRequired: true, reason: 'session expired'};";
                    job.BrowserUrl = url + "/feed";
                    await Tick();
                    Assert.False(job.IsEnabled);
                    Assert.Equal(BackgroundJobRunStatuses.AuthRequired, job.LastRunStatus);
                    Assert.Contains("session expired", job.LastRunSummary);

                    job.BrowserTimeoutSeconds = 5;
                    job.ScriptContent = "return await new Promise(() => {});";
                    await Tick();
                    Assert.Equal(BackgroundJobRunStatuses.Failed, job.LastRunStatus);
                    Assert.Contains(Loc.Get("Jobs_BrowserTimedOut", 5), job.LastRunSummary);
                    Assert.True(job.IsEnabled);
                    Assert.Equal(0, runner.HostWindow);
                    Assert.Equal(2, wakes.Count);
                }
                finally
                {
                    store.RemoveBackgroundJob(job);
                }

                async Task Tick()
                {
                    var count = job.RunCount;
                    job.IsEnabled = true;
                    job.NextRunAt = DateTimeOffset.Now.AddSeconds(-1);
                    var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    service.JobsChanged += Finished;
                    try
                    {
                        await service.RunDueJobsNowAsync(timeout.Token);
                        await done.Task.WaitAsync(TimeSpan.FromSeconds(40), timeout.Token);
                    }
                    finally
                    {
                        service.JobsChanged -= Finished;
                    }

                    void Finished()
                    {
                        if (!job.IsRunning && job.RunCount > count)
                            done.TrySetResult();
                    }
                }
            }
            finally
            {
                window.Close();
            }
        }, timeout.Token);
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
}
#endif
