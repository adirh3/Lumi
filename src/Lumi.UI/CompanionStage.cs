using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.Composition.Animations;
using Avalonia.Styling;
using Avalonia.Threading;
using StrataTheme;
using StrataTheme.Animation;
using StrataTheme.Controls;

namespace Lumi.UI;

/// <summary>
/// The stage My Lumi stands on while it is met or changed. Its face floats in a light of its colour that breathes, a new
/// face pops, and its hello is typed again in each new manner. All of it runs on the render thread, and a view leaves it
/// out while animations are off.
/// </summary>
/// <param name="face">Its face.</param>
/// <param name="floating">What holds the face, and bobs with it.</param>
/// <param name="halo">The light right around the face.</param>
/// <param name="wash">The same light, falling on the stage from above.</param>
/// <param name="hello">The bubble with its hello.</param>
/// <param name="typing">The dots in its place while it is typed.</param>
public sealed class CompanionStage(Control face, Control floating, Shape halo, Shape wash, Control hello, StrataTypingIndicator typing)
{
    private static readonly TimeSpan HelloAfter = TimeSpan.FromMilliseconds(460);
    private static readonly TimeSpan TypingFor = TimeSpan.FromMilliseconds(950);
    private static readonly TimeSpan AliveAfter = TimeSpan.FromMilliseconds(1100);
    private static readonly TimeSpan FloatPeriod = TimeSpan.FromSeconds(3.6);
    private static readonly Easing Settle = new CubicEaseOut();
    private static readonly Easing Sway = new SineEaseInOut();

    private CompositionVisual? _afloat;
    private IDisposable? _aliveTimer;
    private IDisposable? _typingTimer;

    /// <summary>Lights the stage in the colour of its face.</summary>
    /// <param name="mark">The colour of Lumi's mark, which a photo takes too: the accent, unless this app draws it otherwise.</param>
    public void Light(ICompanionProfile who, CompanionColor? mark = null)
    {
        var theme = halo.ActualThemeVariant;
        var accent = halo.TryFindResource("Color.AccentDefault", theme, out var found) && found is Color color
            ? color
            : Color.Parse("#818CF8");
        var (inner, outer) = (who.UsesGlyph ? who.AvatarColor : mark) is { } its ? (its.From, its.To) : (accent, accent);
        var isDark = theme != ThemeVariant.Light;
        halo.Fill = Glow(inner, outer, isDark ? 0.62 : 0.5);
        wash.Fill = Glow(inner, outer, isDark ? 0.34 : 0.24);
    }

    /// <summary>Nothing on it yet, so the finished stage never flashes before <see cref="Arrive"/>.</summary>
    public void Hide() => wash.Opacity = halo.Opacity = face.Opacity = hello.Opacity = 0;

    /// <summary>
    /// The stage lights up and the companion pops into its light. It types its hello a moment later, then floats, its
    /// light breathing, until <see cref="Rest"/>.
    /// </summary>
    /// <param name="hand">A hand that waves once it is there, when it is met.</param>
    public void Arrive(Control? hand = null)
    {
        SlideFadeEntrance.PlayComposited(wash, 0, TimeSpan.FromMilliseconds(900));
        SlideFadeEntrance.PlayComposited(halo, 0, TimeSpan.FromMilliseconds(820), TimeSpan.FromMilliseconds(60),
            fromScale: 0.5, scaleOrigin: new Point(0.5, 0.5));
        SlideFadeEntrance.PlayComposited(face, 8, TimeSpan.FromMilliseconds(640), TimeSpan.FromMilliseconds(110),
            fromScale: 0.62, scaleOrigin: new Point(0.5, 0.5));
        TypeHello(HelloAfter);
        _aliveTimer = DispatcherTimer.RunOnce(() =>
        {
            _aliveTimer = null;
            Float();
            LifecycleOpacityPulse.SetIsActive(halo, true);
            if (hand is not null)
                Wave(hand);
        }, AliveAfter, DispatcherPriority.Background);
    }

    private void Float()
    {
        if (ElementComposition.GetElementVisual(floating) is not { } visual)
            return;

        var bob = visual.Compositor.CreateStableVector3DKeyFrameAnimation();
        bob.Duration = FloatPeriod;
        bob.IterationBehavior = AnimationIterationBehavior.Forever;
        bob.InsertKeyFrame(0f, default, Sway);
        bob.InsertKeyFrame(0.5f, new Vector3D(0, -6, 0), Sway);
        bob.InsertKeyFrame(1f, default, Sway);
        visual.Translation = default;
        visual.StartAnimation(nameof(CompositionVisual.Translation), bob);
        _afloat = visual;
    }

    /// <summary>Everything there and still, as with animations off.</summary>
    public void Rest()
    {
        _aliveTimer?.Dispose();
        _aliveTimer = null;
        ShowHello();
        wash.Opacity = halo.Opacity = face.Opacity = 1;
        LifecycleOpacityPulse.SetIsActive(halo, false);
        if (_afloat is not { } visual)
            return;
        visual.StopAnimation(nameof(CompositionVisual.Translation));
        // An unchanged base value isn't sent to the renderer even after StopAnimation, so it changes and comes back.
        visual.Translation = new Vector3D(0, 1, 0);
        visual.Translation = default;
        _afloat = null;
    }
    /// <summary>A new face pops, and its light with it.</summary>
    public void PopFace()
    {
        Pop(face, 0.82);
        Pop(halo, 0.9);
    }

    /// <summary>Its hello goes, three dots type for a moment, and it arrives in the words it has by then.</summary>
    public void TypeHello(TimeSpan delay = default)
    {
        ShowHello();
        SlideFadeEntrance.StopComposited(hello);
        hello.Opacity = 0;
        _typingTimer = DispatcherTimer.RunOnce(() =>
        {
            typing.IsVisible = true;
            SlideFadeEntrance.PlayComposited(typing, 4, TimeSpan.FromMilliseconds(260), fromScale: 0.8,
                scaleOrigin: new Point(0, 1));
            _typingTimer = DispatcherTimer.RunOnce(() =>
            {
                _typingTimer = null;
                typing.IsVisible = false;
                // A window hidden meanwhile (to the tray, say) can't play the entrance, so the hello just shows.
                if (hello.IsEffectivelyVisible)
                    SlideFadeEntrance.PlayComposited(hello, 6, TimeSpan.FromMilliseconds(340), fromScale: 0.9,
                        scaleOrigin: new Point(0, 1));
                else
                    hello.Opacity = 1;
            }, TypingFor, DispatcherPriority.Normal);
        }, delay, DispatcherPriority.Normal);
    }

    private void ShowHello()
    {
        _typingTimer?.Dispose();
        _typingTimer = null;
        typing.IsVisible = false;
        hello.Opacity = 1;
    }

    /// <summary>A quick pop from <paramref name="from"/>, past full size and back, around the target's centre.</summary>
    public static void Pop(Control target, double from)
    {
        if (ElementComposition.GetElementVisual(target) is not { } visual)
            return;

        var size = target.Bounds.Size;
        visual.CenterPoint = new Vector3D(size.Width / 2, size.Height / 2, 0);
        var pop = visual.Compositor.CreateStableVector3DKeyFrameAnimation();
        pop.Duration = TimeSpan.FromMilliseconds(440);
        pop.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        pop.InsertKeyFrame(0f, new Vector3D(from, from, 1), Settle);
        pop.InsertKeyFrame(0.55f, new Vector3D(1.06, 1.06, 1), Settle);
        pop.InsertKeyFrame(1f, new Vector3D(1, 1, 1), Settle);
        visual.Scale = new Vector3D(1, 1, 1);
        visual.StartAnimation(nameof(CompositionVisual.Scale), pop);
    }

    /// <summary>A hand waves from the wrist.</summary>
    public static void Wave(Control hand)
    {
        if (!hand.IsEffectivelyVisible || ElementComposition.GetElementVisual(hand) is not { } visual)
            return;

        var size = hand.Bounds.Size;
        visual.CenterPoint = new Vector3D(size.Width * 0.7, size.Height * 0.85, 0);
        var wave = visual.Compositor.CreateStableScalarKeyFrameAnimation();
        wave.Duration = TimeSpan.FromMilliseconds(900);
        wave.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        wave.InsertKeyFrame(0f, 0f);
        wave.InsertKeyFrame(0.16f, 0.36f, Sway);
        wave.InsertKeyFrame(0.32f, -0.14f, Sway);
        wave.InsertKeyFrame(0.48f, 0.32f, Sway);
        wave.InsertKeyFrame(0.64f, -0.1f, Sway);
        wave.InsertKeyFrame(0.8f, 0.18f, Sway);
        wave.InsertKeyFrame(1f, 0f, Sway);
        visual.RotationAngle = 0f;
        visual.StartAnimation(nameof(CompositionVisual.RotationAngle), wave);
    }

    private static RadialGradientBrush Glow(Color inner, Color outer, double alpha) => new()
    {
        GradientStops =
        [
            new GradientStop(WithAlpha(inner, alpha), 0),
            new GradientStop(WithAlpha(outer, alpha * 0.42), 0.5),
            new GradientStop(WithAlpha(outer, 0), 1),
        ],
    };

    private static Color WithAlpha(Color color, double alpha)
        => Color.FromArgb((byte)Math.Round(255 * alpha), color.R, color.G, color.B);
}
