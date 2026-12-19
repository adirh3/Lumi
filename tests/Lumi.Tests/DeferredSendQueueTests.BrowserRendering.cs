#if WINDOWS
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Lumi.Services;
using Lumi.ViewModels;
using Microsoft.Copilot;
using Xunit;

namespace Lumi.Tests;

/// <summary>
/// A hidden chat's browser page keeps rendering for a grace period after its last browser call, to bridge the
/// calls of one turn. The end of the turn ends that grace period.
/// </summary>
public sealed partial class DeferredSendQueueTests
{
    [Fact]
    public async Task SessionIdle_EndsTheRenderingGracePeriodOfTheChatsHiddenBrowser()
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(async () =>
        {
            using var host = DeferredSendHost.Create();
            using var rpc = new AbortRpc();
            host.AttachSession(rpc, subscribe: true);
            host.PrepareFreshTurn();
            host.MarkRuntimeBusy();
            var browsers = (ConcurrentDictionary<Guid, BrowserService>)typeof(ChatViewModel)
                .GetField("_chatBrowserServices", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(host.ViewModel)!;
            // Never initialized, so it creates no profile.
            var browser = new BrowserService(Path.Combine(Path.GetTempPath(), "Lumi-browser-tests", Guid.NewGuid().ToString("N")))
            {
                BackgroundRenderingGrace = TimeSpan.FromMinutes(1)
            };
            browsers[host.Chat.Id] = browser;
            try
            {
                Assert.Equal(1, await browser.KeepRenderingDuringAsync(() => Task.FromResult(1), waitForFrame: false));
                Assert.True(IsBrowserGracePeriodRunning(browser));

                rpc.Emit(new SessionIdleEvent { Data = new SessionIdleData() });
                Dispatcher.UIThread.RunJobs();

                Assert.False(host.Chat.IsRunning);
                Assert.False(IsBrowserGracePeriodRunning(browser));
            }
            finally
            {
                browsers.TryRemove(host.Chat.Id, out _);
                await browser.DisposeAsync();
            }
        }, CancellationToken.None);
    }

    private static bool IsBrowserGracePeriodRunning(BrowserService browser) =>
        typeof(BrowserService).GetField("_backgroundRenderingTimer", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(browser) is DispatcherTimer { IsEnabled: true };
}
#endif
