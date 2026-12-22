using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using Lumi.Views;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class UiScaleShortcutTests
{
    [Fact]
    public async Task CommandPlusAndMinus_AdjustScaleWhileScaleSliderIsFocused()
    {
        using var session = HeadlessTestSession.Start();

        bool sliderFocused = false;
        bool scaleControlBelowDescription = false;
        int scaleAfterPlus = 0;
        int scaleAfterMinus = 0;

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
                    UiScalePercent = 100,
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
                Height = 820,
            };

            window.Show();
            try
            {
                viewModel.SelectedNavIndex = 7;
                viewModel.SettingsVM.SelectedPageIndex = 3;
                await PumpAsync();

                var slider = window.GetVisualDescendants()
                    .OfType<Slider>()
                    .Single(control => control.Maximum == UiScaleService.MaximumLevelIndex);
                slider.Focus();
                await PumpAsync();
                sliderFocused = slider.IsFocused;
                var commandModifier = OperatingSystem.IsMacOS()
                    ? RawInputModifiers.Meta
                    : RawInputModifiers.Control;

                PressKey(
                    window,
                    PhysicalKey.Equal,
                    commandModifier | RawInputModifiers.Shift);
                await PumpAsync();
                scaleAfterPlus = viewModel.SettingsVM.UiScalePercent;

                PressKey(window, PhysicalKey.Minus, commandModifier);
                await PumpAsync();
                scaleAfterMinus = viewModel.SettingsVM.UiScalePercent;

                viewModel.SettingsVM.UiScalePercent = 125;
                await PumpAsync();

                var scaleSetting = window.GetVisualDescendants()
                    .OfType<StrataSetting>()
                    .Single(control => control.Header == Loc.Setting_FontSize);
                var description = scaleSetting.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Single(control => control.Name == "PART_Description");
                var descriptionBottom = description.TranslatePoint(
                    new Point(0, description.Bounds.Height),
                    window);
                var sliderTop = slider.TranslatePoint(new Point(0, 0), window);
                scaleControlBelowDescription =
                    descriptionBottom is { } bottom
                    && sliderTop is { } top
                    && top.Y >= bottom.Y;
            }
            finally
            {
                window.Close();
                viewModel.Dispose();
            }
        }, CancellationToken.None);

        Assert.True(sliderFocused);
        Assert.Equal(110, scaleAfterPlus);
        Assert.Equal(100, scaleAfterMinus);
        Assert.True(scaleControlBelowDescription);
    }

    [Fact]
    public async Task CommandWheel_AdjustsScaleInsteadOfScrolling()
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
                    UiScalePercent = 100,
                }
            };
            var viewModel = new MainViewModel(
                new DataStore(data),
                TestCopilot.Shared,
                new UpdateService(),
                startBackgroundJobs: false);
            var window = new MainWindow { DataContext = viewModel, Width = 1100, Height = 820 };
            window.Show();
            try
            {
                viewModel.SelectedNavIndex = 7;
                viewModel.SettingsVM.SelectedPageIndex = 3;
                await PumpAsync();
                var page = window.GetVisualDescendants().OfType<Slider>()
                    .Single(control => control.Name == "UiScaleSlider").FindAncestorOfType<ScrollViewer>()!;
                var over = page.TranslatePoint(new Point(page.Bounds.Width / 2, page.Bounds.Height / 2), window)!.Value;
                var command = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;

                window.MouseWheel(over, new Vector(0, -1), command);
                await PumpAsync();
                Assert.Equal(90, viewModel.SettingsVM.UiScalePercent);
                Assert.Equal(90, data.Settings.UiScalePercent);
                Assert.Equal(0, page.Offset.Y);

                window.MouseWheel(over, new Vector(0, -1), RawInputModifiers.None);
                await PumpAsync();
                Assert.Equal(90, viewModel.SettingsVM.UiScalePercent);
                Assert.True(page.Offset.Y > 0);
            }
            finally
            {
                viewModel.SettingsVM.UiScalePercent = 100;
                window.Close();
                viewModel.Dispose();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task CommandWheel_AddsUpATouchpad_AndLeavesCoastingScrollsAndDiagramsAlone()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var text = new Border { Height = 4000 };
            var scroller = new ScrollViewer { Height = 200, Content = text };
            var diagram = new StrataMermaid { Source = "flowchart LR\n  A[Start] --> B[End]", Height = 260 };
            var window = new WheelWindow
            {
                Width = 640, Height = 520,
                Content = new StackPanel { Children = { scroller, diagram } }
            };
            window.Show();
            try
            {
                await PumpAsync();
                var command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;

                // A touchpad's small turns make one level together, and never scroll.
                foreach (var at in new ulong[] { 1000, 1015, 1030, 1045 })
                    Turn(text, -0.3, command, at);
                Assert.Equal(-1, window.Levels);
                Assert.Equal(0, scroller.Offset.Y);

                // A scroll still coasting when Ctrl goes down keeps scrolling; once it has stopped, Ctrl scales again.
                Turn(text, -1, KeyModifiers.None, 2000);
                Turn(text, -1, command, 2020);
                Turn(text, -1, command, 2040);
                Assert.Equal(-1, window.Levels);
                Assert.Equal(150, scroller.Offset.Y);
                Turn(text, 2, command, 2200);
                Assert.Equal(1, window.Levels);
                Assert.Equal(150, scroller.Offset.Y);

                // A diagram under the pointer zooms itself.
                var canvas = diagram.GetVisualDescendants().OfType<Control>().Single(control => control.GetType().Name == "MermaidCanvas");
                Assert.True(Turn(canvas, 1, command, 3000).Handled);
                Assert.Equal(1, window.Levels);
            }
            finally { window.Close(); }

            PointerWheelEventArgs Turn(Control target, double delta, KeyModifiers modifiers, ulong at)
            {
                var turn = new PointerWheelEventArgs(target, new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true),
                    window, default, at, new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other),
                    modifiers, new Vector(0, delta)) { RoutedEvent = InputElement.PointerWheelChangedEvent };
                target.RaiseEvent(turn);
                return turn;
            }
        }, CancellationToken.None);
    }

    private sealed class WheelWindow : DpiAwareWindow
    {
        public int Levels { get; private set; }

        protected override bool AdjustUiScale(int delta)
        {
            Levels += delta;
            return true;
        }
    }

    [Fact]
    public async Task UiScaleSlider_AppliesPreviewOnlyAfterPointerRelease()
    {
        using var session = HeadlessTestSession.Start();

        int scaleWhilePointerIsDown = 0;
        int persistedScaleWhilePointerIsDown = 0;
        string? previewTextWhilePointerIsDown = null;
        int scaleAfterPointerRelease = 0;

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
                    UiScalePercent = 100,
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
                Height = 820,
            };

            window.Show();
            try
            {
                viewModel.SelectedNavIndex = 7;
                viewModel.SettingsVM.SelectedPageIndex = 3;
                await PumpAsync();

                var slider = window.GetVisualDescendants()
                    .OfType<Slider>()
                    .Single(control => control.Name == "UiScaleSlider");
                slider.BringIntoView();
                await PumpAsync();
                var valueText = window.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Single(control => control.Name == "UiScaleValueText");
                var thumb = slider.GetVisualDescendants().OfType<Thumb>().Single();
                var thumbTopLeft = thumb.TranslatePoint(default, window)
                    ?? throw new InvalidOperationException("Scale slider thumb is not attached.");
                var thumbCenter = thumbTopLeft + new Point(thumb.Bounds.Width / 2, thumb.Bounds.Height / 2);

                window.MouseDown(thumbCenter, MouseButton.Left, RawInputModifiers.None);
                slider.SetCurrentValue(
                    RangeBase.ValueProperty,
                    (double)UiScaleService.GetLevelIndex(150));
                await PumpAsync();

                scaleWhilePointerIsDown = viewModel.SettingsVM.UiScalePercent;
                persistedScaleWhilePointerIsDown = data.Settings.UiScalePercent;
                previewTextWhilePointerIsDown = valueText.Text;

                thumbTopLeft = thumb.TranslatePoint(default, window)
                    ?? throw new InvalidOperationException("Scale slider thumb is not attached.");
                thumbCenter = thumbTopLeft + new Point(thumb.Bounds.Width / 2, thumb.Bounds.Height / 2);
                window.MouseUp(thumbCenter, MouseButton.Left, RawInputModifiers.None);
                await PumpAsync();

                scaleAfterPointerRelease = viewModel.SettingsVM.UiScalePercent;
            }
            finally
            {
                viewModel.SettingsVM.UiScalePercent = 100;
                window.Close();
                viewModel.Dispose();
            }
        }, CancellationToken.None);

        Assert.Equal(100, scaleWhilePointerIsDown);
        Assert.Equal(100, persistedScaleWhilePointerIsDown);
        Assert.Equal("150%", previewTextWhilePointerIsDown);
        Assert.Equal(150, scaleAfterPointerRelease);
    }

    [Fact]
    public async Task BrowserNativeLayoutUsesTheTransformedUiScale()
    {
        using var session = HeadlessTestSession.Start();
        var results = new (double ExpectedScale, double RasterizationScale, double WidthScale)[2];

        await session.Dispatch(async () =>
        {
            var scales = new[] { 1.25, 5.0 };
            for (var i = 0; i < scales.Length; i++)
            {
                var scale = scales[i];
                var browser = new BrowserView
                {
                    Width = 400,
                    Height = 300,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
                };
                var scaledRoot = new LayoutTransformControl
                {
                    LayoutTransform = new ScaleTransform(scale, scale),
                    Child = browser,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
                };
                var window = new Window
                {
                    Width = 2400,
                    Height = 1800,
                    Content = scaledRoot,
                };

                window.Show();
                try
                {
                    await PumpAsync();
                    var topLevel = TopLevel.GetTopLevel(browser);
                    Assert.NotNull(topLevel);

                    var layout = browser.CalculateNativeWebViewLayout(topLevel!);
                    Assert.NotNull(layout);

                    var urlBar = browser.FindControl<Border>("UrlBar");
                    Assert.NotNull(urlBar);
                    var barBottom = urlBar.TranslatePoint(new Point(0, urlBar.Bounds.Height), topLevel!);
                    var viewportBottom = browser.TranslatePoint(new Point(0, browser.Bounds.Height), topLevel!);
                    Assert.NotNull(barBottom);
                    Assert.NotNull(viewportBottom);
                    Assert.Equal((int)Math.Floor(barBottom.Value.Y * topLevel!.RenderScaling), layout.Value.Y);
                    Assert.Equal((int)Math.Ceiling(viewportBottom.Value.Y * topLevel.RenderScaling),
                        layout.Value.Y + layout.Value.Height);

                    results[i] = (
                        scale,
                        layout.Value.RasterizationScale / topLevel!.RenderScaling,
                        layout.Value.Width / (browser.Bounds.Width * topLevel.RenderScaling));
                }
                finally
                {
                    window.Close();
                }
            }
        }, CancellationToken.None);

        foreach (var result in results)
        {
            Assert.Equal(result.ExpectedScale, result.RasterizationScale, 3);
            Assert.Equal(result.ExpectedScale, result.WidthScale, 2);
        }
    }

    private static void PressKey(Window window, PhysicalKey key, RawInputModifiers modifiers)
    {
        window.KeyPressQwerty(key, modifiers);
        window.KeyReleaseQwerty(key, modifiers);
    }

    private static async Task PumpAsync()
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Input);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }
}
