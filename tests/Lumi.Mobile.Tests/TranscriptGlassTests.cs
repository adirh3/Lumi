using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Lumi.Mobile.Layout;
using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Views;
using Lumi.Remote.Protocol;
using Xunit;

namespace Lumi.Mobile.Tests;

/// <summary>What the phone's transcript chips say, and the pieces that draw them as the desktop does.</summary>
public sealed class TranscriptGlassTests
{
    [Fact]
    public void FinishedWorkFoldsBehindItsDurationStepsAndFailures()
    {
        using var turn = new TranscriptTurnViewModel("t");
        turn.Apply(new RemoteTranscriptTurn
        {
            Id = "t", FinalAnswerId = "a", WorkDurationMs = 3_200,
            Items =
            [
                new RemoteTranscriptItem { Id = "u", Kind = RemoteProtocol.ItemKinds.User, Text = "Go" },
                new RemoteTranscriptItem { Id = "w1", Kind = RemoteProtocol.ItemKinds.Activity, Status = "Completed", ActionCount = 2 },
                new RemoteTranscriptItem { Id = "w2", Kind = RemoteProtocol.ItemKinds.Activity, Status = "Failed", ActionCount = 1 },
                new RemoteTranscriptItem { Id = "a", Kind = RemoteProtocol.ItemKinds.Assistant, Text = "Done" }
            ]
        });

        var work = Assert.IsType<WorkSummaryItemViewModel>(turn.DisplayItems[1]);
        Assert.Equal("Worked for 3s · 3 actions", work.Label);
        Assert.True(work.HasFailures);
        Assert.Empty(work.InnerItems);

        // The summary opens and closes through its own control: a two-way IsExpanded.
        work.IsExpanded = true;
        Assert.Equal(new[] { "w1", "w2" }, work.InnerItems.Select(item => item.Id));
        work.IsExpanded = false;
        Assert.Equal(new[] { "w1", "w2" }, work.InnerItems.Select(item => item.Id));
        Assert.Equal(new[] { "u", "work-w1", "a" }, turn.DisplayItems.Select(item => item.Id));
    }

    [Fact]
    public void AnswersNameTheirModelAndTimeAsTheDesktopDoes()
    {
        var time = new DateTimeOffset(2026, 10, 18, 7, 5, 0, TimeSpan.Zero);
        var answer = new AssistantItemViewModel(
            new RemoteTranscriptItem
            {
                Id = "a", Kind = RemoteProtocol.ItemKinds.Assistant, Text = "Done", Model = "claude-opus-5.5", Timestamp = time
            },
            displayModel: model => model == "claude-opus-5.5" ? "Claude Opus 5.5" : null);
        Assert.Equal($"Claude Opus 5.5 · {time.ToLocalTime():HH:mm}", answer.FooterText);

        var unknown = new AssistantItemViewModel(
            new RemoteTranscriptItem { Id = "b", Kind = RemoteProtocol.ItemKinds.Assistant, Text = "Done", Model = "new-model" },
            displayModel: _ => null);
        Assert.Equal("new-model", unknown.FooterText);
        Assert.Equal("", new AssistantItemViewModel(
            new RemoteTranscriptItem { Id = "c", Kind = RemoteProtocol.ItemKinds.Assistant, Text = "Done" }).FooterText);
    }

    [Fact]
    public void TheAnswerThatClosesATurnCarriesTheFilesItMadeWithoutRebuildingThem()
    {
        var fileId = Guid.NewGuid();
        RemoteTranscriptTurn Turn(string? finalAnswerId) => new()
        {
            Id = "t", FinalAnswerId = finalAnswerId,
            Items =
            [
                new RemoteTranscriptItem { Id = "u", Kind = RemoteProtocol.ItemKinds.User, Text = "Make a report" },
                new RemoteTranscriptItem
                {
                    Id = "file", Kind = RemoteProtocol.ItemKinds.File,
                    Attachments = [new RemoteAttachment { MessageId = fileId, FileName = "report.pdf", Extension = ".pdf" }]
                },
                new RemoteTranscriptItem { Id = "a", Kind = RemoteProtocol.ItemKinds.Assistant, Text = "Your report is ready." }
            ]
        };
        using var turn = new TranscriptTurnViewModel("t");

        // While the turn is under way its files follow the work.
        turn.Apply(Turn(null));
        Assert.Equal(new[] { "u", "a", "file" }, turn.DisplayItems.Select(item => item.Id));
        Assert.Empty(Assert.IsType<AssistantItemViewModel>(turn.DisplayItems[1]).Files);

        // Once an answer closes it, they go with that answer, as on the desktop.
        turn.Apply(Turn("a"));
        Assert.Equal(new[] { "u", "a" }, turn.DisplayItems.Select(item => item.Id));
        var answer = Assert.IsType<AssistantItemViewModel>(turn.DisplayItems[^1]);
        var shown = Assert.Single(answer.Files);
        Assert.Equal(fileId, shown.MessageId);
        Assert.True(answer.HasFiles);

        // A refresh carrying the same files leaves the chips alone.
        turn.Apply(Turn("a"));
        Assert.Same(shown, Assert.Single(answer.Files));
    }

    /// <summary>
    /// The cards of Lumi's work are the desktop's; only their sizes are the phone's own. A size it doesn't
    /// restate, or restates under a name the cards no longer read, would quietly be a mouse's.
    /// </summary>
    [Fact]
    public async Task EverySizeOfLumisWorkHasATouchValueThatFollowsThePhonesFontSize()
    {
        using var session = HeadlessMobileSession.Start();
        List<string> cards = [], touch = [];
        await session.Dispatch(() =>
        {
            cards = [.. Sizes("StrataTheme/Tokens/Geometry.axaml").Concat(Sizes("StrataTheme/Tokens/Typography.axaml")).Order()];
            touch = [.. Sizes("Lumi.Mobile/Styles/Density.Touch.axaml").Order()];
        }, CancellationToken.None);
        Assert.NotEmpty(cards);
        Assert.Equal(cards, touch);
        Assert.Equal(
            touch.Where(key => key.StartsWith("Font.", StringComparison.Ordinal)),
            MobileTypeScale.Keys.Concat(MobileTypeScale.LineHeightKeys.Select(pair => pair.LineHeight)).Where(IsOfWork).Order());

        static IEnumerable<string> Sizes(string file) =>
            ((ResourceDictionary)AvaloniaXamlLoader.Load(new Uri($"avares://{file}"))).Keys.OfType<string>().Where(IsOfWork);

        static bool IsOfWork(string key) => key.Contains("Work", StringComparison.Ordinal);
    }

    [Fact]
    public async Task FilesAreDrawnAsLineIconsNamedByTheirType()
    {
        Assert.Equal("PNG", FileTypeLabelConverter.Instance.Convert(".png", typeof(string), null, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("MD", FileTypeLabelConverter.Instance.Convert("md", typeof(string), null, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Null(FileTypeLabelConverter.Instance.Convert("", typeof(string), null, System.Globalization.CultureInfo.InvariantCulture));

        // A drawing needs the render platform, so the icons are checked inside a headless app.
        using var session = HeadlessMobileSession.Start();
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
        await session.Dispatch(() =>
        {
            try
            {
                Assert.IsType<DrawingImage>(FileTypeIconConverter.Create("chart.png"));
                Assert.IsType<DrawingImage>(FileTypeIconConverter.Create("notes"));
            }
            catch (Exception ex)
            {
                failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
            }
            return Task.CompletedTask;
        }, CancellationToken.None);
        failure?.Throw();
    }

    private sealed class NullSink : IRemoteCommandSink
    {
        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command) =>
            Task.FromResult(new RemoteCommandResult { Ok = true });

        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) =>
            Task.FromResult(new RemoteUploadResponse { Ok = true });
    }
}
