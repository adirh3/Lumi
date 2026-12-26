#if WINDOWS
using Lumi.Models;
using Lumi.Remote.Protocol;

namespace Lumi.Services;

public sealed partial class BrowserService
{
    internal LiveView? GetLiveView(RemotePairedDevice device) =>
        _liveView is { IsEnding: false } view && view.BelongsTo(device) ? view : null;

    internal sealed partial class LiveView
    {
        private int _fileNode;
        private readonly Dictionary<string, (string Path, RemoteBrowserDownload Offer)> _downloads = [];

        internal bool BelongsTo(RemotePairedDevice device) =>
            device.AllowLiveBrowser && _device.DeviceId == device.DeviceId && _device.PairedAt == device.PairedAt;

        internal CancellationToken? UploadLifetime(Guid field) =>
            !IsEnding && !Watching && _state.FileField == field ? _lifetime : null;

        // The path comes only from the server's just-completed upload, never from a phone or a web page.
        internal async Task<bool> AttachFileAsync(Guid field, string uploadedPath)
        {
            Sync();
            if (IsEnding || Watching || _state.FileField != field || _target is not { Page: { } page } target)
                return false;
            Publish(_state with { FileField = null });
            await page.CallDevToolsProtocolMethodAsync("DOM.setFileInputFiles",
                $$"""{"backendNodeId":{{_fileNode}},"files":[{{JsonQuote(uploadedPath)}}]}""")
                .WaitAsync(TimeSpan.FromSeconds(5), _lifetime);
            return !IsEnding && target == _target;
        }

        internal void DownloadFinished(string tabId, string path, long length)
        {
            if (IsEnding || length is < 0 or > RemoteProtocol.MaxDownloadBytes)
                return;
            _downloads[tabId] = (path, new RemoteBrowserDownload(Guid.NewGuid(), Path.GetFileName(path), length));
            if (tabId == _state.TabId)
                Sync();
        }

        internal void ForgetDownload(string tabId) => _downloads.Remove(tabId);

        internal (string Path, long Length, CancellationToken Token)? GetDownload(Guid id) =>
            !IsEnding && _downloads.TryGetValue(_state.TabId, out var file) && file.Offer.Id == id
                ? (file.Path, file.Offer.Length, _lifetime) : null;
    }
}
#endif
