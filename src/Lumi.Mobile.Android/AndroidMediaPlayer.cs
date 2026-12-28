using Android.Views;
using Android.Widget;
using AndroidX.Media3.Common;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.UI;
using Avalonia.Android;
using Avalonia.Controls;
using Avalonia.Platform;
using Lumi.Mobile.Services;
using AndroidContext = global::Android.Content.Context;
using MediaItem = AndroidX.Media3.Common.MediaItem;

namespace Lumi.Mobile.Android;

internal sealed class AndroidMediaPlayer : IMediaPreviewPlayer
{
    public bool CanPlay(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() is
        ".mp4" or ".m4v" or ".mov" or ".webm" or ".mkv" or ".mp3" or ".m4a" or ".wav" or ".aac"
        or ".flac" or ".ogg" or ".opus";

    public Control Create(string path, string fileName, Action failed) => new PlayerHost(path, fileName, failed);

    private sealed class PlayerHost(string path, string title, Action failed) : NativeControlHost
    {
        protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent) =>
            new AndroidViewControlHandle(new PlayerContainer(((AndroidViewControlHandle)parent).View.Context!, path, title, failed));
    }

    private sealed class PlayerContainer : FrameLayout, IPlayerListener
    {
        private IExoPlayer? _player;
        private readonly PlayerView _view;
        private Action? _failed;

        public PlayerContainer(AndroidContext context, string path, string title, Action failed) : base(context)
        {
            _failed = failed;
            _view = new PlayerView(context) { ContentDescription = title, ControllerShowTimeoutMs = 0 };
            AddView(_view, new LayoutParams(LayoutParams.MatchParent, LayoutParams.MatchParent));
            _player = new ExoPlayerBuilder(context).Build()!;
            _view.Player = _player;
            _player.AddListener(this);
            _player.SetMediaItem(MediaItem.FromUri(global::Android.Net.Uri.FromFile(new Java.IO.File(path))!)!);
            _player.Prepare();
            _view.ShowController();
        }

        public void OnPlayerError(PlaybackException? error)
        {
            System.Diagnostics.Trace.TraceWarning($"[Preview] Media playback failed: {error?.ErrorCode}");
            Interlocked.Exchange(ref _failed, null)?.Invoke();
        }

        protected override void OnWindowVisibilityChanged(ViewStates visibility)
        {
            base.OnWindowVisibilityChanged(visibility);
            if (visibility != ViewStates.Visible)
                _player?.Pause();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _player is { } player)
            {
                _player = null;
                _failed = null;
                _view.Player = null;
                player.RemoveListener(this);
                player.Release();
                player.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
