using System;
using Avalonia;
using Lumi.Models;
using SkiaSharp;

namespace Lumi.Services;

internal sealed record BrowserCommentSelection(
    string Action, double X, double Y, double Width, double Height,
    double ScrollX, double ScrollY, double ViewportWidth, double ViewportHeight,
    string? Selector, string? Quote, int Number, BrowserCommentAnchor? Target)
{
    internal Rect Anchor => new(X / ViewportWidth, Y / ViewportHeight, Width / ViewportWidth, Height / ViewportHeight);

    internal bool IsVisible => ViewportWidth > 0 && ViewportHeight > 0 && Width > 0 && Height > 0
        && X < ViewportWidth && Y < ViewportHeight && X + Width > 0 && Y + Height > 0;

    internal string Crop(BrowserScreenshot screenshot)
    {
        if (!IsVisible || X < 0 || Y < 0 || X + Width > ViewportWidth || Y + Height > ViewportHeight)
            throw new InvalidOperationException("The selected area is outside the browser viewport.");

        // A screenshot can be downscaled for the model. Map both edges independently from CSS pixels.
        var box = Anchor;
        using var original = SKBitmap.Decode(screenshot.PngBytes)
            ?? throw new InvalidOperationException("Could not decode the browser capture.");
        var pixels = new SKRectI(
            (int)Math.Floor(box.Left * original.Width), (int)Math.Floor(box.Top * original.Height),
            Math.Min(original.Width, (int)Math.Ceiling(box.Right * original.Width)),
            Math.Min(original.Height, (int)Math.Ceiling(box.Bottom * original.Height)));
        using var crop = new SKBitmap();
        if (!original.ExtractSubset(crop, pixels))
            throw new InvalidOperationException("Could not crop the selected area.");
        using var image = SKImage.FromBitmap(crop);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("Could not encode the selected area.");
        return Convert.ToBase64String(data.AsSpan());
    }
}
