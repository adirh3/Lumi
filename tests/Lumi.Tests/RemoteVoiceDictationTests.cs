using System.Buffers.Binary;
using System.Collections.Concurrent;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.Remote;
using Xunit;
using static Lumi.Tests.VoiceAudioBufferTests;

namespace Lumi.Tests;

public sealed class RemoteVoiceDictationTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task PhrasesAreTranscribedWhileThePhoneSpeaksAndTheLastPieceBringsBackEveryWord()
    {
        var transcriber = new RecordingTranscriber("first phrase", "last phrase");
        using var voice = Dictation(TestVoiceModels.Installed(), _ => transcriber, language: () => "he");
        var session = Guid.NewGuid();

        Assert.True((await voice.ReceiveAsync("phone", session, 0, Pcm(Said(3200), Pause()), false, default)).Ok);
        // The phrase that ended at the pause is decoded before the phone finishes.
        await transcriber.Transcribing.Task.WaitAsync(Timeout);
        var last = await voice.ReceiveAsync("phone", session, 1, Pcm(Speech(3200)), true, default);

        Assert.True(last.Ok);
        Assert.Equal("first phrase last phrase", last.Text);
        Assert.Equal(new string?[] { "he", "he" }, transcriber.Languages.ToArray());
        Assert.Equal(0, voice.ActiveSessionCount);
        await WaitUntilAsync(() => transcriber.Disposed);
    }

    [Fact]
    public void ThisComputersMicrophoneGoesOverAsAPhonesDoes()
    {
        var pcm = LocalVoiceRecorder.ToPcm([0f, 0.5f, 1f, -1f, 1.7f]);

        Assert.Equal([0, 16383, 32767, -32767, 32767],
            Enumerable.Range(0, 5).Select(sample => (int)BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(sample * 2))));
    }

    [Fact]
    public async Task APieceSentAgainAfterALostAnswerIsHeardOnce()
    {
        var transcriber = new RecordingTranscriber("hello there");
        using var voice = Dictation(TestVoiceModels.Installed(), _ => transcriber);
        var session = Guid.NewGuid();
        var first = Pcm(Said(3200));

        Assert.True((await voice.ReceiveAsync("phone", session, 0, first, false, default)).Ok);
        Assert.True((await voice.ReceiveAsync("phone", session, 0, first, false, default)).Ok);
        var last = await voice.ReceiveAsync("phone", session, 1, Pcm(Speech(1600)), true, default);
        var askedAgain = await voice.ReceiveAsync("phone", session, 1, Pcm(Speech(1600)), true, default);

        Assert.Equal("hello there", last.Text);
        Assert.Equal("hello there", askedAgain.Text);
        Assert.Equal([1600 + 3200 + 1600], transcriber.PhraseLengths.ToArray());
    }

    [Fact]
    public async Task ADictationThePcNoLongerKnowsIsSentAgainFromTheStart()
    {
        using var voice = Dictation(TestVoiceModels.Installed(), _ => new RecordingTranscriber("words"));
        var session = Guid.NewGuid();

        Assert.Equal(RemoteVoice.Errors.Expired,
            (await voice.ReceiveAsync("phone", session, 3, Pcm(Speech(1600)), false, default)).Error);
        Assert.True((await voice.ReceiveAsync("phone", session, 0, Pcm(Said(1600)), false, default)).Ok);
        // Another phone can't add to it, and a gap means pieces were lost.
        Assert.Equal(RemoteVoice.Errors.Expired,
            (await voice.ReceiveAsync("tablet", session, 1, Pcm(Speech(1600)), false, default)).Error);
        Assert.Equal(RemoteVoice.Errors.Expired,
            (await voice.ReceiveAsync("phone", session, 2, Pcm(Speech(1600)), false, default)).Error);
        Assert.Equal(0, voice.ActiveSessionCount);
    }

    [Fact]
    public async Task APhoneThatGoesQuietLosesItsDictation()
    {
        var transcriber = new RecordingTranscriber("words");
        using var voice = Dictation(TestVoiceModels.Installed(), _ => transcriber, idleTimeout: TimeSpan.FromMilliseconds(150));
        var session = Guid.NewGuid();

        Assert.True((await voice.ReceiveAsync("phone", session, 0, Pcm(Said(1600)), false, default)).Ok);
        await WaitUntilAsync(() => voice.ActiveSessionCount == 0);

        Assert.Equal(RemoteVoice.Errors.Expired,
            (await voice.ReceiveAsync("phone", session, 1, Pcm(Speech(1600)), true, default)).Error);
        await WaitUntilAsync(() => transcriber.Disposed);
    }

    [Fact]
    public async Task WithoutTheSpeechModelThePhoneIsAskedToSetItUp()
    {
        var created = 0;
        using var voice = Dictation(TestVoiceModels.Missing(), _ =>
        {
            created++;
            return new RecordingTranscriber();
        });

        var result = await voice.ReceiveAsync("phone", Guid.NewGuid(), 0, Pcm(Said(1600)), false, default);

        Assert.False(result.Ok);
        Assert.Equal(RemoteVoice.Errors.NeedsModel, result.Error);
        Assert.Equal(RemoteVoice.States.NeedsModel, result.Voice!.State);
        Assert.Equal(4, result.Voice.DownloadBytes);
        Assert.Equal(0, created);
        Assert.Equal(0, voice.ActiveSessionCount);
    }

    [Fact]
    public async Task ADamagedModelStopsTheDictationAndAsksToSetItUpAgain()
    {
        var model = TestVoiceModels.Installed();
        var transcriber = new RecordingTranscriber
        {
            ModelError = new VoiceInputException(VoiceInputErrorKind.Model, "damaged")
        };
        using var voice = Dictation(model, _ => transcriber);
        var session = Guid.NewGuid();

        // The model fails to load while the phone keeps talking; the first piece after that hears about it.
        RemoteVoiceResult next;
        var sequence = 0;
        do
        {
            next = await voice.ReceiveAsync(
                "phone", session, sequence, Pcm(sequence == 0 ? Said(1600) : Speech(320)), false, default);
            sequence++;
            if (next.Ok)
                await Task.Delay(10);
        }
        while (next.Ok && sequence < 500);

        Assert.False(model.IsInstalled);
        Assert.Equal(RemoteVoice.Errors.NeedsModel, next.Error);
        Assert.Equal(RemoteVoice.States.NeedsModel, next.Voice!.State);
        Assert.Equal(0, voice.ActiveSessionCount);
    }

    [Fact]
    public async Task SilenceAndSoundWithoutWordsAreToldApart()
    {
        using var voice = Dictation(TestVoiceModels.Installed(), _ => new RecordingTranscriber(""));

        var silent = await voice.ReceiveAsync("phone", Guid.NewGuid(), 0, new byte[RemoteVoice.BytesPerSecond], true, default);
        var noWords = await voice.ReceiveAsync("phone", Guid.NewGuid(), 0, Pcm(Said(3200)), true, default);

        Assert.Equal(RemoteVoice.Errors.Silent, silent.Error);
        Assert.Equal(RemoteVoice.Errors.NoSpeech, noWords.Error);
    }

    [Fact]
    public async Task APhonesNewDictationReplacesItsOldOneAndOthersWaitTheirTurn()
    {
        var transcribers = new ConcurrentQueue<RecordingTranscriber>();
        using var voice = Dictation(TestVoiceModels.Installed(), _ =>
        {
            var transcriber = new RecordingTranscriber("words");
            transcribers.Enqueue(transcriber);
            return transcriber;
        });

        Assert.True((await voice.ReceiveAsync("phone", Guid.NewGuid(), 0, Pcm(Said(1600)), false, default)).Ok);
        Assert.True((await voice.ReceiveAsync("tablet", Guid.NewGuid(), 0, Pcm(Said(1600)), false, default)).Ok);
        Assert.Equal(RemoteVoice.Errors.Busy,
            (await voice.ReceiveAsync("laptop", Guid.NewGuid(), 0, Pcm(Said(1600)), false, default)).Error);
        Assert.True((await voice.ReceiveAsync("phone", Guid.NewGuid(), 0, Pcm(Said(1600)), false, default)).Ok);

        Assert.Equal(RemoteVoiceDictation.MaxActiveSessions, voice.ActiveSessionCount);
        await WaitUntilAsync(() => transcribers.First().Disposed);
    }

    [Fact]
    public async Task APhonesNextDictationNeverCutsOffTheOneItIsWaitingToHear()
    {
        var decoding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transcribers = new ConcurrentQueue<RecordingTranscriber>();
        using var voice = Dictation(TestVoiceModels.Installed(), _ =>
        {
            var transcriber = new RecordingTranscriber("buy the milk") { Decoding = decoding.Task };
            transcribers.Enqueue(transcriber);
            return transcriber;
        });
        var first = Guid.NewGuid();
        Assert.True((await voice.ReceiveAsync("phone", first, 0, Pcm(Said(3200)), false, default)).Ok);

        // The phone asks for its words and, while the PC still decodes them, dictates in another chat.
        var words = voice.ReceiveAsync("phone", first, 1, Pcm(Speech(1600)), true, default);
        await transcribers.First().Transcribing.Task.WaitAsync(Timeout);
        Assert.True((await voice.ReceiveAsync("phone", Guid.NewGuid(), 0, Pcm(Said(1600)), false, default)).Ok);
        decoding.SetResult();

        var heard = await words.WaitAsync(Timeout);
        Assert.True(heard.Ok);
        Assert.Equal("buy the milk", heard.Text);
        Assert.Equal(1, voice.ActiveSessionCount);
    }

    [Fact]
    public async Task ADictationThrownAwayWhileItsModelLoadsKeepsItsPlaceUntilTheModelIsGone()
    {
        var loads = new ConcurrentQueue<TaskCompletionSource>();
        var transcribers = new ConcurrentQueue<RecordingTranscriber>();
        using var voice = Dictation(TestVoiceModels.Installed(), _ =>
        {
            var load = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            loads.Enqueue(load);
            var transcriber = new RecordingTranscriber { Loading = load.Task };
            transcribers.Enqueue(transcriber);
            return transcriber;
        });
        int ModelsInMemory() => transcribers.Count(static transcriber => !transcriber.Disposed);

        for (var thrownAway = 0; thrownAway < RemoteVoiceDictation.MaxActiveSessions; thrownAway++)
        {
            var session = Guid.NewGuid();
            Assert.True((await voice.ReceiveAsync("phone", session, 0, Pcm(Said(1600)), false, default)).Ok);
            voice.Cancel("phone", session);
        }
        Assert.Equal(RemoteVoiceDictation.MaxActiveSessions, ModelsInMemory());

        // The next dictation waits for one of those models to go rather than loading another beside them.
        var next = voice.ReceiveAsync("phone", Guid.NewGuid(), 0, Pcm(Said(1600)), false, default);
        await Task.Delay(200);
        Assert.False(next.IsCompleted);
        Assert.Equal(RemoteVoiceDictation.MaxActiveSessions, ModelsInMemory());

        loads.First().SetResult();
        Assert.True((await next.WaitAsync(Timeout)).Ok);
        Assert.Equal(RemoteVoiceDictation.MaxActiveSessions, ModelsInMemory());
        Assert.Equal(1, voice.ActiveSessionCount);

        foreach (var load in loads)
            load.TrySetResult();
        await WaitUntilAsync(() => ModelsInMemory() == 1);
    }

    [Fact]
    public async Task CancellingThrowsTheDictationAway()
    {
        var transcriber = new RecordingTranscriber("words");
        using var voice = Dictation(TestVoiceModels.Installed(), _ => transcriber);
        var session = Guid.NewGuid();
        Assert.True((await voice.ReceiveAsync("phone", session, 0, Pcm(Said(1600)), false, default)).Ok);

        voice.Cancel("tablet", session);
        Assert.Equal(1, voice.ActiveSessionCount);
        voice.Cancel("phone", session);

        Assert.Equal(0, voice.ActiveSessionCount);
        Assert.Equal(RemoteVoice.Errors.Expired,
            (await voice.ReceiveAsync("phone", session, 1, Pcm(Speech(1600)), true, default)).Error);
        await WaitUntilAsync(() => transcriber.Disposed);
        Assert.Empty(transcriber.PhraseLengths);
    }

    [Fact]
    public async Task ThePhoneStartsTheModelsDownloadOnceAndWatchesItFinish()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var downloads = 0;
        var model = TestVoiceModels.Missing(async token =>
        {
            Interlocked.Increment(ref downloads);
            await gate.Task.WaitAsync(token);
            return new MemoryStream([1, 2, 3, 4]);
        });
        using var voice = Dictation(model, _ => new RecordingTranscriber());

        Assert.Equal(RemoteVoice.States.NeedsModel, (await voice.GetStateAsync()).State);
        var started = await voice.InstallAsync();
        var again = await voice.InstallAsync();
        gate.SetResult();
        await WaitUntilAsync(async () => (await voice.GetStateAsync()).State == RemoteVoice.States.Ready);

        Assert.Equal(RemoteVoice.States.Downloading, started.State);
        Assert.Equal(RemoteVoice.States.Downloading, again.State);
        Assert.Equal(1, downloads);
        var ready = await voice.GetStateAsync();
        Assert.Equal(ready.DownloadBytes, ready.ReceivedBytes);
        Assert.False(ready.DownloadFailed);
    }

    [Fact]
    public async Task ACancelledDownloadLeavesNothingAndAFailedOneSaysSo()
    {
        var cancelledModel = TestVoiceModels.Missing(async token =>
        {
            await Task.Delay(System.Threading.Timeout.Infinite, token);
            return Stream.Null;
        });
        using var cancelling = Dictation(cancelledModel, _ => new RecordingTranscriber());
        Assert.Equal(RemoteVoice.States.Downloading, (await cancelling.InstallAsync()).State);
        var cancelled = await cancelling.CancelInstallAsync();
        Assert.Equal(RemoteVoice.States.NeedsModel, cancelled.State);
        Assert.False(cancelled.DownloadFailed);

        var failingModel = TestVoiceModels.Missing(_ => throw new HttpRequestException("offline"));
        using var failing = Dictation(failingModel, _ => new RecordingTranscriber());
        await failing.InstallAsync();
        await WaitUntilAsync(async () => (await failing.GetStateAsync()).DownloadFailed);
        Assert.Equal(RemoteVoice.States.NeedsModel, (await failing.GetStateAsync()).State);
        Assert.False(cancelledModel.IsInstalled);
    }

    [Fact]
    public async Task APcThatCantRunTheModelSaysSo()
    {
        using var voice = new RemoteVoiceDictation(
            () => null, () => Task.FromResult(TestVoiceModels.Installed()), _ => new RecordingTranscriber(),
            isSupported: false, RemoteVoice.IdleTimeout);

        Assert.Equal(RemoteVoice.States.Unavailable, (await voice.GetStateAsync()).State);
        Assert.Equal(RemoteVoice.Errors.Unavailable,
            (await voice.ReceiveAsync("phone", Guid.NewGuid(), 0, Pcm(Said(1600)), true, default)).Error);
    }

    private static RemoteVoiceDictation Dictation(
        VoiceModelStore model,
        Func<VoiceModelStore, IVoiceInputBackend> createTranscriber,
        Func<string?>? language = null,
        TimeSpan? idleTimeout = null)
        => new(language ?? (() => null), () => Task.FromResult(model), createTranscriber, isSupported: true,
            idleTimeout ?? TimeSpan.FromMinutes(1));

    /// <summary>Audio as a phone sends it: 16-bit little-endian PCM.</summary>
    internal static byte[] Pcm(params float[][] parts)
    {
        var samples = parts.SelectMany(static part => part).ToArray();
        var bytes = new byte[samples.Length * 2];
        for (var index = 0; index < samples.Length; index++)
            BinaryPrimitives.WriteInt16LittleEndian(
                bytes.AsSpan(index * 2), (short)Math.Clamp(samples[index] * 32768f, short.MinValue, short.MaxValue));
        return bytes;
    }

    private static Task WaitUntilAsync(Func<bool> condition) => WaitUntilAsync(() => Task.FromResult(condition()));

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The condition was never met.");
            await Task.Delay(20);
        }
    }

    /// <summary>A speech model that hears the given phrases in turn and remembers what it was asked to decode.</summary>
    private sealed class RecordingTranscriber(params string[] results) : IVoiceInputBackend
    {
        private int _decoded;

        public Exception? ModelError { get; init; }
        /// <summary>A model load under way, which nothing can stop part way, as Whisper's own.</summary>
        public Task? Loading { get; init; }
        /// <summary>Holds each decode until it completes, as a slow computer's would.</summary>
        public Task? Decoding { get; init; }
        public TaskCompletionSource Transcribing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<int> PhraseLengths { get; } = new();
        public ConcurrentQueue<string?> Languages { get; } = new();
        public bool Disposed { get; private set; }

        public Task LoadModelAsync(CancellationToken cancellationToken)
            => ModelError is not null ? Task.FromException(ModelError) : Loading ?? Task.CompletedTask;

        public Task StartCaptureAsync(VoiceAudioCallback onAudio, CancellationToken cancellationToken)
            => throw new InvalidOperationException("A phone's dictation never opens this computer's microphone.");

        public void StopCapture()
        {
        }

        public async Task<VoiceTranscript> TranscribeAsync(
            float[] samples, string? language, bool preview, CancellationToken cancellationToken)
        {
            Assert.False(preview, "Nobody watches a phone's words arrive, so none are previewed.");
            var index = Interlocked.Increment(ref _decoded) - 1;
            PhraseLengths.Enqueue(samples.Length);
            Languages.Enqueue(language);
            Transcribing.TrySetResult();
            if (Decoding is { } decoding)
                await decoding.WaitAsync(cancellationToken);
            var text = results.Length == 0 ? "words" : results[Math.Min(index, results.Length - 1)];
            return new VoiceTranscript(text, language ?? "en");
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
