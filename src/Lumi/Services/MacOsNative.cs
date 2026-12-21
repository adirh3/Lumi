using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Lumi.Services;

/// <summary>
/// macOS-only native image integration via the Objective-C runtime. Packaged launches retain the Dock
/// icon from the <c>.app</c> bundle's <c>Info.plist</c> (<c>CFBundleIconFile</c>). Only unbundled launches
/// use the runtime Dock-icon fallback; overriding the bundle icon bypasses macOS's icon margins.
/// Status is a separate layer on the application's Dock tile, not a replacement application icon.
/// </summary>
[SupportedOSPlatform("macos")]
internal static class MacOsNative
{
    // objc_getClass / sel_registerName / objc_msgSend all live in libobjc; the NSData/NSImage/
    // NSApplication classes are already registered because Avalonia's macOS backend loads AppKit.
    private const string ObjC = "/usr/lib/libobjc.dylib";

    [DllImport(ObjC, EntryPoint = "objc_getClass")]
    private static extern IntPtr GetClass(string name);

    [DllImport(ObjC, EntryPoint = "sel_registerName")]
    private static extern IntPtr GetSelector(string name);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr MsgSend(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr MsgSend(IntPtr receiver, IntPtr selector, IntPtr arg1);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendVoid(nint receiver, nint selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendVoid(nint receiver, nint selector, nint value);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint SendString(nint receiver, nint selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NSSize(double Width, double Height);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern NSSize GetSize(nint receiver, nint selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SetSize(nint receiver, nint selector, NSSize size);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr MsgSendData(IntPtr receiver, IntPtr selector, IntPtr bytes, UIntPtr length);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr MsgSendRep(IntPtr receiver, IntPtr selector, UIntPtr arg1, IntPtr arg2);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern UIntPtr MsgSendReturnUInt(IntPtr receiver, IntPtr selector);

    // NSBitmapImageFileType.png — the value passed to -representationUsingType:properties:.
    private const int NSBitmapImageFileTypePng = 4;

    /// <summary>
    /// Sets an unbundled app's Dock icon from raw image bytes (PNG/TIFF/etc.). Best-effort: any failure
    /// leaves the current icon untouched. Must be called on the UI (main) thread.
    /// </summary>
    public static void TrySetDockIcon(byte[]? imageBytes)
    {
        if (imageBytes is not { Length: > 0 } || !OperatingSystem.IsMacOS())
            return;

        try
        {
            var app = MsgSend(GetClass("NSApplication"), GetSelector("sharedApplication"));
            var image = LoadImage(imageBytes);
            if (app == 0 || image == 0)
            {
                Trace.TraceWarning("[Dock] Cannot load the unbundled application icon.");
                return;
            }
            SendVoid(app, GetSelector("setApplicationIconImage:"), image);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            Trace.TraceWarning("[Dock] Cannot set the application icon: {0}", error.Message);
        }
    }

    /// <summary>Updates the one application tile on the main thread, even while all windows are hidden.</summary>
    internal static bool TrySetDockOverlay(byte[]? png, string? description)
    {
        if (!OperatingSystem.IsMacOS())
            return false;

        try
        {
            var app = MsgSend(GetClass("NSApplication"), GetSelector("sharedApplication"));
            var tile = MsgSend(app, GetSelector("dockTile"));
            if (tile == 0)
            {
                Trace.TraceWarning("[Dock] No application Dock tile is available.");
                return false;
            }

            nint content = 0;
            if (png is not null)
            {
                var icon = MsgSend(app, GetSelector("applicationIconImage"));
                var overlay = LoadImage(png);
                if (icon == 0 || overlay == 0)
                {
                    Trace.TraceWarning("[Dock] Cannot load the application icon or its status layer.");
                    return false;
                }
                if (description is not null)
                    SendVoid(overlay, GetSelector("setAccessibilityDescription:"),
                        SendString(GetClass("NSString"), GetSelector("stringWithUTF8String:"), description));

                var size = GetSize(tile, GetSelector("size"));
                content = ImageView(icon, size);
                var badge = ImageView(overlay, size);
                if (content == 0 || badge == 0)
                {
                    Trace.TraceWarning("[Dock] Cannot create the Dock tile views.");
                    return false;
                }
                SendVoid(content, GetSelector("addSubview:"), badge);
            }

            // The tile retains the view hierarchy. Passing nil restores the original, system-drawn tile.
            SendVoid(tile, GetSelector("setContentView:"), content);
            SendVoid(tile, GetSelector("display"));
            return true;
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            Trace.TraceWarning("[Dock] Cannot update the status: {0}", error.Message);
            return false;
        }
    }

    private static nint ImageView(nint image, NSSize size)
    {
        var view = MsgSend(GetClass("NSImageView"), GetSelector("imageViewWithImage:"), image);
        SetSize(view, GetSelector("setFrameSize:"), size);
        SendVoid(view, GetSelector("setAutoresizingMask:"), 2 | 16); // NSViewWidthSizable | NSViewHeightSizable
        SendVoid(view, GetSelector("setImageScaling:"), 3); // NSImageScaleProportionallyUpOrDown
        return view;
    }

    private static nint LoadImage(byte[] bytes)
    {
        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var data = MsgSendData(GetClass("NSData"), GetSelector("dataWithBytes:length:"),
                handle.AddrOfPinnedObject(), (nuint)bytes.Length);
            if (data == 0)
                return 0;
            var image = MsgSend(MsgSend(GetClass("NSImage"), GetSelector("alloc")), GetSelector("initWithData:"), data);
            return MsgSend(image, GetSelector("autorelease"));
        }
        finally
        {
            handle.Free();
        }
    }

    /// <summary>
    /// Converts arbitrary image bytes (notably macOS clipboard <c>public.tiff</c>) to PNG using AppKit's
    /// <c>NSBitmapImageRep</c>. Skia — the codec behind Avalonia's <c>Bitmap</c> — cannot decode TIFF, so
    /// macOS screenshots pasted from the clipboard must be transcoded to PNG first. Returns null off macOS
    /// or on any failure (best-effort). Safe to call from the UI thread.
    /// </summary>
    public static byte[]? TryConvertImageToPng(byte[]? imageBytes)
    {
        if (imageBytes is not { Length: > 0 } || !OperatingSystem.IsMacOS())
            return null;

        var handle = GCHandle.Alloc(imageBytes, GCHandleType.Pinned);
        try
        {
            var bytesPtr = handle.AddrOfPinnedObject();

            // NSData* src = [NSData dataWithBytes:imageBytes length:imageBytes.Length];
            var srcData = MsgSendData(
                GetClass("NSData"), GetSelector("dataWithBytes:length:"), bytesPtr, (UIntPtr)imageBytes.Length);
            if (srcData == IntPtr.Zero)
                return null;

            // NSBitmapImageRep* rep = [NSBitmapImageRep imageRepWithData:src];
            var rep = MsgSend(GetClass("NSBitmapImageRep"), GetSelector("imageRepWithData:"), srcData);
            if (rep == IntPtr.Zero)
                return null;

            // NSData* png = [rep representationUsingType:NSBitmapImageFileTypePNG properties:nil];
            var png = MsgSendRep(
                rep, GetSelector("representationUsingType:properties:"), (UIntPtr)NSBitmapImageFileTypePng, IntPtr.Zero);
            if (png == IntPtr.Zero)
                return null;

            // Copy [png bytes] / [png length] out while the autoreleased NSData is still alive.
            var pngPtr = MsgSend(png, GetSelector("bytes"));
            var pngLen = (ulong)MsgSendReturnUInt(png, GetSelector("length"));
            if (pngPtr == IntPtr.Zero || pngLen == 0 || pngLen > int.MaxValue)
                return null;

            var result = new byte[pngLen];
            Marshal.Copy(pngPtr, result, 0, (int)pngLen);
            return result;
        }
        catch
        {
            // Best-effort transcode; fall back to "no image" on any failure.
            return null;
        }
        finally
        {
            handle.Free();
        }
    }
}
