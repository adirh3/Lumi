#if WINDOWS
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Threading;
using Lumi.Views;
using StrataTheme.Animation;
using Xunit;

namespace Lumi.Tests;

[Collection(nameof(NativeWindowTestSession))]
public sealed class NativeWindowPlacementTests(NativeWindowTestSession session)
{
    [SkippableFact]
    public async Task MinimizingPausesOnlyThatWindowsWorkingIndicatorsUntilRestored()
    {
        Skip.IfNot(Environment.UserInteractive, "Requires an interactive Windows desktop.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await session.RunAsync(async () =>
        {
            var first = new Border();
            var second = new Border();
            LifecycleOpacityPulse.SetIsActive(first, true);
            LifecycleOpacityPulse.SetIsActive(second, true);
            var window = new TestWindow { Content = first, ShowActivated = false, Width = 300, Height = 140 };
            var other = new TestWindow { Content = second, ShowActivated = false, Width = 300, Height = 140 };
            try
            {
                window.Show();
                other.Show();
                await Settle();
                Assert.True(LifecycleOpacityPulse.IsRunning(first));
                window.WindowState = WindowState.Minimized;
                await Settle();
                Assert.True(LifecycleOpacityPulse.GetIsActive(first));
                Assert.False(LifecycleOpacityPulse.IsRunning(first));
                Assert.True(LifecycleOpacityPulse.IsRunning(second));
                window.WindowState = WindowState.Normal;
                await Settle();
                Assert.True(LifecycleOpacityPulse.IsRunning(first));
                window.Hide();
                Assert.False(LifecycleOpacityPulse.IsRunning(first));
                window.Show();
                await Settle();
                Assert.True(LifecycleOpacityPulse.IsRunning(first));
            }
            finally
            {
                window.Close();
                other.Close();
            }
        }, timeout.Token);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingAWindow_DisconnectsOnlyItsOwnAutomationChildren(bool sentClose)
    {
        Skip.IfNot(Environment.UserInteractive, "Requires an interactive Windows desktop.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await session.RunAsync(async () =>
        {
            var first = new Button { Name = "FirstAction", Content = "First" };
            var second = new Button { Name = "SecondAction", Content = "Second" };
            var closing = Open(first);
            var survivor = Open(second);
            try
            {
                await Settle();
                var a = closing.TryGetPlatformHandle()!.Handle;
                var b = survivor.TryGetPlatformHandle()!.Handle;
                var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                closing.Closed += (_, _) => closed.SetResult();
                await Task.Run(async () =>
                {
                    using var client = new FlaUI.UIA3.UIA3Automation();
                    var held = client.FromHandle(a).FindFirstDescendant(cf => cf.ByAutomationId("FirstAction"));
                    var other = client.FromHandle(b).FindFirstDescendant(cf => cf.ByAutomationId("SecondAction"));
                    Assert.NotNull(held);
                    Assert.NotNull(other);

                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        closing.Closing += Cancel;
                        closing.Close();
                        closing.Closing -= Cancel;
                        AutomationProperties.SetName(first, "Still open");
                    });
                    Assert.Equal("Still open", held.Name);
                    if (sentClose) SendMessageW(a, 0x0010, 0, 0); // WM_CLOSE from a different thread
                    else await Dispatcher.UIThread.InvokeAsync(closing.Close);
                    await closed.Task.WaitAsync(timeout.Token);
                    await Dispatcher.UIThread.InvokeAsync(() => AutomationProperties.SetName(second, "Survived"));
                    Assert.Equal("Survived", other.Name);
                    Assert.False(held.IsAvailable);
                }, timeout.Token);
            }
            finally
            {
                if (closing.IsVisible) closing.Close();
                survivor.Close();
            }
        }, timeout.Token);

        static void Cancel(object? sender, WindowClosingEventArgs e) => e.Cancel = true;
        static TestWindow Open(Button action)
        {
            var window = new TestWindow
            {
                Content = action, ShowActivated = false, ShowInTaskbar = false, Width = 300, Height = 140
            };
            window.Show();
            return window;
        }
    }

    [SkippableFact]
    public async Task FractionalScalingKeepsAFullyVisibleWindowSpanningRemainingDisplays()
    {
        Skip.IfNot(Environment.UserInteractive, "Requires an interactive Windows desktop.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await session.RunAsync(async () =>
        {
            var window = new Window { ShowActivated = false, ShowInTaskbar = false, Width = 640, Height = 480 };
            window.Show();
            try
            {
                var hwnd = window.TryGetPlatformHandle()!.Handle;
                // This height still rounds up by a pixel at 175%, and fits the smaller CI desktops.
                const int physicalHeight = 450;
                ChangeDpiWithoutMoving(hwnd, 168);
                await Settle();
                Assert.True(WindowChromeInterop.TryGetBounds(hwnd, out var frame, out var client));
                Assert.True(SetWindowPos(hwnd, 0, 0, 0, frame.Width, physicalHeight + frame.Height - client.Height, 0x16));
                await Settle();
                Assert.True(WindowChromeInterop.TryGetBounds(hwnd, out frame, out client));
                Assert.Equal(physicalHeight, client.Height);
                Assert.Equal(physicalHeight + 1, PixelSize.FromSize(window.ClientSize, window.DesktopScaling).Height);
                var seam = client.X + client.Width / 2;
                var left = new WindowDisplayLossRecovery.Display(1,
                    new PixelRect(client.X - 200, client.Y - 100, seam - client.X + 200, client.Height + 100), true);
                var right = new WindowDisplayLossRecovery.Display(2,
                    new PixelRect(seam, client.Y - 100, client.Right - seam + 200, client.Height + 100), false);
                var dock = right with { Handle = 3 };
                bool docked = true;
                using var recovery = new WindowDisplayLossRecovery(window,
                    () => docked ? [left, right, dock] : [left, right], () => docked ? dock.Handle : right.Handle);
                docked = false;
                recovery.DisplayConfigurationChanged();
                await Task.Delay(500, timeout.Token);
                await Settle();
                Assert.True(WindowChromeInterop.TryGetBounds(hwnd, out var actual, out _));
                Assert.Equal(frame, actual);
            }
            finally
            {
                window.Close();
            }
        }, timeout.Token);
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyAnInteractiveMoveCancelsPendingDisplayLossRecovery(bool userDragged)
    {
        Skip.IfNot(Environment.UserInteractive, "Requires an interactive Windows desktop.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await session.RunAsync(async () =>
        {
            var window = new Window { ShowActivated = false, ShowInTaskbar = false, Width = 480, Height = 320 };
            window.Show();
            try
            {
                var hwnd = window.TryGetPlatformHandle()!.Handle;
                Assert.True(GetWindowRect(hwnd, out var frame));
                var position = window.Position;
                var workArea = new PixelRect(frame.Left - 240, frame.Top - 100,
                    frame.Right - frame.Left + 120, frame.Bottom - frame.Top + 200);
                var remaining = new WindowDisplayLossRecovery.Display(1, workArea, true);
                var dock = remaining with { Handle = 2, IsPrimary = false };
                bool docked = true;
                using var recovery = new WindowDisplayLossRecovery(window,
                    () => docked ? [remaining, dock] : [remaining], () => docked ? dock.Handle : remaining.Handle);
                docked = false;
                recovery.DisplayConfigurationChanged();
                if (userDragged)
                    SendMessageWithRect(hwnd, 0x0216, 0, ref frame); // WM_MOVING

                await Task.Delay(500, timeout.Token);
                await Settle();
                if (userDragged)
                    Assert.Equal(position, window.Position);
                else
                    Assert.True(window.Position.X < position.X);
            }
            finally
            {
                window.Close();
            }
        }, timeout.Token);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownscalingWithoutResizingTheMaximizedFrameKeepsContentFillingTheClient(bool fractional)
    {
        Skip.IfNot(Environment.UserInteractive, "Requires an interactive Windows desktop.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await session.RunAsync(async () =>
        {
            var window = new TestWindow
            {
                ShowActivated = false, ShowInTaskbar = false,
                Width = 800, Height = 560, Content = new Border(),
                Template = new FuncControlTemplate<Window>((owner, _) => new ContentPresenter { Content = owner.Content })
            };
            WindowChromeInterop.EnableNativeMinMaxAnimations(window);
            window.ExtendClientAreaToDecorationsHint = true;
            window.Show();
            var other = new Window { ShowActivated = false, ShowInTaskbar = false, Width = 120, Height = 80 };
            try
            {
                window.WindowState = WindowState.Maximized;
                await Settle();
                var hwnd = window.TryGetPlatformHandle()!.Handle;
                var nativeDpi = GetDpiForWindow(hwnd);
                Assert.NotEqual(0u, nativeDpi);

                ChangeDpiWithoutMoving(hwnd, fractional ? 384u : nativeDpi * 2);
                await Settle();
                // Establish the last WM_SIZE at the old DPI. Windows can subsequently deliver
                // WM_DPICHANGED with no further resize if the native frame already fits.
                Assert.True(GetClientRect(hwnd, out var previous));
                SendMessageW(hwnd, WM_SIZE, SIZE_MAXIMIZED, (previous.Bottom << 16) | previous.Right);
                await Settle();
                AssertFillsClient(window, hwnd);

                var dpi = fractional ? await PrepareFractionalDpiAsync(hwnd) : nativeDpi;
                Assert.True(GetWindowRect(hwnd, out var frame));
                other.Show();
                var otherHwnd = other.TryGetPlatformHandle()!.Handle;
                Assert.True(SetWindowPos(otherHwnd, 0, 0, 0, 0, 0, 0x13)); // Top, without activation, movement or resize.
                if (GetForegroundWindow() == hwnd)
                    other.Activate();
                await Settle();
                Assert.True(IsAbove(otherHwnd, hwnd));
                var activeWindow = GetForegroundWindow();
                Assert.NotEqual(hwnd, activeWindow);
                var restoreBounds = NormalPlacement(hwnd);
                ChangeDpiWithoutMoving(hwnd, dpi);
                var restoreAfterNativeDpi = NormalPlacement(hwnd);
                await Settle();
                Assert.Equal(dpi / 96d, window.RenderScaling);
                Assert.Equal(WindowState.Maximized, window.WindowState);
                Assert.True(GetWindowRect(hwnd, out var after));
                Assert.Equal(frame, after);
                AssertFillsClient(window, hwnd);
                Assert.True(restoreBounds.Equals(NormalPlacement(hwnd)),
                    $"Restore bounds before DPI: {restoreBounds}, after native DPI processing: {restoreAfterNativeDpi}, after layout: {NormalPlacement(hwnd)}.");
                Assert.True(IsAbove(otherHwnd, hwnd), "Refreshing the client raised a background window.");
                Assert.Equal(activeWindow, GetForegroundWindow());
            }
            finally
            {
                other.Close();
                window.Close();
            }
        }, timeout.Token);
    }

    private sealed class TestWindow : DpiAwareWindow;

    private const uint WM_SIZE = 0x0005;
    private const int SIZE_MAXIMIZED = 2;

    private static async Task<uint> PrepareFractionalDpiAsync(nint hwnd)
    {
        Assert.True(GetClientRect(hwnd, out var client));
        var dpi = Enumerable.Range(120, 144)
            .OrderBy(dpi => Math.Abs(dpi - 168))
            .Select(dpi => (uint)dpi)
            .FirstOrDefault(dpi => LosesPixel(client.Right, dpi) || LosesPixel(client.Bottom, dpi));
        if (dpi == 0)
        {
            dpi = 168;
            var width = Enumerable.Range(1, client.Right - 1).Last(width => LosesPixel(width, dpi));
            Assert.True(GetWindowRect(hwnd, out var frame));
            // Only when needed, shrink the maximized frame without the WM_WINDOWPOSCHANGING size clamp.
            const uint keepPlacementWithoutSizeClamp = 0x0416;
            Assert.True(SetWindowPos(hwnd, 0, 0, 0, frame.Right - frame.Left + width - client.Right,
                frame.Bottom - frame.Top, keepPlacementWithoutSizeClamp));
            await Settle();
            Assert.True(GetClientRect(hwnd, out client));
            Assert.Equal(width, client.Right);
        }

        Assert.True(LosesPixel(client.Right, dpi) || LosesPixel(client.Bottom, dpi),
            $"Expected the uncorrected conversion at {dpi} DPI to truncate a pixel from {client}.");
        return dpi;

        static bool LosesPixel(int pixels, uint dpi)
        {
            var scale = dpi / 96d;
            return (int)(pixels / scale * scale) < pixels;
        }
    }

    private static async Task Settle() =>
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);

    private static void AssertFillsClient(Window window, nint hwnd)
    {
        Assert.True(GetClientRect(hwnd, out var native));
        foreach (var size in new[] { window.ClientSize, ((Control)window.Content!).Bounds.Size })
        {
            Assert.Equal(native.Right, (int)Math.Round(size.Width * window.RenderScaling));
            Assert.Equal(native.Bottom, (int)Math.Round(size.Height * window.RenderScaling));
        }
    }

    private static void ChangeDpiWithoutMoving(nint hwnd, uint dpi)
    {
        Assert.True(GetWindowRect(hwnd, out var current));
        SendMessageWithRect(hwnd, 0x02E0, (nint)(dpi << 16 | dpi), ref current);
    }

    private static bool IsAbove(nint other, nint hwnd)
    {
        for (var next = other; next != 0; next = GetWindow(next, 2)) // GW_HWNDNEXT
            if (next == hwnd)
                return true;
        return false;
    }

    private static Rect NormalPlacement(nint hwnd)
    {
        var placement = new Placement { Length = (uint)Marshal.SizeOf<Placement>() };
        Assert.True(GetWindowPlacement(hwnd, ref placement));
        return placement.Normal;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
        public override readonly string ToString() => $"{Left},{Top}..{Right},{Bottom}";
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Placement
    {
        public uint Length, Flags, ShowCommand;
        public int MinX, MinY, MaxX, MaxY;
        public Rect Normal;
    }

    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, uint command);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(nint hwnd, ref Placement placement);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint SendMessageW(nint hwnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessageWithRect(nint hwnd, uint msg, nint wParam, ref Rect rect);
}
#endif
