using System.Runtime.CompilerServices;
using Lumi.Models;
using Lumi.Services.Storage;
using Lumi.ViewModels;
using Xunit;
using Xunit.Abstractions;
using Row = Lumi.ViewModels.TranscriptDocument.Row;
using Slot = Lumi.ViewModels.TranscriptDocument.Slot;

namespace Lumi.Tests;

public sealed class TranscriptDocumentTests(ITestOutputHelper output)
{
    private const double Gap = TranscriptLayoutMetrics.TurnSpacing;
    private static TranscriptTurnEstimate Turn(string id, double height, double wrapping = 0) => new(id, new(height, wrapping));
    private static TranscriptSummary Summary(long first, long end, double height) => new(new(first, end), new(height));

    [Fact]
    public void DenseRail_CoalescesOnlyDrawingAndFindsExactNeighborsThroughSparseWork()
    {
        var doc = new TranscriptDocument();
        var bands = Enumerable.Range(0, 50_000).Select(i => Summary(i + 1, i + 2, 72) with
        {
            Marks = i switch
            {
                12345 => TranscriptLandmark.Card | TranscriptLandmark.User,
                12346 => TranscriptLandmark.Receipt,
                >= 20000 and < 40000 => TranscriptLandmark.None,
                _ => TranscriptLandmark.User,
            }
        }).ToArray();
        doc.ReplaceHistory(1, 50_001, bands);
        var rows = new List<Row>();
        var start = doc.IndexVisits;
        doc.GetLandmarks(doc.Extent / 300, 0, doc.Extent, rows);
        var sampled = doc.IndexVisits - start;
        Assert.InRange(rows.Count, 2, 605);
        Assert.Contains(rows, row => row.Index == 12345);
        Assert.Contains(rows, row => row.Index == 12346);
        Assert.DoesNotContain(rows, row => row.Index == 12348);
        start = doc.IndexVisits;
        Assert.Equal(12348, doc.FindLandmark(12348, 1)!.Value.Index);
        Assert.Equal(19999, doc.FindLandmark(39999, -1)!.Value.Index);
        Assert.Equal(40000, doc.FindLandmark(20000, 1)!.Value.Index);
        Assert.Equal(12345, doc.FindLandmark(49999, -1, TranscriptLandmark.Card)!.Value.Index);
        output.WriteLine($"50K rows: {rows.Count} drawn, {sampled} visits to project, {doc.IndexVisits - start} for four exact lookups.");
#if DEBUG
        Assert.InRange(sampled, 1, 8500);
        Assert.InRange(doc.IndexVisits - start, 1, 128);
#endif
        var band = bands[12345];
        doc.Hydrate(band.Range, [Turn("user", 72) with { Marks = TranscriptLandmark.User },
            Turn("work", 400) with { Marks = TranscriptLandmark.Card }]);
        var card = doc.FindLandmark(0, 1, TranscriptLandmark.Card)!.Value;
        Assert.Equal("work", card.Slot!.StableId);
        doc.SetLandmarks(card.Slot, TranscriptLandmark.None);
        Assert.Null(doc.FindLandmark(0, 1, TranscriptLandmark.Card));
        doc.Evict(band.Range, band.Marks);
        Assert.Equal(12345, doc.FindLandmark(0, 1, TranscriptLandmark.Card)!.Value.Index);
    }

    [Fact]
    public void SplicesAndHeightChangesMatchAFlatListIncludingLargeJumpsAndRepeatedIds()
    {
        var random = new Random(43289);
        var doc = new TranscriptDocument();
        var model = new List<(Slot Slot, double Height, bool Measured)>();
        var visible = new List<Row>();
        var expected = new List<Slot>();
        double Height() => random.Next(10) switch
        {
            0 => 0,
            1 => random.Next(10_000, 150_000) + 0.125,
            _ => random.Next(1, 1500) / 4d,
        };

        for (var step = 0; step < 2500; step++)
        {
            if (model.Count == 0 || random.Next(2) == 0)
            {
                var at = random.Next(model.Count + 1);
                var remove = random.Next(Math.Min(10, model.Count - at) + 1);
                var add = Enumerable.Range(0, random.Next(12)).Select(i => Turn($"turn:{i % 3}", Height())).ToArray();
                doc.SpliceTail(at, remove, add);
                for (var i = 0; i < remove; i++) Assert.Null(doc.Locate(model[at + i].Slot));
                model.RemoveRange(at, remove);
                for (var i = 0; i < add.Length; i++)
                {
                    var slot = doc.At(at + i).Slot!;
                    Assert.Equal(add[i].StableId, slot.StableId);
                    model.Insert(at + i, (slot, add[i].Height.Fixed, false));
                }
            }
            else
            {
                var at = random.Next(model.Count);
                var slot = model[at].Slot;
                var height = Height();
                var measure = random.Next(3) != 0;
                if (measure) Assert.True(doc.Measure(slot, doc.WidthVersion, height));
                else doc.Reestimate(slot, new(height));
                model[at] = (slot, height, measure);
            }

            Assert.Equal(model.Count, doc.Count);
            Assert.Equal(model.Count, doc.DetailedCount);
            var prefix = 0d;
            var offset = random.NextDouble() * doc.Extent;
            var viewport = random.Next(1, 2048);
            expected.Clear();
            Slot? hit = null;
            for (var i = 0; i < model.Count; i++)
            {
                var (slot, height, measured) = model[i];
                if (step % 50 == 0 || i == step % model.Count)
                {
                    var row = new Row(i, default, slot, prefix, height, measured);
                    Assert.Equal(row, doc.At(i));
                    Assert.Equal(row, doc.Locate(slot));
                }
                if (height == 0) continue;
                if (prefix + height > offset)
                {
                    hit ??= slot;
                    if (prefix < offset + viewport) expected.Add(slot);
                }
                prefix += height + Gap;
            }
            Assert.Equal(Math.Max(0, prefix - Gap), doc.Extent);
            Assert.Same(hit, doc.AtOffset(offset)?.Slot);
            doc.GetVisible(offset, viewport, visible);
            Assert.Equal(expected, visible.Select(row => row.Slot));
        }
    }

    [Fact]
    public void RandomHistoryReplacementsAndResizesKeepTheMeasuredLiveSuffixInPlace()
    {
        var random = new Random(7514);
        var doc = new TranscriptDocument();
        doc.SpliceTail(0, 0, [Turn("read", 600), Turn("next", 650)]);
        var read = doc.At(0).Slot!;
        var visible = new List<Row>();
        var summaries = new SortedDictionary<int, TranscriptHeight>();
        var width = 900d;
        var offset = 17.875;
        for (var step = 0; step < 800; step++)
        {
            doc.Measure(read, doc.WidthVersion, 600);
            doc.GetVisible(offset, 500, visible);
            var anchor = doc.Capture(offset, visible, _ => true);
            var first = random.Next(1000);
            var end = first + random.Next(1, 30);
            var replacement = new List<TranscriptSummary>();
            for (var i = first; i < end; i++)
            {
                if (random.Next(3) == 0)
                    summaries.Remove(i);
                else
                {
                    var height = new TranscriptHeight(random.Next(30, 250) + 0.25, random.Next(0, 520));
                    summaries[i] = height;
                    replacement.Add(new(new(i, i + 1), height));
                }
            }
            doc.ReplaceHistory(first, end, replacement);
            width = random.Next(320, 901);
            doc.SetColumnWidth(width);
            var prefix = summaries.Values.Sum(h => h.Fixed + h.Wrapping * 900 / width + Gap);
            Assert.Equal(summaries.Count + 2, doc.Count);
            Assert.Equal(prefix + 600 + Gap + 650, doc.Extent, 6);
            offset = doc.Restore(anchor, 500);
            Assert.Equal(prefix + 17.875, offset, 6);
            Assert.Same(read, doc.AtOffset(offset)?.Slot);
            var probe = random.Next(1000);
            Assert.Equal(summaries.ContainsKey(probe), doc.FindExchange(probe).HasValue);
        }
        output.WriteLine($"800 mutations and resizes; final stored ranges: {summaries.Count}, offset: {offset:F3} DIP.");
    }

    [Fact]
    public void EmptyHiddenAndGapOnlyViewportsNeverReportContentOrInventSpacing()
    {
        var doc = new TranscriptDocument();
        var rows = new List<Row>();
        doc.SpliceTail(0, 0, [Turn("a", 0), Turn("b", 32.25), Turn("c", 0), Turn("d", 18.5), Turn("e", 0)]);
        Assert.Equal(32.25 + Gap + 18.5, doc.Extent);
        Assert.Equal(3, doc.AtOffset(32.25)?.Index);
        Assert.Null(doc.AtOffset(doc.Extent));
        doc.GetVisible(0, 32.25, rows);
        Assert.Equal(1, Assert.Single(rows).Index);
        doc.GetVisible(32.25, Gap, rows);
        Assert.Empty(rows);
        doc.GetVisible(32.25, Gap + 0.01, rows);
        Assert.Equal(3, Assert.Single(rows).Index);
        doc.GetVisible(10, 0, rows);
        Assert.Empty(rows);
        var anchor = doc.Capture(10, rows, _ => true);
        Assert.Equal(10, doc.Restore(anchor, 0));
        doc.SpliceTail(1, 3, []);
        Assert.Equal(0, doc.Extent);
        Assert.Null(doc.AtOffset(0));
        Assert.Equal(0, doc.Restore(anchor, 40));
        doc.SpliceTail(0, 2, []);
        Assert.Equal(0, doc.Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => doc.At(0));
    }

    [Fact]
    public void ReadingLocksToShownContentThroughHydrationReflowAndGrowthInsideTheLeadingTurn()
    {
        var doc = new TranscriptDocument();
        doc.ReplaceHistory(1, 20, [Summary(1, 20, 90)]);
        doc.SpliceTail(0, 0, [Turn("cached", 40), Turn("estimated", 50), Turn("reading", 210, 90), Turn("last", 800)]);
        var cached = doc.At(1).Slot!;
        var reading = doc.At(3).Slot!;
        doc.Measure(cached, doc.WidthVersion, 35);
        doc.Measure(reading, doc.WidthVersion, 350);
        var visible = new List<Row>();
        doc.GetVisible(69.25, 450, visible);
        var anchor = doc.Capture(69.25, visible, slot => slot != cached);
        Assert.Same(reading, anchor.Target?.Slot);
        var before = doc.Locate(reading)!.Value.Top - 69.25;
        doc.Hydrate(new(1, 20), [Turn("user", 92, 30), Turn("markdown", 3210.25, 140)]);
        doc.Measure(doc.At(3).Slot!, doc.WidthVersion, 89);
        doc.SetColumnWidth(510);
        var restored = doc.Restore(anchor, 450);
        Assert.Equal(before, doc.Locate(reading)!.Value.Top - restored, 8);

        doc.Measure(reading, doc.WidthVersion, 340);
        var offset = doc.Locate(reading)!.Value.Top + 37.75;
        doc.GetVisible(offset, 450, visible);
        anchor = doc.Capture(offset, visible, _ => true);
        doc.Measure(reading, doc.WidthVersion, 7500);
        Assert.Equal(offset, doc.Restore(anchor, 450), 8);
        doc.Evict(new(1, 20));
        Assert.Equal(offset, doc.Restore(anchor, 450), 8);
        doc.ReplaceHistory(1, 20, []);
        Assert.Equal(doc.Locate(reading)!.Value.Top + 37.75, doc.Restore(anchor, 450), 8);
        Assert.Equal(0, doc.Restore(anchor, 20_000));
    }

    [Fact]
    public void PromotionAndSimultaneousTrimKeepSurvivingSlotsAndChooseAShownNeighborOnRemoval()
    {
        var doc = new TranscriptDocument();
        doc.SpliceTail(0, 0, [Turn("a", 420), Turn("same", 150), Turn("same", 150), Turn("d", 1300)]);
        var reading = doc.At(1).Slot!;
        var next = doc.At(2).Slot!;
        doc.Measure(reading, doc.WidthVersion, 128.25);
        doc.Measure(next, doc.WidthVersion, 151.5);
        var visible = new List<Row>();
        doc.GetVisible(453.75, 400, visible);
        var anchor = doc.Capture(453.75, visible, _ => true);
        var nextY = doc.Locate(next)!.Value.Top - 453.75;
        doc.Roll(new(5, 10), 1);
        doc.Roll(new(10, 19), 1);
        doc.SpliceTail(1, 1, [Turn("new", 2000), Turn("typing", 35)]);
        doc.ReplaceHistory(5, 10, [Summary(5, 10, 730)]);
        Assert.Equal(3, doc.LiveCount);
        Assert.Same(reading, doc.FindExchange(18)?.Slot);
        Assert.True(doc.Locate(reading)?.IsMeasured);
        Assert.Equal(453.75 + 310, doc.Restore(anchor, 400));
        Assert.Null(doc.FindExchange(19));
        doc.ReplaceHistory(10, 19, []);
        Assert.False(doc.Measure(reading, doc.WidthVersion, 900));
        Assert.Equal(nextY, doc.Locate(next)!.Value.Top - doc.Restore(anchor, 400));
    }

    [Fact]
    public void ColdRangesKeepLearnedExtentButNotDetailedStateAndRehydrateByExchangeAndOrdinal()
    {
        var doc = new TranscriptDocument();
        var range = new TranscriptRange(12, 25);
        doc.ReplaceHistory(0, 30, [Summary(1, 10, 100), Summary(12, 25, 102), Summary(25, 30, 900)]);
        Assert.Null(doc.FindExchange(11));
        doc.Hydrate(new(1, 10), []);
        Assert.Equal(0, doc.At(1).Top);
        doc.Hydrate(range, [Turn("repeated", 50), Turn("repeated", 50), Turn("end", 30)]);
        doc.Measure(doc.At(1).Slot!, doc.WidthVersion, 70);
        doc.Measure(doc.At(2).Slot!, doc.WidthVersion, 270.5);
        var rows = new List<Row>();
        doc.GetVisible(90, 350, rows);
        var anchor = doc.Capture(90, rows, _ => true);
        var extent = doc.Extent;
        doc.Evict(range);
        Assert.Equal(0, doc.DetailedCount);
        Assert.Equal(extent, doc.Extent);
        Assert.Equal(90, doc.Restore(anchor, 350));
        doc.Hydrate(range, [Turn("repeated", 50), Turn("repeated", 50), Turn("end", 30)]);
        Assert.Equal(extent, doc.Extent, 8);
        Assert.False(doc.At(2).IsMeasured);
        Assert.NotSame(anchor.Target?.Slot, doc.At(2).Slot);
        Assert.Equal(12, doc.Restore(anchor, 350) - doc.At(2).Top, 8);
        Assert.Throws<ArgumentException>(() => doc.ReplaceHistory(15, 30, []));
        Assert.Equal(extent, doc.Extent, 8);
    }

    [Fact]
    public void RollingAContinuouslyGrowingTailReleasesEachExchangeAndKeepsTheIndexBalanced()
    {
        const int count = 4096;
        var doc = new TranscriptDocument();
        var expected = 0d;
        for (var i = 0; i < count; i++)
        {
            var range = new TranscriptRange(i * 3, i * 3 + 3);
            if (i % 10 == 0)
                doc.Roll(range, 0);
            else
            {
                doc.SpliceTail(0, 0, [Turn("user", 42), Turn("answer", 70)]);
                var answer = doc.At(doc.Count - 1).Slot!;
                doc.Measure(answer, doc.WidthVersion, 21.5 + i);
                doc.Roll(range, 2);
                doc.Evict(range);
                expected += 42 + 21.5 + i + 2 * Gap;
            }
            Assert.Equal(Math.Max(0, expected - Gap), doc.Extent);
            Assert.Equal(0, doc.DetailedCount);
        }
        Assert.Equal(count, doc.Count);
        var before = doc.IndexVisits;
        Assert.Equal(count - 1, doc.AtOffset(doc.Extent - 0.5)?.Index);
#if DEBUG
        Assert.InRange(doc.IndexVisits - before, 1, 18);
#endif
        Assert.Equal(new TranscriptRange(0, 3), doc.FindExchange(2)?.Range);
    }

    [Fact]
    public void SurfaceMeasurementsNeverCrossWindowsOrSurviveAWidthChangeAsExact()
    {
        var first = new TranscriptDocument();
        var second = new TranscriptDocument();
        var turns = new[] { Turn("fixed", 42), Turn("text", 60, 90) };
        first.SpliceTail(0, 0, turns);
        second.SpliceTail(0, 0, turns);
        var slot = first.At(1).Slot!;
        var width = first.WidthVersion;
        Assert.True(first.Measure(slot, width, 210));
        first.SetColumnWidth(0);
        Assert.True(first.At(1).IsMeasured);
        first.SetColumnWidth(450);
        Assert.False(first.At(1).IsMeasured);
        Assert.False(first.Measure(slot, width, 400));
        Assert.False(first.Measure(slot, first.WidthVersion, double.NaN));
        Assert.Equal(42, first.At(0).Height);
        Assert.True(first.At(1).Height > 210);
        first.SetColumnWidth(900);
        Assert.Equal(210, first.At(1).Height, 8);
        Assert.False(first.At(1).IsMeasured);
        Assert.Null(second.Locate(slot));
        Assert.False(second.Measure(slot, second.WidthVersion, 88));
        Assert.Equal(150, second.At(1).Height);
    }

    [Fact]
    public void EstimatesUseVisibleBuilderContentNotHiddenWork()
    {
        static AssistantMessageItem Answer(string text) => new(new ChatMessageViewModel(new ChatMessage { Role = "assistant", Content = text }), false);
        var summary = new TurnSummaryItem("Worked") { InnerItems = { Answer(new string('w', 5000)) } };
        var code = Answer("```csharp\n" + string.Join('\n', Enumerable.Repeat(new string('x', 500), 1000)) + "\n```");
        var turn = new TranscriptTurn("answer") { Items = { summary, code } };
        var folded = TranscriptEstimates.Turn(turn).Height;
        Assert.True(folded.Fixed > 20_000);
        Assert.Equal(0, folded.Wrapping);
        summary.IsExpanded = true;
        Assert.True(TranscriptEstimates.Turn(turn).Height.Wrapping > 1000);
        summary.IsItemVisible = false;
        Assert.True(TranscriptEstimates.Turn(turn).Height.Fixed < folded.Fixed);
        code.IsItemVisible = false;
        Assert.Equal(default, TranscriptEstimates.Turn(turn).Height);
    }

    [Fact]
    public void OutlineIncludesAPreambleAndPreservesCompanionDensityAndSilentCues()
    {
        var time = DateTimeOffset.UtcNow;
        ChatOutlineEntry[] entries =
        [
            new(4, Guid.NewGuid(), "assistant", time, 10),
            new(5, Guid.NewGuid(), "user", time, 6, TextStart: "Hello!"),
            new(9, Guid.NewGuid(), "assistant", time, 8),
            new(10, Guid.NewGuid(), "user", time, 2000, JobRun: new JobRunRecord { Outcome = JobRunOutcomes.Quiet }),
            new(11, Guid.NewGuid(), "assistant", time, 4000),
            new(12, Guid.NewGuid(), "user", time, 900, TextStart: "Hi"),
        ];
        var normal = TranscriptEstimates.History(entries, 13, false, new HashSet<Guid>()).ToList();
        var companion = TranscriptEstimates.History(entries, 13, true, new HashSet<Guid>()).ToList();
        Assert.Equal(new[] { TranscriptHistory.ChatStartSeq, 5L, 12L }, normal.Select(row => row.Summary.Range.StartSeq));
        Assert.Equal(new TranscriptRange(5, 12), companion[1].Summary.Range);
        Assert.InRange(companion[1].Summary.Height.AtReferenceWidth, 80, 100);
        Assert.True(normal[1].Summary.Height.Fixed > companion[1].Summary.Height.Fixed);
        Assert.True(companion[2].Summary.Height.Wrapping > 0 && normal[2].Summary.Height.Wrapping > 0);
    }

    [Fact]
    public void RetainingTheDocumentAndAnAnchorDoesNotKeepOtherEvictedSlotsOrTurnModelsAlive()
    {
        var doc = new TranscriptDocument();
        var (anchor, model, slot) = VisitAndLeave(doc);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(model.IsAlive);
        Assert.False(slot.IsAlive);
        Assert.Equal(1, doc.Count);
        Assert.Equal(0, doc.DetailedCount);
        Assert.NotNull(anchor.Target?.Slot);
        GC.KeepAlive(doc);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (TranscriptDocument.Anchor Anchor, WeakReference Model, WeakReference Slot) VisitAndLeave(TranscriptDocument doc)
    {
        var turn = new TranscriptTurn("model") { Items = { new TurnSummaryItem("summary") } };
        doc.SpliceTail(0, 0, [TranscriptEstimates.Turn(turn), Turn("another", 61)]);
        var slot = new WeakReference(doc.At(1).Slot);
        var anchor = doc.Capture(0, [doc.At(0)], _ => true);
        doc.Roll(new(1, 5), 2);
        doc.Evict(new(1, 5));
        return (anchor, new WeakReference(turn), slot);
    }

#if DEBUG
    [Theory]
    [InlineData(1000)]
    [InlineData(50000)]
    public void FarJumpsUpdatesAndVisibleTraversalUseOnlyIndexPathsAndVisibleRows(int count)
    {
        var doc = new TranscriptDocument();
        doc.ReplaceHistory(0, count, Enumerable.Range(0, count).Select(i => Summary(i, i + 1, 42)).ToArray());
        var middle = count / 2;
        var before = doc.IndexVisits;
        doc.Hydrate(new(middle, middle + 1), [Turn("a", 14), Turn("b", 20)]);
        var splice = doc.IndexVisits - before;
        var slot = doc.At(middle + 1).Slot!;
        before = doc.IndexVisits;
        doc.Measure(slot, doc.WidthVersion, 28.25);
        var update = doc.IndexVisits - before;
        doc.SetColumnWidth(700);
        Assert.Equal(before + update, doc.IndexVisits);
        var visible = new List<Row>(20);
        long jump = 0, traversal = 0;
        for (var step = 0; step < 256; step++)
        {
            var y = (step * 7919L % count) * 50 + 5;
            before = doc.IndexVisits;
            var row = doc.AtOffset(y);
            jump = Math.Max(jump, doc.IndexVisits - before);
            before = doc.IndexVisits;
            doc.GetVisible(y, 650, visible);
            traversal = Math.Max(traversal, doc.IndexVisits - before);
            Assert.Equal(row, visible[0]);
            Assert.InRange(visible.Count, 1, 15);
        }
        output.WriteLine($"{count} exchanges: jump max {jump}, 650-DIP traversal max {traversal}, update {update}, splice {splice} visits.");
        var path = (int)Math.Ceiling(1.5 * Math.Log2(count + 2));
        Assert.InRange(jump, 1, path);
        Assert.InRange(update, 1, path);
        Assert.InRange(traversal, 1, 4 * path + 15);
        Assert.InRange(splice, 1, 16 * path);
    }
#endif
}
