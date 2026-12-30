using System.Net;
using System.Text;
using System.Text.Json;
using Lumi.Mobile.Browser;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Lumi.Remote.Protocol;
using Xunit;

namespace Lumi.Mobile.Tests;

public sealed class BrowserSameOriginTests
{
    [Theory]
    [InlineData("https://private-47654.uks1.devtunnels.ms/api/hello", true)]
    [InlineData("https://private-47654.uks1.devtunnels.ms:443/api/hello", true)]
    [InlineData("https://other-47654.uks1.devtunnels.ms/api/hello", false)]
    [InlineData("https://private-47654.uks1.devtunnels.ms.attacker.test/api/hello", false)]
    [InlineData("http://private-47654.uks1.devtunnels.ms/api/hello", false)]
    [InlineData("https://private-47654.uks1.devtunnels.ms:8443/api/hello", false)]
    [InlineData("https://user@private-47654.uks1.devtunnels.ms/api/hello", false)]
    public async Task CredentialsNeverLeaveTheOriginThatServedThePwa(string target, bool allowed)
    {
        var transport = new CaptureHandler();
        using var client = new HttpClient(new BrowserSameOriginHandler(
            new Uri("https://private-47654.uks1.devtunnels.ms"), transport));
        client.DefaultRequestHeaders.Add(RemoteProtocol.DeviceTokenHeader, "test-pairing-token");
        if (allowed)
        {
            using var response = await client.GetAsync(target);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(1, transport.RequestCount);
        }
        else
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(target));
            Assert.Equal(0, transport.RequestCount);
        }
    }

    [Theory]
    [InlineData("http://100.64.0.10:47653")]
    [InlineData("https://my-pc.example.ts.net")]
    [InlineData("http://192.168.1.10:47653")]
    public async Task ExistingTailscaleAndExplicitLanPwaOriginsStillWork(string origin)
    {
        var transport = new CaptureHandler();
        using var client = new HttpClient(new BrowserSameOriginHandler(new Uri(origin), transport));
        using var response = await client.GetAsync(origin + "/api/hello");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, transport.RequestCount);
    }

    [Fact]
    public async Task LiveBrowserRequestsIncludeSameOriginCookiesAndNeverUseTheHttpCache()
    {
        const string origin = "https://private-47654.uks1.devtunnels.ms";
        var transport = new CaptureHandler();
        using var client = new HttpClient(new BrowserSameOriginHandler(new Uri(origin), transport));

        using var response = await client.GetAsync(origin + RemoteProtocol.Routes.Hello);

        Assert.NotNull(transport.FetchOptions);
        Assert.Equal("include", transport.FetchOptions["credentials"]);
        Assert.Equal("no-store", transport.FetchOptions["cache"]);
        Assert.Equal("manual", transport.FetchOptions["redirect"]);
    }

    [Theory]
    [InlineData(HttpStatusCode.Redirect, "text/html")]
    [InlineData(HttpStatusCode.OK, "text/html")]
    [InlineData(HttpStatusCode.Unauthorized, "text/html")]
    [InlineData(HttpStatusCode.Forbidden, "text/html")]
    [InlineData(HttpStatusCode.Unauthorized, "application/json")]
    [InlineData(HttpStatusCode.Forbidden, "application/json")]
    [InlineData((HttpStatusCode)0, "application/octet-stream")]
    public async Task MicrosoftGatewaySignInIsNotMistakenForRevokedLumiPairing(
        HttpStatusCode status, string contentType)
    {
        var transport = new CaptureHandler(status, contentType);
        await using var client = new LumiRemoteClient("test-device", "Web fixture",
            new BrowserSameOriginHandler(new Uri("https://private-47654.uks1.devtunnels.ms"), transport));
        client.Configure("https://private-47654.uks1.devtunnels.ms", "test-pairing-token");
        Assert.Null(await client.HelloAsync(client.BaseUrl!, CancellationToken.None));
        Assert.Equal(RemoteLinkState.GatewaySignInRequired, client.State);
        Assert.Equal("test-pairing-token", client.Token);
        Assert.Contains("Microsoft account", client.StateMessage);
        Assert.Contains("Lumi pairing stays", client.StateMessage);
        Assert.Equal(1, transport.RequestCount);
    }

    [Theory]
    [InlineData(RemoteProtocol.Routes.Hello)]
    [InlineData(RemoteProtocol.Routes.Events)]
    [InlineData(RemoteProtocol.Routes.Snapshot)]
    public async Task ChallengedConnectionReadCanRecoverOnceAfterAnOfflineLaunch(string route)
    {
        const string origin = "https://private-47654.uks1.devtunnels.ms";
        var recovered = 0;
        var transport = new CaptureHandler(HttpStatusCode.OK, "text/html", admitSecondRead: true);
        using var client = new HttpClient(new BrowserSameOriginHandler(new Uri(origin), transport,
            () => { recovered++; return Task.FromResult(TunnelRestoration.Connected); }));
        using var response = await client.GetAsync(origin + route);
        Assert.Equal(2, transport.RequestCount);
        Assert.Equal(1, recovered);
        Assert.Contains("remote", response.Headers.GetValues(RemoteProtocol.ServerResponseHeader));
    }

    [Fact]
    public async Task RepeatedChallengeStopsWithoutLoopingOrReplayingCommands()
    {
        const string origin = "https://private-47654.uks1.devtunnels.ms";
        var recovered = 0;
        var transport = new CaptureHandler(HttpStatusCode.Redirect, "text/html");
        using var client = new HttpClient(new BrowserSameOriginHandler(new Uri(origin), transport,
            () => { recovered++; return Task.FromResult(TunnelRestoration.Connected); }));
        await Assert.ThrowsAsync<RemoteGatewaySignInException>(() => client.GetAsync(origin + RemoteProtocol.Routes.Hello));
        Assert.Equal(2, transport.RequestCount);
        await Assert.ThrowsAsync<RemoteGatewaySignInException>(() => client.PostAsync(origin + RemoteProtocol.Routes.Command, null));
        Assert.Equal(3, transport.RequestCount);
        Assert.Equal(1, recovered);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyRefusedAccessStopsTheHandshakeAsSignInRequired(bool refused)
    {
        const string origin = "https://private-47654.uks1.devtunnels.ms";
        var transport = new CaptureHandler(HttpStatusCode.Redirect, "text/html");
        await using var client = new LumiRemoteClient("test-device", "Web fixture", new BrowserSameOriginHandler(
            new Uri(origin), transport, () => Task.FromResult(refused ? TunnelRestoration.SignInRequired : TunnelRestoration.Unavailable)));
        client.Configure(origin, "paired");
        Assert.Null(await client.HelloAsync(origin, CancellationToken.None));
        Assert.Equal(refused ? RemoteLinkState.GatewaySignInRequired : RemoteLinkState.Error, client.State);
        Assert.Equal(1, transport.RequestCount);
        Assert.Equal("paired", client.Token);
    }

    [Fact]
    public async Task HtmlDownloadsAreAllowedButAnHtmlChatListIsAGatewayChallenge()
    {
        const string origin = "https://private-47654.uks1.devtunnels.ms";
        var transport = new CaptureHandler(HttpStatusCode.OK, "text/html");
        using var client = new HttpClient(new BrowserSameOriginHandler(new Uri(origin), transport,
            () => throw new InvalidOperationException("A file must not trigger connection recovery")));
        using var response = await client.GetAsync(origin + RemoteProtocol.Routes.File);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await Assert.ThrowsAsync<RemoteGatewaySignInException>(() => client.GetAsync(origin + RemoteProtocol.Routes.Chats));
        Assert.Equal(2, transport.RequestCount);
    }

    [Fact]
    public async Task ActualLumiUnauthorizedJsonStillRequestsPairing()
    {
        var transport = new CaptureHandler(HttpStatusCode.Unauthorized, "application/json", isLumiResponse: true);
        using var client = new HttpClient(new BrowserSameOriginHandler(
            new Uri("https://private-47654.uks1.devtunnels.ms"), transport));
        using var response = await client.GetAsync("https://private-47654.uks1.devtunnels.ms/api/hello");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task ReopeningWithExpiredGatewaySignInStopsRetryingWithoutLosingPairingOrDraft()
    {
        const string origin = "https://private-47654.uks1.devtunnels.ms";
        var transport = new CaptureHandler(HttpStatusCode.Unauthorized, "text/html");
        await using var client = new LumiRemoteClient("test-device", "Web fixture",
            new BrowserSameOriginHandler(new Uri(origin), transport));
        var store = new PairedStore(new MobileConnectionSettings
        {
            DeviceId = "test-device", DeviceName = "Web fixture",
            BaseUrl = origin, Token = "test-pairing-token", HostName = "Fixture PC"
        });
        await using var shell = new MobileShellViewModel(
            client, store: store, post: action => action());
        shell.Chat.PromptText = "Keep this unsent draft";

        await shell.NotifyApplicationActivatedAsync().WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(1, transport.RequestCount);
        Assert.True(shell.IsPaired);
        Assert.Equal("test-pairing-token", client.Token);
        Assert.Equal("test-pairing-token", store.Load().Token);
        Assert.Equal("Keep this unsent draft", shell.Chat.PromptText);
        Assert.Equal(0, store.SaveCount);
        Assert.True(shell.IsGatewaySignInRequired);
        Assert.Equal("Sign-in required", shell.ConnectionStateLabel);
        Assert.DoesNotContain("Reconnecting", shell.ConnectionBannerText);
    }

    [Fact]
    public async Task ExpiredGatewaySignInStopsTheEventStreamRetryWithoutRevokingPairing()
    {
        const string origin = "https://private-47654.uks1.devtunnels.ms";
        var transport = new CaptureHandler(HttpStatusCode.Unauthorized, "text/html");
        await using var client = new LumiRemoteClient("test-device", "Web fixture",
            new BrowserSameOriginHandler(new Uri(origin), transport));
        client.Configure(origin, "test-pairing-token");
        var signInRequired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.StateChanged += (state, _) =>
        {
            if (state == RemoteLinkState.GatewaySignInRequired)
                signInRequired.TrySetResult();
        };

        await client.StartEventStreamAsync();
        await signInRequired.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(TimeSpan.FromMilliseconds(1200));

        Assert.Equal(1, transport.RequestCount);
        Assert.Equal(RemoteLinkState.GatewaySignInRequired, client.State);
        Assert.Equal("test-pairing-token", client.Token);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.OK)]
    public async Task GatewayRejectedCommandIsNotRetriedOrReportedAsAnUnknownSend(HttpStatusCode status)
    {
        const string origin = "https://private-47654.uks1.devtunnels.ms";
        var transport = new CaptureHandler(status, "text/html");
        await using var client = new LumiRemoteClient("test-device", "Web fixture",
            new BrowserSameOriginHandler(new Uri(origin), transport));
        client.Configure(origin, "test-pairing-token");
        client.MarkProtocolCompatibleForTests();

        var result = await client.SendCommandAsync(
            new RemoteCommand(RemoteProtocol.Actions.SendMessage), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.False(result.IsOutcomeUnknown);
        Assert.Equal(1, transport.RequestCount);
        Assert.Equal(RemoteLinkState.GatewaySignInRequired, client.State);
    }

    [Fact]
    public async Task GatewayRejectedConfirmationKeepsAnEarlierUnknownCommandOutcome()
    {
        const string origin = "https://private-47654.uks1.devtunnels.ms";
        var transport = new CaptureHandler(
            HttpStatusCode.Unauthorized, "text/html", loseFirstResponse: true);
        await using var client = new LumiRemoteClient("test-device", "Web fixture",
            new BrowserSameOriginHandler(new Uri(origin), transport));
        client.Configure(origin, "test-pairing-token");
        client.MarkProtocolCompatibleForTests();

        var result = await client.SendCommandAsync(
            new RemoteCommand(RemoteProtocol.Actions.SendMessage), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.True(result.IsOutcomeUnknown);
        Assert.Equal(2, transport.RequestCount);
        Assert.Equal(RemoteLinkState.GatewaySignInRequired, client.State);
    }

    [Fact]
    public async Task AnUploadThatNeedsGatewaySignInSurfacesRecoveryWithoutUnpairing()
    {
        const string origin = "https://private-47654.uks1.devtunnels.ms";
        var transport = new CaptureHandler(HttpStatusCode.Unauthorized, "text/html");
        await using var client = new LumiRemoteClient("test-device", "Web fixture",
            new BrowserSameOriginHandler(new Uri(origin), transport));
        client.Configure(origin, "test-pairing-token");

        var result = await client.UploadAsync("fixture.txt", new byte[] { 1 }, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal(RemoteLinkState.GatewaySignInRequired, client.State);
        Assert.Equal("test-pairing-token", client.Token);
        Assert.Equal(1, transport.RequestCount);
    }

    [Fact]
    public async Task AutomaticGatewayRecoveryWaitsForThePendingQuestionAcknowledgment()
    {
        const string origin = "https://private-47654.uks1.devtunnels.ms";
        var previousHost = MobilePlatformServices.HostEnvironment;
        var host = new RecoverableWebHost(origin);
        MobilePlatformServices.HostEnvironment = host;
        var transport = new PendingGatewayActionHandler();
        try
        {
            await using var client = new LumiRemoteClient("test-device", "Web fixture",
                new BrowserSameOriginHandler(new Uri(origin), transport));
            var store = new PairedStore(new MobileConnectionSettings
            {
                DeviceId = "test-device", DeviceName = "Web fixture",
                BaseUrl = origin, Token = "test-pairing-token", HostName = "Fixture PC"
            });
            await using var shell = new MobileShellViewModel(client, store: store, post: action => action());
            client.MarkProtocolCompatibleForTests();
            var action = shell.SendCommandAsync(new RemoteCommand(RemoteProtocol.Actions.AnswerQuestion)
                .With("questionId", "fixture-question").With("answer", "First"));
            await transport.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            try
            {
                Assert.False(shell.CanApplyWebAppUpdate);
                Assert.Null(await client.GetSnapshotAsync(CancellationToken.None));
                Assert.True(shell.IsGatewaySignInRequired);
                shell.WebAppUpdateState = WebAppUpdateState.Failed;
                Assert.False(shell.ShowWebAppUpdateBanner);
                Assert.False(action.IsCompleted);
                Assert.Equal(0, host.SignIns);
                Assert.True(shell.ShowGatewaySignInAction);
                Assert.True(shell.ReloadWebAppCommand.CanExecute(null));
            }
            finally
            {
                transport.Release.TrySetResult();
                Assert.True((await action).Ok);
            }

            Assert.True(shell.CanApplyWebAppUpdate);
            Assert.Equal(0, host.SignIns);
            shell.SignInToGatewayCommand.Execute(null);
            Assert.Equal(1, host.SignIns);
            Assert.Equal("test-pairing-token", store.Load().Token);
        }
        finally
        {
            transport.Release.TrySetResult();
            MobilePlatformServices.HostEnvironment = previousHost;
        }
    }

    [Fact]
    public async Task AQueuedEditTheGatewayStopsKeepsItsCopyOnTheRowUntilThePcTakesItOut()
    {
        const string origin = "https://private-47654.uks1.devtunnels.ms";
        var transport = new GatewayStopsTheFirstRemoveHandler("ask this next");
        await using var client = new LumiRemoteClient("test-device", "Web fixture",
            new BrowserSameOriginHandler(new Uri(origin), transport));
        var store = new PairedStore(new MobileConnectionSettings
        {
            DeviceId = "test-device", DeviceName = "Web fixture",
            BaseUrl = origin, Token = "test-pairing-token", HostName = "Fixture PC"
        });
        await using var shell = new MobileShellViewModel(client, store: store, post: action => action());
        client.MarkProtocolCompatibleForTests();
        var chat = shell.Chat;
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "Queue");
        chat.ApplyStatus(new RemoteChatStatus
        {
            ChatId = chatId,
            IsBusy = true,
            SupportsQueuedSends = true,
            QueuedMessages = [new RemoteQueuedMessage { Id = Guid.NewGuid(), Text = "ask this next", CanEdit = true, CanSteerNow = true }]
        });
        var row = Assert.Single(chat.QueuedMessages);
        chat.PromptText = "typed meanwhile";

        // The copy arrives, then the tunnel's gateway asks to sign in again and stops Remove before the PC.
        await row.EditCommand.ExecuteAsync(null);

        Assert.Equal([RemoteProtocol.Actions.GetQueuedMessage], transport.ReachedThePc);
        Assert.Equal(1, transport.StoppedByTheGateway);
        Assert.True(shell.IsGatewaySignInRequired);
        // The original is still queued on the PC, so the copy stays on its row rather than in the draft.
        Assert.Same(row, Assert.Single(chat.QueuedMessages));
        Assert.Equal("typed meanwhile", chat.PromptText);
        Assert.True(row.EditCommand.CanExecute(null));
        Assert.False(row.RemoveCommand.CanExecute(null));
        Assert.False(row.SteerNowCommand.CanExecute(null));

        // Signed in again, Edit asks the PC to take it out without fetching it twice, and only then moves the copy.
        await row.EditCommand.ExecuteAsync(null);

        Assert.Equal(
            [RemoteProtocol.Actions.GetQueuedMessage, RemoteProtocol.Actions.RemoveQueuedMessage],
            transport.ReachedThePc);
        Assert.Empty(chat.QueuedMessages);
        Assert.Equal("ask this next\n\ntyped meanwhile", chat.PromptText);
        Assert.Null(chat.ErrorText);
    }

    [Fact]
    public async Task AQueuedEditWhoseRemovalLandedKeepsItsCopyAndRequestThroughTheSignInReload()
    {
        const string origin = "https://private-47654.uks1.devtunnels.ms";
        var previousHost = MobilePlatformServices.HostEnvironment;
        var host = new RecoverableWebHost(origin);
        MobilePlatformServices.HostEnvironment = host;
        try
        {
            var store = new ResumablePairedStore(new MobileConnectionSettings
            {
                DeviceId = "test-device", DeviceName = "Web fixture",
                BaseUrl = origin, Token = "test-pairing-token", HostName = "Fixture PC"
            });
            var pc = new TunnelPcThatLosesTheRemovalAnswer("ask this next");
            var chatId = Guid.NewGuid();
            await using (var client = new LumiRemoteClient("test-device", "Web fixture",
                             new BrowserSameOriginHandler(new Uri(origin), pc),
                             requestDeadline: TimeSpan.FromSeconds(1), uploadDeadline: TimeSpan.FromSeconds(1)))
            {
                await using var shell = new MobileShellViewModel(client, store: store, post: action => action());
                client.MarkProtocolCompatibleForTests();
                shell.ShowStartupSurface();
                shell.Chat.Reset(chatId, "Queue");
                shell.Chat.ApplyStatus(new RemoteChatStatus
                {
                    ChatId = chatId,
                    IsBusy = true,
                    SupportsQueuedSends = true,
                    QueuedMessages = [new RemoteQueuedMessage { Id = pc.MessageId, Text = "ask this next", CanEdit = true, CanSteerNow = true }]
                });
                shell.Chat.PromptText = "typed meanwhile";

                // The PC takes the message out, but its answer is lost, and asking again meets the tunnel's sign-in.
                await Assert.Single(shell.Chat.QueuedMessages).EditCommand.ExecuteAsync(null);

                Assert.False(pc.IsQueued);
                Assert.True(shell.IsGatewaySignInRequired);
                Assert.Single(shell.Chat.QueuedMessages);
                Assert.Equal("typed meanwhile", shell.Chat.PromptText);
                shell.SignInToGatewayCommand.Execute(null);
                Assert.Equal(1, host.SignIns);
            }

            // Signing in opens the web app afresh from what this phone saved, and the PC no longer lists the message.
            pc.SignIn();
            await using var signedIn = new LumiRemoteClient("test-device", "Web fixture",
                new BrowserSameOriginHandler(new Uri(origin), pc));
            await using var reloaded = new MobileShellViewModel(signedIn, store: store, post: action => action());
            signedIn.MarkProtocolCompatibleForTests();
            reloaded.ShowStartupSurface();
            reloaded.Chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsBusy = true, SupportsQueuedSends = true });

            var row = Assert.Single(reloaded.Chat.QueuedMessages);
            Assert.Equal(pc.MessageId, row.Id);
            Assert.Equal("ask this next", row.Text);
            Assert.Equal("typed meanwhile", reloaded.Chat.PromptText);
            Assert.True(row.EditCommand.CanExecute(null));
            Assert.False(row.RemoveCommand.CanExecute(null));

            await row.EditCommand.ExecuteAsync(null);

            // The copy came from the phone, and Edit asked the PC the same question, which it had already answered.
            Assert.Equal(1, pc.CopiesSent);
            Assert.Equal(2, pc.RemovalRequestIds.Count);
            Assert.Single(pc.RemovalRequestIds.Distinct());
            Assert.Empty(reloaded.Chat.QueuedMessages);
            Assert.Equal("ask this next\n\ntyped meanwhile", reloaded.Chat.PromptText);
            Assert.Null(reloaded.Chat.ErrorText);
        }
        finally
        {
            MobilePlatformServices.HostEnvironment = previousHost;
        }
    }

    [Theory]
    [InlineData("https://studio.example.ts.net:8443", "100.75.0.1:54742", "http://100.75.0.1:54742")]
    [InlineData("http://192.168.0.1:47653", "http://192.168.0.2:47653/app/", "http://192.168.0.2:47653")]
    [InlineData("https://studio-47653.uks1.devtunnels.ms", "https://laptop-47653.uks1.devtunnels.ms/app/", "https://laptop-47653.uks1.devtunnels.ms")]
    public async Task WebSwitchKeepsDraftAtSourceAndRefusesToLoseUnrestorableWork(
        string origin, string address, string destination)
    {
        var previous = MobilePlatformServices.HostEnvironment;
        var opened = new List<string>();
        MobilePlatformServices.HostEnvironment = new RecoverableWebHost(origin)
        {
            OpenComputerWebApp = url => { opened.Add(url); return true; }
        };
        try
        {
            var store = new ResumablePairedStore(new MobileConnectionSettings
            {
                DeviceId = "browser", DeviceName = "Web", BaseUrl = origin, HostName = "Studio", Token = "source"
            });
            var transport = new CaptureHandler();
            await using var client = new LumiRemoteClient("browser", "Web",
                new BrowserSameOriginHandler(new Uri(origin), transport));
            await using var page = new MobileShellViewModel(client, store: store, post: action => action());
            page.ShowStartupSurface();
            var picker = Assert.IsType<WebHubViewModel>(page.ComputerPicker);
            picker.Open();
            var other = Guid.NewGuid();
            page.Chat.Reset(other, "Other");
            page.Chat.PromptText = "In another chat";
            page.Chat.Reset(Guid.Empty, "New chat");
            page.Chat.PromptText = "Stay on Studio";
            picker.Address = destination + "/app/?lumi-chat=old";
            await picker.ConnectCommand.ExecuteAsync(null);
            Assert.Empty(opened);
            picker.Address = address;
            page.Chat.Attachments.Add(new PendingAttachment("notes.txt", "notes.txt"));
            await picker.ConnectCommand.ExecuteAsync(null);
            Assert.NotEmpty(picker.Error!);
            Assert.Empty(opened);
            page.Chat.Attachments.Clear();
            store.CanSave = false;
            await picker.ConnectCommand.ExecuteAsync(null);
            Assert.Empty(opened);
            store.CanSave = true;
            await picker.ConnectCommand.ExecuteAsync(null);
            Assert.Equal([destination], opened);
            Assert.Equal("Stay on Studio", store.LoadResume("source")?.Draft);
            Assert.Equal("In another chat", store.LoadResume("source")?.RecoveryDrafts?[other]);
            Assert.Equal(origin, store.Load().BaseUrl);
            Assert.Equal(0, transport.RequestCount);

            // From a phone's list, the pencil creates a fresh blank. It must still recover the
            // draft the user left behind that list when they switched computers.
            await using var returning = new MobileShellViewModel(
                new LumiRemoteClient("browser", "Web", new CaptureHandler()), store: store, post: action => action());
            returning.ShowStartupSurface();
            Assert.True(returning.IsDrawerOpen);
            returning.NewListedChatCommand.Execute(null);
            Assert.Equal("Stay on Studio", returning.Chat.PromptText);
        }
        finally
        {
            MobilePlatformServices.HostEnvironment = previous;
        }
    }

    [Fact]
    public async Task ASteerEditWhoseAnswerWasLostStillBringsTheMessageThroughTheSignInReload()
    {
        const string origin = "https://private-47654.uks1.devtunnels.ms";
        var previousHost = MobilePlatformServices.HostEnvironment;
        var host = new RecoverableWebHost(origin);
        MobilePlatformServices.HostEnvironment = host;
        try
        {
            var store = new ResumablePairedStore(new MobileConnectionSettings
            {
                DeviceId = "test-device", DeviceName = "Web fixture",
                BaseUrl = origin, Token = "test-pairing-token", HostName = "Fixture PC"
            });
            var chatId = Guid.NewGuid();
            var pc = new TunnelPcThatLosesTheSteerEditAnswer(chatId, "use tea");
            await using (var client = new LumiRemoteClient("test-device", "Web fixture",
                             new BrowserSameOriginHandler(new Uri(origin), pc),
                             requestDeadline: TimeSpan.FromSeconds(1), uploadDeadline: TimeSpan.FromSeconds(1)))
            {
                await using var shell = new MobileShellViewModel(client, store: store, post: action => action());
                client.MarkProtocolCompatibleForTests();
                shell.ShowStartupSurface();
                shell.Chat.Reset(chatId, "Steer");
                shell.Chat.ApplyTranscript(new RemoteTranscript
                {
                    ChatId = chatId,
                    Revision = 1,
                    TotalRawMessageCount = 1,
                    Status = new RemoteChatStatus { ChatId = chatId, IsBusy = true },
                    Turns = [new()
                    {
                        Id = "steer-turn",
                        Items = [new()
                        {
                            Id = pc.MessageId,
                            Kind = RemoteProtocol.ItemKinds.User,
                            Text = "use tea",
                            SteerState = "Steering",
                            CanSendNow = true,
                            CanWithdraw = true,
                            CanEditSteer = true
                        }]
                    }]
                });
                shell.Chat.PromptText = "typed meanwhile";

                // The PC takes the message out, but its answer is lost, and asking again meets the tunnel's sign-in.
                await shell.Chat.EditSteeredMessageCommand.ExecuteAsync(
                    Assert.Single(Assert.Single(shell.Chat.Turns).Items.OfType<UserTurnItemViewModel>()));

                Assert.False(pc.IsSteering);
                Assert.True(shell.IsGatewaySignInRequired);
                Assert.Equal("typed meanwhile", shell.Chat.PromptText);
                shell.SignInToGatewayCommand.Execute(null);
                Assert.Equal(1, host.SignIns);
            }

            // Signing in opens the web app afresh from what this phone saved, and the PC no longer lists the message.
            pc.SignIn();
            await using var signedIn = new LumiRemoteClient("test-device", "Web fixture",
                new BrowserSameOriginHandler(new Uri(origin), pc));
            await using var reloaded = new MobileShellViewModel(signedIn, store: store, post: action => action());
            signedIn.MarkProtocolCompatibleForTests();
            reloaded.ShowStartupSurface();
            Assert.Equal("typed meanwhile", reloaded.Chat.PromptText);

            // Hearing from the PC asks the same question again, which the PC had already answered with the message.
            reloaded.Chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsBusy = true });
            for (var wait = 0; wait < 200 && reloaded.Chat.PromptText == "typed meanwhile"; wait++)
                await Task.Delay(25);

            Assert.Equal("use tea\n\ntyped meanwhile", reloaded.Chat.PromptText);
            Assert.Equal(2, pc.EditRequestIds.Count);
            Assert.Single(pc.EditRequestIds.Distinct());
            Assert.Null(reloaded.Chat.ErrorText);
            Assert.Null(reloaded.Chat.CaptureSteerEdits());
        }
        finally
        {
            MobilePlatformServices.HostEnvironment = previousHost;
        }
    }

    /// <summary>Keeps the screen and draft the way the web app does, as JSON in the browser's storage.</summary>
    private sealed class ResumablePairedStore(MobileConnectionSettings settings) : IMobileSettingsStore, IMobileResumeStore
    {
        private string? _resume;
        public bool CanSave { get; set; } = true;

        public MobileConnectionSettings Load() => settings;

        public void Save(MobileConnectionSettings value) { }

        public MobileResumeState? LoadResume(string pairingToken) => _resume is null
            ? null
            : JsonSerializer.Deserialize(_resume, MobileSettingsJsonContext.Default.MobileResumeState);

        public bool SaveResume(string pairingToken, MobileResumeState state)
        {
            if (!CanSave)
                return false;
            _resume = JsonSerializer.Serialize(state, MobileSettingsJsonContext.Default.MobileResumeState);
            return true;
        }
    }

    private sealed class PairedStore(MobileConnectionSettings settings) : IMobileSettingsStore
    {
        public int SaveCount { get; private set; }

        public MobileConnectionSettings Load() => settings;

        public void Save(MobileConnectionSettings value) => SaveCount++;
    }

    private sealed class RecoverableWebHost(string origin) : IMobileHostEnvironment
    {
        public int SignIns { get; private set; }
        public bool HasFixedEndpoint => true;
        public string? FixedBaseUrl => origin;
        public string FixedEndpointName => "Fixture PC";
        public Action? ReloadWebApp => () => { };
        public Func<string, bool>? OpenComputerWebApp { get; init; }
        public Action? SignInToGateway => () => SignIns++;
        public Action? ApplyWebAppUpdate => () => { };
    }

    private sealed class PendingGatewayActionHandler : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath != RemoteProtocol.Routes.Command)
                return new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent("Sign in to Microsoft.", Encoding.UTF8, "text/html")
                };

            var json = await request.Content!.ReadAsStringAsync(cancellationToken);
            var command = JsonSerializer.Deserialize(json, RemoteJsonContext.Default.RemoteCommand);
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new RemoteCommandResult
                {
                    Ok = true, RequestId = command?.RequestId
                }, RemoteJsonContext.Default.RemoteCommandResult), Encoding.UTF8, "application/json")
            };
        }
    }

    /// <summary>
    /// A PC behind a Dev Tunnel whose gateway asks to sign in again once, redirecting the first Remove to
    /// Microsoft sign-in before it reaches the PC. Every other command reaches the PC, which answers it.
    /// </summary>
    private sealed class GatewayStopsTheFirstRemoveHandler(string queuedText) : HttpMessageHandler
    {
        public List<string> ReachedThePc { get; } = [];
        public int StoppedByTheGateway { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath != RemoteProtocol.Routes.Command)
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            var json = await request.Content!.ReadAsStringAsync(cancellationToken);
            var command = JsonSerializer.Deserialize(json, RemoteJsonContext.Default.RemoteCommand)!;
            if (command.Action == RemoteProtocol.Actions.RemoveQueuedMessage && StoppedByTheGateway == 0)
            {
                StoppedByTheGateway++;
                var redirect = new HttpResponseMessage(HttpStatusCode.Redirect)
                {
                    Content = new StringContent("", Encoding.UTF8, "text/html")
                };
                redirect.Headers.Location = new Uri("https://login.microsoftonline.com/common/oauth2/v2.0/authorize");
                return redirect;
            }

            ReachedThePc.Add(command.Action);
            var result = new RemoteCommandResult { Ok = true, RequestId = command.RequestId };
            if (command.Action == RemoteProtocol.Actions.GetQueuedMessage)
                result.Text = queuedText;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(result, RemoteJsonContext.Default.RemoteCommandResult),
                    Encoding.UTF8, "application/json")
            };
            response.Headers.Add(RemoteProtocol.ServerResponseHeader, RemoteProtocol.ServerResponseValue);
            return response;
        }
    }

    /// <summary>
    /// A PC behind a Dev Tunnel that takes a queued message out on the first Remove, whose answer never gets
    /// back: the tunnel's sign-in expires meanwhile, so every request is redirected to Microsoft sign-in until
    /// the phone signs in. Like the PC, it gives a request it has already answered the same answer.
    /// </summary>
    private sealed class TunnelPcThatLosesTheRemovalAnswer(string queuedText) : HttpMessageHandler
    {
        private readonly Dictionary<string, RemoteCommandResult> _answers = [];
        private bool _asksToSignIn;

        public Guid MessageId { get; } = Guid.NewGuid();
        public bool IsQueued { get; private set; } = true;
        public int CopiesSent { get; private set; }
        public List<string> RemovalRequestIds { get; } = [];

        public void SignIn() => _asksToSignIn = false;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath != RemoteProtocol.Routes.Command)
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (_asksToSignIn)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Redirect)
                {
                    Content = new StringContent("", Encoding.UTF8, "text/html")
                };
                redirect.Headers.Location = new Uri("https://login.microsoftonline.com/common/oauth2/v2.0/authorize");
                return redirect;
            }

            var json = await request.Content!.ReadAsStringAsync(cancellationToken);
            var command = JsonSerializer.Deserialize(json, RemoteJsonContext.Default.RemoteCommand)!;
            var requestId = command.RequestId ?? "";
            RemoteCommandResult result;
            if (command.Action == RemoteProtocol.Actions.GetQueuedMessage)
            {
                CopiesSent++;
                result = IsQueued
                    ? new RemoteCommandResult { Ok = true, Text = queuedText }
                    : new RemoteCommandResult { Error = "No longer queued." };
            }
            else
            {
                Assert.Equal(RemoteProtocol.Actions.RemoveQueuedMessage, command.Action);
                RemovalRequestIds.Add(requestId);
                if (!_answers.TryGetValue(requestId, out result!))
                {
                    IsQueued = false;
                    _answers[requestId] = result = new RemoteCommandResult { Ok = true };
                    _asksToSignIn = true;
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
            }

            result.RequestId = command.RequestId;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(result, RemoteJsonContext.Default.RemoteCommandResult),
                    Encoding.UTF8, "application/json")
            };
            response.Headers.Add(RemoteProtocol.ServerResponseHeader, RemoteProtocol.ServerResponseValue);
            return response;
        }
    }

    /// <summary>
    /// A PC behind a tunnel that takes a steered message back for the phone's Edit, then asks to sign in again
    /// before its answer arrives. Asked again with the same request id, it gives the answer it kept.
    /// </summary>
    private sealed class TunnelPcThatLosesTheSteerEditAnswer(Guid chatId, string steerText) : HttpMessageHandler
    {
        private readonly Dictionary<string, RemoteCommandResult> _answers = [];
        private bool _asksToSignIn;

        public string MessageId { get; } = Guid.NewGuid().ToString("N");
        public bool IsSteering { get; private set; } = true;
        public List<string> EditRequestIds { get; } = [];

        public void SignIn() => _asksToSignIn = false;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath != RemoteProtocol.Routes.Command)
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (_asksToSignIn)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Redirect)
                {
                    Content = new StringContent("", Encoding.UTF8, "text/html")
                };
                redirect.Headers.Location = new Uri("https://login.microsoftonline.com/common/oauth2/v2.0/authorize");
                return redirect;
            }

            var json = await request.Content!.ReadAsStringAsync(cancellationToken);
            var command = JsonSerializer.Deserialize(json, RemoteJsonContext.Default.RemoteCommand)!;
            var requestId = command.RequestId ?? "";
            if (command.Action != RemoteProtocol.Actions.EditSteeredMessage)
                return Answer(new RemoteCommandResult { Ok = true, ChatId = chatId }, command);

            EditRequestIds.Add(requestId);
            if (!_answers.TryGetValue(requestId, out var result))
            {
                IsSteering = false;
                _answers[requestId] = result = new RemoteCommandResult { Ok = true, ChatId = chatId, Text = steerText };
                _asksToSignIn = true;
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return Answer(result, command);
        }

        private static HttpResponseMessage Answer(RemoteCommandResult result, RemoteCommand command)
        {
            result.RequestId = command.RequestId;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(result, RemoteJsonContext.Default.RemoteCommandResult),
                    Encoding.UTF8, "application/json")
            };
            response.Headers.Add(RemoteProtocol.ServerResponseHeader, RemoteProtocol.ServerResponseValue);
            return response;
        }
    }

    private sealed class CaptureHandler(
        HttpStatusCode status = HttpStatusCode.OK, string contentType = "application/json",
        bool isLumiResponse = false, bool loseFirstResponse = false, bool admitSecondRead = false) : HttpMessageHandler
    {
        private int _requestCount;

        public int RequestCount => Volatile.Read(ref _requestCount);
        public IDictionary<string, object>? FetchOptions { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Options.TryGetValue(
                new HttpRequestOptionsKey<IDictionary<string, object>>("WebAssemblyFetchOptions"),
                out var fetchOptions);
            FetchOptions = fetchOptions;
            var count = Interlocked.Increment(ref _requestCount);
            if (count == 1 && loseFirstResponse)
                throw new HttpRequestException("The first command's response was lost.");
            var admitted = admitSecondRead && count == 2;
            var response = new HttpResponseMessage(admitted ? HttpStatusCode.OK : status)
            {
                Content = new StringContent("{}", Encoding.UTF8, admitted ? "application/json" : contentType)
            };
            if (isLumiResponse || admitted)
                response.Headers.Add(RemoteProtocol.ServerResponseHeader, RemoteProtocol.ServerResponseValue);
            return Task.FromResult(response);
        }
    }
}
