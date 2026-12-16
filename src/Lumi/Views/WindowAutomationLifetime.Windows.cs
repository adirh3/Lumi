#if WINDOWS
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;

namespace Lumi.Views;

// Avalonia 12.2.1 clears UIA's event map on WM_DESTROY but native clients can still
// retain each child provider, its peer and the entire window. Disconnecting just the
// root isn't enough. See AvaloniaUI/Avalonia#23093.
[SupportedOSPlatform("windows")]
internal static class WindowAutomationLifetime
{
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_GETOBJECT = 0x003D;
    private const int UiaRootObjectId = -25;
    private const uint ISMEX_SEND = 1, ISMEX_REPLIED = 8;
    private static readonly Lazy<Action<AutomationPeer>?> Disconnect = new(Bind);

    [DllImport("user32.dll")]
    private static extern uint InSendMessageEx(nint reserved);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessageW(nint hwnd, uint message, nint wParam, nint lParam);

    internal static void Attach(Window window, AutomationPeer root)
    {
        var destroying = false;
        Win32Properties.AddWndProcHookCallback(window, OnMessage);
        nint OnMessage(nint hwnd, uint message, nint wParam, nint lParam, ref bool handled)
        {
            // COM refuses outbound calls while another thread blocks in SendMessage.
            // Let the original close (including cancellation) run once outside that call.
            if (message == WM_CLOSE && (InSendMessageEx(0) & (ISMEX_SEND | ISMEX_REPLIED)) == ISMEX_SEND)
            {
                handled = PostMessageW(hwnd, message, wParam, lParam);
                if (!handled)
                    Trace.TraceWarning("[UI Automation] Cannot post WM_CLOSE: {0}", Marshal.GetLastPInvokeError());
            }
            // Closing can be cancelled. After Closed the providers can no longer resolve
            // their HWND. Never return the provider to a reentrant request during release.
            else if (message == WM_DESTROY && !destroying)
            {
                destroying = true;
                Disconnect.Value?.Invoke(root);
            }
            else if (destroying && message == WM_GETOBJECT && lParam == UiaRootObjectId)
                handled = true;
            return 0;
        }
    }

    // The Win32 backend exposes neither its node table nor its generated COM marshaller.
    // Bind once to the pinned backend; don't create peers or marshal a different COM identity.
    private static Action<AutomationPeer>? Bind()
    {
        var node = Type.GetType("Avalonia.Win32.Automation.AutomationNode, Avalonia.Win32.Automation");
        var api = Type.GetType("Avalonia.Win32.Automation.Interop.UiaCoreProviderApi, Avalonia.Win32.Automation");
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        if (node?.GetField("s_nodes", flags)?.GetValue(null) is { } table
            && api?.GetMethod("UiaDisconnectProvider", flags | BindingFlags.Public) is { } disconnect)
        {
            var bind = typeof(WindowAutomationLifetime).GetMethod(nameof(BindNodes), flags)!;
            return (Action<AutomationPeer>?)bind.MakeGenericMethod(node).Invoke(null, [table, disconnect]);
        }
        Trace.TraceWarning("[UI Automation] Cannot release the window's providers with this Avalonia backend.");
        return null;
    }

    private static Action<AutomationPeer> BindNodes<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TNode>(
        ConditionalWeakTable<AutomationPeer, TNode> nodes, MethodInfo method) where TNode : class
    {
        var disconnect = method.CreateDelegate<Func<TNode, int>>();
        return root =>
        {
            if (!nodes.TryGetValue(root, out var rootNode)) return;
            // The automation tree includes nonvisual peers, e.g. window decorations.
            // Snapshot only this root's existing providers before calling out to COM.
            var children = new List<TNode>();
            foreach (var (peer, node) in nodes)
                if (peer != root && RootOf(peer) == root) children.Add(node);
            children.Add(rootNode);
            foreach (var node in children)
            {
                var hr = disconnect(node);
                if (hr < 0) Trace.TraceWarning("[UI Automation] Disconnect failed: 0x{0:X8}.", hr);
            }
        };
    }

    private static AutomationPeer RootOf(AutomationPeer peer)
    {
        while (peer.GetProvider<IRootProvider>() is null && peer.GetParent() is { } parent)
            peer = parent;
        return peer;
    }
}
#endif
