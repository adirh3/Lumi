#if DEBUG || LUMI_MOBILE_SMOOTHNESS
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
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
    [Theory]
    [InlineData("send-plain", "")]
    [InlineData("send-plain", "?subscription-ms=230&transcript-ms=200")]
    [InlineData("send-work", "")]
    [InlineData("send-work", "?subscription-ms=230&transcript-ms=200")]
    public async Task SendFollowsTheBubbleThroughConfirmationStreamingAndARollingWindow(string scenario, string query)
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            await using var shell = MobileSmoothnessFixture.CreateShell(query);
            var view = new MobileShellView { DataContext = shell };
            var window = new Window { Width = 390, Height = 844, Content = view };
            try
            {
                window.Show();
                await shell.StartAsync();
                using var benchmark = new MobileSmoothnessSession(view);
                var preparation = benchmark.CommandAsync($$"""{"operation":"prepare","scenario":"{{scenario}}"}""");
                while (!preparation.IsCompleted)
                    await Pump();
                using var prepared = JsonDocument.Parse(await preparation);
                Assert.Equal(JsonValueKind.Null, prepared.RootElement.GetProperty("error").ValueKind);
                var target = prepared.RootElement.GetProperty("target");
                var point = new Avalonia.Point(target.GetProperty("x").GetDouble(), target.GetProperty("y").GetDouble());
                var firstIndex = shell.Chat.WindowStartMessageIndex;
                using var armed = JsonDocument.Parse(await benchmark.CommandAsync($$"""{"operation":"arm","scenario":"{{scenario}}"}"""));
                Assert.Equal(JsonValueKind.Null, armed.RootElement.GetProperty("error").ValueKind);
                window.TouchEnd(window.TouchBegin(point), point);
                Assert.True(shell.Chat.ShowThinking);
                var echo = shell.Chat.Turns[^1];
                await benchmark.CommandAsync("""{"operation":"finish-input"}""");
                var deadline = DateTime.UtcNow.AddSeconds(6);
                while (DateTime.UtcNow < deadline)
                {
                    await Pump();
                    var state = JsonSerializer.Deserialize(await benchmark.CommandAsync("""{"operation":"read"}"""),
                        SmoothnessJsonContext.Default.SmoothnessState)!;
                    if (state.Measurement is not { Complete: true } measurement)
                        continue;
                    Assert.Null(measurement.Error);
                    Assert.True(measurement.InputToReadyMs < measurement.InputToConfirmationMs);
                    Assert.True(measurement.InputToConfirmationMs < measurement.InputToStreamMs);
                    Assert.True(measurement.InputToStreamMs < measurement.InputToReplyMs);
                    Assert.True(shell.Chat.WindowStartMessageIndex > firstIndex + (scenario == "send-plain" ? 2 : 0));
                    Assert.Equal(MobileSmoothnessFixture.SentUserId, shell.Chat.Turns[^1].Items[0].Id);
                    Assert.Contains(measurement.Frames, frame => frame.BubbleBottom is not null);
                    Assert.InRange(Math.Abs(measurement.Frames[^1].TailError!.Value), 0, 1);
                    Assert.Same(echo, shell.Chat.Turns[^1]);
                    Assert.Equal(0, measurement.BubbleReplacements);
                    var beforeConfirmation = measurement.Frames
                        .Where(frame => frame.TimeMs < measurement.StartMs + measurement.InputToConfirmationMs
                                        && frame.HistoryShift.HasValue)
                        .Select(frame => frame.HistoryShift!.Value).ToList();
                    Assert.NotEmpty(beforeConfirmation);
                    Assert.InRange(beforeConfirmation.Max() - beforeConfirmation[^1], 0, 1);
                    return;
                }
                Assert.Fail($"Did not finish the send. Last turn: {shell.Chat.Turns[^1].Id}; " +
                    $"working: {shell.Chat.IsWorking}; error: {shell.Chat.ErrorText ?? shell.Chat.TranscriptErrorText}");

                async Task Pump()
                {
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    await Task.Delay(16);
                }
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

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
                        {
                            var measurement = state.RootElement.GetProperty("measurement");
                            Assert.Equal(JsonValueKind.Null, measurement.GetProperty("error").ValueKind);
                            // The opened chat is recorded as actionable once confirmed, never before it was shown.
                            Assert.True(measurement.GetProperty("inputToActionableMs").GetDouble()
                                >= measurement.GetProperty("inputToReadyMs").GetDouble());
                        }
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
                var scroll = view.FindControl<ChatDetailView>("ChatSurface")!
                    .FindControl<StrataChatShell>("ChatShell")!.TranscriptScrollViewer!;
                var turns = scroll.GetVisualDescendants().OfType<TranscriptTurnView>().ToArray();
                var tail = turns[^1];
                var tailY = tail.TranslatePoint(default, scroll)!.Value.Y;
                var offset = scroll.Offset.Y;
                await benchmark.CommandAsync("""{"operation":"arm","scenario":"scroll-plain"}""");
                benchmark.ObserveHostTouch(x, y, pressed: true);
                benchmark.ObserveHostTouch(x, y, pressed: false);
                await Pump();
                // Finishing an offscreen turn changes the offset, not the words on screen.
                turns[0].Height = turns[0].Bounds.Height + 205;
                var gap = System.Diagnostics.Stopwatch.StartNew();
                while (gap.Elapsed < TimeSpan.FromMilliseconds(650))
                    await Pump();
                Assert.InRange(scroll.Offset.Y - offset, 204, 206);
                Assert.InRange(Math.Abs(tail.TranslatePoint(default, scroll)!.Value.Y - tailY), 0, 1);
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
                    var measurement = state.RootElement.GetProperty("measurement");
                    Assert.Contains("did not move enough real content", measurement.GetProperty("error").GetString());
                    Assert.Equal(0, measurement.GetProperty("travel").GetDouble());
                    Assert.Equal(JsonValueKind.Null, measurement.GetProperty("inputToScrollMs").ValueKind);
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
                    var bubble = Assert.Single(host.GetVisualDescendants().OfType<StrataChatMessage>(),
                        message => message.DataContext is UserTurnItemViewModel);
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

    /// <summary>
    /// What the driver does, with the same taps and keys: every one has to land on what it is named after, and count as
    /// ready only once that is on screen.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealTapsAndKeysFinishEveryNavigationOnWhatItOpens(bool hostTimesInput)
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
                Func<double> clock = () => System.Diagnostics.Stopwatch.GetTimestamp() * 1000d
                    / System.Diagnostics.Stopwatch.Frequency;
                using var benchmark = new MobileSmoothnessSession(view, hostTimesInput ? clock : null);
                foreach (var scenario in hostTimesInput ? new[] { "nav-settings", "rapid-return" } : new[]
                {
                    "open-rich", "chat-back", "nav-jobs", "nav-customize", "nav-settings", "nav-chats", "settings-appearance",
                    "settings-defaults", "settings-back", "rapid-return", "stream-back", "stream-settings", "type-plain"
                })
                {
                    var prepare = benchmark.CommandAsync(JsonSerializer.Serialize(
                        new SmoothnessRequest("prepare", scenario), SmoothnessJsonContext.Default.SmoothnessRequest));
                    while (!prepare.IsCompleted)
                        await Pump();
                    var prepared = State(await prepare);
                    Assert.True(prepared.Error is null, $"{scenario}: {prepared.Error}");
                    await benchmark.CommandAsync(JsonSerializer.Serialize(
                        new SmoothnessRequest("arm", scenario), SmoothnessJsonContext.Default.SmoothnessRequest));

                    foreach (var letter in prepared.TextToType ?? "")
                    {
                        benchmark.ObserveHostKey(clock());
                        window.KeyTextInput(letter.ToString());
                    }
                    if (prepared.TextToType is null)
                    {
                        Tap(prepared.Target!);
                        if (prepared.SecondTarget is { } again)
                        {
                            await Pump();
                            Tap(again);
                        }
                    }
                    await benchmark.CommandAsync("""{"operation":"finish-input"}""");

                    var state = prepared;
                    var deadline = DateTime.UtcNow.AddSeconds(8);
                    while (state.Measurement is not { Complete: true } && state.Error is null && DateTime.UtcNow < deadline)
                    {
                        await Pump();
                        state = State(await benchmark.CommandAsync("""{"operation":"read"}"""));
                    }
                    Assert.True(state is { Error: null, Measurement: { Complete: true, Error: null } },
                        $"{scenario}: {state.Error ?? state.Measurement?.Error ?? "did not finish"}");
                    var measured = state.Measurement!;
                    Assert.True(measured.InputToReadyMs is >= 0, scenario);
                    Assert.True(measured is { VisualsBefore: > 0, VisualsAfter: > 0 }, scenario);
                    Assert.Equal(scenario == "rapid-return", measured.SecondInputMs is not null);
                    // A busy app hears of a tap late: what counts is when the finger landed.
                    if (hostTimesInput)
                        Assert.InRange(measured.InputDelayMs ?? -1, 40, 1000);
                    Assert.Equal(prepared.TextToType?.Length ?? 0, measured.Typing.LastOrDefault()?.Length ?? 0);
                }

                static SmoothnessState State(string json) =>
                    JsonSerializer.Deserialize(json, SmoothnessJsonContext.Default.SmoothnessState)!;

                void Tap(SmoothnessTarget target)
                {
                    var at = new Point(target.X, target.Y);
                    var finger = window.TouchBegin(at);
                    if (hostTimesInput)
                        benchmark.ObserveHostTouch(at.X, at.Y, pressed: true, clock() - 40);
                    window.TouchEnd(finger, at);
                    if (hostTimesInput)
                        benchmark.ObserveHostTouch(at.X, at.Y, pressed: false, clock());
                }

                async Task Pump()
                {
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    await Task.Delay(16);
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
    public async Task GoingBetweenPlacesRebuildsNeitherPlacesRows()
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
                Button[] ShownRows() => [.. lib.GetVisualDescendants().OfType<Button>().Where(b => b.Name == "LibraryEntryButton" && b.IsEffectivelyVisible)];
                int ShownSwitches() => lib.GetVisualDescendants().OfType<ToggleSwitch>().Count(t => t.IsEffectivelyVisible);
                ListBoxItem[] RealizedSectionItems() => [.. lib.FindControl<ListBox>("SectionPicker")!.GetVisualDescendants().OfType<ListBoxItem>()];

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
                var skills = ShownRows();
                Assert.InRange(skills.Length, 1, 20);

                SwitchTo(MobilePlace.Jobs);
                var jobs = ShownRows();
                Assert.InRange(jobs.Length, 1, 20);

                for (var iteration = 0; iteration < 3; iteration++)
                {
                    SwitchTo(MobilePlace.Customize);
                    Assert.Equal(sectionItems, RealizedSectionItems());
                    Assert.Equal(skills, ShownRows());
                    Assert.Equal(0, ShownSwitches());
                    SwitchTo(MobilePlace.Settings);
                    SwitchTo(MobilePlace.Chats);
                    SwitchTo(MobilePlace.Jobs);
                    Assert.Equal(jobs, ShownRows());
                    Assert.All(jobs, row => Assert.True(((LibraryEntryViewModel)row.DataContext!).IsJob));
                    Assert.Equal(jobs.Length, ShownSwitches());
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
}
#endif
