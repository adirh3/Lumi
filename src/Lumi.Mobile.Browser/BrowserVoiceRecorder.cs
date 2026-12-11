using System.Collections.Concurrent;
using Lumi.Mobile.Services;

namespace Lumi.Mobile.Browser;

/// <summary>
/// The web app's microphone for dictation: the browser's own, captured by an audio worklet and turned into the 16 kHz
/// mono 16-bit PCM the PC's speech model hears (browserHost.js). Browsers offer it only on a secure address; the
/// first press asks for it, so recording starts with the next.
/// </summary>
internal sealed class BrowserVoiceRecorder : IVoiceRecorder
{
    private static readonly ConcurrentDictionary<int, Action<ReadOnlyMemory<byte>>> Recordings = new();
    private static int _nextRecording;

    public bool IsAvailable { get; } = BrowserInterop.GetMicrophoneSupport() == "supported";

    public async Task<MicrophoneAccess> RequestAccessAsync()
    {
        switch (await BrowserInterop.GetMicrophonePermission())
        {
            case "granted":
                return MicrophoneAccess.Allowed;
            case "denied":
                return MicrophoneAccess.Denied;
            case "prompt":
                return await BrowserInterop.RequestMicrophone() switch
                {
                    "granted" => MicrophoneAccess.AllowedNow,
                    "denied" => MicrophoneAccess.Denied,
                    // No microphone, say: opening it to record says so.
                    _ => MicrophoneAccess.Allowed
                };
            default:
                // The browser can't say before the microphone opens; it asks then.
                return MicrophoneAccess.Allowed;
        }
    }

    public async Task<IAsyncDisposable> StartAsync(Action<ReadOnlyMemory<byte>> onAudio, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var id = Interlocked.Increment(ref _nextRecording);
        Recordings[id] = onAudio;
        var problem = await BrowserInterop.StartMicrophone(id);
        if (problem.Length == 0)
            return new Recording(id);

        Recordings.TryRemove(id, out _);
        if (problem is "NotAllowedError" or "SecurityError")
            throw new UnauthorizedAccessException("The browser refused Lumi the microphone.");
        if (problem == "NotFoundError")
            throw new NoMicrophoneException("The browser found no microphone.");
        throw new InvalidOperationException($"The microphone didn't open ({problem}).");
    }

    public void Tap() => BrowserInterop.Vibrate(12);

    internal static void Deliver(int id, byte[] pcm)
    {
        if (Recordings.TryGetValue(id, out var onAudio))
            onAudio(pcm);
    }

    private sealed class Recording(int id) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await BrowserInterop.StopMicrophone(id);
            }
            finally
            {
                Recordings.TryRemove(id, out _);
            }
        }
    }
}
