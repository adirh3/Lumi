#if !LUMI_MOBILE_SMOOTHNESS
#error UI work tests require -p:LumiMobileSmoothness=true for the in-memory PC.
#endif
using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Mobile.Localization;
using Lumi.Mobile.Services;
using Lumi.Mobile.Smoothness;
using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Views;
using Lumi.Tests.UiWork;
using Xunit;
using Xunit.Abstractions;

namespace Lumi.Mobile.Tests;

[Collection("Headless mobile UI")]
[Trait("Category", "UiWork")]
public sealed class MobileUiWorkTests(ITestOutputHelper output)
{
    [Fact]
    public Task SettingsOverview() => Run((shell, window) =>
    {
        shell.ShowPageCommand.Execute("Settings");
        var meter = new UiWorkMeter();
        MobileSettingsView view;
        using (meter)
        {
            view = new MobileSettingsView();
            view.EnsureInitialized();
            view.DataContext = shell;
            window.Content = view;
            Pump(window);
        }
        Assert.True(Reachable(window, Named<Button>(view, "SettingsAppearanceRow"), out _));
        var detail = view.FindControl<ContentControl>("SettingsDetailIsland")!;
        Assert.False(detail.IsVisible);
        var sample = meter.Snapshot("mobile-settings");
        sample.Counts.Add("hiddenControls", detail.GetLogicalDescendants().OfType<Control>().Count());
        UiWorkSample.Verify(output, sample);
        return Task.CompletedTask;
    });

    [Fact]
    public Task OpenAndReopenAppearance() => Run(async (shell, window) =>
    {
        shell.ShowStartupSurface();
        var root = new MobileShellView { DataContext = shell };
        window.Content = root;
        await shell.StartAsync();
        await Until(window, () => shell.IsConnected && shell.IsHostReady && shell.ChatList.Groups.Count > 0 &&
            shell.IsDrawerPresented && !shell.IsDrawerMoving, "populated drawer");
        var drawer = Named<MobileDrawerView>(root, "DrawerContent");
        var page = Named<MobileSettingsView>(root, "SettingsPage");
        var enter = await Tap("mobile-enter", window, drawer, "PlacesSettingsButton", SettingsReady);
        var first = await Tap("mobile-appearance", window, page, "SettingsAppearanceRow", AppearanceReady);
        var light = Named<Button>(page, "ThemeLightButton");
        var back = await Tap("mobile-back", window, page, "SettingsBackButton", SettingsReady, retained: true);
        var repeat = await Tap("mobile-repeat", window, page, "SettingsAppearanceRow", AppearanceReady, retained: true);
        Assert.Same(page, Named<MobileSettingsView>(root, "SettingsPage"));
        Assert.Same(light, Named<Button>(page, "ThemeLightButton"));
        UiWorkSample.Verify(output, enter, first, back, repeat);

        // Include deferred work up to the usable destination, but not the previous page's glide in the next tap.
        bool SettingsReady() => shell.IsSettingsPage && !shell.ShowSettingsDetail && !shell.IsDrawerPresented &&
            !shell.IsDrawerMoving && root.GetVisualDescendants().OfType<PlacesBarView>().All(p => !p.IsGliding) &&
            CanTap("SettingsAppearanceRow");
        bool AppearanceReady() => shell.IsAppearanceSectionVisible && CanTap("ThemeLightButton");
        bool CanTap(string name) => page.GetVisualDescendants().OfType<Button>()
            .Any(b => b.Name == name && Reachable(window, b, out _));
    });

    [Fact]
    public Task DrawerVirtualizesBothEnds() => Run((shell, window) =>
    {
        const int size = 120;
        shell.ChatList.Apply(MobileSmoothnessFixture.ChatPage(0, size));
        var drawer = new MobileDrawerView { DataContext = shell };
        window.Content = drawer;
        Pump(window);
        var history = Named<ItemsControl>(drawer, "DrawerChatGroups");
        var scroll = Named<ScrollViewer>(drawer, "DrawerScroll");
        var list = Assert.Single(history.GetVisualDescendants().OfType<ListBox>(), l => l.ItemCount == size);
        var top = list.GetRealizedContainers().Count();
        Assert.NotNull(list.ContainerFromIndex(0));
        Assert.True(scroll.Extent.Height > scroll.Viewport.Height && scroll.Viewport.Height > 0);
        scroll.Offset = new Vector(0, scroll.Extent.Height);
        Pump(window);
        Assert.True(scroll.Offset.Y > 0);
        Assert.NotNull(list.ContainerFromIndex(size - 1));
        UiWorkSample.Verify(output, new UiWorkSample("mobile-drawer", new()
        {
            ["rowsAtTop"] = top,
            ["rowsAtBottom"] = list.GetRealizedContainers().Count()
        }, new { Size = size, Panel = list.ItemsPanelRoot?.GetType().Name }));
        return Task.CompletedTask;
    });

    [Fact]
    public Task AnInactiveClassCanActivateWithoutRediscoveringSelectors() => Run((_, window) =>
    {
        var rule = new Style(s => s.OfType<Border>().Class("ready")) { Setters = { new Setter(Control.TagProperty, "ok") } };
        var child = new Border();
        using var meter = new UiWorkMeter();
        window.Content = new Panel { Styles = { rule }, Children = { child } };
        Pump(window);
        Assert.Null(child.Tag);
        Assert.True(meter.ObservedInactiveOnly(rule));
        var counts = meter.CountsFor(rule);
        Assert.Equal(1, counts.Conditional);
        Assert.Equal(counts.Checks - 1, counts.Rejected);
        var before = meter.Checks;
        child.Classes.Add("ready");
        Assert.Equal("ok", child.Tag);
        child.Classes.Remove("ready");
        Assert.Null(child.Tag);
        Assert.False(meter.ObservedInactiveOnly(rule));
        UiWorkSample.Verify(output, new UiWorkSample("mobile-activation", new() { ["additionalChecks"] = meter.Checks - before }));
        return Task.CompletedTask;
    });

    private static T Named<T>(Control root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    private static void Pump(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static async Task Until(Window window, Func<bool> ready, string stage)
    {
        var clock = Stopwatch.StartNew();
        do
        {
            Pump(window);
            if (ready())
                return;
            await Task.Delay(16);
        } while (clock.Elapsed < TimeSpan.FromSeconds(15));
        Assert.Fail("UI did not reach " + stage);
    }

    private static bool Reachable(Window window, Button button, out Point position)
    {
        position = default;
        if (!button.IsEffectivelyVisible || !button.IsEffectivelyEnabled || !button.IsArrangeValid ||
            button.Bounds.Width <= 0 || button.Bounds.Height <= 0 ||
            button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window) is not { } center)
            return false;
        position = center;
        return window.InputHitTest(center) is Visual hit && (hit == button || button.IsVisualAncestorOf(hit));
    }

    private static async Task<UiWorkSample> Tap(string scenario, Window window, Control parent, string name,
        Func<bool> arrived, bool retained = false)
    {
        var button = Named<Button>(parent, name);
        Point point = default;
        await Until(window, () => Reachable(window, button, out point), "hit-testable " + name);
        Assert.False(arrived(), "Destination already active before tapping " + name);
        var meter = new UiWorkMeter();
        using (meter)
        {
            using var touch = window.TouchBegin(point);
            Assert.True(button.IsPressed, name + " missed press");
            window.TouchEnd(touch, point);
            await Until(window, arrived, "destination of " + name);
        }
        return meter.Snapshot(scenario, retained);
    }

    private static async Task Run(Func<MobileShellViewModel, Window, Task> test)
    {
        UiWorkSample.RequireSourceInfo(typeof(App).Assembly);
        using var session = HeadlessMobileSession.Start(typeof(MobileMotionRenderApp));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        ExceptionDispatchInfo? failure = null;
        var complete = false;
        await session.Dispatch(async () =>
        {
            var reduced = MobilePlatformServices.IsMotionReduced;
            try
            {
                MobilePlatformServices.IsMotionReduced = () => true;
                CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
                ChatSessionStrings.Load("en");
                await using var shell = MobileSmoothnessFixture.CreateShell();
                App.ApplyAppearance(Application.Current!, shell);
                Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
                var window = new Window { Width = 390, Height = 844 };
                try
                {
                    window.Show();
                    Pump(window);
                    await test(shell, window);
                    complete = true;
                }
                finally { window.Close(); }
            }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
            finally { MobilePlatformServices.IsMotionReduced = reduced; }
        }, timeout.Token);
        failure?.Throw();
        Assert.True(complete, "Headless dispatch did not finish.");
    }
}
