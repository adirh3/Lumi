using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace Lumi.UI;

/// <summary>
/// How the panel beside a chat comes and goes in a desktop window, and how its pages follow one another. Each returns
/// whether it played to its end; a cancelled one leaves the control to whoever cancelled it.
/// </summary>
public static class WorkspaceMotion
{
    /// <summary>A page slides in from the side it lies on: ahead, or behind on the way back.</summary>
    public const double PageOffset = 14;

    public static readonly TimeSpan PageDuration = TimeSpan.FromMilliseconds(200);

    private const double PanelOffset = 34;
    private static readonly TimeSpan EnterDuration = TimeSpan.FromMilliseconds(290);
    private static readonly TimeSpan LeaveDuration = TimeSpan.FromMilliseconds(190);

    /// <summary>The panel comes in, and rests.</summary>
    public static Task<bool> EnterAsync(Control panel, CancellationToken token) =>
        ComeInAsync(panel, PanelOffset, EnterDuration, token);

    /// <summary>The panel goes away. It stays unseen until <see cref="Rest"/>, which its host calls once it is hidden.</summary>
    public static Task<bool> LeaveAsync(Control panel, CancellationToken token)
    {
        panel.RenderTransform = new TranslateTransform(0, 0);
        return RunAsync(panel, SlideFade(0, PanelOffset, 1, 0, LeaveDuration, new CubicEaseIn()), token);
    }

    /// <summary>A page takes the place of another, and rests.</summary>
    public static Task<bool> EnterPageAsync(Control page, bool back, CancellationToken token) =>
        ComeInAsync(page, back ? -PageOffset : PageOffset, PageDuration, token);

    /// <summary>What a page shows gives way to another of its kind, in place.</summary>
    public static Task FadeInAsync(Control content) => new Animation
    {
        Duration = TimeSpan.FromMilliseconds(160),
        Easing = new CubicEaseOut(),
        FillMode = FillMode.Forward,
        Children =
        {
            new KeyFrame { Cue = new Cue(0), Setters = { new Setter(Visual.OpacityProperty, 0d) } },
            new KeyFrame { Cue = new Cue(1), Setters = { new Setter(Visual.OpacityProperty, 1d) } },
        },
    }.RunAsync(content);

    public static void Rest(Control control)
    {
        control.Opacity = 1;
        control.RenderTransform = null;
    }

    private static async Task<bool> ComeInAsync(Control control, double from, TimeSpan duration, CancellationToken token)
    {
        control.RenderTransform = new TranslateTransform(from, 0);
        control.Opacity = 0;
        if (!await RunAsync(control, SlideFade(from, 0, 0, 1, duration, new CubicEaseOut()), token))
            return false;
        Rest(control);
        return true;
    }

    private static async Task<bool> RunAsync(Control control, Animation motion, CancellationToken token)
    {
        try
        {
            await motion.RunAsync(control, token);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        return !token.IsCancellationRequested;
    }

    private static Animation SlideFade(
        double fromX, double toX, double fromOpacity, double toOpacity, TimeSpan duration, Easing easing) => new()
    {
        Duration = duration,
        Easing = easing,
        FillMode = FillMode.Forward,
        Children =
        {
            new KeyFrame
            {
                Cue = new Cue(0),
                Setters = { new Setter(Visual.OpacityProperty, fromOpacity), new Setter(TranslateTransform.XProperty, fromX) }
            },
            new KeyFrame
            {
                Cue = new Cue(1),
                Setters = { new Setter(Visual.OpacityProperty, toOpacity), new Setter(TranslateTransform.XProperty, toX) }
            },
        }
    };
}