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
        private (string Path, long Length)? _download;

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

        internal void DownloadFinished(BrowserService tab, string path, long length)
        {
            if (IsEnding || !ReferenceEquals(tab, _owner._activeTab) || length is < 0 or > RemoteProtocol.MaxDownloadBytes)
                return;
            _download = (path, length);
            Publish(_state with { Download = new RemoteBrowserDownload(Guid.NewGuid(), Path.GetFileName(path), length) });
        }

        internal (string Path, long Length, CancellationToken Token)? GetDownload(Guid id) =>
            _state.Download?.Id == id && _download is { } file && !IsEnding ? (file.Path, file.Length, _lifetime) : null;
    }
}
#endif
