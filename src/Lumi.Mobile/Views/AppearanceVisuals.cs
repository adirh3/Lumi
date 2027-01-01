using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Lumi.Mobile.Appearance;

namespace Lumi.Mobile.Views;

/// <summary>An accent palette's swatch, drawn in the palette's tones for the theme on screen.</summary>
public sealed class AccentSwatch : Control
{
    public static readonly StyledProperty<MobileAccentPalettes.Palette?> PaletteProperty =
        AvaloniaProperty.Register<AccentSwatch, MobileAccentPalettes.Palette?>(nameof(Palette));

    private IBrush? _brush;
    private bool _brushIsDark;

    static AccentSwatch() => AffectsRender<AccentSwatch>(PaletteProperty);

    public AccentSwatch() => ActualThemeVariantChanged += (_, _) => InvalidateVisual();

    public MobileAccentPalettes.Palette? Palette
    {
        get => GetValue(PaletteProperty);
        set => SetValue(PaletteProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PaletteProperty)
            _brush = null;
    }

    public override void Render(DrawingContext context)
    {
        if (Palette is not { } palette || Bounds.Width <= 0 || Bounds.Height <= 0)
            return;

        var dark = ActualThemeVariant != ThemeVariant.Light;
        if (_brush is null || _brushIsDark != dark)
        {
            _brush = MobileAccentPalettes.CreateSwatch(palette, dark);
            _brushIsDark = dark;
        }

        var radius = Math.Min(Bounds.Width, Bounds.Height) / 2;
        context.DrawEllipse(_brush, null, new Rect(Bounds.Size).Center, radius, radius);
    }
}

/// <summary>The look a <see cref="ThemePicture"/> shows.</summary>
public enum ThemePictureLook
{
    /// <summary>The light chat, with the dark one cut across it on the diagonal.</summary>
    System,
    Light,
    Dark
}

/// <summary>
/// A chat in miniature for a theme's tile: each look in its own colours, whatever look the phone is in now,
/// with your message and the send button in the accent chosen.
/// </summary>
public sealed class ThemePicture : Control
{
    public static readonly StyledProperty<ThemePictureLook> LookProperty =
        AvaloniaProperty.Register<ThemePicture, ThemePictureLook>(nameof(Look));

    public static readonly StyledProperty<IBrush?> MessageBrushProperty =
        AvaloniaProperty.Register<ThemePicture, IBrush?>(nameof(MessageBrush));

    public static readonly StyledProperty<IBrush?> SendBrushProperty =
        AvaloniaProperty.Register<ThemePicture, IBrush?>(nameof(SendBrush));

    private static readonly Tones LightTones = new("#F5F5F7", "#FFFFFF", "#E0E0E6", "#C9C9D1", "#DEDEE4");
    private static readonly Tones DarkTones = new("#18181B", "#242428", "#34343A", "#3A3A42", "#2A2A30");

    private static readonly IBrush LowerHalf = new LinearGradientBrush
    {
        StartPoint = RelativePoint.TopLeft,
        EndPoint = RelativePoint.BottomRight,
        GradientStops = { new GradientStop(Colors.Transparent, 0.5), new GradientStop(Colors.Black, 0.5) }
    }.ToImmutable();

    static ThemePicture() => AffectsRender<ThemePicture>(LookProperty, MessageBrushProperty, SendBrushProperty);

    public ThemePictureLook Look
    {
        get => GetValue(LookProperty);
        set => SetValue(LookProperty, value);
    }

    public IBrush? MessageBrush
    {
        get => GetValue(MessageBrushProperty);
        set => SetValue(MessageBrushProperty, value);
    }

    public IBrush? SendBrush
    {
        get => GetValue(SendBrushProperty);
        set => SetValue(SendBrushProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        if (Bounds.Width <= 0 || Bounds.Height <= 0)
            return;

        switch (Look)
        {
            case ThemePictureLook.Light:
                DrawChat(context, LightTones);
                break;
            case ThemePictureLook.Dark:
                DrawChat(context, DarkTones);
                break;
            default:
                DrawChat(context, LightTones);
                using (context.PushOpacityMask(LowerHalf, new Rect(Bounds.Size)))
                    DrawChat(context, DarkTones);
                break;
        }
    }

    private void DrawChat(DrawingContext context, Tones tones)
    {
        // On whole pixels, as laid-out parts would be: a hairline between two pixels blurs into both.
        var scale = LayoutHelper.GetLayoutScale(this);
        double At(double position) => LayoutHelper.RoundLayoutValue(position, scale);
        double Long(double length) => LayoutHelper.RoundLayoutValueUp(length, scale);
        var (width, height) = Bounds.Size;
        var hairline = At(1);
        var rim = new ImmutablePen(tones.Rim, hairline);
        void Draw(IBrush? fill, Rect box, double radius) => context.DrawRectangle(fill, null, new RoundedRect(box, radius));
        void DrawChrome(Rect box, double radius) =>
            context.DrawRectangle(tones.Chrome, rim, new RoundedRect(box.Deflate(hairline / 2), radius));

        context.FillRectangle(tones.Canvas, new Rect(Bounds.Size));
        DrawChrome(new Rect(At((width - Long(34)) / 2), At(9), Long(34), Long(9)), 4.5);

        // Your message at the far side, with Lumi's answer beneath it.
        var side = At(10);
        var top = At(26);
        using (context.PushOpacity(0.85))
            Draw(MessageBrush, new Rect(width - side - Long(38), top, Long(38), Long(11)), 5.5);
        var line = Long(11) + 6;
        Draw(tones.Line, new Rect(side, top + At(line), Long(54), Long(5)), 2.5);
        line += Long(5) + 6;
        Draw(tones.FaintLine, new Rect(side, top + At(line), Long(36), Long(5)), 2.5);

        // The composer, with its send button.
        var edge = At(8);
        var composer = new Rect(edge, height - edge - Long(16), width - 2 * edge, Long(16));
        DrawChrome(composer, 8);
        var send = Long(10);
        Draw(SendBrush, new Rect(
            composer.Right - hairline - At(2) - send, composer.Y + At((composer.Height - send) / 2), send, send), 5);
    }

    private sealed class Tones(string canvas, string chrome, string rim, string line, string faintLine)
    {
        public IImmutableSolidColorBrush Canvas { get; } = Brush(canvas);

        public IImmutableSolidColorBrush Chrome { get; } = Brush(chrome);

        public IImmutableSolidColorBrush Rim { get; } = Brush(rim);

        public IImmutableSolidColorBrush Line { get; } = Brush(line);

        public IImmutableSolidColorBrush FaintLine { get; } = Brush(faintLine);

        private static ImmutableSolidColorBrush Brush(string color) => new(Color.Parse(color));
    }
}

/// <summary>
/// A still drawing of Lumi's glow in the accent's colours, which follows the palette and the theme as the
/// chat's presence does. The shell keeps one presence, the chat's, so previews draw instead of a second field.
/// </summary>
public abstract class AccentGlowVisual : Control
{
    /// <summary>How much brighter or quieter than its tuned level the glow shines (the glow setting's multiplier).</summary>
    public static readonly StyledProperty<double> BrightnessProperty =
        AvaloniaProperty.Register<AccentGlowVisual, double>(nameof(Brightness), 1.0);

    private readonly List<IDisposable> _subscriptions = [];

    static AccentGlowVisual() => AffectsRender<AccentGlowVisual>(BrightnessProperty);

    protected AccentGlowVisual()
    {
        IsHitTestVisible = false;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public double Brightness
    {
        get => GetValue(BrightnessProperty);
        set => SetValue(BrightnessProperty, value);
    }

    protected Color Accent { get; private set; } = Colors.Transparent;

    protected Color Violet { get; private set; } = Colors.Transparent;

    protected Color Rose { get; private set; } = Colors.Transparent;

    /// <summary>As bright as the chat's own field: the same tuned level for the theme, times the chosen glow.</summary>
    protected double Strength =>
        MobilePresenceController.ThemeIntensity(ActualThemeVariant == ThemeVariant.Light) * Math.Max(0, Brightness);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Observe("Color.AccentDefault", color => Accent = color);
        Observe("Color.AccentViolet", color => Violet = color);
        Observe("Color.AccentRose", color => Rose = color);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        foreach (var subscription in _subscriptions)
            subscription.Dispose();
        _subscriptions.Clear();
        base.OnDetachedFromVisualTree(e);
    }

    private void Observe(string key, Action<Color> apply) =>
        _subscriptions.Add(this.GetResourceObservable(key).Subscribe(new ColorObserver(color =>
        {
            apply(color);
            InvalidateVisual();
        })));

    /// <summary>One hue fading to its own transparent, so the falloff never greys toward black or white.</summary>
    protected static void DrawPool(DrawingContext context, Color color, Point center, double radiusX, double radiusY, double alpha)
    {
        if (color.A == 0 || alpha <= 0 || radiusX <= 0 || radiusY <= 0)
            return;

        var peak = Math.Clamp(alpha, 0, 1) * 255;
        var brush = new RadialGradientBrush();
        foreach (var (offset, share) in new[] { (0.0, 1.0), (0.35, 0.62), (0.7, 0.2), (1.0, 0.0) })
            brush.GradientStops.Add(new GradientStop(Color.FromArgb((byte)Math.Round(peak * share), color.R, color.G, color.B), offset));
        context.DrawEllipse(brush, null, center, radiusX, radiusY);
    }

    private sealed class ColorObserver(Action<Color> onColor) : IObserver<object?>
    {
        public void OnCompleted() { }

        public void OnError(Exception error) { }

        public void OnNext(object? value)
        {
            if (value is Color color)
                onColor(color);
        }
    }
}

/// <summary>
/// Lumi's glow in miniature, for the Appearance preview: the presence's resting pool around the composer,
/// in the accent's colours and as bright as the chosen glow.
/// </summary>
public sealed class GlowPreview : AccentGlowVisual
{
    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        var strength = Strength;
        if (width <= 0 || height <= 0 || strength <= 0)
            return;

        // A wide pool resting at the composer, as the idle presence lies along it: the accent at its
        // heart, its violet trailing beside it and a little of its rose beneath.
        DrawPool(context, Violet, new Point(0.66 * width, 0.86 * height), 0.48 * width, 0.42 * height, strength * 0.75);
        DrawPool(context, Accent, new Point(0.38 * width, 0.84 * height), 0.56 * width, 0.46 * height, strength);
        DrawPool(context, Rose, new Point(0.54 * width, height), 0.42 * width, 0.3 * height, strength * 0.5);
    }
}

/// <summary>
/// A glow brightness at a glance, for the glow's segments: a core in the accent inside a pool as bright as
/// the choice, and an empty ring for none.
/// </summary>
public sealed class GlowMark : AccentGlowVisual
{
    public override void Render(DrawingContext context)
    {
        var size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= 0)
            return;

        var center = new Rect(Bounds.Size).Center;
        if (Brightness <= 0)
        {
            var ring = this.FindResource("Brush.TextTertiary") as IBrush ?? Brushes.Gray;
            context.DrawEllipse(null, new Pen(ring, 1.5), center, size * 0.22, size * 0.22);
            return;
        }

        // The pool grows and brightens with the choice; the core stays the accent itself.
        var level = Math.Min(Brightness, 1.6);
        var reach = Math.Min(size / 2, size * (0.2 + 0.2 * level));
        DrawPool(context, Accent, center, reach, reach, Math.Min(1, 0.35 + 0.45 * level));
        context.DrawEllipse(new SolidColorBrush(Accent), null, center, size * 0.14, size * 0.14);
    }
}
