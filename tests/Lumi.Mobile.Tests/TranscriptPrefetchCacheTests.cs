using System.Collections.Concurrent;
using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;
using Xunit;

namespace Lumi.Mobile.Tests;

public sealed class TranscriptPrefetchCacheTests
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(5);
    private static readonly DateTimeOffset Listed = new(2026, 10, 14, 7, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task OneChatIsReadAtATimeUnlessTheUserIsAboutToOpenAnother()
    {
        var reads = new FakeReads();
        var cache = new TranscriptPrefetchCache(reads.Read, new ManualTimeProvider());
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());

        var readA = cache.Prefetch(a, Listed, intent: false);
        Assert.NotNull(readA);
        Assert.Same(readA, cache.Prefetch(a, Listed, intent: false));
        // Another chat waits for this read rather than slowing it down...
        Assert.Null(cache.Prefetch(b, Listed, intent: false));
        Assert.False(cache.WhenIdle().IsCompleted);

        // ...unless the pointer rests on it: its read takes the place of the other.
        var readB = cache.Prefetch(b, Listed, intent: true);
        Assert.NotNull(readB);
        Assert.Null(await readA.WaitAsync(WaitTimeout));
        Assert.False(cache.WhenIdle().IsCompleted);
        reads.Answer(b);
        Assert.NotNull(await readB.WaitAsync(WaitTimeout));
        await cache.WhenIdle().WaitAsync(WaitTimeout);

        // A stopped read is not held against its chat: it is read again as soon as nothing else is.
        var again = cache.Prefetch(a, Listed, intent: false);
        Assert.NotNull(again);
        Assert.NotSame(readA, again);
        reads.Answer(a);
        Assert.NotNull(await again.WaitAsync(WaitTimeout));
    }

    [Fact]
    public async Task AHeldReadIsHandedOverOnceAndOnlyForTheChatAsItWasRead()
    {
        var reads = new FakeReads();
        var cache = new TranscriptPrefetchCache(reads.Read, new ManualTimeProvider());
        var a = Guid.NewGuid();

        // A chat already read is not read again, even when the pointer rests on it.
        var held = await ReadAsync(cache, reads, a);
        Assert.Null(cache.Prefetch(a, Listed, intent: false));
        Assert.Null(cache.Prefetch(a, Listed, intent: true));
        Assert.Same(held, cache.Take(a, Listed));
        Assert.Null(cache.Take(a, Listed));

        // Changed since its read, or running now, the chat's read is dropped.
        await ReadAsync(cache, reads, a);
        Assert.Null(cache.Take(a, Listed.AddMinutes(1)));
        Assert.Null(cache.Take(a, Listed));
        await ReadAsync(cache, reads, a);
        Assert.Null(cache.Take(a, updatedAt: null));
        Assert.Null(cache.Take(a, Listed));
    }

    [Fact]
    public async Task AChatWhoseReadFailedIsNotReadAgainForAWhileUnlessItChanges()
    {
        var reads = new FakeReads();
        var time = new ManualTimeProvider();
        var cache = new TranscriptPrefetchCache(reads.Read, time);
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());

        var failed = cache.Prefetch(a, Listed, intent: false);
        Assert.NotNull(failed);
        reads.Fail(a);
        Assert.Null(await failed.WaitAsync(WaitTimeout));
        Assert.Null(cache.Prefetch(a, Listed, intent: false));
        Assert.Null(cache.Prefetch(a, Listed, intent: true));

        reads.Renew(a);
        var changed = cache.Prefetch(a, Listed.AddMinutes(1), intent: false);
        Assert.NotNull(changed);
        reads.Answer(a);
        Assert.NotNull(await changed.WaitAsync(WaitTimeout));

        var failedB = cache.Prefetch(b, Listed, intent: false);
        Assert.NotNull(failedB);
        reads.Fail(b);
        Assert.Null(await failedB.WaitAsync(WaitTimeout));
        time.Freeze(TranscriptPrefetchCache.RetryDelay - TimeSpan.FromSeconds(1));
        Assert.Null(cache.Prefetch(b, Listed, intent: false));
        time.Freeze(TimeSpan.FromSeconds(1));
        reads.Renew(b);
        var retried = cache.Prefetch(b, Listed, intent: false);
        Assert.NotNull(retried);
        reads.Answer(b);
        Assert.NotNull(await retried.WaitAsync(WaitTimeout));
    }

    [Fact]
    public async Task AReadIsHeldOnlyForAFewMinutes()
    {
        var reads = new FakeReads();
        var time = new ManualTimeProvider();
        var cache = new TranscriptPrefetchCache(reads.Read, time);
        var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var heldA = await ReadAsync(cache, reads, a);
        await ReadAsync(cache, reads, b);
        var heldC = await ReadAsync(cache, reads, c);

        time.Freeze(TranscriptPrefetchCache.MaxAge - TimeSpan.FromSeconds(1));
        Assert.Same(heldA, cache.Take(a, Listed));

        time.Freeze(TimeSpan.FromSeconds(1));
        Assert.Null(cache.Take(b, Listed));
        reads.Renew(c);
        var again = cache.Prefetch(c, Listed, intent: false);
        Assert.NotNull(again);
        Assert.NotSame(heldC, again);
        reads.Answer(c);
        Assert.NotNull(await again.WaitAsync(WaitTimeout));
        Assert.Same(again, cache.Take(c, Listed));
    }

    [Fact]
    public async Task AnOpenStopsTheOtherReadsButTakesOverItsOwn()
    {
        var reads = new FakeReads();
        var cache = new TranscriptPrefetchCache(reads.Read, new ManualTimeProvider());
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());

        // Opening another chat stops this one's read, so that it does not slow the open down.
        var stopped = cache.Prefetch(a, Listed, intent: false);
        Assert.NotNull(stopped);
        Assert.Null(cache.Take(b, Listed));
        Assert.Null(await stopped.WaitAsync(WaitTimeout));
        Assert.True(cache.WhenIdle().IsCompleted);

        // A chat opened while it is read takes that read over: it goes on, and is no longer reading ahead.
        var read = cache.Prefetch(a, Listed, intent: false);
        Assert.NotNull(read);
        Assert.NotSame(stopped, read);
        Assert.Same(read, cache.Take(a, Listed));
        Assert.True(cache.WhenIdle().IsCompleted);
        reads.Answer(a);
        Assert.NotNull(await read.WaitAsync(WaitTimeout));
        Assert.Null(cache.Take(a, Listed));
    }

    [Fact]
    public async Task StoppingKeepsTheHeldReadsWhileForgettingPruningAndClearingDropThem()
    {
        var reads = new FakeReads();
        var cache = new TranscriptPrefetchCache(reads.Read, new ManualTimeProvider());
        var (a, b, c, d, e) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await ReadAsync(cache, reads, a);
        await ReadAsync(cache, reads, b);
        var heldC = await ReadAsync(cache, reads, c);

        // In the background, the read on its way stops, and starts again in front; the reads held stay.
        var stopped = cache.Prefetch(d, Listed, intent: false);
        Assert.NotNull(stopped);
        cache.StopReads();
        Assert.Null(await stopped.WaitAsync(WaitTimeout));
        Assert.True(cache.WhenIdle().IsCompleted);
        var restarted = cache.Prefetch(d, Listed, intent: false);
        Assert.NotNull(restarted);
        Assert.NotSame(stopped, restarted);

        // A chat deleted is forgotten, and one that changed since its read is pruned.
        cache.Forget(a);
        cache.Prune((chatId, _) => chatId != b);
        reads.Answer(d);
        await restarted.WaitAsync(WaitTimeout);
        Assert.Null(cache.Take(a, Listed));
        Assert.Null(cache.Take(b, Listed));
        Assert.Same(heldC, cache.Take(c, Listed));

        // Turning the option off drops everything, the read on its way included.
        var cleared = cache.Prefetch(e, Listed, intent: false);
        Assert.NotNull(cleared);
        cache.Clear();
        Assert.Null(await cleared.WaitAsync(WaitTimeout));
        Assert.Null(cache.Take(d, Listed));
    }

    [Fact]
    public async Task OnlyTheChatsMostRecentlyWantedAreKept()
    {
        var reads = new FakeReads();
        var cache = new TranscriptPrefetchCache(reads.Read, new ManualTimeProvider());
        var chats = Enumerable.Range(0, TranscriptPrefetchCache.Capacity + 1).Select(_ => Guid.NewGuid()).ToArray();
        var held = new Task<RemoteTranscript?>[chats.Length];
        for (var index = 0; index < TranscriptPrefetchCache.Capacity; index++)
            held[index] = await ReadAsync(cache, reads, chats[index]);

        // The oldest read, wanted again, is kept over the next oldest when one more chat is read.
        Assert.Null(cache.Prefetch(chats[0], Listed, intent: false));
        held[^1] = await ReadAsync(cache, reads, chats[^1]);

        Assert.Null(cache.Take(chats[1], Listed));
        foreach (var index in new[] { 0, 2, 3, 4, 5, 6 })
            Assert.Same(held[index], cache.Take(chats[index], Listed));
    }

    /// <summary>Reads the chat ahead as listed and answers it, returning the read now held.</summary>
    private static async Task<Task<RemoteTranscript?>> ReadAsync(TranscriptPrefetchCache cache, FakeReads reads, Guid chatId)
    {
        reads.Renew(chatId);
        var read = cache.Prefetch(chatId, Listed, intent: false);
        Assert.NotNull(read);
        reads.Answer(chatId);
        Assert.NotNull(await read.WaitAsync(WaitTimeout));
        return read;
    }

    /// <summary>Reads that wait for the test to answer or fail them, chat by chat.</summary>
    private sealed class FakeReads
    {
        private readonly ConcurrentDictionary<Guid, TaskCompletionSource<RemoteTranscript?>> _gates = new();

        public Task<RemoteTranscript?> Read(Guid chatId, CancellationToken cancellationToken) =>
            Gate(chatId).Task.WaitAsync(cancellationToken);

        public void Answer(Guid chatId) => Gate(chatId).TrySetResult(new RemoteTranscript { ChatId = chatId });

        public void Fail(Guid chatId) => Gate(chatId).TrySetException(new HttpRequestException("The link dropped."));

        /// <summary>Makes the chat's next read wait for a new answer.</summary>
        public void Renew(Guid chatId) =>
            _gates[chatId] = new TaskCompletionSource<RemoteTranscript?>(TaskCreationOptions.RunContinuationsAsynchronously);

        private TaskCompletionSource<RemoteTranscript?> Gate(Guid chatId) =>
            _gates.GetOrAdd(chatId, _ => new TaskCompletionSource<RemoteTranscript?>(TaskCreationOptions.RunContinuationsAsynchronously));
    }
}
