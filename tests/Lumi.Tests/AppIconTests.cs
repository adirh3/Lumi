using Lumi.Services;
using SkiaSharp;
using Xunit;

namespace Lumi.Tests;

public sealed class AppIconTests
{
    [Fact]
    public void DockOverlay_LeavesTheMarkClearAndTellsQuestionsFromReplies()
    {
        Assert.Null(AppIconArt.CreateDockOverlay(null, needsYou: false));
        using var unread = SKBitmap.Decode(AppIconArt.CreateDockOverlay("3", needsYou: false)!);
        using var waiting = SKBitmap.Decode(AppIconArt.CreateDockOverlay("3", needsYou: true)!);

        foreach (var overlay in new[] { unread, waiting })
            foreach (var part in new[] { AppIconArt.Part.Lumi, AppIconArt.Part.You, AppIconArt.Part.Model })
            {
                var center = AppIconArt.CentreOf(part);
                Assert.Equal(0, overlay.GetPixel((int)(center.X * overlay.Width), (int)(center.Y * overlay.Height)).Alpha);
            }

        // Beside the count's digits, in the top corner.
        var (reply, question) = (unread.GetPixel(180, 44), waiting.GetPixel(180, 44));
        Assert.Equal((255, 255), (reply.Alpha, question.Alpha));
        Assert.True(reply.Blue > reply.Red && question.Red > question.Blue, $"Replies are blue and questions orange, not {reply} and {question}.");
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
