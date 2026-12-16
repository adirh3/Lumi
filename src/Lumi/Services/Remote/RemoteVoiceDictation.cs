using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Lumi.Remote.Protocol;

namespace Lumi.Services.Remote;

/// <summary>
/// Dictation for paired phones. A phone records and streams its audio here while the user speaks, and this computer
/// transcribes it as the desktop's voice typing does — the same on-device speech model, speech gate and phrases split
/// at pauses, decoded while the user is still talking — then answers the phone's last piece with the words heard.
/// Phones also learn whether the speech model is installed and can start its one-time download, which belongs to this
/// computer: the desktop's voice typing uses it too.
/// </summary>
internal sealed class RemoteVoiceDictation : IDisposable
{
    /// <summary>How long a finished dictation keeps its words, for a phone that lost the answer and asks again.</summary>
    internal static readonly TimeSpan ResultRetention = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Each dictation loads the speech model, so only this many phones dictate at once. A dictation thrown away while its
    /// model loads keeps its place until the model is gone, since a load can't stop part way.
    /// </summary>
    internal const int MaxActiveSessions = 2;

    // How long a new dictation waits for a thrown-away one to let go of its speech model before the PC is busy.
    private static readonly TimeSpan UnloadWait = TimeSpan.FromSeconds(10);

    // Audio reaches the phrase splitter in slices the size of a microphone's callbacks, so a piece of several seconds
    // still ends a phrase at each pause it holds.
    private const int SliceSamples = 512;

    private readonly object _gate = new();
    private readonly Func<string?> _language;
    private readonly Func<Task<VoiceModelStore>> _chooseModel;
    private readonly Func<VoiceModelStore, IVoiceInputBackend> _createTranscriber;
    private readonly bool _isSupported;
    private readonly TimeSpan _idleTimeout;
    private readonly Dictionary<Guid, Session> _sessions = [];
    // Ended dictations whose speech model is still loading or unloading.
    private readonly List<Task> _unloading = [];
    private CancellationTokenSource? _download;
    private long _downloadReceived;
    private bool _downloadFailed;
    private bool _disposed;

    public RemoteVoiceDictation(Func<string?> language)
        : this(
            language,
            VoiceModelStore.RecommendedAsync,
            static model => new LocalVoiceInputBackend(model),
            VoiceInputService.IsSupportedOnThisComputer,
            RemoteVoice.IdleTimeout)
    {
    }

    internal RemoteVoiceDictation(
        Func<string?> language,
        Func<Task<VoiceModelStore>> chooseModel,
        Func<VoiceModelStore, IVoiceInputBackend> createTranscriber,
        bool isSupported,
        TimeSpan idleTimeout)
    {
        _language = language;
        _chooseModel = chooseModel;
        _createTranscriber = createTranscriber;
        _isSupported = isSupported;
        _idleTimeout = idleTimeout;
    }

    internal int ActiveSessionCount
    {
        get
        {
            lock (_gate)
                return _sessions.Values.Count(static session => session.IsActive);
        }
    }

    public async Task<RemoteVoiceState> GetStateAsync()
    {
        if (!_isSupported)
            return new RemoteVoiceState { State = RemoteVoice.States.Unavailable };
        return Describe(await _chooseModel().ConfigureAwait(false));
    }

    /// <summary>
    /// Starts the speech model's download unless it is installed or already downloading. It carries on without the
    /// phone that asked, as a download the user agreed to on the desktop does.
    /// </summary>
    public async Task<RemoteVoiceState> InstallAsync()
    {
        if (!_isSupported)
            return new RemoteVoiceState { State = RemoteVoice.States.Unavailable };

        var model = await _chooseModel().ConfigureAwait(false);
        lock (_gate)
        {
            if (!_disposed && _download is null && !model.IsInstalled)
            {
                var cancellation = new CancellationTokenSource();
                _download = cancellation;
                Interlocked.Exchange(ref _downloadReceived, 0);
                _downloadFailed = false;
                _ = Task.Run(() => DownloadAsync(model, cancellation));
            }
        }
        return Describe(model);
    }

    public async Task<RemoteVoiceState> CancelInstallAsync()
    {
        if (!_isSupported)
            return new RemoteVoiceState { State = RemoteVoice.States.Unavailable };

        var model = await _chooseModel().ConfigureAwait(false);
        lock (_gate)
        {
            _download?.Cancel();
            _download = null;
        }
        return Describe(model);
    }

    private async Task DownloadAsync(VoiceModelStore model, CancellationTokenSource cancellation)
    {
        var failed = false;
        try
        {
            await model.DownloadAsync(new DownloadProgress(this, cancellation), cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            failed = true;
            Trace.TraceWarning($"[Remote] Voice model download failed: {ex.Message}");
        }

        lock (_gate)
        {
            if (ReferenceEquals(_download, cancellation))
            {
                _download = null;
                _downloadFailed = failed;
            }
        }
        cancellation.Dispose();
    }

    private RemoteVoiceState Describe(VoiceModelStore model)
    {
        var installed = model.IsInstalled;
        lock (_gate)
        {
            var downloading = !installed && _download is not null;
            return new RemoteVoiceState
            {
                State = installed ? RemoteVoice.States.Ready
                    : downloading ? RemoteVoice.States.Downloading
                    : RemoteVoice.States.NeedsModel,
                DownloadBytes = model.DownloadSize,
                ReceivedBytes = installed ? model.DownloadSize
                    : downloading ? Math.Min(Interlocked.Read(ref _downloadReceived), model.DownloadSize)
                    : 0,
                DownloadFailed = !installed && !downloading && _downloadFailed
            };
        }
    }

    /// <summary>
    /// Takes a piece of a dictation: the phone's audio since its last piece. The first piece starts the dictation and
    /// the speech model loads while more arrives; the last one is answered once its words are transcribed. A piece sent
    /// again after a lost answer is answered as before, and a dictation the PC no longer knows is
    /// <see cref="RemoteVoice.Errors.Expired"/>, which the phone answers by sending it again from the start.
    /// </summary>
    public async Task<RemoteVoiceResult> ReceiveAsync(
        string deviceId,
        Guid sessionId,
        int sequence,
        ReadOnlyMemory<byte> audio,
        bool final,
        CancellationToken cancellationToken)
    {
        if (!_isSupported)
            return Failure(RemoteVoice.Errors.Unavailable);

        Session? session;
        while (true)
        {
            Task unloaded;
            lock (_gate)
            {
                if (_disposed)
                    return Failure(RemoteVoice.Errors.Unavailable);
                PruneLocked(DateTimeOffset.UtcNow);
                if (_sessions.TryGetValue(sessionId, out session))
                {
                    if (!string.Equals(session.DeviceId, deviceId, StringComparison.Ordinal))
                        return Failure(RemoteVoice.Errors.Expired);
                    break;
                }
                if (sequence != 0)
                    return Failure(RemoteVoice.Errors.Expired);

                // A phone dictates one thing at a time: its newer dictation replaces one it left behind, never one whose
                // words it is still waiting for (it finished there and started again in another chat).
                foreach (var older in _sessions.Values
                             .Where(existing => existing.IsActive
                                                && existing.FinalSequence < 0
                                                && string.Equals(existing.DeviceId, deviceId, StringComparison.Ordinal))
                             .ToList())
                {
                    EndLocked(older);
                }
                var active = _sessions.Values.Count(static existing => existing.IsActive);
                if (active >= MaxActiveSessions)
                    return Failure(RemoteVoice.Errors.Busy);

                if (active + _unloading.Count < MaxActiveSessions)
                {
                    session = new Session(deviceId, sessionId);
                    var expiring = session;
                    session.IdleTimer = new Timer(_ => Expire(expiring), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                    _sessions.Add(sessionId, session);
                    break;
                }
                // Phones starting dictation after dictation wait for the models already loading, never stacking more.
                unloaded = Task.WhenAny(_unloading);
            }

            try
            {
                await unloaded.WaitAsync(UnloadWait, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return Failure(RemoteVoice.Errors.Busy);
            }
        }

        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (session.Result is { } answered)
            {
                return final && sequence == session.FinalSequence
                    ? answered
                    : Failure(RemoteVoice.Errors.Expired);
            }
            if (session.IsEnded)
                return Failure(RemoteVoice.Errors.Expired);

            if (session.Service is null && await StartAsync(session).ConfigureAwait(false) is { } refused)
                return refused;

            if (sequence < session.NextSequence)
            {
                // The answer to the last piece was lost and the phone sent it again: it is in already.
                return !final && sequence == session.NextSequence - 1 && audio.Length == session.LastLength
                    ? new RemoteVoiceResult { Ok = true }
                    : End(session, Failure(RemoteVoice.Errors.Expired));
            }
            if (sequence > session.NextSequence)
                return End(session, Failure(RemoteVoice.Errors.Expired));
            if (session.Bytes + audio.Length > RemoteVoice.MaxBytes)
                return End(session, Failure(RemoteVoice.Errors.TooLong));
            if (session.Error is { } stopped && stopped.Kind is VoiceInputErrorKind.Model or VoiceInputErrorKind.Failed)
                return End(session, await DescribeErrorAsync(stopped).ConfigureAwait(false));

            Feed(session, audio.Span);
            session.NextSequence++;
            session.LastLength = audio.Length;
            session.Bytes += audio.Length;
            if (!final)
            {
                WaitForMore(session, _idleTimeout);
                return new RemoteVoiceResult { Ok = true };
            }

            lock (_gate)
                session.FinalSequence = sequence;
            var result = await FinishAsync(session).ConfigureAwait(false);
            lock (_gate)
            {
                session.Result = result;
                session.CompletedAt = DateTimeOffset.UtcNow;
            }
            return result;
        }
        finally
        {
            session.Gate.Release();
        }
    }

    /// <summary>Throws a dictation away, as the phone's ✕ does.</summary>
    public void Cancel(string deviceId, Guid sessionId)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(sessionId, out var session)
                && string.Equals(session.DeviceId, deviceId, StringComparison.Ordinal))
            {
                EndLocked(session);
                _sessions.Remove(sessionId);
            }
        }
    }

    /// <summary>Ends a device's dictations: it was unpaired.</summary>
    public void CancelDevice(string deviceId)
    {
        lock (_gate)
        {
            foreach (var session in _sessions.Values
                         .Where(session => string.Equals(session.DeviceId, deviceId, StringComparison.Ordinal))
                         .ToList())
            {
                EndLocked(session);
                _sessions.Remove(session.Id);
            }
        }
    }

    /// <summary>Ends every dictation: phones can't reach this computer any more. A model download carries on.</summary>
    public void EndSessions()
    {
        lock (_gate)
        {
            foreach (var session in _sessions.Values)
                EndLocked(session);
            _sessions.Clear();
        }
    }

    private async Task<RemoteVoiceResult?> StartAsync(Session session)
    {
        VoiceModelStore model;
        try
        {
            model = await _chooseModel().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return End(session, Failure(RemoteVoice.Errors.Failed, ex.Message));
        }
        if (!model.IsInstalled)
            return End(session, new RemoteVoiceResult { Error = RemoteVoice.Errors.NeedsModel, Voice = Describe(model) });

        var service = new VoiceInputService(
            chosen => session.Backend = new StreamedVoiceInputBackend(_createTranscriber(chosen)),
            () => Task.FromResult(model),
            previews: false);
        service.ResultGenerated += session.AddPhrase;
        service.Error += error => session.Error = error;
        var language = _language();
        Task listening;
        lock (_gate)
        {
            if (session.IsEnded)
            {
                service.Dispose();
                return Failure(RemoteVoice.Errors.Expired);
            }
            session.Service = service;
            // Started under the lock, so a dictation ended from now on always finds the model load to wait for.
            listening = service.StartAsync(language);
        }

        // The model loads alongside: what the phone sends meanwhile waits for it, as the desktop's microphone does.
        await listening.ConfigureAwait(false);
        WaitForMore(session, _idleTimeout);
        return null;
    }

    /// <summary>Expects the phone's next piece within <paramref name="timeout"/>; an infinite one stops waiting.</summary>
    private void WaitForMore(Session session, TimeSpan timeout)
    {
        lock (_gate)
        {
            if (!session.IsEnded)
                session.IdleTimer?.Change(timeout, Timeout.InfiniteTimeSpan);
        }
    }

    private static void Feed(Session session, ReadOnlySpan<byte> pcm)
    {
        if (session.Backend is not { } backend)
            return;

        Span<float> slice = stackalloc float[SliceSamples];
        var samples = pcm.Length / 2;
        for (var offset = 0; offset < samples; offset += SliceSamples)
        {
            var count = Math.Min(SliceSamples, samples - offset);
            for (var index = 0; index < count; index++)
                slice[index] = BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice((offset + index) * 2, 2)) / 32768f;
            backend.Feed(slice[..count]);
        }
    }

    private async Task<RemoteVoiceResult> FinishAsync(Session session)
    {
        WaitForMore(session, Timeout.InfiniteTimeSpan);
        if (session.Service is { } service)
        {
            // Transcribes what is still being heard; the phrases before it were transcribed while the user spoke.
            await service.StopAsync().ConfigureAwait(false);
            service.Dispose();
        }

        var text = session.Text;
        if (text.Length > 0)
            return new RemoteVoiceResult { Ok = true, Text = text };
        return session.Error is { } error
            ? await DescribeErrorAsync(error).ConfigureAwait(false)
            : Failure(RemoteVoice.Errors.NoSpeech);
    }

    private async Task<RemoteVoiceResult> DescribeErrorAsync(VoiceInputError error) => error.Kind switch
    {
        VoiceInputErrorKind.NoSpeech => Failure(RemoteVoice.Errors.NoSpeech),
        VoiceInputErrorKind.Silent => Failure(RemoteVoice.Errors.Silent),
        // A damaged model was removed: setting voice typing up again is the fix.
        VoiceInputErrorKind.Model => new RemoteVoiceResult
        {
            Error = RemoteVoice.Errors.NeedsModel,
            Voice = Describe(await _chooseModel().ConfigureAwait(false))
        },
        _ => Failure(RemoteVoice.Errors.Failed, error.Message)
    };

    private RemoteVoiceResult End(Session session, RemoteVoiceResult result)
    {
        lock (_gate)
        {
            EndLocked(session);
            if (_sessions.TryGetValue(session.Id, out var current) && ReferenceEquals(current, session))
                _sessions.Remove(session.Id);
        }
        return result;
    }

    /// <summary>The phone went quiet: it stopped recording without saying so, or lost its connection.</summary>
    private void Expire(Session session)
    {
        lock (_gate)
        {
            if (!session.IsActive || session.FinalSequence >= 0)
                return;
            EndLocked(session);
            if (_sessions.TryGetValue(session.Id, out var current) && ReferenceEquals(current, session))
                _sessions.Remove(session.Id);
        }
    }

    private void EndLocked(Session session)
    {
        if (session.IsEnded)
            return;
        session.IsEnded = true;
        session.IdleTimer?.Dispose();
        session.IdleTimer = null;
        if (session.Service is not { } service)
            return;

        // Stops listening without transcribing more; a dictation still finishing ends with it. A model still loading
        // finishes loading first, and the dictation keeps its place until the model is gone.
        var unloaded = service.CancelAsync();
        service.Dispose();
        if (unloaded.IsCompleted)
            return;
        _unloading.Add(unloaded);
        unloaded.ContinueWith(
            done =>
            {
                lock (_gate)
                    _unloading.Remove(done);
            },
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private void PruneLocked(DateTimeOffset now)
    {
        foreach (var finished in _sessions.Values
                     .Where(session => session.CompletedAt is { } completed && now - completed >= ResultRetention)
                     .ToList())
        {
            EndLocked(finished);
            _sessions.Remove(finished.Id);
        }
    }

    private static RemoteVoiceResult Failure(string error, string? message = null) =>
        new() { Error = error, Message = message };

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var session in _sessions.Values)
                EndLocked(session);
            _sessions.Clear();
        }
    }

    private sealed class Session(string deviceId, Guid id)
    {
        private readonly object _phrasesGate = new();
        private readonly List<string> _phrases = [];
        private volatile VoiceInputError? _error;
        private volatile StreamedVoiceInputBackend? _backend;

        public string DeviceId { get; } = deviceId;
        public Guid Id { get; } = id;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public Timer? IdleTimer { get; set; }
        public VoiceInputService? Service { get; set; }
        public StreamedVoiceInputBackend? Backend { get => _backend; set => _backend = value; }
        public VoiceInputError? Error { get => _error; set => _error = value; }
        public int NextSequence { get; set; }
        public int LastLength { get; set; }
        public long Bytes { get; set; }
        public int FinalSequence { get; set; } = -1;
        public RemoteVoiceResult? Result { get; set; }
        public DateTimeOffset? CompletedAt { get; set; }
        public bool IsEnded { get; set; }
        public bool IsActive => !IsEnded && Result is null;

        public string Text
        {
            get
            {
                lock (_phrasesGate)
                    return string.Join(' ', _phrases);
            }
        }

        public void AddPhrase(string phrase)
        {
            lock (_phrasesGate)
                _phrases.Add(phrase);
        }
    }

    /// <summary>
    /// A dictation's audio source: the phone's pieces, fed in as they arrive, in place of this computer's microphone.
    /// The speech model is the one the desktop's voice typing loads.
    /// </summary>
    private sealed class StreamedVoiceInputBackend(IVoiceInputBackend transcriber) : IVoiceInputBackend
    {
        private volatile VoiceAudioCallback? _onAudio;

        public Task StartCaptureAsync(VoiceAudioCallback onAudio, CancellationToken cancellationToken)
        {
            _onAudio = onAudio;
            return Task.CompletedTask;
        }

        public void Feed(ReadOnlySpan<float> samples) => _onAudio?.Invoke(samples);

        public void StopCapture() => _onAudio = null;

        public Task LoadModelAsync(CancellationToken cancellationToken) => transcriber.LoadModelAsync(cancellationToken);

        public Task<VoiceTranscript> TranscribeAsync(
            float[] samples, string? language, bool preview, CancellationToken cancellationToken)
            => transcriber.TranscribeAsync(samples, language, preview, cancellationToken);

        public ValueTask DisposeAsync() => transcriber.DisposeAsync();
    }

    private sealed class DownloadProgress(RemoteVoiceDictation owner, CancellationTokenSource download) : IProgress<long>
    {
        public void Report(long value)
        {
            lock (owner._gate)
            {
                if (ReferenceEquals(owner._download, download))
                    Interlocked.Exchange(ref owner._downloadReceived, value);
            }
        }
    }
}
