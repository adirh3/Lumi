using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Themes.Simple;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Lumi.Mobile.Tests;

/// <summary>Strata draws an icon as one part, where Avalonia's own template takes four.</summary>
[Collection("Headless mobile UI")]
public sealed class PathIconTests
{
    // Square, wide, tall, and beside the origin with edges between pixels.
    private static readonly string[] Shapes =
    [
        "M12 2a10 10 0 1 0 0 20 10 10 0 0 0 0-20zm1 5v5.6l4.2 2.5-.8 1.3L11.5 13V7H13z",
        "M8.59 16.59 13.17 12 8.59 7.41 10 6l6 6-6 6z",
        "M3 10.5h18v3H3z",
        "M16.3 4.2l1.9 1.9L9.1 15.2l-5.35-5.35 1.9-1.9L9.1 11.4zM2.25 19.35h20.4v1.3H2.25z",
        "M7 5h2.4L15.4 12l-6 7H7l6-7z"
    ];

    [Theory]
    [InlineData(1)]
    [InlineData(1.5)]
    [InlineData(1.75)]
    [InlineData(2.625)]
    public Task AnIconLooksAsWithAvaloniasOwnTemplate(double scaling) => Run(() =>
    {
        Assert.True(new SimpleTheme().TryGetResource(typeof(PathIcon), null, out var stock));
        var (expected, before) = Draw((ControlTheme)stock!, scaling);
        var (actual, after) = Draw(null, scaling);

        Assert.Equal(before.Select(icon => (icon.Bounds, icon.DesiredSize)), after.Select(icon => (icon.Bounds, icon.DesiredSize)));
        Assert.Contains(expected, value => value is > 40 and < 215);
        Assert.Equal(expected.Length, actual.Length);
        for (var index = 0; index < expected.Length; index++)
        {
            // Skia softens an edge in steps of a sixteenth, and one step may fall the other way.
            Assert.True(Math.Abs(expected[index] - actual[index]) <= 16,
                $"byte {index}: {expected[index]} with Avalonia's template, {actual[index]} with Strata's");
        }
    });

    [Fact]
    public Task AnIconIsOnePartThatFollowsItsShapeAndColor() => Run(() =>
    {
        var icon = new PathIcon { Width = 24, Height = 24, Data = Geometry.Parse(Shapes[2]), Foreground = Brushes.Red };
        var window = new Window { Width = 100, Height = 100, Background = Brushes.White, Content = icon };
        window.Show();
        try
        {
            Assert.Equal(new Color(255, 255, 0, 0), At(window, 50, 50));
            Assert.Equal(Colors.White, At(window, 50, 41));
            Assert.Single(icon.GetVisualDescendants());
            // The whole square is the icon, for a pointer too.
            Assert.Same(icon, (window.InputHitTest(new Point(40, 40)) as Visual)?.FindAncestorOfType<PathIcon>());

            icon.Foreground = Brushes.Blue;
            Assert.Equal(new Color(255, 0, 0, 255), At(window, 50, 50));

            icon.Data = Geometry.Parse("M0 0h24v24H0z");
            Assert.Equal(new Color(255, 0, 0, 255), At(window, 50, 41));

            icon.Data = null;
            Assert.Equal(Colors.White, At(window, 50, 50));
        }
        finally
        {
            window.Close();
        }
    });

    /// <summary>Icons of every shape and size, some mirrored, some turned away, and some as large as their cell.</summary>
    private static (byte[] Pixels, List<PathIcon> Icons) Draw(ControlTheme? theme, double scaling)
    {
        var icons = new List<PathIcon>();
        var page = new WrapPanel();
        foreach (var direction in new[] { FlowDirection.LeftToRight, FlowDirection.RightToLeft })
        foreach (var data in Shapes)
        foreach (var size in new[] { 9, 11, 12.5, 14, 16, 18, 20, 24, double.NaN })
        {
            var icon = new PathIcon { Data = Geometry.Parse(data), Foreground = Brushes.Black, Width = size, Height = size };
            if (theme is not null)
                icon.Theme = theme;
            if (size == 14)
                icon.RenderTransform = new RotateTransform(90);
            icons.Add(icon);
            page.Children.Add(new Border
            {
                Width = 37.3, Height = 31.6, Child = icon, FlowDirection = direction,
                Padding = double.IsNaN(size) ? new Thickness(2, 5) : default
            });
        }

        var window = new Window { Width = 420, Height = 330, Background = Brushes.White, Content = page };
        window.SetRenderScaling(scaling);
        window.Show();
        try
        {
            return (Pixels(window), icons);
        }
        finally
        {
            window.Close();
        }
    }

    private static Color At(Window window, int x, int y)
    {
        var pixels = Pixels(window);
        var at = (y * 100 + x) * 4;
        return new Color(255, pixels[at], pixels[at + 1], pixels[at + 2]);
    }

    private static byte[] Pixels(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame()!;
        using var buffer = frame.Lock();
        var pixels = new byte[buffer.RowBytes * buffer.Size.Height];
        Marshal.Copy(buffer.Address, pixels, 0, pixels.Length);
        return pixels;
    }

    private static async Task Run(Action test)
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
