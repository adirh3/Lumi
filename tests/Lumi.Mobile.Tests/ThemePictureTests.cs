using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Lumi.Mobile.Views;
using Xunit;

namespace Lumi.Mobile.Tests;

/// <summary>A theme's tile shows a chat in that theme, whatever theme the phone is in now, in the accent chosen.</summary>
[Collection("Headless mobile UI")]
public sealed class ThemePictureTests
{
    private static readonly Color LightCanvas = Color.Parse("#F5F5F7");
    private static readonly Color DarkCanvas = Color.Parse("#18181B");

    [Fact]
    public Task APictureKeepsItsOwnLookAndTakesTheAccent() => RunAsync(() =>
    {
        var picture = new ThemePicture { Look = ThemePictureLook.Light, MessageBrush = Brushes.Red, SendBrush = Brushes.Lime };
        var window = new Window
        {
            Width = 100, Height = 96, Content = picture, RequestedThemeVariant = ThemeVariant.Dark, Background = Brushes.Blue
        };
        window.Show();
        try
        {
            var light = Pixels(window);
            Assert.Equal((LightCanvas, LightCanvas), (light(2, 2), light(97, 93)));
            // Your message is at the far side, with a little of the canvas showing through.
            Assert.True(light(71, 31) is { R: > 240, G: < 50, B: < 50 });
            Assert.Equal(LightCanvas, light(29, 31));
            Assert.Equal(Colors.Lime, light(84, 80));

            window.RequestedThemeVariant = ThemeVariant.Light;
            picture.Look = ThemePictureLook.Dark;
            picture.MessageBrush = Brushes.Lime;
            var dark = Pixels(window);
            Assert.Equal((DarkCanvas, DarkCanvas), (dark(2, 2), dark(97, 93)));
            Assert.True(dark(71, 31) is { R: < 50, G: > 200, B: < 50 });

            picture.Look = ThemePictureLook.System;
            var both = Pixels(window);
            Assert.Equal((LightCanvas, DarkCanvas), (both(2, 2), both(97, 93)));

            window.FlowDirection = FlowDirection.RightToLeft;
            var mirrored = Pixels(window);
            Assert.Equal((LightCanvas, DarkCanvas), (mirrored(97, 2), mirrored(2, 93)));
            Assert.True(mirrored(29, 31) is { R: < 50, G: > 200, B: < 50 });
        }
        finally
        {
            window.Close();
        }
    });

    private static Func<int, int, Color> Pixels(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame()!;
        using var buffer = frame.Lock();
        var pixels = new byte[buffer.RowBytes * buffer.Size.Height];
        Marshal.Copy(buffer.Address, pixels, 0, pixels.Length);
        var row = buffer.RowBytes;
        return (x, y) => new Color(255, pixels[y * row + x * 4], pixels[y * row + x * 4 + 1], pixels[y * row + x * 4 + 2]);
    }

    private static async Task RunAsync(Action test)
    {
        using var session = HeadlessMobileSession.Start(typeof(MobileMotionRenderApp));
        ExceptionDispatchInfo? failure = null;
        await session.Dispatch(() =>
        {
            try { test(); }
            catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
            return Task.CompletedTask;
        }, CancellationToken.None);
        failure?.Throw();
    }
}
