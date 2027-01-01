using System.Diagnostics;
using System.IO.Compression;
using System.Net.WebSockets;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Logging;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Mobile.Behaviors;
using Lumi.Mobile.Layout;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Views;
using Lumi.Remote.Protocol;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Mobile.Tests;

/// <summary>
/// A file Lumi made opens in a preview pane of its own, as in the desktop's Workspace: over the chat on
/// a phone, and beside it where two panes fit, taking the chat list's place.
/// </summary>
[Collection("Headless mobile UI")]
public sealed class MobileFilePreviewTests
{
    // ── What a file is ──────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("chart.PNG", FilePreviewKind.Image)]
    [InlineData("photo.jpeg", FilePreviewKind.Image)]
    [InlineData("report.md", FilePreviewKind.Markdown)]
    [InlineData("Program.cs", FilePreviewKind.Code)]
    [InlineData("settings.json", FilePreviewKind.Code)]
    [InlineData("Dockerfile", FilePreviewKind.Code)]
    [InlineData("CMakeLists.txt", FilePreviewKind.Code)]
    [InlineData("build.log", FilePreviewKind.Text)]
    [InlineData("metrics.csv", FilePreviewKind.Csv)]
    [InlineData("metrics.tsv", FilePreviewKind.Csv)]
    [InlineData("report.pdf", FilePreviewKind.Pdf)]
    [InlineData("dashboard.HTML", FilePreviewKind.Html)]
    [InlineData("report.htm", FilePreviewKind.Html)]
    [InlineData("demo.MP4", FilePreviewKind.Media)]
    [InlineData("standup.m4a", FilePreviewKind.Media)]
    [InlineData("release-notes.docx", FilePreviewKind.Document)]
    [InlineData("Budget.XLSX", FilePreviewKind.Document)]
    [InlineData("talk.pptx", FilePreviewKind.Document)]
    [InlineData("sketch.svg", FilePreviewKind.Document)]
    [InlineData("bundle.zip", FilePreviewKind.Archive)]
    [InlineData("LICENSE", FilePreviewKind.Unknown)]
    public void FilesAreRecognisedAsTheDesktopPreviewsThem(string fileName, FilePreviewKind kind) =>
        Assert.Equal(kind, FilePreviewContent.Classify(fileName));

    [Fact]
    public void SourceFilesNameTheirHighlightingGrammar()
    {
        Assert.Equal("cs", FilePreviewContent.CodeLanguage("Program.cs"));
        Assert.Equal("tsx", FilePreviewContent.CodeLanguage("App.TSX"));
        Assert.Equal("dockerfile", FilePreviewContent.CodeLanguage("Dockerfile"));
        Assert.Null(FilePreviewContent.CodeLanguage("notes.txt"));
    }

    [Fact]
    public async Task TextIsReadWithinItsBoundAndBinaryFilesAreRefused()
    {
        using var files = new TempFiles();

        var longText = await FilePreviewText.ReadAsync(
            files.Write("long.txt", Encoding.UTF8.GetBytes(new string('a', FilePreviewContent.MaxCharacters + 10))),
            CancellationToken.None);
        Assert.NotNull(longText);
        Assert.True(longText.IsTruncated);
        Assert.Equal(FilePreviewContent.MaxCharacters, longText.Text.Length);

        var withBom = await FilePreviewText.ReadAsync(
            files.Write("bom.txt", [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("héllo\r\n\tworld")]),
            CancellationToken.None);
        Assert.Equal("héllo\r\n\tworld", withBom!.Text);
        Assert.False(withBom.IsTruncated);

        Assert.Null(await FilePreviewText.ReadAsync(files.Write("nul.txt", [0x48, 0x00, 0x49]), CancellationToken.None));
        Assert.Null(await FilePreviewText.ReadAsync(files.Write("bad.txt", [0x48, 0xC3, 0x28]), CancellationToken.None));
        Assert.Equal("", (await FilePreviewText.ReadAsync(files.Write("empty.txt", []), CancellationToken.None))!.Text);
    }

    [Fact]
    public void SizesReadAsThePhoneShowsThem()
    {
        Assert.Equal("940 B", FilePreviewContent.FormatSize(940));
        Assert.Equal("12 KB", FilePreviewContent.FormatSize(12 * 1024));
        Assert.Equal("1.4 MB", FilePreviewContent.FormatSize(1_468_006));
        Assert.Equal("25 MB", FilePreviewContent.FormatSize(25L * 1024 * 1024));
    }

    // ── Tables ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void CsvTablesReadQuotedFieldsAndLineUpNumbers()
    {
        var table = CsvPreviewTable.Parse(
            "Name,Notes,Score\nAda,\"Likes \"\"tea\"\", and cake\",98.5\n\"Grace\nHopper\",Admiral,100\nLinus,,7",
            isTruncated: false);

        Assert.Equal(new[] { "Name", "Notes", "Score" }, table.Columns.Select(column => column.Header));
        Assert.Equal(new[] { false, false, true }, table.Columns.Select(column => column.IsNumeric));
        Assert.Equal(3, table.Rows.Count);
        Assert.Equal("Likes \"tea\", and cake", table.Rows[0].Cells[1].Text);
        Assert.Equal("Grace Hopper", table.Rows[1].Cells[0].Text);
        Assert.Equal("", table.Rows[2].Cells[1].Text);
        Assert.Equal(new[] { false, true, false }, table.Rows.Select(row => row.IsAlternate));
        Assert.Equal(3, table.Rows[2].Number);
        Assert.Equal("3 rows · 3 columns", table.SummaryText);
        Assert.False(table.IsLimited);
        Assert.All(table.Columns, column => Assert.InRange(column.Width, 64, 280));
        Assert.Equal(table.RowNumberWidth + table.Columns.Sum(column => column.Width), table.Width);
    }

    [Fact]
    public void CsvTablesFindTheirSeparatorAndFillRaggedRows()
    {
        var semicolons = CsvPreviewTable.Parse("Land;Wert\nDeutschland;1,5\nÖsterreich;2,25\n", false);
        Assert.Equal(new[] { "Land", "Wert" }, semicolons.Columns.Select(column => column.Header));
        Assert.Equal("1,5", semicolons.Rows[0].Cells[1].Text);

        var excel = CsvPreviewTable.Parse("sep=|\r\nA|B\r\n1|2\r\n", false);
        Assert.Equal(new[] { "A", "B" }, excel.Columns.Select(column => column.Header));
        Assert.Single(excel.Rows);

        var ragged = CsvPreviewTable.Parse("a,b\n1\n2,3,4\n", false);
        Assert.Equal(new[] { "a", "b", "Column 3" }, ragged.Columns.Select(column => column.Header));
        Assert.Equal(new[] { "1", "", "" }, ragged.Rows[0].Cells.Select(cell => cell.Text));

        var tabs = CsvPreviewTable.Parse("a,b\tc\n1,2\t3\n", false, '\t');
        Assert.Equal(new[] { "a,b", "c" }, tabs.Columns.Select(column => column.Header));
    }

    [Fact]
    public void CsvTablesStopAtTheirBoundAndNeverShowAHalfReadRow()
    {
        var rows = new StringBuilder("n,square\n");
        for (var i = 1; i <= CsvPreviewTable.MaxRows + 5; i++)
            rows.Append(i).Append(',').Append(i * i).Append('\n');
        var large = CsvPreviewTable.Parse(rows.ToString(), false);
        Assert.Equal(CsvPreviewTable.MaxRows, large.Rows.Count);
        Assert.True(large.IsLimited);

        var cut = CsvPreviewTable.Parse("a,b\n1,2\n3,4", isTruncated: true);
        Assert.Single(cut.Rows);
        Assert.True(cut.IsLimited);

        var wide = CsvPreviewTable.Parse(
            string.Join(',', Enumerable.Range(1, 65).Select(i => $"c{i}")) + "\n"
            + string.Join(',', Enumerable.Range(1, 65)) + "\n",
            false);
        Assert.Equal(CsvPreviewTable.MaxColumns, wide.Columns.Count);
        Assert.True(wide.IsLimited);

        var empty = CsvPreviewTable.Parse("", false);
        Assert.False(empty.HasRows);
        Assert.Empty(empty.Columns);
        Assert.False(empty.IsLimited);
    }

    [Fact]
    public async Task CsvFilesAreReadByTheDesktopsRulesAndADamagedOneSaysSo()
    {
        // The rules the desktop reads a CSV by: a blank first line, a quoted header holding commas.
        var desktopRules = CsvPreviewRecords.Parse("\r\n\"Name, with commas\";\"Price\"\nA;10", false);
        var table = CsvPreviewTable.Parse("\r\n\"Name, with commas\";\"Price\"\nA;10", false);
        Assert.Equal(';', desktopRules.Delimiter);
        Assert.Equal(new[] { "Name, with commas", "Price" }, table.Columns.Select(column => column.Header));
        Assert.Equal(new[] { "A", "10" }, table.Rows.Single().Cells.Select(cell => cell.Text));
        Assert.True(table.Columns[1].IsNumeric);

        var malformed = Assert.Throws<CsvPreviewFormatException>(() => CsvPreviewTable.Parse("Name,Notes\nA,\"unfinished", false));
        Assert.Equal(2, malformed.LineNumber);

        using var files = new TempFiles();
        var preview = Preview("broken.csv", Serve(files.Write("broken.csv", "sep=,\nName,Notes\nA,\"closed\"unexpected\n"u8.ToArray())));
        await preview.LoadAsync();
        Assert.True(preview.HasError);
        Assert.Equal("This file is damaged, or isn't what its name says.", preview.ErrorText);
        Assert.False(preview.ShowCsv);
    }

    // ── The preview ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task FilesThePhoneCannotDrawAreNeverDownloadedJustToSaySo()
    {
        using var files = new TempFiles();
        var path = files.Write("release-notes.docx", [0x50, 0x4B, 0x03, 0x04]);
        var downloads = 0;
        var preview = Preview("release-notes.docx", _ =>
        {
            downloads++;
            return Task.FromResult(new ProducedFileDownload(path, null));
        });

        await preview.LoadAsync();

        Assert.Equal(FilePreviewKind.Unsupported, preview.Kind);
        Assert.True(preview.ShowUnsupported);
        Assert.False(preview.ShowLoading);
        Assert.False(preview.ShowContentActions);
        Assert.Equal(0, downloads);
        Assert.Equal("DOCX", preview.Subtitle);

        // Open, Share and Save fetch it once and share that copy.
        Assert.Equal(path, (await preview.EnsureDownloadedAsync()).Path);
        Assert.Equal(path, (await preview.EnsureDownloadedAsync()).Path);
        Assert.Equal(1, downloads);
        Assert.Equal("DOCX · 4 B", preview.Subtitle);
    }

    [Fact]
    public async Task MediaIsDownloadedOnlyWhereTheHostCanPlayItAndAFailedPlayerOffersTheSameCopy()
    {
        using var files = new TempFiles();
        var path = files.Write("demo.mp4", [0x00, 0x00, 0x00, 0x18]);
        var downloads = 0;
        Task<ProducedFileDownload> Download(CancellationToken _)
        {
            downloads++;
            return Task.FromResult(new ProducedFileDownload(path, null));
        }

        var previousPlayer = MobilePlatformServices.MediaPreviewPlayer;
        try
        {
            MobilePlatformServices.MediaPreviewPlayer = null;
            var withoutPlayer = Preview("demo.mp4", Download);
            await withoutPlayer.LoadAsync();
            Assert.True(withoutPlayer.ShowUnsupported);

            MobilePlatformServices.MediaPreviewPlayer = new FakeMediaPlayer(canPlay: false);
            var unknownFormat = Preview("demo.mp4", Download);
            await unknownFormat.LoadAsync();
            Assert.True(unknownFormat.ShowUnsupported);
            Assert.Equal(0, downloads);

            MobilePlatformServices.MediaPreviewPlayer = new FakeMediaPlayer(canPlay: true);
            var playable = Preview("demo.mp4", Download);
            await playable.LoadAsync();
            Assert.Equal(FilePreviewKind.Media, playable.Kind);
            Assert.True(playable.ShowMedia);
            Assert.True(playable.ShowContentActions);
            Assert.False(playable.ShowUnsupported);
            Assert.Null(playable.Text);
            Assert.Equal(1, downloads);

            playable.MediaFailed();
            Assert.True(playable.ShowUnsupported);
            Assert.False(playable.ShowMedia);
            Assert.False(playable.ShowContentActions);
            Assert.Equal(path, (await playable.EnsureDownloadedAsync()).Path);
            Assert.Equal(1, downloads);
        }
        finally
        {
            MobilePlatformServices.MediaPreviewPlayer = previousPlayer;
        }
    }

    [Fact]
    public async Task OneDownloadServesThePreviewAndEveryAction()
    {
        using var files = new TempFiles();
        var path = files.Write("report.md", "# Fold report\n\nAll postures pass."u8.ToArray());
        var arrival = new TaskCompletionSource<ProducedFileDownload>(TaskCreationOptions.RunContinuationsAsynchronously);
        var downloads = 0;
        var preview = Preview("report.md", _ =>
        {
            downloads++;
            return arrival.Task;
        });

        var loading = preview.LoadAsync();
        var action = preview.EnsureDownloadedAsync();
        Assert.True(preview.ShowLoading);
        Assert.False(preview.ShowContentActions);

        arrival.SetResult(new ProducedFileDownload(path, null));
        await loading;
        Assert.Equal(path, (await action).Path);
        Assert.Equal(1, downloads);
        Assert.True(preview.ShowMarkdown);
        Assert.True(preview.ShowContentActions);
        Assert.False(preview.ShowLoading);
        Assert.Equal("# Fold report\n\nAll postures pass.", preview.Text);
        Assert.Equal($"MD · {preview.SizeText}", preview.Subtitle);
    }

    [Fact]
    public async Task APreviewKeepsItsCopyUntilTheLastViewLetsGo()
    {
        using var files = new TempFiles();
        var path = files.Write("build.log", "ok"u8.ToArray());
        var preview = Preview("build.log", Serve(path));
        await preview.LoadAsync();
        Assert.True(preview.ShowText);

        preview.Retain();
        preview.Close();
        Assert.True(preview.IsClosed);
        Assert.True(File.Exists(path), "a pane still sliding away keeps showing its file");
        Assert.Equal("ok", preview.Text);

        preview.Release();
        Assert.False(File.Exists(path));
        Assert.Null((await preview.EnsureDownloadedAsync()).Path);
    }

    [Fact]
    public async Task AFileThatArrivesAfterThePreviewClosedIsThrownAway()
    {
        using var files = new TempFiles();
        var path = files.Write("late.md", "late"u8.ToArray());
        var arrival = new TaskCompletionSource<ProducedFileDownload>(TaskCreationOptions.RunContinuationsAsynchronously);
        var token = CancellationToken.None;
        var preview = Preview("late.md", cancellationToken =>
        {
            token = cancellationToken;
            return arrival.Task;
        });

        var loading = preview.LoadAsync();
        preview.Close();
        Assert.True(token.IsCancellationRequested, "closing stops the download");

        arrival.SetResult(new ProducedFileDownload(path, null));
        await loading;
        Assert.False(File.Exists(path));
        Assert.Null(preview.LocalPath);
        Assert.Null(preview.Text);
    }

    [Fact]
    public async Task AFailedDownloadSaysWhyAndRetryTriesAgain()
    {
        using var files = new TempFiles();
        var path = files.Write("notes.txt", "second time lucky"u8.ToArray());
        var attempts = 0;
        var preview = Preview("notes.txt", _ => Task.FromResult(++attempts == 1
            ? new ProducedFileDownload(null, "The computer is asleep.")
            : new ProducedFileDownload(path, null)));

        await preview.LoadAsync();
        Assert.True(preview.HasError);
        Assert.Equal("The computer is asleep.", preview.ErrorText);
        Assert.False(preview.ShowLoading);
        Assert.False(preview.ShowText);
        Assert.False(preview.ShowContentActions);

        await preview.RetryCommand.ExecuteAsync(null);
        Assert.Equal(2, attempts);
        Assert.False(preview.HasError);
        Assert.True(preview.ShowText);
        Assert.Equal("second time lucky", preview.Text);
    }

    [Fact]
    public async Task TextThatIsNotTextOffersAnotherAppAndUnknownNamesReadAsText()
    {
        using var files = new TempFiles();
        var binary = Preview("dump.txt", Serve(files.Write("dump.txt", [0x4C, 0x00, 0x01, 0x02])));
        await binary.LoadAsync();
        Assert.Equal(FilePreviewKind.Unsupported, binary.Kind);
        Assert.True(binary.ShowUnsupported);

        var license = Preview("LICENSE", Serve(files.Write("LICENSE", "MIT License"u8.ToArray())));
        await license.LoadAsync();
        Assert.Equal(FilePreviewKind.Text, license.Kind);
        Assert.True(license.ShowText);

        var empty = Preview("empty.md", Serve(files.Write("empty.md", [])));
        await empty.LoadAsync();
        Assert.True(empty.ShowEmpty);
        Assert.False(empty.ShowMarkdown);
        Assert.True(empty.ShowContentActions, "an empty file can still be opened elsewhere");
    }

    [Fact]
    public async Task AFileWaitsBehindItsLoadingTileUntilItsPaneHasLanded()
    {
        using var files = new TempFiles();
        var preview = Preview("huge.md", Serve(files.Write("huge.md",
            Encoding.UTF8.GetBytes(new string('x', FilePreviewContent.MaxCharacters + 1)))));
        preview.IsSettling = true;
        await preview.LoadAsync();
        Assert.False(preview.IsLoading);
        Assert.True(preview.ShowLoading, "the tile keeps breathing while the pane still moves");
        Assert.False(preview.ShowMarkdown);
        Assert.False(preview.ShowContentActions);
        Assert.False(preview.ShowLimitNotice);
        // Nothing reaches a viewer, so nothing is built while the pane moves.
        Assert.Null(preview.MarkdownSections);

        var changed = new List<string?>();
        preview.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        preview.IsSettling = false;
        Assert.False(preview.ShowLoading);
        Assert.True(preview.ShowMarkdown);
        Assert.True(preview.ShowContentActions);
        Assert.True(preview.ShowLimitNotice);
        Assert.Contains(nameof(FilePreviewViewModel.ShowMarkdown), changed);
        Assert.Contains(nameof(FilePreviewViewModel.ShowLoading), changed);
        Assert.Contains(nameof(FilePreviewViewModel.MarkdownSections), changed);

        // Only the markdown viewer gets the file, in sections.
        Assert.Equal(preview.Text, string.Join("\n", preview.MarkdownSections!.Select(section => section.Text)));
        Assert.Null(preview.CodeSections);
        Assert.Null(preview.TextSections);

        // What has nothing to build says so at once: a failure, or a file the phone cannot draw.
        var failed = Preview("notes.txt", _ => Task.FromResult(new ProducedFileDownload(null, "The computer is asleep.")));
        failed.IsSettling = true;
        await failed.LoadAsync();
        Assert.True(failed.HasError);
        Assert.False(failed.ShowLoading);

        var unsupported = Preview("release-notes.docx", Serve(files.Write("release-notes.docx", [0x50, 0x4B])));
        unsupported.IsSettling = true;
        await unsupported.LoadAsync();
        Assert.True(unsupported.ShowUnsupported);
        Assert.False(unsupported.ShowLoading);
    }

    [Fact]
    public async Task LongCodeIsShownPlainAndLongFilesSayTheyAreCut()
    {
        using var files = new TempFiles();
        var small = Preview("Program.cs", Serve(files.Write("Program.cs", "class A { }"u8.ToArray())));
        await small.LoadAsync();
        Assert.True(small.ShowCode);
        Assert.Equal("cs", small.CodeLanguage);

        const string line = "var value = 42; // a line of generated code\n";
        var generated = string.Concat(Enumerable.Repeat(line, FilePreviewContent.MaxHighlightedCharacters / line.Length + 10));
        var large = Preview("Generated.cs", Serve(files.Write("Generated.cs", Encoding.UTF8.GetBytes(generated))));
        await large.LoadAsync();
        Assert.True(large.ShowCode);
        Assert.Null(large.CodeLanguage);
        Assert.False(large.ShowLimitNotice);

        var huge = Preview("huge.txt", Serve(files.Write("huge.txt",
            Encoding.UTF8.GetBytes(new string('x', FilePreviewContent.MaxCharacters + 1)))));
        await huge.LoadAsync();
        Assert.True(huge.ShowLimitNotice);
        Assert.Equal("Showing the beginning of this file. Open it in another app to see all of it.", huge.LimitNoticeText);
    }

    [Fact]
    public async Task CsvFilesBecomeATableThatSaysHowLongItIs()
    {
        using var files = new TempFiles();
        var preview = Preview("metrics.csv", Serve(files.Write("metrics.csv", "Device,Width\nFold7,984\nPixel,412\n"u8.ToArray())));
        await preview.LoadAsync();

        Assert.True(preview.ShowCsv);
        Assert.Equal(2, preview.Table!.Rows.Count);
        Assert.Equal($"CSV · 2 rows · {preview.SizeText}", preview.Subtitle);
        Assert.False(preview.ShowLimitNotice);
    }

    [Fact]
    public async Task PdfsNeedARendererAndLongOnesSayWhatTheyShow()
    {
        using var files = new TempFiles();
        var path = files.Write("report.pdf", "%PDF-1.4"u8.ToArray());
        var downloads = 0;
        var withoutRenderer = new FilePreviewViewModel(Attachment("report.pdf"), Guid.NewGuid(), _ =>
        {
            downloads++;
            return Task.FromResult(new ProducedFileDownload(path, null));
        }, new FakePdfRenderer(1) { Available = false });
        await withoutRenderer.LoadAsync();
        Assert.True(withoutRenderer.ShowUnsupported);
        Assert.Equal(0, downloads);

        var renderer = new FakePdfRenderer(250);
        var preview = new FilePreviewViewModel(Attachment("report.pdf"), Guid.NewGuid(), Serve(path), renderer);
        await preview.LoadAsync();

        Assert.True(preview.ShowPdf);
        Assert.Equal(PdfPreviewLimits.MaxPages, preview.Pdf!.Pages.Count);
        Assert.True(preview.ShowLimitNotice);
        Assert.Equal("Showing the first 200 pages. Open the file in another app to see the rest.", preview.LimitNoticeText);
        Assert.Equal($"PDF · 250 pages · {preview.SizeText}", preview.Subtitle);
        Assert.Equal("Page 1 of 250", preview.Pdf.Pages[0].AccessibleName);
        Assert.Equal(842d / 595, preview.Pdf.Pages[0].AspectRatio, 3);

        preview.Retain();
        preview.Close();
        Assert.False(renderer.Document!.IsDisposed);
        preview.Release();
        Assert.True(renderer.Document.IsDisposed);
        Assert.False(File.Exists(path));
    }

    // ── The chat's preview ──────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task DocumentSelectionReturnsToTheSameSheetAndUsesTheExistingReplyAndCommentDrafts()
    {
        using var files = new TempFiles();
        var previous = MobilePlatformServices.DocumentPreviewFactory;
        MobilePlatformServices.DocumentPreviewFactory = _ => throw new InvalidOperationException("No UI required");
        try
        {
            var sink = new PreviewSink(files);
            var chat = new MobileChatViewModel(sink);
            chat.Reset(Guid.NewGuid(), "Budget");
            chat.PromptText = "Which trip was this?";
            var file = Attachment("Budget.xlsx");
            chat.OpenFilePreviewCommand.Execute(file);
            var preview = chat.FilePreview!;
            await WaitUntilAsync(() => preview.ShowDocument);
            preview.DocumentEvent("ready", "");
            preview.DocumentEvent("selection", "Expenses!A1\nA1: Travel");
            preview.DocumentEvent("selectionLimit", "");
            Assert.False(preview.HasDocumentSelection);
            Assert.Null(preview.SelectedWords);
            Assert.Contains("Select less", preview.ActionMessage);
            preview.DocumentEvent("position", """{"index":1,"scale":1.5}""");
            preview.DocumentEvent("selection", "Expenses!B2\nB2: 120");
            Assert.True(preview.HasDocumentSelection);
            Assert.Null(preview.ActionMessage);
            chat.QuoteFile(preview, new string('x', 3001), null, comment: false, beside: false);
            Assert.Null(chat.PendingReply);
            Assert.Same(preview, chat.FilePreview);
            Assert.Contains("Select less", preview.ActionMessage);
            chat.QuoteFile(preview, preview.SelectedWords!, preview.SelectionLocation, comment: false, beside: false);
            Assert.Null(chat.FilePreview);
            Assert.Equal("Which trip was this?", chat.PromptText);
            Assert.Equal(file.MessageId, chat.PendingReply!.MessageId);
            Assert.Equal("Budget.xlsx · Expenses!B2\nB2: 120", chat.PendingReply.Quote);
            chat.JumpToPendingReplySourceCommand.Execute(null);
            var reopened = chat.FilePreview!;
            Assert.Equal(preview.DocumentPosition, reopened.DocumentPosition);
            Assert.NotSame(preview, reopened);
            reopened.DocumentEvent("position", """{"index":0,"scale":2}""");
            chat.QuoteFile(reopened, "B3: 220", "Expenses!B3", comment: true, beside: true);
            Assert.True(chat.IsCommentEditorOpen);
            Assert.Same(reopened, chat.FilePreview);
            chat.CommentEditor!.Text = "Check the amount";
            chat.SaveCommentCommand.Execute(null);
            Assert.Equal("Budget.xlsx · Expenses!B3\nB3: 220", Assert.Single(chat.PendingComments).Comment.Quote);
            var budgetId = chat.ChatId;
            chat.Reset(Guid.NewGuid(), "Elsewhere");
            chat.QuoteFile(reopened, "B3: 220", "Expenses!B3", comment: false, beside: false);
            Assert.Null(chat.PendingReply);
            Assert.Null(chat.FilePreview);
            chat.Reset(budgetId, "Budget");
            chat.JumpToPendingReplySourceCommand.Execute(null);
            Assert.Equal(preview.DocumentPosition, chat.FilePreview!.DocumentPosition);
            chat.ShowCommentSource(Assert.Single(chat.PendingComments));
            Assert.Equal(reopened.DocumentPosition, chat.FilePreview!.DocumentPosition);
            chat.CloseFilePreviewCommand.Execute(null);
        }
        finally
        {
            MobilePlatformServices.DocumentPreviewFactory = previous;
        }
    }

    [Fact]
    public async Task ReaderUsesTheDownloadedDocumentAndFailedDocumentsStillOfferTheOriginal()
    {
        using var files = new TempFiles();
        var previous = MobilePlatformServices.DocumentPreviewFactory;
        MobilePlatformServices.DocumentPreviewFactory = _ => throw new InvalidOperationException("No UI required");
        try
        {
            var source = files.Write("report.docx", "original"u8.ToArray());
            var preview = Preview("report.docx", Serve(source));
            await preview.LoadAsync();
            preview.DocumentEvent("ready", "");
            preview.DocumentEvent("reader", "# Hello\n\nשלום");
            await WaitUntilAsync(() => preview.ShowMarkdown);
            Assert.Equal("# Hello\n\nשלום", preview.Text);
            await preview.ToggleAlternateAsync();
            Assert.True(preview.ShowDocument);
            Assert.Null(preview.Text);
            preview.DocumentEvent("failed", "encrypted");
            Assert.True(preview.ShowUnsupported);
            Assert.True(preview.CanConvert);
            Assert.Equal("original", await File.ReadAllTextAsync((await preview.EnsureDownloadedAsync()).Path!));
            preview.Close();
            Assert.False(File.Exists(source));
        }
        finally
        {
            MobilePlatformServices.DocumentPreviewFactory = previous;
        }
    }

    [Fact]
    public async Task ZipShowsFoldersWithoutExtractingAndOutlinesPreserveSource() =>
        await RunViewAsync(async (view, window, logs) =>
        {
            using var files = new TempFiles();
            using var archive = new MemoryStream();
            using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true))
            {
                using var content = zip.CreateEntry("folder/report.txt").Open();
                content.Write("contents"u8);
            }
            var path = files.Write("archive.zip", archive.ToArray());
            var preview = Preview("archive.zip", Serve(path));
            view.DataContext = preview;
            await preview.LoadAsync();
            await SettleAsync(window);
            AssertShows(view, "PreviewOutline");
            var folder = Assert.Single(preview.Outline!);
            Assert.Equal("folder", folder.Label);
            Assert.Contains("report.txt", Assert.Single(folder.Children!).Label);
            Assert.Single(Directory.GetFileSystemEntries(Path.GetDirectoryName(path)!));
            preview.Close();
            foreach (var (name, source) in new[] { ("data.json", """{"nested":{"value":7}}"""), ("data.xml", "<list><value>7</value></list>") })
            {
                preview = Preview(name, Serve(files.Write(name, Encoding.UTF8.GetBytes(source))));
                view.DataContext = preview;
                await preview.LoadAsync();
                await preview.ToggleAlternateAsync();
                await SettleAsync(window);
                AssertShows(view, "PreviewOutline");
                Assert.NotEmpty(Assert.Single(preview.Outline!).Children!);
                await preview.ToggleAlternateAsync();
                Assert.True(preview.ShowCode);
                Assert.Equal(source, preview.Text);
                preview.Close();
            }
            AssertNoBindingErrors(logs);
        });

    [Fact]
    public async Task OpeningAFileReplacesThePreviewAndTheSameFileStaysOpen()
    {
        using var files = new TempFiles();
        var sink = new PreviewSink(files);
        var chat = new MobileChatViewModel(sink);
        chat.Reset(Guid.NewGuid(), "Files");
        var report = Attachment("report.md");

        chat.OpenFilePreviewCommand.Execute(report);
        var first = Assert.IsType<FilePreviewViewModel>(chat.FilePreview);
        Assert.True(chat.IsFilePreviewOpen);
        await WaitUntilAsync(() => first.ShowMarkdown);
        Assert.Equal(chat.ChatId, sink.LastChatId);
        Assert.Equal(report.MessageId, sink.LastMessageId);

        chat.OpenFilePreviewCommand.Execute(report);
        Assert.Same(first, chat.FilePreview);
        // Without a downloadable identity, for example on an older PC, the chip cannot preview.
        chat.OpenFilePreviewCommand.Execute(new RemoteAttachment { FileName = "my-photo.png", Extension = ".png" });
        Assert.Same(first, chat.FilePreview);
        Assert.Equal(1, sink.Downloads);

        chat.OpenFilePreviewCommand.Execute(Attachment("release-notes.docx"));
        Assert.True(first.IsClosed);
        Assert.False(File.Exists(first.LocalPath), "nothing showed the replaced preview, so its copy went at once");
        Assert.Equal("release-notes.docx", chat.FilePreview!.FileName);
        Assert.Equal(1, sink.Downloads);
    }

    [Fact]
    public async Task AttachmentGalleryUsesTheSelectedIndexAndDoesNotIncludeOtherFiles()
    {
        using var files = new TempFiles();
        var sink = new PreviewSink(files);
        var chat = new MobileChatViewModel(sink);
        chat.Reset(Guid.NewGuid(), "Files");
        var first = Attachment("same-name.png");
        first.AttachmentIndex = 0;
        var last = new RemoteAttachment { FileName = first.FileName, MessageId = first.MessageId, AttachmentIndex = 2 };

        chat.OpenAttachmentPreview(last, [first, Attachment("report.pdf"), last]);
        var selected = Assert.IsType<FilePreviewViewModel>(chat.FilePreview);
        Assert.Contains("2 / 2", selected.Subtitle);
        chat.StepImagePreview(selected, 1);
        Assert.Same(selected, chat.FilePreview);

        chat.StepImagePreview(selected, -1);
        var previous = Assert.IsType<FilePreviewViewModel>(chat.FilePreview);
        Assert.Same(first, previous.File);
        Assert.Contains("1 / 2", previous.Subtitle);
        chat.StepImagePreview(selected, -1);
        Assert.Same(previous, chat.FilePreview);
        await WaitUntilAsync(() => !previous.IsLoading);
        chat.StepImagePreview(previous, 1);
        Assert.Same(selected, chat.FilePreview);
        Assert.Equal(2, sink.Downloads);
        chat.CloseFilePreviewCommand.Execute(null);
        Assert.True(previous.IsClosed);
        Assert.True(selected.IsClosed);
    }

    [Fact]
    public void APreviewBelongsToItsChatAndGivesWayToTheChatsOtherSurfaces()
    {
        using var files = new TempFiles();
        var chat = new MobileChatViewModel(new PreviewSink(files));
        chat.Reset(Guid.NewGuid(), "Files");
        chat.OpenFilePreviewCommand.Execute(Attachment("release-notes.docx"));
        var preview = chat.FilePreview!;

        chat.Reset(Guid.NewGuid(), "Another chat");
        Assert.Null(chat.FilePreview);
        Assert.True(preview.IsClosed);

        chat.OpenFilePreviewCommand.Execute(Attachment("release-notes.docx"));
        Assert.True(chat.DismissTopmostSheet());
        Assert.False(chat.IsFilePreviewOpen);
        Assert.False(chat.DismissTopmostSheet());

        // Beside the chat there is room for one supporting surface, as on the desktop.
        chat.UseSidePanels = true;
        chat.IsPlanOpen = true;
        chat.OpenFilePreviewCommand.Execute(Attachment("release-notes.docx"));
        Assert.False(chat.IsPlanOpen);
        chat.IsAgentSheetOpen = true;
        Assert.False(chat.IsFilePreviewOpen);

        chat.OpenFilePreviewCommand.Execute(Attachment("release-notes.docx"));
        chat.OpenGitChangesCommand.Execute(null);
        Assert.False(chat.IsFilePreviewOpen);
        chat.OpenFilePreviewCommand.Execute(Attachment("release-notes.docx"));
        Assert.False(chat.IsGitChangesOpen);
        Assert.True(chat.IsFilePreviewOpen);
        chat.OpenGitChangesCommand.Execute(null);
        chat.IsPlanOpen = true;
        Assert.False(chat.HasPreview);
    }

    // ── Where the pane goes ─────────────────────────────────────────────────────────────────────

#if DEBUG
    [Fact]
    public Task AFileCommentInThePhoneSheetReopensTheFileWithoutEditingOrRemovingTheComment() =>
        RunShellAsync(412, 892, async (shell, view, window, logs) =>
        {
            using var files = new TempFiles();
            shell.Client.UsePreviewCapabilities(RemoteProtocol.Capabilities.RepliesCommentsV1);
            shell.DesignPreviewFiles = (_, name, _) => Task.FromResult<string?>(files.Write(name, "Meet at the pier"u8.ToArray()));
            var chat = shell.Chat;
            var file = Attachment("itinerary.txt");
            chat.OpenFilePreviewCommand.Execute(file);
            await SettleAsync(window, () => chat.FilePreview?.ShowText == true);
            chat.QuoteFile(chat.FilePreview!, "pier", null, comment: true, beside: false);
            chat.CommentEditor!.Text = "When?";
            chat.SaveCommentCommand.Execute(null);
            await SettleAsync(window, () => !chat.HasOpenSheet && !shell.IsFilePreviewMoving);
            Tap(window, Find<Button>(view, "ComposerCommentsBar"));
            var source = await WaitForSheetButtonAsync(window, button => button.Name == "CommentFileSource");
            AssertTouchTarget(source, window);
            Assert.Equal("Open itinerary.txt", Avalonia.Automation.AutomationProperties.GetName(source));
            var point = TapCentre(window, source)!.Value;
            var finger = window.TouchBegin(point);
            window.TouchEnd(finger, point);
            await SettleAsync(window, () => chat.FilePreview?.ShowText == true);
            Assert.Equal(file.MessageId, chat.FilePreview!.MessageId);
            Assert.False(chat.IsCommentsSheetOpen);
            Assert.False(chat.IsCommentEditorOpen);
            Assert.Equal("When?", Assert.Single(chat.PendingComments).Text);
            AssertNoBindingErrors(logs);
        });

    [Fact]
    public Task TappingAFileOnASentUserMessageOpensItsPreview() =>
        RunShellAsync(412, 892, async (shell, view, window, logs) =>
        {
            using var files = new TempFiles();
            var attachment = Attachment("itinerary.txt");
            attachment.AttachmentIndex = 0;
            shell.DesignPreviewFiles = (messageId, name, _) =>
            {
                Assert.Equal(attachment.MessageId, messageId);
                return Task.FromResult<string?>(files.Write(name, Encoding.UTF8.GetBytes("Packing list")));
            };
            shell.Chat.ApplyTranscript(new RemoteTranscript
            {
                ChatId = shell.Chat.ChatId,
                Turns = [new RemoteTranscriptTurn
                {
                    Id = "sent",
                    Items = [new RemoteTranscriptItem
                    {
                        Id = attachment.MessageId!.Value.ToString("N"),
                        Kind = RemoteProtocol.ItemKinds.User,
                        Text = "Attached the itinerary.",
                        Attachments = [attachment]
                    }]
                }]
            });
            await SettleAsync(window);

            var chip = view.GetVisualDescendants().OfType<StrataFileAttachment>()
                .Single(file => file.FileName == "itinerary.txt");
            var center = chip.TranslatePoint(new Point(chip.Bounds.Width / 2, chip.Bounds.Height / 2), window)!.Value;
            var tap = window.TouchBegin(center);
            window.TouchEnd(tap, center);

            await SettleAsync(window, () => shell.Chat.FilePreview is { FileName: "itinerary.txt", ShowText: true });
            Assert.Equal("Packing list", shell.Chat.FilePreview!.Text);
        });

    [Fact]
    public Task TappingAnAttachmentAndSwipingItsPreviewUsesTheSameMessageGallery() =>
        RunShellAsync(412, 892, async (shell, view, window, logs) =>
        {
            using var files = new TempFiles();
            var png = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Y9ZQMcAAAAASUVORK5CYII=");
            shell.DesignPreviewFiles = (_, name, _) => Task.FromResult<string?>(
                name == "missing.png" ? null : files.Write(name, png));
            shell.Chat.ApplyTranscript(new RemoteTranscript
            {
                ChatId = shell.Chat.ChatId,
                Turns = [new RemoteTranscriptTurn
                {
                    Id = "gallery",
                    Items = [new RemoteTranscriptItem
                    {
                        Id = "gallery-files",
                        Kind = RemoteProtocol.ItemKinds.File,
                        Attachments = [Attachment("first.png"), Attachment("notes.md"), Attachment("missing.png"), Attachment("last.png")]
                    }]
                }]
            });
            await SettleAsync(window);
            var chip = view.GetVisualDescendants().OfType<StrataFileAttachment>().Single(file => file.FileName == "first.png");
            var center = chip.TranslatePoint(new Point(chip.Bounds.Width / 2, chip.Bounds.Height / 2), window)!.Value;
            var tap = window.TouchBegin(center);
            window.TouchEnd(tap, center);
            await SettleAsync(window, () => shell.Chat.FilePreview is { FileName: "first.png", ShowImage: true });

            var image = Find<StrataImageViewport>(view, "PreviewImage");
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<Button>(), button =>
                button.Name is "PreviewPreviousImage" or "PreviewNextImage");
            await SwipeAsync(forward: true);
            await SettleAsync(window, () => shell.Chat.FilePreview is { FileName: "missing.png", HasError: true });
            await SwipeAsync(forward: true);
            await SettleAsync(window, () => shell.Chat.FilePreview is { FileName: "last.png", ShowImage: true });
            Assert.Contains("3 / 3", Find<TextBlock>(view, "PreviewSubtitle").Text);
            await SwipeAsync(forward: false);
            await SettleAsync(window, () => shell.Chat.FilePreview is { FileName: "missing.png", HasError: true });
            AssertNoBindingErrors(logs);

            async Task SwipeAsync(bool forward)
            {
                Point Start() => image.TranslatePoint(new Point(image.Bounds.Width / 2,
                    image.Bounds.Height * 0.23), window)!.Value;
                await SettleAsync(window, () => image.IsEffectivelyVisible && ReferenceEquals(image, window.InputHitTest(Start())));
                var start = Start();
                var end = start + new Vector(forward ? -56 : 56, 0);
                var swipe = window.TouchBegin(start);
                window.TouchMove(swipe, end);
                window.TouchEnd(swipe, end);
            }
        });
#endif

    [Fact]
    public async Task OnOnePaneThePreviewCoversTheChatAndBackReturnsToIt()
    {
        await using var scope = new ShellScope();
        var shell = scope.Paired(412, 892);
        shell.Chat.Reset(Guid.NewGuid(), "Phone");
        shell.IsDrawerOpen = false;

        shell.Chat.OpenFilePreviewCommand.Execute(Attachment("release-notes.docx"));
        var preview = shell.Chat.FilePreview!;

        Assert.True(shell.IsFilePreviewCoveringChat);
        Assert.False(shell.IsFilePreviewBeside);
        Assert.False(shell.CanDragDrawer, "a swipe across a file must not pull the chat list over it");
        Assert.True(shell.CanGoBack);

        shell.GoBackCommand.Execute(null);
        Assert.False(shell.Chat.IsFilePreviewOpen);
        Assert.True(preview.IsClosed);
        Assert.False(shell.IsDrawerOpen, "Back from a file returns to its chat, not to the list");
        Assert.True(shell.CanDragDrawer);
    }

    [Theory]
    [InlineData(984, 1092, 413, 571)] // Galaxy Z Fold7, open
    [InlineData(750, 832, 360, 390)] // Fold7 open at its large display size
    [InlineData(1280, 800, 520, 760)] // a large tablet, where the list would otherwise stay
    public async Task OnTwoPanesTheChatTakesTheListsPlaceAndTheFileOpensBesideIt(
        double width, double height, double chat, double pane)
    {
        await using var scope = new ShellScope();
        var shell = scope.Paired(width, height);
        shell.Chat.Reset(Guid.NewGuid(), "Fold");
        Assert.True(shell.IsDrawerDocked);

        shell.Chat.OpenFilePreviewCommand.Execute(Attachment("release-notes.docx"));

        Assert.True(shell.IsFilePreviewBeside);
        Assert.False(shell.IsFilePreviewCoveringChat);
        Assert.False(shell.IsDrawerDocked, "the chat takes the list's place");
        Assert.Equal(0, shell.NavigationLeadingWidth);
        Assert.Equal(chat, shell.FilePreviewChatWidth);
        Assert.Equal(0, shell.FilePreviewGapWidth);
        Assert.Equal(pane, shell.FilePreviewPaneWidth);
        Assert.True(shell.CanGoBack);
        Assert.False(shell.CanDragDrawer);

        shell.Chat.CloseFilePreviewCommand.Execute(null);
        Assert.True(shell.IsDrawerDocked, "the list comes back when the file closes");
        Assert.False(shell.IsSidebarCollapsed);
    }

    [Theory]
    [InlineData(884, 908, 24, 430, 430)] // a physical hinge: nothing is drawn under it
    [InlineData(984, 1092, 0, 492, 492)] // a half-folded crease: the chat and the file meet at it
    public async Task OnAFoldTheChatAndTheFileMeetAtTheFold(
        double width, double height, double hingeSize, double hingePosition, double pane)
    {
        await using var scope = new ShellScope();
        var shell = scope.Shell;
        shell.IsPaired = true;
        shell.UpdateLayout(width, height, FoldPosture.BookVerticalHinge, hingeSize, hingePosition);
        shell.Chat.Reset(Guid.NewGuid(), "Book");
        Assert.Equal(hingeSize > 0, shell.ReservesHingeForNavigation);

        shell.Chat.OpenFilePreviewCommand.Execute(Attachment("release-notes.docx"));

        Assert.True(shell.IsFilePreviewBeside);
        Assert.False(shell.ReservesHingeForNavigation, "the chat, not the list, sits before the fold");
        Assert.Equal(0, shell.NavigationLeadingWidth);
        Assert.Equal(hingePosition, shell.FilePreviewChatWidth);
        Assert.Equal(hingeSize, shell.FilePreviewGapWidth);
        Assert.Equal(pane, shell.FilePreviewPaneWidth);

        shell.Chat.CloseFilePreviewCommand.Execute(null);
        Assert.Equal(hingeSize > 0, shell.ReservesHingeForNavigation);
        Assert.True(shell.IsDrawerDocked);
    }

    [Fact]
    public async Task AskingForTheListBackTradesTheFileForIt()
    {
        await using var scope = new ShellScope();
        var shell = scope.Paired(984, 1092);
        shell.Chat.Reset(Guid.NewGuid(), "Fold");
        shell.Chat.OpenFilePreviewCommand.Execute(Attachment("release-notes.docx"));
        Assert.False(shell.IsDrawerDocked);

        shell.ToggleDrawerCommand.Execute(null);

        Assert.True(shell.IsDrawerDocked);
        Assert.False(shell.Chat.IsFilePreviewOpen);
        Assert.False(shell.IsSidebarCollapsed);
    }

    [Fact]
    public async Task FoldingKeepsTheFileInViewAndAnotherPlaceLeavesItBehind()
    {
        await using var scope = new ShellScope();
        var shell = scope.Paired(984, 1092);
        shell.Chat.Reset(Guid.NewGuid(), "Fold");
        shell.Chat.OpenFilePreviewCommand.Execute(Attachment("release-notes.docx"));
        Assert.True(shell.IsFilePreviewBeside);

        shell.UpdateLayout(412, 960);
        Assert.True(shell.IsFilePreviewCoveringChat, "the file stays in view over the chat on the cover screen");
        Assert.False(shell.IsDrawerOpen);

        shell.UpdateLayout(984, 1092);
        Assert.True(shell.IsFilePreviewBeside);
        Assert.False(shell.IsDrawerDocked);

        shell.SelectPlace(MobilePlace.Settings);
        Assert.False(shell.Chat.IsFilePreviewOpen);
        shell.SelectPlace(MobilePlace.Chats);
        Assert.True(shell.IsDrawerDocked);
    }

    // ── On screen ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public Task HtmlUsesTheHostRendererAndTheSameCompleteFileForActions() =>
        RunViewAsync(async (view, window, logs) =>
        {
            using var files = new TempFiles();
            var html = "<!doctype html><h1>Report</h1><!--"
                       + new string('x', FilePreviewContent.MaxCharacters)
                       + "--><button>Interactive content</button>";
            var path = files.Write("report.html", Encoding.UTF8.GetBytes(html));
            var previousFactory = MobilePlatformServices.HtmlPreviewFactory;
            var renders = 0;
            MobilePlatformServices.HtmlPreviewFactory = (localPath, name) =>
            {
                renders++;
                Assert.Equal(path, localPath);
                Assert.Equal("report.html", name);
                Assert.Equal(html, File.ReadAllText(localPath));
                return new TextBlock { Text = "Rendered HTML" };
            };
            try
            {
                var downloads = 0;
                var preview = Preview("report.html", _ =>
                {
                    downloads++;
                    return Task.FromResult(new ProducedFileDownload(path, null));
                });
                preview.IsSettling = true;
                view.DataContext = preview;
                await preview.LoadAsync();
                await SettleAsync(window);
                Assert.Equal(0, renders);
                Assert.False(preview.ShowHtml);

                preview.IsSettling = false;
                await SettleAsync(window);
                AssertShows(view, "PreviewPresenter");
                Assert.True(preview.ShowContentActions);
                Assert.False(preview.IsTruncated);
                Assert.Null(preview.Text);
                Assert.Null(preview.Sections);
                Assert.Equal(path, (await preview.EnsureDownloadedAsync()).Path);
                Assert.Equal(1, downloads);
                Assert.Equal(1, renders);

                var content = Find<Control>(view, "PreviewPresenter");
                var actions = Find<Control>(view, "PreviewActionsBar");
                Assert.True(content.TranslatePoint(new Point(0, content.Bounds.Height), window)!.Value.Y
                            <= actions.TranslatePoint(default, window)!.Value.Y,
                    "native HTML must not cover the canvas action buttons");

                view.DataContext = null;
                await SettleAsync(window);
                Assert.Null(Find<ContentControl>(view, "PreviewPresenter").Content);
                preview.Close();
                Assert.False(File.Exists(path));
                AssertNoBindingErrors(logs);
            }
            finally
            {
                MobilePlatformServices.HtmlPreviewFactory = previousFactory;
            }
        });

    [Fact]
    public Task MediaPlaysInThePaneClearOfItsActionsAndAFileItCannotPlayIsOfferedElsewhere() =>
        RunViewAsync(async (view, window, logs) =>
        {
            using var files = new TempFiles();
            var path = files.Write("standup.m4a", [0x00, 0x00, 0x00, 0x20]);
            var previousPlayer = MobilePlatformServices.MediaPreviewPlayer;
            var player = new FakeMediaPlayer(canPlay: true);
            MobilePlatformServices.MediaPreviewPlayer = player;
            var preview = Preview("standup.m4a", Serve(path));
            try
            {
                preview.IsSettling = true;
                view.DataContext = preview;
                await preview.LoadAsync();
                await SettleAsync(window);
                Assert.Empty(player.Created);

                preview.IsSettling = false;
                await SettleAsync(window, () => preview.ShowMedia);
                AssertShows(view, "PreviewPresenter");
                Assert.Equal((path, "standup.m4a"), Assert.Single(player.Created));
                var media = Find<ContentControl>(view, "PreviewPresenter");
                var actions = Find<Control>(view, "PreviewActionsBar");
                Assert.True(actions.IsEffectivelyVisible);
                Assert.True(media.TranslatePoint(new Point(0, media.Bounds.Height), window)!.Value.Y
                            <= actions.TranslatePoint(default, window)!.Value.Y,
                    "the browser's native player must not cover the canvas action buttons");

                // The browser reports a file it can't decode off the UI thread.
                await Task.Run(player.Fail);
                await SettleAsync(window, () => preview.ShowUnsupported);
                AssertShows(view, "PreviewUnsupportedState");
                Assert.Null(media.Content);
                Assert.Single(player.Created);

                // Leaving the file takes its player, and its sound, away.
                var next = Preview("standup.m4a", Serve(path));
                view.DataContext = next;
                await next.LoadAsync();
                await SettleAsync(window, () => media.Content is not null);
                Assert.Equal(2, player.Created.Count);
                view.DataContext = null;
                await SettleAsync(window);
                Assert.Null(media.Content);
                next.Close();
                AssertNoBindingErrors(logs);
            }
            finally
            {
                preview.Close();
                MobilePlatformServices.MediaPreviewPlayer = previousPlayer;
            }
        });

    [Fact]
    public async Task HostsWithoutHtmlRenderingKeepTheSourcePreview()
    {
        using var files = new TempFiles();
        var preview = Preview("report.htm", Serve(files.Write("report.htm", "<h1>Report</h1>"u8.ToArray())));
        await preview.LoadAsync();
        Assert.True(preview.ShowCode);
        Assert.False(preview.ShowHtml);
        Assert.Equal("html", preview.CodeLanguage);
    }

    [Fact]
    public Task EveryKindOfFileShowsInItsOwnViewWithItsActions() =>
        RunViewAsync(async (view, window, logs) =>
        {
            using var files = new TempFiles();

            async Task<FilePreviewViewModel> ShowAsync(string name, byte[] content, IPdfPreviewRenderer? renderer = null)
            {
                var preview = new FilePreviewViewModel(Attachment(name), Guid.NewGuid(), Serve(files.Write(name, content)), renderer);
                view.DataContext = preview;
                await preview.LoadAsync();
                await SettleAsync(window);
                return preview;
            }

            var markdown = await ShowAsync("report.md", "# Report\n\nAll **ten** postures pass."u8.ToArray());
            AssertShows(view, "PreviewMarkdownScroll");
            Assert.Equal("report.md", Find<TextBlock>(view, "PreviewTitle").Text);
            Assert.Equal(markdown.Subtitle, Find<TextBlock>(view, "PreviewSubtitle").Text);
            Assert.True(Find<Control>(view, "PreviewActionsBar").IsEffectivelyVisible);
            AssertTouchTarget(Find<Button>(view, "PreviewOpenButton"), window);
            Assert.Equal("Open with", Find<Button>(view, "PreviewOpenButton").GetValue(Avalonia.Automation.AutomationProperties.NameProperty));
            Assert.False(Find<Button>(view, "PreviewShareButton").IsVisible, "this host has no share sheet");
            Assert.True(Find<Button>(view, "PreviewSaveButton").IsVisible);

            await ShowAsync("ComposerInsetTests.cs", "class ComposerInsetTests { }"u8.ToArray());
            AssertShows(view, "PreviewCodeScroll");
            Assert.Equal("cs", Find<ItemsControl>(view, "PreviewCode").GetVisualDescendants().OfType<StrataCodeBlock>().Single().Language);

            await ShowAsync("build.log", "Build succeeded."u8.ToArray());
            AssertShows(view, "PreviewTextScroll");

            var csv = await ShowAsync("metrics.csv", "Device,Width\nFold7,984\nPixel,412\n"u8.ToArray());
            AssertShows(view, "PreviewCsvScroll");
            Assert.Equal(csv.Table!.Width, Find<DockPanel>(view, "PreviewCsvTable").Bounds.Width, 1);
            var fold = Assert.Single(view.GetVisualDescendants().OfType<CsvRowView>(), row => row.CellTexts.Contains("Fold7"));
            Assert.True(fold.IsEffectivelyVisible && fold.Bounds.Width >= csv.Table.Width - 1);
            Assert.Equal(["Fold7", "984"], fold.CellTexts);
            Assert.Equal("1: Fold7, 984", fold.GetValue(Avalonia.Automation.AutomationProperties.NameProperty));

            await ShowAsync("fold-resume-after.png", ReadAsset("avares://Lumi.Mobile/Assets/lumi-icon.png"));
            AssertShows(view, "PreviewImage");

            var renderer = new FakePdfRenderer(3);
            var pdf = await ShowAsync("fold-layout-report.pdf", "%PDF-1.4"u8.ToArray(), renderer);
            AssertShows(view, "PreviewPdfScroll");
            await SettleAsync(window, () => pdf.Pdf!.Pages[0].Image is not null);
            Assert.Contains(renderer.Document!.Renders, render => render.Page == 0 && render.Width > 300);

            var unsupported = await ShowAsync("Lumi-1.0-release-notes.docx", [0x50, 0x4B, 0x03, 0x04]);
            AssertShows(view, "PreviewUnsupportedState");
            Assert.False(Find<Control>(view, "PreviewActionsBar").IsEffectivelyVisible);
            AssertTouchTarget(Find<Button>(view, "PreviewUnsupportedOpenButton"), window);
            Assert.Null(unsupported.LocalPath);

            var failed = new FilePreviewViewModel(Attachment("notes.txt"), Guid.NewGuid(),
                _ => Task.FromResult(new ProducedFileDownload(null, "The computer is asleep.")));
            view.DataContext = failed;
            await failed.LoadAsync();
            await SettleAsync(window);
            AssertShows(view, "PreviewErrorState");
            Assert.Equal("The computer is asleep.", Find<TextBlock>(view, "PreviewErrorText").Text);
            AssertTouchTarget(Find<Button>(view, "PreviewRetryButton"), window);

            // Letting go of a PDF gives its pages back before the document closes.
            view.DataContext = null;
            await SettleAsync(window);
            Assert.All(pdf.Pdf!.Pages, page => Assert.Null(page.Image));
            AssertNoBindingErrors(logs);
        });

    [Fact]
    public Task AFileActionKeepsItsCopyWhenAnotherFileReplacesThePreview() =>
        RunViewAsync(async (view, window, logs) =>
        {
            using var files = new TempFiles();
            var path = files.Write("fold-layout-report.md", "# Fold report"u8.ToArray());
            var preview = new FilePreviewViewModel(Attachment("fold-layout-report.md"), Guid.NewGuid(), Serve(path));
            view.DataContext = preview;
            await preview.LoadAsync();
            await SettleAsync(window);

            var opener = new HeldOpener();
            var previousOpener = MobilePlatformServices.ProducedFileOpener;
            MobilePlatformServices.ProducedFileOpener = opener;
            try
            {
                Tap(window, Find<Button>(view, "PreviewOpenButton"));
                await WaitUntilAsync(() => opener.Path is not null);
                Assert.Equal(path, opener.Path);

                // Another file is tapped while the platform still copies this one for the app that opens it.
                preview.Close();
                view.DataContext = null;
                await SettleAsync(window);
                Assert.True(File.Exists(path), "the action still holds its file");

                opener.Finish();
                await WaitUntilAsync(() => !File.Exists(path));
                Assert.False(preview.IsActionRunning);
                AssertNoBindingErrors(logs);
            }
            finally
            {
                MobilePlatformServices.ProducedFileOpener = previousOpener;
            }
        });

    [Theory]
    [InlineData("report")]
    [InlineData("prose")]
    [InlineData("hebrew")]
    public async Task ALongFileReadsInItsSectionsExactlyAsItDoesWhole(string document)
    {
        var text = document switch
        {
            "report" => FilePreviewSectionsTests.Report(sections: 6),
            "prose" => FilePreviewSectionsTests.Prose(sections: 12),
            _ => FilePreviewSectionsTests.Hebrew(paragraphs: 40)
        };
        using var files = new TempFiles();
        using var session = HeadlessMobileSession.Start();
        ExceptionDispatchInfo? failure = null;
        await session.Dispatch(async () =>
        {
            var preview = new FilePreviewViewModel(Attachment("report.md"), Guid.NewGuid(), Serve(files.Write("report.md", Encoding.UTF8.GetBytes(text))));
            var view = new FilePreviewView { DataContext = preview };
            // Built for touch, as the preview builds its sections.
            var whole = new StrataMarkdown
            {
                Markdown = text, IsInline = true, InteractionTouchMode = true,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top
            };
            // Tall enough that every section is built, beside the same file built whole.
            var window = new Window { Width = 412, Height = 16000, Content = new Grid { Children = { view, whole } } };
            try
            {
                window.Show();
                await preview.LoadAsync();
                ItemsControl? Sections() => view.GetVisualDescendants().OfType<ItemsControl>().SingleOrDefault(control => control.Name == "PreviewMarkdown");
                await SettleAsync(window, () => Sections() is { ItemCount: > 0 } built && built.ItemCount == preview.MarkdownSections?.Count);
                var list = Find<ItemsControl>(view, "PreviewMarkdown");
                Assert.True(list.ItemCount > 2, $"{list.ItemCount} sections");
                // To a touch selection the sections are one document, whose Select all copies the whole file.
                Assert.Equal(preview.Text, StrataTextSelection.GetTouchDocumentText(list));
                whole.Width = list.Bounds.Width;
                await SettleAsync(window);

                var sections = list.GetVisualDescendants().OfType<StrataMarkdown>().ToList();
                Assert.Equal(list.ItemCount, sections.Count);
                Assert.All(sections, section => Assert.Equal(whole.FontSize, section.FontSize));
                // The sections stack to the whole file's height, the last keeping the space after a block. Each
                // rounds its height to a pixel on its own; a seam that showed would be a line or a block gap off.
                Assert.Equal(whole.Bounds.Height + StrataMarkdown.BlockSpacing, list.Bounds.Height, sections.Count * 0.5);
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
        failure?.Throw();
    }

    [Theory]
    [InlineData(344, 882, false)]
    [InlineData(984, 1092, true)]
    [InlineData(852, 393, false)]
    public Task LiveBrowserIsOnDemandUsesThePreviewPaneAndNeverRestoresAutomatically(int width, int height, bool beside) =>
        RunShellAsync(width, height, async (shell, view, window, logs) =>
        {
            await using var desktop = new FakeLumiDesktop();
            desktop.Start();
            var globe = Find<Button>(view, "LiveBrowserButton");
            var status = new RemoteChatStatus { ChatId = shell.Chat.ChatId, HasBrowser = true };
            await shell.Client.HelloAsync(desktop.BaseUrl, CancellationToken.None);
            shell.Chat.ApplyStatus(status);
            Assert.False(globe.IsEffectivelyVisible);

            desktop.Capabilities.Add(RemoteProtocol.Capabilities.LiveBrowserV1);
            await shell.Client.HelloAsync(desktop.BaseUrl, CancellationToken.None);
            Assert.True((await shell.Client.PairAsync(desktop.BaseUrl, "123456", CancellationToken.None)).Ok);
            shell.Chat.ApplyStatus(status);
            await SettleAsync(window);
            AssertTouchTarget(globe, window);
            AssertTouchTarget(Find<Button>(view, "HeaderDetailsButton"), window);
            AssertTouchTarget(Find<Button>(view, "NewChatButton"), window);
            Assert.False(shell.Client.Stats.Snapshot().Requests.ContainsKey(RemoteProtocol.Routes.BrowserTicket));
            Assert.Empty(view.GetVisualDescendants().OfType<LiveBrowserView>());
            shell.Chat.PromptText = "Unsent";
            Tap(window, globe);
            // This fixture has no live tab endpoint. The failure must stay in the pane, with Retry and Close.
            await SettleAsync(window, () => shell.Chat.LiveBrowser is { HasError: true } && !shell.IsFilePreviewMoving);
            Assert.Equal(1, shell.Client.Stats.Snapshot().Requests[RemoteProtocol.Routes.BrowserTicket].Count);
            Assert.Equal(beside, shell.IsFilePreviewBeside);
            Assert.Equal(!beside, shell.IsFilePreviewCoveringChat);
            Assert.Equal(beside ? 4 : 2, Grid.GetColumn(Find<Panel>(view, "FilePreviewHost")));
            Assert.False(shell.CanDragDrawer);
            AssertTouchTarget(Find<Button>(view, "BrowserRetry"), window);
            AssertTouchTarget(Find<Button>(view, "BrowserDismiss"), window);
            AssertNoBindingErrors(logs);
            if (beside)
                Assert.True(X(Assert.Single(view.GetVisualDescendants().OfType<LiveBrowserView>()), window) >= shell.FilePreviewChatWidth);
            Tap(window, Find<Button>(view, "BrowserDismiss"));
            await SettleAsync(window, () => !Find<Panel>(view, "FilePreviewHost").IsVisible);
            Assert.Null(shell.Chat.LiveBrowser);
            Assert.Empty(view.GetVisualDescendants().OfType<LiveBrowserView>());
            Assert.Equal("Unsent", shell.Chat.PromptText);
            shell.Chat.ApplyStatus(status);
            Assert.Null(shell.Chat.LiveBrowser);
            Assert.Equal(1, shell.Client.Stats.Snapshot().Requests[RemoteProtocol.Routes.BrowserTicket].Count);
        });

    [Fact]
    public Task AReconnectedWorkspaceCanOpenItsLiveBrowserWhileItCoversTheUnconfirmedChat() =>
        RunShellAsync(412, 892, async (shell, view, window, logs) =>
        {
            var id = shell.Chat.ChatId;
            await using var host = new FakeLumiDesktop
            {
                ChatDetailsFactory = _ => new RemoteChatDetails { ChatId = id, Workspace = new() { HasBrowser = true } }
            };
            host.Capabilities.AddRange([RemoteProtocol.Capabilities.ScopedPayloadsV1,
                RemoteProtocol.Capabilities.WorkspaceV1, RemoteProtocol.Capabilities.LiveBrowserV1]);
            host.Start();
            await shell.Client.HelloAsync(host.BaseUrl, default);
            Assert.True((await shell.Client.PairAsync(host.BaseUrl, "123456", default)).Ok);
            shell.IsConnected = false;
            shell.Chat.ShowFromCopy(new RemoteTranscript { ChatId = id, Status = new() { ChatId = id } });
            shell.Chat.ToggleWorkspaceCommand.Execute(null);
            await SettleAsync(window, () => shell.IsFilePreviewCoveringChat && !shell.IsFilePreviewMoving);

            shell.IsConnected = true;
            await shell.RefreshTranscriptAsync();
            await SettleAsync(window, () => shell.Chat.Workspace is { IsRead: true, Overview.HasBrowser: true });
            Assert.True(shell.Chat.AwaitsPc);
            Assert.False(shell.Chat.OpenLiveBrowserCommand.CanExecute(null));
            var chip = await WaitForSheetButtonAsync(window, button =>
                button.Name == "WsCategoryChip" && button.CommandParameter is Lumi.ViewModels.WorkspaceCategory.Browser);
            Tap(window, chip);
            Assert.NotNull(shell.Chat.LiveBrowser);
            Assert.True(shell.Chat.AwaitsPc);
            AssertNoBindingErrors(logs);
        });

    private static async Task SendBrowserFrameAsync(WebSocket socket, int epoch, int number, CancellationToken token)
    {
        var header = new byte[RemoteBrowser.FrameHeader];
        var image = ReadAsset("avares://Lumi.Mobile/Assets/lumi-icon.png");
        RemoteBrowser.WriteFrameHeader(header, epoch, number);
        await socket.SendAsync(header.AsMemory(), WebSocketMessageType.Binary, false, token);
        await socket.SendAsync(image.AsMemory(), WebSocketMessageType.Binary, true, token);
    }

    private static async Task<RemoteBrowserInput> ReadBrowserInputAsync(WebSocket socket, CancellationToken token)
    {
        var buffer = new byte[RemoteBrowser.MaxInputBytes];
        while (true)
        {
            var (type, length) = await RemoteBrowser.ReceiveAsync(socket, buffer, token);
            Assert.Equal(WebSocketMessageType.Text, type);
            var input = JsonSerializer.Deserialize(buffer.AsSpan(0, length), RemoteJsonContext.Default.RemoteBrowserInput)!;
            if (input.Action is not ("ping" or "size"))
                return input;
        }
    }

    [Fact]
    public Task DesktopBrowserWaitsForSupportAndConfirmationThenSendsMouseAndKeyboardToTheDisplayedPage() =>
        RunShellAsync(1250, 800, async (shell, view, window, logs) =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var token = timeout.Token;
            await using var host = new FakeLumiDesktop { BrowserSocket = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            host.Capabilities.AddRange([RemoteProtocol.Capabilities.DevicesV1, RemoteProtocol.Capabilities.LiveBrowserV1]);
            host.Start();
            var status = new RemoteChatStatus { ChatId = shell.Chat.ChatId, HasBrowser = true };
            await shell.Client.HelloAsync(host.BaseUrl, token);
            shell.Chat.ApplyStatus(status);
            Assert.False(shell.Chat.HasBrowser);

            host.Capabilities.Add(RemoteProtocol.Capabilities.DesktopLiveBrowserV1);
            await shell.Client.HelloAsync(host.BaseUrl, token);
            Assert.True((await shell.Client.PairAsync(host.BaseUrl, "123456", token)).Ok);
            shell.Chat.IsConfirmingTranscript = true;
            shell.Chat.ApplyStatus(status);
            shell.Chat.OpenLiveBrowserCommand.Execute(null);
            Assert.Null(shell.Chat.LiveBrowser);
            shell.Chat.IsConfirmingTranscript = false;
            view.DesktopBrowserChromeFactory = _ => new Border { Height = 74 };
            shell.Chat.OpenLiveBrowserCommand.Execute(null);
            var browser = Assert.IsType<LiveBrowserViewModel>(shell.Chat.LiveBrowser);
            using var socket = await host.BrowserSocket.Task.WaitAsync(token);
            var state = new RemoteBrowserState { TabId = "tab-A", Epoch = 5, Tabs = [new("tab-A", "Sample")] };
            Task<RemoteBrowserInput> Input() => ReadBrowserInputAsync(socket, token);
            ValueTask State(RemoteBrowserState next) => socket.SendAsync(
                JsonSerializer.SerializeToUtf8Bytes(next, RemoteJsonContext.Default.RemoteBrowserState).AsMemory(),
                WebSocketMessageType.Text, true, token);
            await State(state);
            await SendBrowserFrameAsync(socket, state.Epoch, 7, token);
            Assert.Equal("ack", (await Input()).Action);
            await SettleAsync(window, () => browser.CanInteract && !shell.IsFilePreviewMoving);
            var viewport = Find<Panel>(view, "BrowserViewport");
            var centre = viewport.TranslatePoint(new Point(viewport.Bounds.Width / 2, viewport.Bounds.Height / 2), window)!.Value;
            window.MouseMove(centre);
            var hover = await Input();
            Assert.Equal(("move", 5, 7), (hover.Action, hover.Epoch, hover.Frame));
            Assert.Equal(0.5, hover.X, 2);
            Assert.Equal(0.5, hover.Y, 2);
            window.MouseDown(centre, MouseButton.Left);
            window.MouseUp(centre, MouseButton.Left);
            Assert.Equal("tap", (await Input()).Action);
            await State(state with { Editor = "text" });
            await SettleAsync(window, () => browser.State.Editor == "text");
            Assert.True(viewport.IsFocused);
            Assert.False(browser.KeyboardOpen);
            window.KeyTextInput("Hello");
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            var text = await Input();
            var enter = await Input();
            Assert.Equal(("text", "Hello"), (text.Action, text.Value));
            Assert.Equal(("key", "Enter"), (enter.Action, enter.Value));
            var copy = new DataTransfer();
            copy.Add(DataTransferItem.CreateText("Pasted words"));
            await window.Clipboard!.SetDataAsync(copy);
            window.KeyPressQwerty(PhysicalKey.V, OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control);
            var paste = await Input();
            Assert.Equal(("text", "Pasted words"), (paste.Action, paste.Value));
            Assert.Empty(shell.Chat.PromptText);
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Assert.Same(browser, shell.Chat.LiveBrowser);
            var escape = await Input();
            Assert.Equal(("key", "Escape"), (escape.Action, escape.Value));

            var end = centre + new Vector(40, 20);
            window.MouseDown(centre, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            Assert.Equal("down", (await Input()).Action);
            Assert.Equal("move", (await Input()).Action);
            Assert.Equal("up", (await Input()).Action);
            browser.NewTabCommand.Execute(null);
            Assert.Equal("new", (await Input()).Action);
            await State(state with { TabId = "tab-B", Epoch = 6, Tabs = [.. state.Tabs, new("tab-B", "")] });
            await SettleAsync(window, () => Find<TextBox>(view, "DesktopBrowserAddress").IsFocused);
            Assert.False(browser.AddressSheetOpen);
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Assert.False(browser.AddressOpen);
            Assert.Same(browser, shell.Chat.LiveBrowser);
            AssertNoBindingErrors(logs);
        }, desktopClient: true);

    [Fact]
    public Task LiveBrowserUsesTheDisplayedFrameForTouchAndReleasesItOnBackground() =>
        RunShellAsync(412, 892, async (shell, view, window, logs) =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var token = timeout.Token;
            await using var desktop = new FakeLumiDesktop
            {
                BrowserSocket = new(TaskCreationOptions.RunContinuationsAsynchronously),
                ProducedFileBytes = "test download from desktop"u8.ToArray()
            };
            desktop.Capabilities.Add(RemoteProtocol.Capabilities.LiveBrowserV1);
            desktop.Capabilities.Add(RemoteProtocol.Capabilities.RepliesCommentsV1);
            desktop.Start();
            await shell.Client.HelloAsync(desktop.BaseUrl, token);
            Assert.True((await shell.Client.PairAsync(desktop.BaseUrl, "123456", token)).Ok);
            shell.Chat.ApplyStatus(new RemoteChatStatus { ChatId = shell.Chat.ChatId, HasBrowser = true });
            await SettleAsync(window);
            var live = Find<Button>(view, "LiveBrowserButton");
            AssertTouchTarget(live, window);
            Assert.False(desktop.BrowserSocket.Task.IsCompleted);
            Tap(window, live);
            using var socket = await desktop.BrowserSocket.Task.WaitAsync(token);
            var viewer = Assert.IsType<LiveBrowserViewModel>(shell.Chat.LiveBrowser);
            var state = new RemoteBrowserState { TabId = "tab-A", Epoch = 7, Tabs = [new("tab-A", "Sample")] };
            ValueTask State(RemoteBrowserState next) => socket.SendAsync(
                JsonSerializer.SerializeToUtf8Bytes(next, RemoteJsonContext.Default.RemoteBrowserState).AsMemory(),
                WebSocketMessageType.Text, true, token);
            Task<RemoteBrowserInput> Input() => ReadBrowserInputAsync(socket, token);
            await State(state with { TabId = "local", Epoch = 6, Tabs = [new("local", ""), .. state.Tabs], Error = "protected" });
            await SettleAsync(window, () => viewer.HasError && !shell.IsFilePreviewMoving && !shell.IsModalSheetPresented);
            Assert.False(Find<Button>(view, "BrowserAddress").IsEnabled);
            Tap(window, Find<Button>(view, "BrowserTabsButton"));
            Tap(window, await WaitForSheetButtonAsync(window, b =>
                b.Command == viewer.ActivateTabCommand && b.CommandParameter is RemoteBrowserTab { Id: "tab-A" }));
            Assert.False(viewer.TabsOpen);
            var change = await Input();
            Assert.Equal(("switch", "tab-A"), (change.Action, change.Value));
            await State(state);
            await SendBrowserFrameAsync(socket, state.Epoch, 12, token);
            Assert.Equal("ack", (await Input()).Action);
            await SettleAsync(window, () => viewer.CanInteract && !shell.IsFilePreviewMoving && !shell.IsModalSheetPresented);
            var viewport = Find<Panel>(view, "BrowserViewport");
            var origin = viewport.TranslatePoint(default, window)!.Value;
            var middle = origin + new Vector(viewport.Bounds.Width / 2, viewport.Bounds.Height / 2);
            var touch = window.TouchBegin(origin + new Vector(60, 2)); // letterbox above a square picture
            window.TouchEnd(touch, origin + new Vector(60, 2));
            touch = window.TouchBegin(middle);
            window.TouchEnd(touch, middle);
            var tap = await Input();
            Assert.Equal(("tap", "tab-A", 7, 12), (tap.Action, tap.TabId, tap.Epoch, tap.Frame));
            Assert.Equal(0.5, tap.X, 2);
            Assert.Equal(0.5, tap.Y, 2);
            await State(state with { Editor = "date", Date = new RemoteBrowserDate(new DateOnly(2027, 1, 16), null, null) });
            await SettleAsync(window, () => viewer.DateOpen);
            var calendar = Assert.IsType<Calendar>(Find<ContentControl>(view, "BrowserDateHost").Content);
            Assert.Equal(new DateTime(2027, 1, 16), calendar.SelectedDate);
            calendar.SelectedDate = new DateTime(2027, 1, 18);
            Tap(window, await WaitForSheetButtonAsync(window, b => b.Name == "BrowserDateDone"));
            Assert.False(viewer.DateOpen);
            var choice = await Input();
            Assert.Equal(("date", "2027-01-18"), (choice.Action, choice.Value));

            await State(state);
            await SettleAsync(window, () => !shell.IsModalSheetPresented);
            var pageHeight = viewport.Bounds.Height;
            touch = window.TouchBegin(middle);
            window.TouchEnd(touch, middle);
            Assert.Equal("tap", (await Input()).Action);
            await State(state with { Editor = "select", Options = [] });
            await SettleAsync(window, () => viewer.OptionsOpen && shell.IsModalSheetPresented);
            var warning = Find<TextBlock>(view, "BrowserDesktopChoice");
            Assert.True(warning.IsEffectivelyVisible);
            Assert.Equal(Lumi.Mobile.Localization.ChatSessionStrings.Get("LiveBrowserChooseOnPc"), warning.Text);
            Assert.Equal(pageHeight, viewport.Bounds.Height);
            shell.GoBackCommand.Execute(null);
            await SettleAsync(window, () => !viewer.OptionsOpen && !shell.IsModalSheetPresented);

            Tap(window, Find<Button>(view, "BrowserComment"));
            await SettleAsync(window);
            var page = LiveBrowserView.DisplayBounds(viewport.Bounds.Size, viewer.Picture!.Size, 1, default);
            var start = viewport.TranslatePoint(new Point(page.Left + 60, page.Top + 30), window)!.Value;
            var end = start + new Vector(80, -75);
            var drag = window.TouchBegin(start);
            window.TouchMove(drag, end);
            var highlight = Find<Border>(view, "BrowserSelection");
            Assert.Equal(30, highlight.Height, 1);
            window.TouchEnd(drag, end);
            var comment = await Input();
            Assert.Equal("comment", comment.Action);
            Assert.Equal(0, comment.Y, 3);
            Assert.Equal(highlight.Height, comment.Dy * page.Height, 1);
            Tap(window, Find<Button>(view, "BrowserComment"));

            var download = new RemoteBrowserDownload(Guid.NewGuid(), "fixture.txt", desktop.ProducedFileBytes.Length);
            await State(state with { Download = download });
            await SettleAsync(window, () => viewer.IsDownload);
            byte[]? saved = null;
            await viewer.SaveFileAsync(async (path, name) =>
            {
                Assert.Equal(download.Name, name);
                saved = await File.ReadAllBytesAsync(path, token);
            });
            Assert.Equal(desktop.ProducedFileBytes, saved);
            AssertNoBindingErrors(logs);
            await shell.NotifyApplicationDeactivatedAsync();
            Assert.Null(viewer.Picture);
            Assert.Null(shell.Chat.LiveBrowser);
        });

    [Fact]
    public Task LiveBrowserSuspendsForTheSystemPickerButClosesDuringTheTransfer() =>
        RunShellAsync(412, 892, async (shell, view, window, _) =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var token = timeout.Token;
            await using var desktop = new FakeLumiDesktop
            {
                BrowserSocket = new(TaskCreationOptions.RunContinuationsAsynchronously),
                ProducedFileBytes = "file"u8.ToArray(),
                Snapshot = new RemoteSnapshot { IsConnected = true }
            };
            desktop.Capabilities.AddRange([RemoteProtocol.Capabilities.LiveBrowserV1, RemoteProtocol.Capabilities.ResumePingV1]);
            desktop.Start();
            await shell.Client.HelloAsync(desktop.BaseUrl, token);
            Assert.True((await shell.Client.PairAsync(desktop.BaseUrl, "123456", token)).Ok);
            await shell.Client.StartEventStreamAsync();
            await desktop.SubscriberConnected.WaitAsync(token);
            await SettleAsync(window, () => shell.Client.State == RemoteLinkState.Connected);
            shell.Chat.Reset(Guid.NewGuid(), "Picker");
            var status = new RemoteChatStatus { ChatId = shell.Chat.ChatId, HasBrowser = true };
            desktop.Transcript = new RemoteTranscript { ChatId = status.ChatId, Status = status };
            shell.Chat.ApplyStatus(status);
            shell.Chat.OpenLiveBrowserCommand.Execute(null);
            using var socket = await desktop.BrowserSocket.Task.WaitAsync(token);
            var viewer = Assert.IsType<LiveBrowserViewModel>(shell.Chat.LiveBrowser);
            var state = new RemoteBrowserState
                { TabId = "A", Tabs = [new("A", "Form")], Epoch = 1, Download = new(Guid.NewGuid(), "notes.txt", 4) };
            async Task Publish(RemoteBrowserState next)
            {
                await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(next, RemoteJsonContext.Default.RemoteBrowserState)
                    .AsMemory(), WebSocketMessageType.Text, true, token);
                await SettleAsync(window, () => viewer.State.Epoch == next.Epoch);
            }
            await Publish(state);
            await viewer.SaveFileAsync(async (_, _) =>
            {
                using var destination = await viewer.ChooseFileAsync(async () =>
                {
                    await shell.NotifyApplicationDeactivatedAsync();
                    return null;
                });
                Assert.Null(destination);
            });
            Assert.Same(viewer, shell.Chat.LiveBrowser);
            var resume = shell.NotifyApplicationActivatedAsync();
            await desktop.PushAsync(RemoteProtocol.Events.Ping, "{}");
            await resume.WaitAsync(token);
            Assert.Equal(state.Download, viewer.State.Download);

            var field = state with { Epoch = 2, Download = null, FileField = Guid.NewGuid() };
            await Publish(field);
            await viewer.PickFileAsync(() => throw new IOException("File unavailable"));
            await Publish(field with { Epoch = 3, FileField = null });
            Assert.False(string.IsNullOrEmpty(viewer.FileError));

            await Publish(field with { Epoch = 4 });
            var header = new byte[RemoteBrowser.FrameHeader];
            RemoteBrowser.WriteFrameHeader(header, 4, 1);
            await socket.SendAsync(header.AsMemory(), WebSocketMessageType.Binary, false, token);
            await socket.SendAsync(ReadAsset("avares://Lumi.Mobile/Assets/lumi-icon.png").AsMemory(),
                WebSocketMessageType.Binary, true, token);
            await SettleAsync(window, () => viewer.CanInteract);
            Assert.True(viewer.CanManageTabs);
            using var files = new TempFiles();
            var source = await window.StorageProvider.TryGetFileFromPathAsync(files.Write("upload.txt", "hello"u8.ToArray()));
            Assert.NotNull(source);
            desktop.HoldUpload = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var transfer = viewer.PickFileAsync(() => Task.FromResult<IStorageFile?>(source));
            try
            {
                await WaitUntilAsync(() => desktop.UploadedBytes is not null);
                Assert.False(transfer.IsCompleted);
                Assert.False(viewer.CanInteract);
                Assert.False(viewer.CanNavigate);
                Assert.False(Find<Button>(view, "BrowserTabsButton").IsEnabled);
                Assert.True(Find<Button>(view, "BrowserDismiss").IsEffectivelyEnabled);
                await shell.NotifyApplicationDeactivatedAsync();
                Assert.Null(shell.Chat.LiveBrowser);
            }
            finally
            {
                desktop.HoldUpload.TrySetResult();
                await transfer.WaitAsync(token);
            }
        });

    [Fact]
    public Task OnAPhoneTheFileCoversTheChatAndBackSlidesItAway() =>
        RunShellAsync(412, 892, async (shell, view, window, logs) =>
        {
            using var files = new TempFiles();
            var chat = Find<ContentControl>(view, "ChatIsland");
            var preview = Show(shell, files, "keyboard-gap-report.md", "# Keyboard gap\n\nFixed on **resume**."u8.ToArray());
            Assert.NotNull(chat.CacheMode);
            await preview.LoadAsync();
            await SettleAsync(window, () => !shell.IsFilePreviewMoving && preview.ShowMarkdown);

            Assert.Null(chat.CacheMode);
            Assert.True(shell.IsFilePreviewCoveringChat);
            var host = Find<Panel>(view, "FilePreviewHost");
            var conversation = Find<Border>(view, "ConversationFrame");
            var pane = Find<FilePreviewView>(view, "FilePreviewPane");
            var composerInput = Find<TextBox>(view, "PART_Input");
            Assert.True(host.IsVisible);
            Assert.Equal(2, Grid.GetColumn(host));
            Assert.Equal(conversation.Bounds, host.Bounds);
            Assert.Same(preview, pane.DataContext);
            // It lands where the chat is: alone on a phone, the whole pane, its content clear of the bars.
            var surface = Find<ContentControl>(view, "FilePreviewSurface");
            Assert.Equal(chat.Bounds.Size, surface.Bounds.Size);
            Assert.Equal(default, surface.CornerRadius);
            Assert.Equal(shell.ChatIslandPadding, surface.Padding);
            Assert.False(ChatDetailView.ShouldShowNativeComposerEditor(shell), "the native editor would draw over the file");
            Assert.True(NativeTextInputOverlay.GetVisiblePlacement(composerInput, window) is null,
                "the browser's native text overlay must step aside while the full-screen preview covers it");

            var back = Find<Button>(view, "PreviewBackButton");
            Assert.False(Find<Button>(view, "PreviewCloseButton").IsVisible);
            AssertTouchTarget(back, window);
            Assert.True(Find<Control>(view, "PreviewMarkdown").IsEffectivelyVisible);
            var actions = Find<Border>(view, "PreviewActions");
            Assert.True(actions.TranslatePoint(new Point(0, actions.Bounds.Height), window)!.Value.Y <= window.Height - 15);
            AssertTouchTarget(Find<Button>(view, "PreviewOpenButton"), window);

            Tap(window, back);
            Assert.False(shell.Chat.IsFilePreviewOpen);
            Assert.True(host.IsVisible, "the file slides away rather than vanishing");
            Assert.NotNull(chat.CacheMode);
            Assert.True(File.Exists(preview.LocalPath), "the sliding pane still shows its file");
            await SettleAsync(window, () => !host.IsVisible);
            Assert.Null(chat.CacheMode);
            Assert.False(File.Exists(preview.LocalPath));
            Assert.Null(pane.DataContext);
            Assert.True(NativeTextInputOverlay.GetVisiblePlacement(composerInput, window) is not null,
                "the composer overlay returns after the preview leaves");
            Assert.False(shell.IsDrawerOpen, "Back from a file returns to its chat");

            // A file opened while the last is still leaving takes over the same pane.
            var first = Show(shell, files, "first.md", "# First"u8.ToArray());
            await first.LoadAsync();
            await SettleAsync(window, () => !shell.IsFilePreviewMoving);
            Tap(window, back);
            var second = Show(shell, files, "second.txt", "Second"u8.ToArray());
            Assert.True(first.IsClosed);
            Assert.False(File.Exists(first.LocalPath));
            await second.LoadAsync();
            await SettleAsync(window, () => !shell.IsFilePreviewMoving && second.ShowText);
            Assert.True(host.IsVisible);
            Assert.Same(second, pane.DataContext);
            Assert.Equal(conversation.Bounds, host.Bounds);
            AssertNoBindingErrors(logs);
        }, retainCoveredPages: true);

#if DEBUG
    /// <summary>
    /// The diff of a step, or of a file a turn changed, opens where files do. It is read as it opens and sized for a finger,
    /// and there is no file to hand to another app.
    /// </summary>
    [Fact]
    public Task WhatChangedInAFileOpensWhereFilesDo() =>
        RunShellAsync(412, 892, async (shell, view, window, logs) =>
        {
            var asked = new List<FileDiffSource>();
            RemoteFileDiff? answer = null;
            shell.DesignPreviewDiff = source =>
            {
                asked.Add(source);
                return answer;
            };
            var turn = new RemoteTranscriptTurn
            {
                Id = "turn-0", HasWorkCards = true, IsSettled = true, FileChangeCount = 2, FileChangesId = "files-1",
                FileChanges =
                [
                    new() { Path = "src/Lumi/Views/a.cs", FileName = "a.cs", LinesAdded = 1, LinesRemoved = 1 },
                    new() { Path = "b.cs", FileName = "b.cs", LinesAdded = 1 }
                ],
                Items =
                [
                    new() { Id = "user", Kind = RemoteProtocol.ItemKinds.User, Text = "Fix it" },
                    new()
                    {
                        Id = "row", Kind = RemoteProtocol.ItemKinds.Activity,
                        Cards = [new() { Id = "edit", Kind = RemoteProtocol.WorkCardKinds.Step, Label = "Edited a.cs", Icon = "edit", EditedFile = "a.cs" }]
                    }
                ]
            };
            Apply(revision: 1);
            await SettleAsync(window);

            // The PC doesn't answer: the pane says so and asks again.
            Tap(window, Shown<Button>("TranscriptAction").Single());
            await SettleAsync(window, () => !shell.IsFilePreviewMoving && shell.Chat.FilePreview!.HasError);
            await SettleAsync(window);
            var pane = Find<FilePreviewView>(view, "FilePreviewPane");
            AssertShows(pane, "PreviewErrorState");
            Assert.Single(pane.GetVisualDescendants().OfType<Button>(), button => button.Classes.Contains("preview-state-action") && button.IsEffectivelyVisible);
            answer = new() { Path = "src/Lumi/Views/a.cs", UnifiedDiff = "@@ \n-old\n+new\n", IsTruncated = true };
            Tap(window, Find<Button>(pane, "PreviewRetryButton"));
            await SettleAsync(window);
            AssertShows(pane, "PreviewDiff");
            var diff = pane.GetVisualDescendants().OfType<StrataDiffView>().Single();
            Assert.Equal((true, "+1"), (diff.TouchMode, diff.GetVisualDescendants().OfType<TextBlock>().First(text => text.Name == "StatsText").Text![..2]));
            Assert.Equal("a.cs", Find<TextBlock>(pane, "PreviewTitle").Text);
            Assert.Equal("Modified · …/Lumi/Views", Find<TextBlock>(pane, "PreviewSubtitle").Text);
            Assert.False(Find<Control>(pane, "PreviewActionsBar").IsEffectivelyVisible);
            Assert.True(Find<Control>(pane, "PreviewLimitNotice").IsEffectivelyVisible);
            Assert.Equal([new("a.cs", "edit", null, 0), new("a.cs", "edit", null, 0)], asked);

            // One of the files the turn changed, by its place in the list.
            Tap(window, Find<Button>(pane, "PreviewBackButton"));
            await SettleAsync(window, () => !Find<Panel>(view, "FilePreviewHost").IsVisible);
            Tap(window, Shown<StrataThink>().Single(card => card.Label == "2 files changed").GetVisualDescendants().OfType<Border>().First(border => border.Name == "PART_Header"));
            await SettleAsync(window);
            Tap(window, Shown<Button>("TranscriptRow")[1]);
            await SettleAsync(window, () => !shell.IsFilePreviewMoving && shell.Chat.FilePreview?.ShownDiff is not null);
            Assert.Equal(new FileDiffSource("b.cs", "files-1", null, 1), asked[^1]);
            AssertNoBindingErrors(logs);

            // An older PC has none to send, so its files are only listed.
            shell.Chat.CloseFilePreviewCommand.Execute(null);
            turn.FileChangesId = null;
            turn.FileChanges = [.. turn.FileChanges];
            Apply(revision: 2);
            await SettleAsync(window, () => !Find<Panel>(view, "FilePreviewHost").IsVisible);
            Assert.All(Shown<Button>("TranscriptRow"), row => Assert.False(row.IsHitTestVisible));

            void Apply(long revision) => shell.Chat.ApplyTranscript(new RemoteTranscript
            {
                ChatId = shell.Chat.ChatId, Revision = revision, IsLatestWindow = true, Status = new() { ChatId = shell.Chat.ChatId }, Turns = [turn]
            });

            List<T> Shown<T>(string? name = null) where T : Control => Find<Control>(view, "Transcript").GetVisualDescendants().OfType<T>()
                .Where(control => (name is null || control.Name == name) && control.IsEffectivelyVisible).ToList();
        });
#endif

    [Fact]
    public Task HtmlPreviewKeepsWrappedActionFeedbackOutsideItsNativeSurface() =>
        RunViewAsync(async (view, window, logs) =>
        {
            var previousFactory = MobilePlatformServices.HtmlPreviewFactory;
            MobilePlatformServices.HtmlPreviewFactory = (_, _) => new Border();
            using var files = new TempFiles();
            var preview = Preview("report.html", Serve(files.Write("report.html", "<p>report</p>"u8.ToArray())));
            try
            {
                view.DataContext = preview;
                await preview.LoadAsync();
                await SettleAsync(window, () => preview.ShowHtml);

                var html = Find<ContentControl>(view, "PreviewPresenter");
                var actions = Find<StackPanel>(view, "PreviewActionsHost");
                var initialHeight = actions.Bounds.Height;
                Assert.True(html.IsEffectivelyVisible);

                preview.ActionMessage = string.Join(' ', Enumerable.Repeat(
                    "That file could not be shared.", 5));
                await SettleAsync(window, () => actions.Bounds.Height > initialHeight);

                var htmlBottom = html.TranslatePoint(new Point(0, html.Bounds.Height), window)!.Value.Y;
                var actionsTop = actions.TranslatePoint(default, window)!.Value.Y;
                Assert.True(html.Margin.Bottom >= actions.Bounds.Height + actions.Margin.Bottom + 7);
                Assert.True(htmlBottom < actionsTop,
                    $"Native HTML surface ends at {htmlBottom}, action feedback starts at {actionsTop}.");
                Assert.True(Find<Border>(view, "PreviewActionMessage").IsEffectivelyVisible);
                AssertNoBindingErrors(logs);
            }
            finally
            {
                preview.Close();
                MobilePlatformServices.HtmlPreviewFactory = previousFactory;
            }
        });

    [Theory]
    [InlineData(412, 892)]
    [InlineData(984, 1092)]
    public Task AFileIsBuiltOnlyOnceItsPaneHasLanded(double width, double height) =>
        RunShellAsync(width, height, async (shell, view, window, logs) =>
        {
            using var files = new TempFiles();
            var preview = Show(shell, files, "keyboard-gap-report.md", "# Keyboard gap\n\nFixed on **resume**."u8.ToArray());
            await preview.LoadAsync();
            Dispatcher.UIThread.RunJobs();
            // The file is on the phone already, yet the opening pane carries only its loading tile.
            Assert.True(shell.IsFilePreviewMoving);
            Assert.True(preview.IsSettling);
            var pane = Find<FilePreviewView>(view, "FilePreviewPane");
            Assert.True(Find<Control>(pane, "PreviewLoadingState").IsEffectivelyVisible);
            Assert.False(Find<Control>(pane, "PreviewMarkdownScroll").IsEffectivelyVisible);

            await SettleAsync(window, () => !shell.IsFilePreviewMoving && !shell.IsDrawerMoving);
            Assert.False(preview.IsSettling);
            await SettleAsync(window);
            AssertShows(pane, "PreviewMarkdownScroll");
            AssertNoBindingErrors(logs);
        });

    [Fact]
    public Task AnOpeningInterruptedByAFoldStillShowsTheFile() =>
        RunShellAsync(984, 1092, async (shell, view, window, logs) =>
        {
            using var files = new TempFiles();
            var preview = Show(shell, files, "report.md", "# Report"u8.ToArray());
            // The pane has begun to grow, and the file waits for it to land before it is built. (Asserted
            // before the file loads: how long a load takes against the pane's motion is not the point.)
            Assert.True(preview.IsSettling);
            var loading = preview.LoadAsync();

            // Folding shut while the pane grows lands it over the chat at once.
            window.Width = 412;
            window.Height = 960;
            await loading;
            await SettleAsync(window, () => shell.IsFilePreviewCoveringChat && !shell.IsFilePreviewMoving);
            Assert.False(preview.IsSettling);
            await SettleAsync(window);
            AssertShows(Find<FilePreviewView>(view, "FilePreviewPane"), "PreviewMarkdownScroll");

            // Another file replacing one that is still settling waits for the pane too.
            shell.Chat.CloseFilePreviewCommand.Execute(null);
            await SettleAsync(window, () => !Find<Panel>(view, "FilePreviewHost").IsVisible);
            var first = Show(shell, files, "first.md", "# First"u8.ToArray());
            await first.LoadAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.True(shell.IsFilePreviewMoving);
            Assert.True(first.IsSettling);
            var second = Show(shell, files, "second.md", "# Second"u8.ToArray());
            await second.LoadAsync();
            Dispatcher.UIThread.RunJobs();
            Assert.True(second.IsSettling);
            Assert.False(first.IsSettling);
            await SettleAsync(window, () => !shell.IsFilePreviewMoving);
            Assert.False(second.IsSettling);
            await SettleAsync(window);
            AssertShows(Find<FilePreviewView>(view, "FilePreviewPane"), "PreviewMarkdownScroll");
            AssertNoBindingErrors(logs);
        });

    [Theory]
    [InlineData(984, 1092, FoldPosture.Flat, 0, 0, 413)]
    [InlineData(884, 908, FoldPosture.BookVerticalHinge, 24, 430, 430)]
    [InlineData(984, 1092, FoldPosture.BookVerticalHinge, 0, 492, 492)]
    public Task OnTwoPanesTheChatMovesLeftAndTheFileOpensOnTheRight(
        double width, double height, FoldPosture posture, double hingeSize, double hingePosition, double chat) =>
        RunShellAsync(width, height, async (shell, view, window, logs) =>
        {
            Assert.True(shell.IsDrawerDocked);
            var conversation = Find<Border>(view, "ConversationFrame");
            var listEdge = X(conversation, window);
            Assert.True(listEdge > 300, "the chat list sits on the leading side before a file opens");

            using var files = new TempFiles();
            var preview = Show(shell, files, "fold-layout-metrics.csv", "Device,Width\nFold7,984\nPixel,412\n"u8.ToArray());
            Assert.Null(Find<ContentControl>(view, "ChatIsland").CacheMode);
            await preview.LoadAsync();
            await SettleAsync(window, () => !shell.IsFilePreviewMoving && !shell.IsDrawerMoving && preview.ShowCsv);

            var host = Find<Panel>(view, "FilePreviewHost");
            var pane = width - chat - hingeSize;
            Assert.True(shell.IsFilePreviewBeside);
            Assert.False(shell.IsDrawerDocked);
            Assert.Equal(4, Grid.GetColumn(host));
            Assert.Equal(0, X(conversation, window), 1);
            Assert.Equal(chat, conversation.Bounds.Width, 1);
            Assert.Equal(chat + hingeSize, X(host, window), 1);
            Assert.Equal(pane, host.Bounds.Width, 1);
            Assert.Equal(hingeSize, Find<Border>(view, "FilePreviewHingeGap").Bounds.Width, 1);
            Assert.True(ChatDetailView.ShouldShowNativeComposerEditor(shell), "the chat beside a file stays usable");

            var close = Find<Button>(view, "PreviewCloseButton");
            Assert.False(Find<Button>(view, "PreviewBackButton").IsVisible);
            AssertTouchTarget(close, window);
            Assert.True(X(close, window) + close.Bounds.Width <= width - 8, "✕ sits inside the floating card");
            // The file's header shares its line with the chat's beside it.
            var chatTitle = Find<Button>(view, "HeaderDetailsButton");
            Assert.Equal(chatTitle.TranslatePoint(new Point(0, chatTitle.Bounds.Height / 2), window)!.Value.Y,
                close.TranslatePoint(new Point(0, close.Bounds.Height / 2), window)!.Value.Y, 1);
            Assert.True(Find<DockPanel>(view, "PreviewCsvTable").IsEffectivelyVisible);

            Tap(window, close);
            Assert.False(shell.Chat.IsFilePreviewOpen);
            await SettleAsync(window, () => !host.IsVisible && !shell.IsFilePreviewMoving && !shell.IsDrawerMoving);
            Assert.True(shell.IsDrawerDocked, "the list returns to its place");
            Assert.Equal(listEdge, X(conversation, window), 1);
            Assert.False(File.Exists(preview.LocalPath));
            AssertNoBindingErrors(logs);
        }, posture, hingeSize, hingePosition, retainCoveredPages: true);

    [Fact]
    public Task FoldingShutKeepsTheFileInViewAndUnfoldingPutsItBack() =>
        RunShellAsync(984, 1092, async (shell, view, window, logs) =>
        {
            using var files = new TempFiles();
            var preview = Show(shell, files, "report.md", "# Report"u8.ToArray());
            await preview.LoadAsync();
            await SettleAsync(window, () => !shell.IsFilePreviewMoving && !shell.IsDrawerMoving && preview.ShowMarkdown);
            var host = Find<Panel>(view, "FilePreviewHost");
            var conversation = Find<Border>(view, "ConversationFrame");

            window.Width = 412;
            window.Height = 960;
            await SettleAsync(window, () => shell.IsFilePreviewCoveringChat && !shell.IsDrawerMoving);
            Assert.Equal(2, Grid.GetColumn(host));
            Assert.Equal(conversation.Bounds, host.Bounds);
            Assert.True(Find<Button>(view, "PreviewBackButton").IsVisible);
            Assert.False(shell.IsDrawerOpen);

            window.Width = 984;
            window.Height = 1092;
            await SettleAsync(window, () => shell.IsFilePreviewBeside && !shell.IsDrawerMoving);
            Assert.Equal(4, Grid.GetColumn(host));
            Assert.Equal(413, conversation.Bounds.Width, 1);
            Assert.Equal(571, host.Bounds.Width, 1);
            Assert.True(Find<Button>(view, "PreviewCloseButton").IsVisible);
            Assert.True(File.Exists(preview.LocalPath));
            AssertNoBindingErrors(logs);
        });

    /// <summary>A form's dates and longer choices open the app's own sheet from here too, over the whole app.</summary>
    [Theory]
    [InlineData("file", 412, 892)]
    [InlineData("file", 984, 1092)]
    [InlineData("plan", 412, 892)]
    public Task AFormInAFileOrAPlanOpensTheAppsPickers(string place, double width, double height) =>
        RunShellAsync(width, height, async (shell, view, window, logs) =>
        {
            const string form = """
                ```form
                {"id":"trip","title":"Trip","fields":[
                  {"id":"date","label":"Start date","type":"date","value":"2026-10-13"},
                  {"id":"pace","label":"Pace","type":"select","value":"Balanced","options":["Slow","Calm","Balanced","Busy","Fast","Any"]}]}
                ```
                """;
            using var files = new TempFiles();
            if (place == "file")
            {
                var preview = Show(shell, files, "trip.md", Encoding.UTF8.GetBytes(form));
                await preview.LoadAsync();
                await SettleAsync(window, () => !shell.IsFilePreviewMoving && !shell.IsDrawerMoving && preview.ShowMarkdown);
            }
            else
            {
                shell.Chat.PlanContent = form;
                shell.Chat.OpenPlanCommand.Execute(null);
            }

            StrataInteractiveBlock? Form() => view.GetVisualDescendants().OfType<StrataInteractiveBlock>().SingleOrDefault();
            StrataBottomSheet? Picker() => window.GetVisualDescendants().OfType<StrataBottomSheet>()
                .SingleOrDefault(sheet => sheet is { Name: "InteractionPicker", IsPresented: true });
            async Task<StrataBottomSheet> OpenAsync(string field)
            {
                Tap(window, await WaitForSheetButtonAsync(window, button => button.Name == field));
                await SettleAsync(window, () => Picker()?.GetVisualDescendants().OfType<Button>().Any(button => button.Bounds.Height > 0) == true);
                await SettleAsync(window);
                Assert.Equal(new Size(width, height), Picker()!.Bounds.Size);
                return Picker()!;
            }

            var days = (await OpenAsync("Field_date")).GetVisualDescendants().OfType<CalendarDayButton>().ToArray();
            Assert.Equal(42, days.Length);
            Assert.All(days, day => Assert.True(day.Bounds is { Height: >= 48, Width: >= 40 }, $"{day.Bounds.Size}"));
            Form()!.ClosePicker();
            await SettleAsync(window, () => Picker() is null);

            var options = (await OpenAsync("Field_pace")).GetVisualDescendants().OfType<Button>()
                .Where(button => button.Name?.StartsWith("PickerOption_", StringComparison.Ordinal) == true).ToArray();
            Assert.Equal(6, options.Length);
            Assert.All(options, option => Assert.Equal((Thickness)view.FindResource("Mobile.Sheet.ItemPadding")!, option.Padding));
            Assert.Equal("Balanced", AutomationProperties.GetName(Assert.Single(options, option => option.Classes.Contains("selected"))));
            AssertNoBindingErrors(logs);
        });

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────────

    private static RemoteAttachment Attachment(string fileName) => new()
    {
        FileName = fileName,
        Extension = Path.GetExtension(fileName),
        MessageId = Guid.NewGuid()
    };

    private static FilePreviewViewModel Preview(
        string fileName, Func<CancellationToken, Task<ProducedFileDownload>> download) =>
        new(Attachment(fileName), Guid.NewGuid(), download, new FakePdfRenderer(1) { Available = false });

    private static Func<CancellationToken, Task<ProducedFileDownload>> Serve(string path) =>
        _ => Task.FromResult(new ProducedFileDownload(path, null));

    /// <summary>Opens a file in the shell's preview as a tap on its chip would, served from a local copy.</summary>
    private static FilePreviewViewModel Show(MobileShellViewModel shell, TempFiles files, string name, byte[] content)
    {
        var path = files.Write(name, content);
        var preview = new FilePreviewViewModel(Attachment(name), shell.Chat.ChatId, Serve(path));
        var previous = shell.Chat.FilePreview;
        shell.Chat.FilePreview = preview;
        previous?.Close();
        return preview;
    }

    private static byte[] ReadAsset(string uri)
    {
        using var asset = AssetLoader.Open(new Uri(uri));
        using var copy = new MemoryStream();
        asset.CopyTo(copy);
        return copy.ToArray();
    }

    private static readonly string[] ContentStates =
    [
        "PreviewPresenter", "PreviewImage", "PreviewMarkdownScroll", "PreviewCodeScroll", "PreviewTextScroll",
        "PreviewCsvScroll", "PreviewPdfScroll", "PreviewLoadingState", "PreviewEmptyState", "PreviewErrorState",
        "PreviewUnsupportedState", "PreviewDiff", "PreviewOutline"
    ];

    /// <summary>Exactly one of the pane's states shows.</summary>
    private static void AssertShows(FilePreviewView view, string name)
    {
        foreach (var state in ContentStates)
            Assert.True(Find<Control>(view, state).IsEffectivelyVisible == (state == name), $"{state} visibility while showing {name}");
    }

    private static void AssertTouchTarget(Control control, Window window)
    {
        Assert.True(control.IsEffectivelyVisible, control.Name);
        Assert.True(control.Bounds.Width >= 48 && control.Bounds.Height >= 48,
            $"{control.Name} is {control.Bounds.Width}×{control.Bounds.Height}");
        var origin = control.TranslatePoint(default, window)!.Value;
        Assert.True(origin.X >= 0 && origin.Y >= 0
                    && origin.X + control.Bounds.Width <= window.Width + 0.5
                    && origin.Y + control.Bounds.Height <= window.Height + 0.5, $"{control.Name} at {origin}");
    }

    private static double X(Visual visual, Window window) => visual.TranslatePoint(default, window)!.Value.X;

    private static void AssertNoBindingErrors(BindingLogSink logs)
    {
        lock (logs.Messages)
            Assert.True(logs.Messages.Count == 0, string.Join(Environment.NewLine, logs.Messages.Distinct()));
    }

    private static T Find<T>(Visual root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);

    // The first layout can hit before the compositor starts moving the sheet. Require consecutive hits.
    private static async Task<Button> WaitForSheetButtonAsync(Window window, Func<Button, bool> match)
    {
        Button? button = null;
        var hits = 0;
        await SettleAsync(window, () =>
        {
            button = window.GetVisualDescendants().OfType<Button>().SingleOrDefault(match);
            hits = button is not null && TapCentre(window, button) is not null ? hits + 1 : 0;
            return hits >= 3;
        });
        return button!;
    }

    private static Point? TapCentre(Window window, Control control)
    {
        var centre = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
        return centre is { } point && window.InputHitTest(point) is Visual hit
            && hit.GetSelfAndVisualAncestors().Contains(control) ? point : null;
    }

    /// <summary>A real tap at the control's centre, so hit testing decides what receives it.</summary>
    private static void Tap(Window window, Control control)
    {
        var centre = TapCentre(window, control) ?? throw new Xunit.Sdk.XunitException($"{control.Name} is covered");
        window.MouseDown(centre, MouseButton.Left);
        window.MouseUp(centre, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var waited = 0; waited < 3000 && !condition(); waited += 10)
            await Task.Delay(10);
        Assert.True(condition());
    }

    /// <summary>Lets layout, render frames and timers run until the condition holds (or a short quiet spell).</summary>
    private static async Task SettleAsync(Window window, Func<bool>? until = null, int timeoutMs = 4000)
    {
        var clock = Stopwatch.StartNew();
        var frames = 0;
        while (clock.ElapsedMilliseconds < timeoutMs)
        {
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(16);
            if (until is null ? ++frames >= 10 : until())
                break;
        }

        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        if (until is not null)
            Assert.True(until(), "The preview did not settle in time.");
    }

    private static async Task RunViewAsync(Func<FilePreviewView, Window, BindingLogSink, Task> test)
    {
        using var session = HeadlessMobileSession.Start();
        ExceptionDispatchInfo? failure = null;
        await session.Dispatch(async () =>
        {
            var previousLogger = Logger.Sink;
            var view = new FilePreviewView();
            var logs = new BindingLogSink(source => source is Visual visual
                && (ReferenceEquals(visual, view) || visual.GetVisualAncestors().Contains(view)));
            var window = new Window { Width = 412, Height = 892, Content = view };
            try
            {
                Logger.Sink = logs;
                window.Show();
                await test(view, window, logs);
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                window.Close();
                Logger.Sink = previousLogger;
            }
        }, CancellationToken.None);
        failure?.Throw();
    }

    private static async Task RunShellAsync(
        double width,
        double height,
        Func<MobileShellViewModel, MobileShellView, Window, BindingLogSink, Task> test,
        FoldPosture posture = FoldPosture.Flat,
        double hingeSize = 0,
        double hingePosition = 0,
        bool desktopClient = false,
        bool retainCoveredPages = false)
    {
        using var session = HeadlessMobileSession.Start();
        ExceptionDispatchInfo? failure = null;
        await session.Dispatch(async () =>
        {
            var previousLogger = Logger.Sink;
            MobileShellViewModel? shell = null;
            Window? window = null;
            try
            {
                var client = desktopClient ? new LumiRemoteClient("computer", "Laptop") { IsDesktop = true } : null;
                shell = new MobileShellViewModel(client, store: session.NewStore(), post: action =>
                {
                    if (Dispatcher.UIThread.CheckAccess())
                        action();
                    else
                        Dispatcher.UIThread.Post(action);
                });
                shell.IsPaired = true;
                shell.IsConnected = true;
                shell.IsHostReady = true;
                shell.HostName = "Preview PC";
                shell.Chat.Reset(Guid.NewGuid(), "Fold layout check");
                var view = new MobileShellView(retainCoveredPages)
                {
                    DataContext = shell,
                    Posture = posture,
                    HingeSize = hingeSize,
                    HingePosition = hingePosition
                };
                var logs = new BindingLogSink(source => source is Visual visual
                    && visual.GetVisualAncestors().OfType<Control>().Any(control => control.Name is "FilePreviewHost" or "CommentsList"));
                Logger.Sink = logs;
                window = new Window { Width = width, Height = height, Content = view };
                window.Show();
                await SettleAsync(window);
                if (!shell.Layout.CanShowTwoPanes)
                {
                    // A newly paired phone opens on its chat list; reading the chat steps it aside.
                    shell.IsDrawerOpen = false;
                    await SettleAsync(window, () => !shell.IsDrawerMoving);
                }

                await test(shell, view, window, logs);
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                window?.Close();
                Logger.Sink = previousLogger;
                if (shell is not null)
                    await shell.DisposeAsync();
            }
        }, CancellationToken.None);
        failure?.Throw();
    }

    private sealed class TempFiles : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "lumi-file-preview-tests", Guid.NewGuid().ToString("N"));

        /// <summary>Writes a file under its own folder, so the same name can be written twice.</summary>
        public string Write(string name, byte[] content)
        {
            var folder = Path.Combine(_root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, name);
            File.WriteAllBytes(path, content);
            return path;
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_root))
                    Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private sealed class ShellScope : IAsyncDisposable
    {
        private readonly string _directory =
            Path.Combine(Path.GetTempPath(), "lumi-mobile-tests", Guid.NewGuid().ToString("n"));

        public ShellScope() =>
            Shell = new MobileShellViewModel(store: new MobileSettingsStore(_directory), post: action => action());

        public MobileShellViewModel Shell { get; }

        public MobileShellViewModel Paired(double width, double height)
        {
            Shell.IsPaired = true;
            Shell.UpdateLayout(width, height);
            return Shell;
        }

        public async ValueTask DisposeAsync()
        {
            await Shell.DisposeAsync();
            try
            {
                if (Directory.Exists(_directory))
                    Directory.Delete(_directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>The PC, as far as a preview is concerned: it hands over the files Lumi made.</summary>
    private sealed class PreviewSink(TempFiles files) : IRemoteCommandSink, IRemoteFilePreviewSink
    {
        public bool SupportsRepliesAndComments => true;

        public int Downloads { get; private set; }

        public Guid LastChatId { get; private set; }

        public Guid LastMessageId { get; private set; }

        public Task<ProducedFileDownload> DownloadPreviewFileAsync(
            Guid chatId, RemoteAttachment file, CancellationToken cancellationToken)
        {
            Downloads++;
            LastChatId = chatId;
            LastMessageId = file.MessageId!.Value;
            return Task.FromResult(new ProducedFileDownload(files.Write(file.FileName, "# Report"u8.ToArray()), null));
        }

        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command) =>
            Task.FromResult(new RemoteCommandResult { Ok = true });

        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) =>
            throw new NotSupportedException();
    }

    private sealed class FakePdfRenderer(int pages) : IPdfPreviewRenderer
    {
        public bool Available { get; init; } = true;

        public bool IsAvailable => Available;

        public FakePdfDocument? Document { get; private set; }

        public Task<IPdfPreviewDocument> OpenAsync(string path, CancellationToken cancellationToken)
        {
            Document = new FakePdfDocument(pages);
            return Task.FromResult<IPdfPreviewDocument>(Document);
        }
    }

    /// <summary>A host's player that fails when the test says so, as a browser does with a file it can't decode.</summary>
    private sealed class FakeMediaPlayer(bool canPlay) : IMediaPreviewPlayer
    {
        private Action? _failed;

        public List<(string Path, string FileName)> Created { get; } = [];

        public bool CanPlay(string fileName) => canPlay;

        public Control Create(string path, string fileName, Action failed)
        {
            Created.Add((path, fileName));
            _failed = failed;
            return new TextBlock { Text = "Playing " + fileName };
        }

        public void Fail() => (_failed ?? throw new InvalidOperationException("Nothing is playing."))();
    }

    /// <summary>A platform that opens the file in another app only when the test says it has.</summary>
    private sealed class HeldOpener : IProducedFileOpener
    {
        private readonly TaskCompletionSource<bool> _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string? Path { get; private set; }

        public Task<bool> TryOpenAsync(string downloadedPath, string displayName, CancellationToken cancellationToken)
        {
            Path = downloadedPath;
            return _opened.Task;
        }

        public void Finish() => _opened.SetResult(true);
    }

    private sealed class FakePdfDocument(int pages) : IPdfPreviewDocument
    {
        public int PageCount => Math.Min(pages, PdfPreviewLimits.MaxPages);

        public int TotalPageCount => pages;

        public List<(int Page, int Width)> Renders { get; } = [];

        public bool IsDisposed { get; private set; }

        public Size GetPageSize(int pageIndex) => new(595, 842);

        public Task<Bitmap> RenderPageAsync(int pageIndex, int pixelWidth, CancellationToken cancellationToken)
        {
            Renders.Add((pageIndex, pixelWidth));
            return Task.FromResult<Bitmap>(new WriteableBitmap(
                new PixelSize(pixelWidth, (int)Math.Round(pixelWidth * 842d / 595)),
                new Vector(96, 96),
                PixelFormat.Bgra8888,
                AlphaFormat.Premul));
        }

        public void Dispose() => IsDisposed = true;
    }

    /// <summary>Binding warnings raised by the preview's own controls.</summary>
    private sealed class BindingLogSink(Func<object?, bool> isPreview) : ILogSink
    {
        public List<string> Messages { get; } = [];

        public bool IsEnabled(LogEventLevel level, string area) =>
            area == LogArea.Binding && level >= LogEventLevel.Warning;

        public void Log(LogEventLevel level, string area, object? source, string messageTemplate) =>
            Record(level, area, source, messageTemplate);

        public void Log(LogEventLevel level, string area, object? source, string messageTemplate,
            params object?[] propertyValues) =>
            Record(level, area, source, messageTemplate + " " + string.Join(" ", propertyValues));

        private void Record(LogEventLevel level, string area, object? source, string message)
        {
            if (!IsEnabled(level, area) || !Dispatcher.UIThread.CheckAccess() || !isPreview(source))
                return;
            lock (Messages)
                Messages.Add($"{source?.GetType().Name}: {message}");
        }
    }
}
