using System.Diagnostics;
using Lumi.Remote.Protocol;

namespace Lumi.Mobile.Services;

/// <summary>
/// The latest windows of a few chats, read ahead of their open so opening one shows it at once while the desktop
/// confirms it. A read is only good for the chat as the list showed it when it started: it is handed over once, and
/// dropped when the chat changes, after a few minutes, or when the phone stops reading ahead. One chat is read at a
/// time. Reads never fault: a failure is null, and a chat whose read failed is not read again for a while.
/// </summary>
internal sealed class TranscriptPrefetchCache
{
    internal const int Capacity = 6;
    internal static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);

    private readonly Func<Guid, CancellationToken, Task<RemoteTranscript?>> _read;
    private readonly TimeProvider _time;
    private readonly object _sync = new();

    // Most recently wanted first.
    private readonly List<Entry> _entries = [];

    internal TranscriptPrefetchCache(Func<Guid, CancellationToken, Task<RemoteTranscript?>> read, TimeProvider time)
    {
        _read = read;
        _time = time;
    }

    /// <summary>
    /// Reads the chat ahead of its open, unless its read as of <paramref name="updatedAt"/> is held, on its way, or
    /// failed moments ago. While another chat is read, only the user's <paramref name="intent"/> to open this one
    /// starts its read, in place of the other. Returns the read on its way, if any.
    /// </summary>
    internal Task<RemoteTranscript?>? Prefetch(Guid chatId, DateTimeOffset updatedAt, bool intent)
    {
        List<CancellationTokenSource>? cancelled = null;
        Task<RemoteTranscript?>? read = null;
        lock (_sync)
        {
            var index = _entries.FindIndex(entry => entry.ChatId == chatId);
            if (index >= 0)
            {
                var entry = _entries[index];
                if (entry.UpdatedAt == updatedAt && (entry.IsInFlight || IsHeld(entry) || IsBlocked(entry)))
                {
                    _entries.RemoveAt(index);
                    _entries.Insert(0, entry);
                    if (!entry.IsInFlight)
                        return null;

                    if (intent)
                        CancelInFlightLocked(ref cancelled, except: entry);
                    read = entry.Read;
                }
                else
                {
                    RemoveAtLocked(index, ref cancelled);
                }
            }

            if (read is null && (intent || !_entries.Exists(static entry => entry.IsInFlight)))
            {
                CancelInFlightLocked(ref cancelled);
                var entry = Start(chatId, updatedAt);
                _entries.Insert(0, entry);
                TrimLocked();
                read = entry.Read;
            }
        }

        Cancel(cancelled);
        return read;
    }

    /// <summary>
    /// Hands over the chat's read for its open: the one on its way, or a held one still current as of
    /// <paramref name="updatedAt"/> (null when the chat is unknown or running). Reads of other chats stop, so they
    /// do not slow the open down.
    /// </summary>
    internal Task<RemoteTranscript?>? Take(Guid chatId, DateTimeOffset? updatedAt)
    {
        List<CancellationTokenSource>? cancelled = null;
        Task<RemoteTranscript?>? read = null;
        lock (_sync)
        {
            var index = _entries.FindIndex(entry => entry.ChatId == chatId);
            if (index >= 0)
            {
                var entry = _entries[index];
                if (entry.UpdatedAt == updatedAt && (entry.IsInFlight || IsHeld(entry)))
                {
                    _entries.RemoveAt(index);
                    read = entry.Read;
                }
                else
                {
                    RemoveAtLocked(index, ref cancelled);
                }
            }

            CancelInFlightLocked(ref cancelled);
        }

        Cancel(cancelled);
        return read;
    }

    /// <summary>Completes once no chat is being read ahead.</summary>
    internal Task WhenIdle()
    {
        lock (_sync)
        {
            var reads = _entries.Where(static entry => entry.IsInFlight).Select(static entry => entry.Read).ToArray();
            return reads.Length == 0 ? Task.CompletedTask : Task.WhenAll(reads);
        }
    }

    /// <summary>
    /// Drops the reads no longer current, as <paramref name="isCurrent"/> tells from a chat and the update it was read
    /// as of, and those too old to be used.
    /// </summary>
    internal void Prune(Func<Guid, DateTimeOffset, bool> isCurrent)
    {
        Entry[] entries;
        lock (_sync)
            entries = [.. _entries];

        var dropped = entries
            .Where(entry => !isCurrent(entry.ChatId, entry.UpdatedAt)
                            || !(entry.IsInFlight || IsHeld(entry) || IsBlocked(entry)))
            .ToArray();
        if (dropped.Length == 0)
            return;

        List<CancellationTokenSource>? cancelled = null;
        lock (_sync)
        {
            foreach (var entry in dropped)
            {
                if (_entries.Remove(entry) && entry.IsInFlight)
                    (cancelled ??= []).Add(entry.Cancellation);
            }
        }

        Cancel(cancelled);
    }

    internal void Forget(Guid chatId)
    {
        List<CancellationTokenSource>? cancelled = null;
        lock (_sync)
        {
            var index = _entries.FindIndex(entry => entry.ChatId == chatId);
            if (index >= 0)
                RemoveAtLocked(index, ref cancelled);
        }

        Cancel(cancelled);
    }

    /// <summary>Stops the reads on their way, keeping the ones already held.</summary>
    internal void StopReads()
    {
        List<CancellationTokenSource>? cancelled = null;
        lock (_sync)
            CancelInFlightLocked(ref cancelled);

        Cancel(cancelled);
    }

    internal void Clear()
    {
        List<CancellationTokenSource>? cancelled = null;
        lock (_sync)
        {
            CancelInFlightLocked(ref cancelled);
            _entries.Clear();
        }

        Cancel(cancelled);
    }

    private Entry Start(Guid chatId, DateTimeOffset updatedAt)
    {
        var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        var read = Task.Run<RemoteTranscript?>(async () =>
        {
            try
            {
                return await _read(chatId, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (ex is not OperationCanceledException)
                    Trace.TraceInformation($"[Mobile] Reading a chat ahead of its open failed: {ex.Message}");
                return null;
            }
        });
        return new Entry(chatId, updatedAt, _time.GetTimestamp(), cancellation, read);
    }

    private bool IsHeld(Entry entry) =>
        entry.Read.IsCompletedSuccessfully && entry.Read.Result is not null
                                           && _time.GetElapsedTime(entry.StartedAt) < MaxAge;

    private bool IsBlocked(Entry entry) =>
        entry.Read.IsCompleted && !(entry.Read.IsCompletedSuccessfully && entry.Read.Result is not null)
                               && _time.GetElapsedTime(entry.StartedAt) < RetryDelay;

    private void RemoveAtLocked(int index, ref List<CancellationTokenSource>? cancelled)
    {
        var entry = _entries[index];
        _entries.RemoveAt(index);
        if (entry.IsInFlight)
            (cancelled ??= []).Add(entry.Cancellation);
    }

    // A stopped read is dropped rather than kept as failed, so it can start again at once.
    private void CancelInFlightLocked(ref List<CancellationTokenSource>? cancelled, Entry? except = null)
    {
        for (var index = _entries.Count - 1; index >= 0; index--)
        {
            if (_entries[index].IsInFlight && _entries[index] != except)
                RemoveAtLocked(index, ref cancelled);
        }
    }

    // Only one read is ever on its way, so the least recently wanted finished reads make room.
    private void TrimLocked()
    {
        for (var index = _entries.Count - 1; _entries.Count > Capacity && index >= 0; index--)
        {
            if (!_entries[index].IsInFlight)
                _entries.RemoveAt(index);
        }
    }

    private static void Cancel(List<CancellationTokenSource>? cancelled)
    {
        if (cancelled is null)
            return;

        foreach (var cancellation in cancelled)
        {
            try
            {
                cancellation.Cancel();
            }
            catch (AggregateException ex)
            {
                Trace.TraceInformation($"[Mobile] Stopping a read ahead failed: {ex.Message}");
            }
        }
    }

    private sealed class Entry(
        Guid chatId,
        DateTimeOffset updatedAt,
        long startedAt,
        CancellationTokenSource cancellation,
        Task<RemoteTranscript?> read)
    {
        public Guid ChatId { get; } = chatId;
        public DateTimeOffset UpdatedAt { get; } = updatedAt;
        public long StartedAt { get; } = startedAt;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public Task<RemoteTranscript?> Read { get; } = read;
        public bool IsInFlight => !Read.IsCompleted;
    }
}
