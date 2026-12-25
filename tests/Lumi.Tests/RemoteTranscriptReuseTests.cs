using System.Text.Json;
using Lumi.Remote.Protocol;
using Xunit;

namespace Lumi.Tests;

public sealed class RemoteTranscriptReuseTests
{
    [Fact]
    public void ReconstructsLatestWindowWhenHistoryFallsOutAndAnExistingRowChanges()
    {
        var old = Row("older", new string('a', 8192));
        var user = Row("user", new string('b', 8192));
        var step = Row("step", "Running");
        var finished = Row("step", "Done");
        var reply = Row("answer", "Here are the results.");
        var baseline = new[] { old, user, step }.ToDictionary(RemoteTranscriptReuse.Key);
        var transcript = new RemoteTranscript
        {
            WindowStartMessageIndex = 12,
            Turns = [new RemoteTranscriptTurn { Id = "turn-0", Items = [user, finished, reply], FinalAnswerId = reply.Id }]
        };
        var expected = Serialize(transcript);

        RemoteTranscriptReuse.OmitKnownItems(transcript, baseline.Keys.ToHashSet());
        Assert.Equal(["step", "answer"], Assert.Single(transcript.Turns).Items.Select(item => item.Id));
        var wire = Serialize(transcript);
        Assert.True(wire.Length < expected.Length / 4);

        var received = JsonSerializer.Deserialize(wire, RemoteJsonContext.Default.RemoteTranscript)!;
        Assert.False(RemoteTranscriptReuse.TryRestore(received, new Dictionary<string, RemoteTranscriptItem>()));
        received = JsonSerializer.Deserialize(wire, RemoteJsonContext.Default.RemoteTranscript)!;
        Assert.True(RemoteTranscriptReuse.TryRestore(received, baseline));
        Assert.Equal(expected, Serialize(received));
    }

    /// <summary>
    /// A chat pages on while Lumi works through a turn of hundreds of rows: the oldest exchange leaves, every turn
    /// is numbered anew and one step moves on. Only that step travels.
    /// </summary>
    [Fact]
    public void ARefreshSendsWhatChangedHoweverLongTheChatOrItsNewestTurnIs()
    {
        var finished = Enumerable.Range(0, 13).Select(index => Turn(index, Row($"user-{index}", "Go on"), Row($"answer-{index}", new string('x', 2048)))).ToList();
        var work = Enumerable.Range(0, 300).Select(index => Row($"step-{index}", $"Step {index} {new string('y', 256)}")).ToList();
        var held = Working([.. finished.SkipLast(1), Turn(12, [.. work, Row("live", "Running")])]);
        RemoteTranscript Next() => Working([.. finished.Skip(1).SkipLast(1).Select((turn, index) => Turn(index, [.. turn.Items])), Turn(11, [.. work, Row("live", "Done"), Row("next", "Running")])]);
        var expected = Serialize(Next());

        var baseline = new RemoteTranscriptBaseline(held, wholeTurns: true);
        var (wire, restored, isWhole) = Travel(Next(), baseline);
        Assert.True(isWhole);
        Assert.Equal(expected, Serialize(restored));
        Assert.True(wire.Length < 8 * 1024, $"{wire.Length} of {expected.Length} bytes traveled.");
        Assert.True(baseline.Query.Length < 2048, $"Asking took {baseline.Query.Length} characters.");
        // What the phone keeps stays the same row, so it is named and compared once.
        Assert.Same(held.Turns[^1].Items[0], restored.Turns[^1].Items[0]);

        // Another window can't put it back, so the phone asks again for all of it.
        Assert.False(Travel(Next(), baseline, new RemoteTranscriptBaseline(Working([.. finished]), wholeTurns: true)).IsWhole);
        // A PC without cards compares rows only.
        Assert.DoesNotContain("turns=", new RemoteTranscriptBaseline(held, wholeTurns: false).Query, StringComparison.Ordinal);
    }

    /// <summary>
    /// A newer PC may say more in a row than this phone knows, and then names it otherwise than the phone would. The phone
    /// takes the row in the order given, and calls it what the PC does from then on, so it isn't sent again and again.
    /// </summary>
    [Fact]
    public void ARowFromANewerPcKeepsTheNameThatPcGaveIt()
    {
        const string name = "a-newer-pcs-name";
        var user = Row("user", new string('b', 8192));
        var baseline = new RemoteTranscriptBaseline(new() { Turns = [Turn(0, user, Row("step", "Running"))] }, wholeTurns: true);
        var received = new RemoteTranscript
        {
            Turns = [new RemoteTranscriptTurn { Id = "turn-0", Items = [Row("step", "Done")], ItemOrder = [RemoteTranscriptReuse.Key(user), name] }]
        };

        Assert.True(baseline.TryRestore(received));
        Assert.Equal(["user", "step"], Assert.Single(received.Turns).Items.Select(static item => item.Id));
        Assert.Contains(name, new RemoteTranscriptBaseline(received, wholeTurns: true).Query, StringComparison.Ordinal);
    }

    [Fact]
    public void ARefreshOfAnIdleChatNamesEveryTurnWhole()
    {
        List<RemoteTranscriptTurn> turns = [Turn(0, Row("a", "Go"), Row("b", new string('x', 4096))), Turn(1, Row("c", "Thanks"), Row("d", "Any time"))];
        var (wire, restored, isWhole) = Travel(new() { Turns = [.. turns] }, new RemoteTranscriptBaseline(new() { Turns = [.. turns] }, wholeTurns: true));
        Assert.True(isWhole);
        Assert.True(wire.Length < 1024);
        Assert.Equal(turns, restored.Turns);
    }

    private static (string Wire, RemoteTranscript Restored, bool IsWhole) Travel(
        RemoteTranscript transcript, RemoteTranscriptBaseline baseline, RemoteTranscriptBaseline? putBackBy = null)
    {
        var query = baseline.Query.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2)).ToDictionary(part => part[0], part => part[1]);
        RemoteTranscriptReuse.OmitKnown(transcript, name => query.GetValueOrDefault(name));
        Assert.True(RemoteTranscriptBaseline.IsNeededFor(transcript));
        var wire = Serialize(transcript);
        var received = JsonSerializer.Deserialize(wire, RemoteJsonContext.Default.RemoteTranscript)!;
        return (wire, received, (putBackBy ?? baseline).TryRestore(received));
    }

    private static RemoteTranscript Working(List<RemoteTranscriptTurn> turns) =>
        new() { Turns = turns, Status = new RemoteChatStatus { IsBusy = true } };

    private static RemoteTranscriptTurn Turn(int number, params List<RemoteTranscriptItem> rows) => new() { Id = $"turn-{number}", Items = rows };

    private static string Serialize(RemoteTranscript transcript) =>
        JsonSerializer.Serialize(transcript, RemoteJsonContext.Default.RemoteTranscript);

    private static RemoteTranscriptItem Row(string id, string text) => new() { Id = id, Text = text };
}
