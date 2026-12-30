using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Lumi.Remote.Protocol;

namespace Lumi.Views.Controls;

/// <summary>A chat's initial on a tint of its colour, at the size of a line of text.</summary>
public sealed class ChatBadgeTile : Border
{
    public static readonly StyledProperty<ChatBadge?> FaceProperty =
        AvaloniaProperty.Register<ChatBadgeTile, ChatBadge?>(nameof(Face));

    private readonly TextBlock _letter = new()
    {
        FontSize = 10.5,
        FontWeight = FontWeight.Bold,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };

    public ChatBadgeTile()
    {
        Width = Height = 20;
        CornerRadius = new CornerRadius(6);
        Child = _letter;
        ActualThemeVariantChanged += (_, _) => Paint();
        Paint();
    }

    public ChatBadge? Face
    {
        get => GetValue(FaceProperty);
        set => SetValue(FaceProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FaceProperty)
            Paint();
    }

    private void Paint()
    {
        IsVisible = Face is not null;
        if (Face is not { } face)
            return;

        var color = ActualThemeVariant == ThemeVariant.Light
            ? HslColor.ToRgb(face.Hue, 0.55, 0.40)
            : HslColor.ToRgb(face.Hue, 0.72, 0.74);
        _letter.Text = face.Letter;
        _letter.Foreground = new ImmutableSolidColorBrush(color);
        Background = new ImmutableSolidColorBrush(color, 0.17);
    }
}
