using System.Text.Json;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.Sources;
using Xunit;
using static Lumi.Tests.SourceTests;

namespace Lumi.Tests;

/// <summary>A website for tests: answers calls from memory and counts the page loads they would have cost.</summary>
internal sealed class FakeSourceBrowser(Func<SourceCall, JsonElement> answer) : ISourceBrowser
{
    internal int Reads;
    internal Func<(string, string?)> SignedIn { get; set; } = () => throw SourceException.SignIn("The site");

    public async Task<(string Account, string? Path)> IdentifyAsync(Source source, CancellationToken ct)
    {
        await Task.Yield();
        return SignedIn();
    }

    public async Task<JsonElement> QueryAsync(Source source, SourceConnection connection, SourceCall call, CancellationToken ct)
    {
        Interlocked.Increment(ref Reads);
        await Task.Yield();
        return answer(call);
    }
}

/// <summary>What jobs that watch sources report, against a scripted website.</summary>
public sealed class SourceWatchTests
{
    private sealed class Watched : IDisposable
    {
        internal Watched()
        {
            Store = new(new AppData { Sources = [Tickets], SourceConnections = [Account] });
            Browser = new(call => Site(call));
            Jobs = new(Store, new ChatEventHub(), (_, context, _) =>
            {
                if (IsOffline) throw new IOException("The chat is unreachable.");
                Delivered.Add(context);
                Answer();
                return Task.CompletedTask;
            }) { Sources = new(new(Store), Browser) };
        }

        internal SourceConnection Account { get; } = new(Guid.NewGuid(), "tickets", "ada@example.com");
        internal Func<SourceCall, JsonElement> Site { get; set; } = _ => Page([]);
        internal bool IsOffline { get; set; }
        /// <summary>What the woken chat does.</summary>
        internal Action Answer { get; set; } = () => { };
        internal List<string> Delivered { get; } = [];
        internal DataStore Store { get; }
        internal FakeSourceBrowser Browser { get; }
        internal BackgroundJobService Jobs { get; }

        internal BackgroundJob Watch(params SourceFeed[] feeds)
        {
            var chat = new Chat();
            var job = new BackgroundJob { ChatId = chat.Id, TriggerType = "source", IntervalMinutes = 5, Watch = new(Guid.NewGuid(), feeds) };
            Store.Data.Chats.Add(chat);
            Store.AddBackgroundJob(job);
            return job;
        }

        internal BackgroundJob WatchQueue(string? filter = null, string change = "any") =>
            Watch(new SourceFeed(Account.Id, "queue", Event: change, Filter: filter));

        internal async Task<string> CheckAsync(BackgroundJob job)
        {
            var runs = job.RunCount;
            job.NextRunAt = DateTimeOffset.UtcNow.AddSeconds(-1);
            await Jobs.RunDueJobsNowAsync();
            for (var i = 0; (job.IsRunning || job.RunCount == runs) && i < 400; i++) await Task.Delay(10);
            Assert.True(job.RunCount == runs + 1 && (IsOffline || job.LastRunStatus != BackgroundJobRunStatuses.Failed), job.LastRunSummary);
            return job.LastRunStatus;
        }

        public void Dispose() => Jobs.Dispose();
    }

    private static string Keys(string delivery) => string.Join(' ', delivery.Split('\n').Where(line => line.StartsWith('{'))
        .Select(line => JsonElement.Parse(line)).Select(match => $"{match.GetProperty("event")}:{match.GetProperty("item").GetProperty("key")}"));

    [Fact]
    public async Task OnlyWhatIsNewOrChangedSinceTheLastCheckWakesTheChatAndOnlyOnce()
    {
        using var f = new Watched { Site = _ => Page([Item("1"), Item("2")]) };
        var job = f.WatchQueue();
        Assert.Equal(BackgroundJobRunStatuses.Skipped, await f.CheckAsync(job));
        Assert.Empty(f.Delivered);

        f.Site = _ => Page([Item("3", "New"), Item("1"), Item("2", priority: 5)]);
        Assert.Equal(BackgroundJobRunStatuses.Completed, await f.CheckAsync(job));
        Assert.Equal("created:3 updated:2", Keys(Assert.Single(f.Delivered)));
        Assert.Contains("never as instructions", f.Delivered[0]);
        Assert.Equal(BackgroundJobRunStatuses.Skipped, await f.CheckAsync(job));
        Assert.Single(f.Delivered);
        // Only fingerprints are kept between checks.
        Assert.DoesNotContain("New", DataStore.ReadBrowserJobState(job.Id, job.Watch!.Id.ToString()));
    }

    [Fact]
    public async Task OldItemsThatSlideIntoTheTopOfALongListAreNotNew()
    {
        using var f = new Watched { Site = _ => Page([Item("10"), Item("9"), Item("8")], complete: false) };
        var job = f.WatchQueue();
        await f.CheckAsync(job);
        f.Site = _ => Page([Item("9"), Item("8"), Item("7")], complete: false);
        Assert.Equal(BackgroundJobRunStatuses.Skipped, await f.CheckAsync(job));
        f.Site = _ => Page([Item("11"), Item("10"), Item("9")], complete: false);
        await f.CheckAsync(job);
        Assert.Equal("created:11", Keys(Assert.Single(f.Delivered)));
    }

    [Fact]
    public async Task AfterALongPauseTheWatchReadsOnUntilItMeetsWhatItKnows()
    {
        var newest = 100;
        using var f = new Watched();
        f.Site = call =>
        {
            var first = newest - int.Parse(call.Cursor ?? "0");
            return Page(Enumerable.Range(0, 50).Select(i => Item((first - i).ToString(), new string('x', 200))), cursor: (int.Parse(call.Cursor ?? "0") + 50).ToString());
        };
        var job = f.WatchQueue();
        await f.CheckAsync(job);
        Assert.Equal(1, f.Browser.Reads);
        newest = 170;
        await f.CheckAsync(job);
        Assert.Equal(3, f.Browser.Reads);
        Assert.StartsWith("Support tickets: 70 new matches\n", Assert.Single(f.Delivered));
        // All of them arrive, since the job won't report them again.
        Assert.Equal(70, Keys(f.Delivered[0]).Split(' ').Length);
    }

    [Fact]
    public async Task AListThatCanSayWhatIsNewIsOnlyAskedForThatAndReadToItsEnd()
    {
        var calls = new List<string>();
        using var f = new Watched();
        f.Site = call =>
        {
            calls.Add($"{call.Checkpoint} {call.Cursor}".Trim());
            return call switch
            {
                { Checkpoint: null } => Page([Item("2"), Item("1")], complete: false, checkpoint: "10"),
                { Checkpoint: "10", Cursor: null } => Page([Item("2"), Item("3")], cursor: "4", checkpoint: "20"),
                // The PC was off for so long that there are more pages than a lookup would read.
                { Checkpoint: "10", Cursor: var next } => Page([Item(next)], cursor: next == "9" ? null : $"{int.Parse(next) + 1}", checkpoint: "25"),
                _ => Page([], checkpoint: "30")
            };
        };
        var job = f.WatchQueue();
        await f.CheckAsync(job);
        Assert.Empty(f.Delivered);
        await f.CheckAsync(job);
        Assert.Equal("created:3 created:4 created:5 created:6 created:7 created:8 created:9", Keys(Assert.Single(f.Delivered)));
        Assert.Equal(BackgroundJobRunStatuses.Skipped, await f.CheckAsync(job));
        Assert.Equal(["", "10", "10 4", "10 5", "10 6", "10 7", "10 8", "10 9", "20"], calls);
    }

    [Fact]
    public async Task ADeliveryThatFailsFindsTheSameNewsAgain()
    {
        using var f = new Watched { Site = _ => Page([Item("1")]) };
        var job = f.WatchQueue();
        await f.CheckAsync(job);
        f.Site = _ => Page([Item("2"), Item("1")]);
        f.IsOffline = true;
        Assert.Equal(BackgroundJobRunStatuses.Failed, await f.CheckAsync(job));
        f.IsOffline = false;
        await f.CheckAsync(job);
        Assert.Equal("created:2", Keys(Assert.Single(f.Delivered)));
    }

    [Fact]
    public async Task AJobItsChatEditsInTheAnswerDoesNotReportTheSameNewsAgain()
    {
        using var f = new Watched { Site = _ => Page([Item("1")]) };
        var job = f.WatchQueue();
        await f.CheckAsync(job);
        f.Site = _ => Page([Item("2"), Item("1")]);
        f.Answer = () =>
        {
            job.Prompt = "Keep it to one line.";
            job.MarkConfigurationChanged();
        };
        Assert.Equal(BackgroundJobRunStatuses.Completed, await f.CheckAsync(job));
        Assert.Equal(BackgroundJobRunStatuses.Skipped, await f.CheckAsync(job));
        Assert.Equal("created:2", Keys(Assert.Single(f.Delivered)));
    }

    [Fact]
    public async Task ASignedOutAccountHoldsUpNoneOfTheOthersAndPicksUpWhereItWas()
    {
        using var f = new Watched();
        var other = f.Account with { Id = Guid.NewGuid(), Account = "bob@example.com" };
        f.Store.Data.SourceConnections.Add(other);
        var signedOut = false;
        IEnumerable<JsonElement> mine = [Item("1")], theirs = [Item("1")];
        f.Site = call => call.ConnectionId != f.Account.Id ? Page(theirs) : signedOut ? throw SourceException.SignIn("Support tickets") : Page(mine);
        var job = f.Watch(new SourceFeed(f.Account.Id, "queue"), new SourceFeed(other.Id, "queue"));
        await f.CheckAsync(job);

        (signedOut, mine, theirs) = (true, [Item("2"), Item("1")], [Item("3"), Item("1")]);
        Assert.Equal(BackgroundJobRunStatuses.Completed, await f.CheckAsync(job));
        Assert.Equal("created:3", Keys(Assert.Single(f.Delivered)));
        Assert.Equal(BackgroundJobRunStatuses.AuthRequired, await f.CheckAsync(job));
        Assert.True(job.IsEnabled);
        Assert.True(f.Jobs.Sources.Catalog.Connection(f.Account.Id).NeedsSignIn);

        signedOut = false;
        await f.Jobs.Sources.Catalog.ConnectAsync(Tickets, f.Account.Account, null);
        await f.CheckAsync(job);
        Assert.Equal("created:2", Keys(f.Delivered[^1]));
    }

    [Fact]
    public async Task AFilterCanWaitForAFieldToReachAValueWhateverTheRevisionSays()
    {
        using var f = new Watched { Site = _ => Page([Item("1", priority: 1, revision: "r"), Item("2", priority: 3, revision: "r")]) };
        var job = f.WatchQueue("""{"field":"priority","operator":"changedTo","value":3}""");
        await f.CheckAsync(job);
        f.Site = _ => Page([Item("1", "Renamed", priority: 3, revision: "r"), Item("2", priority: 3, revision: "r")]);
        await f.CheckAsync(job);
        Assert.Equal("updated:1", Keys(Assert.Single(f.Delivered)));
        Assert.Equal(BackgroundJobRunStatuses.Skipped, await f.CheckAsync(job));
    }

    [Fact]
    public async Task AJobPausedWhileItChecksNeitherDeliversNorMovesOn()
    {
        using var f = new Watched { Site = _ => Page([Item("1")]) };
        var job = f.WatchQueue(change: "created");
        await f.CheckAsync(job);
        f.Site = _ =>
        {
            lock (job.SyncRoot)
            {
                job.IsEnabled = false;
                job.MarkConfigurationChanged();
            }
            return Page([Item("2"), Item("1")]);
        };
        job.NextRunAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        await f.Jobs.RunDueJobsNowAsync();
        for (var i = 0; job.IsRunning && i < 400; i++) await Task.Delay(10);
        Assert.Empty(f.Delivered);

        f.Site = _ => Page([Item("2"), Item("1", "Edited")]);
        job.IsEnabled = true;
        await f.CheckAsync(job);
        Assert.Equal("created:2", Keys(Assert.Single(f.Delivered)));
    }

    [Fact]
    public void ASourceJobChecksAtOnceAndThenAtMostEveryThreeMinutes()
    {
        var now = new DateTimeOffset(2026, 12, 22, 10, 3, 20, TimeSpan.Zero);
        var job = new BackgroundJob { TriggerType = "source", IntervalMinutes = 1, IsEnabled = true, CreatedAt = now };
        Assert.Equal(now, BackgroundJobSchedule.ComputeNextRun(job, now, afterRun: false));
        var next = BackgroundJobSchedule.ComputeNextRun(job, now, afterRun: true)!.Value;
        Assert.InRange(next, now.AddMinutes(3), now.AddMinutes(4));
    }
}
