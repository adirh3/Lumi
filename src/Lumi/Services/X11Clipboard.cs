using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.X11.Interop;

namespace Lumi.Services;

/// <summary>
/// Avoids Avalonia's ASCII STRING target, which GNOME prefers when bridging to Wayland.
/// GTK serves explicit targets on its existing X11 connection without mapping a window.
/// </summary>
internal sealed class X11Clipboard(
    IClipboard fallback, Func<Func<bool>, Task<bool>> invokeGtk, Func<Task<bool>>? initializeGtk = null) : IClipboard
{
    private static readonly Lazy<Task<bool>> GtkInitialized = new(() => InitializeGtkAsync(
        async () => { await GtkInteropHelper.RunOnGlibThread(() => true).ConfigureAwait(false); }));
    private readonly Lazy<Task<bool>> _gtkAvailable = new(initializeGtk ?? (() => GtkInitialized.Value));
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private IAsyncDataTransfer? _lastDataTransfer;

    public X11Clipboard(IClipboard fallback) : this(fallback, RunOnGtkThreadAsync) { }

    internal static bool IsWaylandSession(string? sessionType) =>
        string.Equals(sessionType, "wayland", StringComparison.OrdinalIgnoreCase);

    internal static void Install()
    {
        var manager = AvaloniaLocator.Current.GetService<IPlatformClipboardManagerImpl>();
        if (manager?.TryGetClipboard(ClipboardType.Default) is not { } clipboard)
            throw new InvalidOperationException("The system clipboard is unavailable.");

        AvaloniaLocator.CurrentMutable.Bind<IPlatformClipboardManagerImpl>()
            .ToConstant(new ClipboardManager(manager, new X11Clipboard(clipboard)));
    }

    public async Task<IAsyncDataTransfer?> TryGetDataAsync()
    {
        var data = _lastDataTransfer;
        var native = await fallback.TryGetDataAsync();
        try
        {
            if (native is null || data is null ||
                !data.Formats.Any(format => format.Kind == DataFormatKind.InProcess) ||
                !ReferenceEquals(data, await TryGetInProcessDataAsync()))
                return native;

            var items = new List<IAsyncDataTransferItem>();
            foreach (var item in data.Items)
            {
                var values = new Dictionary<DataFormat, object?>();
                foreach (var format in item.Formats.Where(format => format.Kind == DataFormatKind.InProcess))
                    values[format] = await item.TryGetRawAsync(format);
                if (values.Count > 0)
                    items.Add(new InProcessItem(values));
            }
            // Recheck ownership after asynchronous providers have produced their values.
            return ReferenceEquals(data, await TryGetInProcessDataAsync())
                ? new ClipboardRead(native, items) : native;
        }
        catch
        {
            native?.Dispose();
            throw;
        }
    }

    public async Task<IAsyncDataTransfer?> TryGetInProcessDataAsync()
    {
        if (_lastDataTransfer is not { } data)
            return await fallback.TryGetInProcessDataAsync();

        if (await invokeGtk(() => Native.IsOwner(data)))
            return data;

        if (ReferenceEquals(_lastDataTransfer, data))
            _lastDataTransfer = null;
        return null;
    }

    public async Task FlushAsync()
    {
        await _writeLock.WaitAsync();
        try
        {
            if (!await _gtkAvailable.Value)
            {
                await fallback.FlushAsync();
                return;
            }
            await invokeGtk(() =>
            {
                Native.gtk_clipboard_store(Native.Clipboard);
                return true;
            });
        }
        finally { _writeLock.Release(); }
    }

    public async Task ClearAsync()
    {
        await _writeLock.WaitAsync();
        try
        {
            _lastDataTransfer?.Dispose();
            _lastDataTransfer = null;
            if (await _gtkAvailable.Value)
            {
                await invokeGtk(() =>
                {
                    Native.gtk_clipboard_clear(Native.Clipboard);
                    return true;
                });
            }
            await fallback.ClearAsync();
        }
        finally { _writeLock.Release(); }
    }

    public async Task SetDataAsync(IAsyncDataTransfer? dataTransfer)
    {
        if (dataTransfer is null)
        {
            await ClearAsync();
            return;
        }
        await _writeLock.WaitAsync();
        try
        {
            if (dataTransfer.Formats.All(format => format.Kind == DataFormatKind.InProcess) ||
                !await _gtkAvailable.Value)
            {
                await fallback.SetDataAsync(dataTransfer);
                _lastDataTransfer = null;
                return;
            }
            var formats = await CaptureAsync(dataTransfer);
            var store = dataTransfer.Formats.All(DataFormat.Text.Equals) &&
                Encoding.UTF8.GetCharCount(formats["UTF8_STRING"]) <= 32 * 1024;
            await invokeGtk(() =>
            {
                Native.Set(formats, dataTransfer, store);
                return true;
            });
            _lastDataTransfer = dataTransfer;
        }
        finally { _writeLock.Release(); }
    }

    private static Task<bool> RunOnGtkThreadAsync(Func<bool> callback) =>
        GtkInteropHelper.RunOnGlibThread(callback);

    internal static async Task<bool> InitializeGtkAsync(Func<Task> initialize)
    {
        var display = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
        try
        {
            await initialize().ConfigureAwait(false);
            return true;
        }
        catch (Win32Exception error)
        {
            Trace.TraceWarning($"[Clipboard] GTK X11 initialization failed; using Avalonia's clipboard: {error}");
            return false;
        }
        finally
        {
            // Avalonia forces GTK onto X11 by changing the process environment.
            if (Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") ==
                "/proc/fake-display-to-prevent-wayland-initialization-by-gtk3")
                Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", display);
        }
    }

    private sealed class ClipboardRead(IAsyncDataTransfer native, IReadOnlyList<IAsyncDataTransferItem> local)
        : IAsyncDataTransfer
    {
        public IReadOnlyList<IAsyncDataTransferItem> Items { get; } = [.. native.Items, .. local];
        public IReadOnlyList<DataFormat> Formats { get; } =
            [.. native.Formats.Concat(local.SelectMany(item => item.Formats)).Distinct()];
        public void Dispose() => native.Dispose();
    }

    private sealed class InProcessItem(Dictionary<DataFormat, object?> values) : IAsyncDataTransferItem
    {
        public IReadOnlyList<DataFormat> Formats { get; } = [.. values.Keys];
        public Task<object?> TryGetRawAsync(DataFormat format) => Task.FromResult(values.GetValueOrDefault(format));
    }

    internal static async Task<Dictionary<string, byte[]>> CaptureAsync(IAsyncDataTransfer data)
    {
        var formats = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var format in data.Formats)
        {
            if (format.Kind == DataFormatKind.InProcess)
                continue;
            if (DataFormat.Text.Equals(format))
            {
                var bytes = Encoding.UTF8.GetBytes(await data.TryGetTextAsync()
                    ?? throw new InvalidDataException("Clipboard text is unavailable."));
                formats["UTF8_STRING"] = bytes;
                formats["text/plain;charset=utf-8"] = bytes;
                formats["text/plain"] = bytes;
            }
            else if (DataFormat.File.Equals(format))
            {
                var files = await data.TryGetValuesAsync(DataFormat.File)
                    ?? throw new InvalidDataException("Clipboard files are unavailable.");
                formats["text/uri-list"] = Encoding.UTF8.GetBytes(
                    string.Concat(files.Select(file => file.Path.AbsoluteUri + "\r\n")));
            }
            else if (DataFormat.Bitmap.Equals(format))
            {
                var bitmap = await data.TryGetValueAsync(DataFormat.Bitmap)
                    ?? throw new InvalidDataException("The clipboard image is unavailable.");
                using var stream = new MemoryStream();
                bitmap.Save(stream, PngBitmapEncoderOptions.Default);
                formats["image/png"] = stream.ToArray();
            }
            else if (format is DataFormat<string> text && format.Kind is DataFormatKind.Platform or DataFormatKind.Application)
            {
                formats[format.ToSystemName("application/avn-fmt.")] =
                    Encoding.UTF8.GetBytes(await data.TryGetValueAsync(text)
                        ?? throw new InvalidDataException($"Clipboard format {format.Identifier} is unavailable."));
            }
            else if (format is DataFormat<byte[]> bytes && format.Kind is DataFormatKind.Platform or DataFormatKind.Application)
            {
                formats[format.ToSystemName("application/avn-fmt.")] = (await data.TryGetValueAsync(bytes)
                    ?? throw new InvalidDataException($"Clipboard format {format.Identifier} is unavailable.")).ToArray();
            }
            else
                throw new NotSupportedException($"The X11 clipboard cannot export {format.Identifier}.");
        }
        return formats;
    }

    private sealed class ClipboardManager(IPlatformClipboardManagerImpl fallback, IClipboard clipboard)
        : IPlatformClipboardManagerImpl
    {
        public IClipboard? TryGetClipboard(ClipboardType type) =>
            type == ClipboardType.Default ? clipboard : fallback.TryGetClipboard(type);
    }

    private static class Native
    {
        private static readonly GetData Get = OnGetData;
        private static readonly ClearData Clear = OnClear;
        private static readonly SelectionRequest Request = OnSelectionRequest;
        private static KeyValuePair<string, byte[]>[] _formats = [];
        private static readonly Dictionary<IntPtr, byte[]> _xFormats = [];
        private static IAsyncDataTransfer? _data;
        private static IntPtr _owner;
        private static IntPtr _widget;
        private static IntPtr _display;
        private static IntPtr _xDisplay;
        private static uint _timestamp;
        private static int _maximumRequestBytes;

        internal static IntPtr Clipboard => gtk_clipboard_get(gdk_atom_intern("CLIPBOARD", false));

        internal static bool IsOwner(IAsyncDataTransfer data) =>
            ReferenceEquals(_data, data) && _owner != IntPtr.Zero &&
            gdk_selection_owner_get(gdk_atom_intern("CLIPBOARD", false)) == _owner;

        internal static void Set(Dictionary<string, byte[]> formats, IAsyncDataTransfer data, bool store)
        {
            var snapshot = formats.ToArray();
            var targets = snapshot.Select((entry, index) => new TargetEntry
            {
                Target = entry.Key,
                Info = (uint)index
            }).ToArray();
            // GTK may invoke the old clear callback synchronously while replacing ownership.
            if (gtk_clipboard_set_with_data(Clipboard, targets, (uint)targets.Length, Get, Clear, IntPtr.Zero) == 0)
                throw new IOException("GTK refused X11 clipboard ownership.");
            _formats = snapshot;
            _data = data;
            _owner = gdk_selection_owner_get(gdk_atom_intern("CLIPBOARD", false));
            PrepareLargeTransfers();
            gtk_clipboard_set_can_store(Clipboard, targets, targets.Length);
            gdk_display_flush(gdk_display_get_default());
            // Match Avalonia's automatic persistence for small, text-only copies.
            if (store)
                gtk_clipboard_store(Clipboard);
        }

        private static IntPtr Atom(string name) =>
            gdk_x11_atom_to_xatom_for_display(_display, gdk_atom_intern(name, false));

        private static void PrepareLargeTransfers()
        {
            _display = gdk_display_get_default();
            _xDisplay = gdk_x11_display_get_xdisplay(_display);
            var maximum = XExtendedMaxRequestSize(_xDisplay);
            if (maximum == 0)
                maximum = XMaxRequestSize(_xDisplay);
            _maximumRequestBytes = checked((int)(maximum * 4 - 128));
            if (_maximumRequestBytes <= 0)
                throw new IOException("The X11 server returned an invalid request size.");

            _xFormats.Clear();
            foreach (var (name, bytes) in _formats)
                _xFormats[Atom(name)] = bytes;

            gdk_window_get_user_data(_owner, out var widget);
            if (_widget != widget)
            {
                if (_widget != IntPtr.Zero)
                    throw new IOException("The GTK clipboard owner widget changed unexpectedly.");
                if (widget == IntPtr.Zero || g_signal_connect_data(widget, "selection-request-event",
                        Request, IntPtr.Zero, IntPtr.Zero, 0) == 0)
                    throw new IOException("Could not connect the X11 selection request handler.");
                _widget = widget;
            }

            // Keep an exact acquisition time for TIMESTAMP conversions inside MULTIPLE.
            _timestamp = gdk_x11_get_server_time(_owner);
            if (!gdk_selection_owner_set(_owner, gdk_atom_intern("CLIPBOARD", false), _timestamp, false))
                throw new IOException("GTK refused X11 clipboard ownership.");
        }

        private static int OnSelectionRequest(IntPtr widget, ref SelectionEvent request, IntPtr userData)
        {
            if (request.Selection != gdk_atom_intern("CLIPBOARD", false) || _data is null)
                return 0;

            var target = gdk_x11_atom_to_xatom_for_display(_display, request.Target);
            // GTK caps INCR chunks at 256 KiB. Mutter can lose a pending read at that
            // boundary. Assemble large properties before notifying the requestor instead.
            if (target != Atom("MULTIPLE") && target != Atom("TIMESTAMP") &&
                (!_xFormats.TryGetValue(target, out var bytes) || bytes.Length <= 262144))
                return 0;

            var property = request.Property == IntPtr.Zero ? request.Target : request.Property;
            var xProperty = gdk_x11_atom_to_xatom_for_display(_display, property);
            var window = gdk_x11_window_get_xid(request.Requestor);
            gdk_x11_display_error_trap_push(_display);
            try
            {
                if (!WriteProperty(window, target, xProperty, allowMultiple: true))
                    property = IntPtr.Zero;
            }
            catch (Exception error)
            {
                property = IntPtr.Zero;
                Trace.TraceError($"[Clipboard] Could not serve X11 clipboard data: {error}");
            }
            finally
            {
                var error = gdk_x11_display_error_trap_pop(_display);
                if (error != 0)
                {
                    property = IntPtr.Zero;
                    Trace.TraceWarning($"[Clipboard] X11 property conversion failed with error {error}.");
                }
            }
            gdk_x11_display_error_trap_push(_display);
            gdk_selection_send_notify_for_display(_display, request.Requestor, request.Selection,
                request.Target, property, request.Time);
            gdk_x11_display_error_trap_pop_ignored(_display);
            gdk_display_flush(_display);
            return 1;
        }

        private static bool WriteProperty(IntPtr window, IntPtr target, IntPtr property, bool allowMultiple)
        {
            if (property == IntPtr.Zero)
                return false;
            if (_xFormats.TryGetValue(target, out var bytes))
            {
                var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
                try
                {
                    for (var offset = 0; offset < bytes.Length || offset == 0;)
                    {
                        var length = Math.Min(_maximumRequestBytes, bytes.Length - offset);
                        XChangeProperty(_xDisplay, window, property, target, 8, offset == 0 ? 0 : 2,
                            IntPtr.Add(handle.AddrOfPinnedObject(), offset), length);
                        if (length == 0)
                            break;
                        offset += length;
                    }
                }
                finally { handle.Free(); }
                return true;
            }
            if (target == Atom("TARGETS"))
            {
                var targets = new[] { Atom("TARGETS"), Atom("TIMESTAMP"), Atom("MULTIPLE"), Atom("SAVE_TARGETS") }
                    .Concat(_xFormats.Keys).ToArray();
                XChangeAtoms(_xDisplay, window, property, Atom("ATOM"), 32, 0, targets, targets.Length);
                return true;
            }
            if (target == Atom("TIMESTAMP"))
            {
                XChangeAtoms(_xDisplay, window, property, Atom("INTEGER"), 32, 0,
                    [new IntPtr(_timestamp)], 1);
                return true;
            }
            if (target == Atom("SAVE_TARGETS"))
                return true;
            if (target != Atom("MULTIPLE") || !allowMultiple)
                return false;

            var status = XGetWindowProperty(_xDisplay, window, property, 0, 8192, false, Atom("ATOM_PAIR"),
                out var type, out var format, out var count, out var remaining, out var pairs);
            try
            {
                if (status != 0 || type != Atom("ATOM_PAIR") || format != 32 ||
                    remaining != 0 || count <= 0 || count % 2 != 0 || count > 8192)
                    return false;
                var values = new IntPtr[checked((int)count)];
                Marshal.Copy(pairs, values, 0, values.Length);
                for (var i = 0; i < values.Length; i += 2)
                {
                    if (values[i + 1] == property ||
                        !WriteProperty(window, values[i], values[i + 1], allowMultiple: false))
                        values[i + 1] = IntPtr.Zero;
                }
                XChangeAtoms(_xDisplay, window, property, Atom("ATOM_PAIR"), 32, 0, values, values.Length);
                return true;
            }
            finally
            {
                if (pairs != IntPtr.Zero)
                    XFree(pairs);
            }
        }

        private static void OnGetData(IntPtr clipboard, IntPtr selection, uint info, IntPtr userData)
        {
            try
            {
                var (target, bytes) = _formats[info];
                gtk_selection_data_set(selection, gdk_atom_intern(target, false), 8, bytes, bytes.Length);
            }
            catch (Exception error)
            {
                Trace.TraceError($"[Clipboard] Could not serve X11 clipboard data: {error}");
            }
        }

        private static void OnClear(IntPtr clipboard, IntPtr userData)
        {
            _formats = [];
            _data = null;
            _owner = IntPtr.Zero;
            _xFormats.Clear();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SelectionEvent
        {
            public int Type;
            public IntPtr Window;
            public sbyte SendEvent;
            public IntPtr Selection, Target, Property;
            public uint Time;
            public IntPtr Requestor;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int SelectionRequest(IntPtr widget, ref SelectionEvent request, IntPtr userData);

        [DllImport("libgobject-2.0.so.0", CallingConvention = CallingConvention.Cdecl)]
        private static extern ulong g_signal_connect_data(IntPtr instance, string signal, SelectionRequest handler,
            IntPtr data, IntPtr destroy, int flags);

        [DllImport("libgdk-3.so.0")]
        private static extern void gdk_window_get_user_data(IntPtr window, out IntPtr data);
        [DllImport("libgdk-3.so.0")]
        private static extern IntPtr gdk_x11_display_get_xdisplay(IntPtr display);
        [DllImport("libgdk-3.so.0")]
        private static extern IntPtr gdk_x11_atom_to_xatom_for_display(IntPtr display, IntPtr atom);
        [DllImport("libgdk-3.so.0")]
        private static extern IntPtr gdk_x11_window_get_xid(IntPtr window);
        [DllImport("libgdk-3.so.0")]
        private static extern uint gdk_x11_get_server_time(IntPtr window);
        [DllImport("libgdk-3.so.0")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool gdk_selection_owner_set(IntPtr owner, IntPtr selection, uint time,
            [MarshalAs(UnmanagedType.Bool)] bool sendEvent);
        [DllImport("libgdk-3.so.0")]
        private static extern void gdk_selection_send_notify_for_display(IntPtr display, IntPtr requestor,
            IntPtr selection, IntPtr target, IntPtr property, uint time);
        [DllImport("libgdk-3.so.0")]
        private static extern void gdk_x11_display_error_trap_push(IntPtr display);
        [DllImport("libgdk-3.so.0")]
        private static extern int gdk_x11_display_error_trap_pop(IntPtr display);
        [DllImport("libgdk-3.so.0")]
        private static extern void gdk_x11_display_error_trap_pop_ignored(IntPtr display);
        [DllImport("libX11.so.6")]
        private static extern nint XExtendedMaxRequestSize(IntPtr display);
        [DllImport("libX11.so.6")]
        private static extern nint XMaxRequestSize(IntPtr display);
        [DllImport("libX11.so.6")]
        private static extern int XChangeProperty(IntPtr display, IntPtr window, IntPtr property, IntPtr type,
            int format, int mode, IntPtr data, int count);
        [DllImport("libX11.so.6", EntryPoint = "XChangeProperty")]
        private static extern int XChangeAtoms(IntPtr display, IntPtr window, IntPtr property, IntPtr type,
            int format, int mode, [In] IntPtr[] data, int count);
        [DllImport("libX11.so.6")]
        private static extern int XGetWindowProperty(IntPtr display, IntPtr window, IntPtr property,
            nint offset, nint length, [MarshalAs(UnmanagedType.Bool)] bool delete, IntPtr requestedType,
            out IntPtr actualType, out int actualFormat, out nint count, out nint remaining, out IntPtr data);
        [DllImport("libX11.so.6")]
        private static extern int XFree(IntPtr data);

        [StructLayout(LayoutKind.Sequential)]
        private struct TargetEntry
        {
            [MarshalAs(UnmanagedType.LPUTF8Str)]
            public string Target;
            public uint Flags;
            public uint Info;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void GetData(IntPtr clipboard, IntPtr selection, uint info, IntPtr userData);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void ClearData(IntPtr clipboard, IntPtr userData);

        [DllImport("libgdk-3.so.0")]
        private static extern IntPtr gdk_atom_intern([MarshalAs(UnmanagedType.LPUTF8Str)] string name, bool onlyIfExists);

        [DllImport("libgdk-3.so.0")]
        private static extern IntPtr gdk_display_get_default();

        [DllImport("libgdk-3.so.0")]
        private static extern IntPtr gdk_selection_owner_get(IntPtr selection);

        [DllImport("libgdk-3.so.0")]
        private static extern void gdk_display_flush(IntPtr display);

        [DllImport("libgtk-3.so.0")]
        private static extern IntPtr gtk_clipboard_get(IntPtr selection);

        [DllImport("libgtk-3.so.0")]
        private static extern int gtk_clipboard_set_with_data(IntPtr clipboard, [In] TargetEntry[] targets,
            uint count, GetData get, ClearData clear, IntPtr userData);

        [DllImport("libgtk-3.so.0")]
        private static extern void gtk_clipboard_set_can_store(IntPtr clipboard, [In] TargetEntry[] targets, int count);

        [DllImport("libgtk-3.so.0")]
        internal static extern void gtk_clipboard_store(IntPtr clipboard);

        [DllImport("libgtk-3.so.0")]
        internal static extern void gtk_clipboard_clear(IntPtr clipboard);

        [DllImport("libgtk-3.so.0")]
        private static extern void gtk_selection_data_set(IntPtr selection, IntPtr type, int format,
            byte[] data, int length);
    }
}
