using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services.Storage;

namespace Lumi.Services.Remote;

/// <summary>
/// Long exchanges Lumi is done with, as phones show them. A chat's window holds whole exchanges, and a phone reads it again
/// with every step of the reply after them. One of thousands of steps takes the PC up to a second to read and to fold into
/// its one line, so that is done once, until one of its messages changes.
/// </summary>
internal sealed class RemoteFinishedTurns : IDisposable
{
    /// <summary>Shorter ones are worked out as fast as they are looked up.</summary>
    internal const int MinMessages = 100;
    private const int MaxBytes = 8 * 1024 * 1024;

    private readonly DataStore _dataStore;
    private readonly object _sync = new();
    private readonly Dictionary<(Guid ChatId, Guid MessageId), Entry> _turns = [];
    private readonly List<Reading> _readings = [];
    private long _uses;

    public RemoteFinishedTurns(DataStore dataStore)
    {
        _dataStore = dataStore;
        dataStore.ChatContentChanged += OnChatContentChanged;
    }

    /// <summary>Starts one read of a chat.</summary>
    /// <param name="shape">What a turn depends on besides its messages. One kept under another isn't found.</param>
    /// <param name="pictures">The local pictures the chat made showable.</param>
    /// <param name="runningCallIds">The calls whose work goes on in the background.</param>
    public Reading Read(Guid chatId, RemoteMessageSource messages, string shape, IReadOnlySet<string> pictures, IReadOnlySet<string>? runningCallIds)
    {
        var reading = new Reading(this, chatId, messages, shape, pictures, runningCallIds);
        lock (_sync)
            _readings.Add(reading);
        return reading;
    }

    public void Dispose() => _dataStore.ChatContentChanged -= OnChatContentChanged;

    private void OnChatContentChanged(ChatContentChange change)
    {
        lock (_sync)
        {
            foreach (var key in _turns.Where(turn => turn.Key.ChatId == change.ChatId && turn.Value.LastSeq >= change.FromSeq)
                         .Select(static turn => turn.Key).ToList())
                _turns.Remove(key);
            foreach (var reading in _readings.Where(reading => reading.ChatId == change.ChatId))
                reading.ChangedFrom = Math.Min(reading.ChangedFrom, change.FromSeq);
        }
    }

    /// <summary>One read of a chat: what it finds here, and what it adds.</summary>
    internal sealed class Reading(
        RemoteFinishedTurns owner,
        Guid chatId,
        RemoteMessageSource messages,
        string shape,
        IReadOnlySet<string> pictures,
        IReadOnlySet<string>? runningCallIds) : IDisposable
    {
        public Guid ChatId => chatId;

        /// <summary>Where the chat's stored messages changed since this read began: what it read from there on may be old.</summary>
        public long ChangedFrom { get; set; } = long.MaxValue;

        public bool HasAny
        {
            get
            {
                lock (owner._sync)
                    return owner._turns.Keys.Any(key => key.ChatId == chatId);
            }
        }

        /// <summary>The exchange of <paramref name="messageCount"/> messages that starts with this one of the user's.</summary>
        public FinishedTurn? Find(Guid messageId, int messageCount)
        {
            lock (owner._sync)
            {
                if (!owner._turns.TryGetValue((chatId, messageId), out var entry)
                    || entry.Shape != shape || entry.MessageCount != messageCount
                    || entry.Turn.Pictures.Any(picture => picture.IsShown != RemoteMarkdownImageFiles.TryResolveAuthorizedPath(picture.Target, pictures, out _)))
                    return null;
                entry.LastUse = ++owner._uses;
                return entry.Turn;
            }
        }

        /// <summary>Keeps the long exchanges of a window that Lumi is done with.</summary>
        public void Keep(TranscriptMessageWindow window, RemoteTranscript transcript)
        {
            foreach (var exchange in window.Exchanges)
            {
                // What the PC still has at hand can change before it is stored.
                if (exchange.End - exchange.Start < MinMessages || exchange.End > messages.StoredCount)
                    continue;
                var held = messages.Slice(exchange.Start, exchange.End);
                var rowId = held[0].Id.ToString("N");
                if (held[^1].StorageSeq <= 0
                    || held.Exists(message => message.ToolStatus == "InProgress"
                        || message.ToolCallId is { } call && runningCallIds?.Contains(call) == true)
                    || transcript.Turns.Find(turn => turn.Items is [{ Kind: RemoteProtocol.ItemKinds.User } first, ..] && first.Id == rowId) is not { } turn)
                    continue;

                var skills = new ShownSkills();
                foreach (var message in held)
                    skills.Take(message);
                Add(held[0].Id, new Entry(shape, held.Count, held[^1].StorageSeq, new FinishedTurn(
                    JsonSerializer.SerializeToUtf8Bytes(turn, RemoteJsonContext.Default.RemoteTranscriptTurn),
                    exchange.VisibleItems,
                    exchange.TextCharacters,
                    [.. skills.Names],
                    held.Where(static message => message.Role == "assistant")
                        .SelectMany(static message => RemoteMarkdownImages.Find(message.Content))
                        .Where(static picture => !RemoteMarkdownImageFiles.TryResolvePublicUri(picture.Target, out _))
                        .Select(picture => (picture.Target, RemoteMarkdownImageFiles.TryResolveAuthorizedPath(picture.Target, pictures, out _)))
                        .ToList())));
            }
        }

        private void Add(Guid messageId, Entry entry)
        {
            lock (owner._sync)
            {
                if (entry.LastSeq >= ChangedFrom)
                    return;
                entry.LastUse = ++owner._uses;
                owner._turns[(chatId, messageId)] = entry;
                while (owner._turns.Values.Sum(static kept => (long)kept.Turn.Json.Length) > MaxBytes)
                    owner._turns.Remove(owner._turns.MinBy(static turn => turn.Value.LastUse).Key);
            }
        }

        public void Dispose()
        {
            lock (owner._sync)
                owner._readings.Remove(this);
        }
    }

    private sealed record Entry(string Shape, int MessageCount, long LastSeq, FinishedTurn Turn)
    {
        public long LastUse { get; set; }
    }
}

/// <summary>A finished exchange as phones show it.</summary>
/// <param name="VisibleItems">What it counts for in a window (<see cref="RemoteProjector.SelectCompactTranscriptWindow"/>).</param>
/// <param name="Skills">The skills it showed, which the exchanges after it don't repeat.</param>
/// <param name="Pictures">The local pictures its answers name, and whether the chat had made each showable by then.</param>
internal sealed record FinishedTurn(
    byte[] Json,
    int VisibleItems,
    long TextCharacters,
    IReadOnlyList<string> Skills,
    IReadOnlyList<(string Target, bool IsShown)> Pictures)
{
    /// <summary>A turn of its own for one answer, which may go on changing it.</summary>
    public RemoteTranscriptTurn ToTurn() => JsonSerializer.Deserialize(Json, RemoteJsonContext.Default.RemoteTranscriptTurn)!;

    /// <summary>The message that stands for the exchange where its messages aren't read.</summary>
    public ChatMessage ToWake(Guid messageId) => new()
    {
        Id = messageId,
        Role = "user",
        ActiveSkills = Skills.Select(static name => new SkillReference { Name = name }).ToList()
    };
}