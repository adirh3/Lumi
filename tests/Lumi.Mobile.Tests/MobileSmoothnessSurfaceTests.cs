#if DEBUG || LUMI_MOBILE_SMOOTHNESS
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Mobile.Smoothness;
using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Views;
using StrataTheme.Controls;
using Xunit;
using Xunit.Abstractions;

namespace Lumi.Mobile.Tests;

[Collection("Headless mobile UI")]
public sealed class MobileSmoothnessSurfaceTests(ITestOutputHelper output)
{
    [Fact]
    public async Task PreparationWaitsForItsRenderedTouchTargetWithoutReplayingInput()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            await using var shell = MobileSmoothnessFixture.CreateShell();
            var view = new MobileShellView { DataContext = shell };
            var cover = new Border { Background = Avalonia.Media.Brushes.Black };
            var stage = new Panel { Children = { view, cover } };
            var window = new Window { Width = 390, Height = 844, Content = stage };
            try
            {
                window.Show();
                await shell.StartAsync();
                using var benchmark = new MobileSmoothnessSession(view);
                var preparation = benchmark.CommandAsync("""{"operation":"prepare","scenario":"composer-empty"}""");
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while ((!shell.IsConnected || shell.IsDrawerMoving || shell.IsDrawerPresented)
                       && DateTime.UtcNow < deadline)
                    await Pump();
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                while (elapsed.ElapsedMilliseconds < 700)
                    await Pump();
                Assert.False(preparation.IsCompleted, "Setup must wait while another visual covers its target.");

                cover.IsVisible = false;
                while (!preparation.IsCompleted && DateTime.UtcNow < deadline)
                    await Pump();
                Assert.True(preparation.IsCompleted);
                using var prepared = JsonDocument.Parse(await preparation);
                Assert.Equal(JsonValueKind.Null, prepared.RootElement.GetProperty("error").ValueKind);
                Assert.Equal(JsonValueKind.Object, prepared.RootElement.GetProperty("target").ValueKind);
                Assert.Equal(JsonValueKind.Null, prepared.RootElement.GetProperty("measurement").ValueKind);

                async Task Pump()
                {
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    await Task.Delay(16);
                }
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task DockedSidebarDoesNotBlockComposerSetupOrChatReadiness()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            await using var shell = MobileSmoothnessFixture.CreateShell();
            var view = new MobileShellView { DataContext = shell };
            var window = new Window { Width = 984, Height = 1092, Content = view };
            try
            {
                window.Show();
                await shell.StartAsync();
                using var benchmark = new MobileSmoothnessSession(view);
                foreach (var scenario in new[] { "composer-empty", "switch-plain" })
                {
                    var prepare = benchmark.CommandAsync(JsonSerializer.Serialize(
                        new SmoothnessRequest("prepare", scenario), SmoothnessJsonContext.Default.SmoothnessRequest));
                    await PumpUntil(() => prepare.IsCompleted);
                    using var prepared = JsonDocument.Parse(await prepare);
                    Assert.Equal(JsonValueKind.Null, prepared.RootElement.GetProperty("error").ValueKind);
                    Assert.True(shell.IsDrawerDocked);
                    Assert.True(shell.IsDrawerPresented);

                    if (scenario == "composer-empty")
                        continue;

                    var target = prepared.RootElement.GetProperty("target");
                    var x = target.GetProperty("x").GetDouble();
                    var y = target.GetProperty("y").GetDouble();
                    await benchmark.CommandAsync("""{"operation":"arm","scenario":"switch-plain"}""");
                    benchmark.ObserveHostTouch(x, y, pressed: true);
                    shell.ChatList.OpenChatCommand.Execute(shell.ChatList.Groups.SelectMany(group => group.Chats)
                        .Single(chat => chat.Id == MobileSmoothnessFixture.ChatId(0)));
                    benchmark.ObserveHostTouch(x, y, pressed: false);
                    await benchmark.CommandAsync("""{"operation":"finish-input"}""");

                    var complete = false;
                    var deadline = DateTime.UtcNow.AddSeconds(5);
                    while (!complete && DateTime.UtcNow < deadline)
                    {
                        await Pump();
                        using var state = JsonDocument.Parse(
                            await benchmark.CommandAsync("""{"operation":"read"}"""));
                        complete = state.RootElement.GetProperty("measurement").GetProperty("complete").GetBoolean();
                        if (complete)
                            Assert.Equal(JsonValueKind.Null,
                                state.RootElement.GetProperty("measurement").GetProperty("error").ValueKind);
                    }
                    Assert.True(complete, "The docked chat did not become ready.");
                }

                async Task PumpUntil(Func<bool> done)
                {
                    var deadline = DateTime.UtcNow.AddSeconds(5);
                    while (!done() && DateTime.UtcNow < deadline)
                        await Pump();
                    Assert.True(done(), "The docked benchmark did not reach its expected state.");
                }

                async Task Pump()
                {
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    await Task.Delay(16);
                }
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AQuietGapBetweenStrokesDoesNotFinishTheDriversInputBatch()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            await using var shell = MobileSmoothnessFixture.CreateShell();
            var view = new MobileShellView { DataContext = shell };
            var window = new Window { Width = 390, Height = 844, Content = view };
            try
            {
                window.Show();
                await shell.StartAsync();
                using var benchmark = new MobileSmoothnessSession(view);
                var preparation = benchmark.CommandAsync("""{"operation":"prepare","scenario":"scroll-plain"}""");
                while (!preparation.IsCompleted)
                    await Pump();
                using var prepared = JsonDocument.Parse(await preparation);
                Assert.Equal(JsonValueKind.Null, prepared.RootElement.GetProperty("error").ValueKind);
                var target = prepared.RootElement.GetProperty("target");
                var x = target.GetProperty("x").GetDouble();
                var y = target.GetProperty("y").GetDouble();
                await benchmark.CommandAsync("""{"operation":"arm","scenario":"scroll-plain"}""");
                benchmark.ObserveHostTouch(x, y, pressed: true);
                benchmark.ObserveHostTouch(x, y, pressed: false);
                var gap = System.Diagnostics.Stopwatch.StartNew();
                while (gap.Elapsed < TimeSpan.FromMilliseconds(650))
                    await Pump();
                using var pending = JsonDocument.Parse(await benchmark.CommandAsync("""{"operation":"read"}"""));
                Assert.False(pending.RootElement.GetProperty("measurement").GetProperty("complete").GetBoolean());
                using var finish = JsonDocument.Parse(await benchmark.CommandAsync("""{"operation":"finish-input"}"""));
                Assert.Equal(JsonValueKind.Null, finish.RootElement.GetProperty("error").ValueKind);
                var deadline = DateTime.UtcNow.AddSeconds(3);
                while (DateTime.UtcNow < deadline)
                {
                    await Pump();
                    using var state = JsonDocument.Parse(await benchmark.CommandAsync("""{"operation":"read"}"""));
                    if (!state.RootElement.GetProperty("measurement").GetProperty("complete").GetBoolean())
                        continue;
                    // This deliberately motionless contract test must fail coverage, not report a fast scroll.
                    Assert.Contains("did not move enough real content",
                        state.RootElement.GetProperty("measurement").GetProperty("error").GetString());
                    return;
                }
                Assert.Fail("The completed input batch did not settle.");

                async Task Pump()
                {
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    await Task.Delay(16);
                }
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task MixedTurnsAreBuiltColdAndRetainedWithoutLosingTheirCards()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            await using var shell = MobileSmoothnessFixture.CreateShell();
            var view = new MobileShellView { DataContext = shell };
            var window = new Window { Width = 390, Height = 844, Content = view };
            var events = new List<(string Turn, string Kinds, string Phase, double Ms)>();
            void Presented(TranscriptTurnView turn, string phase, double duration)
            {
                if (turn.DataContext is TranscriptTurnViewModel model)
                    events.Add((model.Id, string.Join(",", model.DisplayItems.Select(item => item.Kind)), phase, duration));
            }
            TranscriptTurnView.PresentationMeasured += Presented;
            try
            {
                window.Show();
                await shell.StartAsync();
                using var benchmark = new MobileSmoothnessSession(view);
                var preparation = benchmark.CommandAsync("""{"operation":"prepare-layout-costs","scenario":"scroll-reveal-cold"}""");
                await PumpUntil(() => preparation.IsCompleted);
                using var result = JsonDocument.Parse(await preparation);
                Assert.Equal(JsonValueKind.Null, result.RootElement.GetProperty("error").ValueKind);
                var measuredSetup = result.RootElement.GetProperty("preparationPresentations").EnumerateArray().ToArray();
                Assert.NotEmpty(measuredSetup);
                Assert.All(measuredSetup, measured =>
                {
                    Assert.Equal("measure", measured.GetProperty("phase").GetString());
                    Assert.True(measured.GetProperty("visualCount").GetInt32() > 0);
                    Assert.Contains(shell.Chat.Turns, turn =>
                        turn.Id == measured.GetProperty("turnId").GetString());
                });
                var transcript = view.FindControl<ChatDetailView>("ChatSurface")!.FindControl<ItemsControl>("Transcript")!;
                events.Clear();
                var retained = new Dictionary<string, Control>();
                for (var index = shell.Chat.Turns.Count - 1; index >= 0; index--)
                {
                    transcript.ScrollIntoView(index);
                    await Settle();
                    var host = transcript.GetVisualDescendants().OfType<TranscriptTurnView>()
                        .Single(turn => ReferenceEquals(turn.DataContext, shell.Chat.Turns[index]));
                    Assert.True(host.IsRealized);
                    retained.Add(shell.Chat.Turns[index].Id, Assert.IsAssignableFrom<Control>(host.Child));
                    var bubble = Assert.Single(host.GetVisualDescendants().OfType<StrataChatMessage>());
                    Assert.DoesNotContain(bubble.GetVisualDescendants(), child => child is Button or TextBox);
                }
                Assert.True(events.Count(e => e.Phase == "cold") >= 3);
                foreach (var e in events.Where(e => e.Phase == "measure").OrderByDescending(e => e.Ms).Take(12))
                    output.WriteLine($"{e.Turn} {e.Kinds}: {e.Phase} {e.Ms:F2}ms");
                events.Clear();
                for (var index = 0; index < shell.Chat.Turns.Count; index++)
                {
                    transcript.ScrollIntoView(index);
                    await Settle();
                    var host = transcript.GetVisualDescendants().OfType<TranscriptTurnView>()
                        .Single(turn => ReferenceEquals(turn.DataContext, shell.Chat.Turns[index]));
                    Assert.Same(retained[shell.Chat.Turns[index].Id], host.Child);
                    Assert.True(host.IsRealized);
                }
                Assert.DoesNotContain(events, e => e.Phase == "cold");
                Assert.True(events.Count(e => e.Phase == "retained") >= 3);

                async Task PumpUntil(Func<bool> done)
                {
                    var deadline = DateTime.UtcNow.AddSeconds(15);
                    while (!done() && DateTime.UtcNow < deadline)
                        await Settle();
                    Assert.True(done(), "The real fixture surface did not settle.");
                }
                async Task Settle()
                {
                    for (var frame = 0; frame < 3; frame++)
                    {
                        window.UpdateLayout();
                        Dispatcher.UIThread.RunJobs();
                        Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                        await Task.Delay(16);
                    }
                }
            }
            finally
            {
                TranscriptTurnView.PresentationMeasured -= Presented;
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task KeyboardReadinessWaitsForTheReportedSlideToSettle()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            await using var shell = MobileSmoothnessFixture.CreateShell();
            var view = new MobileShellView { DataContext = shell };
            var window = new Window { Width = 390, Height = 844, Content = view };
            try
            {
                window.Show();
                window.UpdateLayout();
                var reports = new List<(double Inset, double Duration)>();
                view.SmoothnessKeyboardReported += (inset, duration) => reports.Add((inset, duration));
                view.ApplyInputPaneGeometry(Avalonia.Controls.Platform.InputPaneState.Open,
                    new Avalonia.Rect(0, 544, 390, 300), TimeSpan.FromMilliseconds(180),
                    new Avalonia.Animation.Easings.LinearEasing());
                Assert.Contains(reports, report => report.Inset == 300 && report.Duration == 180);
                Assert.False(view.IsSmoothnessKeyboardSettled);
                var deadline = DateTime.UtcNow.AddSeconds(3);
                while (!view.IsSmoothnessKeyboardSettled && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(16);
                    Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                }
                Assert.True(view.IsSmoothnessKeyboardSettled);
                Assert.InRange(view.SmoothnessKeyboardInset, 299, 300);
                view.ApplyInputPaneGeometry(Avalonia.Controls.Platform.InputPaneState.Closed, default);
                Assert.True(view.IsSmoothnessKeyboardSettled);
                Assert.Equal(0, view.SmoothnessKeyboardInset);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task EveryScenarioPreparesARealTouchReachableSurface()
    {
        using var session = HeadlessMobileSession.Start();
        ExceptionDispatchInfo? failure = null;
        await session.Dispatch(async () =>
        {
            await using var shell = MobileSmoothnessFixture.CreateShell();
            var view = new MobileShellView { DataContext = shell };
            var window = new Window { Width = 390, Height = 844, Content = view };
            try
            {
                window.Show();
                await shell.StartAsync();
                using var benchmark = new MobileSmoothnessSession(view);
                foreach (var scenario in MobileSmoothnessSession.Scenarios)
                {
                    if (scenario == "switch-plain")
                        view.FindControl<MobileDrawerView>("DrawerContent")!.FindControl<ScrollViewer>("DrawerScroll")!
                            .Offset = new Avalonia.Vector(0, 2000);
                    var prepare = benchmark.CommandAsync(JsonSerializer.Serialize(
                        new SmoothnessRequest("prepare", scenario), SmoothnessJsonContext.Default.SmoothnessRequest));
                    while (!prepare.IsCompleted)
                    {
                        window.UpdateLayout();
                        Dispatcher.UIThread.RunJobs();
                        await Task.Delay(16);
                    }
                    using var result = JsonDocument.Parse(await prepare);
                    Assert.True(result.RootElement.GetProperty("error").ValueKind == JsonValueKind.Null,
                        $"{scenario}: {result.RootElement.GetProperty("error")}");
                    Assert.Equal(JsonValueKind.Object, result.RootElement.GetProperty("target").ValueKind);
                    Assert.True(result.RootElement.GetProperty("target").GetProperty("width").GetDouble() > 0);
                    Assert.Empty(result.RootElement.GetProperty("preparationPresentations").EnumerateArray());
                }
            }
            catch (Exception error)
            {
                failure = ExceptionDispatchInfo.Capture(error);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
        failure?.Throw();
    }

    [Fact]
    public async Task WithRecentChatsKeptReadyASwitchIsArmedOnlyOnceTheChatsReadAheadHaveSettled()
    {
        using var session = HeadlessMobileSession.Start();
        ExceptionDispatchInfo? failure = null;
        await session.Dispatch(async () =>
        {
            await using var shell = MobileSmoothnessFixture.CreateShell("keep-chats-ready=1");
            var view = new MobileShellView { DataContext = shell };
            var window = new Window { Width = 390, Height = 844, Content = view };
            try
            {
                window.Show();
                await shell.StartAsync();
                using var benchmark = new MobileSmoothnessSession(view);
                var prepare = benchmark.CommandAsync(JsonSerializer.Serialize(
                    new SmoothnessRequest("prepare", "switch-rich"), SmoothnessJsonContext.Default.SmoothnessRequest));
                var readAhead = false;
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (!prepare.IsCompleted && DateTime.UtcNow < deadline)
                {
                    readAhead |= shell.IsReadingChatsAhead;
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    await Task.Delay(16);
                }
                Assert.True(prepare.IsCompleted, "The kept-ready switch was not prepared.");
                using var result = JsonDocument.Parse(await prepare);
                Assert.Equal(JsonValueKind.Null, result.RootElement.GetProperty("error").ValueKind);
                Assert.True(readAhead, "The setup never read chats ahead.");
                Assert.False(shell.IsReadingChatsAhead);
                Assert.False(shell.Chat.IsConfirmingTranscript);
            }
            catch (Exception error)
            {
                failure = ExceptionDispatchInfo.Capture(error);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
        failure?.Throw();
    }

    [Fact]
    public async Task PlaceSwitchesReuseRealizedRowsAndSectionPicker()
    {
        using var session = HeadlessMobileSession.Start();
        ExceptionDispatchInfo? failure = null;
        await session.Dispatch(async () =>
        {
            await using var shell = MobileSmoothnessFixture.CreateShell();
            var view = new MobileShellView { DataContext = shell };
            var window = new Window { Width = 390, Height = 844, Content = view };
            try
            {
                window.Show();
                await shell.StartAsync();
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while ((!shell.IsConnected || !shell.IsHostReady || shell.ChatList.Groups.Count == 0) && DateTime.UtcNow < deadline)
                {
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    await Task.Delay(16);
                }
                shell.ShowHome();
                Assert.False(view.FindControl<Control>("LibraryHost")!.IsVisible);
                Assert.False(view.FindControl<Control>("SettingsPage")!.IsVisible);

                var lib = view.FindControl<LibraryView>("LibraryPage")!;
                var sectionPicker = lib.FindControl<ListBox>("SectionPicker")!;
                Button[] RealizedEntryButtons() => [.. lib.GetVisualDescendants().OfType<Button>().Where(b => b.Name == "LibraryEntryButton")];
                ListBoxItem[] RealizedSectionItems() => [.. sectionPicker.GetVisualDescendants().OfType<ListBoxItem>()];

                void SwitchTo(MobilePlace place)
                {
                    shell.SelectPlace(place);
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                }

                SwitchTo(MobilePlace.Customize);
                shell.Library.Section = LibrarySection.Skills;
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                var sectionItems = RealizedSectionItems();
                Assert.Equal(4, sectionItems.Length);

                SwitchTo(MobilePlace.Jobs);
                var jobButtons = RealizedEntryButtons();
                Assert.InRange(jobButtons.Length, 1, 20);
                Assert.Equal(jobButtons.Length, lib.GetVisualDescendants().OfType<ToggleSwitch>().Count(t => t.IsEffectivelyVisible));

                SwitchTo(MobilePlace.Customize);
                var skillButtons = RealizedEntryButtons();
                Assert.Equal(0, lib.GetVisualDescendants().OfType<ToggleSwitch>().Count(t => t.IsEffectivelyVisible));
                Assert.All(jobButtons.Take(Math.Min(jobButtons.Length, skillButtons.Length)), b => Assert.Contains(b, skillButtons));

                for (var iteration = 0; iteration < 3; iteration++)
                {
                    SwitchTo(MobilePlace.Settings);
                    SwitchTo(MobilePlace.Chats);
                    SwitchTo(MobilePlace.Jobs);
                    Assert.All(RealizedEntryButtons(), b => Assert.True(((LibraryEntryViewModel)b.DataContext!).IsJob));
                    SwitchTo(MobilePlace.Customize);
                    Assert.Equal(sectionItems, RealizedSectionItems());
                    Assert.All(jobButtons.Take(Math.Min(jobButtons.Length, RealizedEntryButtons().Length)), b => Assert.Contains(b, RealizedEntryButtons()));
                    Assert.Equal(0, lib.GetVisualDescendants().OfType<ToggleSwitch>().Count(t => t.IsEffectivelyVisible));
                }
            }
            catch (Exception error)
            {
                failure = ExceptionDispatchInfo.Capture(error);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
        failure?.Throw();
    }

    [Fact]
    public async Task AKeptChatReopensWithTheRowsItAlreadyBuilt()
    {
        using var session = HeadlessMobileSession.Start();
        ExceptionDispatchInfo? failure = null;
        await session.Dispatch(async () =>
        {
            await using var shell = MobileSmoothnessFixture.CreateShell();
            // Set before the view attaches, as the browser host does from its address.
            shell.Chat.RetainedTranscriptLimit = 2;
            var view = new MobileShellView { DataContext = shell };
            var window = new Window { Width = 984, Height = 1092, Content = view };
            var phases = new List<string>();
            void Presented(TranscriptTurnView turn, string phase, double duration)
            {
                if (ReferenceEquals(TopLevel.GetTopLevel(turn), window))
                    phases.Add(phase);
            }
            TranscriptTurnView.PresentationMeasured += Presented;
            try
            {
                window.Show();
                await shell.StartAsync();
                await PumpUntil(() => shell.IsConnected && shell.IsHostReady && shell.ChatList.Groups.Count > 0);
                var chatView = view.FindControl<ChatDetailView>("ChatSurface")!;

                await Open(0);
                var firstTurns = shell.Chat.Turns;
                var firstRows = Rows(chatView.ActiveTranscript!);
                var firstContent = firstRows.Select(row => row.Child).ToArray();
                Assert.Contains(firstContent, content => content is not null);

                await Open(1);
                var hosts = Hosts();
                Assert.Equal(2, hosts.Length);
                Assert.Same(shell.Chat.Turns, Assert.Single(hosts, host => host.IsVisible).ItemsSource);
                Assert.All(firstRows, row => Assert.True(row.IsInHiddenTranscript));

                phases.Clear();
                Activate(0);
                Assert.Same(firstTurns, shell.Chat.Turns);
                Assert.False(shell.Chat.IsLoading);
                await PumpUntil(() => Ready(0));
                // Also lets the desktop's confirming read land on the rows already shown.
                await SettleRealization();
                output.WriteLine("Reopen: " + string.Join(", ",
                    phases.GroupBy(phase => phase).Select(group => $"{group.Key} x{group.Count()}")));
                Assert.Same(firstTurns, chatView.ActiveTranscript!.ItemsSource);
                Assert.Equal(firstRows, Rows(chatView.ActiveTranscript!));
                // Each turn built before leaving shows that same content again. One not built yet when the chat was
                // left (still waiting to be prepared ahead of the viewport) may be built now, as in any shown chat.
                for (var row = 0; row < firstRows.Length; row++)
                {
                    if (firstContent[row] is { } content)
                        Assert.Same(content, firstRows[row].Child);
                }

                using var benchmark = new MobileSmoothnessSession(view);
                var kept = await Memory();
                Assert.Equal(1, kept.GetProperty("retainedTranscripts").GetInt32());
                Assert.Equal(2, kept.GetProperty("transcriptHosts").GetInt32());
                Assert.Equal(Hosts().Sum(host => Rows(host).Length), kept.GetProperty("turnViews").GetInt32());

                // Keeping no chat any more releases the hidden one's rows and the host built for it.
                shell.Chat.RetainedTranscriptLimit = 0;
                await Settle();
                Assert.Same(chatView.ActiveTranscript, Assert.Single(Hosts()));
                var released = await Memory();
                Assert.Equal(0, released.GetProperty("retainedTranscripts").GetInt32());
                Assert.Equal(firstRows.Length, released.GetProperty("turnViews").GetInt32());

                async Task<JsonElement> Memory()
                {
                    using var state = JsonDocument.Parse(await benchmark.CommandAsync("""{"operation":"memory"}"""));
                    Assert.Equal(JsonValueKind.Null, state.RootElement.GetProperty("error").ValueKind);
                    return state.RootElement.GetProperty("memory").Clone();
                }
                ItemsControl[] Hosts() =>
                    [.. chatView.GetVisualDescendants().OfType<ItemsControl>().Where(host => host.Name == "Transcript")];
                bool Ready(int index) =>
                    shell.Chat.ChatId == MobileSmoothnessFixture.ChatId(index) && !shell.Chat.IsLoading
                    && chatView.CanAnimateArrival && !shell.IsNavigationCoveringContent
                    && Rows(chatView.ActiveTranscript!).Any(row => row.IsRealized);
                async Task Open(int index)
                {
                    Activate(index);
                    await PumpUntil(() => Ready(index));
                    await SettleRealization();
                }
            }
            catch (Exception error)
            {
                failure = ExceptionDispatchInfo.Capture(error);
            }
            finally
            {
                TranscriptTurnView.PresentationMeasured -= Presented;
                window.Close();
            }

            void Activate(int index) => shell.ChatList.OpenChatCommand.Execute(shell.ChatList.Groups
                .SelectMany(group => group.Chats).Single(chat => chat.Id == MobileSmoothnessFixture.ChatId(index)));
            static TranscriptTurnView[] Rows(ItemsControl host) =>
                [.. host.GetVisualDescendants().OfType<TranscriptTurnView>()];
            async Task PumpUntil(Func<bool> done)
            {
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (!done() && DateTime.UtcNow < deadline)
                    await Settle();
                Assert.True(done(), "The kept chat surface did not settle.");
            }
            // Until rows stop being built or shown, so a later switch finds the chat as the user left it.
            async Task SettleRealization()
            {
                var quiet = 0;
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (quiet < 10 && DateTime.UtcNow < deadline)
                {
                    var realized = phases.Count(phase => phase != "measure");
                    await Settle();
                    quiet = phases.Count(phase => phase != "measure") == realized ? quiet + 1 : 0;
                }
                Assert.Equal(10, quiet);
            }
            async Task Settle()
            {
                for (var frame = 0; frame < 3; frame++)
                {
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    await Task.Delay(16);
                }
            }
        }, CancellationToken.None);
        failure?.Throw();
    }
}
#endif
