using Lumi.Services;
using SkiaSharp;
using Xunit;

namespace Lumi.Tests;

public sealed class AppIconTests
{
    [Fact]
    public void DockOverlay_LeavesTheMarkClearAndShowsWorkAlongsideNotifications()
    {
        Assert.Null(AppIconArt.CreateDockOverlay(false, false, null));
        using var working = SKBitmap.Decode(AppIconArt.CreateDockOverlay(true, false, null)!);
        using var unread = SKBitmap.Decode(AppIconArt.CreateDockOverlay(false, false, "3")!);
        using var waiting = SKBitmap.Decode(AppIconArt.CreateDockOverlay(false, true, null)!);
        using var both = SKBitmap.Decode(AppIconArt.CreateDockOverlay(true, true, null)!);

        foreach (var overlay in new[] { working, unread, waiting, both })
        {
            foreach (var part in new[] { AppIconArt.Part.Lumi, AppIconArt.Part.You, AppIconArt.Part.Model })
            {
                var center = AppIconArt.CentreOf(part);
                Assert.Equal(0, overlay.GetPixel((int)(center.X * overlay.Width), (int)(center.Y * overlay.Height)).Alpha);
            }
            Assert.Contains(overlay.Pixels, pixel => pixel.Alpha == 255);
        }

        var count = unread.GetPixel(181, 204);
        var alert = waiting.GetPixel(181, 204);
        Assert.True(count.Blue > count.Red && alert.Red > alert.Blue);
        Assert.Equal(alert, both.GetPixel(181, 204));
        Assert.Equal(0, waiting.GetPixel(128, 220).Alpha);
        Assert.Equal(255, both.GetPixel(128, 220).Alpha);
    }

    [Theory]
    [InlineData("/Applications/Lumi.app/Contents/MacOS/Lumi")]
    [InlineData("/Users/test/Downloads/Lumi Preview.app/Contents/MacOS/Lumi")]
    [InlineData("/private/var/folders/test/AppTranslocation/id/d/Lumi.app/Contents/MacOS/Lumi")]
    public void ShouldUseRuntimeDockIcon_BundledMacOsLaunch_PreservesBundleIcon(string processPath)
    {
        Assert.False(AppIcon.ShouldUseRuntimeDockIcon(isMacOS: true, processPath));
    }

    [Theory]
    [InlineData("/Users/test/Lumi/bin/Debug/net11.0/Lumi")]
    [InlineData("/Users/test/publish-osx-arm64/Lumi")]
    [InlineData("/usr/local/share/dotnet/dotnet")]
    [InlineData("/Users/test/example.app/bin/Debug/net11.0/Lumi")]
    public void ShouldUseRuntimeDockIcon_UnbundledMacOsLaunch_KeepsFallback(string processPath)
    {
        Assert.True(AppIcon.ShouldUseRuntimeDockIcon(isMacOS: true, processPath));
    }

    [Theory]
    [InlineData(@"C:\Program Files\Lumi\Lumi.exe")]
    [InlineData("/opt/lumi/Lumi")]
    public void ShouldUseRuntimeDockIcon_NonMacOsLaunch_DoesNotOverrideIcon(string processPath)
    {
        Assert.False(AppIcon.ShouldUseRuntimeDockIcon(isMacOS: false, processPath));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void ShouldUseRuntimeDockIcon_UnknownExecutablePath_LeavesExistingIcon(string? processPath)
    {
        Assert.False(AppIcon.ShouldUseRuntimeDockIcon(isMacOS: true, processPath));
    }
}
