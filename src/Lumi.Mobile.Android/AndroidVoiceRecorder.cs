using Android.Content;
using Android.Content.PM;
using Android.Media;
using Android.Views;
using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;
using AndroidProcess = Android.OS.Process;
using AndroidSettings = Android.Provider.Settings;
using AndroidThreadPriority = Android.OS.ThreadPriority;

namespace Lumi.Mobile.Android;

/// <summary>
/// The microphone for dictation: Android's speech-recognition source (the plain microphone where a phone has none),
/// at the 16 kHz mono 16-bit the PC's speech model hears, read on a thread of its own at audio priority. The
/// permission is asked the first time the microphone is pressed.
/// </summary>
internal sealed class AndroidVoiceRecorder(Context context) : IVoiceRecorder
{
    internal const int PermissionRequestCode = 47657;
    private const string RecordAudioPermission = "android.permission.RECORD_AUDIO";

    // The application object is not attached yet when this is built, so Android is asked lazily.
    private readonly Context _context = context;
    private TaskCompletionSource<MicrophoneAccess>? _permission;

    public bool IsAvailable => _context.PackageManager?.HasSystemFeature(PackageManager.FeatureMicrophone) == true;

    public Task<MicrophoneAccess> RequestAccessAsync()
    {
        if (_context.CheckSelfPermission(RecordAudioPermission) == Permission.Granted)
            return Task.FromResult(MicrophoneAccess.Allowed);
        if (MainActivity.Current is not { } activity)
            return Task.FromResult(MicrophoneAccess.Denied);

        var permission = new TaskCompletionSource<MicrophoneAccess>(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _permission, permission)?.TrySetResult(MicrophoneAccess.Denied);
        activity.RequestPermissions([RecordAudioPermission], PermissionRequestCode);
        return permission.Task;
    }

    /// <summary>Android answered the prompt. A refusal it no longer asks about comes back at once, without a prompt.</summary>
    internal void OnPermissionResult(Permission[] grantResults) =>
        Interlocked.Exchange(ref _permission, null)?.TrySetResult(
            grantResults.Length > 0 && grantResults[0] == Permission.Granted
                ? MicrophoneAccess.AllowedNow
                : MicrophoneAccess.Denied);

    public bool CanOpenSettings => true;

    public void OpenSettings()
    {
        var intent = new Intent(
                AndroidSettings.ActionApplicationDetailsSettings,
                global::Android.Net.Uri.FromParts("package", _context.PackageName, null))
            .AddFlags(ActivityFlags.NewTask);
        (MainActivity.Current ?? _context).StartActivity(intent);
    }

    public Task<IAsyncDisposable> StartAsync(Action<ReadOnlyMemory<byte>> onAudio, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Never on the UI thread: starting can wait on the audio route, a Bluetooth headset's say.
        return Task.Run<IAsyncDisposable>(() => Recording.Start(onAudio), cancellationToken);
    }

    public void Tap() =>
        MainActivity.Current?.Window?.DecorView?.PerformHapticFeedback(FeedbackConstants.VirtualKey);

    private sealed class Recording : IAsyncDisposable
    {
        // 40 ms a read: the level meter moves smoothly, and a recording ends at most one read after it is let go.
        private const int ReadBytes = RemoteVoice.BytesPerSecond / 25;

        private readonly AudioRecord _record;
        private readonly Action<ReadOnlyMemory<byte>> _onAudio;
        private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _stopping;

        private Recording(AudioRecord record, Action<ReadOnlyMemory<byte>> onAudio)
        {
            _record = record;
            _onAudio = onAudio;
        }

        public static Recording Start(Action<ReadOnlyMemory<byte>> onAudio)
        {
            var minimum = AudioRecord.GetMinBufferSize(RemoteVoice.SampleRate, ChannelIn.Mono, Encoding.Pcm16bit);
            if (minimum <= 0)
                throw new InvalidOperationException("The microphone can't record 16 kHz audio.");
            // Half a second of slack, so a busy moment on the phone never drops what was said.
            var bufferBytes = Math.Max(minimum, RemoteVoice.BytesPerSecond / 2);

            var record = Open(AudioSource.VoiceRecognition, bufferBytes) ?? Open(AudioSource.Mic, bufferBytes)
                ?? throw new InvalidOperationException("The microphone couldn't be opened.");
            try
            {
                record.StartRecording();
                if (record.RecordingState != RecordState.Recording)
                    throw new InvalidOperationException("The microphone is in use by another app.");
            }
            catch
            {
                record.Release();
                record.Dispose();
                throw;
            }

            var recording = new Recording(record, onAudio);
            new Thread(recording.Read) { IsBackground = true, Name = "Lumi dictation" }.Start();
            return recording;
        }

        private static AudioRecord? Open(AudioSource source, int bufferBytes)
        {
            AudioRecord record;
            try
            {
                record = new AudioRecord(source, RemoteVoice.SampleRate, ChannelIn.Mono, Encoding.Pcm16bit, bufferBytes);
            }
            catch (Java.Lang.IllegalArgumentException)
            {
                return null;
            }
            if (record.State == State.Initialized)
                return record;
            record.Release();
            record.Dispose();
            return null;
        }

        private void Read()
        {
            try
            {
                AndroidProcess.SetThreadPriority(AndroidThreadPriority.UrgentAudio);
                var buffer = new byte[ReadBytes];
                while (!_stopping)
                {
                    var read = _record.Read(buffer, 0, buffer.Length);
                    if (read < 0)
                        break;
                    if (read > 0)
                        _onAudio(buffer.AsMemory(0, read));
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning($"[Mobile] The microphone stopped: {ex.Message}");
            }
            finally
            {
                _stopped.TrySetResult();
            }
        }

        public async ValueTask DisposeAsync()
        {
            // The read under way finishes, so everything said up to now arrives, then the microphone closes.
            _stopping = true;
            await _stopped.Task.ConfigureAwait(false);
            try
            {
                _record.Stop();
            }
            catch (Java.Lang.IllegalStateException)
            {
            }
            _record.Release();
            _record.Dispose();
        }
    }
}
