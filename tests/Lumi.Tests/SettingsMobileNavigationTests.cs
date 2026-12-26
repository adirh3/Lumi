using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.Remote;
using Lumi.ViewModels;
using Lumi.Views;
using Lumi.Views.Controls;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class SettingsMobileNavigationTests
{
    [Fact]
    public async Task DevicesSelectsOneNetworkWithoutHostingAndRequiresSeparateVisibilityOptIn()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var data = new AppData { Settings = new UserSettings { IsOnboarded = true, AutoSaveChats = false, ShowAnimations = false } };
            data.Settings.HubComputers =
            [
                new("Desktop", "http://100.90.1.2:47653", "desktop", Guid.NewGuid()),
                new("Dev box", "https://lumi-22222222222222222222222222222222-47653.uks1.devtunnels.ms", "box", Guid.NewGuid()),
                new("Laptop", "http://192.168.1.3:47653", "laptop", Guid.NewGuid())
            ];
            var store = new DataStore(data);
            using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
                initializeCopilotOnStartup: false, startBackgroundJobs: false);
            main.IsAgentDebugMapDismissed = true;
            await using var server = new LumiRemoteServer(store, main);
            var settings = main.SettingsVM;
            settings.AttachRemoteServer(server);
            var window = new MainWindow { DataContext = main, Width = 1220, Height = 900 };
            window.Show();
            try
            {
                main.SelectedNavIndex = 7;
                settings.SelectedPageIndex = SettingsViewModel.MobilePageIndex;
                await PumpAsync();
                window.UpdateLayout();
                var view = window.GetVisualDescendants().OfType<SettingsView>().Single();
                var name = view.FindSettingsControl<TextBox>("DeviceNameBox")!;
                Assert.True(name.IsEffectivelyVisible);
                Assert.Equal(Program.RemoteDeviceName, name.PlaceholderText);
                settings.DeviceName = "Office laptop";
                Assert.Equal("Office laptop", main.Hub.LocalDeviceName);
                Assert.Equal("Office laptop", name.Text);
                Assert.False(settings.HubEnabled);
                var choices = view.FindSettingsControl<UniformGrid>("MobileTransportChoices")!;
                Assert.True(choices.IsEffectivelyVisible);
                Assert.Contains("selected", view.FindSettingsControl<Button>("DevicesOffButton")!.Classes);
                Assert.Null(view.FindSettingsControl<ToggleSwitch>("HubEnableToggle"));
                var availability = view.FindSettingsControl<ToggleSwitch>("HubDiscoverableToggle")!;
                Assert.False(availability.IsAttachedToVisualTree() && availability.IsEffectivelyVisible);
                var enable = view.FindSettingsControl<Button>("MobileUseTailscaleButton")!;
                var point = enable.TranslatePoint(new Point(enable.Bounds.Width / 2, enable.Bounds.Height / 2), window)!.Value;
                var hit = window.InputHitTest(point);
                Assert.True(ReferenceEquals(hit, enable) || hit is Visual visual && visual.GetVisualAncestors().Contains(enable),
                    $"Network selection at {point} hit {hit}.");
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                await PumpAsync();
                window.UpdateLayout();
                Assert.True(data.Settings.HubEnabled);
                Assert.True(choices.IsAttachedToVisualTree());
                Assert.True(choices.IsEffectivelyVisible);
                Assert.Null(view.FindSettingsControl<ToggleSwitch>("RemoteAccessToggle"));
                Assert.True(availability.IsAttachedToVisualTree() && availability.IsEffectivelyVisible);
                Assert.True(window.FindControl<HubSwitcher>("HubSwitcher")!.IsEffectivelyVisible);
                Assert.True(settings.IsMobileTailscaleSelected);
                var computers = view.FindSettingsControl<ItemsControl>("HubAvailableComputers")!;
                string ListedName() => Assert.Single(computers.Items.OfType<Lumi.Mobile.ViewModels.HubRow>()).Name;
                Assert.Equal("Desktop", ListedName());
                settings.SelectMobileDevTunnelCommand.Execute(null);
                await PumpAsync();
                Assert.Equal(RemoteNetwork.DevTunnel, data.Settings.DeviceNetwork);
                Assert.Equal("Dev box", ListedName());
                Assert.False(settings.IsMobileTailscaleSelected);
                Assert.True(view.FindSettingsControl<Button>("HubViewerSignInButton")!.IsEffectivelyVisible);
                Assert.False(settings.IsDevTunnelSetupVisible);
                Assert.Empty(data.Settings.RemoteDevTunnelId);
                settings.SelectMobileLocalNetworkCommand.Execute(null);
                await PumpAsync();
                Assert.Equal(RemoteNetwork.LocalNetwork, data.Settings.DeviceNetwork);
                Assert.Equal("Laptop", ListedName());
                Assert.True(settings.IsMobileLocalNetworkSelected);
                Assert.False(view.FindSettingsControl<Button>("HubViewerSignInButton")!.IsEffectivelyVisible);
                Assert.False(settings.IsMobileDevTunnelSelected);
                settings.SelectMobileTailscaleCommand.Execute(null);
                await PumpAsync();
                Assert.Equal(RemoteNetwork.Tailscale, data.Settings.DeviceNetwork);
                Assert.Equal("Desktop", ListedName());
                Assert.True(settings.IsMobileTailscaleSelected);
                Assert.False(settings.RemoteAccessEnabled);
                Assert.False(data.Settings.HubDiscoverable);
                Assert.False(server.IsRunning);
                settings.TurnDevicesOffCommand.Execute(null);
                await PumpAsync();
                Assert.False(window.FindControl<HubSwitcher>("HubSwitcher")!.IsEffectivelyVisible);
                Assert.False(settings.ShowComputerAccess);
                Assert.Contains("selected", view.FindSettingsControl<Button>("DevicesOffButton")!.Classes);
                settings.SelectMobileDevTunnelCommand.Execute(null);
                Assert.True(settings.HubEnabled);
                Assert.True(settings.ShowViewerTunnelSignIn);
                Assert.False(server.IsRunning);

                // Restoring sharing doesn't give the local tunnel an address until hosting finishes.
                data.Settings.RemoteAccessEnabled = data.Settings.HubDiscoverable = true;
                settings.RefreshRemoteState(DateTimeOffset.UtcNow);
                await PumpAsync();
                Assert.Equal("Dev box", ListedName());
                settings.HubDiscoverable = false;
                await PumpAsync();
                Assert.True(settings.ShowViewerTunnelSignIn);
                Assert.Equal("Dev box", ListedName());
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task MobileSidebarItemMatchesTheMobileSettingsPage()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    IsOnboarded = true,
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false
                }
            };
            var viewModel = new MainViewModel(
                new DataStore(data),
                TestCopilot.Shared,
                new UpdateService(),
                startBackgroundJobs: false);
            var window = new MainWindow
            {
                DataContext = viewModel,
                Width = 1100,
                Height = 820
            };

            window.Show();
            try
            {
                viewModel.SelectedNavIndex = 7;
                await PumpAsync();

                var settingsSidebar = window.FindControl<Panel>("SidebarSettings")
                    ?? throw new InvalidOperationException("Settings sidebar was not found.");
                var sidebarList = settingsSidebar.GetVisualDescendants()
                    .OfType<ListBox>()
                    .Single();
                var labels = sidebarList.GetVisualDescendants()
                    .OfType<ListBoxItem>()
                    .Select(item => item.GetVisualDescendants()
                        .OfType<TextBlock>()
                        .First()
                        .Text)
                    .ToArray();

                // Rows follow the sidebar's order: Memories sits under Profile but has the last page index.
                Assert.Equal(
                    Enumerable.Range(0, viewModel.SettingsVM.Pages.Count)
                        .Select(row => viewModel.SettingsVM.Pages[SettingsViewModel.PageForSidebarPosition(row)]),
                    labels);

                viewModel.SettingsVM.SelectedPageIndex = 2;
                await PumpAsync();

                var settingsView = window.GetVisualDescendants()
                    .OfType<SettingsView>()
                    .Single();
                Assert.True(settingsView.FindSettingsControl<Control>("PageMobile")?.IsVisible);
                Assert.Null(settingsView.FindSettingsControl<Control>("PageGeneral"));
                Assert.Null(settingsView.FindSettingsControl<Control>("PageAppearance"));
                Assert.NotNull(settingsView.FindSettingsControl<Button>("MobileWebSetupButton"));
                Assert.NotNull(settingsView.FindSettingsControl<Button>("MobileAndroidSetupButton"));
                Assert.NotNull(settingsView.FindSettingsControl<Button>("MobileUseTailscaleButton"));
                Assert.NotNull(settingsView.FindSettingsControl<Button>("MobileUseDevTunnelButton"));
                Assert.NotNull(settingsView.FindSettingsControl<Button>("MobileUseLocalNetworkButton"));
                Assert.Null(settingsView.FindSettingsControl<ToggleSwitch>("RemoteInsecureLanToggle"));
                Assert.NotNull(settingsView.FindSettingsControl<QrCodeControl>("MobileSetupQrCode"));
            }
            finally
            {
                window.Close();
                viewModel.Dispose();
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(1100, 4, false)]
    [InlineData(800, 2, false)]
    [InlineData(1100, 4, true)]
    public async Task TransportChoicesStayPeersAndExplainAppCompatibility(
        int width, int expectedColumns, bool rightToLeft)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    IsOnboarded = true,
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false,
                    WindowWidth = width,
                    WindowHeight = 1000
                }
            };
            using var viewModel = new MainViewModel(
                new DataStore(data), TestCopilot.Shared, new UpdateService(),
                initializeCopilotOnStartup: false, startBackgroundJobs: false);
            viewModel.IsAgentDebugMapDismissed = true;
            var window = new MainWindow
            {
                DataContext = viewModel,
                Width = width,
                Height = 1000,
                FlowDirection = rightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight
            };
            window.Show();
            try
            {
                viewModel.SelectedNavIndex = 7;
                viewModel.SettingsVM.SelectedPageIndex = 2;
                viewModel.SettingsVM.RemoteAccessEnabled = true;
                viewModel.SettingsVM.IsMobileTailscaleAvailable = true;
                await PumpAsync();
                window.UpdateLayout();
                await PumpAsync();

                var view = window.GetVisualDescendants().OfType<SettingsView>().Single();
                var choices = view.FindSettingsControl<UniformGrid>("MobileTransportChoices")!;
                var buttons = choices.Children.OfType<Button>().ToArray();
                Assert.True(expectedColumns == choices.Columns,
                    $"Expected {expectedColumns} columns; window={window.Bounds}, " +
                    $"page={view.FindSettingsControl<Control>("PageMobile")!.Bounds}, choices={choices.Bounds}, " +
                    $"actualColumns={choices.Columns}.");
                Assert.Equal(
                    ["DevicesOffButton", "MobileUseTailscaleButton", "MobileUseDevTunnelButton", "MobileUseLocalNetworkButton"],
                    buttons.Select(button => Assert.IsType<string>(button.Name)).ToArray());
                Assert.All(buttons, button =>
                {
                    Assert.InRange(button.Bounds.Width, 100, 350);
                    Assert.InRange(button.Bounds.Height, 36, 48);
                    Assert.InRange(Math.Abs(buttons[0].Bounds.Width - button.Bounds.Width), 0, 1);
                });
                Assert.Equal(buttons[0].Bounds.Y, buttons[1].Bounds.Y);
                if (expectedColumns == 4)
                    Assert.Equal(buttons[0].Bounds.Y, buttons[3].Bounds.Y);
                else
                    Assert.True(buttons[1].Bounds.Bottom < buttons[2].Bounds.Top);

                var microsoft = buttons[2];
                var point = microsoft.TranslatePoint(
                    new Point(microsoft.Bounds.Width / 2, microsoft.Bounds.Height / 2), window)!.Value;
                var hit = window.InputHitTest(point);
                Assert.True(ReferenceEquals(hit, microsoft)
                    || hit is Visual visual && visual.GetVisualAncestors().Contains(microsoft),
                    $"Dev Tunnel at {point} hit {hit}.");
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                await PumpAsync();
                Assert.True(data.Settings.RemoteUseDevTunnel);
                Assert.False(data.Settings.RemoteAllowInsecureLan);
                Assert.Contains("selected", microsoft.Classes);

                Assert.False(view.FindSettingsControl<Button>("MobileAndroidSetupButton")!.IsEffectivelyVisible);
                Assert.False(view.FindSettingsControl<Button>("MobileDevTunnelRetryButton")!.IsVisible);
                Assert.False(view.FindSettingsControl<Expander>("PhoneNotificationsGroup")!.IsExpanded);
            }
            finally
            {
                window.Close();
                Loc.Load("en");
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InstallConfirmationIsReachableAndDismissalCancels(bool escape)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    IsOnboarded = true,
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false
                }
            };
            using var viewModel = new MainViewModel(
                new DataStore(data), TestCopilot.Shared, new UpdateService(),
                initializeCopilotOnStartup: false, startBackgroundJobs: false);
            var window = new MainWindow { DataContext = viewModel };
            window.Show();
            try
            {
                await PumpAsync();
                viewModel.SettingsVM.IsDevTunnelInstallDialogOpen = true;
                await PumpAsync();
                window.UpdateLayout();
                await PumpAsync();

                var dialog = window.FindControl<StrataDialog>("DevTunnelInstallDialog")!;
                var cancel = window.FindControl<Button>("DevTunnelInstallCancelButton")!;
                var install = window.FindControl<Button>("DevTunnelInstallContinueButton")!;
                Assert.True(dialog.IsDialogOpen);
                Assert.Equal(Loc.Get("Remote_DevTunnelInstallTitle"), dialog.Title);
                Assert.True(cancel.IsFocused);
                Assert.True(cancel.Bounds.Height >= 48);
                Assert.True(install.Bounds.Height >= 48);
                if (escape)
                {
                    window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
                }
                else
                {
                    var point = cancel.TranslatePoint(
                        new Point(cancel.Bounds.Width / 2, cancel.Bounds.Height / 2), window)!.Value;
                    var hit = window.InputHitTest(point);
                    Assert.True(ReferenceEquals(hit, cancel)
                        || hit is Visual visual && visual.GetVisualAncestors().Contains(cancel));
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                }
                await PumpAsync();
                Assert.False(viewModel.SettingsVM.IsDevTunnelInstallDialogOpen);
                Assert.False(dialog.IsDialogOpen);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task DevTunnelSetupShowsOnlyTheCurrentStepAndKeepsFallbacksCollapsed()
    {
        using var session = HeadlessTestSession.Start();
        var root = Path.Combine(Path.GetTempPath(), "LumiTunnelSetupUiTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        MobileOnboardingTests.WritePhoneAssets(root);
        var previousRoot = Environment.GetEnvironmentVariable("LUMI_REMOTE_WEB_ROOT");
        Environment.SetEnvironmentVariable("LUMI_REMOTE_WEB_ROOT", root);
        try
        {
            await session.Dispatch(() =>
            {
                Loc.Load("en");
                var data = new AppData
                {
                    Settings = new UserSettings
                    {
                        IsOnboarded = true,
                        AutoSaveChats = false,
                        EnableMemoryAutoSave = false,
                        RemoteAccessEnabled = true,
                        RemoteUseDevTunnel = true
                    }
                };
                var store = new DataStore(data);
                using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
                    initializeCopilotOnStartup: false, startBackgroundJobs: false);
                var server = new LumiRemoteServer(store, main);
                typeof(LumiRemoteServer).GetProperty(nameof(LumiRemoteServer.IsRunning))!.SetValue(server, true);
                var host = (RemoteDevTunnelHost)typeof(LumiRemoteServer)
                    .GetField("_devTunnel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .GetValue(server)!;
                var stateField = typeof(RemoteDevTunnelHost).GetField("_state",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                var settings = main.SettingsVM;
                settings.AttachRemoteServer(server);
                var window = new MainWindow { DataContext = main, Width = 1100, Height = 860 };
                window.Show();
                try
                {
                    main.SelectedNavIndex = 7;
                    settings.SelectedPageIndex = 2;
                    Dispatcher.UIThread.RunJobs();
                    var view = window.GetVisualDescendants().OfType<SettingsView>().Single();

                    void SetState(RemoteDevTunnelState state)
                    {
                        stateField.SetValue(host, state);
                        settings.RefreshRemoteState(DateTimeOffset.UtcNow);
                        window.UpdateLayout();
                        Dispatcher.UIThread.RunJobs();
                    }

                    SetState(new RemoteDevTunnelState(RequiresSignIn: true,
                        SetupMessage: Loc.Get("Remote_DevTunnelSignInRequired")));
                    Assert.Equal(RemoteNetwork.DevTunnel, settings.DeviceNetwork);
                    Assert.Same(settings, view.DataContext);
                    Assert.False(settings.IsMobileExperienceSectionVisible);
                    Assert.True(view.FindSettingsControl<Border>("MobileDevTunnelSetupCard")!.IsVisible);
                    var appChoices = view.FindSettingsControl<UniformGrid>("MobileAppChoices")!;
                    Assert.DoesNotContain(appChoices, window.GetVisualDescendants());
                    Assert.True(view.FindSettingsControl<Button>("MobileDevTunnelSignInButton")!.IsVisible);
                    Assert.False(view.FindSettingsControl<Expander>("MobileDevTunnelSignInHelp")!.IsExpanded);
                    Assert.True(settings.DevTunnelStatusText.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 12);

                    SetState(new RemoteDevTunnelState(RequiresSignInReset: true,
                        SetupMessage: Loc.Get("Remote_DevTunnelSignInResetRequired")));
                    var reset = view.FindSettingsControl<Button>("MobileDevTunnelResetSignInButton")!;
                    Assert.True(reset.IsVisible);
                    Assert.True(reset.IsEffectivelyEnabled);
                    Assert.Equal("Reset and sign in", reset.Content);
                    Assert.Equal(Loc.Get("Remote_DevTunnelSignInResetRequired"),
                        view.FindSettingsControl<TextBlock>("MobileDevTunnelStatus")!.Text);
                    Assert.False(view.FindSettingsControl<Button>("MobileDevTunnelRetryButton")!.IsVisible);
                    Assert.False(view.FindSettingsControl<Button>("MobileDevTunnelSignInButton")!.IsVisible);
                    Assert.False(view.FindSettingsControl<Expander>("MobileDevTunnelSignInHelp")!.IsVisible);

                    SetState(new RemoteDevTunnelState(IsStarting: true, IsSigningIn: true,
                        SetupMessage: Loc.Get("Remote_DevTunnelDesktopSigningIn")));
                    Assert.False(reset.IsVisible);
                    Assert.True(view.FindSettingsControl<ProgressBar>("MobileDevTunnelProgress")!.IsVisible);
                    Assert.True(view.FindSettingsControl<Button>("MobileDevTunnelCancelSetupButton")!.IsVisible);
                    Assert.False(view.FindSettingsControl<StackPanel>("MobileDevTunnelSignInPanel")!.IsVisible);
                    Assert.False(view.FindSettingsControl<Expander>("MobileDevTunnelSignInHelp")!.IsExpanded);

                    const string code = "TEST12345";
                    typeof(SettingsViewModel).GetField("_openedDevTunnelSignInCode",
                            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .SetValue(settings, code);
                    SetState(new RemoteDevTunnelState(IsStarting: true, IsSigningIn: true,
                        SignIn: new RemoteDevTunnelSignIn("https://login.microsoft.com/device", code),
                        SetupMessage: Loc.Get("Remote_DevTunnelSigningIn")));
                    Assert.True(view.FindSettingsControl<StackPanel>("MobileDevTunnelSignInPanel")!.IsVisible);
                    Assert.False(view.FindSettingsControl<Expander>("MobileDevTunnelSignInHelp")!.IsVisible);
                    Assert.Equal(code, view.FindSettingsControl<SelectableTextBlock>("MobileDevTunnelSignInCode")!.Text);

                    SetState(new RemoteDevTunnelState(Account: "fixture@example.test",
                        Origin: "https://bright-river-47653.uks1.devtunnels.ms"));
                    Assert.False(view.FindSettingsControl<Border>("MobileDevTunnelSetupCard")!.IsVisible);
                    Assert.True(settings.IsMobileExperienceSectionVisible);
                    Assert.True(settings.IsMobileSetupReady);
                    Assert.True(view.FindSettingsControl<Button>("MobileWebSetupButton")!.IsEffectivelyVisible);
                    Assert.False(view.FindSettingsControl<Button>("MobileAndroidSetupButton")!.IsEffectivelyVisible);
                    Assert.False(view.FindSettingsControl<Expander>("MobileDevTunnelPhoneTips")!.IsExpanded);
                    Assert.True(settings.MobileSetupInstructions.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 15);
                    Assert.True(settings.IsRemotePairing);
                    var scroller = view.FindControl<ScrollViewer>("MainScrollViewer")!;
                    var pairingText = view.FindSettingsControl<TextBlock>("RemotePairCodeText")!;
                    var pairingOrigin = pairingText.TranslatePoint(default, scroller)!.Value;
                    Assert.InRange(pairingOrigin.Y, 0, scroller.Bounds.Height);
                    Assert.True(pairingOrigin.Y + pairingText.Bounds.Height <= scroller.Bounds.Height + 1);
                    var setupUrl = settings.MobileSetupUrl;
                    data.Settings.HubEnabled = data.Settings.HubDiscoverable = true;
                    settings.RefreshRemoteState(DateTimeOffset.UtcNow);
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    var android = view.FindSettingsControl<Button>("MobileAndroidSetupButton")!;
                    Assert.True(android.IsEffectivelyVisible);
                    android.Command!.Execute(null);
                    window.UpdateLayout();
                    Assert.True(settings.RequiresAndroidQr);
                    Assert.False(pairingText.IsEffectivelyVisible);
                    Assert.Contains("/app/android.html?", settings.MobileSetupUrl);
                    Assert.DoesNotContain(RemoteProtocol.InvitationFragment, settings.MobileSetupUrl);
                    Assert.NotNull(server.PhoneInvitation);
                    Assert.Equal(settings.MobileSetupUrl + RemoteProtocol.InvitationFragment + server.PhoneInvitation,
                        settings.MobileSetupQrValue);
                    data.Settings.HubEnabled = data.Settings.HubDiscoverable = false;
                    settings.RemoteAccessEnabled = false;
                    Assert.False(settings.IsMobileSetupActive);
                    Assert.False(settings.IsMobileSetupReady);
                    Assert.Empty(settings.MobileSetupQrValue);
                    typeof(LumiRemoteServer).GetProperty(nameof(LumiRemoteServer.IsRunning))!.SetValue(server, true);
                    SetState(new RemoteDevTunnelState(IsStarting: true));
                    settings.RemoteAccessEnabled = true;
                    var computerCode = server.BeginComputerPairing();
                    SetState(new RemoteDevTunnelState(Account: "fixture@example.test",
                        Origin: "https://bright-river-47653.uks1.devtunnels.ms"));
                    Assert.True(settings.IsMobileSetupActive);
                    Assert.True(settings.IsMobileSetupReady);
                    Assert.True(settings.IsPairingComputer);
                    Assert.False(settings.IsRemotePairing);
                    Assert.Equal(computerCode, settings.RemotePairingCode);
                    Assert.False(settings.IsDevTunnelSetupVisible);
                    Assert.Equal(setupUrl, settings.MobileSetupQrValue);
                    Assert.Equal(setupUrl, view.FindSettingsControl<QrCodeControl>("MobileSetupQrCode")!.Value);

                    Environment.SetEnvironmentVariable("LUMI_REMOTE_WEB_ROOT", Path.Combine(root, "not-installed"));
                    var missingAssetsServer = new LumiRemoteServer(store, main);
                    try
                    {
                        typeof(LumiRemoteServer).GetProperty(nameof(LumiRemoteServer.IsRunning))!
                            .SetValue(missingAssetsServer, true);
                        var missingAssetsHost = typeof(LumiRemoteServer).GetField("_devTunnel",
                                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                            .GetValue(missingAssetsServer);
                        stateField.SetValue(missingAssetsHost, new RemoteDevTunnelState(
                            Account: "fixture@example.test", Origin: "https://bright-river-47653.uks1.devtunnels.ms"));
                        settings.AttachRemoteServer(missingAssetsServer);
                        window.UpdateLayout();
                        Dispatcher.UIThread.RunJobs();
                        Assert.False(settings.IsMobileSetupReady);
                        Assert.True(settings.IsDevTunnelSetupVisible);
                        Assert.Equal(Loc.Get("Status_Connected"), view.FindSettingsControl<TextBlock>("MobileDevTunnelSetupTitle")!.Text);
                        Assert.Equal(Loc.Get("Remote_WebAppUnavailable"), settings.DevTunnelStatusText);
                        Assert.Empty(settings.MobileSetupQrValue);
                    }
                    finally
                    {
                        missingAssetsServer.DisposeAsync().AsTask().GetAwaiter().GetResult();
                        Environment.SetEnvironmentVariable("LUMI_REMOTE_WEB_ROOT", root);
                    }
                }
                finally
                {
                    window.Close();
                    server.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
            }, CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LUMI_REMOTE_WEB_ROOT", previousRoot);
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task PumpAsync()
    {
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(20);
        Dispatcher.UIThread.RunJobs();
    }
}
