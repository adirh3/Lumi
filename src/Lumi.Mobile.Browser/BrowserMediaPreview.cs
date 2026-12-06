using Avalonia.Browser;
using Avalonia.Controls;
using Avalonia.Platform;
using Lumi.Mobile.Services;

namespace Lumi.Mobile.Browser;

internal sealed class BrowserMediaPlayer : IMediaPreviewPlayer
{
    public bool CanPlay(string fileName) => BrowserInterop.CanPlayMedia(fileName);

    public Control Create(string path, string fileName, Action failed) =>
        new BrowserMediaPreview(path, fileName, failed);
}

internal sealed class BrowserMediaPreview(string path, string fileName, Action failed) : NativeControlHost
{
    // A player reports a file it can't decode by id, and a destroyed player is no longer listed.
    private static readonly Dictionary<int, Action> Failures = [];
    private static int _lastId;
    private byte[]? _bytes = File.ReadAllBytes(path);
    private int _id;

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        _id = ++_lastId;
        Failures[_id] = failed;
        try
        {
            // The player keeps its own Blob, so the heap need not hold the file while it plays.
            var bytes = _bytes ?? File.ReadAllBytes(path);
            _bytes = null;
            return new JSObjectControlHandle(BrowserInterop.CreateMediaPreview(_id, bytes, fileName));
        }
        catch
        {
            Failures.Remove(_id);
            throw;
        }
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        Failures.Remove(_id);
        if (control is JSObjectControlHandle handle)
            BrowserInterop.DestroyMediaPreview(handle.Object);
        base.DestroyNativeControlCore(control);
    }

    internal static void Fail(int id)
    {
        if (Failures.Remove(id, out var onFailed))
            onFailed();
    }
}
