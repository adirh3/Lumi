using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;
using Silk.NET.Core.Contexts;
using Silk.NET.SDL;

namespace Lumi.Mobile.Desktop;

/// <summary>
/// The simulator's microphone for dictation: this PC's own, through SDL as Lumi on the desktop records, or with
/// <c>--voice-file</c> a 16 kHz mono 16-bit WAV heard as if it were spoken, then a quiet room, so dictation can be
/// tried and checked without talking.
/// </summary>
internal sealed class SimulatorVoiceRecorder(string? voiceFile) : IVoiceRecorder
{
    // 40 ms pieces, as a phone's microphone delivers them.
    private const int PieceBytes = RemoteVoice.BytesPerSecond / 25;

    public bool IsAvailable => true;

    public Task<MicrophoneAccess> RequestAccessAsync() => Task.FromResult(MicrophoneAccess.Allowed);

    public Task<IAsyncDisposable> StartAsync(Action<ReadOnlyMemory<byte>> onAudio, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (voiceFile is { Length: > 0 })
            return Task.FromResult<IAsyncDisposable>(new FileRecording(ReadPcm(voiceFile), onAudio));
        // Never on the UI thread: opening a microphone can take a while, as Lumi on the desktop opens it.
        return Task.Run<IAsyncDisposable>(() => MicrophoneRecording.Start(onAudio), cancellationToken);
    }

    /// <summary>The samples of a 16 kHz mono 16-bit PCM WAV file, what the PC's speech model hears.</summary>
    private static byte[] ReadPcm(string path)
    {
        var file = File.ReadAllBytes(path);
        if (file.Length < 12 || !file.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !file.AsSpan(8, 4).SequenceEqual("WAVE"u8))
            throw new InvalidDataException($"{path} isn't a WAV file.");

        var formatOk = false;
        for (var offset = 12; offset + 8 <= file.Length;)
        {
            var id = file.AsSpan(offset, 4);
            var size = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(offset + 4, 4)), (uint)(file.Length - offset - 8));
            var body = file.AsSpan(offset + 8, size);
            if (id.SequenceEqual("fmt "u8) && body.Length >= 16)
            {
                formatOk = BinaryPrimitives.ReadUInt16LittleEndian(body) == 1
                    && BinaryPrimitives.ReadUInt16LittleEndian(body[2..]) == 1
                    && BinaryPrimitives.ReadUInt32LittleEndian(body[4..]) == RemoteVoice.SampleRate
                    && BinaryPrimitives.ReadUInt16LittleEndian(body[14..]) == 16;
            }
            else if (id.SequenceEqual("data"u8))
            {
                if (!formatOk)
                    throw new InvalidDataException($"{path} must be 16 kHz mono 16-bit PCM.");
                return body[..(body.Length & ~1)].ToArray();
            }
            offset += 8 + size + (size & 1);
        }
        throw new InvalidDataException($"{path} has no audio.");
    }

    private sealed class FileRecording : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _playing;

        public FileRecording(byte[] pcm, Action<ReadOnlyMemory<byte>> onAudio) =>
            _playing = PlayAsync(pcm, onAudio, _stop.Token);

        private static async Task PlayAsync(byte[] pcm, Action<ReadOnlyMemory<byte>> onAudio, CancellationToken token)
        {
            var silence = new byte[PieceBytes];
            using var clock = new PeriodicTimer(TimeSpan.FromSeconds(1.0 * PieceBytes / RemoteVoice.BytesPerSecond));
            var offset = 0;
            try
            {
                while (await clock.WaitForNextTickAsync(token))
                {
                    if (offset >= pcm.Length)
                    {
                        onAudio(silence);
                        continue;
                    }
                    var take = Math.Min(PieceBytes, pcm.Length - offset);
                    onAudio(pcm.AsMemory(offset, take));
                    offset += take;
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _playing;
            _stop.Dispose();
        }
    }

    private sealed unsafe class MicrophoneRecording : IAsyncDisposable
    {
        private readonly Sdl _sdl;
        private readonly Action<ReadOnlyMemory<byte>> _onAudio;
        private PfnAudioCallback? _callback;
        private uint _device;
        private byte[] _piece = [];

        private MicrophoneRecording(Sdl sdl, Action<ReadOnlyMemory<byte>> onAudio)
        {
            _sdl = sdl;
            _onAudio = onAudio;
        }

        public static MicrophoneRecording Start(Action<ReadOnlyMemory<byte>> onAudio)
        {
            var sdl = new Sdl(new DefaultNativeContext(AudioLibraryPath()));
            if (sdl.InitSubSystem(Sdl.InitAudio) != 0)
            {
                var error = sdl.GetErrorS();
                sdl.Dispose();
                throw new InvalidOperationException($"Audio didn't start: {error}");
            }

            var recording = new MicrophoneRecording(sdl, onAudio);
            try
            {
                // SDL waits eight seconds for a default microphone that isn't there; none listed is none to wait for.
                // A Remote Desktop session has none unless its client sends the microphone along.
                if (sdl.GetNumAudioDevices(1) == 0)
                    throw new NoMicrophoneException("This PC has no microphone.");
                recording.Open();
            }
            catch
            {
                recording.Close();
                throw;
            }
            return recording;
        }

        private void Open()
        {
            var callback = PfnAudioCallback.From(OnAudio);
            _callback = callback;
            var desired = new AudioSpec
            {
                Freq = RemoteVoice.SampleRate,
                Channels = 1,
                Format = Sdl.AudioS16Sys,
                Samples = PieceBytes / 2,
                Callback = callback,
            };
            AudioSpec obtained = default;
            // No changes allowed: SDL converts whatever the microphone records to this.
            _device = _sdl.OpenAudioDevice((byte*)null, 1, in desired, ref obtained, 0);
            if (_device == 0)
                throw new InvalidOperationException($"The microphone didn't open: {_sdl.GetErrorS()}");
            _sdl.PauseAudioDevice(_device, 0);
        }

        private void OnAudio(void* userData, byte* samples, int length)
        {
            if (samples is null || length <= 0)
                return;
            if (_piece.Length < length)
                _piece = new byte[length];
            new ReadOnlySpan<byte>(samples, length).CopyTo(_piece);
            _onAudio(_piece.AsMemory(0, length));
        }

        public async ValueTask DisposeAsync() =>
            // Closing waits for SDL's audio thread, so it stays off the UI thread too.
            await Task.Run(Close).ConfigureAwait(false);

        private void Close()
        {
            // Closing waits for a callback under way, so everything heard has arrived.
            if (_device != 0)
            {
                _sdl.CloseAudioDevice(_device);
                _device = 0;
            }
            _callback?.Dispose();
            _callback = null;
            _sdl.QuitSubSystem(Sdl.InitAudio);
            _sdl.Dispose();
        }

        private static string AudioLibraryPath()
        {
            var name = OperatingSystem.IsWindows() ? "SDL2.dll"
                : OperatingSystem.IsMacOS() ? "libSDL2-2.0.dylib" : "libSDL2-2.0.so";
            var architecture = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
            var rid = OperatingSystem.IsMacOS() ? "osx"
                : $"{(OperatingSystem.IsWindows() ? "win" : "linux")}-{architecture}";
            foreach (var path in new[]
                     {
                         Path.Combine(AppContext.BaseDirectory, name),
                         Path.Combine(AppContext.BaseDirectory, "runtimes", rid, "native", name),
                     })
            {
                if (File.Exists(path))
                    return path;
            }
            throw new FileNotFoundException($"{name} wasn't found beside the simulator.");
        }
    }
}
