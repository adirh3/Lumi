using System.Buffers.Binary;
using System.Diagnostics;
using Lumi.Remote.Protocol;

namespace Lumi.Mobile.Services;

/// <summary>The phone's way to the PC for dictation, through the paired PC's connection.</summary>
public interface IRemoteVoiceSink
{
    /// <summary>The PC turns a phone's voice into text.</summary>
    bool SupportsVoice { get; }

    Task<RemoteVoiceResult> SendVoiceAsync(
        Guid session, int sequence, ReadOnlyMemory<byte> audio, bool final, CancellationToken cancellationToken);

    Task CancelVoiceAsync(Guid session);
}

/// <summary>
/// One dictation: everything the microphone heard, kept until the PC has answered, and sent to the PC in pieces while
/// the user speaks so it transcribes as they go and only the last words wait. A piece the PC didn't acknowledge is sent
/// again exactly as it was; a dictation the PC no longer knows (it restarted, or the phone lost its way to it for a
/// while) is sent again from the start, so nothing said is lost.
/// </summary>
internal sealed class VoiceDictation
{
    internal static readonly TimeSpan PieceInterval = TimeSpan.FromMilliseconds(500);
    internal const int MaxPieceBytes = RemoteVoice.BytesPerSecond * 8;
    private const int MaxRestarts = 2;
    private static readonly TimeSpan[] RetryDelays =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)];

    private readonly IRemoteVoiceSink _sink;
    private readonly TimeSpan _pieceInterval;
    private readonly IReadOnlyList<TimeSpan> _retryDelays;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cancellation = new();
    private readonly TaskCompletionSource _stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private byte[] _audio = new byte[RemoteVoice.BytesPerSecond * 2];
    private int _length;
    private int _sent;
    private int? _pendingEnd;
    private bool _pendingFinal;
    private int _sequence;
    private Guid _session = Guid.NewGuid();
    private int _restarts;
    private bool _stopped;
    private Task _streaming = Task.CompletedTask;
    private RemoteVoiceResult? _refusal;
    private IAsyncDisposable? _recording;

    public VoiceDictation(
        IRemoteVoiceSink sink, TimeSpan? pieceInterval = null, IReadOnlyList<TimeSpan>? retryDelays = null)
    {
        _sink = sink;
        _pieceInterval = pieceInterval ?? PieceInterval;
        _retryDelays = retryDelays ?? RetryDelays;
    }

    /// <summary>The microphone's loudness from 0 to 1, raised on the audio thread.</summary>
    public event Action<double>? LevelChanged;

    /// <summary>The PC refused the dictation while it was being recorded; raised once, off the UI thread.</summary>
    public event Action<RemoteVoiceResult>? Refused;

    /// <summary>The dictation reached <see cref="RemoteVoice.MaxSeconds"/>; raised once, on the audio thread.</summary>
    public event Action? Full;

    internal int RecordedBytes
    {
        get
        {
            lock (_gate)
                return _length;
        }
    }

    internal Guid Session
    {
        get
        {
            lock (_gate)
                return _session;
        }
    }

    /// <summary>The open microphone, closed when the dictation finishes or is thrown away.</summary>
    public void UseRecording(IAsyncDisposable recording) => _recording = recording;

    /// <summary>Audio from the microphone: 16 kHz mono 16-bit PCM.</summary>
    public void OnAudio(ReadOnlyMemory<byte> pcm)
    {
        bool full;
        lock (_gate)
        {
            if (_stopped)
                return;
            var take = (int)Math.Min(pcm.Length, RemoteVoice.MaxBytes - _length) & ~1;
            if (take <= 0)
                return;
            if (_length + take > _audio.Length)
                Array.Resize(ref _audio, (int)Math.Min(RemoteVoice.MaxBytes, Math.Max(_audio.Length * 2L, _length + take)));
            pcm.Span[..take].CopyTo(_audio.AsSpan(_length));
            _length += take;
            full = _length >= RemoteVoice.MaxBytes;
        }

        LevelChanged?.Invoke(MeasureLevel(pcm.Span));
        if (full)
            Full?.Invoke();
    }

    /// <summary>
    /// Starts sending what is heard. The first piece goes at once, even empty: the PC starts loading its speech model
    /// while the user starts talking.
    /// </summary>
    public void StartStreaming() => _streaming = Task.Run(() => StreamAsync(_cancellation.Token));

    /// <summary>
    /// Closes the microphone and sends what the PC doesn't have yet, the last piece asking for the words. Can be asked
    /// again after a failure the PC didn't answer: what is left is sent again.
    /// </summary>
    public async Task<RemoteVoiceResult> FinishAsync()
    {
        await CloseMicrophoneAsync().ConfigureAwait(false);
        lock (_gate)
            _stopped = true;
        _stopping.TrySetResult();
        try
        {
            await _streaming.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        if (_refusal is { } refused)
            return refused;

        var token = _cancellation.Token;
        var failures = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var piece = NextPiece(finishing: true)!.Value;
            var (result, again) = await SendAsync(piece, token).ConfigureAwait(false);
            if (result.IsUnreachable)
            {
                if (failures == _retryDelays.Count)
                    return result;
                await Task.Delay(_retryDelays[failures++], token).ConfigureAwait(false);
                continue;
            }
            failures = 0;
            if (again)
                continue;
            if (!result.Ok || piece.Final)
                return result;
        }
    }

    /// <summary>Throws the dictation away: the microphone closes, and the PC forgets what it heard.</summary>
    public async Task CancelAsync()
    {
        Guid session;
        bool reachedPc;
        lock (_gate)
        {
            _stopped = true;
            session = _session;
            reachedPc = _sequence > 0 || _pendingEnd is not null;
        }
        _cancellation.Cancel();
        _stopping.TrySetResult();
        await CloseMicrophoneAsync().ConfigureAwait(false);
        if (reachedPc)
            await _sink.CancelVoiceAsync(session).ConfigureAwait(false);
    }

    private async Task CloseMicrophoneAsync()
    {
        if (Interlocked.Exchange(ref _recording, null) is not { } recording)
            return;
        try
        {
            await recording.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Mobile] The microphone didn't close cleanly: {ex.Message}");
        }
    }

    private async Task StreamAsync(CancellationToken token)
    {
        var first = true;
        while (!token.IsCancellationRequested)
        {
            if (!first)
            {
                await Task.WhenAny(Task.Delay(_pieceInterval, token), _stopping.Task).ConfigureAwait(false);
                if (_stopping.Task.IsCompleted)
                    return;
            }
            first = false;

            if (NextPiece(finishing: false) is not { } piece)
                continue;
            var (result, again) = await SendAsync(piece, token).ConfigureAwait(false);
            // A piece the PC didn't answer waits for the next turn, as does a dictation sent again from the start.
            if (result.IsUnreachable || again || result.Ok)
                continue;
            _refusal = result;
            Refused?.Invoke(result);
            return;
        }
    }

    private Piece? NextPiece(bool finishing)
    {
        lock (_gate)
        {
            if (_pendingEnd is { } pending)
                return new Piece(_session, _sequence, _sent, pending, _pendingFinal);

            var end = Math.Min(_length, _sent + MaxPieceBytes);
            var final = finishing && end == _length;
            if (end == _sent && _sequence > 0 && !final)
                return null;
            _pendingEnd = end;
            _pendingFinal = final;
            return new Piece(_session, _sequence, _sent, end, final);
        }
    }

    /// <summary>Sends a piece; <c>again</c> means the dictation started over and the next piece is due.</summary>
    private async Task<(RemoteVoiceResult Result, bool Again)> SendAsync(Piece piece, CancellationToken token)
    {
        ReadOnlyMemory<byte> audio;
        lock (_gate)
            audio = _audio.AsMemory(piece.Start, piece.End - piece.Start);

        var result = await _sink.SendVoiceAsync(piece.Session, piece.Sequence, audio, piece.Final, token)
            .ConfigureAwait(false);
        lock (_gate)
        {
            if (result.Ok)
            {
                _sent = piece.End;
                _sequence++;
                _pendingEnd = null;
                return (result, false);
            }
            if (result.Error == RemoteVoice.Errors.Expired && _restarts < MaxRestarts)
            {
                _restarts++;
                _session = Guid.NewGuid();
                _sequence = 0;
                _sent = 0;
                _pendingEnd = null;
                return (result, true);
            }
        }
        return (result, false);
    }

    /// <summary>How loud speech is, from 0 (a quiet room) to 1 (loud), for the recording's waveform.</summary>
    internal static double MeasureLevel(ReadOnlySpan<byte> pcm)
    {
        var samples = pcm.Length / 2;
        if (samples == 0)
            return 0;

        double energy = 0;
        for (var index = 0; index < samples; index++)
        {
            var sample = BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice(index * 2, 2)) / 32768.0;
            energy += sample * sample;
        }
        var rms = Math.Sqrt(energy / samples);
        return rms <= 0 ? 0 : Math.Clamp((20 * Math.Log10(rms) + 55) / 40, 0, 1);
    }

    private readonly record struct Piece(Guid Session, int Sequence, int Start, int End, bool Final);
}
