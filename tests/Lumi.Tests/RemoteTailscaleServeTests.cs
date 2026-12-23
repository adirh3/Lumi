using System.Diagnostics;
using Lumi.Localization;
using Lumi.Services.Remote;
using Xunit;

namespace Lumi.Tests;

public sealed class RemoteTailscaleServeTests
{
    [Fact]
    public void HubDiscoversOnlyOnlineTailscaleComputerPeers()
    {
        const string status = """
            {"BackendState":"Running","Self":{"Online":true,"TailscaleIPs":["100.90.1.1"]},"Peer":{
             "a":{"Online":true,"OS":"windows","TailscaleIPs":["192.168.1.1","100.90.1.2"]},
             "b":{"Online":false,"TailscaleIPs":["100.90.1.3"]},
             "c":{"Online":true,"OS":"android","TailscaleIPs":["100.90.1.4"]},
             "d":{"Online":true,"TailscaleIPs":["192.168.2.5"]}}}
            """;
        var peers = HubDiscovery.TailscalePeers(status);
        Assert.NotNull(peers);
        Assert.Equal($"http://100.90.1.2:{Lumi.Remote.Protocol.RemoteProtocol.DefaultPort}", Assert.Single(peers));
        // Devices previews can share this machine, so they look here too.
        Assert.Equal(["http://100.90.1.1:54751", "http://100.90.1.1:54752", "http://100.90.1.2:54751", "http://100.90.1.2:54752"],
            HubDiscovery.TailscalePeers(status, 54751, 54752)!.Order());
        Assert.Null(HubDiscovery.TailscalePeers("""{"BackendState":"Stopped","Peer":{}}"""));
        Assert.Empty(HubDiscovery.TailscalePeers("""{"BackendState":"Running","Peer":{}}""")!);
    }

    private const string Node = """
        {"Version":"1.104.0","BackendState":"Running","Self":{"DNSName":"desktop.example.ts.net."},
         "CertDomains":["desktop.example.ts.net"]}
        """;
    private const string Port443 = """
        {"TCP":{"443":{"HTTPS":true}},"Web":{"desktop.example.ts.net:443":{
          "Handlers":{"/":{"Proxy":"http://127.0.0.1:47653"}}}}}
        """;

    [Fact]
    public async Task DiscoveryReusesPrivateUserRouteWithoutManagingIt()
    {
        var calls = new List<string>();
        var serve = new RemoteTailscaleServe((args, _) =>
        {
            calls.Add(string.Join(' ', args));
            return Task.FromResult(args[0] == "status" ? Node : Port443);
        });

        await serve.CheckAsync(47653);
        Assert.Equal("https://desktop.example.ts.net", serve.State.Origin);
        Assert.False(serve.State.IsManagedByLumi);
        serve.Stop();
        Assert.Equal(["status --json --peers=false", "serve status --json"], calls);
    }

    [Fact]
    public async Task NoCertificatePermissionDoesNotStartServeEvenWhenUpgradeWasRequested()
    {
        var serve = new RemoteTailscaleServe((args, _) =>
        {
            Assert.Equal("status", args[0]);
            return Task.FromResult("""
                {"Version":"1.104.0","BackendState":"Running","Self":{"DNSName":"desktop.example.ts.net."},"CertDomains":[]}
                """);
        }, (_, _, _) => throw new Xunit.Sdk.XunitException("The CLI must not manage the tailnet prerequisite."));

        await serve.CheckAsync(47653, enable: true);
        Assert.True(serve.State.NeedsAdminEnable);
        Assert.Null(serve.State.Origin);
    }

    [Theory]
    [InlineData("""
        {"AllowFunnel":{"desktop.example.ts.net:443":true},"TCP":{"443":{"HTTPS":true}},"Web":{
          "desktop.example.ts.net:443":{"Handlers":{"/":{"Proxy":"http://127.0.0.1:47653"}}}}}
        """)]
    [InlineData("""
        {"TCP":{"443":{"HTTPS":true}},"Web":{"desktop.example.ts.net:443":{
          "Handlers":{"/":{"Proxy":"http://127.0.0.1:47653"},"/lumi":{"Text":"Other"}}}}}
        """)]
    public async Task DiscoveryDoesNotOfferPublicOrPartiallyOverriddenRoutes(string config)
    {
        var serve = new RemoteTailscaleServe((args, _) => Task.FromResult(args[0] == "status" ? Node : config));
        await serve.CheckAsync(47653);
        Assert.Null(serve.State.Origin);
    }

    [Fact]
    public async Task UpgradeDoesNotTakeOverAnOccupiedPort()
    {
        var serve = new RemoteTailscaleServe((args, _) => Task.FromResult(args[0] == "status" ? Node : """
            {"Foreground":{"other":{"TCP":{"8443":{"HTTPS":true}}}}}
            """), (_, _, _) => throw new Xunit.Sdk.XunitException("An occupied port must not be changed."),
            isPortInUse: _ => false);

        await serve.CheckAsync(47653, enable: true);
        Assert.Null(serve.State.Origin);
        Assert.Contains("8443", serve.State.Error);

        var tcpConflict = new RemoteTailscaleServe(
            (args, _) => Task.FromResult(args[0] == "status" ? Node : "{}"),
            (_, _, _) => throw new Xunit.Sdk.XunitException("A locally occupied TCP port must not be changed."),
            isPortInUse: port => port == 8443);

        await tcpConflict.CheckAsync(47653, enable: true);
        Assert.Null(tcpConflict.State.Origin);
        Assert.Contains("8443", tcpConflict.State.Error);
    }

    [Fact]
    public async Task ExplicitEnableSupersedesInFlightPassiveCheck()
    {
        var passiveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hostReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var statusCalls = 0;

        await using var serve = new RemoteTailscaleServe(
            async (args, ct) =>
            {
                if (args[0] == "status")
                {
                    if (Interlocked.Increment(ref statusCalls) == 1)
                    {
                        passiveStarted.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    }
                    return Node;
                }
                return "{}";
            },
            async (_, ready, ct) =>
            {
                ready();
                hostReady.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            },
            isPortInUse: _ => false);

        var passiveTask = serve.CheckAsync(47653, enable: false);
        await passiveStarted.Task;

        var enableTask = serve.CheckAsync(47653, enable: true);
        await hostReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("https://desktop.example.ts.net:8443", serve.State.Origin);
        Assert.True(serve.State.IsManagedByLumi);

        serve.Stop();
        await Task.WhenAll(passiveTask, enableTask);
    }

    [Fact]
    public async Task RapidStopAndReEnableWaitsForPriorTeardownAndDyingForegroundRoute()
    {
        var firstReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hostStarts = 0;
        var serveStatusAfterStop = 0;

        await using var serve = new RemoteTailscaleServe(
            (args, _) =>
            {
                if (args[0] == "status")
                    return Task.FromResult(Node);
                // First status read after Stop still shows the dying foreground route; second read is clean.
                if (hostStarts == 1 && Interlocked.Increment(ref serveStatusAfterStop) == 1)
                {
                    return Task.FromResult("""
                        {"Foreground":{"dying":{"TCP":{"8443":{"HTTPS":true}},"Web":{"desktop.example.ts.net:8443":{
                          "Handlers":{"/":{"Proxy":"http://127.0.0.1:47653"}}}}}}}
                        """);
                }
                return Task.FromResult("{}");
            },
            async (_, ready, ct) =>
            {
                var start = Interlocked.Increment(ref hostStarts);
                if (start == 1)
                {
                    ready();
                    firstReady.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    }
                    finally
                    {
                        await Task.Delay(50);
                        firstExited.TrySetResult();
                    }
                }
                else
                {
                    Assert.True(firstExited.Task.IsCompleted);
                    ready();
                    secondReady.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
            },
            isPortInUse: _ => false);

        var first = serve.CheckAsync(47653, enable: true);
        await firstReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
        serve.Stop();

        var second = serve.CheckAsync(47653, enable: true);
        await secondReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(serve.State.IsManagedByLumi);
        Assert.Equal("https://desktop.example.ts.net:8443", serve.State.Origin);

        await serve.DisposeAsync();
        await Task.WhenAll(first, second);
    }

    [Theory]
    [InlineData("1.104.0", true)]
    [InlineData("1.104.5-t788384763-gd9218e278", true)]
    [InlineData("2.0.0", true)]
    [InlineData("1.103.9", false)]
    [InlineData("1.98.0-t1234", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void LinuxServeVersionCheckRequiresAtLeast1_104(string? version, bool expected)
    {
        Assert.Equal(expected, RemoteTailscaleServe.IsLinuxServeVersionSafe(version));
    }

    [Fact]
    public async Task OlderLinuxTailscaleNeitherAdoptsNorStartsServe()
    {
        const string oldNode = """
            {"Version":"1.102.0-t123","BackendState":"Running","Self":{"DNSName":"desktop.example.ts.net."},
             "CertDomains":["desktop.example.ts.net"]}
            """;
        var serve = new RemoteTailscaleServe(
            (args, _) => Task.FromResult(args[0] == "status" ? oldNode : Port443),
            (_, _, _) => throw new Xunit.Sdk.XunitException("Older Linux Tailscale must not start Serve."),
            isLinux: () => true);

        await serve.CheckAsync(47653, enable: true);
        Assert.Null(serve.State.Origin);
        Assert.NotNull(serve.State.Error);
        Assert.Contains("1.104", serve.State.Error);

        // On Linux 1.104+, adopting a private route succeeds.
        const string safeNode = """
            {"Version":"1.104.0-t123","BackendState":"Running","Self":{"DNSName":"desktop.example.ts.net."},
             "CertDomains":["desktop.example.ts.net"]}
            """;
        var safeServe = new RemoteTailscaleServe(
            (args, _) => Task.FromResult(args[0] == "status" ? safeNode : Port443),
            isLinux: () => true);
        await safeServe.CheckAsync(47653);
        Assert.Equal("https://desktop.example.ts.net", safeServe.State.Origin);
    }

    [Fact]
    public void BindChildToParentLifetime_AttachesChildProcessToKillOnCloseJobOnWindows()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var child = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c ping -n 6 127.0.0.1 >nul",
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        try
        {
            Assert.True(RemoteTailscaleServe.BindChildToParentLifetime(child));
        }
        finally
        {
            RemoteDevTunnelCli.StopProcess(child);
        }
    }

    [Fact]
    public void TailscaleHttpsStringsExistInEnglishAndHebrew()
    {
        string[] keys =
        [
            "Remote_TailscaleHttpsOptional",
            "Remote_TailscaleHttpsPrompt",
            "Remote_TailscaleHttpsEnableButton",
            "Remote_TailscaleHttpsDisableButton",
            "Remote_TailscaleHttpsOpenAdmin",
            "Remote_TailscaleHttpsAdminRequired",
            "Remote_TailscaleHttpsErrorSummary",
            "Remote_TailscaleHttpsTimeout",
            "Remote_TailscaleHttpsStartFailed",
            "Remote_TailscaleHttpsCliFailed",
            "Remote_TailscaleHttpsVerifyFailed",
            "Remote_TailscaleHttpsStopped",
            "Remote_TailscaleHttpsPortInUse",
            "Remote_TailscaleHttpsUpdateRequired"
        ];
        try
        {
            Loc.Load("en");
            var en = keys.ToDictionary(k => k, k => Loc.Get(k));
            Assert.All(en, kv => Assert.NotEqual(kv.Key, kv.Value));
            Loc.Load("he");
            foreach (var key in keys)
            {
                var he = Loc.Get(key);
                Assert.NotEqual(key, he);
                Assert.NotEqual(en[key], he);
            }
        }
        finally
        {
            Loc.Load("en");
        }
    }
}
