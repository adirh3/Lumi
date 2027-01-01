using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Media;
using Lumi.Models;
using Lumi.Services.Appearance;
using Lumi.Views;
using Xunit;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class WindowMaterialsTests
{
    [Theory]
    [InlineData("qualcomm(r) adreno(tm) x1-85 gpu", 0)]
    [InlineData("Qualcomm (R) Adreno (TM) X2-90 GPU", 0)]
    [InlineData("Qualcomm(R) Adreno(TM) 741", 0)]
    [InlineData("Qualcomm(R) Adreno(TM) 680", 1)]
    [InlineData("Qualcomm(R) Adreno(TM) GPU", 1)]
    public void WindowsArm64_UsesOnlyKnownSnapdragonXModelsInsteadOfWarp(string gpu, int expected)
    {
        var select = Program.WindowsOptions(Architecture.Arm64).GraphicsAdapterSelectionCallback;
        Assert.NotNull(select);
        Assert.Equal(expected, select([
            new() { Description = gpu },
            new() { Description = "microsoft basic render driver" },
        ]));
    }

    [Fact]
    public void WindowsArm64_PreservesHardwareOrderButDefersWarp()
    {
        var select = Program.WindowsOptions(Architecture.Arm64).GraphicsAdapterSelectionCallback;
        Assert.NotNull(select);
        Assert.Equal(1, select([new() { Description = "Microsoft Basic Render Driver" }, new() { Description = "Adreno X1-45" }]));
        Assert.Equal(0, select([new() { Description = "Virtual GPU" }, new() { Description = "Adreno X1-45" }]));
        Assert.Equal(0, select([new() { Description = "Adreno 680" }]));
    }

    [Fact]
    public void WindowsX64_LeavesAdapterSelectionToAvalonia() =>
        Assert.Null(Program.WindowsOptions(Architecture.X64).GraphicsAdapterSelectionCallback);

    [Fact]
    public void AutomaticMacMaterialRequestsTheSupportedNativeVibrancyMode()
    {
        Assert.Equal([WindowTransparencyLevel.AcrylicBlur],
            WindowMaterials.HintFor(UserSettings.WindowMaterialAuto, isMacOS: true));
        Assert.Equal([WindowTransparencyLevel.None],
            WindowMaterials.HintFor(UserSettings.WindowMaterialSolid, isMacOS: true));
    }

    [Fact]
    public void OtherPlatformsKeepTheirAutomaticMaterialFallbacks()
    {
        Assert.Equal(
            [WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Mica, WindowTransparencyLevel.Blur],
            WindowMaterials.HintFor(UserSettings.WindowMaterialAuto, isMacOS: false));
        Assert.Equal([WindowTransparencyLevel.None],
            WindowMaterials.HintFor(UserSettings.WindowMaterialSolid, isMacOS: false));
    }

    [Theory]
    [InlineData("/System/Library/CoreServices/DefaultDesktop.heic", true)]
    [InlineData("/Users/me/Pictures/lake.jpg", true)]
    [InlineData("/Users/me/Desktop Pictures/lake.jpg", true)]
    [InlineData("/Users/other/Desktop/lake.jpg", true)]
    [InlineData("/Users/me/Desktop/lake.jpg", false)]
    [InlineData("/Users/me/Documents/lake.jpg", false)]
    [InlineData("/Users/me/downloads/lake.jpg", false)]
    [InlineData("/Users/me/Library/Containers/com.example/lake.jpg", false)]
    [InlineData("/Users/me/Library/Group Containers/example/lake.jpg", false)]
    [InlineData("/Users/me/Library/Mobile Documents/com~apple~CloudDocs/lake.jpg", false)]
    [InlineData("/Users/me/Library/CloudStorage/OneDrive/lake.jpg", false)]
    [InlineData("/Users/me/Pictures/Photos Library.photoslibrary/originals/lake.jpg", false)]
    [InlineData("/Volumes/Camera/lake.jpg", false)]
    public void FullScreenGlassReadsOnlyWallpapersMacOSOpensWithoutAsking(string path, bool expected)
        => Assert.Equal(expected, WindowMaterials.CanReadWallpaper(path, "/Users/me"));

    [Fact]
    public void FullScreenGlassShowsTheDefaultWallpaperOnlyWhenItIsTheUsers()
    {
        var chosen = Choice("Linked", "default");
        var moving = Choice("Desktop", "com.apple.wallpaper.choice.aerials");
        Assert.True(IsDefault(chosen));
        Assert.True(IsDefault(Choice("Desktop", "default") + Choice("Idle", "com.apple.wallpaper.choice.screen-saver")));

        Assert.False(IsDefault(moving + Choice("Idle", "default")));
        Assert.False(IsDefault(chosen + $"<key>Displays</key><dict>{moving}</dict>"));
        Assert.False(IsDefault("<key>AllSpacesAndDisplays</key><string>$null</string>"));
        Assert.False(WindowMaterials.IsDefaultWallpaper(null));

        static bool IsDefault(string settings) => WindowMaterials.IsDefaultWallpaper($"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0"><dict>{settings}</dict></plist>
            """);

        static string Choice(string use, string provider) => $"""
            <key>{use}</key>
            <dict><key>Content</key><dict><key>Choices</key><array>
                <dict><key>Files</key><array/><key>Provider</key><string>{provider}</string></dict>
            </array></dict></dict>
            """;
    }

    public static TheoryData<WindowTransparencyLevel, bool, double> FallbackCases => new()
    {
        { WindowTransparencyLevel.None, false, 0.88 },
        { WindowTransparencyLevel.None, true, 0.88 },
        { WindowTransparencyLevel.Mica, false, 0.62 },
        { WindowTransparencyLevel.AcrylicBlur, false, 0.8 },
        { WindowTransparencyLevel.AcrylicBlur, true, 0.62 },
        { WindowTransparencyLevel.Blur, false, 0.8 },
    };

    [Theory]
    [MemberData(nameof(FallbackCases))]
    public void FallbackOpacityRespectsTheActualMaterialAndPlatform(
        WindowTransparencyLevel level, bool isMacOS, double expected)
        => Assert.Equal(expected, WindowMaterials.FallbackOpacityFor(level, isMacOS));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothWindowTypesUseTheMaterialPolicyAtStartupAndAfterChangingIt(bool detached)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            Window window = detached ? new ChatWindow() : new MainWindow();
            try
            {
                Assert.Equal(WindowMaterials.HintFor(UserSettings.WindowMaterialAuto), window.TransparencyLevelHint);

                WindowMaterials.Apply(window, UserSettings.WindowMaterialSolid);
                Assert.Equal([WindowTransparencyLevel.None], window.TransparencyLevelHint);

                WindowMaterials.Apply(window, UserSettings.WindowMaterialAuto);
                Assert.Equal(WindowMaterials.HintFor(UserSettings.WindowMaterialAuto), window.TransparencyLevelHint);
                Assert.Equal(Brushes.Transparent, window.Background);
            }
            finally
            {
                window.Close();
                window.Content = null;
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyingTheCurrentMaterialDoesNotReapplyNativeTransparency(bool detached)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            Window window = detached ? new ChatWindow() : new MainWindow();
            try
            {
                var initialHints = window.TransparencyLevelHint;
                WindowMaterials.Apply(window, UserSettings.WindowMaterialAuto);
                Assert.Same(initialHints, window.TransparencyLevelHint);

                WindowMaterials.Apply(window, UserSettings.WindowMaterialSolid);
                var solidHints = window.TransparencyLevelHint;
                WindowMaterials.Apply(window, UserSettings.WindowMaterialSolid);
                Assert.Same(solidHints, window.TransparencyLevelHint);

                WindowMaterials.Apply(window, UserSettings.WindowMaterialAuto);
                var autoHints = window.TransparencyLevelHint;
                WindowMaterials.Apply(window, UserSettings.WindowMaterialAuto);
                Assert.Same(autoHints, window.TransparencyLevelHint);
            }
            finally
            {
                window.Close();
                window.Content = null;
            }
        }, CancellationToken.None);
    }
}
