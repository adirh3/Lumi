using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Lumi.Mobile.Browser;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Lumi.Remote.Protocol;
using Xunit;

namespace Lumi.Mobile.Tests;

/// <summary>
/// The phone's connection costs: what a short app switch, a reopen, an unreachable PC, a busy
/// stream and a refresh of an unchanged chat send over the network.
/// </summary>
public sealed partial class MobileConnectionEfficiencyTests
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task AnOlderPcSendsItsLogsOnlyOnceAStepOpens()
    {
        using var temp = new TempDirectory();
        var desktop = new EfficiencyDesktop();
        desktop.Capabilities.Add(RemoteProtocol.Capabilities.ScopedPayloadsV1);
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.IsConnected && shell.BootstrapSnapshotCount == 1);
        var chatId = Guid.NewGuid();
        using var turn = new TranscriptTurnViewModel("turn", new WorkSource(
            (cardId, stepId) => shell.GetActivityDetailsAsync(chatId, cardId, stepId)));
        turn.Apply(new RemoteTranscriptTurn
        {
            Id = "turn", Items = [new() { Id = "work", Kind = "activity", ActionCount = 2, Status = "Completed" }]
        });
        var group = Assert.IsType<WorkGroupViewModel>(Assert.Single(turn.Items));
        group.IsExpanded = true;
        await WaitUntilAsync(() => group.ToolCalls.Count == 2);
        Assert.Equal([true], desktop.SummaryRequests);

        var second = Assert.IsType<ToolStepViewModel>(group.ToolCalls[1]);
        second.IsExpanded = true;
        await WaitUntilAsync(() => second.ResultText == "Second result");
        var first = Assert.IsType<ToolStepViewModel>(group.ToolCalls[0]);
        first.IsExpanded = true;
        Assert.Equal("First result", first.ResultText);
        Assert.Equal([true, false], desktop.SummaryRequests);
    }

    [Fact]
    public async Task ShortAppSwitchKeepsTheStreamAndResumesWithoutReconnecting()
    {
        using var temp = new TempDirectory();
        var time = new ManualTimeProvider();
        var desktop = new EfficiencyDesktop();
        await using var shell = CreateShell(desktop, temp.Path, time);

        await shell.StartAsync();
        await WaitUntilAsync(() => shell.IsConnected && shell.BootstrapSnapshotCount == 1);

        await shell.NotifyApplicationDeactivatedAsync();
        var background = Assert.Single(desktop.Subscriptions);
        Assert.False(background.IsForeground);
        Assert.True(shell.Client.IsEventStreamActive);

        await shell.NotifyApplicationActivatedAsync();
        await WaitUntilAsync(() => desktop.Subscriptions.Count == 2);
        Assert.True(desktop.Subscriptions[^1].IsForeground);
        // The desktop's resume ping proves the kept stream is alive before the probe looks.
        await WaitUntilAsync(() => shell.Client.ReceivedFrameCount >= 2);
        time.Advance(TimeSpan.FromSeconds(6));
        await Task.Delay(100);

        Assert.Equal(1, desktop.Events);
        Assert.Equal(1, desktop.Hellos);
        Assert.Equal(0, desktop.Snapshots);
        Assert.Equal(1, shell.BootstrapSnapshotCount);
        Assert.True(shell.IsConnected);
    }

    [Fact]
    public async Task AChallengedResumeProbeReopensTheForegroundStreamWithoutReplayingThePost()
    {
        using var temp = new TempDirectory();
        var desktop = new EfficiencyDesktop();
        var restorations = 0;
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider(), restoreTunnel: () =>
        {
            restorations++;
            desktop.GatewayClosed = false;
            return Task.FromResult(TunnelRestoration.Connected);
        });
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.IsConnected && shell.BootstrapSnapshotCount == 1);
        await shell.NotifyApplicationDeactivatedAsync();
        desktop.GatewayClosed = true;
        await shell.NotifyApplicationActivatedAsync().WaitAsync(WaitTimeout);
        await WaitUntilAsync(() => shell.IsConnected && shell.BootstrapSnapshotCount == 2);

        Assert.Equal([RemoteProtocol.Routes.Subscription, RemoteProtocol.Routes.Events], desktop.Challenges.ToArray());
        Assert.Equal(1, restorations);
        Assert.Equal(2, desktop.Events);
        Assert.False(Assert.Single(desktop.Subscriptions).IsForeground);
        Assert.False(shell.IsGatewaySignInRequired);
    }

    [Fact]
    public async Task ReopenAfterTheGraceSkipsTheHandshakeAndReusesUnchangedSections()
    {
        using var temp = new TempDirectory();
        var time = new ManualTimeProvider();
        var chatId = Guid.NewGuid();
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot
            {
                HostName = "TEST-PC",
                IsConnected = true,
                Chats = new RemoteChatPage
                {
                    TotalCount = 1,
                    Groups = [new RemoteChatGroup { Label = "Today", Chats = [new RemoteChat { Id = chatId, Title = "Kept" }] }]
                },
                Library = new RemoteLibrary { Projects = [new RemoteProject { Id = Guid.NewGuid(), Name = "Kept project" }] },
                Settings = new RemoteSettings { UserName = "Adir" }
            }
        };
        await using var shell = CreateShell(desktop, temp.Path, time);
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.BootstrapSnapshotCount == 1);

        await shell.NotifyApplicationDeactivatedAsync();
        time.Advance(TimeSpan.FromSeconds(61));
        await WaitUntilAsync(() => !shell.Client.IsEventStreamActive);

        await shell.NotifyApplicationActivatedAsync();
        await WaitUntilAsync(() => shell.BootstrapSnapshotCount == 2);

        Assert.Equal(1, desktop.Hellos);
        Assert.Equal(2, desktop.Events);
        Assert.Contains("known=chats:c1,library:l1,settings:s1", desktop.LastEventQuery, StringComparison.Ordinal);
        Assert.Equal(["chats", "library", "settings"], desktop.LastUnchangedSections);
        Assert.Contains(shell.ChatList.Groups.SelectMany(group => group.Chats), chat => chat.Id == chatId);
        Assert.Contains(shell.Projects, project => project.Name == "Kept project");
        Assert.Equal("Adir", shell.UserName);
        Assert.Equal(3, shell.Client.Stats.Snapshot().BootstrapSectionsReused);
    }

    [Fact]
    public async Task OlderDesktopsStillDisconnectAsSoonAsTheAppLeaves()
    {
        using var temp = new TempDirectory();
        var desktop = new EfficiencyDesktop();
        desktop.Capabilities.Remove(RemoteProtocol.Capabilities.ResumePingV1);
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.IsConnected);

        await shell.NotifyApplicationDeactivatedAsync();

        Assert.False(shell.Client.IsEventStreamActive);
        Assert.Empty(desktop.Subscriptions);
    }

    [Fact]
    public async Task ASilentKeptStreamIsReplacedAfterResuming()
    {
        using var temp = new TempDirectory();
        var time = new ManualTimeProvider();
        var desktop = new EfficiencyDesktop { PingOnForegroundReturn = false };
        await using var shell = CreateShell(desktop, temp.Path, time);
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.IsConnected);

        await shell.NotifyApplicationDeactivatedAsync();
        var resume = shell.NotifyApplicationActivatedAsync();
        await WaitUntilAsync(() => desktop.Subscriptions.Count == 2);
        await WaitUntilAsync(() => time.PendingTimerCount > 0);
        time.Advance(TimeSpan.FromSeconds(5));

        await resume.WaitAsync(WaitTimeout);
        await WaitUntilAsync(() => desktop.Events == 2 && shell.BootstrapSnapshotCount == 2);
        Assert.Equal(1, desktop.Hellos);
    }

    [Fact]
    public async Task AProcessFrozenPastTheGraceStartsAFreshStreamOnResume()
    {
        using var temp = new TempDirectory();
        var time = new ManualTimeProvider();
        var desktop = new EfficiencyDesktop();
        await using var shell = CreateShell(desktop, temp.Path, time);
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.IsConnected);

        await shell.NotifyApplicationDeactivatedAsync();
        // Android froze the app: the clock moved, but the grace timer never ran.
        time.Freeze(TimeSpan.FromMinutes(10));
        Assert.True(shell.Client.IsEventStreamActive);

        await shell.NotifyApplicationActivatedAsync();
        await WaitUntilAsync(() => desktop.Events == 2 && shell.BootstrapSnapshotCount == 2);
        Assert.Equal(1, desktop.Hellos);
    }

    [Fact]
    public async Task ALongResumeDoesNotWaitForAnUnansweredBackgroundSubscription()
    {
        using var temp = new TempDirectory();
        var time = new ManualTimeProvider();
        var unanswered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop = new EfficiencyDesktop { SubscriptionAnswer = () => unanswered.Task };
        await using var shell = CreateShell(desktop, temp.Path, time, requestDeadline: TimeSpan.FromSeconds(20));
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.BootstrapSnapshotCount == 1);

        var background = shell.NotifyApplicationDeactivatedAsync();
        await WaitUntilAsync(() => desktop.Subscriptions is [{ IsForeground: false }]);
        time.Freeze(TimeSpan.FromMinutes(10));
        try
        {
            await shell.NotifyApplicationActivatedAsync().WaitAsync(WaitTimeout);
            await WaitUntilAsync(() => shell.IsConnected && shell.BootstrapSnapshotCount == 2);
            Assert.Equal(2, desktop.Events);
            Assert.Equal(1, desktop.Hellos);
        }
        finally
        {
            unanswered.TrySetResult();
            await background.WaitAsync(WaitTimeout);
        }
    }

    [Fact]
    public async Task TheResumeProbeReplacesASilentStreamEvenIfTheForegroundSubscriptionIsUnanswered()
    {
        using var temp = new TempDirectory();
        var time = new ManualTimeProvider();
        var desktop = new EfficiencyDesktop();
        await using var shell = CreateShell(desktop, temp.Path, time, requestDeadline: TimeSpan.FromSeconds(20));
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.BootstrapSnapshotCount == 1);
        await shell.NotifyApplicationDeactivatedAsync();
        var unanswered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        desktop.SubscriptionAnswer = () => unanswered.Task;

        var resume = shell.NotifyApplicationActivatedAsync();
        try
        {
            await WaitUntilAsync(() => desktop.Subscriptions is [_, { IsForeground: true }]);
            time.Advance(TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() => shell.IsConnected && shell.BootstrapSnapshotCount == 2);
            Assert.Equal(2, desktop.Events);
        }
        finally
        {
            unanswered.TrySetResult();
            await resume.WaitAsync(WaitTimeout);
        }
    }

    [Fact]
    public async Task AShortResumeWaitsForTheBackgroundScopeBeforeRequestingThePing()
    {
        using var temp = new TempDirectory();
        var time = new ManualTimeProvider();
        var backgroundArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyBackground = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop = new EfficiencyDesktop
        {
            BeforeApplySubscription = subscription =>
            {
                if (subscription.IsForeground)
                    return Task.CompletedTask;
                backgroundArrived.TrySetResult();
                return applyBackground.Task;
            }
        };
        await using var shell = CreateShell(desktop, temp.Path, time, requestDeadline: TimeSpan.FromSeconds(20));
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.BootstrapSnapshotCount == 1);

        var background = shell.NotifyApplicationDeactivatedAsync();
        await backgroundArrived.Task.WaitAsync(WaitTimeout);
        var resume = shell.NotifyApplicationActivatedAsync();
        shell.IsDrawerOpen = true;
        try
        {
            // Both the resume and its navigation update must stay behind the unapplied background scope.
            Assert.Empty(desktop.Subscriptions);
            time.Advance(TimeSpan.FromSeconds(2));
            applyBackground.TrySetResult();
            await Task.WhenAll(resume, background).WaitAsync(WaitTimeout);
            Assert.Collection(desktop.Subscriptions,
                subscription => Assert.False(subscription.IsForeground),
                subscription =>
                {
                    Assert.True(subscription.IsForeground);
                    Assert.True(subscription.IncludeChatList);
                });
            Assert.Equal(1, desktop.Events);
        }
        finally
        {
            applyBackground.TrySetResult();
        }
    }

    [Fact]
    public async Task AShortResumeUsesOneBudgetEvenWhenTheBackgroundScopeNeverArrives()
    {
        using var temp = new TempDirectory();
        var time = new ManualTimeProvider();
        var applyBackground = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop = new EfficiencyDesktop { BeforeApplySubscription = _ => applyBackground.Task };
        await using var shell = CreateShell(desktop, temp.Path, time, requestDeadline: TimeSpan.FromSeconds(20));
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.BootstrapSnapshotCount == 1);

        var background = shell.NotifyApplicationDeactivatedAsync();
        var resume = shell.NotifyApplicationActivatedAsync();
        try
        {
            time.Advance(TimeSpan.FromSeconds(5));
            await resume.WaitAsync(WaitTimeout);
            await WaitUntilAsync(() => shell.IsConnected && shell.BootstrapSnapshotCount == 2);
            Assert.Empty(desktop.Subscriptions);
            Assert.Contains("foreground=true", desktop.LastEventQuery, StringComparison.Ordinal);
            Assert.Equal(2, desktop.Events);
        }
        finally
        {
            applyBackground.TrySetResult();
            await background.WaitAsync(WaitTimeout);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheResumeBudgetDoesNotStopAReplacementThatIsStillBootstrapping(bool rejectForegroundScope)
    {
        using var temp = new TempDirectory();
        var time = new ManualTimeProvider();
        var desktop = new EfficiencyDesktop { PingOnForegroundReturn = false };
        await using var shell = CreateShell(desktop, temp.Path, time, requestDeadline: TimeSpan.FromSeconds(20));
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.BootstrapSnapshotCount == 1);
        await shell.NotifyApplicationDeactivatedAsync();

        var bootstrap = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        desktop.BootstrapGate = bootstrap;
        desktop.RejectForegroundSubscription = rejectForegroundScope;
        var resume = shell.NotifyApplicationActivatedAsync();
        try
        {
            await WaitUntilAsync(() => desktop.Subscriptions is [_, { IsForeground: true }]);
            if (!rejectForegroundScope)
            {
                desktop.CloseEventStream();
                await WaitUntilAsync(() => shell.Client.State == RemoteLinkState.Disconnected && time.PendingTimerCount > 1);
                time.Advance(TimeSpan.FromSeconds(1));
            }

            await WaitUntilAsync(() => desktop.Events == 2 && shell.Client.State == RemoteLinkState.Connecting);
            time.Advance(TimeSpan.FromSeconds(5));
            await resume.WaitAsync(WaitTimeout);
            bootstrap.TrySetResult();
            await WaitUntilAsync(() => shell.IsConnected && shell.BootstrapSnapshotCount == 2);
            Assert.Equal(2, desktop.Events);
        }
        finally
        {
            bootstrap.TrySetResult();
        }
    }

    [Fact]
    public async Task LongResumeRetriesAnUnansweredOpeningRequestButGivesTheNextAttemptItsFullBudget()
    {
        using var temp = new TempDirectory();
        var time = new ManualTimeProvider();
        var desktop = new EfficiencyDesktop();
        await using var shell = CreateShell(desktop, temp.Path, time, requestDeadline: TimeSpan.FromSeconds(20));
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.BootstrapSnapshotCount == 1);
        shell.Chat.PromptText = "Keep this draft";
        await shell.NotifyApplicationDeactivatedAsync();
        time.Freeze(TimeSpan.FromMinutes(10));

        var headers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        desktop.EventHeaders = headers;
        await shell.NotifyApplicationActivatedAsync();
        await WaitUntilAsync(() => desktop.Events == 2);
        time.Advance(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => shell.Client.Stats.Snapshot().StreamFailures == 1 && time.PendingTimerCount > 0);
        time.Advance(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => desktop.Events == 3);
        time.Advance(TimeSpan.FromSeconds(4));
        headers.SetResult();
        await WaitUntilAsync(() => shell.IsLive && shell.BootstrapSnapshotCount == 2);
        Assert.Equal(1, desktop.Hellos);
        Assert.Equal(3, desktop.Events);
        Assert.Equal("Keep this draft", shell.Chat.PromptText);
        Assert.Empty(desktop.Commands);
    }

    [Fact]
    public async Task DesktopTunnelLaunchDoesNotCancelTheFirstGrantAtTheDirectConnectionDeadline()
    {
        var time = new ManualTimeProvider();
        var grant = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop = new EfficiencyDesktop { HelloHeaders = grant };
        await using var client = new LumiRemoteClient("pc", "Desktop", desktop, TimeSpan.FromSeconds(20),
            WaitTimeout, new TrustedRouteVerifier(), time: time) { IsDesktop = true };
        var hello = client.HelloAsync("https://lumi-11111111111111111111111111111111-47653.euw.devtunnels.ms",
            default, firstAttempt: true);
        await WaitUntilAsync(() => desktop.Hellos == 1);
        time.Advance(TimeSpan.FromSeconds(4));
        grant.SetResult();
        Assert.NotNull(await hello.WaitAsync(WaitTimeout));
    }

    [Fact]
    public async Task PairedLaunchRetriesASilentHelloButGivesTheDesktopTimeToPrepareTheSnapshot()
    {
        using var temp = new TempDirectory();
        var time = new ManualTimeProvider();
        var hello = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var headers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop = new EfficiencyDesktop { HelloHeaders = hello, EventHeaders = headers };
        await using var shell = CreateShell(desktop, temp.Path, time, requestDeadline: TimeSpan.FromSeconds(20));
        var start = shell.StartAsync();
        await WaitUntilAsync(() => desktop.Hellos == 1);
        time.Advance(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => shell.Client.State == RemoteLinkState.Error && time.PendingTimerCount > 0);
        hello.SetResult();
        time.Advance(TimeSpan.FromSeconds(1));
        await start.WaitAsync(WaitTimeout);
        // The desktop builds the snapshot before it sends the event stream headers.
        await WaitUntilAsync(() => desktop.Events == 1);
        time.Advance(TimeSpan.FromSeconds(4));
        headers.SetResult();
        await WaitUntilAsync(() => shell.IsLive);
        Assert.Equal(2, desktop.Hellos);
        Assert.Equal(1, desktop.Events);
    }

    [Fact]
    public async Task ReconnectRetriesWhenTheHeadersArriveButTheBootstrapDoesNot()
    {
        using var temp = new TempDirectory();
        var time = new ManualTimeProvider();
        var desktop = new EfficiencyDesktop();
        await using var shell = CreateShell(desktop, temp.Path, time, requestDeadline: TimeSpan.FromSeconds(1));
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.BootstrapSnapshotCount == 1);
        await shell.NotifyApplicationDeactivatedAsync();
        time.Advance(TimeSpan.FromSeconds(61));
        await WaitUntilAsync(() => !shell.Client.IsEventStreamActive);

        var missingBootstrap = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        desktop.BootstrapGate = missingBootstrap;
        try
        {
            await shell.NotifyApplicationActivatedAsync();
            await WaitUntilAsync(() => desktop.Events == 2);
            await WaitUntilAsync(() => shell.Client.Stats.Snapshot().StreamFailures == 1);
            Assert.Equal(1, shell.BootstrapSnapshotCount);
            desktop.BootstrapGate = null;
            await WaitUntilAsync(() => time.PendingTimerCount > 0);
            time.Advance(TimeSpan.FromSeconds(1));
            await WaitUntilAsync(() => shell.IsConnected && shell.BootstrapSnapshotCount == 2);
            Assert.Equal(3, desktop.Events);
        }
        finally
        {
            missingBootstrap.TrySetResult();
        }
    }

    [Fact]
    public async Task AnUnreachablePcStopsRetryingUntilTheUserRetries()
    {
        using var temp = new TempDirectory();
        var time = new ManualTimeProvider();
        var desktop = new EfficiencyDesktop { FailEvents = true };
        await using var shell = CreateShell(
            desktop,
            temp.Path,
            time,
            giveUpAfter: TimeSpan.FromSeconds(30));
        await shell.StartAsync();

        for (var step = 0; step < 200 && !shell.IsConnectionOffline; step++)
        {
            await Task.Delay(5);
            time.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.True(shell.IsConnectionOffline);
        Assert.True(shell.ShowRetryConnectionAction);
        Assert.StartsWith("Can't reach TEST-PC.", shell.ConnectionBannerText, StringComparison.Ordinal);
        var attempts = desktop.Events;
        Assert.InRange(attempts, 3, 8);

        // Offline means no timer is driving more attempts.
        time.Advance(TimeSpan.FromMinutes(30));
        await Task.Delay(100);
        Assert.Equal(attempts, desktop.Events);

        desktop.FailEvents = false;
        await shell.RetryConnectionCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => shell.IsConnected);
        Assert.False(shell.IsConnectionOffline);
    }

    [Fact]
    public async Task ANetworkThatComesBackEndsTheOfflineWaitAtOnce()
    {
        using var temp = new TempDirectory();
        var time = new ManualTimeProvider();
        var network = new PushedNetworkMonitor();
        var desktop = new EfficiencyDesktop { FailEvents = true };
        await using var shell = CreateShell(desktop, temp.Path, time, network: network);
        network.Report(false);

        await shell.StartAsync();
        await WaitUntilAsync(() => shell.IsConnectionOffline);
        Assert.StartsWith("This phone is offline.", shell.ConnectionBannerText, StringComparison.Ordinal);
        var attempts = desktop.Events;

        desktop.FailEvents = false;
        network.Report(true);
        await WaitUntilAsync(() => shell.IsConnected);
        Assert.Equal(attempts + 1, desktop.Events);
    }

    [Fact]
    public async Task AMessageSentBeforeTheAppLeavesStillCompletes()
    {
        using var temp = new TempDirectory();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop = new EfficiencyDesktop
        {
            CommandResponder = async command =>
            {
                if (command.Action == RemoteProtocol.Actions.SendMessage)
                    await release.Task;
                return new RemoteCommandResult { Ok = true, RequestId = command.RequestId, ChatId = Guid.NewGuid() };
            }
        };
        desktop.Capabilities.Remove(RemoteProtocol.Capabilities.ResumePingV1);
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.IsConnected);

        shell.Chat.PromptText = "Sent just before locking the phone";
        var send = shell.Chat.SendCommand.ExecuteAsync(null);
        await WaitUntilAsync(() => desktop.Commands.Any(command => command.Action == RemoteProtocol.Actions.SendMessage));
        await shell.NotifyApplicationDeactivatedAsync();
        Assert.False(shell.Client.IsEventStreamActive);

        release.SetResult();
        await send.WaitAsync(WaitTimeout);
        Assert.Null(shell.Chat.ErrorText);
        Assert.Equal("", shell.Chat.PromptText);
        Assert.Single(desktop.Commands, command => command.Action == RemoteProtocol.Actions.SendMessage);
    }

    [Fact]
    public async Task UnchangedChatRefreshesCostNoTranscriptBody()
    {
        using var temp = new TempDirectory();
        var chatId = Guid.NewGuid();
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, ActiveChatId = chatId },
            TranscriptResponder = (id, known) => Task.FromResult(known == "v1"
                ? new RemoteTranscript
                {
                    ChatId = id, IsUnchanged = true, TranscriptVersion = "v1", Revision = 1,
                    Status = new RemoteChatStatus { ChatId = id, StatusText = "still idle" }
                }
                : Transcript(id, "v1", "Hello"))
        };
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => AnswerText(shell) == "Hello" && !shell.Chat.IsLoading);
        var turn = Assert.Single(shell.Chat.Turns);

        for (var cycle = 0; cycle < 3; cycle++)
        {
            shell.IsDrawerOpen = true;
            shell.IsDrawerOpen = false;
            await WaitUntilAsync(() => desktop.TranscriptKnown.Count == cycle + 2);
        }

        await WaitUntilAsync(() => shell.Chat.StatusText == "still idle");
        Assert.Equal([null, "v1", "v1", "v1"], desktop.TranscriptKnown);
        Assert.Same(turn, Assert.Single(shell.Chat.Turns));
        Assert.Equal(3, shell.Client.Stats.Snapshot().TranscriptsUnchanged);
    }

    [Fact]
    public async Task AnUnchangedAnswerThatNoLongerMatchesReadsTheWholeWindow()
    {
        using var temp = new TempDirectory();
        var chatId = Guid.NewGuid();
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, ActiveChatId = chatId },
            TranscriptResponder = (id, known) => Task.FromResult(known is null
                ? Transcript(id, "v1", "Hello")
                : new RemoteTranscript
                {
                    ChatId = id, IsUnchanged = true, TranscriptVersion = "someone-else", Revision = 1,
                    Status = new RemoteChatStatus { ChatId = id }
                })
        };
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => AnswerText(shell) == "Hello");

        await shell.RefreshTranscriptAsync();
        await WaitUntilAsync(() => desktop.TranscriptKnown.Count == 3);
        Assert.Equal([null, "v1", null], desktop.TranscriptKnown);
    }

    [Fact]
    public async Task AChatOpenedFreshIsShownFromAReadMadeWhileItsSubscriptionIsOnItsWay()
    {
        using var temp = new TempDirectory();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var reads = new ListedReads();
        reads.Chats[first] = ("v-first", "First");
        reads.Chats[second] = ("v-second", "Second");
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, ActiveChatId = first },
            TranscriptResponder = reads.Answer
        };
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => AnswerText(shell) == "First" && !shell.Chat.IsLoading);

        // The desktop is slow to take the new subscription: the chat is read meanwhile and shown, unconfirmed.
        var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        desktop.SubscriptionAnswer = () => subscribed.Task;
        OpenChat(shell, second);
        await WaitUntilAsync(() => AnswerText(shell) == "Second" && !shell.Chat.IsLoading);
        await WaitUntilAsync(() => desktop.Subscriptions.Any(subscription => subscription.ChatId == second));
        Assert.True(shell.Chat.IsConfirmingTranscript);
        Assert.False(shell.Chat.CanNavigateTranscript);
        shell.Chat.PromptText = "Thanks";
        Assert.False(shell.Chat.SendCommand.CanExecute(null));
        Assert.Equal(new string?[] { null }, reads.Of(second));
        Assert.Empty(MarksOf(desktop, second));

        // Once subscribed, a cheap read confirms what is shown, and only then is the chat marked read.
        subscribed.SetResult();
        await WaitUntilAsync(() => MarksOf(desktop, second).Length == 1);
        Assert.Equal(new string?[] { null, "v-second" }, reads.Of(second));
        Assert.Equal("2", Assert.Single(MarksOf(desktop, second)).Get("readThroughMessageCount"));
        Assert.False(shell.Chat.IsConfirmingTranscript);
        Assert.True(shell.Chat.SendCommand.CanExecute(null));
        Assert.True(shell.Chat.CanNavigateTranscript);
    }

    [Fact]
    public async Task ReturningToARecentChatShowsItsWindowBeforeThePcRepliesButDoesNotActOnIt()
    {
        using var temp = new TempDirectory();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var reads = new ListedReads();
        reads.Chats[first] = ("a", "First");
        reads.Chats[second] = ("b", "Second");
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, ActiveChatId = first },
            TranscriptResponder = reads.Answer
        };
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => MarksOf(desktop, first).Length == 1);
        shell.Chat.PromptText = "My draft";
        OpenChat(shell, second);
        await WaitUntilAsync(() => MarksOf(desktop, second).Length == 1);

        var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        desktop.SubscriptionAnswer = () => subscribed.Task;
        var confirmation = reads.Hold(first, "a");
        OpenChat(shell, first);
        Assert.Equal("First", AnswerText(shell));
        Assert.Equal("My draft", shell.Chat.PromptText);
        Assert.True(shell.Chat.IsConfirmingTranscript);
        Assert.False(shell.Chat.SendCommand.CanExecute(null));
        Assert.False(shell.Chat.CanAnswerRequests);
        Assert.Single(reads.Of(first));
        Assert.Single(MarksOf(desktop, first));

        subscribed.SetResult();
        await WaitUntilAsync(() => reads.Of(first).Length == 2);
        Assert.Equal("a", reads.Of(first)[1]);
        Assert.True(shell.Chat.IsConfirmingTranscript);
        confirmation.SetResult(UnreadTranscript(first, "a", "new", "Changed on the PC"));
        await WaitUntilAsync(() => !shell.Chat.IsConfirmingTranscript);
        Assert.Equal("Changed on the PC", AnswerText(shell));
        Assert.True(shell.Chat.SendCommand.CanExecute(null));
        Assert.Equal("My draft", shell.Chat.PromptText);
    }

    [Fact]
    public async Task AnUnchangedRecentWindowAcknowledgesOnlyTheMarkConfirmedOnThisVisit()
    {
        using var temp = new TempDirectory();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var reads = new ListedReads();
        reads.Chats[first] = ("a", "First");
        reads.Chats[second] = ("b", "Second");
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, ActiveChatId = first },
            TranscriptResponder = reads.Answer
        };
        desktop.Capabilities.Add(RemoteProtocol.Capabilities.ChatReadStateV1);
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => MarksOf(desktop, first).Length == 1);
        OpenChat(shell, second);
        await WaitUntilAsync(() => MarksOf(desktop, second).Length == 1);

        // Marking the chat unread on the PC doesn't change its transcript version.
        var mark = Guid.NewGuid();
        var confirmation = reads.Hold(first, "a");
        OpenChat(shell, first);
        var preview = Assert.Single(shell.Chat.Turns);
        Assert.True(shell.Chat.IsConfirmingTranscript);
        Assert.Single(MarksOf(desktop, first));
        var unchanged = UnreadTranscript(first, "a", "a", "First");
        unchanged.Status.MobileUnreadMark = mark;
        confirmation.SetResult(unchanged);
        await WaitUntilAsync(() => MarksOf(desktop, first).Length == 2);
        Assert.Equal(mark, MarksOf(desktop, first)[1].GetGuid("mobileUnreadMark"));
        Assert.False(shell.Chat.IsConfirmingTranscript);
        Assert.Same(preview, Assert.Single(shell.Chat.Turns));
    }

    [Fact]
    public async Task WindowsInMemoryAreBoundedAndAFailedConfirmationLeavesTheCopyReadable()
    {
        using var temp = new TempDirectory();
        var ids = Enumerable.Range(0, PhoneCopy.WindowsInMemory + 1).Select(_ => Guid.NewGuid()).ToArray();
        var reads = new ListedReads();
        foreach (var id in ids)
            reads.Chats[id] = (id.ToString("N"), id.ToString());
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, ActiveChatId = ids[0] },
            TranscriptResponder = reads.Answer
        };
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => MarksOf(desktop, ids[0]).Length == 1);
        foreach (var id in ids.Skip(1))
        {
            OpenChat(shell, id);
            await WaitUntilAsync(() => MarksOf(desktop, id).Length == 1);
        }

        OpenChat(shell, ids[0]);
        await WaitUntilAsync(() => MarksOf(desktop, ids[0]).Length == 2);
        Assert.Null(reads.Of(ids[0])[1]);
        var last = ids[^1];
        var confirmation = reads.Hold(last, last.ToString("N"));
        OpenChat(shell, last);
        Assert.Equal(last.ToString(), AnswerText(shell));
        Assert.True(shell.Chat.IsConfirmingTranscript);
        confirmation.SetResult(Transcript(ids[0], "wrong", "Wrong chat"));
        await WaitUntilAsync(() => !string.IsNullOrEmpty(shell.Chat.TranscriptErrorText));
        Assert.Equal(last.ToString(), AnswerText(shell));
        shell.Chat.PromptText = "Thanks";
        Assert.False(shell.Chat.SendCommand.CanExecute(null));
        Assert.Single(MarksOf(desktop, last));
    }

    [Fact]
    public async Task RequestsReadBeforeTheSubscriptionAreAnsweredOnlyOnceTheDesktopConfirmsThem()
    {
        using var temp = new TempDirectory();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var reads = new ListedReads();
        reads.Chats[first] = ("v-first", "First");
        reads.Chats[second] = ("v-second", "Second");
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, ActiveChatId = first },
            TranscriptResponder = reads.Answer
        };
        desktop.Capabilities.Add(RemoteProtocol.Capabilities.InteractiveResponsesV1);
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => AnswerText(shell) == "First" && !shell.Chat.IsLoading);

        // The early read shows a form waiting for the user, before the desktop confirms it.
        var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        desktop.SubscriptionAnswer = () => subscribed.Task;
        var early = reads.Hold(second, known: null);
        OpenChat(shell, second);
        await WaitUntilAsync(() => reads.Of(second).Length == 1);
        var waiting = UnreadTranscript(second, null, "v-second", "Second");
        waiting.Turns[0].Items.Add(new RemoteTranscriptItem
        {
            Id = "input", Kind = RemoteProtocol.ItemKinds.Input,
            InputRequest = new() { Kind = "form", Status = "Waiting",
                Definition = """{"id":"form","title":"Form","fields":[{"id":"name","label":"Name"}]}""" }
        });
        early.SetResult(waiting);
        await WaitUntilAsync(() => AnswerText(shell) == "Second" && !shell.Chat.IsLoading);
        var state = new StrataTheme.Controls.InteractiveState { Values = new() { ["name"] = "Adir" } }.ToJson();
        Assert.True(shell.Chat.IsConfirmingTranscript);
        Assert.False(shell.Chat.CanAnswerRequests);
        Assert.False((await shell.Chat.RequestInteractionAsync("input", "form", state, "submit")).Accepted);
        await shell.Chat.AnswerQuestionAsync("question", "Yes");
        Assert.DoesNotContain(desktop.Commands, command =>
            command.Action is RemoteProtocol.Actions.UpdateInteraction or RemoteProtocol.Actions.AnswerQuestion);

        // Once the desktop confirms the chat, the same answers go through.
        subscribed.SetResult();
        await WaitUntilAsync(() => !shell.Chat.IsConfirmingTranscript && MarksOf(desktop, second).Length == 1);
        Assert.True(shell.Chat.CanAnswerRequests);
        Assert.True((await shell.Chat.RequestInteractionAsync("input", "form", state, "submit")).Accepted);
        await shell.Chat.AnswerQuestionAsync("question", "Yes");
        Assert.Single(desktop.Commands, command => command.Action == RemoteProtocol.Actions.UpdateInteraction);
        Assert.Single(desktop.Commands, command => command.Action == RemoteProtocol.Actions.AnswerQuestion);
    }

    [Fact]
    public async Task AChatSubscribedBeforeItsEarlyReadLandsIsConfirmedAfterThatRead()
    {
        using var temp = new TempDirectory();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var reads = new ListedReads();
        reads.Chats[first] = ("v-first", "First");
        reads.Chats[second] = ("v-second", "Second");
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, ActiveChatId = first },
            TranscriptResponder = reads.Answer
        };
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => AnswerText(shell) == "First" && !shell.Chat.IsLoading);

        // The subscription is in place first: the open waits for its early read rather than reading the chat twice.
        var early = reads.Hold(second, known: null);
        OpenChat(shell, second);
        await WaitUntilAsync(() => desktop.Subscriptions.Any(subscription => subscription.ChatId == second));
        await Task.Delay(100);
        Assert.True(shell.Chat.IsLoading);
        Assert.Null(AnswerText(shell));
        Assert.Equal(new string?[] { null }, reads.Of(second));
        Assert.Empty(MarksOf(desktop, second));

        // The early read shows the chat, and the read the open owed then confirms it.
        early.SetResult(UnreadTranscript(second, null, "v-second", "Second"));
        await WaitUntilAsync(() => MarksOf(desktop, second).Length == 1);
        Assert.Equal("Second", AnswerText(shell));
        Assert.Equal(new string?[] { null, "v-second" }, reads.Of(second));
        Assert.False(shell.Chat.IsLoading);
        Assert.False(shell.Chat.IsConfirmingTranscript);
    }

    [Fact]
    public async Task AnEarlyReadOfTheWrongChatLeavesTheOpenToTheReadAfterItsSubscription()
    {
        using var temp = new TempDirectory();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var reads = new ListedReads();
        reads.Chats[first] = ("v-first", "First");
        reads.Chats[second] = ("v-second", "Second");
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, ActiveChatId = first },
            TranscriptResponder = reads.Answer
        };
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => AnswerText(shell) == "First" && !shell.Chat.IsLoading);

        // Before the subscription, the desktop answers for another chat: nothing is shown, and no error either.
        var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        desktop.SubscriptionAnswer = () => subscribed.Task;
        var early = reads.Hold(second, known: null);
        OpenChat(shell, second);
        await WaitUntilAsync(() => reads.Of(second).Length == 1);
        early.SetResult(Transcript(Guid.NewGuid(), "v-other", "Another chat"));
        await Task.Delay(100);
        Assert.True(shell.Chat.IsLoading);
        Assert.Null(shell.Chat.TranscriptErrorText);
        Assert.Null(AnswerText(shell));

        // The read after the subscription shows the chat and marks it read.
        subscribed.SetResult();
        await WaitUntilAsync(() => AnswerText(shell) == "Second" && !shell.Chat.IsLoading);
        await WaitUntilAsync(() => MarksOf(desktop, second).Length == 1);
        Assert.Equal(new string?[] { null, null }, reads.Of(second));
        Assert.Null(shell.Chat.TranscriptErrorText);
        Assert.False(shell.Chat.IsConfirmingTranscript);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task AnEarlyReadBindsTheOpenToTheMarkItShowsButOnlyItsConfirmationAcknowledgesIt(
        bool shownWithMark,
        bool markedAgain)
    {
        using var temp = new TempDirectory();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var reads = new ListedReads();
        reads.Chats[first] = ("v-first", "First");
        reads.Chats[second] = ("v-second", "Second");
        var shownMark = shownWithMark ? Guid.NewGuid() : (Guid?)null;
        var desktopMark = shownMark;
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, ActiveChatId = first },
            // Each read of the chat carries the manual unread mark the desktop holds at that moment.
            TranscriptResponder = async (chatId, known) =>
            {
                var transcript = await reads.Answer(chatId, known);
                if (chatId == second)
                    transcript.Status!.MobileUnreadMark = desktopMark;
                return transcript;
            }
        };
        desktop.Capabilities.Add(RemoteProtocol.Capabilities.ChatReadStateV1);
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => AnswerText(shell) == "First" && !shell.Chat.IsLoading);

        // The early read shows the chat, unconfirmed, as it was then: nothing is acknowledged yet.
        var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        desktop.SubscriptionAnswer = () => subscribed.Task;
        OpenChat(shell, second);
        await WaitUntilAsync(() => AnswerText(shell) == "Second" && !shell.Chat.IsLoading);
        Assert.True(shell.Chat.IsConfirmingTranscript);
        Assert.Empty(MarksOf(desktop, second));

        // Before the desktop confirms the chat, it is marked unread there with a mark the phone never showed.
        var newMark = Guid.NewGuid();
        if (markedAgain)
        {
            var statusVersion = shell.Chat.StatusVersion;
            desktopMark = newMark;
            desktop.Push(RemoteProtocol.Events.ChatStatus, JsonSerializer.Serialize(
                new RemoteChatStatus { ChatId = second, HasUnreadMessages = true, MobileUnreadMark = newMark },
                RemoteJsonContext.Default.RemoteChatStatus));
            await WaitUntilAsync(() => shell.Chat.StatusVersion != statusVersion);
        }

        subscribed.SetResult();
        await WaitUntilAsync(() => !shell.Chat.IsConfirmingTranscript);
        if (!markedAgain)
        {
            // The confirmation acknowledges the mark the open showed.
            await WaitUntilAsync(() => MarksOf(desktop, second).Length == 1);
            Assert.Equal(shownMark, Assert.Single(MarksOf(desktop, second)).GetGuid("mobileUnreadMark"));
            return;
        }

        // The new mark stays: the confirmation does not clear it ...
        await Task.Delay(100);
        Assert.Empty(MarksOf(desktop, second));
        Assert.True(shell.Chat.HasUnreadMessages);

        // ... until the chat is opened again.
        OpenChat(shell, second);
        await WaitUntilAsync(() => MarksOf(desktop, second).Length == 1);
        Assert.Equal(newMark, Assert.Single(MarksOf(desktop, second)).GetGuid("mobileUnreadMark"));
    }

    [Fact]
    public async Task AnEarlyReadTheDesktopCannotConfirmStaysReadableAndNothingActsOnIt()
    {
        using var temp = new TempDirectory();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var reads = new ListedReads();
        reads.Chats[first] = ("v-first", "First");
        reads.Chats[second] = ("v-second", "Second");
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, ActiveChatId = first },
            TranscriptResponder = reads.Answer
        };
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => AnswerText(shell) == "First" && !shell.Chat.IsLoading);

        var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        desktop.SubscriptionAnswer = () => subscribed.Task;
        var confirmation = reads.Hold(second, known: "v-second");
        OpenChat(shell, second);
        await WaitUntilAsync(() => AnswerText(shell) == "Second" && shell.Chat.IsConfirmingTranscript);
        shell.Chat.PromptText = "Thanks";

        // The desktop cannot confirm the early read: it stays to be read, and sending, answering and editing stay shut.
        subscribed.SetResult();
        await WaitUntilAsync(() => reads.Of(second).Length == 2);
        confirmation.SetResult(Transcript(first, "v-first", "First"));
        await WaitUntilAsync(() => !string.IsNullOrEmpty(shell.Chat.TranscriptErrorText));
        Assert.Equal("Second", AnswerText(shell));
        Assert.False(shell.Chat.IsLoading);
        Assert.True(shell.Chat.IsConfirmingTranscript);
        Assert.False(shell.Chat.SendCommand.CanExecute(null));
        Assert.False(shell.Chat.CanAnswerRequests);
        Assert.False(shell.Chat.CanNavigateTranscript);
        Assert.Empty(MarksOf(desktop, second));

        // The next read confirms what is still on screen, and only then is the chat the user's to act on.
        desktop.Push(RemoteProtocol.Events.TranscriptInvalidated, JsonSerializer.Serialize(
            new RemoteTranscriptInvalidated { ChatId = second, Revision = 2 },
            RemoteJsonContext.Default.RemoteTranscriptInvalidated));
        await WaitUntilAsync(() => MarksOf(desktop, second).Length == 1);
        Assert.Equal(new string?[] { null, "v-second", "v-second" }, reads.Of(second));
        Assert.Null(shell.Chat.TranscriptErrorText);
        Assert.True(shell.Chat.SendCommand.CanExecute(null));
    }

    [Fact]
    public async Task ASuggestionPickedInANotificationGoesOnlyOnceTheDesktopConfirmsItsChat()
    {
        using var temp = new TempDirectory();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var reads = new ListedReads();
        reads.Chats[first] = ("v-first", "First");
        reads.Chats[second] = ("v-second", "Second");
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, ActiveChatId = first },
            TranscriptResponder = reads.Answer
        };
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => AnswerText(shell) == "First" && !shell.Chat.IsLoading);

        // The suggestion waits in the composer while the chat it names is read before its subscription.
        var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        desktop.SubscriptionAnswer = () => subscribed.Task;
        var early = reads.Hold(second, known: null);
        shell.SendFromNotification(second, "Ship it");
        await WaitUntilAsync(() => reads.Of(second).Length == 1);
        Assert.Equal("Ship it", shell.Chat.PromptText);

        // That read shows the chat, unconfirmed: nothing goes on its account.
        early.SetResult(UnreadTranscript(second, null, "v-second", "Second"));
        await WaitUntilAsync(() => AnswerText(shell) == "Second" && !shell.Chat.IsLoading);
        Assert.True(shell.Chat.IsConfirmingTranscript);
        await Task.Delay(100);
        Assert.DoesNotContain(desktop.Commands, command => command.Action == RemoteProtocol.Actions.SendMessage);
        Assert.Equal("Ship it", shell.Chat.PromptText);

        // Once the desktop confirms the chat, the suggestion goes, once.
        subscribed.SetResult();
        await WaitUntilAsync(() => desktop.Commands.Any(command => command.Action == RemoteProtocol.Actions.SendMessage));
        var sent = Assert.Single(desktop.Commands, command => command.Action == RemoteProtocol.Actions.SendMessage);
        Assert.Equal("Ship it", sent.Get("message"));
        Assert.Equal(second.ToString(), sent.Get("chatId"));
        Assert.False(shell.Chat.IsConfirmingTranscript);
    }

    [Fact]
    public async Task ASuggestionPickedInANotificationStaysADraftWhenTheDesktopCannotConfirmItsChat()
    {
        using var temp = new TempDirectory();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var reads = new ListedReads();
        reads.Chats[first] = ("v-first", "First");
        reads.Chats[second] = ("v-second", "Second");
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, ActiveChatId = first },
            TranscriptResponder = reads.Answer
        };
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => AnswerText(shell) == "First" && !shell.Chat.IsLoading);

        var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        desktop.SubscriptionAnswer = () => subscribed.Task;
        var confirmation = reads.Hold(second, known: "v-second");
        shell.SendFromNotification(second, "Ship it");
        await WaitUntilAsync(() => AnswerText(shell) == "Second" && shell.Chat.IsConfirmingTranscript);

        // The desktop cannot confirm the chat: it can only be read, and the suggestion stays in the composer.
        subscribed.SetResult();
        await WaitUntilAsync(() => reads.Of(second).Length == 2);
        confirmation.SetResult(Transcript(first, "v-first", "First"));
        await WaitUntilAsync(() => !string.IsNullOrEmpty(shell.Chat.TranscriptErrorText));
        await Task.Delay(100);
        Assert.True(shell.Chat.IsConfirmingTranscript);
        Assert.DoesNotContain(desktop.Commands, command => command.Action == RemoteProtocol.Actions.SendMessage);
        Assert.Equal("Ship it", shell.Chat.PromptText);

        // Nor does it go once a later read shows the chat: it is the user's to send now.
        desktop.Push(RemoteProtocol.Events.TranscriptInvalidated, JsonSerializer.Serialize(
            new RemoteTranscriptInvalidated { ChatId = second, Revision = 2 },
            RemoteJsonContext.Default.RemoteTranscriptInvalidated));
        await WaitUntilAsync(() => AnswerText(shell) == "Second" && MarksOf(desktop, second).Length == 1);
        await Task.Delay(100);
        Assert.DoesNotContain(desktop.Commands, command => command.Action == RemoteProtocol.Actions.SendMessage);
        Assert.Equal("Ship it", shell.Chat.PromptText);
        Assert.True(shell.Chat.SendCommand.CanExecute(null));
    }

    [Fact]
    public async Task ASuggestionPickedInANotificationStaysADraftWhenItsChatAlreadyFailedToLoad()
    {
        using var temp = new TempDirectory();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var reads = new ListedReads();
        reads.Chats[first] = ("v-first", "First");
        reads.Chats[second] = ("v-second", "Second");
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, ActiveChatId = first },
            TranscriptResponder = reads.Answer
        };
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => AnswerText(shell) == "First" && !shell.Chat.IsLoading);

        // The tap opens the chat before the browser hands over the suggestion it carries, and the
        // desktop cannot confirm that chat in between.
        var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        desktop.SubscriptionAnswer = () => subscribed.Task;
        var confirmation = reads.Hold(second, known: "v-second");
        shell.OpenChatFromNotification(second, null);
        await WaitUntilAsync(() => AnswerText(shell) == "Second" && shell.Chat.IsConfirmingTranscript);
        subscribed.SetResult();
        await WaitUntilAsync(() => reads.Of(second).Length == 2);
        confirmation.SetResult(Transcript(first, "v-first", "First"));
        await WaitUntilAsync(() => !string.IsNullOrEmpty(shell.Chat.TranscriptErrorText));
        Assert.False(shell.Chat.IsLoading);

        // The suggestion then arrives: nothing confirmed its chat, so it stays in the composer.
        shell.SendFromNotification(second, "Ship it");
        await Task.Delay(100);
        Assert.DoesNotContain(desktop.Commands, command => command.Action == RemoteProtocol.Actions.SendMessage);
        Assert.Equal("Ship it", shell.Chat.PromptText);

        // Nor does it go once a later read shows the chat: it is the user's to send now.
        desktop.Push(RemoteProtocol.Events.TranscriptInvalidated, JsonSerializer.Serialize(
            new RemoteTranscriptInvalidated { ChatId = second, Revision = 2 },
            RemoteJsonContext.Default.RemoteTranscriptInvalidated));
        await WaitUntilAsync(() => AnswerText(shell) == "Second" && MarksOf(desktop, second).Length == 1);
        await Task.Delay(100);
        Assert.DoesNotContain(desktop.Commands, command => command.Action == RemoteProtocol.Actions.SendMessage);
        Assert.Equal("Ship it", shell.Chat.PromptText);
        Assert.True(shell.Chat.SendCommand.CanExecute(null));
    }

    [Fact]
    public async Task ASuggestionPickedInANotificationStillGoesWhenOnlyARefreshOfItsShownChatFailed()
    {
        using var temp = new TempDirectory();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var reads = new ListedReads();
        reads.Chats[first] = ("v-first", "First");
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, ActiveChatId = first },
            TranscriptResponder = reads.Answer
        };
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => AnswerText(shell) == "First" && !shell.Chat.IsLoading && !shell.Chat.IsConfirmingTranscript);

        // A refresh of the confirmed chat fails: its error shows over the turns it already showed.
        desktop.TranscriptResponder = (_, _) => Task.FromResult(Transcript(second, "v-second", "Second"));
        desktop.Push(RemoteProtocol.Events.TranscriptInvalidated, JsonSerializer.Serialize(
            new RemoteTranscriptInvalidated { ChatId = first, Revision = 2 },
            RemoteJsonContext.Default.RemoteTranscriptInvalidated));
        await WaitUntilAsync(() => !string.IsNullOrEmpty(shell.Chat.TranscriptErrorText));
        Assert.Equal("First", AnswerText(shell));

        // The chat was read and confirmed, so a suggestion picked for it goes as before.
        shell.SendFromNotification(first, "Ship it");
        await WaitUntilAsync(() => desktop.Commands.Any(command => command.Action == RemoteProtocol.Actions.SendMessage));
        var sent = Assert.Single(desktop.Commands, command => command.Action == RemoteProtocol.Actions.SendMessage);
        Assert.Equal("Ship it", sent.Get("message"));
        Assert.Equal(first.ToString(), sent.Get("chatId"));
    }

    [Fact]
    public async Task AChatWhoseSubscriptionReportsTheVersionItsEarlyReadShowsIsConfirmedWithoutReadingItAgain()
    {
        using var temp = new TempDirectory();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var reads = new ListedReads();
        reads.Chats[first] = ("v-first", "First");
        reads.Chats[second] = ("v-second", "Second");
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, ActiveChatId = first },
            TranscriptResponder = reads.Answer,
            SubscribedVersion = reads.VersionOf
        };
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => AnswerText(shell) == "First" && !shell.Chat.IsLoading);

        var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        desktop.SubscriptionAnswer = () => subscribed.Task;
        OpenChat(shell, second);
        await WaitUntilAsync(() => AnswerText(shell) == "Second" && !shell.Chat.IsLoading);
        await WaitUntilAsync(() => desktop.Subscriptions.Any(subscription => subscription.ChatId == second));
        Assert.True(desktop.Subscriptions.Last(subscription => subscription.ChatId == second).ReportTranscriptVersion);
        Assert.True(shell.Chat.IsConfirmingTranscript);
        shell.Chat.PromptText = "Thanks";
        Assert.False(shell.Chat.SendCommand.CanExecute(null));
        Assert.Empty(MarksOf(desktop, second));

        // The desktop reports the version the early read shows: nothing was missed, so the chat is confirmed as is.
        subscribed.SetResult();
        await WaitUntilAsync(() => MarksOf(desktop, second).Length == 1);
        await Task.Delay(100);
        Assert.Equal(new string?[] { null }, reads.Of(second));
        Assert.Equal("2", Assert.Single(MarksOf(desktop, second)).Get("readThroughMessageCount"));
        Assert.False(shell.Chat.IsConfirmingTranscript);
        Assert.True(shell.Chat.SendCommand.CanExecute(null));
        Assert.True(shell.Chat.CanNavigateTranscript);
    }

    [Fact]
    public async Task ASuggestionPickedInANotificationGoesOnceTheSubscriptionConfirmsItsChatWithoutReadingItAgain()
    {
        using var temp = new TempDirectory();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var reads = new ListedReads();
        reads.Chats[first] = ("v-first", "First");
        reads.Chats[second] = ("v-second", "Second");
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, ActiveChatId = first },
            TranscriptResponder = reads.Answer,
            SubscribedVersion = reads.VersionOf
        };
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => AnswerText(shell) == "First" && !shell.Chat.IsLoading);

        // The suggestion waits while its chat is shown from the read made alongside its subscription.
        var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        desktop.SubscriptionAnswer = () => subscribed.Task;
        var early = reads.Hold(second, known: null);
        shell.SendFromNotification(second, "Ship it");
        await WaitUntilAsync(() => reads.Of(second).Length == 1);
        early.SetResult(UnreadTranscript(second, null, "v-second", "Second"));
        await WaitUntilAsync(() => AnswerText(shell) == "Second" && !shell.Chat.IsLoading);
        Assert.True(shell.Chat.IsConfirmingTranscript);
        await Task.Delay(100);
        Assert.DoesNotContain(desktop.Commands, command => command.Action == RemoteProtocol.Actions.SendMessage);
        Assert.Equal("Ship it", shell.Chat.PromptText);

        // The subscription vouches for that read: the suggestion goes, once, and the chat is not read again.
        subscribed.SetResult();
        await WaitUntilAsync(() => desktop.Commands.Any(command => command.Action == RemoteProtocol.Actions.SendMessage));
        await Task.Delay(100);
        var sent = Assert.Single(desktop.Commands, command => command.Action == RemoteProtocol.Actions.SendMessage);
        Assert.Equal("Ship it", sent.Get("message"));
        Assert.Equal(second.ToString(), sent.Get("chatId"));
        Assert.Equal(new string?[] { null }, reads.Of(second));
        Assert.False(shell.Chat.IsConfirmingTranscript);
    }

    [Fact]
    public async Task AChatSubscribedBeforeItsEarlyReadLandsIsConfirmedByTheVersionItsSubscriptionReported()
    {
        using var temp = new TempDirectory();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var reads = new ListedReads();
        reads.Chats[first] = ("v-first", "First");
        reads.Chats[second] = ("v-second", "Second");
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, ActiveChatId = first },
            TranscriptResponder = reads.Answer,
            SubscribedVersion = reads.VersionOf
        };
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => AnswerText(shell) == "First" && !shell.Chat.IsLoading);

        var early = reads.Hold(second, known: null);
        OpenChat(shell, second);
        await WaitUntilAsync(() => desktop.Subscriptions.Any(subscription => subscription.ChatId == second));
        await Task.Delay(100);
        Assert.True(shell.Chat.IsLoading);
        Assert.Empty(MarksOf(desktop, second));

        // The version reported with the subscription confirms the early read once it lands.
        early.SetResult(UnreadTranscript(second, null, "v-second", "Second"));
        await WaitUntilAsync(() => MarksOf(desktop, second).Length == 1);
        await Task.Delay(100);
        Assert.Equal("Second", AnswerText(shell));
        Assert.Equal(new string?[] { null }, reads.Of(second));
        Assert.False(shell.Chat.IsLoading);
        Assert.False(shell.Chat.IsConfirmingTranscript);
    }

    [Fact]
    public async Task AnEarlyReadOlderThanTheVersionItsSubscriptionReportedIsConfirmedByAReadAfterIt()
    {
        using var temp = new TempDirectory();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var reads = new ListedReads();
        reads.Chats[first] = ("v-first", "First");
        reads.Chats[second] = ("v-third", "Third");
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, ActiveChatId = first },
            TranscriptResponder = reads.Answer,
            SubscribedVersion = reads.VersionOf
        };
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => AnswerText(shell) == "First" && !shell.Chat.IsLoading);

        // The early read was taken before the chat moved on; the subscription reports the newer version.
        var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        desktop.SubscriptionAnswer = () => subscribed.Task;
        var early = reads.Hold(second, known: null);
        OpenChat(shell, second);
        await WaitUntilAsync(() => reads.Of(second).Length == 1);
        early.SetResult(UnreadTranscript(second, null, "v-second", "Second"));
        await WaitUntilAsync(() => AnswerText(shell) == "Second" && shell.Chat.IsConfirmingTranscript);

        subscribed.SetResult();
        await WaitUntilAsync(() => AnswerText(shell) == "Third" && MarksOf(desktop, second).Length == 1);
        Assert.Equal(new string?[] { null, "v-second" }, reads.Of(second));
        Assert.False(shell.Chat.IsConfirmingTranscript);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChatUncoveredWhileItLoadsIsReadAgainForWhatItMissed(bool coveredByGitChanges)
    {
        using var temp = new TempDirectory();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var reads = new ListedReads();
        reads.Chats[first] = ("v-first", "First");
        reads.Chats[second] = ("v-second", "Second");
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, ActiveChatId = first },
            TranscriptResponder = reads.Answer,
            SubscribedVersion = reads.VersionOf
        };
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        shell.UpdateLayout(393, 852);
        await shell.StartAsync();
        await WaitUntilAsync(() => AnswerText(shell) == "First" && !shell.Chat.IsLoading);

        var early = reads.Hold(second, known: null);
        OpenChat(shell, second);
        await WaitUntilAsync(() => desktop.Subscriptions.Any(subscription => subscription.ChatId == second));
        await Task.Delay(100);
        Assert.True(shell.Chat.IsLoading);

        // The chat moves on while a page covers it, which the desktop does not tell the phone.
        if (coveredByGitChanges)
            shell.Chat.OpenGitChangesCommand.Execute(null);
        else
            shell.Chat.OpenFilePreviewCommand.Execute(
                new RemoteAttachment { FileName = "notes.docx", Extension = ".docx", MessageId = Guid.NewGuid() });
        await WaitUntilAsync(() => desktop.Subscriptions[^1].IsChatCovered);
        reads.Chats[second] = ("v-third", "Third");
        if (coveredByGitChanges)
            shell.Chat.CloseGitChangesCommand.Execute(null);
        else
            shell.Chat.CloseFilePreviewCommand.Execute(null);
        await WaitUntilAsync(() => !desktop.Subscriptions[^1].IsChatCovered);

        // The early read still matches the version reported when the chat was opened, which is no longer the latest.
        early.SetResult(UnreadTranscript(second, null, "v-second", "Second"));
        await WaitUntilAsync(() => AnswerText(shell) == "Third" && !shell.Chat.IsConfirmingTranscript);
        Assert.Equal(2, reads.Of(second).Length);
    }

    [Fact]
    public async Task AnUnreadStatusArrivingWhileAnOpenIsConfirmedDoesNotReadTheChatAgain()
    {
        using var temp = new TempDirectory();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var reads = new ListedReads();
        reads.Chats[first] = ("v-first", "First");
        reads.Chats[second] = ("v-second", "Second");
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, ActiveChatId = first },
            TranscriptResponder = reads.Answer,
            SubscribedVersion = reads.VersionOf
        };
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => AnswerText(shell) == "First" && !shell.Chat.IsLoading);

        var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        desktop.SubscriptionAnswer = () => subscribed.Task;
        OpenChat(shell, second);
        await WaitUntilAsync(() => AnswerText(shell) == "Second" && !shell.Chat.IsLoading);
        await WaitUntilAsync(() => desktop.Subscriptions.Any(subscription => subscription.ChatId == second));

        // The desktop primes the chat's new scope with its status, still unread: the open marks it read itself.
        var statusVersion = shell.Chat.StatusVersion;
        desktop.Push(RemoteProtocol.Events.ChatStatus, JsonSerializer.Serialize(
            new RemoteChatStatus { ChatId = second, HasUnreadMessages = true },
            RemoteJsonContext.Default.RemoteChatStatus));
        await WaitUntilAsync(() => shell.Chat.StatusVersion != statusVersion);
        await Task.Delay(100);
        Assert.Equal(new string?[] { null }, reads.Of(second));

        subscribed.SetResult();
        await WaitUntilAsync(() => MarksOf(desktop, second).Length == 1);
        await Task.Delay(100);
        Assert.Equal(new string?[] { null }, reads.Of(second));
        Assert.Equal("2", Assert.Single(MarksOf(desktop, second)).Get("readThroughMessageCount"));
        Assert.False(shell.Chat.IsConfirmingTranscript);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnreadStatusArrivingWhileTheConfirmedOpenMarksTheChatReadIsSettledByMarkingItAgain(
        bool replyFinished)
    {
        using var temp = new TempDirectory();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var reads = new ListedReads();
        reads.Chats[first] = ("v-first", "First");
        reads.Chats[second] = ("v-second", "Second");
        var marked = new TaskCompletionSource<RemoteCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var marks = 0;
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, ActiveChatId = first },
            TranscriptResponder = reads.Answer,
            SubscribedVersion = reads.VersionOf,
            // The test answers the open's mark itself; the next mark finds the chat unread only after a reply.
            CommandResponder = command =>
            {
                if (command.Get("chatId") != second.ToString() || command.Get("readThroughMessageCount") is null)
                    return Task.FromResult(new RemoteCommandResult { Ok = true });
                return Interlocked.Increment(ref marks) switch
                {
                    1 => marked.Task,
                    2 => Task.FromResult(new RemoteCommandResult { Ok = true, HasUnreadMessages = replyFinished }),
                    _ => Task.FromResult(new RemoteCommandResult { Ok = true, HasUnreadMessages = false })
                };
            }
        };
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => AnswerText(shell) == "First" && !shell.Chat.IsLoading);

        var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        desktop.SubscriptionAnswer = () => subscribed.Task;
        OpenChat(shell, second);
        await WaitUntilAsync(() => AnswerText(shell) == "Second" && !shell.Chat.IsLoading);
        await WaitUntilAsync(() => desktop.Subscriptions.Any(subscription => subscription.ChatId == second));
        subscribed.SetResult();
        await WaitUntilAsync(() => MarksOf(desktop, second).Length == 1);

        // An unread status reaching the phone before the desktop answers the open's mark waits for that answer.
        var statusVersion = shell.Chat.StatusVersion;
        desktop.Push(RemoteProtocol.Events.ChatStatus, JsonSerializer.Serialize(
            new RemoteChatStatus { ChatId = second, HasUnreadMessages = true },
            RemoteJsonContext.Default.RemoteChatStatus));
        await WaitUntilAsync(() => shell.Chat.StatusVersion != statusVersion);
        await Task.Delay(100);
        Assert.Equal(new string?[] { null }, reads.Of(second));

        // The desktop marked the chat read. Marking it once more tells whether that status preceded the mark or
        // came with a reply finished since, which the phone then reads.
        if (replyFinished)
            reads.Chats[second] = ("v-reply", "Reply");
        marked.SetResult(new RemoteCommandResult { Ok = true, HasUnreadMessages = false });
        await WaitUntilAsync(() => MarksOf(desktop, second).Length == (replyFinished ? 3 : 2)
                                   && shell.Chat.HasUnreadMessages == false);
        await Task.Delay(150);
        Assert.Equal(replyFinished ? new string?[] { null, "v-second" } : new string?[] { null }, reads.Of(second));
        Assert.Equal(replyFinished ? "Reply" : "Second", AnswerText(shell));
        Assert.Equal(replyFinished ? 3 : 2, MarksOf(desktop, second).Length);
    }

    [Fact]
    public async Task AChatStillUnreadOnTheDesktopOnceAnOpenConfirmedItWithoutReadingIsReadOnceMore()
    {
        using var temp = new TempDirectory();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var reads = new ListedReads();
        reads.Chats[first] = ("v-first", "First");
        reads.Chats[second] = ("v-second", "Second");
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, ActiveChatId = first },
            TranscriptResponder = reads.Answer,
            SubscribedVersion = reads.VersionOf,
            // The desktop keeps the second chat unread whatever the phone has read.
            CommandResponder = command => Task.FromResult(new RemoteCommandResult
            {
                Ok = true,
                RequestId = command.RequestId,
                HasUnreadMessages = command.Get("chatId") == second.ToString()
                                    && command.Get("readThroughMessageCount") is not null
                    ? true
                    : null
            })
        };
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => AnswerText(shell) == "First" && !shell.Chat.IsLoading);

        var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        desktop.SubscriptionAnswer = () => subscribed.Task;
        OpenChat(shell, second);
        await WaitUntilAsync(() => AnswerText(shell) == "Second" && !shell.Chat.IsLoading);
        await WaitUntilAsync(() => desktop.Subscriptions.Any(subscription => subscription.ChatId == second));

        // Confirmed by the version its subscription reported, the chat is still unread on the desktop: the phone
        // reads it once more, and the mark that read makes does not ask again.
        subscribed.SetResult();
        await WaitUntilAsync(() => MarksOf(desktop, second).Length == 2);
        await Task.Delay(150);
        Assert.Equal(new string?[] { null, "v-second" }, reads.Of(second));
        Assert.Equal(2, MarksOf(desktop, second).Length);
        Assert.False(shell.Chat.IsConfirmingTranscript);
    }

    [Fact]
    public async Task InvalidationsDuringTheInitialReadShowHistoryBeforeTheCatchUpReadFinishes()
    {
        using var temp = new TempDirectory();
        var chatId = Guid.NewGuid();
        var firstRead = new TaskCompletionSource<RemoteTranscript>(TaskCreationOptions.RunContinuationsAsynchronously);
        var catchUpRead = new TaskCompletionSource<RemoteTranscript>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalRead = new TaskCompletionSource<RemoteTranscript>(TaskCreationOptions.RunContinuationsAsynchronously);
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, ActiveChatId = chatId }
        };
        desktop.TranscriptResponder = (_, _) => desktop.Transcripts switch
        {
            1 => firstRead.Task,
            2 => catchUpRead.Task,
            _ => finalRead.Task
        };
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => desktop.Transcripts == 1);

        for (var revision = 2; revision <= 5; revision++)
        {
            desktop.Push(RemoteProtocol.Events.TranscriptInvalidated, JsonSerializer.Serialize(
                new RemoteTranscriptInvalidated { ChatId = chatId, Revision = revision },
                RemoteJsonContext.Default.RemoteTranscriptInvalidated));
        }
        await WaitUntilAsync(() => shell.Client.ReceivedFrameCount >= 5);

        firstRead.SetResult(Transcript(chatId, "v1", "Available history"));
        await WaitUntilAsync(() => desktop.Transcripts == 2);
        await WaitUntilAsync(() => AnswerText(shell) == "Available history");
        Assert.False(shell.Chat.IsLoading);
        Assert.False(catchUpRead.Task.IsCompleted);

        desktop.Push(RemoteProtocol.Events.TranscriptInvalidated, JsonSerializer.Serialize(
            new RemoteTranscriptInvalidated { ChatId = chatId, Revision = 6 },
            RemoteJsonContext.Default.RemoteTranscriptInvalidated));
        await WaitUntilAsync(() => shell.Client.ReceivedFrameCount >= 6);
        catchUpRead.SetResult(Transcript(chatId, "v5", "More history", revision: 5));
        await WaitUntilAsync(() => desktop.Transcripts == 3);
        await WaitUntilAsync(() => AnswerText(shell) == "More history");
        Assert.False(finalRead.Task.IsCompleted);

        finalRead.SetResult(Transcript(chatId, "v6", "Caught up", revision: 6));
        await WaitUntilAsync(() => AnswerText(shell) == "Caught up");
        Assert.Equal(3, desktop.Transcripts);
    }

    [Fact]
    public async Task DeltasForARowStillBeingFetchedAreReplayedWithoutAnotherFetch()
    {
        using var temp = new TempDirectory();
        var chatId = Guid.NewGuid();
        var gates = Enumerable.Range(0, 4)
            .Select(_ => new TaskCompletionSource<RemoteTranscript>(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, ActiveChatId = chatId }
        };
        desktop.TranscriptResponder = (_, _) => gates[Math.Min(desktop.Transcripts, gates.Length) - 1].Task;
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => desktop.Transcripts == 1);
        gates[0].SetResult(Transcript(chatId, null, answer: null));
        await WaitUntilAsync(() => !shell.Chat.IsLoading && shell.Chat.Turns.Count == 1);

        // A new answer starts streaming before any transcript knows its row.
        desktop.PushDelta(chatId, "answer", -1, "Hel");
        await WaitUntilAsync(() => desktop.Transcripts == 2);
        desktop.PushDelta(chatId, "answer", 3, "lo");
        desktop.PushDelta(chatId, "answer", 5, " wor");
        await WaitUntilAsync(() => shell.Client.Stats.Snapshot().Deltas[StreamDeltaDisposition.Held] == 2);

        // The desktop captured the read after "lo"; " wor" arrived after the capture.
        gates[1].SetResult(Transcript(chatId, null, "Hello", streaming: true));
        await WaitUntilAsync(() => AnswerText(shell) == "Hello wor");
        await Task.Delay(100);
        Assert.Equal(2, desktop.Transcripts);
    }

    [Fact]
    public async Task AReadThatLandsMidStreamNeverShortensTheAnswerOrStartsAnotherRead()
    {
        using var temp = new TempDirectory();
        var chatId = Guid.NewGuid();
        var gates = Enumerable.Range(0, 4)
            .Select(_ => new TaskCompletionSource<RemoteTranscript>(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, ActiveChatId = chatId }
        };
        desktop.TranscriptResponder = (_, _) => gates[Math.Min(desktop.Transcripts, gates.Length) - 1].Task;
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => desktop.Transcripts == 1);
        gates[0].SetResult(Transcript(chatId, null, "Hello wor", streaming: true));
        await WaitUntilAsync(() => AnswerText(shell) == "Hello wor");

        desktop.PushDelta(chatId, "answer", 9, "ld");
        await WaitUntilAsync(() => AnswerText(shell) == "Hello world");

        desktop.Push(RemoteProtocol.Events.TranscriptInvalidated, JsonSerializer.Serialize(
            new RemoteTranscriptInvalidated { ChatId = chatId, Revision = 2 },
            RemoteJsonContext.Default.RemoteTranscriptInvalidated));
        await WaitUntilAsync(() => desktop.Transcripts == 2);
        desktop.PushDelta(chatId, "answer", 11, "!");
        await WaitUntilAsync(() => AnswerText(shell) == "Hello world!");

        // That read was captured before "!": it must not take the text back.
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        shell.Chat.TranscriptApplied += () => applied.TrySetResult();
        gates[1].SetResult(Transcript(chatId, null, "Hello world", streaming: true, revision: 2));
        await applied.Task.WaitAsync(WaitTimeout);
        Assert.Equal("Hello world!", AnswerText(shell));

        desktop.PushDelta(chatId, "answer", 12, " Bye");
        await WaitUntilAsync(() => AnswerText(shell) == "Hello world! Bye");
        await Task.Delay(100);
        Assert.Equal(2, desktop.Transcripts);
    }

    [Fact]
    public async Task ConnectingDoesNotRepeatTheSubscriptionTheStreamAlreadyCarries()
    {
        using var temp = new TempDirectory();
        var desktop = new EfficiencyDesktop();
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());

        await shell.StartAsync();
        await WaitUntilAsync(() => shell.BootstrapSnapshotCount == 1);
        await Task.Delay(100);

        Assert.Empty(desktop.Subscriptions);
        Assert.Contains("streamMs=150", desktop.LastEventQuery, StringComparison.Ordinal);
        Assert.Contains("compactStatus=true", desktop.LastEventQuery, StringComparison.Ordinal);
        Assert.Contains("rowPatches=true", desktop.LastEventQuery, StringComparison.Ordinal);
        var stats = shell.Client.Stats.Snapshot();
        Assert.Equal(2, stats.RequestCount);
        Assert.Equal(1, stats.RequestsTo(RemoteProtocol.Routes.Hello));
        Assert.Equal(1, stats.RequestsTo(RemoteProtocol.Routes.Events));
    }

    [Fact]
    public async Task AScopeChangedWhileTheStreamRegistersStillReachesTheDesktop()
    {
        using var temp = new TempDirectory();
        var desktop = new EfficiencyDesktop
        {
            BootstrapGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());

        var start = shell.StartAsync();
        await WaitUntilAsync(() => desktop.Events == 1);

        // The user opens the chat list before the desktop has registered the new stream, so the
        // desktop acknowledges the update without applying it.
        shell.IsDrawerOpen = true;
        await WaitUntilAsync(() => desktop.DroppedSubscriptions.Count == 1);
        Assert.True(desktop.DroppedSubscriptions[0].IncludeChatList);

        desktop.BootstrapGate!.SetResult();
        await start.WaitAsync(WaitTimeout);
        await WaitUntilAsync(() => desktop.Subscriptions.Count == 1);
        Assert.True(desktop.Subscriptions[^1].IncludeChatList);
    }

    [Fact]
    public async Task AKeptStreamIsNotTimedOutWhileTheAppIsAway()
    {
        using var temp = new TempDirectory();
        var time = new ManualTimeProvider();
        var desktop = new EfficiencyDesktop();
        await using var shell = CreateShell(desktop, temp.Path, time);
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.IsConnected && shell.BootstrapSnapshotCount == 1);

        // The last frame is 40 s old when the app leaves; the desktop then writes nothing.
        time.Advance(TimeSpan.FromSeconds(40));
        await shell.NotifyApplicationDeactivatedAsync();
        await WaitUntilAsync(() => desktop.Subscriptions.Count == 1);
        time.Advance(TimeSpan.FromSeconds(55));
        await Task.Delay(100);
        Assert.Equal(1, desktop.Events);

        await shell.NotifyApplicationActivatedAsync();
        await WaitUntilAsync(() => desktop.Subscriptions.Count == 2);
        await WaitUntilAsync(() => shell.Client.ReceivedFrameCount >= 2);
        time.Advance(TimeSpan.FromSeconds(6));
        await Task.Delay(100);
        Assert.Equal(1, desktop.Events);
        Assert.Equal(1, desktop.Hellos);
        Assert.True(shell.IsConnected);
    }

    [Fact]
    public async Task AForegroundStreamThatGoesSilentIsReplaced()
    {
        using var temp = new TempDirectory();
        var time = new ManualTimeProvider();
        var desktop = new EfficiencyDesktop();
        await using var shell = CreateShell(desktop, temp.Path, time);
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.IsConnected && shell.BootstrapSnapshotCount == 1);

        // A foreground phone is pinged every minute, so 90 s of silence means a dead link.
        time.Advance(TimeSpan.FromSeconds(91));
        for (var step = 0; step < 100 && desktop.Events < 2; step++)
        {
            await Task.Delay(5);
            time.Advance(TimeSpan.FromSeconds(1));
        }

        await WaitUntilAsync(() => desktop.Events == 2 && shell.BootstrapSnapshotCount == 2);
    }

    [Fact]
    public async Task ALivePushDoesNotDownloadAFilteredListAgain()
    {
        using var temp = new TempDirectory();
        var desktop = new EfficiencyDesktop();
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.IsConnected && shell.BootstrapSnapshotCount == 1);

        shell.ChatList.ProjectFilterId = Guid.NewGuid();
        await WaitUntilAsync(() => desktop.ChatPages == 1 && !shell.ChatList.IsRefreshing);

        for (var push = 0; push < 3; push++)
        {
            desktop.Push(RemoteProtocol.Events.Chats, JsonSerializer.Serialize(
                ChatPage(Guid.NewGuid(), $"Busy chat {push}", running: true, isPatch: true),
                RemoteJsonContext.Default.RemoteChatPage));
        }

        await WaitUntilAsync(() => shell.Client.Stats.Snapshot().FrameCount >= 4);
        await Task.Delay(100);
        Assert.Equal(1, desktop.ChatPages);
    }

    [Fact]
    public async Task ADockedListIsReadAgainOnlyWhenItComesBackIntoView()
    {
        using var temp = new TempDirectory();
        var desktop = new EfficiencyDesktop();
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.IsConnected && shell.BootstrapSnapshotCount == 1);
        shell.UpdateLayout(984, 1092);
        Assert.True(shell.IsDrawerDocked);
        await Task.Delay(50);
        await WaitUntilAsync(() => !shell.ChatList.IsRefreshing);
        var pages = desktop.ChatPages;

        // The keyboard shortens the window while the list stays in view, and the PC keeps it current.
        shell.UpdateLayout(984, 640);
        Assert.True(shell.IsDrawerVisible);
        shell.UpdateLayout(984, 1092);
        await Task.Delay(50);
        Assert.Equal(pages, desktop.ChatPages);

        // Customize brings its own list, so the PC stops sending chat changes until Chats returns.
        shell.SelectPlace(MobilePlace.Customize);
        Assert.False(shell.IsDrawerVisible);
        await Task.Delay(50);
        Assert.Equal(pages, desktop.ChatPages);

        shell.SelectPlace(MobilePlace.Chats);
        await WaitUntilAsync(() => desktop.ChatPages == pages + 1);
        await WaitUntilAsync(() => desktop.Subscriptions is [.., { IncludeChatList: true }]);
        await Task.Delay(50);
        Assert.Equal(pages + 1, desktop.ChatPages);
    }

    [Fact]
    public async Task ReturningToTheListDoesNotReadTheChatItCovers()
    {
        using var temp = new TempDirectory();
        var chatId = Guid.NewGuid();
        var desktop = new EfficiencyDesktop
        {
            Snapshot = new RemoteSnapshot { HostName = "TEST-PC", IsConnected = true, ActiveChatId = chatId },
            TranscriptResponder = (id, _) => Task.FromResult(Transcript(id, "v1", "Hello"))
        };
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        shell.UpdateLayout(393, 852);
        await shell.StartAsync();
        await WaitUntilAsync(() => AnswerText(shell) == "Hello" && !shell.Chat.IsLoading);
        shell.IsDrawerOpen = false;
        shell.SelectPlace(MobilePlace.Settings);
        await Task.Delay(50);
        var transcripts = desktop.Transcripts;
        var subscriptions = desktop.Subscriptions.Count;

        // The scope update is still on its way when the list slides over the chat.
        var link = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        desktop.SubscriptionAnswer = () => link.Task;
        shell.SelectPlace(MobilePlace.Chats);
        Assert.True(shell.IsDrawerOverlay);
        link.SetResult();
        await WaitUntilAsync(() => desktop.Subscriptions.Count >= subscriptions + 2);
        await Task.Delay(50);
        Assert.Equal(transcripts, desktop.Transcripts);

        // The chat is read when the list uncovers it.
        shell.IsDrawerOpen = false;
        await WaitUntilAsync(() => desktop.Transcripts == transcripts + 1);
    }

    [Fact]
    public async Task QuickScopeChangesOnASlowLinkAreAllSent()
    {
        using var temp = new TempDirectory();
        var desktop = new EfficiencyDesktop();
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.IsConnected && shell.BootstrapSnapshotCount == 1);
        await Task.Delay(50);
        Assert.Empty(desktop.Subscriptions);

        var answers = new List<TaskCompletionSource>();
        desktop.SubscriptionAnswer = () =>
        {
            var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (answers)
                answers.Add(answer);
            return answer.Task;
        };

        // The user opens the chat list and closes it again before the first update is answered:
        // the second one restores the scope the stream started with.
        shell.IsDrawerOpen = true;
        await WaitUntilAsync(() => AnswerCount() == 1);
        shell.IsDrawerOpen = false;
        await WaitUntilAsync(() => AnswerCount() == 2);

        // The first answer arrives while the second update still travels; the desktop will end on
        // the second, so opening the list again must be sent too.
        lock (answers)
            answers[0].SetResult();
        await Task.Delay(200);
        shell.IsDrawerOpen = true;
        await WaitUntilAsync(() => AnswerCount() == 3);
        lock (answers)
        {
            foreach (var answer in answers)
                answer.TrySetResult();
        }

        Assert.Equal([true, false, true], desktop.Subscriptions.Select(subscription => subscription.IncludeChatList));

        int AnswerCount()
        {
            lock (answers)
                return answers.Count;
        }
    }

    [Fact]
    public async Task ReturningToSearchReloadsTheSearchResults()
    {
        using var temp = new TempDirectory();
        var desktop = new EfficiencyDesktop();
        await using var shell = CreateShell(desktop, temp.Path, new ManualTimeProvider());
        await shell.StartAsync();
        await WaitUntilAsync(() => shell.IsConnected && shell.BootstrapSnapshotCount == 1);
        shell.ShowPageCommand.Execute("Search");
        await WaitUntilAsync(() => desktop.ChatPages == 1 && !shell.SearchChatList.IsRefreshing);

        // A result the PC deleted while the app was away for a moment.
        shell.SearchChatList.Apply(ChatPage(Guid.NewGuid(), "Deleted on the PC", running: false, isPatch: false));
        Assert.Single(shell.SearchChatList.Groups.SelectMany(group => group.Chats));

        await shell.NotifyApplicationDeactivatedAsync();
        await shell.NotifyApplicationActivatedAsync();

        await WaitUntilAsync(() => !shell.SearchChatList.Groups.SelectMany(group => group.Chats).Any());
        Assert.Equal(1, desktop.Events);
    }

    [Fact]
    public async Task AnOlderChatListReadDoesNotUndoANewerPush()
    {
        var chatId = Guid.NewGuid();
        var sink = new GatedChatPageSink();
        using var list = new ChatListViewModel(sink);

        var read = list.RefreshFromServerAsync();
        await WaitUntilAsync(() => sink.Requests == 1);

        // The desktop served the read while the chat was still running; the push saying it
        // finished arrives before that older page does.
        list.ApplyLive(ChatPage(chatId, "Finished title", running: false, isPatch: true));
        sink.Page.SetResult(ChatPage(chatId, "Working title", running: true, isPatch: false));
        await read.WaitAsync(WaitTimeout);

        var row = Assert.Single(list.Groups.SelectMany(group => group.Chats));
        Assert.False(row.IsRunning);
        Assert.Equal("Finished title", row.Title);
    }

    [Fact]
    public async Task AnOlderChatListReadDoesNotUndoAStreamReplacement()
    {
        var sink = new GatedChatPageSink();
        using var list = new ChatListViewModel(sink);
        var read = list.RefreshFromServerAsync();
        await WaitUntilAsync(() => sink.Requests == 1);

        var newest = Guid.NewGuid();
        list.ApplyLive(ChatPage(newest, "Reopened drawer", running: false, isPatch: false), replace: true);
        sink.Page.SetResult(ChatPage(Guid.NewGuid(), "Stale page", running: true, isPatch: false));
        await read.WaitAsync(WaitTimeout);

        Assert.Equal(newest, Assert.Single(list.Groups.SelectMany(group => group.Chats)).Id);
    }

    [Fact]
    public void ConnectionActivityReadsNaturallyInSettings()
    {
        var stats = new RemoteTransportStats(new ManualTimeProvider());
        stats.RecordRequest(RemoteProtocol.Routes.Events);
        stats.RecordFrame(RemoteProtocol.Events.Snapshot, 2048);
        stats.RecordStreamConnected();

        Assert.Equal("1 request, 2 KB received, 1 live update, 0 reconnects", stats.Snapshot().Summary);

        stats.RecordRequest(RemoteProtocol.Routes.Transcript);
        stats.RecordTranscript(unchanged: true);
        stats.RecordStreamConnected();
        stats.RecordStreamConnected();

        Assert.Equal(
            "2 requests, 2 KB received, 1 live update, 2 reconnects, 1 of 1 chat reload already up to date",
            stats.Snapshot().Summary);
    }

    [Fact]
    public void AnOmittedPlanKeepsThePlanThePhoneHolds()
    {
        var chat = new MobileChatViewModel(new NullSink());
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "Plan");
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, PlanContent = "1. Keep me" });
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsPlanOmitted = true, StatusText = "Working" });

        Assert.Equal("1. Keep me", chat.PlanContent);
        Assert.Equal("Working", chat.StatusText);

        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, PlanContent = null });
        Assert.Null(chat.PlanContent);
    }

    [Theory]
    [InlineData("Hello", 5, " world", "Applied", "Hello world")]
    [InlineData("Hello wor", 5, " world", "Applied", "Hello world")]
    [InlineData("Hello world", 5, " world", "Ignored", "Hello world")]
    [InlineData("Hello", 7, "rld", "Gap", "Hello")]
    [InlineData("Hello", 2, "xyz!", "Gap", "Hello")]
    [InlineData("Hello world", -1, "Hello", "Ignored", "Hello world")]
    [InlineData("Hello", -1, "Hello world", "Applied", "Hello world")]
    [InlineData("Hello world", -1, "Rewritten", "Applied", "Rewritten")]
    public void StreamChunksMergeByPositionWithoutLosingOrRepeatingText(
        string current, int offset, string text, string expected, string result)
    {
        var outcome = MobileChatViewModel.MergeStreamChunk(
            current,
            new RemoteStreamDelta { Offset = offset, Text = text },
            RemoteProtocol.MobileAssistantTextLimit,
            out var merged);

        Assert.Equal(expected, outcome.ToString());
        Assert.Equal(result, merged);
    }

    private static RemoteChatPage ChatPage(Guid chatId, string title, bool running, bool isPatch) => new()
    {
        TotalCount = 1,
        IsPatch = isPatch,
        Groups =
        [
            new RemoteChatGroup
            {
                Label = "Today",
                Chats =
                [
                    new RemoteChat
                    {
                        Id = chatId,
                        Title = title,
                        IsRunning = running,
                        IsSessionActive = running,
                        UpdatedAt = new DateTimeOffset(2026, 10, 14, 8, 0, 0, TimeSpan.Zero)
                    }
                ]
            }
        ]
    };

    private sealed class GatedChatPageSink : IRemoteCommandSink, IRemoteChatPageSink
    {
        private int _requests;

        public TaskCompletionSource<RemoteChatPage?> Page { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Requests => Volatile.Read(ref _requests);

        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command) =>
            Task.FromResult(new RemoteCommandResult { Ok = true });

        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) =>
            Task.FromResult(new RemoteUploadResponse { Ok = true });

        public Task<RemoteChatPage?> GetChatPageAsync(
            int offset,
            int limit,
            string? query,
            Guid? projectId,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            return Page.Task.WaitAsync(cancellationToken);
        }
    }

    private static string? AnswerText(MobileShellViewModel shell) =>
        shell.Chat.Turns.SelectMany(turn => turn.Items).OfType<AssistantItemViewModel>().FirstOrDefault()?.SourceText;

    private static void OpenChat(MobileShellViewModel shell, Guid chatId) =>
        shell.ChatList.OpenChatCommand.Execute(new ChatListItemViewModel(
            new RemoteChat { Id = chatId, Title = "Chat", MessageCount = 2 }));

    private static RemoteTranscript Transcript(
        Guid chatId,
        string? version,
        string? answer,
        bool streaming = false,
        long revision = 1)
    {
        var items = new List<RemoteTranscriptItem>
        {
            new() { Id = "user", Kind = RemoteProtocol.ItemKinds.User, Text = "Hi" }
        };
        if (answer is not null)
        {
            items.Add(new RemoteTranscriptItem
            {
                Id = "answer",
                Kind = RemoteProtocol.ItemKinds.Assistant,
                Text = answer,
                IsStreaming = streaming
            });
        }

        return new RemoteTranscript
        {
            ChatId = chatId,
            Title = "Chat",
            Revision = revision,
            TranscriptVersion = version,
            WindowEndMessageIndex = items.Count,
            TotalRawMessageCount = items.Count,
            IsLatestWindow = true,
            Turns = [new RemoteTranscriptTurn { Id = "turn", Items = items }],
            Status = new RemoteChatStatus
            {
                ChatId = chatId,
                IsBusy = streaming,
                IsStreaming = streaming,
                HasUnreadMessages = false
            }
        };
    }

    private static MobileShellViewModel CreateShell(
        EfficiencyDesktop desktop,
        string directory,
        ManualTimeProvider time,
        IRemoteNetworkMonitor? network = null,
        TimeSpan? giveUpAfter = null,
        TimeSpan? requestDeadline = null,
        Func<Task<TunnelRestoration>>? restoreTunnel = null,
        bool keepsChats = false,
        PhoneCopy? copy = null)
    {
        var store = new MobileSettingsStore(directory);
        var origin = restoreTunnel is null ? "http://lumi.test:47653" : "https://fixture-47653.inc1.devtunnels.ms";
        store.Save(new MobileConnectionSettings
        {
            DeviceId = "device",
            DeviceName = "Phone",
            BaseUrl = origin,
            Token = "token",
            HostName = "TEST-PC",
            KeepsChats = keepsChats,
            KeepChatsPromptAnswered = keepsChats
        });
        var client = new LumiRemoteClient(
            "device",
            "Phone",
            restoreTunnel is null ? desktop : new BrowserSameOriginHandler(new Uri(origin), desktop, restoreTunnel),
            requestDeadline: requestDeadline ?? WaitTimeout,
            uploadDeadline: WaitTimeout,
            routeVerifier: new TrustedRouteVerifier(),
            time: time);
        var connection = new RemoteConnectionOptions
        {
            Time = time,
            Network = network ?? StaticNetworkMonitor.Available,
            Random = static () => 0.5,
            GiveUpAfter = giveUpAfter ?? RemoteConnectionOptions.Default.GiveUpAfter
        };
        return new MobileShellViewModel(client, discovery: null, store, action => action(), connection, copy);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + WaitTimeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The expected connection state was not reached.");
            await Task.Delay(5);
        }
    }

    /// <summary>A chat the desktop has not marked read: the full window, or unchanged when the phone knows it.</summary>
    private static RemoteTranscript UnreadTranscript(Guid chatId, string? known, string version, string answer)
    {
        if (known == version)
        {
            return new RemoteTranscript
            {
                ChatId = chatId, Title = "Chat", IsUnchanged = true, TranscriptVersion = version, Revision = 1,
                Status = new RemoteChatStatus { ChatId = chatId, HasUnreadMessages = true }
            };
        }

        var transcript = Transcript(chatId, version, answer);
        transcript.Status!.HasUnreadMessages = true;
        return transcript;
    }

    /// <summary>The commands that marked the chat read on the desktop.</summary>
    private static RemoteCommand[] MarksOf(EfficiencyDesktop desktop, Guid chatId) =>
    [
        .. desktop.Commands.Where(command =>
            command.Action == RemoteProtocol.Actions.OpenChat
            && command.Get("chatId") == chatId.ToString()
            && command.Get("readThroughMessageCount") is not null)
    ];

    /// <summary>Answers each chat's transcript reads as the desktop would, holding the ones a test times itself.</summary>
    private sealed class ListedReads
    {
        private readonly ConcurrentDictionary<(Guid Chat, string? Known), TaskCompletionSource<RemoteTranscript>> _holds = new();
        private readonly ConcurrentQueue<(Guid Chat, string? Known)> _reads = new();

        /// <summary>Each chat's current version and answer.</summary>
        public ConcurrentDictionary<Guid, (string Version, string Answer)> Chats { get; } = new();

        /// <summary>Holds the next read of the chat that names <paramref name="known"/> until the test answers it.</summary>
        public TaskCompletionSource<RemoteTranscript> Hold(Guid chatId, string? known) =>
            _holds.GetOrAdd((chatId, known), _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

        public Task<RemoteTranscript> Answer(Guid chatId, string? known)
        {
            _reads.Enqueue((chatId, known));
            if (_holds.TryRemove((chatId, known), out var hold))
                return hold.Task;

            var (version, answer) = Chats[chatId];
            return Task.FromResult(UnreadTranscript(chatId, known, version, answer));
        }

        /// <summary>The version each read of the chat named, in order.</summary>
        public string?[] Of(Guid chatId) =>
            [.. _reads.Where(read => read.Chat == chatId).Select(read => read.Known)];

        /// <summary>The chat's current version, as the desktop reports it with a subscription.</summary>
        public string? VersionOf(Guid chatId) => Chats.TryGetValue(chatId, out var chat) ? chat.Version : null;
    }

    /// <summary>A desktop fake that speaks the remote wire and counts everything the phone asks for.</summary>
    private sealed class EfficiencyDesktop : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly List<RemoteEventSubscription> _subscriptions = [];
        private readonly List<RemoteEventSubscription> _droppedSubscriptions = [];
        private readonly List<string?> _transcriptKnown = [];
        private PushStream? _stream;
        private bool _registered;
        private int _hellos;
        private int _events;
        private int _snapshots;
        private int _transcripts;
        private int _chatPages;

        public List<string> Capabilities { get; } =
        [
            RemoteProtocol.Capabilities.ScopedEventsV1,
            RemoteProtocol.Capabilities.CompactTranscriptV1,
            RemoteProtocol.Capabilities.ConditionalTranscriptV1,
            RemoteProtocol.Capabilities.ResumePingV1
        ];

        public RemoteSnapshot Snapshot { get; init; } = new() { HostName = "TEST-PC", IsConnected = true };
        public Func<Guid, string?, Task<RemoteTranscript>>? TranscriptResponder { get; set; }
        public Func<RemoteCommand, Task<RemoteCommandResult>>? CommandResponder { get; init; }
        public ConcurrentQueue<bool> SummaryRequests { get; } = new();
        public bool PingOnForegroundReturn { get; init; } = true;
        public bool RejectForegroundSubscription { get; set; }
        public volatile bool GatewayClosed;
        public ConcurrentQueue<string> Challenges { get; } = new();
        public volatile bool FailEvents;

        /// <summary>The PC is asleep or the phone has no network: nothing arrives, and the stream ends.</summary>
        public bool Unreachable
        {
            get => _unreachable;
            set
            {
                _unreachable = value;
                if (value)
                    CloseEventStream();
            }
        }
        private volatile bool _unreachable;

        /// <summary>Answers for a page of earlier messages, by the message it ends before.</summary>
        public Func<Guid, int, RemoteTranscript>? PageResponder { get; init; }

        /// <summary>What a chat's reads answer with 404: Lumi itself, or a tunnel that can't reach it.</summary>
        public ConcurrentDictionary<Guid, bool> NotFoundByLumi { get; } = new();

        /// <summary>When set, those answers wait for it.</summary>
        public TaskCompletionSource? NotFoundGate { get; set; }

        /// <summary>When set, reads of the chat list wait for it.</summary>
        public TaskCompletionSource? ChatPageGate { get; set; }
        public ConcurrentQueue<(Guid ChatId, int? Before)> Reads { get; } = new();
        public string? LastTranscriptLimit { get; private set; }
        public TaskCompletionSource? HelloHeaders { get; init; }
        public TaskCompletionSource? EventHeaders { get; set; }

        /// <summary>
        /// While set, a new stream is not yet registered: its bootstrap waits for this gate, and
        /// subscription updates are acknowledged but dropped, as the real desktop does.
        /// </summary>
        public TaskCompletionSource? BootstrapGate { get; set; }

        /// <summary>
        /// When set, each subscription update is recorded at once but answered only when the task
        /// this returns completes, as on a slow link.
        /// </summary>
        public Func<Task>? SubscriptionAnswer { get; set; }
        public Func<RemoteEventSubscription, Task>? BeforeApplySubscription { get; init; }

        /// <summary>
        /// When set, a subscription asking for its chat's latest version gets this chat's version, taken as the
        /// subscription is applied, as a current desktop does. Unset, it answers <c>{}</c> as older desktops do.
        /// </summary>
        public Func<Guid, string?>? SubscribedVersion { get; set; }

        public IReadOnlyList<RemoteEventSubscription> DroppedSubscriptions
        {
            get
            {
                lock (_gate)
                    return [.. _droppedSubscriptions];
            }
        }

        public ConcurrentQueue<RemoteCommand> Commands { get; } = new();
        public int Hellos => Volatile.Read(ref _hellos);
        public int Events => Volatile.Read(ref _events);
        public int Snapshots => Volatile.Read(ref _snapshots);
        public int Transcripts => Volatile.Read(ref _transcripts);
        public int ChatPages => Volatile.Read(ref _chatPages);
        public string LastEventQuery { get; private set; } = "";
        public List<string>? LastUnchangedSections { get; private set; }

        public IReadOnlyList<RemoteEventSubscription> Subscriptions
        {
            get
            {
                lock (_gate)
                    return [.. _subscriptions];
            }
        }

        public IReadOnlyList<string?> TranscriptKnown
        {
            get
            {
                lock (_gate)
                    return [.. _transcriptKnown];
            }
        }

        public void Push(string eventName, string json)
        {
            PushStream? stream;
            lock (_gate)
                stream = _stream;
            stream?.Push(new RemoteEventFrame(eventName, json).ToWire());
        }

        public void CloseEventStream()
        {
            lock (_gate)
                _stream?.Complete();
        }

        public void PushDelta(Guid chatId, string itemId, int offset, string text) =>
            Push(RemoteProtocol.Events.StreamDelta, JsonSerializer.Serialize(
                new RemoteStreamDelta { ChatId = chatId, ItemId = itemId, Offset = offset, Text = text },
                RemoteJsonContext.Default.RemoteStreamDelta));

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (Unreachable)
                throw new HttpRequestException("The PC can't be reached.");
            if (GatewayClosed)
            {
                Challenges.Enqueue(uri.AbsolutePath);
                return new HttpResponseMessage(HttpStatusCode.Redirect);
            }
            switch (uri.AbsolutePath)
            {
                case RemoteProtocol.Routes.Hello:
                    Interlocked.Increment(ref _hellos);
                    if (HelloHeaders is { } helloHeaders)
                        await helloHeaders.Task.WaitAsync(cancellationToken);
                    return Json(
                        new RemoteHello { Capabilities = [.. Capabilities], HostName = "TEST-PC", IsPaired = true },
                        RemoteJsonContext.Default.RemoteHello);

                case RemoteProtocol.Routes.Events:
                {
                    Interlocked.Increment(ref _events);
                    if (EventHeaders is { } eventHeaders)
                        await eventHeaders.Task.WaitAsync(cancellationToken);
                    LastEventQuery = Uri.UnescapeDataString(uri.Query);
                    if (FailEvents)
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

                    var stream = new PushStream();
                    lock (_gate)
                    {
                        _stream?.Complete();
                        _stream = stream;
                        _registered = false;
                    }

                    var bootstrap = new RemoteEventFrame(
                        RemoteProtocol.Events.Snapshot,
                        JsonSerializer.Serialize(
                            BuildSnapshot(QueryValue(uri, "known")),
                            RemoteJsonContext.Default.RemoteSnapshot)).ToWire();
                    void Register()
                    {
                        lock (_gate)
                        {
                            if (!ReferenceEquals(_stream, stream))
                                return;
                            _registered = true;
                        }

                        stream.Push(bootstrap);
                    }

                    if (BootstrapGate is { } bootstrapGate)
                        _ = bootstrapGate.Task.ContinueWith(_ => Register(), TaskScheduler.Default);
                    else
                        Register();
                    var content = new StreamContent(stream);
                    content.Headers.ContentType = new("text/event-stream");
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
                }

                case RemoteProtocol.Routes.Snapshot:
                    Interlocked.Increment(ref _snapshots);
                    return Json(BuildSnapshot(QueryValue(uri, "known")), RemoteJsonContext.Default.RemoteSnapshot);

                case RemoteProtocol.Routes.Subscription:
                {
                    var subscription = JsonSerializer.Deserialize(
                        await request.Content!.ReadAsStringAsync(cancellationToken),
                        RemoteJsonContext.Default.RemoteEventSubscription)!;
                    if (BeforeApplySubscription is { } beforeApply)
                        await beforeApply(subscription).WaitAsync(cancellationToken);
                    RemoteEventSubscription? previous;
                    lock (_gate)
                    {
                        if (!_registered)
                        {
                            _droppedSubscriptions.Add(subscription);
                            return Json("{}");
                        }

                        previous = _subscriptions.LastOrDefault();
                        _subscriptions.Add(subscription);
                    }

                    var version = subscription is
                    {
                        ReportTranscriptVersion: true,
                        IsForeground: true,
                        TranscriptInterest: RemoteTranscriptInterest.Latest,
                        ChatId: { } subscribedChatId
                    }
                        ? SubscribedVersion?.Invoke(subscribedChatId)
                        : null;
                    if (SubscriptionAnswer is { } answer)
                        await answer().WaitAsync(cancellationToken);
                    if (subscription.IsForeground && RejectForegroundSubscription)
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    if (PingOnForegroundReturn && previous is { IsForeground: false } && subscription.IsForeground)
                        Push(RemoteProtocol.Events.Ping, "{}");
                    return version is null
                        ? Json("{}")
                        : Json(new RemoteSubscriptionResult { TranscriptVersion = version },
                            RemoteJsonContext.Default.RemoteSubscriptionResult);
                }

                case RemoteProtocol.Routes.Transcript:
                {
                    Interlocked.Increment(ref _transcripts);
                    var chatId = Guid.Parse(QueryValue(uri, "chatId")!);
                    var known = QueryValue(uri, "known");
                    lock (_gate)
                        _transcriptKnown.Add(known);
                    int? before = int.TryParse(QueryValue(uri, "beforeMessageIndex"), out var cursor) ? cursor : null;
                    Reads.Enqueue((chatId, before));
                    LastTranscriptLimit = QueryValue(uri, "limit");
                    if (NotFoundByLumi.TryGetValue(chatId, out var byLumi))
                    {
                        if (NotFoundGate is { } notFoundGate)
                            await notFoundGate.Task.WaitAsync(cancellationToken);
                        var missing = new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
                        if (byLumi)
                            missing.Headers.Add(RemoteProtocol.ServerResponseHeader, RemoteProtocol.ServerResponseValue);
                        return missing;
                    }
                    if (before is { } end && PageResponder is { } pages)
                        return Json(pages(chatId, end), RemoteJsonContext.Default.RemoteTranscript);
                    var transcript = TranscriptResponder is { } responder
                        ? await responder(chatId, known).WaitAsync(cancellationToken)
                        : new RemoteTranscript { ChatId = chatId, Status = new RemoteChatStatus { ChatId = chatId } };
                    return Json(transcript, RemoteJsonContext.Default.RemoteTranscript);
                }

                case RemoteProtocol.Routes.Activity:
                {
                    var summary = QueryValue(uri, "summary") == "true";
                    SummaryRequests.Enqueue(summary);
                    return Json(new RemoteActivityDetails
                    {
                        TechnicalDetailsDeferred = summary,
                        Tools =
                        [
                            new() { Id = "one", Name = "view", Output = summary ? null : "First result" },
                            new() { Id = "two", Name = "edit", Output = summary ? null : "Second result" }
                        ]
                    }, RemoteJsonContext.Default.RemoteActivityDetails);
                }
                case RemoteProtocol.Routes.Chats:
                    Interlocked.Increment(ref _chatPages);
                    if (ChatPageGate is { } chatPageGate)
                        await chatPageGate.Task.WaitAsync(cancellationToken);
                    return Json(new RemoteChatPage
                    {
                        Query = QueryValue(uri, "q") is { Length: > 0 } query ? query : null,
                        ProjectId = Guid.TryParse(QueryValue(uri, "projectId"), out var projectId) ? projectId : null
                    }, RemoteJsonContext.Default.RemoteChatPage);

                case RemoteProtocol.Routes.Command:
                {
                    var command = JsonSerializer.Deserialize(
                        await request.Content!.ReadAsStringAsync(cancellationToken),
                        RemoteJsonContext.Default.RemoteCommand)!;
                    Commands.Enqueue(command);
                    var result = CommandResponder is { } responder
                        ? await responder(command).WaitAsync(cancellationToken)
                        : new RemoteCommandResult { Ok = true, RequestId = command.RequestId };
                    result.RequestId ??= command.RequestId;
                    return Json(result, RemoteJsonContext.Default.RemoteCommandResult);
                }

                default:
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        private RemoteSnapshot BuildSnapshot(string? knownQuery)
        {
            var known = RemoteProtocol.SnapshotSections.ParseKnown(knownQuery);
            var snapshot = new RemoteSnapshot
            {
                HostName = Snapshot.HostName,
                IsConnected = Snapshot.IsConnected,
                ActiveChatId = Snapshot.ActiveChatId,
                ActiveChat = Snapshot.ActiveChat,
                Capabilities = [.. Capabilities],
                Chats = Snapshot.Chats,
                Library = Snapshot.Library,
                Settings = Snapshot.Settings,
                ChatsVersion = "c1",
                LibraryVersion = "l1",
                SettingsVersion = "s1"
            };
            var unchanged = new List<string>();
            if (known.GetValueOrDefault(RemoteProtocol.SnapshotSections.Chats) == "c1")
            {
                snapshot.Chats = new RemoteChatPage();
                unchanged.Add(RemoteProtocol.SnapshotSections.Chats);
            }

            if (known.GetValueOrDefault(RemoteProtocol.SnapshotSections.Library) == "l1")
            {
                snapshot.Library = new RemoteLibrary();
                unchanged.Add(RemoteProtocol.SnapshotSections.Library);
            }

            if (known.GetValueOrDefault(RemoteProtocol.SnapshotSections.Settings) == "s1")
            {
                snapshot.Settings = new RemoteSettings();
                unchanged.Add(RemoteProtocol.SnapshotSections.Settings);
            }

            snapshot.UnchangedSections = unchanged.Count > 0 ? unchanged : null;
            LastUnchangedSections = snapshot.UnchangedSections;
            return snapshot;
        }

        private static string? QueryValue(Uri uri, string name)
        {
            foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = pair.IndexOf('=');
                if (separator > 0 && pair[..separator] == name)
                    return Uri.UnescapeDataString(pair[(separator + 1)..]);
            }

            return null;
        }

        private static HttpResponseMessage Json<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo) =>
            new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(value, typeInfo), Encoding.UTF8, "application/json")
            };

        private static HttpResponseMessage Json(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private sealed class PushStream : Stream
    {
        private readonly Channel<byte[]> _chunks = Channel.CreateUnbounded<byte[]>();
        private byte[]? _current;
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public void Push(string wire) => _chunks.Writer.TryWrite(Encoding.UTF8.GetBytes(wire));

        public void Complete() => _chunks.Writer.TryComplete();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (_current is null || _offset >= _current.Length)
            {
                if (!await _chunks.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                    return 0;
                if (!_chunks.Reader.TryRead(out _current))
                    continue;
                _offset = 0;
            }

            var count = Math.Min(buffer.Length, _current.Length - _offset);
            _current.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Complete();
            base.Dispose(disposing);
        }
    }

    private sealed class TrustedRouteVerifier : IRemoteRouteVerifier
    {
        public bool IsTrustedTailscaleRoute(IPAddress targetAddress) => true;
    }

    private sealed class NullSink : IRemoteCommandSink
    {
        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command) =>
            Task.FromResult(new RemoteCommandResult { Ok = true });

        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) =>
            Task.FromResult(new RemoteUploadResponse { Ok = true });
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "lumi-mobile-efficiency-tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch { }
        }
    }
}
