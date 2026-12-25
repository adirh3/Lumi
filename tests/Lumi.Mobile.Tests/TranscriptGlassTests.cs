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
            new MessageSource { DisplayModel = model => model == "claude-opus-5.5" ? "Claude Opus 5.5" : null });
        Assert.Equal(("Claude Opus 5.5", $"{time.ToLocalTime():HH:mm}"), (answer.HeaderLabel, answer.TimestampText));

        var unknown = new AssistantItemViewModel(
            new RemoteTranscriptItem { Id = "b", Kind = RemoteProtocol.ItemKinds.Assistant, Text = "Done", Model = "new-model" },
            new MessageSource { DisplayModel = _ => null });
        Assert.Equal(("new-model", ""), (unknown.HeaderLabel, unknown.TimestampText));
        Assert.Equal("", new AssistantItemViewModel(
            new RemoteTranscriptItem { Id = "c", Kind = RemoteProtocol.ItemKinds.Assistant, Text = "Done" }).HeaderLabel);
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
        Assert.Equal(fileId, shown.File.MessageId);
        Assert.True(answer.HasFiles);

        // A refresh carrying the same files leaves the chips alone.
        turn.Apply(Turn("a"));
        Assert.Same(shown, Assert.Single(answer.Files));
    }

    /// <summary>
    /// The cards of Lumi's work, what surrounds a message and the list of chats are the desktop's; only their sizes
    /// are the phone's own. A size it doesn't restate, or restates under a name they no longer read, would quietly be
    /// a mouse's.
    /// </summary>
    [Fact]
    public async Task EverySharedSizeHasATouchValueThatFollowsThePhonesFontSize()
    {
        using var session = HeadlessMobileSession.Start();
        List<string> own = [], shared = [], touch = [];
        await session.Dispatch(() =>
        {
            own = [.. Keys("Lumi.UI/Styles/Sizes.axaml")];
            shared = [.. Keys("StrataTheme/Tokens/Geometry.axaml").Concat(Keys("StrataTheme/Tokens/Typography.axaml"))
                .Where(IsStratas).Concat(own).Order()];
            touch = [.. Keys("Lumi.Mobile/Styles/Density.Touch.axaml").Where(IsShared).Order()];
        }, CancellationToken.None);
        Assert.NotEmpty(own);
        Assert.Equal(shared, touch);
        // The letter in a mark keeps the size its tile has.
        Assert.Equal(
            touch.Where(key => key.StartsWith("Font.", StringComparison.Ordinal)
                               && key is not ("Font.SizeWorkAgent" or "Font.SizeWorkAgentMark" or "Font.SizeMessageMark")),
            MobileTypeScale.Keys.Concat(MobileTypeScale.LineHeightKeys.Select(pair => pair.LineHeight)).Where(IsShared).Order());

        static IEnumerable<string> Keys(string file) =>
            ((ResourceDictionary)AvaloniaXamlLoader.Load(new Uri($"avares://{file}"))).Keys.OfType<string>();

        static bool IsStratas(string key) => key.Contains("Work", StringComparison.Ordinal) || key.Contains("Message", StringComparison.Ordinal);

        bool IsShared(string key) => IsStratas(key) || own.Contains(key);
    }

    /// <summary>
    /// Another computer's chats show in a desktop's window with that window's own colors. So the phone's values for the
    /// theme's colors are apart from what its shell draws itself, which is all a window takes over.
    /// </summary>
    [Theory]
    [InlineData("Dark")]
    [InlineData("Light")]
    public async Task ThePhonesOwnColorsStayApartFromTheThemesThatItRestates(string theme)
    {
        using var session = HeadlessMobileSession.Start();
        HashSet<object> themes = [], restated = [], own = [];
        await session.Dispatch(() =>
        {
            themes = Keys($"StrataTheme/Tokens/Colors.{theme}.axaml");
            restated = Keys($"Lumi.Mobile/Styles/Palette.Phone.{theme}.axaml");
            own = Keys($"Lumi.Mobile/Styles/Colors.Mobile.{theme}.axaml");
        }, CancellationToken.None);
        // The canvas is the phone's: a window leaves it clear, so its own material shows. So is the darker orb a finger
        // finds while Lumi works and, on light's white cards, the shade of a quiet tile.
        string[] phones = ["Brush.Canvas", "Brush.ComposerOrbWorking", "Brush.ComposerOrbWorkingForeground", "Brush.ComposerOrbWorkingHover"];
        Assert.Equal(theme == "Light" ? [.. phones, "Brush.GitTile"] : phones, restated.Except(themes).Cast<string>().Order());
        Assert.NotEmpty(own);
        Assert.Empty(own.Intersect(themes));

        static HashSet<object> Keys(string file) => [.. ((ResourceDictionary)AvaloniaXamlLoader.Load(new Uri($"avares://{file}"))).Keys];
    }

    [Fact]
    public async Task FilesSayTheirSizeOrTheirTypeAndAreDrawnAsLineIcons()
    {
        static string? Caption(string extension, string? size = null) =>
            new FileChipViewModel(new RemoteAttachment { FileName = "file", Extension = extension, SizeText = size }).FileSize;
        Assert.Equal("12.3 KB", Caption(".png", "12.3 KB"));
        // Until the PC says how big it is.
        Assert.Equal(("PNG", "MD", null), (Caption(".png"), Caption("md"), Caption("")));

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
