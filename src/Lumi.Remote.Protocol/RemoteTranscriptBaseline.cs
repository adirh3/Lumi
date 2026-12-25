using System.Globalization;
using System.Runtime.CompilerServices;

namespace Lumi.Remote.Protocol;

/// <summary>
/// The window of a chat a phone holds, named for a PC that can leave out what is still the same
/// (<see cref="RemoteTranscriptReuse.OmitKnown"/>), and put back into the answer here.
/// </summary>
public sealed class RemoteTranscriptBaseline
{
    /// <summary>How many of the newest turn's last rows are named one by one. The rows before them share one name.</summary>
    private const int NamedRows = 60;

    // Rows and turns are never edited once they arrived, so each is named once however often it is refreshed: a row by the
    // PC where it did, by what it says otherwise.
    private static readonly ConditionalWeakTable<RemoteTranscriptItem, string> RowKeys = new();
    private static readonly ConditionalWeakTable<RemoteTranscriptTurn, string> TurnKeys = new();

    private readonly Dictionary<string, RemoteTranscriptItem> _rows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RemoteTranscriptTurn> _turns = new(StringComparer.Ordinal);
    private readonly List<RemoteTranscriptItem> _first = [];

    /// <param name="wholeTurns">The PC compares whole turns too (<see cref="RemoteProtocol.Capabilities.WorkCardsV1"/>).</param>
    public RemoteTranscriptBaseline(RemoteTranscript held, bool wholeTurns)
    {
        var rows = held.Turns.SelectMany(static turn => turn.Items).Take(RemoteTranscriptReuse.MaxKeys);
        if (wholeTurns && held.Turns is [.., var newest])
        {
            // The newest turn only stays as it is once Lumi is done with it.
            var isWorking = held.Status.IsBusy || held.Status.IsStreaming;
            foreach (var turn in (isWorking ? held.Turns.SkipLast(1) : held.Turns).TakeLast(RemoteTranscriptReuse.MaxKeys))
                _turns.TryAdd(TurnKeys.GetValue(turn, RemoteTranscriptReuse.Key), turn);
            _first.AddRange(newest.Items.SkipLast(NamedRows));
            rows = newest.Items.TakeLast(NamedRows);
        }

        foreach (var row in rows)
            _rows.TryAdd(KeyOf(row), row);

        var query = _rows.Count > 0 ? $"&rows={string.Join(',', _rows.Keys)}" : "";
        if (_turns.Count > 0)
            query += $"&turns={string.Join(',', _turns.Keys)}";
        if (_first.Count > 0)
            query += string.Create(CultureInfo.InvariantCulture, $"&first={_first.Count}.{RemoteTranscriptReuse.Key(_first.Select(KeyOf))}");
        Query = query;
    }

    /// <summary>What to add to a transcript request.</summary>
    public string Query { get; }

    /// <summary>Whether an answer left something out.</summary>
    public static bool IsNeededFor(RemoteTranscript transcript) =>
        transcript.Turns.Exists(static turn => turn.ItemOrder is not null || turn.SameAs is not null || turn.ItemsHeld > 0);

    /// <summary>Puts back what an answer left out. False when it names something this window doesn't have.</summary>
    public bool TryRestore(RemoteTranscript transcript)
    {
        for (var index = 0; index < transcript.Turns.Count; index++)
        {
            var turn = transcript.Turns[index];
            if (turn.SameAs is null)
                continue;
            if (!_turns.TryGetValue(turn.SameAs, out var held))
                return false;
            transcript.Turns[index] = held.Id == turn.Id ? held : held.WithId(turn.Id);
        }

        if (!RemoteTranscriptReuse.TryRestore(transcript, _rows, RowKeys.AddOrUpdate))
            return false;

        foreach (var turn in transcript.Turns)
        {
            if (turn.ItemsHeld == 0)
                continue;
            if (turn.ItemsHeld != _first.Count)
                return false;
            turn.Items = [.. _first, .. turn.Items];
            turn.ItemsHeld = 0;
        }

        return true;
    }

    private static string KeyOf(RemoteTranscriptItem row) => RowKeys.GetValue(row, RemoteTranscriptReuse.Key);
}