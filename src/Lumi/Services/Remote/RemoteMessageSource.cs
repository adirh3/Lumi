using System;
using System.Collections;
using System.Collections.Generic;
using Lumi.Models;

namespace Lumi.Services.Remote;

/// <summary>
/// A chat's transcript by absolute position, for the phone's windowed views. The newest positions
/// are the live messages the desktop holds (its tail, including anything streaming or unsaved); every
/// older position is read from the chat database a page at a time, only when a window selection
/// actually reaches it. Paging back through a 60,000-message chat therefore reads a few hundred
/// messages per request instead of the whole transcript. Read on a background thread.
/// </summary>
internal sealed class RemoteMessageSource : IReadOnlyList<ChatMessage>
{
    private const int PageSize = 256;

    private readonly Func<int, int, List<ChatMessage>> _readStored;
    private readonly int _storedCount;
    private readonly IReadOnlyList<ChatMessage> _tail;
    private readonly Dictionary<int, List<ChatMessage>> _pages = [];
    private const int FirstExchangeBatch = 32;
    private const int MaxExchangeBatch = 512;

    private readonly Func<int, long, int, ExchangeStartBatch>? _readExchangeStarts;

    // The stored exchange starts known so far, newest first: every start in [_startsFrom, _startsTo).
    private readonly List<ExchangeStart> _starts = [];
    private int _startsFrom;
    private int _startsTo = -1;
    private long _startsFromSeq;
    private bool _startsExhausted;

    /// <param name="readStored">Reads stored messages by absolute position: (start, count).</param>
    /// <param name="storedCount">Positions served from storage: the history before the live tail.</param>
    /// <param name="tail">The live messages that follow the stored positions.</param>
    /// <param name="readExchangeStarts">
    /// Reads up to (max) exchange starts before the stored position (end), newest first, without reading
    /// their messages or anything older than the last one: (end, the sequence at end when known or 0, max).
    /// Lets <see cref="TryFindExchangeStart"/> step over exchanges unread.
    /// </param>
    public RemoteMessageSource(
        Func<int, int, List<ChatMessage>> readStored,
        int storedCount,
        IReadOnlyList<ChatMessage> tail,
        Func<int, long, int, ExchangeStartBatch>? readExchangeStarts = null)
    {
        _readStored = readStored;
        _storedCount = Math.Max(0, storedCount);
        _tail = tail;
        _readExchangeStarts = readExchangeStarts;
    }

    public int Count => _storedCount + _tail.Count;

    /// <summary>Positions served from storage: everything before the live messages.</summary>
    public int StoredCount => _storedCount;

    /// <summary>Stored positions read so far (diagnostics and tests).</summary>
    public int ReadMessageCount { get; private set; }

    /// <summary>Sequence-index rows the exchange lookup has walked so far (diagnostics and tests).</summary>
    public int ReadExchangeRowCount { get; private set; }

    public ChatMessage this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
            if (index >= _storedCount)
                return _tail[index - _storedCount];

            var page = index / PageSize;
            if (!_pages.TryGetValue(page, out var messages))
            {
                var start = page * PageSize;
                messages = _readStored(start, Math.Min(PageSize, _storedCount - start));
                // Only these private history copies have no waiting task. Never settle the live tail.
                InteractionHistory.SettleInterrupted(messages);
                ReadMessageCount += messages.Count;
                _pages[page] = messages;
            }

            var offset = index - page * PageSize;
            // Storage changed underneath (the chat was edited meanwhile): report a quiet empty
            // message rather than failing the whole window.
            return offset < messages.Count ? messages[offset] : new ChatMessage { Role = "system", Content = "" };
        }
    }

    /// <summary>The messages in [<paramref name="start"/>, <paramref name="end"/>), in order.</summary>
    public List<ChatMessage> Slice(int start, int end)
    {
        start = Math.Clamp(start, 0, Count);
        end = Math.Clamp(end, start, Count);
        var slice = new List<ChatMessage>(end - start);
        for (var index = start; index < end; index++)
            slice.Add(this[index]);
        return slice;
    }

    /// <summary>
    /// The messages in [<paramref name="start"/>, <paramref name="end"/>) less the <paramref name="hidden"/>
    /// exchanges, each of which leaves only its wake in its place, so the exchanges around it keep their
    /// bounds. The hidden exchanges' messages are not read.
    /// </summary>
    public List<ChatMessage> SliceExcept(int start, int end, IReadOnlyList<HiddenExchange> hidden)
    {
        start = Math.Clamp(start, 0, Count);
        end = Math.Clamp(end, start, Count);
        var slice = new List<ChatMessage>();
        var next = 0;
        for (var index = start; index < end; index++)
        {
            while (next < hidden.Count && hidden[next].End <= index)
                next++;
            if (next < hidden.Count && hidden[next].Start <= index)
            {
                slice.Add(hidden[next].Wake);
                index = hidden[next].End - 1;
                continue;
            }

            slice.Add(this[index]);
        }

        return slice;
    }

    /// <summary>
    /// The start of the exchange before <paramref name="end"/>, found without reading the messages it
    /// skips: the live tail is searched in memory, the stored history through its exchange index, read
    /// back from the first position asked about in growing batches, so a page reads only the starts it
    /// steps over and never the history before them. False without an index, or when no user message
    /// comes before <paramref name="end"/>.
    /// </summary>
    public bool TryFindExchangeStart(int end, out ExchangeStart start)
    {
        start = default;
        end = Math.Min(end, Count);
        for (var index = end - 1; index >= _storedCount; index--)
        {
            var message = _tail[index - _storedCount];
            if (message.Role == "user")
            {
                start = new ExchangeStart(index, message.Id, message.JobRun);
                return true;
            }
        }

        if (_readExchangeStarts is null)
            return false;

        var limit = Math.Max(0, Math.Min(end, _storedCount));
        if (_startsTo < 0 || limit < _startsFrom || limit > _startsTo)
        {
            // Not next to what is known (a page elsewhere in the transcript): start over from here.
            _starts.Clear();
            _startsFrom = _startsTo = limit;
            _startsFromSeq = 0;
            _startsExhausted = limit == 0;
        }

        while (true)
        {
            // The newest known start before limit; the list is newest first.
            var low = 0;
            var high = _starts.Count;
            while (low < high)
            {
                var middle = low + (high - low) / 2;
                if (_starts[middle].Position < limit)
                    high = middle;
                else
                    low = middle + 1;
            }

            if (low < _starts.Count)
            {
                start = _starts[low];
                return true;
            }

            if (_startsExhausted)
                return false;

            var max = Math.Clamp(_starts.Count, FirstExchangeBatch, MaxExchangeBatch);
            var batch = _readExchangeStarts(_startsFrom, _startsFromSeq, max);
            ReadExchangeRowCount += batch.RowsRead;
            _starts.AddRange(batch.Starts);
            if (batch.Starts.Count < max)
            {
                _startsFrom = 0;
                _startsExhausted = true;
            }
            else
            {
                _startsFrom = batch.Starts[^1].Position;
                _startsFromSeq = batch.Starts[^1].Seq;
            }
        }
    }

    /// <summary>The position of the user message that starts the turn holding <paramref name="index"/>.</summary>
    public int FindTurnStart(int index)
    {
        index = Math.Clamp(index, 0, Math.Max(0, Count - 1));
        while (index > 0 && this[index].Role != "user")
            index--;
        return index;
    }

    /// <summary>The position after the turn holding <paramref name="index"/> (its next user message, or the end).</summary>
    public int FindTurnEnd(int index)
    {
        var end = index + 1;
        while (end < Count && this[end].Role != "user")
            end++;
        return end;
    }

    public IEnumerator<ChatMessage> GetEnumerator()
    {
        for (var index = 0; index < Count; index++)
            yield return this[index];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
