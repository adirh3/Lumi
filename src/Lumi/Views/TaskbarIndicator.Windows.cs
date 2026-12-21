#if WINDOWS
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Controls;
using Lumi.Services;
using Lumi.ViewModels;

namespace Lumi.Views;

/// <summary>Keep each Windows taskbar button in sync with the app-wide inbox and activity.</summary>
[SupportedOSPlatform("windows")]
internal sealed class TaskbarIndicator
{
    private readonly Window _window;
    private readonly MainViewModel _main;
    private readonly nint _hwnd;
    private readonly uint _buttonCreated;
    private ITaskbarList3? _taskbar;
    private TaskbarStatusObserver? _observer;
    private bool _working;

    internal static void Attach(Window window, MainViewModel main)
    {
        if (window.TryGetPlatformHandle() is { HandleDescriptor: "HWND", Handle: var hwnd } && hwnd != 0)
            _ = new TaskbarIndicator(window, main, hwnd);
    }

    private TaskbarIndicator(Window window, MainViewModel main, nint hwnd)
    {
        _window = window;
        _main = main;
        _hwnd = hwnd;
        _buttonCreated = RegisterWindowMessage("TaskbarButtonCreated");
        if (_buttonCreated == 0)
        {
            Trace.TraceWarning("[Taskbar] Cannot register the button notification: {0}", Marshal.GetLastPInvokeError());
            return;
        }

        Win32Properties.AddWndProcHookCallback(window, OnMessage);
        window.Closed += OnClosed;
        window.ScalingChanged += OnScalingChanged;
    }

    private nint OnMessage(nint hwnd, uint message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == _buttonCreated)
        {
            // Also sent when Explorer restarts or the window returns from the tray.
            _working = false;
            _observer?.Dispose();
            _observer = new TaskbarStatusObserver(_main, Apply);
        }
        return 0;
    }

    private void OnScalingChanged(object? sender, EventArgs e) => _observer?.Invalidate();

    private bool Apply(TaskbarStatus status)
    {
        if (!_window.IsVisible || !_window.ShowInTaskbar)
            return false;

        try
        {
            if (_taskbar is null)
            {
                var taskbar = (ITaskbarList3)new TaskbarList();
                taskbar.HrInit();
                _taskbar = taskbar;
            }

            // Let Windows animate progress, independently of the (static) notification badge.
            if (_working != status.IsWorking)
            {
                _taskbar.SetProgressState(_hwnd, status.IsWorking ? Progress.Indeterminate : Progress.None);
                _working = status.IsWorking;
            }

            if (status == default)
                _taskbar.SetOverlayIcon(_hwnd, 0, null);
            else
            {
                var size = (int)Math.Round(16 * _window.RenderScaling);
                using var art = AppIconArt.RenderTaskbarBadge(size, status.NeedsYou, status.UnreadBadge);
                using var bitmap = new System.Drawing.Bitmap(size, size, art.RowBytes,
                    System.Drawing.Imaging.PixelFormat.Format32bppPArgb, art.GetPixels());
                var icon = bitmap.GetHicon();
                try { _taskbar.SetOverlayIcon(_hwnd, icon, status.Description); }
                finally { DestroyIcon(icon); } // Explorer keeps its own copy.
            }
            return true;
        }
        catch (Exception error) when (error is ExternalException or InvalidCastException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("[Taskbar] Failed to update the indicator: {0}", error.Message);
            return false;
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _observer?.Dispose();
        _window.ScalingChanged -= OnScalingChanged;
        _window.Closed -= OnClosed;
        Win32Properties.RemoveWndProcHookCallback(_window, OnMessage);
        if (_taskbar is not null)
            Marshal.ReleaseComObject(_taskbar);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterWindowMessage(string name);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint icon);

    private enum Progress { None, Indeterminate }

    [ComImport, Guid("56FDF344-FD6D-11D0-958A-006097C9A090")]
    private class TaskbarList { }

    [ComImport, Guid("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEFAF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList3
    {
        void HrInit();
        void AddTab(nint hwnd);
        void DeleteTab(nint hwnd);
        void ActivateTab(nint hwnd);
        void SetActiveAlt(nint hwnd);
        void MarkFullscreenWindow(nint hwnd, bool fullscreen);
        void SetProgressValue(nint hwnd, ulong completed, ulong total);
        void SetProgressState(nint hwnd, Progress progress);
        void RegisterTab(nint tab, nint owner);
        void UnregisterTab(nint tab);
        void SetTabOrder(nint tab, nint before);
        void SetTabActive(nint tab, nint owner, uint reserved);
        void ThumbBarAddButtons(nint hwnd, uint count, nint buttons);
        void ThumbBarUpdateButtons(nint hwnd, uint count, nint buttons);
        void ThumbBarSetImageList(nint hwnd, nint images);
        void SetOverlayIcon(nint hwnd, nint icon, [MarshalAs(UnmanagedType.LPWStr)] string? description);
    }
}
#endif
