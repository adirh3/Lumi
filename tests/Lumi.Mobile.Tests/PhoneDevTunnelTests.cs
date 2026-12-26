using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Lumi.Remote.Protocol;
using Xunit;

namespace Lumi.Mobile.Tests;

public sealed class PhoneDevTunnelTests
{
    private const string Pc = "https://fs3t88qv-47653.euw.devtunnels.ms";
    private const string Other = "https://sample23-47653.euw.devtunnels.ms";
    private static readonly string Ticket = new('A', 64);
    private static readonly string Pairing = new('b', 64);

    [Fact]
    public void OnlyThisAttemptAndThisComputerCanFinishTheHandoff()
    {
        var now = DateTimeOffset.UtcNow;
        var proof = RemoteTunnelSignIn.CreateProof(Pc, Ticket, now);
        Assert.True(RemoteTunnelSignIn.Matches(Pc, Ticket, proof, now));
        Assert.False(RemoteTunnelSignIn.Matches(Other, Ticket, proof, now));
        Assert.False(RemoteTunnelSignIn.Matches(Pc, Pairing, proof, now));
        Assert.False(RemoteTunnelSignIn.Matches(Pc, Ticket, proof, now.AddMinutes(6)));
        Assert.False(RemoteTunnelSignIn.Matches(Pc, Ticket, "bad request", now));
        var grant = new RemoteTunnelAccess { Token = "connect-only", ExpiresAt = now.AddHours(24) };
        var reply = RemoteTunnelSignIn.Protect(grant, Ticket, proof);
        Assert.Equal(grant.Token, RemoteTunnelSignIn.Open(reply, Ticket, proof).Token);
        Assert.ThrowsAny<CryptographicException>(() =>
            RemoteTunnelSignIn.Open(reply, Ticket, RemoteTunnelSignIn.CreateProof(Pc, Ticket, now)));
        Assert.ThrowsAny<CryptographicException>(() => RemoteTunnelSignIn.Open(reply, Pairing, proof));
    }

    [Theory]
    [InlineData("http://fs3t88qv-47653.euw.devtunnels.ms")]
    [InlineData("https://fs3t88qv-47653.euw.devtunnels.ms:8443")]
    [InlineData("https://fs3t88qv-47653.euw.devtunnels.ms.example.org")]
    [InlineData("https://fs3t88qv-47653-inspect.euw.devtunnels.ms")]
    [InlineData("https://user@fs3t88qv-47653.euw.devtunnels.ms")]
    [InlineData("https://fs3t88qv-47653.euw.devtunnels.ms/a")]
    public void OnlyPrivatePortOriginsSkipLanConfirmation(string address)
    {
        Assert.True(ConnectViewModel.RequiresTrustedAddressConfirmation(address));
        Assert.False(ConnectViewModel.RequiresTrustedAddressConfirmation(Pc));
    }

    [Fact]
    public async Task ChangedAddressNeverUsesTheInvitationOrOpensABrowser()
    {
        var platform = new Platform();
        var transport = new Gateway();
        await using var client = new LumiRemoteClient("phone", "Phone", new PhoneTunnelStore(platform).CreateHandler(transport));
        var connect = new ConnectViewModel(client, new LumiDiscoveryClient(), (_, _) => Task.CompletedTask);
        await connect.ApplyLaunchRequestAsync(new(Pc, Ticket));
        Assert.True(connect.IsTunnelAddress);
        Assert.False(connect.AllowInsecureLanDiscovery);
        connect.ManualAddress = Other;
        await connect.ConnectManuallyCommand.ExecuteAsync(null);
        Assert.NotEmpty(connect.ErrorText!);
        Assert.Equal(0, platform.SignIns);
        Assert.Empty(transport.Paths);
    }

    [Fact]
    public async Task NotificationPingRenewsOnceForAllClientsAndDoesNotDelayTheStream()
    {
        var time = new ManualTimeProvider();
        var platform = new Platform();
        var store = new PhoneTunnelStore(platform, time);
        var renewal = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Gateway { Renewal = renewal.Task };
        await using var service = new LumiRemoteClient("d", "phone", store.CreateHandler(gateway));
        service.Configure(Pc, Pairing);
        await service.PhoneTunnel!.SignInAsync(Pc, null, default);
        // The connection was fresh when it opened. Only the ping sees the renewal window.
        await service.ReadNotificationStreamAsync(_ => { }, () => time.Advance(TimeSpan.FromHours(17)), default);
        Assert.Equal([RemoteProtocol.Routes.Notifications, RemoteProtocol.Routes.TunnelAccess], gateway.Paths);
        var requests = new Gateway();
        await using var app = new LumiRemoteClient("d", "phone", store.CreateHandler(requests));
        app.Configure(Pc, Pairing);
        Assert.NotNull(await app.HelloAsync(Pc, default));
        Assert.Equal(["tunnel first"], requests.Grants);
        Assert.Equal([RemoteProtocol.Routes.Hello], requests.Paths);
        renewal.SetResult(Reply(JsonSerializer.Serialize(new RemoteTunnelAccess
        {
            Token = "second", ExpiresAt = time.GetUtcNow().AddDays(1)
        }, RemoteJsonContext.Default.RemoteTunnelAccess)));
        await platform.Renewed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        time.Advance(TimeSpan.FromHours(8));
        Assert.NotNull(await app.HelloAsync(Pc, default));
        Assert.Equal("tunnel second", requests.Grants.Last());
        Assert.Equal(1, platform.SignIns);
        store.Forget(Pc, Pairing);
        Assert.Null(await app.HelloAsync(Pc, default));
        Assert.Equal(RemoteLinkState.GatewaySignInRequired, app.State);
        Assert.Equal(2, requests.Paths.Count);
    }

    [Fact]
    public async Task GatewayChallengeNeverReplaysACommandOrUnpairsThePhone()
    {
        var platform = new Platform();
        var store = new PhoneTunnelStore(platform, new ManualTimeProvider());
        var gateway = new Gateway();
        await using var client = new LumiRemoteClient("d", "phone", store.CreateHandler(gateway));
        client.Configure(Pc, Pairing);
        await client.PhoneTunnel!.SignInAsync(Pc, null, default);
        Assert.NotNull(await client.HelloAsync(Pc, default));
        var command = await client.SendCommandAsync(new RemoteCommand(RemoteProtocol.Actions.CreateChat), default);
        Assert.False(command.Ok);
        Assert.Equal([RemoteProtocol.Routes.Hello, RemoteProtocol.Routes.Command], gateway.Paths);
        Assert.Equal(Pairing, client.Token);
        Assert.Equal(RemoteLinkState.GatewaySignInRequired, client.State);
        Assert.Equal(1, platform.SignIns);
        Assert.Null(platform.Saved);
    }

    [Fact]
    public async Task UnreachableGatewayIsNotAnUnpairOrAnUnsupportedNotificationRoute()
    {
        var platform = new Platform();
        var store = new PhoneTunnelStore(platform, new ManualTimeProvider());
        var gateway = new Gateway { Unreachable = true };
        await using var client = new LumiRemoteClient("d", "phone", store.CreateHandler(gateway));
        client.Configure(Pc, Pairing);
        await client.PhoneTunnel!.SignInAsync(Pc, null, default);
        Assert.Null(await client.HelloAsync(Pc, default));
        Assert.Equal(RemoteLinkState.Error, client.State);
        Assert.DoesNotContain("Wi-Fi", client.StateMessage);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.ReadNotificationStreamAsync(_ => { }, null, default));
        Assert.NotNull(platform.Saved);
        gateway.Unreachable = false;
        Assert.True((await client.HelloAsync(Pc, default))!.IsPaired);
        Assert.Equal(1, platform.SignIns);
    }

    [Fact]
    public async Task AnAuthorizedPhoneStillRetriesASilentTunnelQuickly()
    {
        var time = new ManualTimeProvider();
        var platform = new Platform();
        var store = new PhoneTunnelStore(platform, time);
        var headers = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Gateway { Hello = headers.Task };
        await using var client = new LumiRemoteClient("d", "phone", store.CreateHandler(gateway),
            TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20), time: time);
        client.Configure(Pc, Pairing);
        await client.PhoneTunnel!.SignInAsync(Pc, null, default);
        var first = client.HelloAsync(Pc, default, firstAttempt: true);
        Assert.Equal(["tunnel first"], gateway.Grants);
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Null(await first.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(Pairing, client.Token);
        Assert.NotNull(platform.Saved);
    }

    [Fact]
    public async Task APrivatePhoneListsSavedOriginsNotManagementAliases()
    {
        var settings = new MobileSettingsStore(Path.Combine(TestProfile.Root, Guid.NewGuid().ToString("N")));
        var phone = settings.Load();
        phone.DiscoveryNetwork = RemoteNetwork.DevTunnel;
        phone.BaseUrl = Pc;
        phone.Token = Pairing;
        phone.OtherComputers = [new() { BaseUrl = Other, Token = Ticket }];
        settings.Save(phone);
        var devices = new PhoneHubDeviceStore(settings);
        var gateway = new Gateway();
        const string third = "https://workdesk-55001.uks1.devtunnels.ms";
        const string alias = "https://lumi-11111111111111111111111111111111-47653.euw.devtunnels.ms";
        gateway.Computers.AddRange([
            new("Saved PC", alias) { WebAppOrigin = Other },
            new("New PC", "https://lumi-22222222222222222222222222222222-55001.uks1.devtunnels.ms") { WebAppOrigin = third },
            new("No published address", alias),
            new("Not an origin", alias) { WebAppOrigin = Other + "/app/" },
            new("Different network", alias) { WebAppOrigin = "https://pc.example.ts.net" }
        ]);
        var store = new PhoneTunnelStore(new Platform(), new ManualTimeProvider());
        await using var client = new LumiRemoteClient("d", "phone", store.CreateHandler(gateway));
        client.Configure(Pc, Pairing);
        await client.PhoneTunnel!.SignInAsync(Pc, null, default);
        Assert.NotNull(await client.GetSnapshotAsync(default));
        Assert.True(client.SupportsDevices);
        var found = await devices.DiscoverAsync(client, default);
        Assert.Equal([Other, third], found.Select(pc => pc.BaseUrl));
        Assert.Equal(Ticket, (await devices.LoadAsync(found[0])).Token);
        Assert.Empty((await devices.LoadAsync(found[1])).Token);
        Assert.Equal([Pc, Other], devices.Computers.Select(pc => pc.BaseUrl));
        Assert.Equal([RemoteProtocol.Routes.Snapshot, RemoteProtocol.Routes.Computers], gateway.Paths);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LiveBrowserOffersSignInOnlyForGatewayChallenges(bool challenge)
    {
        var settings = new MobileSettingsStore(Path.Combine(TestProfile.Root, Guid.NewGuid().ToString("N")));
        var phone = settings.Load();
        phone.BaseUrl = Pc;
        phone.Token = Pairing;
        settings.Save(phone);
        var gateway = new Gateway { BrowserChallenge = challenge };
        var store = new PhoneTunnelStore(new Platform(), new ManualTimeProvider());
        var client = new LumiRemoteClient("d", "phone", store.CreateHandler(gateway));
        await using var shell = new MobileShellViewModel(client, store: settings, post: action => action());
        await client.PhoneTunnel!.SignInAsync(Pc, null, default);
        Assert.NotNull(await client.GetSnapshotAsync(default));
        Assert.True(shell.IsConnected);
        var connection = new BrowserConnection(_ => Task.CompletedTask, (_, _, _) => Task.CompletedTask);
        Task Open() => client.RunBrowserAsync(Guid.NewGuid(), connection, default);
        if (challenge)
            await Assert.ThrowsAsync<RemoteGatewaySignInException>(Open);
        else
            await Assert.ThrowsAsync<BrowserConnectionException>(Open);
        Assert.Equal(challenge, shell.ShowGatewaySignInAction);
        Assert.Equal(!challenge, shell.IsConnected);
        Assert.True(shell.IsPaired);
        Assert.Equal(Pairing, settings.Load().Token);
    }

    private sealed class Platform : IPhoneTunnelPlatform
    {
        public int SignIns;
        public RemoteTunnelAccess? Saved;
        public TaskCompletionSource Renewed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public RemoteTunnelAccess? Read(string key) => Saved;
        public void Write(string key, RemoteTunnelAccess? access)
        {
            Saved = access;
            if (access?.Token == "second")
                Renewed.TrySetResult();
        }
        public Task<string?> SignInAsync(string origin, string proof, CancellationToken cancellationToken)
        {
            SignIns++;
            var access = new RemoteTunnelAccess { Token = "first", ExpiresAt = new ManualTimeProvider().GetUtcNow().AddDays(1) };
            return Task.FromResult<string?>(RemoteTunnelSignIn.Protect(access, Pairing, proof));
        }
    }

    private static HttpResponseMessage Reply(string json)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        response.Headers.Add(RemoteProtocol.ServerResponseHeader, RemoteProtocol.ServerResponseValue);
        return response;
    }

    private sealed class Gateway : HttpMessageHandler
    {
        public List<RemoteComputer> Computers { get; } = [];
        public List<string> Paths { get; } = [];
        public List<string> Grants { get; } = [];
        public bool Unreachable { get; set; }
        public bool BrowserChallenge { get; init; }
        public Task<HttpResponseMessage>? Hello { get; init; }
        public Task<HttpResponseMessage>? Renewal { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(Pc, request.RequestUri!.GetLeftPart(UriPartial.Authority));
            Assert.Equal(Pc, request.Headers.GetValues("Origin").Single());
            Assert.Equal(Pairing, request.Headers.GetValues(RemoteProtocol.DeviceTokenHeader).Single());
            Grants.Add(request.Headers.GetValues("X-Tunnel-Authorization").Single());
            Paths.Add(request.RequestUri.AbsolutePath);
            if (Unreachable)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (request.RequestUri.AbsolutePath == RemoteProtocol.Routes.BrowserTicket)
            {
                var denied = BrowserChallenge ? new HttpResponseMessage() : Reply("{}");
                denied.StatusCode = HttpStatusCode.Forbidden;
                return Task.FromResult(denied);
            }
            return request.RequestUri.AbsolutePath switch
            {
                RemoteProtocol.Routes.Hello when Hello is not null => Hello.WaitAsync(ct),
                RemoteProtocol.Routes.Computers => Task.FromResult(Reply(
                    JsonSerializer.Serialize(Computers, RemoteJsonContext.Default.ListRemoteComputer))),
                RemoteProtocol.Routes.Snapshot => Task.FromResult(Reply(JsonSerializer.Serialize(new RemoteSnapshot
                {
                    Capabilities = [RemoteProtocol.Capabilities.ScopedEventsV1, RemoteProtocol.Capabilities.DevicesV1,
                        RemoteProtocol.Capabilities.LiveBrowserV1]
                }, RemoteJsonContext.Default.RemoteSnapshot))),
                RemoteProtocol.Routes.TunnelAccess => Renewal ?? throw new InvalidOperationException(),
                RemoteProtocol.Routes.Notifications => Task.FromResult(Reply(new RemoteEventFrame(RemoteProtocol.Events.Ping, "{}").ToWire())),
                RemoteProtocol.Routes.Command => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)),
                _ => Task.FromResult(Reply(JsonSerializer.Serialize(new RemoteHello
                {
                    IsPaired = true, Capabilities = [RemoteProtocol.Capabilities.ScopedEventsV1]
                }, RemoteJsonContext.Default.RemoteHello)))
            };
        }
    }
}
