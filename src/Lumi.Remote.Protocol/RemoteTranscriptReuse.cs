namespace Lumi.Remote.Protocol;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

/// <summary>Reuses complete, immutable wire rows and turns. The desktop never has to remember what a phone received.</summary>
public static class RemoteTranscriptReuse
{
    private const int KeyLength = 16;
    public const int MaxKeys = 120;

    public static string Key(RemoteTranscriptItem item) =>
        Key(JsonSerializer.SerializeToUtf8Bytes(item, RemoteJsonContext.Default.RemoteTranscriptItem));

    /// <summary>Names a turn by all it shows. Its id only numbers it within one window, so that is left out.</summary>
    internal static string Key(RemoteTranscriptTurn turn) =>
        Key(JsonSerializer.SerializeToUtf8Bytes(turn.WithId(""), RemoteJsonContext.Default.RemoteTranscriptTurn));

    /// <summary>Names a run of rows as one.</summary>
    internal static string Key(IEnumerable<string> rowKeys) => Key(Encoding.ASCII.GetBytes(string.Concat(rowKeys)));

    private static string Key(ReadOnlySpan<byte> json) =>
        Convert.ToBase64String(SHA256.HashData(json)
            .AsSpan(0, 12)).Replace('+', '-').Replace('/', '_');

    public static HashSet<string>? Parse(string? value)
    {
        if (value is not { Length: > 0 and <= MaxKeys * (KeyLength + 1) })
            return null;

        var keys = value.Split(',');
        return keys.Length <= MaxKeys && keys.All(key => key.Length == KeyLength
            && key.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
            ? new HashSet<string>(keys, StringComparer.Ordinal)
            : null;
    }

    /// <summary>
    /// Leaves out what a phone says it holds (<see cref="RemoteTranscriptBaseline.Query"/>): whole turns, the first
    /// rows of the newest one, and single rows. So a refresh costs what changed, however long the chat or the turn is.
    /// </summary>
    public static void OmitKnown(RemoteTranscript transcript, Func<string, string?> query)
    {
        if (Parse(query("turns")) is { } turns)
        {
            for (var index = 0; index < transcript.Turns.Count; index++)
            {
                var turn = transcript.Turns[index];
                var key = Key(turn);
                if (turns.Contains(key))
                    transcript.Turns[index] = new RemoteTranscriptTurn { Id = turn.Id, SameAs = key };
            }
        }

        if (query("first") is { } first
            && first.Split('.') is [var countText, var firstKey]
            && int.TryParse(countText, NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            && transcript.Turns is [.., var newest]
            && count > 0
            && count <= newest.Items.Count
            && Key(newest.Items.Take(count).Select(Key)) == firstKey)
        {
            newest.ItemsHeld = count;
            newest.Items = newest.Items.Skip(count).ToList();
        }

        if (Parse(query("rows")) is { } rows)
            OmitKnownItems(transcript, rows);
    }

    public static void OmitKnownItems(RemoteTranscript transcript, IReadOnlySet<string> known)
    {
        if (transcript.Turns.Sum(turn => turn.Items.Count) > MaxKeys)
            return;

        foreach (var turn in transcript.Turns)
        {
            var keys = new List<string>(turn.Items.Count);
            var changes = new List<RemoteTranscriptItem>(turn.Items.Count);
            var omittedBytes = 0;
            foreach (var item in turn.Items)
            {
                var json = JsonSerializer.SerializeToUtf8Bytes(item, RemoteJsonContext.Default.RemoteTranscriptItem);
                var key = Key(json);
                keys.Add(key);
                if (known.Contains(key))
                    omittedBytes += json.Length;
                else
                    changes.Add(item);
            }

            if (omittedBytes <= 16 + keys.Count * (KeyLength + 3))
                continue;

            turn.ItemOrder = keys;
            turn.Items = changes;
        }
    }

    /// <summary>
    /// Puts known rows back between the ones an answer brought. Those are taken in the order it names them: a newer PC may
    /// say more in a row than is known here, so its name for one can't be worked out from it.
    /// </summary>
    /// <param name="named">Told what the PC calls each row the answer brought, which it is known by from then on.</param>
    public static bool TryRestore(
        RemoteTranscript transcript,
        IReadOnlyDictionary<string, RemoteTranscriptItem> known,
        Action<RemoteTranscriptItem, string>? named = null)
    {
        foreach (var turn in transcript.Turns)
        {
            if (turn.ItemOrder is not { } order)
                continue;
            if (order.Count > MaxKeys)
                return false;

            var restored = new List<RemoteTranscriptItem>(order.Count);
            var next = 0;
            foreach (var key in order)
            {
                if (!known.TryGetValue(key, out var item))
                {
                    if (next == turn.Items.Count)
                        return false;
                    item = turn.Items[next++];
                    named?.Invoke(item, key);
                }
                restored.Add(item);
            }

            if (next != turn.Items.Count)
                return false;

            turn.Items = restored;
            turn.ItemOrder = null;
        }

        return true;
    }
}
