using System;
using System.IO;
using Lumi.Remote.Protocol;
using SkiaSharp;

namespace Lumi.Services.MyLumi;

internal static class MyLumiPhoto
{
    internal const int SourceBytesLimit = 20 * 1024 * 1024;
    private const long SourcePixelLimit = 48_000_000;

    internal static bool IsThumbnail(Stream source)
    {
        using var codec = SKCodec.Create(new SKManagedStream(source, disposeManagedStream: false));
        return IsThumbnail(codec);
    }

    private static bool IsThumbnail(SKCodec? codec) =>
        codec is { EncodedFormat: SKEncodedImageFormat.Webp } &&
        codec.Info.Width is > 0 and <= RemoteMyLumiSettings.PhotoPixels &&
        codec.Info.Height is > 0 and <= RemoteMyLumiSettings.PhotoPixels;

    /// <summary>Reads one raster frame, center-crops and orients it, and strips metadata before it leaves the device.</summary>
    internal static byte[]? CreateThumbnail(Stream source, bool fromWire = false)
    {
        using var codec = SKCodec.Create(new SKManagedStream(source, disposeManagedStream: false));
        if (codec?.EncodedFormat is not (SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png or
            SKEncodedImageFormat.Webp or SKEncodedImageFormat.Gif or SKEncodedImageFormat.Bmp))
            return null;

        var size = codec.Info.Size;
        const int side = RemoteMyLumiSettings.PhotoPixels;
        if (size.Width <= 0 || size.Height <= 0 || (long)size.Width * size.Height > SourcePixelLimit
            || (fromWire && !IsThumbnail(codec)))
            return null;

        var scale = Math.Min(1f, (float)side / Math.Min(size.Width, size.Height));
        var sampled = codec.GetScaledDimensions(scale);
        using var image = SKBitmap.Decode(codec,
            new SKImageInfo(sampled.Width, sampled.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        if (image is null)
            return null;

        var crop = Math.Min(image.Width, image.Height);
        var left = (image.Width - crop) / 2f;
        var top = (image.Height - crop) / 2f;
        var output = Math.Min(crop, side);
        using var thumbnail = new SKBitmap(output, output);
        using var canvas = new SKCanvas(thumbnail);
        canvas.Clear(SKColors.Transparent);
        var half = output / 2f;
        canvas.Translate(half, half);
        switch (codec.EncodedOrigin)
        {
            case SKEncodedOrigin.TopRight: canvas.Scale(-1, 1); break;
            case SKEncodedOrigin.BottomRight: canvas.RotateDegrees(180); break;
            case SKEncodedOrigin.BottomLeft: canvas.Scale(1, -1); break;
            case SKEncodedOrigin.LeftTop: canvas.Scale(-1, 1); canvas.RotateDegrees(90); break;
            case SKEncodedOrigin.RightTop: canvas.RotateDegrees(90); break;
            case SKEncodedOrigin.RightBottom: canvas.Scale(1, -1); canvas.RotateDegrees(90); break;
            case SKEncodedOrigin.LeftBottom: canvas.RotateDegrees(-90); break;
        }
        using var pixels = SKImage.FromBitmap(image);
        canvas.DrawImage(pixels, new SKRect(left, top, left + crop, top + crop),
            new SKRect(-half, -half, half, half), new SKSamplingOptions(SKCubicResampler.Mitchell));
        canvas.Flush();

        using var encoded = thumbnail.Encode(SKEncodedImageFormat.Webp, 82);
        return encoded is { Size: > 0 and <= RemoteMyLumiSettings.PhotoBytesLimit } ? encoded.ToArray() : null;
    }
}
