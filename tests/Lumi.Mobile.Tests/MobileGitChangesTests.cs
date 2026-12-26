using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;
using System.Runtime.ExceptionServices;
using Avalonia.Controls;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Logging;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Mobile.Views;
using Lumi.Services;
using Lumi.UI;
using Lumi.ViewModels;
using Lumi.Views.Controls;
using StrataTheme.Controls;
using Xunit;
using System.Reflection;

namespace Lumi.Mobile.Tests;

[Collection("Headless mobile UI")]
public sealed class MobileGitChangesTests
{
    [Fact]
    public async Task ThePageListsWhatChangedAsTheDesktopDoes()
    {
        var (_, review) = await OpenAsync(new GitSink
        {
            ListResponse = Task.FromResult<RemoteGitChanges?>(new()
            {
                ScopeId = "scope", ScopeLabel = "Lumi · Project checkout · Lumi", Root = @"E:\Git\Lumi", Branch = "main", IsRepository = true,
                Files =
                [
                    new() { Path = "src/App/Main.cs", Kind = "Modified", LinesAdded = 12, LinesRemoved = 3 },
                    new() { Path = "src/App/New.cs", Kind = "Untracked", LinesAdded = 7, LinesRemoved = 0 },
                    new() { Path = "both.cs", Kind = "Conflicted", LinesAdded = 1, LinesRemoved = 1 },
                    new() { Path = "logo.png", Kind = "Modified", IsBinary = true },
                    new() { Path = "Strata", Kind = "Submodule", Submodule = "Strata" },
                    new() { Path = "Strata/src/Dialog.cs", Kind = "Added", LinesAdded = 5, LinesRemoved = 0, Submodule = "Strata" },
                ]
            })
        });

        var changes = review.Changes!;
        Assert.Equal("Git changes", review.Title);
        Assert.Equal("main", review.Subtitle);
        Assert.Equal(("Lumi", "main", "6 files changed", "+25", "−4"),
            (changes.RootName, changes.BranchLabel, changes.TotalFilesLabel, changes.TotalAddedLabel, changes.TotalRemovedLabel));
        Assert.Equal(["2 added", "3 modified", "1 submodule"], changes.KindFilters.Select(kind => kind.Label));
        Assert.Equal(["Lumi", "src/App", "Main.cs", "New.cs", "both.cs", "logo.png", "Strata", "src", "Dialog.cs", "Strata"],
            changes.Rows.Select(row => row switch
            {
                GitChangeSourceGroup source => source.Name,
                GitChangeFolderNode folder => folder.Name,
                _ => ((GitFileChangeViewModel)row).FileName
            }));
        Assert.Contains("Conflicted", changes.FindFile("both.cs")!.InlineNote);

        await review.OpenAsync(changes.FindFile("Strata/src/Dialog.cs")!);
        Assert.Equal(("Dialog.cs", "Git changes · Strata · 5 of 6"), (review.Title, review.Subtitle));
    }

    [Fact]
    public async Task APcThatTellsNoFolderOrBranch_StillShowsOneTreeUnderWhereTheChatWorks()
    {
        var (_, review) = await OpenAsync(new GitSink { Files = [new() { Path = "Strata/src/Dialog.cs", Kind = "Modified" }, new() { Path = "legacy.cs" }] });

        Assert.Equal("Project · Chat worktree", review.Subtitle);
        Assert.Equal("Project · Chat worktree", review.Changes!.RootName);
        Assert.False(review.Changes.HasMultipleSources);
        Assert.False(review.Changes.HasTotalStats);
        Assert.True(review.Changes.FindFile("legacy.cs") is { AddedCell: "", RemovedCell: "", Kind: GitChangeKind.Modified });
    }

    [Fact]
    public async Task ANewChatShowsItsProjectsChanges_AndWithoutAProjectThereIsNothingToOpen()
    {
        var sink = new GitSink();
        var vm = new MobileChatViewModel(sink);
        await vm.OpenGitChangesCommand.ExecuteAsync(null);
        Assert.False(vm.IsGitChangesOpen);

        var project = Guid.NewGuid();
        vm.ProjectValue = project.ToString();
        await vm.OpenGitChangesCommand.ExecuteAsync(null);
        Assert.Equal([project], sink.Projects);
        Assert.Single(vm.GitReview!.Changes!.Rows);

        // Another project has changes of its own.
        var other = Guid.NewGuid();
        vm.ProjectValue = other.ToString();
        Assert.False(vm.IsGitChangesOpen);
        await vm.OpenGitChangesCommand.ExecuteAsync(null);
        Assert.Equal([project, other], sink.Projects);
    }

    [Fact]
    public async Task ThePageOpensFilesGoesBackAndCloses_WithoutBindingWarnings()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            var previousLogger = Logger.Sink;
            var logs = new BindingLogSink();
            Window? window = null;
            try
            {
                Logger.Sink = logs;
                var vm = new MobileChatViewModel(new GitSink());
                vm.Reset(Guid.NewGuid(), "Git chat");
                var view = new GitChangesView();
                window = new Window { Width = 412, Height = 892, Content = view };
                window.Show();
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    await vm.OpenGitChangesCommand.ExecuteAsync(null);
                    view.DataContext = vm.GitReview;
                    Dispatcher.UIThread.RunJobs();
                    var title = view.FindControl<TextBlock>("GitTitle")!;
                    Assert.Equal("Git changes", title.Text);
                    Assert.True(view.FindControl<ContentControl>("GitListPane")!.IsVisible);
                    Row(view, "file.cs").Command!.Execute(null);
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal("file.cs", title.Text);
                    Assert.True(view.FindControl<StrataDiffView>("GitSharedDiff")!.IsEffectivelyVisible);
                    Assert.False(view.FindControl<ContentControl>("GitListPane")!.IsVisible);
                    view.FindControl<Button>("GitBackButton")!.Command!.Execute(null);
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal("Git changes", title.Text);
                    view.FindControl<Button>("GitBackButton")!.Command!.Execute(null);
                    Assert.False(vm.IsGitChangesOpen);
                    view.DataContext = null;
                    Dispatcher.UIThread.RunJobs();
                }
                Assert.Empty(logs.Messages);
            }
            finally
            {
                window?.Close();
                Logger.Sink = previousLogger;
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PreviousAndNextFollowTheTree_AndAFilterBesideTheFile()
    {
        var (vm, review) = await OpenAsync(new GitSink { Files = MultipleFiles() });
        Assert.False(review.PreviousFileCommand.CanExecute(null));
        Assert.False(review.NextFileCommand.CanExecute(null));
        Assert.False(review.ShowsSteps);

        await review.OpenAsync(review.Changes!.FindFile("first.cs")!);
        Assert.Equal("Git changes · 1 of 3", review.Subtitle);
        Assert.False(review.PreviousFileCommand.CanExecute(null));
        await review.NextFileCommand.ExecuteAsync(null);
        Assert.Equal(("image.png", true), (review.File!.RelativePath, review.File.IsSelected));
        await review.NextFileCommand.ExecuteAsync(null);
        Assert.Equal(("renamed.cs", "Git changes · 3 of 3"), (review.Title, review.Subtitle));
        Assert.False(review.NextFileCommand.CanExecute(null));

        // Wide, the list stays beside the file, and what it hides is not stepped through.
        review.IsWide = true;
        review.Changes.FilterText = ".cs";
        Assert.Equal("Git changes · 2 of 2", review.Subtitle);
        await review.PreviousFileCommand.ExecuteAsync(null);
        Assert.Equal("first.cs", review.Title);

        Assert.True(vm.DismissTopmostSheet());
        Assert.False(review.IsFileOpen);
        Assert.True(vm.IsGitChangesOpen);
        Assert.True(vm.DismissTopmostSheet());
        Assert.False(vm.IsGitChangesOpen);
    }

    [Fact]
    public async Task NextFileWhileLoading_CancelsAndDiscardsPreviousFileResult()
    {
        var stale = new TaskCompletionSource<RemoteGitDiff?>();
        var sink = new GitSink
        {
            Files = MultipleFiles(),
            DiffFactory = (chatId, scope, path) => path == "first.cs"
                ? stale.Task
                : Task.FromResult<RemoteGitDiff?>(new()
                {
                    ChatId = chatId, ScopeId = scope, Path = path, UnifiedDiff = "+latest file"
                })
        };
        var (_, review) = await OpenAsync(sink);
        var first = review.OpenAsync(review.Changes!.FindFile("first.cs")!);
        var firstToken = sink.LastToken;
        Assert.True(review.IsLoading);
        await review.NextFileCommand.ExecuteAsync(null);
        Assert.True(firstToken.IsCancellationRequested);
        Assert.Equal("image.png", review.Title);
        Assert.Equal("+latest file", review.DiffText);
        stale.SetException(new IOException("old file failure"));
        await first;
        Assert.Null(review.Error);
        Assert.Equal("+latest file", review.DiffText);
        Assert.False(review.IsLoading);
    }

    [Fact]
    public async Task WhatThePcAddsStandsOverTheListOrTheDiff_OrInTheirPlace()
    {
        var sink = new GitSink { Files = MultipleFiles() };
        sink.ListResponse = Task.FromResult<RemoteGitChanges?>(new()
        {
            ScopeId = "scope", IsRepository = true, IsTruncated = true, Files = [.. sink.Files], Message = "Only the first files are listed."
        });
        var (_, review) = await OpenAsync(sink);
        Assert.True(review.ShowsNote);
        Assert.Equal("Only the first files are listed.", review.Message);

        sink.DiffFactory = (chatId, scope, path) => Task.FromResult<RemoteGitDiff?>(new()
        {
            ChatId = chatId, ScopeId = scope, Path = path, Message = "Binary file: no text diff."
        });
        await review.OpenAsync(review.Changes!.FindFile("image.png")!);
        Assert.True(review.ShowsNoDiff);
        Assert.False(review.ShowsNote);
        Assert.Equal("Binary file: no text diff.", review.NoDiffText);

        sink.DiffFactory = (_, _, _) => Task.FromException<RemoteGitDiff?>(new IOException("Try again"));
        await review.RetryCommand.ExecuteAsync(null);
        Assert.Equal("Try again", review.Error);
        Assert.False(review.ShowsNoDiff);

        sink.DiffFactory = (chatId, scope, path) => Task.FromResult<RemoteGitDiff?>(new()
        {
            ChatId = chatId, ScopeId = scope, Path = path, UnifiedDiff = "+bounded", IsTruncated = true
        });
        await review.RetryCommand.ExecuteAsync(null);
        Assert.Null(review.Error);
        Assert.True(review.HasDiff && review.ShowsNote);
        Assert.Contains("truncated", review.Message);
        Assert.Equal("image.png", review.Title);

        review.Back();
        Assert.Equal("Only the first files are listed.", review.Message);
    }

    [Theory]
    [InlineData(400, 800, false)]
    [InlineData(800, 900, true)]
    [InlineData(600, 320, false)]
    public async Task ThePageFitsAPhone_WithTargetsAFingerFinds(double width, double height, bool wide)
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            var vm = new MobileChatViewModel(new GitSink { Files = MultipleFiles() });
            vm.Reset(Guid.NewGuid(), "A chat");
            await vm.OpenGitChangesCommand.ExecuteAsync(null);
            var review = vm.GitReview!;
            var view = new GitChangesView { DataContext = review };
            var window = new Window { Width = width, Height = height, Content = view };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(wide, review.IsWide);
                foreach (var row in view.GetVisualDescendants().OfType<Button>().Where(button => button.Classes.Contains("gc-row")))
                    Assert.Equal(48, row.Bounds.Height);
                AssertTargets("GitBackButton", "GitRefreshButton");
                Assert.False(view.FindControl<Button>("GitCloseButton")!.IsVisible);

                await review.OpenAsync(review.Changes!.FindFile("image.png")!);
                Dispatcher.UIThread.RunJobs();
                AssertTargets("GitBackButton", "GitPreviousFileButton", "GitNextFileButton");
                Assert.Equal(wide, view.FindControl<ContentControl>("GitListPane")!.IsVisible);
                var diff = view.FindControl<StrataDiffView>("GitSharedDiff")!;
                Assert.True(diff.IsEffectivelyVisible);
                Assert.True(diff.Bounds.Height >= height - 90, $"The diff only has {diff.Bounds.Height}px at {width}×{height}.");
                Assert.Equal((review.DiffText, "image.png"), (diff.UnifiedDiffText, diff.FilePath));
                Assert.True(diff.TouchMode);
                Assert.Equal(14, diff.CodeFontSize);
                if (wide)
                {
                    window.Width = 400;
                    Dispatcher.UIThread.RunJobs();
                    Assert.False(view.FindControl<ContentControl>("GitListPane")!.IsVisible);
                    window.Width = width;
                    Dispatcher.UIThread.RunJobs();
                    Assert.True(view.FindControl<ContentControl>("GitListPane")!.IsVisible);
                    Assert.Equal("image.png", review.Title);
                }
                view.FindControl<Button>("GitBackButton")!.Command!.Execute(null);
                Dispatcher.UIThread.RunJobs();
                Assert.True(view.FindControl<ContentControl>("GitListPane")!.IsVisible);
                Assert.Equal(wide, view.FindControl<StackPanel>("GitPick")!.IsVisible);
                Assert.Equal(!wide, review.Changes!.FindFile("image.png")!.IsSelected);
            }
            finally { window.Close(); }

            void AssertTargets(params string[] names)
            {
                foreach (var name in names)
                {
                    var button = view.FindControl<Button>(name)!;
                    var origin = button.TranslatePoint(default, view)!.Value;
                    Assert.True(button.IsEffectivelyVisible && button.Bounds.Width >= 48 && button.Bounds.Height >= 48, name);
                    Assert.True(origin.X >= 0 && origin.Y >= 0 && origin.X + button.Bounds.Width <= width && origin.Y + button.Bounds.Height <= height, name);
                }
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(400, false)]
    [InlineData(1100, true)]
    public async Task TheChangesOpenWhereAFileDoes_AndKeepWhatTheyShowUntilTheyAreGone(double width, bool beside)
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            await using var shell = new MobileShellViewModel(store: session.NewStore(), post: action =>
            {
                if (Dispatcher.UIThread.CheckAccess())
                    action();
                else
                    Dispatcher.UIThread.Post(action);
            });
            shell.IsPaired = true;
            shell.Chat.Reset(Guid.NewGuid(), "Git chat");
            shell.IsDrawerOpen = false;
            typeof(MobileChatViewModel).GetField("_sink", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(shell.Chat, new GitSink { Files = MultipleFiles() });
            var view = new MobileShellView { DataContext = shell };
            var window = new Window { Width = width, Height = 800, Content = view };
            try
            {
                window.Show();
                await SettleAsync(() => true);
                shell.SafeArea = new Thickness(11, 23, 17, 31);
                await shell.Chat.OpenGitChangesCommand.ExecuteAsync(null);
                var review = shell.Chat.GitReview!;
                Assert.True(shell.IsFilePreviewMoving);
                Assert.False(review.ShowsList);
                await SettleAsync(() => !shell.IsFilePreviewMoving);

                var pane = view.FindControl<GitChangesView>("GitChangesPane")!;
                Assert.True(review.ShowsList && pane.IsEffectivelyVisible);
                Assert.Equal((beside, !beside), (shell.IsFilePreviewBeside, shell.IsFilePreviewCoveringChat));
                Assert.Equal((beside, !beside), (pane.FindControl<Button>("GitCloseButton")!.IsVisible, pane.FindControl<Button>("GitBackButton")!.IsVisible));
                Assert.Equal(beside, ChatDetailView.ShouldShowNativeComposerEditor(shell));
                var at = pane.TranslatePoint(default, window)!.Value;
                Assert.True(at.Y >= 23 && at.X + pane.Bounds.Width <= width - 17 + 0.5 && at.Y + pane.Bounds.Height <= 800);
                if (beside)
                    Assert.True(at.X >= MobileShellViewModel.MinimumChatBesidePreview);

                shell.Chat.CloseGitChangesCommand.Execute(null);
                Assert.False(shell.Chat.IsGitChangesOpen);
                Assert.True(pane.IsVisible && ReferenceEquals(review, pane.DataContext) && review.ShowsList);
                await SettleAsync(() => !shell.IsFilePreviewMoving);
                Assert.Null(pane.DataContext);
                Assert.False(view.FindControl<Panel>("FilePreviewHost")!.IsVisible);
                Assert.True(ChatDetailView.ShouldShowNativeComposerEditor(shell));

                // With the system's animations off it is there at once.
                UIMotion.SetIsOff(window, true);
                await shell.Chat.OpenGitChangesCommand.ExecuteAsync(null);
                Assert.Equal((false, true), (shell.IsFilePreviewMoving, shell.Chat.GitReview!.ShowsList));
            }
            finally { window.Close(); }

            async Task SettleAsync(Func<bool> settled)
            {
                var deadline = DateTime.UtcNow.AddSeconds(5);
                do
                {
                    Dispatcher.UIThread.RunJobs();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    await Task.Delay(15);
                } while (!settled() && DateTime.UtcNow < deadline);
                Dispatcher.UIThread.RunJobs();
                Assert.True(settled());
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(1000)]
    public async Task LongFileListAndDiffConsumeTouchPansIncludingBoundaryDrift(double width)
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            var sink = new GitSink
            {
                Files = Enumerable.Range(0, 100).Select(index => new RemoteGitFile
                {
                    Path = $"File{index:000}.cs", Kind = "Modified", Status = " M"
                }).ToArray(),
                DiffFactory = (chatId, scope, path) => Task.FromResult<RemoteGitDiff?>(new()
                {
                    ChatId = chatId, ScopeId = scope, Path = path,
                    UnifiedDiff = "@@ -0,0 +1,150 @@\n" + string.Join('\n',
                        Enumerable.Range(0, 150).Select(index => $"+// Line {index} " + new string('x', 150)))
                })
            };
            var (_, review) = await OpenAsync(sink);
            var view = new GitChangesView { DataContext = review };
            var window = new Window { Width = width, Height = 800, Content = view };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var listScroll = view.GetVisualDescendants().OfType<GitChangeList>().Single().FindControl<ScrollViewer>("GitChangesScroller")!;
                Assert.True(listScroll.Extent.Height > listScroll.Viewport.Height);
                await PanAsync(listScroll, new Vector(4, -200));
                Assert.True(listScroll.Offset.Y >= 180);
                Assert.Null(review.File);

                await review.OpenAsync(review.Changes!.FindFile("File000.cs")!);
                var diff = view.FindControl<StrataDiffView>("GitSharedDiff")!;
                var scroll = diff.FindControl<ScrollViewer>("DiffScroller")!;
                var deadline = DateTime.UtcNow.AddSeconds(5);
                do
                {
                    await Task.Delay(15);
                    Dispatcher.UIThread.RunJobs();
                } while ((diff.IsRendering || scroll.Extent.Height <= scroll.Viewport.Height)
                         && DateTime.UtcNow < deadline);
                Assert.False(diff.IsRendering);
                Assert.True(scroll.Extent.Height > scroll.Viewport.Height);
                Assert.True(scroll.Extent.Width > scroll.Viewport.Width);
                // Real finger motion is not perfectly horizontal. A vertical edge must not
                // block a horizontal pan because the finger drifts a few pixels outward.
                await PanAsync(scroll, new Vector(-160, 6));
                Assert.True(scroll.Offset.X >= 140,
                    $"Horizontal pan at the top edge was blocked: {scroll.Offset}.");
                await PanAsync(scroll, new Vector(4, -250));
                Assert.True(scroll.Offset.Y >= 230);
                scroll.Offset = new Vector(scroll.Offset.X, scroll.Extent.Height - scroll.Viewport.Height);
                Dispatcher.UIThread.RunJobs();
                var previousX = scroll.Offset.X;
                await PanAsync(scroll, new Vector(-160, -6));
                Assert.True(scroll.Offset.X >= previousX + 140,
                    $"Horizontal pan at the bottom edge was blocked: {scroll.Offset}.");

                scroll.Offset = default;
                Assert.True(scroll.Focus(NavigationMethod.Tab));
                window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.None, null);
                window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.None, null);
                Assert.True(scroll.Offset.X > 0);
                Assert.True(scroll.Offset.Y > 0);
                window.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.None, null);
                window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.None, null);
                Assert.Equal(default, scroll.Offset);
                Assert.Equal("File000.cs", review.Title);
                window.KeyPress(Key.Down, RawInputModifiers.Alt, PhysicalKey.None, null);
                Assert.Equal("File001.cs", review.Title);
            }
            finally { window.Close(); }

            async Task PanAsync(ScrollViewer scroll, Vector movement)
            {
                await ElementComposition.GetElementVisual(scroll)!.Compositor.RequestCommitAsync();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                var start = scroll.TranslatePoint(new Point(scroll.Bounds.Width / 2, scroll.Bounds.Height / 2), window)!.Value;
                var hit = Assert.IsAssignableFrom<Control>(window.InputHitTest(start));
                Assert.True(ReferenceEquals(hit, scroll) || hit.GetVisualAncestors().Contains(scroll));
                // Invoke the same raw input callback as the platform; raising ScrollGesture
                // directly skips the recognizer and cannot detect a blocked finger gesture.
                using var touch = (TouchDevice)Activator.CreateInstance(typeof(TouchDevice), nonPublic: true)!;
                var input = (Action<RawInputEventArgs>)typeof(ITopLevelImpl).GetProperty("Input")!
                    .GetValue(window.PlatformImpl)!;
                var inputRoot = typeof(TopLevel).GetProperty("InputRoot",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(window)!;
                Send(RawPointerEventType.TouchBegin, start, 1000);
                for (var step = 1; step <= 12; step++)
                {
                    Send(RawPointerEventType.TouchUpdate, start + movement * (step / 12d), (ulong)(1000 + 20 * step));
                    Dispatcher.UIThread.RunJobs();
                }
                Send(RawPointerEventType.TouchEnd, start + movement, 1600);
                Dispatcher.UIThread.RunJobs();

                void Send(RawPointerEventType type, Point point, ulong timestamp) =>
                    input((RawInputEventArgs)Activator.CreateInstance(
                        typeof(RawTouchEventArgs), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                        binder: null, [touch, timestamp, inputRoot, type, point, RawInputModifiers.None, 1L], culture: null)!);
            }
        }, CancellationToken.None);
    }

    private static IReadOnlyList<RemoteGitFile> MultipleFiles() =>
    [
        new() { Path = "first.cs", Kind = "Modified", Status = " M" },
        new() { Path = "renamed.cs", Kind = "Renamed", Status = "R " },
        new() { Path = "image.png", Kind = "Added", Status = "A " }
    ];

    private static async Task<(MobileChatViewModel Chat, GitReviewViewModel Review)> OpenAsync(GitSink sink)
    {
        var chat = new MobileChatViewModel(sink);
        chat.Reset(Guid.NewGuid(), "Git chat");
        if (sink.ListResponse is { IsCompletedSuccessfully: true, Result: { } answer })
            answer.ChatId = chat.ChatId;
        await chat.OpenGitChangesCommand.ExecuteAsync(null);
        return (chat, chat.GitReview!);
    }

    private static Button Row(GitChangesView view, string name) => view.GetVisualDescendants().OfType<Button>()
        .Single(button => button.Classes.Contains("gc-row") && button.DataContext is GitFileChangeViewModel file && file.FileName == name);

    [Fact]
    public async Task OlderPairedDesktop_WithoutGitCapability_DoesNotRequestNewRoutes()
    {
        using var handler = new RejectRequestsHandler();
        await using var client = new LumiRemoteClient("test", "Phone", handler);
        client.Configure("http://127.0.0.1:47653", "fixture-token");
        client.MarkProtocolCompatibleForTests();
        Assert.False(client.SupportsGitChanges);
        Assert.Null(await client.GetGitChangesAsync(Guid.NewGuid(), null, CancellationToken.None));
        Assert.Null(await client.GetGitDiffAsync(Guid.NewGuid(), null, "scope", "file", CancellationToken.None));
        Assert.Equal(0, handler.Calls);
        Assert.True(RemoteProtocol.HasRequiredCapabilities([RemoteProtocol.Capabilities.ScopedEventsV1]));
    }

    [Fact]
    public async Task SwitchingChat_CancelsListAndDiscardsLateResultsEvenWhenReturningToSameChat()
    {
        var pending = new TaskCompletionSource<RemoteGitChanges?>();
        var sink = new GitSink { ListResponse = pending.Task };
        var vm = new MobileChatViewModel(sink);
        var original = Guid.NewGuid();
        vm.Reset(original, "Original");
        var loading = vm.OpenGitChangesCommand.ExecuteAsync(null);
        var review = vm.GitReview!;
        var token = sink.LastToken;
        Assert.True(review.IsLoading && review.ShowsReading);
        vm.Reset(Guid.NewGuid(), "Other");
        vm.Reset(original, "Original");
        Assert.True(token.IsCancellationRequested);
        pending.SetResult(new RemoteGitChanges { ChatId = original, Files = [new() { Path = "secret.txt" }] });
        await loading;
        Assert.False(vm.IsGitChangesOpen);
        Assert.Null(review.Changes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackOrHostReset_DiscardsLateDiffAndErrors(bool fail)
    {
        var pending = new TaskCompletionSource<RemoteGitDiff?>();
        var sink = new GitSink { DiffResponse = pending.Task };
        var (vm, review) = await OpenAsync(sink);
        var loading = review.OpenAsync(review.Changes!.FindFile("file.cs")!);
        var token = sink.LastToken;
        if (fail)
            vm.ResetHostState();
        else
            review.Back();
        Assert.True(token.IsCancellationRequested);
        if (fail)
            pending.SetException(new IOException("old failure"));
        else
            pending.SetResult(new RemoteGitDiff { UnifiedDiff = "old private code" });
        await loading;
        Assert.Empty(review.DiffText);
        Assert.Null(review.Error);
        Assert.Equal(!fail, vm.IsGitChangesOpen);
    }

    [Fact]
    public async Task UnsupportedEmptyAndErrors_AreReadableAndDoNotIssueCommands()
    {
        var sink = new GitSink { SupportsGitChanges = false };
        var (vm, review) = await OpenAsync(sink);
        Assert.True(review.ShowsNothing);
        Assert.Contains("Update Lumi", review.NothingText);
        sink.SupportsGitChanges = true;
        sink.ListResponse = Task.FromResult<RemoteGitChanges?>(new()
        {
            ChatId = vm.ChatId, Message = "Not a repository", IsRepository = false
        });
        await review.RefreshCommand.ExecuteAsync(null);
        Assert.Null(review.Changes);
        Assert.Equal("Not a repository", review.NothingText);
        sink.ListResponse = Task.FromException<RemoteGitChanges?>(new IOException("Git unavailable"));
        await review.RefreshCommand.ExecuteAsync(null);
        Assert.Equal("Git unavailable", review.Error);
        Assert.False(review.IsLoading || review.ShowsNothing);
        Assert.Empty(sink.Commands);
    }

    private sealed class RejectRequestsHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("No request should be sent to the older desktop.");
        }
    }

    private sealed class BindingLogSink : ILogSink
    {
        public List<string> Messages { get; } = [];
        public bool IsEnabled(LogEventLevel level, string area) =>
            area == LogArea.Binding && level >= LogEventLevel.Warning;
        public void Log(LogEventLevel level, string area, object? source, string messageTemplate)
        {
            if (IsEnabled(level, area))
                Messages.Add(messageTemplate);
        }
        public void Log(LogEventLevel level, string area, object? source, string messageTemplate,
            params object?[] propertyValues)
        {
            if (IsEnabled(level, area))
                Messages.Add(messageTemplate + " " + string.Join(" ", propertyValues));
        }
    }

    private sealed class GitSink : IRemoteCommandSink, IRemoteGitChangesSink
    {
        public bool SupportsGitChanges { get; set; } = true;
        public Task<RemoteGitChanges?>? ListResponse { get; set; }
        public Task<RemoteGitDiff?>? DiffResponse { get; set; }
        public IReadOnlyList<RemoteGitFile> Files { get; set; } =
            [new() { Path = "file.cs", Kind = "Modified", Status = " M" }];
        public Func<Guid, string, string, Task<RemoteGitDiff?>>? DiffFactory { get; set; }
        public CancellationToken LastToken { get; private set; }
        public List<RemoteCommand> Commands { get; } = [];
        public List<Guid?> Projects { get; } = [];

        public Task<RemoteGitChanges?> GetGitChangesAsync(Guid chatId, Guid? newChatProject, CancellationToken cancellationToken)
        {
            LastToken = cancellationToken;
            Projects.Add(newChatProject);
            return ListResponse ?? Task.FromResult<RemoteGitChanges?>(new()
            {
                ChatId = chatId, ScopeId = "scope", ScopeLabel = "Project · Chat worktree", IsRepository = true,
                Files = [.. Files]
            });
        }

        public Task<RemoteGitDiff?> GetGitDiffAsync(
            Guid chatId, Guid? newChatProject, string scopeId, string path, CancellationToken cancellationToken)
        {
            LastToken = cancellationToken;
            if (DiffFactory is not null)
                return DiffFactory(chatId, scopeId, path);
            return DiffResponse ?? Task.FromResult<RemoteGitDiff?>(new()
            {
                ChatId = chatId, ScopeId = scopeId, Path = path,
                UnifiedDiff = "@@ -1 +1 @@\n-old\n+new", LinesAdded = 1, LinesRemoved = 1
            });
        }

        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command)
        {
            Commands.Add(command);
            return Task.FromResult(new RemoteCommandResult { Ok = true });
        }
        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) =>
            throw new NotSupportedException();
    }
}
