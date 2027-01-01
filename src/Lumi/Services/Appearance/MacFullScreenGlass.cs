using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;

namespace Lumi.Services.Appearance;

/// <summary>
/// Keeps a window's glass in full screen on macOS. Nothing is behind a full-screen window, so macOS
/// fills its material with one flat colour taken from the wallpaper. This puts the wallpaper itself
/// inside the window, where that part of it is on the screen, under the same material, so going full
/// screen looks like stretching the window. The zoom starts at once, so the glass is made ahead and
/// stays hidden outside full screen. Without a wallpaper it knows and may read, macOS's colour stays.
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed class MacFullScreenGlass
{
    private static readonly ConditionalWeakTable<Window, MacFullScreenGlass> Windows = new();

    private static readonly TimeSpan FadeTime = TimeSpan.FromSeconds(0.3);
    private static readonly NotificationCallback DidExitFullScreen = OnDidExitFullScreen;
    private static readonly string WallpaperSettings = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Library/Application Support/com.apple.wallpaper/Store/Index.plist");

    private readonly Window _window;
    private bool _isEnabled;
    private nint _screen;
    private (string? Path, DateTime ChosenAt, bool IsDark) _source;
    private nint _glass;
    private nint _wallpaper;
    private bool _isShown;
    private IDisposable? _fading;

    private MacFullScreenGlass(Window window)
    {
        _window = window;
        // macOS resizes the window before it zooms it. WindowState changes only after the zoom, or
        // before it when code asked for it, but it is all there is when the size stays the same.
        window.Resized += (_, _) => Update();
        window.PositionChanged += (_, _) => Update();
        window.PropertyChanged += (_, e) =>
        {
            if (e.Property == Window.WindowStateProperty)
                Update();
        };
        window.Activated += (_, _) => Update(checkWallpaper: true);
        window.Closed += (_, _) => Remove();
    }

    internal static void Apply(Window window, bool isEnabled)
    {
        var glass = Windows.GetValue(window, static window => new MacFullScreenGlass(window));
        glass._isEnabled = isEnabled;
        if (isEnabled)
            glass.Update(checkWallpaper: true);
        else
            glass.Remove();
    }

    private void Update(bool checkWallpaper = false)
    {
        if (!_isEnabled || _window.TryGetPlatformHandle() is not IMacOSTopLevelPlatformHandle handle)
            return;

        var window = handle.NSWindow;
        var screen = Send(window, "screen");
        if (screen == 0)
            return;

        var isFullScreen = (Send(window, "styleMask") & FullScreenStyle) != 0;
        if (checkWallpaper || screen != _screen || isFullScreen && !_isShown)
            _ = ReadWallpaperAsync(handle, screen);
        if (_glass == 0)
            return;

        if (isFullScreen)
            Show();
        if (_isShown)
            Align(window, screen);
    }

    private async Task ReadWallpaperAsync(IMacOSTopLevelPlatformHandle handle, nint screen)
    {
        _screen = screen;
        var source = (Path: WallpaperPath(screen), ChosenAt: File.GetLastWriteTimeUtc(WallpaperSettings),
            IsDark: SystemTheme.PrefersDark() == true);
        if (source == _source)
            return;

        _source = source;
        var picture = source.Path is { } path ? await Task.Run(() => ReadPicture(path, source.IsDark)) : 0;
        if (_source == source)
        {
            if (picture == 0)
            {
                Remove();
                _source = source; // Tried; read again only once it changes.
            }
            else
            {
                if (_glass == 0)
                    AddGlass(handle.NSWindow, handle.NSView);
                Send(Send(_wallpaper, "layer"), "setContents:", picture);
                Update();
            }
        }
        if (picture != 0)
            CFRelease(picture);
    }

    private void AddGlass(nint window, nint avaloniaView)
    {
        var parent = Send(avaloniaView, "superview");
        var bounds = GetRect(parent, "bounds");
        _glass = CreateView("NSView", bounds);
        _wallpaper = CreateView("NSView", bounds);
        Send(Send(_wallpaper, "layer"), "setContentsGravity:", ToNSString("resizeAspectFill"));

        // The same material and activity as the one Avalonia keeps behind the window.
        var material = CreateView("NSVisualEffectView", bounds);
        Send(material, "setMaterial:", 13); // NSVisualEffectMaterialHUDWindow
        Send(material, "setBlendingMode:", 1); // NSVisualEffectBlendingModeWithinWindow
        Send(material, "setAutoresizingMask:", SizesWithParent);

        Send(_glass, "addSubview:", _wallpaper);
        Send(_glass, "addSubview:", material);
        Send(_wallpaper, "release");
        Send(material, "release");
        Send(_glass, "setHidden:", 1);
        Send(_glass, "setAutoresizingMask:", SizesWithParent);
        Send(parent, "addSubview:positioned:relativeTo:", _glass, -1, avaloniaView); // NSWindowBelow

        // Only macOS says when the zoom back is over: WindowState changes before it when code asked for it.
        CFNotificationCenterAddObserver(CFNotificationCenterGetLocalCenter(), _glass, DidExitFullScreen,
            ToNSString("NSWindowDidExitFullScreenNotification"), window, DeliverImmediately);
    }

    private void Align(nint window, nint screen)
    {
        var screenFrame = GetRect(screen, "frame");
        var windowFrame = GetRect(window, "frame");
        Send(_wallpaper, "setFrame:", screenFrame with
        {
            X = screenFrame.X - windowFrame.X,
            Y = screenFrame.Y - windowFrame.Y,
        });
    }

    private void Show()
    {
        if (_fading is not null)
        {
            CancelFading();
            Send(Send(_glass, "layer"), "removeAllAnimations");
            Send(_glass, "setAlphaValue:", 1d);
        }
        _isShown = true;
        Send(_glass, "setHidden:", 0);
    }

    private static void OnDidExitFullScreen(nint center, nint glass, nint name, nint window, nint userInfo)
    {
        foreach (var (_, item) in Windows)
        {
            if (item._glass == glass)
                item.FadeOut();
        }
    }

    // Other windows may be behind this one again, so its own glass can look different.
    private void FadeOut()
    {
        Send(Send(_glass, "animator"), "setAlphaValue:", 0d);
        _fading = DispatcherTimer.RunOnce(Hide, FadeTime);
    }

    private void Hide()
    {
        CancelFading();
        _isShown = false;
        Send(_glass, "setHidden:", 1);
        Send(_glass, "setAlphaValue:", 1d);
    }

    private void Remove()
    {
        CancelFading();
        _source = default;
        _isShown = false;
        if (_glass == 0)
            return;

        CFNotificationCenterRemoveEveryObserver(CFNotificationCenterGetLocalCenter(), _glass);
        Send(_glass, "removeFromSuperview");
        Send(_glass, "release");
        _glass = _wallpaper = 0;
    }

    private void CancelFading()
    {
        _fading?.Dispose();
        _fading = null;
    }

    private static string? WallpaperPath(nint screen)
    {
        var url = Send(Send(objc_getClass("NSWorkspace"), "sharedWorkspace"), "desktopImageURLForScreen:", screen);
        var path = Marshal.PtrToStringUTF8(Send(Send(url, "path"), "UTF8String"));
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return path is not null && WindowMaterials.CanReadWallpaper(path, home) ? path : null;
    }

    /// <summary>A small copy of the wallpaper, which is blurred anyway, for the caller to release.</summary>
    private static nint ReadPicture(string path, bool isDark)
    {
        var pool = objc_autoreleasePoolPush();
        nint source = 0;
        try
        {
            if (path == DefaultWallpaper && !WindowMaterials.IsDefaultWallpaper(ReadWallpaperSettings()))
                return 0;

            source = CGImageSourceCreateWithURL(
                Send(objc_getClass("NSURL"), "fileURLWithPath:", ToNSString(path)), 0);
            var count = source == 0 ? 0 : CGImageSourceGetCount(source);
            if (count == 0)
                return 0;

            var options = Send(objc_getClass("NSMutableDictionary"), "dictionary");
            SetOption("kCGImageSourceCreateThumbnailFromImageAlways", 1);
            SetOption("kCGImageSourceCreateThumbnailWithTransform", 1);
            SetOption("kCGImageSourceThumbnailMaxPixelSize", 1024);
            // A wallpaper that follows the appearance has its light picture first and its dark one last.
            return CGImageSourceCreateThumbnailAtIndex(source, isDark ? count - 1 : 0, options);

            void SetOption(string name, nint value) => Send(options, "setObject:forKey:",
                Send(objc_getClass("NSNumber"), "numberWithInteger:", value), ToNSString(name));
        }
        finally
        {
            if (source != 0)
                CFRelease(source);
            objc_autoreleasePoolPop(pool);
        }
    }

    private static string? ReadWallpaperSettings()
    {
        var settings = Send(objc_getClass("NSDictionary"), "dictionaryWithContentsOfFile:", ToNSString(WallpaperSettings));
        if (settings == 0)
            return null;

        var xml = Send(objc_getClass("NSPropertyListSerialization"), "dataWithPropertyList:format:options:error:",
            settings, 100); // NSPropertyListXMLFormat_v1_0
        return Marshal.PtrToStringUTF8(Send(xml, "bytes"), (int)Send(xml, "length"));
    }

    private static nint CreateView(string className, Rect frame)
    {
        var view = Send(Send(objc_getClass(className), "alloc"), "initWithFrame:", frame);
        Send(view, "setWantsLayer:", 1);
        Send(Send(view, "layer"), "setMasksToBounds:", 1);
        return view;
    }

    // Asked for as an NSValue: returning a rect directly needs another entry point on Intel Macs.
    private static Rect GetRect(nint receiver, string property)
    {
        Rect rect = default;
        GetValue(Send(receiver, "valueForKey:", ToNSString(property)), sel_registerName("getValue:size:"),
            ref rect, Marshal.SizeOf<Rect>());
        return rect;
    }

    private static nint ToNSString(string text)
        => SendString(objc_getClass("NSString"), sel_registerName("stringWithUTF8String:"), text);

    private static nint Send(nint receiver, string selector) => Send(receiver, sel_registerName(selector));

    private static nint Send(nint receiver, string selector, nint value)
        => Send(receiver, sel_registerName(selector), value);

    private static nint Send(nint receiver, string selector, nint first, nint second, nint third = 0, nint fourth = 0)
        => Send(receiver, sel_registerName(selector), first, second, third, fourth);

    private static void Send(nint receiver, string selector, double value)
        => Send(receiver, sel_registerName(selector), value);

    private static nint Send(nint receiver, string selector, Rect value)
        => Send(receiver, sel_registerName(selector), value);

    // macOS also gives this path for a wallpaper it can't name, such as a moving one, an album or a colour.
    private const string DefaultWallpaper = "/System/Library/CoreServices/DefaultDesktop.heic";
    private const nint FullScreenStyle = 1 << 14; // NSWindowStyleMaskFullScreen
    private const nint SizesWithParent = 2 | 16; // NSViewWidthSizable | NSViewHeightSizable
    private const nint DeliverImmediately = 4; // CFNotificationSuspensionBehaviorDeliverImmediately
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string ImageIO = "/System/Library/Frameworks/ImageIO.framework/ImageIO";

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Rect(double X, double Y, double Width, double Height);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NotificationCallback(nint center, nint observer, nint name, nint sender, nint userInfo);

    [DllImport(ObjC)]
    private static extern nint objc_getClass(string name);
    [DllImport(ObjC)]
    private static extern nint sel_registerName(string name);
    [DllImport(ObjC)]
    private static extern nint objc_autoreleasePoolPush();
    [DllImport(ObjC)]
    private static extern void objc_autoreleasePoolPop(nint pool);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint Send(nint receiver, nint selector);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint Send(nint receiver, nint selector, nint value);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint Send(nint receiver, nint selector, nint first, nint second, nint third, nint fourth);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void Send(nint receiver, nint selector, double value);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint Send(nint receiver, nint selector, Rect value);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint SendString(nint receiver, nint selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void GetValue(nint receiver, nint selector, ref Rect value, nint size);
    [DllImport(CoreFoundation)]
    private static extern void CFRelease(nint value);
    [DllImport(CoreFoundation)]
    private static extern nint CFNotificationCenterGetLocalCenter();
    [DllImport(CoreFoundation)]
    private static extern void CFNotificationCenterAddObserver(nint center, nint observer,
        NotificationCallback callback, nint name, nint sender, nint suspensionBehavior);
    [DllImport(CoreFoundation)]
    private static extern void CFNotificationCenterRemoveEveryObserver(nint center, nint observer);
    [DllImport(ImageIO)]
    private static extern nint CGImageSourceCreateWithURL(nint url, nint options);
    [DllImport(ImageIO)]
    private static extern nint CGImageSourceGetCount(nint source);
    [DllImport(ImageIO)]
    private static extern nint CGImageSourceCreateThumbnailAtIndex(nint source, nint index, nint options);
}
