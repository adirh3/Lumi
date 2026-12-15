#if DEBUG
using Lumi.MemoryDiagnostics;
using Lumi.Models;
using Lumi.UiPerf;
using Lumi.ViewModels;
using Xunit;

namespace Lumi.Tests;

public sealed class TranscriptBenchmarkTests
{
    [Fact]
    public void MissingContainersAndAnUnmeasurableViewportNeverCountAsShown()
    {
        var coverage = new TranscriptCoverage(50, 450, 8);
        Assert.Equal(1, coverage.BlankFraction);
        Assert.Equal(1, new TranscriptCoverage(50, 50, 8).BlankFraction);
        coverage.Include(-200, 150);
        coverage.Include(350, 500);
        Assert.Equal(0.5, coverage.BlankFraction);
    }

    [Fact]
    public void ClippedOverlappingTurnsAndNormalSpacingDoNotDoubleCountOrProduceFalseHoles()
    {
        var coverage = new TranscriptCoverage(50, 450, 8);
        coverage.Include(-10, 100);
        coverage.Include(80, 190);
        coverage.Include(198, 350);
        Assert.Equal(0.25, coverage.BlankFraction);
        coverage.Include(358, 900);
        Assert.Equal(0, coverage.BlankFraction);
    }

    [Fact]
    public void ContinuousModeUsesWheelInputAndNeverFallsBackToUnrequestedChats()
    {
        var id = Guid.NewGuid();
        var options = HistoryHarnessOptions.Parse(["--history-harness", "--history-continuous", "--history-chats", id.ToString()]);
        Assert.True(options.Touchpad && options.Continuous);
        Assert.Equal(id, Assert.Single(options.ChatIds));
        Assert.Throws<ArgumentException>(() => HistoryHarnessOptions.Parse(["--history-harness", "--history-chats", $"{id},typo"]));
    }

    [Fact]
    public void DrawProbe_CountsOnlyPresentedTargetsAndWaitsForTheLastCoveredDraw()
    {
        var run = TranscriptFrameProbe.Analyze([0, 10, 20], [1, 4, 2],
            [new(2, 16, 0, false), new(3, 76, 0.5, true), new(3, 96, 0, true)]);
        Assert.Equal(1, run.DrawnTargets);
        Assert.Equal(1, run.CoveredTargets);
        Assert.Equal(1, run.CoveredDraws);
        Assert.Equal(60, run.DrawGaps.MaxMs);
        Assert.Equal(96, run.CoveredGaps.MaxMs);
        Assert.Equal(56, run.FirstDraw.MaxMs);
        Assert.Equal(76, run.FirstCovered.MaxMs);
        Assert.Equal(10, run.MissingContentMs);
        Assert.Equal(60, run.OffTargetMs);
        Assert.Equal(76, run.FinalFillMs);
        Assert.Throws<InvalidOperationException>(() => TranscriptFrameProbe.Analyze([0, 10], [1, 2],
            [new(1, 20, 0, true)]));
        Assert.Throws<InvalidOperationException>(() => TranscriptFrameProbe.Analyze([0], [10],
            [new(1, 20, 0, false)]));
        Assert.Throws<InvalidOperationException>(() => TranscriptFrameProbe.Analyze([0, 10], [2],
            [new(2, 30, 0, true)]));
    }

    [Fact]
    public void DrawProbe_CreditsTheFirstCompleteDrawDespiteAnotherLayoutOrSupersededRequests()
    {
        var run = TranscriptFrameProbe.Analyze([0, 10, 20, 30], [0, 1, 1, 0],
            [new(1, 6, 0, true), new(3, 25, 0.3, false), new(4, 46, 0, true), new(4, 60, 0, true)]);
        Assert.Equal(2, run.DrawnTargets);
        Assert.Equal(2, run.CoveredTargets);
        Assert.Equal(3, run.CoveredDraws);
        Assert.Equal(1, run.OffTargetDraws);
        Assert.Equal(6.3, run.MissingContentMs, 5);
        Assert.Equal(40, run.CoveredGaps.MaxMs);
        Assert.Equal(16, run.FinalFillMs);
    }

    [Fact]
    public void RepeatedTraversalRequiresRealPagePasses()
    {
        Assert.Equal(3, HistoryHarnessOptions.Parse(["--history-harness", "--history-passes", "3"]).Passes);
        Assert.Throws<ArgumentException>(() => HistoryHarnessOptions.Parse(["--history-harness", "--history-passes", "0"]));
        Assert.Throws<ArgumentException>(() => HistoryHarnessOptions.Parse(
            ["--history-harness", "--history-continuous", "--history-passes", "2"]));
    }

    [Fact]
    public void AStallCrossingTheLastWheelCountsAndWeightsTheBlankFrameThatStayedOnScreen()
    {
        var result = TouchpadScroll.Analyze([new(0, 0), new(10, 0), new(20, 1), new(120, 0)],
            [new(0, 5, 12, 10, 10), new(1, 26, 30, 10, 10)], 0, true, 0, false);
        Assert.Equal(100, result.FrameMaxMs);
        Assert.Equal(1, result.Frames50Ms);
        Assert.Equal(90, result.FillMaxMs);
        Assert.Equal(100d * 100 / 115, result.BlankPct, 6);
        Assert.Equal(7, result.InputMaxMs);
    }

    [Fact]
    public void AnOldCoveredPageIsNotBlankButDoesNotFinishTheGesture()
    {
        var result = TouchpadScroll.Analyze([new(0, 0), new(10, 0), new(20, 0), new(40, 0, PendingOffset: true), new(120, 0)],
            [new(0, 5, 12, 10, 10), new(0, 25, 30, 10, 10)], 0, true, 0, false);
        Assert.Equal(0, result.BlankPct);
        Assert.Equal(90, result.FillMaxMs);
    }

    [Fact]
    public void CallbackGaps_DistinguishInputThatKeptMovingFromAStalledDispatcher()
    {
        var result = TouchpadScroll.Analyze(
            [new(0, 0), new(10, 0), new(20, 0), new(81, 0), new(91, 0), new(160, 0), new(177, 0)],
            [new(0, 5, 6, 10, 10), new(0, 25, 27, 10, 10), new(0, 70, 71, 10, 10), new(0, 95, 165, 10, 10)],
            0, true, 0, false);
        Assert.Equal(2, result.Frames50Ms);
        Assert.Equal(new TouchpadHitch(20, 61, 2, 2, 2), result.LongFrames[0]);
        Assert.Equal(new TouchpadHitch(91, 69, 1, 0, 70), result.LongFrames[1]);
        var gaps = Assert.IsType<Dictionary<string, object?>[]>(result.ToDictionary()["longFrames"]);
        Assert.Equal(70d, gaps[1]["maxInputDelayMs"]);
    }

    [Fact]
    public void KnownRefreshRate_CannotBeRedefinedBySlowCallbacksOrHideAThrottledDisplay()
    {
        var options = HistoryHarnessOptions.Parse(["--history-harness", "--history-continuous", "--history-refresh-hz", "120"]);
        var result = TouchpadScroll.Analyze([new(0, 0), new(17, 0), new(34, 0), new(51, 0)],
            [new(0, 1, 1, 10, 10), new(0, 40, 41, 10, 10)], 0, true, 0, false, options.RefreshHz);
        Assert.Equal(17, result.ObservedFrameMs);
        Assert.Equal(3, result.DroppedFrames);
        Assert.Equal(50, result.MotionMs);
        Assert.Throws<ArgumentException>(() => HistoryHarnessOptions.Parse(
            ["--history-harness", "--history-touchpad", "--history-refresh-hz", "NaN"]));
        Assert.Throws<ArgumentException>(() => HistoryHarnessOptions.Parse(["--history-harness", "--history-refresh-hz", "60"]));
        var throttled = TouchpadScroll.Analyze([new(0, 0), new(250, 0), new(500, 0), new(750, 0)],
            [new(0, 5, 6, 10, 10), new(0, 550, 551, 10, 10)], 0, true, 0, false, 60);
        Assert.True(throttled.Throttled);
        Assert.Null(throttled.ToDictionary()["droppedFrames"]);
    }

    [Fact]
    public void IdleBurstsCannotCertifyCadenceOnADisconnectedDisplay()
    {
        var result = TouchpadScroll.Analyze([new(0, 0), new(10, 0), new(20, 0), new(30, 0), new(40, 0),
                new(50, 0), new(60, 0), new(310, 1), new(560, 1), new(810, 0)],
            [new(0, 55, 55, 10, 10), new(0, 605, 605, 10, 10)], 52, false, 0, false);
        Assert.True(result.Throttled);
        Assert.Null(result.ToDictionary()["smoothPct"]);
        Assert.Null(result.ToDictionary()["droppedFrames"]);
        Assert.True(result.BlankPct > 0);
    }

    [Fact]
    public void NoMovementOrMissingFrameEvidenceCannotLookPerfect()
    {
        TouchpadScroll.WheelRecord[] input = [new(0, 5, 6, 12, 0), new(0, 20, 25, 12, 0)];
        Assert.Throws<InvalidOperationException>(() => TouchpadScroll.Analyze(
            [new(0, 0), new(10, 0), new(20, 0), new(30, 0)], input, 0, false, 0, false));
        input[1] = input[1] with { Moved = 12 };
        Assert.Throws<InvalidOperationException>(() => TouchpadScroll.Analyze([], input, 0, false, 0, false));
        Assert.Throws<InvalidOperationException>(() => TouchpadScroll.Analyze(
            [new(0, 0), new(10, 0), new(20, 0)], input, 0, false, 0, false));
    }

    [Fact]
    public void FidelitySeesAnAnswerChangingWithTheSameIdentityWithoutLoggingItsText()
    {
        var message = new ChatMessage { Role = "assistant", Content = "Confidential example" };
        var answer = new AssistantMessageItem(new ChatMessageViewModel(message), showTimestamps: true);
        var before = new List<string>();
        HistoryScaleHarness.DescribeItem(answer, "", before);
        Assert.DoesNotContain(message.Content, Assert.Single(before));
        answer.Content += " edited";
        var after = new List<string>();
        HistoryScaleHarness.DescribeItem(answer, "", after);
        Assert.NotEqual(Assert.Single(before), Assert.Single(after));
    }
}
#endif
