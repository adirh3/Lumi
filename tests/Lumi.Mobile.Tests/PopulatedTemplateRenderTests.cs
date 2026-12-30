using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Views.Controls;
using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Views;
using Lumi.Remote.Protocol;
using Xunit;

namespace Lumi.Mobile.Tests;

/// <summary>
/// Renders every item template in the app against real, non-empty data.
///
/// These exist because the whole app crashed on first contact with content and nothing caught it.
/// A DataTemplate's body is deferred: it is not built until an item exists, so a shell rendered with
/// empty lists — which is what every other view test did — never executes it. The first chat row the
/// phone tried to paint threw
/// <c>ArgumentException: Unable to resolve type vm:ChatListViewModel</c> and took the process down,
/// because <c>{Binding $parent[UserControl].((vm:T)DataContext).Cmd}</c> was being evaluated as a
/// runtime reflection binding, and the <c>vm:</c> xmlns prefix is not resolvable inside nested
/// deferred template content. The same binding shape sat in the discovery list and the library list,
/// so three of the app's four surfaces were fatal on first use.
///
/// Compiled bindings (see AvaloniaUseCompiledBindingsByDefault in Lumi.Mobile.csproj) fix the cause.
/// These tests pin the symptom: each list must actually materialize its rows.
/// </summary>
[Collection("Headless mobile UI")]
public sealed class PopulatedTemplateRenderTests
{
    /// <summary>
    /// Populates a real shell view model, renders one view against it, and forces the deferred
    /// template content to build inside the try block — so a XAML failure fails the test instead of
    /// crashing the render loop the way it crashed the app.
    /// </summary>
    private static async Task Run(
        Action<MobileShellViewModel> arrange,
        Func<MobileShellViewModel, Control> buildContent,
        Action<Window, MobileShellViewModel> assert)
    {
        using var session = HeadlessMobileSession.Start();
        ExceptionDispatchInfo? failure = null;

        await session.Dispatch(async () =>
        {
            MobileShellViewModel? shell = null;
            Window? window = null;
            try
            {
                shell = new MobileShellViewModel(store: session.NewStore(), post: action => action());
                arrange(shell);

                window = new Window { Width = 412, Height = 892, Content = buildContent(shell) };
                window.Show();
                window.InvalidateMeasure();
                Dispatcher.UIThread.RunJobs();

                assert(window, shell);
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                window?.Close();
                if (shell is not null)
                    await shell.DisposeAsync();
            }
        }, CancellationToken.None);

        failure?.Throw();
    }

    private static void AssertChatCardSurface(Control control, string partName)
    {
        var surface = control.GetVisualDescendants().OfType<Border>()
            .Single(border => border.Name == partName);
        // A card stands apart from the chat's island it rests on.
        var island = control.GetVisualAncestors().OfType<ChatDetailView>().First()
            .GetVisualDescendants().OfType<Border>().First(border => border.Name == "PART_IslandSurface");
        Assert.Equal(1, surface.BorderThickness.Left);
        Assert.True(surface.CornerRadius.TopLeft >= 12);
        Assert.NotEqual(
            Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(island.Background).Color,
            Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(surface.Background).Color);
    }

    private static IReadOnlyList<Button> Rows(Window window, string itemsControlName)
    {
        var host = window.GetVisualDescendants().OfType<ItemsControl>().Single(c => c.Name == itemsControlName);
        return [.. host.GetVisualDescendants().OfType<Button>()];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChatRowsRenderAndTheirCommandsResolveToTheListViewModel(bool search)
    {
        await Run(
            shell => (search ? shell.SearchChatList : shell.ChatList).Apply(
            [
                new RemoteChatGroup
                {
                    Label = "Today",
                    Chats =
                    [
                        new RemoteChat
                        {
                            Id = Guid.NewGuid(),
                            Title = "Pinned chat",
                            Preview = "last thing said",
                            ProjectName = "Lumi",
                            Tag = new RemoteChatTag(Guid.NewGuid(), "Review", "#A78BFA"),
                            AgentName = "Coding Lumi",
                            AgentGlyph = "\u26A1",
                            IsPinned = true,
                            IsRunning = true,
                            HasUnreadMessages = true
                        },
                        new RemoteChat { Id = Guid.NewGuid(), Title = "Plain chat" }
                    ]
                },
                new RemoteChatGroup
                {
                    Label = "Yesterday",
                    Chats = [new RemoteChat { Id = Guid.NewGuid(), Title = "Older chat" }]
                }
            ]),
            shell => search
                ? new MobileSearchView { DataContext = shell }
                : new MobileDrawerView { DataContext = shell },
            (window, shell) =>
            {
                // A search result is a button of its own; the list is the desktop's.
                List<Control> rows = search
                    ? [.. Rows(window, "SearchResults").Where(row => ReferenceEquals(row.Command, shell.OpenListedChatCommand))]
                    : [.. window.GetVisualDescendants().OfType<ChatGroups>().Single().GetVisualDescendants().OfType<ListBoxItem>()];
                Assert.Equal(3, rows.Count);
                if (search)
                    Assert.NotNull(((Button)rows[0]).CommandParameter);

                T Part<T>(string cssClass) where T : Control =>
                    Assert.Single(rows[0].GetVisualDescendants().OfType<T>(), part => part.Classes.Contains(cssClass));
                TextBlock Title(int index) => Assert.Single(rows[index].GetVisualDescendants().OfType<TextBlock>(),
                    text => text.Classes.Contains(search ? "conversation-title" : "chat-row-title"));
                // The one state a chat is in closes its row. How each looks is the desktop's own, tested there.
                Control? Mark()
                {
                    Dispatcher.UIThread.RunJobs();
                    return Assert.Single(rows[0].GetVisualDescendants().OfType<ChatStateMark>())
                        .Children.SingleOrDefault(mark => mark.IsEffectivelyVisible);
                }

                var title = Title(0);
                Assert.Equal("Pinned chat", title.Text);
                // No time: the date groups already say when.
                Assert.DoesNotContain(rows[0].GetVisualDescendants().OfType<TextBlock>(),
                    text => text.Text is { Length: > 0 } value && (value.EndsWith('m') || value.EndsWith('h') || value == "now")
                            && text.IsEffectivelyVisible && !ReferenceEquals(text, title));
                var dot = Mark();
                Assert.Equal("BusyIndicator", dot?.Name);
                var gap = dot!.TranslatePoint(default, rows[0])!.Value.X
                          - title.TranslatePoint(new Point(title.Bounds.Width, 0), rows[0])!.Value.X;
                Assert.True(gap >= 12, $"the dot sits {gap} dp after the title.");
                // Only search shows the extra context. A project and tag never crowd the drawer title.
                TextBlock? preview = search ? Part<TextBlock>("conversation-preview") : null;
                TextBlock? working = search ? Part<TextBlock>("conversation-working") : null;
                if (search)
                {
                    Assert.True(Part<Border>("project-chip").IsEffectivelyVisible);
                    // Working, said in place of the last reply.
                    Assert.True(working!.IsEffectivelyVisible);
                    Assert.False(preview!.IsEffectivelyVisible);
                }
                else
                {
                    Assert.Same(title, Assert.Single(rows[0].GetVisualDescendants().OfType<TextBlock>(),
                        text => text.IsEffectivelyVisible));
                    Assert.InRange(rows[0].Bounds.Height, 48, 52);
                    var titleCentre = title.TranslatePoint(new Point(0, title.Bounds.Height / 2), rows[0])!.Value.Y;
                    var dotCentre = dot.TranslatePoint(new Point(0, dot.Bounds.Height / 2), rows[0])!.Value.Y;
                    Assert.InRange(dotCentre - titleCentre, -1, 1);
                    // The pinned chat carries a quiet pin at the row's end, which is no target of its own.
                    Button Pin(int index) => Assert.Single(rows[index].GetVisualDescendants().OfType<Button>(), part => part.Name == "ChatPinButton");
                    Assert.True(Pin(0).IsEffectivelyVisible);
                    Assert.False(Pin(0).IsHitTestVisible);
                    Assert.False(Pin(1).IsEffectivelyVisible);
                }

                // Titles stay aligned as a mark comes and goes.
                Assert.Equal(Title(1).TranslatePoint(default, rows[1])!.Value.X,
                    Title(2).TranslatePoint(default, rows[2])!.Value.X, precision: 1);
                Assert.Equal(title.TranslatePoint(default, rows[0])!.Value.X,
                    Title(1).TranslatePoint(default, rows[1])!.Value.X, precision: 1);
                var vm = Assert.IsType<ChatListItemViewModel>(rows[0].DataContext);
                Assert.Equal(vm.AccessibilityName, Avalonia.Automation.AutomationProperties.GetName(rows[0]));
                Assert.Contains("Lumi, Review", vm.AccessibilityName);

                // Read while still working: the same mark keeps its beat.
                vm.HasUnreadMessages = false;
                Assert.Same(dot, Mark());

                // Done with a reply waiting; the PC tells of background work after it only once it is read.
                vm.HasUnreadMessages = true;
                vm.IsSessionActive = false;
                vm.IsRunning = false;
                Assert.Equal("UnreadIndicator", Mark()?.Name);
                if (search)
                {
                    Assert.False(working!.IsEffectivelyVisible);
                    Assert.True(preview!.IsEffectivelyVisible);
                    Assert.Equal("last thing said", preview.Text);
                }
                vm.IsSessionActive = true;
                Assert.Equal("UnreadIndicator", Mark()?.Name);
                vm.HasUnreadMessages = false;
                Assert.Equal("BackgroundChatIndicator", Mark()?.Name);
                vm.IsAwaitingInput = true;
                Assert.Equal("NeedsYouNowIndicator", Mark()?.Name);

                // Read and idle: no mark at all.
                vm.IsAwaitingInput = false;
                vm.IsSessionActive = false;
                Assert.Null(Mark());
            });
    }

    [Fact]
    public async Task DiscoveredHostRowsRenderAndBindTheChooseCommand()
    {
        await Run(
            shell => shell.Connect.Hosts.Add(new DiscoveredHostViewModel
            {
                HostName = "STUDIO-DESKTOP",
                UserName = "Adir",
                BaseUrl = "http://192.168.1.20:47653"
            }),
            shell => new ConnectView { DataContext = shell.Connect },
            (window, shell) =>
            {
                var row = Assert.Single(Rows(window, "HostList"));
                Assert.Same(shell.Connect.ChooseHostCommand, row.Command);
                Assert.Equal(new Thickness(12, 10), row.Padding);
            });
    }

    [Fact]
    public Task PairingCodeChromeStaysWithThePairingField() =>
        Run(
            shell => shell.Connect.Step = ConnectStep.EnterCode,
            shell => new StackPanel
            {
                Children =
                {
                    new ConnectView { DataContext = shell.Connect },
                    new TextBox { Name = "OtherCode", Classes = { "mobile", "pairing-code" } }
                }
            },
            (window, _) =>
            {
                var fields = window.GetVisualDescendants().OfType<TextBox>().ToArray();
                var pairing = fields.Single(field => field.Name == "PairingCodeBox");
                Assert.True(pairing.IsEffectivelyVisible);
                Assert.Equal(64, pairing.MinHeight);
                Assert.Equal(48, fields.Single(field => field.Name == "OtherCode").MinHeight);
            });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FloatingSearchChromeStaysWithTheSearchField(bool dark) =>
        Run(
            _ => { },
            shell => new StackPanel
            {
                Children =
                {
                    new MobileSearchView { DataContext = shell },
                    new TextBox { Name = "OtherFilter", Classes = { "mobile", "list-filter", "floating-field" } }
                }
            },
            (window, _) =>
            {
                var fields = window.GetVisualDescendants().OfType<TextBox>().ToArray();
                var search = fields.Single(field => field.Name == "SearchField");
                var other = fields.Single(field => field.Name == "OtherFilter");
                var rim = Rim(search);
                rim.Transitions = null;
                window.RequestedThemeVariant = dark
                    ? Avalonia.Styling.ThemeVariant.Dark : Avalonia.Styling.ThemeVariant.Light;
                search.Classes.Add("native-input-focused");
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(new CornerRadius(22), search.CornerRadius);
                Assert.Equal(new Thickness(0, 2), rim.Margin);
                Assert.True(search.TryFindResource("Brush.FloatingGlassRimStrong", search.ActualThemeVariant, out var focused));
                Assert.Same(focused, rim.BorderBrush);
                Assert.Equal(new CornerRadius(12), other.CornerRadius);
                Assert.Equal(default, Rim(other).Margin);
            });

    private static Border Rim(TextBox field) => field.GetVisualDescendants()
        .OfType<Border>().Single(border => border.Name == "PART_Border");

#if DEBUG
    /// <summary>
    /// What a card and its steps hold is built when they open, by the desktop's own templates. The design preview,
    /// which only Debug builds carry, answers for the PC.
    /// </summary>
    [Fact]
    public Task AWorkCardBuildsWhatItHoldsOnlyWhenOpened() =>
        Run(
            shell =>
            {
                shell.IsPaired = true;
                shell.DesignPreviewWork = static (_, _) => Task.FromResult<RemoteActivityDetails?>(new()
                {
                    Steps = [new() { Id = "search", Name = "Searching code", Icon = "search", Parameters = "**Pattern:** the search query", Result = "The search result" }]
                });
                shell.Chat.Reset(Guid.NewGuid(), "Work");
                shell.Chat.ApplyTranscript(new RemoteTranscript
                {
                    ChatId = shell.Chat.ChatId, Revision = 1,
                    Turns =
                    [
                        new()
                        {
                            Id = "turn", HasWorkCards = true,
                            Items = [new() { Id = "row", Kind = RemoteProtocol.ItemKinds.Activity, Cards = [new() { Id = "work", Label = "Finished 1 action", Icon = "search" }] }]
                        }
                    ]
                });
            },
            shell => new ChatDetailView { DataContext = shell },
            (window, shell) =>
            {
                var card = Assert.Single(window.GetVisualDescendants().OfType<StrataTheme.Controls.StrataThink>());
                Assert.Empty(window.GetVisualDescendants().OfType<StrataTheme.Controls.StrataAiToolCall>());

                card.IsExpanded = true;
                Dispatcher.UIThread.RunJobs();
                var step = Assert.Single(window.GetVisualDescendants().OfType<StrataTheme.Controls.StrataAiToolCall>());
                Assert.Equal("Searching code", step.ToolName);
                // A row in a card is a whole touch target.
                Assert.True(step.Bounds.Height >= 44, $"A step is {step.Bounds.Height:0.#} dp tall.");
                Assert.DoesNotContain("The search result", Texts());
                step.IsExpanded = true;
                Dispatcher.UIThread.RunJobs();
                Assert.Contains("The search result", Texts());

                IEnumerable<string?> Texts() => card.GetVisualDescendants().OfType<TextBlock>()
                    .Where(text => text.IsEffectivelyVisible)
                    .Select(text => text.Inlines is { Count: > 0 } inlines ? inlines.Text : text.Text);
            });
#endif

    [Fact]
    public async Task LibraryRowsRenderAndBindTheOpenCommand()
    {
        await Run(
            shell => shell.Library.Apply(new RemoteLibrary
            {
                Projects =
                [
                    new RemoteProject { Id = Guid.NewGuid(), Name = "Lumi", Instructions = "Be great", ChatCount = 4 }
                ]
            }),
            shell => new LibraryView { DataContext = shell.Library },
            (window, shell) =>
            {
                var row = Assert.Single(Rows(window, "LibraryEntries"),
                    button => ReferenceEquals(button.Command, shell.Library.OpenEntryCommand));
                Assert.Same(shell.Library.OpenEntryCommand, row.Command);
            });
    }

    /// <summary>On a slow connection an opened step says that it is loading, and then what came of it.</summary>
    [Fact]
    public async Task AStepThatCannotBeReadSaysSoInPlaceOfLoading()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            var answer = new TaskCompletionSource<RemoteActivityDetails?>();
            using var step = Assert.IsType<StepCardViewModel>(WorkCardViewModel.Create(
                TurnRows.RowOf(new() { Id = "step", Kind = RemoteProtocol.WorkCardKinds.Step, Label = "Run the tests" }),
                new WorkSource((_, _) => answer.Task)));
            step.IsExpanded = true;
            Assert.Null(step.ResultText);
            await Task.Delay(400);
            Assert.Equal("Loading details\u2026", step.ResultText);
            answer.SetResult(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("Activity details could not be loaded.", step.ResultText);
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordedQaWorkDisclosureContainsExpandedPreamblesAndKeepsTheFinalOutside(bool dark)
    {
        await Run(
            shell =>
            {
                shell.IsPaired = true;
                shell.Chat.Reset(Guid.NewGuid(), "Work timeline");
                shell.Chat.ApplyTranscript(WorkTimelineTests.RecordedQaTranscript(shell.Chat.ChatId));
            },
            shell => new ChatDetailView { DataContext = shell },
            (window, shell) =>
            {
                window.RequestedThemeVariant = dark
                    ? Avalonia.Styling.ThemeVariant.Dark : Avalonia.Styling.ThemeVariant.Light;
                Thread.Sleep(250);
                Dispatcher.UIThread.RunJobs();
                const string finalId = "43a1dc625cd643d689fd7646ac2d1ce2";
                var preambleIds = new[] { "88b852c448e7447d854bb511ed8c9529", "7341167d7b874750aec8e2b7bc1093ec" };
                var turn = shell.Chat.Turns[0];
                var work = Assert.IsType<WorkSummaryItemViewModel>(turn.DisplayItems[1]);
                // The desktop's turn summary: one quiet line that opens the folded work in place.
                var summary = Assert.Single(window.GetVisualDescendants().OfType<StrataTheme.Controls.StrataTurnSummary>(),
                    control => ReferenceEquals(control.DataContext, work));
                Assert.Equal("Worked for 58s · 2 actions", summary.Label);
                var label = Assert.Single(summary.GetVisualDescendants().OfType<TextBlock>(), text => text.Name == "PART_Label");
                // The meta rung: quieter than the answer, still phone-readable.
                Assert.Equal(14.5, label.FontSize);
                Assert.Equal(new[] { finalId }, VisibleAnswers());

                work.IsExpanded = !work.IsExpanded;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(preambleIds.Append(finalId), VisibleAnswers());
                Assert.True(work.IsExpanded);
                Assert.True(summary.IsExpanded);
                Assert.Equal(preambleIds,
                    summary.GetVisualDescendants().OfType<StrataTheme.Controls.StrataMarkdown>()
                        .Select(control => ((AssistantItemViewModel)control.DataContext!).Id));
                Assert.Equal(3, turn.DisplayItems.Count);
                Assert.Equal(finalId, turn.DisplayItems[^1].Id);
                var cards = summary.GetVisualDescendants().OfType<StrataTheme.Controls.StrataThink>()
                    .Where(control => control.IsEffectivelyVisible).ToList();
                Assert.Equal(3, cards.Count);
                foreach (var card in cards)
                    AssertChatCardSurface(card, "PART_Pill");

                work.IsExpanded = !work.IsExpanded;
                Dispatcher.UIThread.RunJobs();
                Assert.False(summary.IsExpanded);
                Assert.Equal(new[] { finalId }, VisibleAnswers());

                string[] VisibleAnswers() => window.GetVisualDescendants()
                    .OfType<StrataTheme.Controls.StrataMarkdown>()
                    .Where(control => control.IsEffectivelyVisible && control.DataContext is AssistantItemViewModel)
                    .Select(control => ((AssistantItemViewModel)control.DataContext!).Id)
                    .ToArray();
            });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordedAnswerPartsRenderOutsideCollapsedProgress(bool dark)
    {
        await Run(
            shell =>
            {
                shell.IsPaired = true;
                shell.Chat.Reset(Guid.NewGuid(), "Multipart answer");
                shell.Chat.ApplyTranscript(new RemoteTranscript
                {
                    ChatId = shell.Chat.ChatId,
                    Revision = 1,
                    Turns =
                    [
                        new()
                        {
                            Id = "turn", FinalAnswerId = "answer-2", WorkDurationMs = 3_000,
                            Items =
                            [
                                new() { Id = "user", Kind = "user", Text = "Check both layouts." },
                                new() { Id = "progress", Kind = "assistant", Text = "Checking the layouts.", IsProgress = true },
                                new() { Id = "activity", Kind = "activity", Status = "Completed", ActionCount = 2 },
                                new() { Id = "answer-1", Kind = "assistant", Text = "The phone layout passes.", IsProgress = false },
                                new() { Id = "answer-2", Kind = "assistant", Text = "The unfolded layout passes too.", IsProgress = false }
                            ]
                        }
                    ]
                });
            },
            shell => new ChatDetailView { DataContext = shell },
            (window, shell) =>
            {
                window.RequestedThemeVariant = dark
                    ? Avalonia.Styling.ThemeVariant.Dark : Avalonia.Styling.ThemeVariant.Light;
                Dispatcher.UIThread.RunJobs();
                var turn = Assert.Single(shell.Chat.Turns);
                var work = Assert.Single(turn.DisplayItems.OfType<WorkSummaryItemViewModel>());
                var summary = Assert.Single(window.GetVisualDescendants().OfType<StrataTheme.Controls.StrataTurnSummary>());
                Assert.False(summary.IsExpanded);
                Assert.Equal(new[] { "answer-1", "answer-2" }, VisibleAnswers());

                work.IsExpanded = !work.IsExpanded;
                Dispatcher.UIThread.RunJobs();
                Assert.True(summary.IsExpanded);
                Assert.Equal(new[] { "progress", "answer-1", "answer-2" }, VisibleAnswers());
                Assert.Equal(new[] { "progress", "activity" }, work.InnerItems.Select(item => item.Id));
                // What Lumi said along the way reads quieter there than its answers, as on the desktop.
                Assert.True(window.TryFindResource("Brush.TextSecondary", window.ActualThemeVariant, out var quiet));
                Assert.Equal(new[] { "progress" }, window.GetVisualDescendants().OfType<StrataTheme.Controls.StrataMarkdown>()
                    .Where(text => text.IsEffectivelyVisible && ReferenceEquals(text.Foreground, quiet))
                    .Select(text => ((AssistantItemViewModel)text.DataContext!).Id));

                work.IsExpanded = !work.IsExpanded;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(new[] { "answer-1", "answer-2" }, VisibleAnswers());

                string[] VisibleAnswers() => window.GetVisualDescendants()
                    .OfType<StrataTheme.Controls.StrataMarkdown>()
                    .Where(control => control.IsEffectivelyVisible && control.DataContext is AssistantItemViewModel)
                    .Select(control => ((AssistantItemViewModel)control.DataContext!).Id)
                    .ToArray();
            });
    }

    /// <summary>
    /// The phone's transcript wears the desktop's: a bubble keeps the width its words need instead of
    /// leaving room for a hover toolbar no phone shows, its time appears on demand, the files a turn made
    /// sit inside the answer that closes it ahead of its sources and the footer that names the model
    /// and time, finished work folds behind one line, and live work is a glass chip with the Strata line.
    /// </summary>
    [Fact]
    public Task APendingSteerOffersItsActionsBesideSendNowAtTouchSize() =>
        Run(
            shell =>
            {
                shell.IsPaired = true;
                shell.Chat.Reset(Guid.NewGuid(), "Steer");
                shell.Chat.ApplyTranscript(new RemoteTranscript
                {
                    ChatId = shell.Chat.ChatId, Title = "Steer", Revision = 1,
                    Status = new RemoteChatStatus { ChatId = shell.Chat.ChatId, IsBusy = true },
                    Turns =
                    [
                        new RemoteTranscriptTurn
                        {
                            Id = "t1",
                            Items =
                            [
                                new RemoteTranscriptItem
                                {
                                    Id = Guid.NewGuid().ToString("N"), Kind = RemoteProtocol.ItemKinds.User, Text = "actually, use tea",
                                    SteerState = "Steering", CanSendNow = true, CanWithdraw = true, CanEditSteer = true
                                }
                            ]
                        }
                    ]
                });
            },
            shell => new ChatDetailView { DataContext = shell },
            (window, shell) =>
            {
                Thread.Sleep(100);
                Dispatcher.UIThread.RunJobs();
                var steer = shell.Chat.Turns.SelectMany(turn => turn.Items).OfType<UserTurnItemViewModel>().Single();
                Button Named(string name) => window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == name);
                var (send, edit, queue, cancel) = (Named("SteerSendNow"), Named("SteerEdit"), Named("SteerMoveToQueue"), Named("SteerCancel"));

                // Beside Send now, each is the message's own action, sized for a finger as the queue's rows are. Where
                // they don't fit beside it, they go under it, inside the conversation.
                Assert.Same(steer.EditSteerCommand, edit.Command);
                Assert.Same(steer.QueueSteerCommand, queue.Command);
                Assert.Same(steer.CancelSteerCommand, cancel.Command);
                Assert.True(window.TryFindResource("Size.BarIconAction", window.ActualThemeVariant, out var touch));
                var transcript = window.GetVisualDescendants().OfType<ItemsControl>().Single(control => control.Name == "Transcript");
                var left = transcript.TranslatePoint(default, window)!.Value.X;
                foreach (var button in new[] { send, edit, queue, cancel })
                {
                    Assert.True(button.IsEffectivelyVisible, button.Name);
                    var at = button.TranslatePoint(default, window)!.Value.X;
                    Assert.InRange(at, left - 0.5, left + transcript.Bounds.Width - button.Bounds.Width + 0.5);
                }
                Assert.All(new[] { edit, queue, cancel }, button => Assert.Equal((double)touch!, button.Bounds.Width));

                // What the phone's composer can't take back whole keeps Edit on the PC; what the PC can't take back keeps none.
                steer.CanEditSteer = false;
                Dispatcher.UIThread.RunJobs();
                Assert.False(edit.IsEffectivelyVisible);
                Assert.True(queue.IsEffectivelyVisible);
                steer.CanWithdraw = false;
                Dispatcher.UIThread.RunJobs();
                Assert.False(queue.IsEffectivelyVisible);
                Assert.False(cancel.IsEffectivelyVisible);
                Assert.True(send.IsEffectivelyVisible);
            });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TranscriptWearsTheDesktopsGlassAtTouchSize(bool dark)
    {
        var asked = new DateTimeOffset(2026, 10, 18, 6, 41, 0, TimeSpan.Zero);
        var answered = asked.AddMinutes(3);
        static string Time(DateTimeOffset value) =>
            value.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.CurrentCulture);
        await Run(
            shell =>
            {
                shell.IsPaired = true;
                shell.Chat.ApplyCatalogs(new RemoteSettings
                {
                    PreferredModel = "claude-opus-5.5",
                    AvailableModels = ["claude-opus-5.5"],
                    ModelDisplayNames = ["claude-opus-5.5=Claude Opus 5.5"]
                });
                shell.Chat.Reset(Guid.NewGuid(), "Glass");
                shell.Chat.ApplyTranscript(new RemoteTranscript
                {
                    ChatId = shell.Chat.ChatId, Title = "Glass", Revision = 1,
                    Turns =
                    [
                        new RemoteTranscriptTurn
                        {
                            Id = "t1", FinalAnswerId = "a1",
                            HasWorkCards = true,
                            FileChangeCount = 1,
                            FileChanges = [new RemoteFileChange { Path = "src/A.cs", FileName = "A.cs", Operation = "Modified", LinesAdded = 14, LinesRemoved = 5 }],
                            Items =
                            [
                                new RemoteTranscriptItem
                                {
                                    Id = "u1", Kind = RemoteProtocol.ItemKinds.User, Timestamp = asked,
                                    Text = "The composer jumps to the top when I come back from the file picker with the keyboard open. Fix it and run the tests.",
                                    Attachments = [new RemoteAttachment { FileName = "before.png", Extension = ".png" }]
                                },
                                new RemoteTranscriptItem
                                {
                                    Id = "row1", Kind = RemoteProtocol.ItemKinds.Activity,
                                    Cards = [new() { Id = "fold", Kind = RemoteProtocol.WorkCardKinds.Fold, Label = "Worked for 12s" }]
                                },
                                new RemoteTranscriptItem
                                {
                                    Id = "a1", Kind = RemoteProtocol.ItemKinds.Assistant, Model = "claude-opus-5.5", Timestamp = answered,
                                    Text = "Fixed.", Sources = [new RemoteSource { Title = "Docs", Url = "https://learn.example.com/insets" }]
                                },
                                new RemoteTranscriptItem
                                {
                                    Id = "f1", Kind = RemoteProtocol.ItemKinds.File,
                                    Attachments = [new RemoteAttachment { MessageId = Guid.NewGuid(), FileName = "after.png", Extension = ".png" }]
                                }
                            ]
                        },
                        new RemoteTranscriptTurn
                        {
                            Id = "t2",
                            HasWorkCards = true,
                            Items =
                            [
                                new RemoteTranscriptItem { Id = "u2", Kind = RemoteProtocol.ItemKinds.User, Timestamp = answered,
                                    Author = "Lumi Manager · Device checks", LinkedChatId = Guid.NewGuid(),
                                    Text = string.Join("\n", Enumerable.Range(1, 40).Select(static step => $"{step}. Run it on my Fold.")) },
                                new RemoteTranscriptItem
                                {
                                    Id = "row2", Kind = RemoteProtocol.ItemKinds.Activity,
                                    Cards =
                                    [
                                        new() { Id = "w2", Label = "Working on 2 actions", Meta = "1/2 done", Icon = "terminal", IsActive = true, Progress = 50,
                                            Steps = [new() { Id = "at-work-0", Name = "Run the device tests", Detail = "adb shell", Icon = "terminal", Status = "InProgress" }] },
                                        new() { Id = "w3", Kind = RemoteProtocol.WorkCardKinds.StepAtWork, Label = "Reading file", IsActive = true,
                                            Steps = [new() { Id = "w3", Name = "Reading file", Detail = "a.cs", Icon = "read", Status = "InProgress" }] }
                                    ]
                                }
                            ]
                        }
                    ]
                });
            },
            shell => new ChatDetailView { DataContext = shell },
            (window, shell) =>
            {
                window.RequestedThemeVariant = dark
                    ? Avalonia.Styling.ThemeVariant.Dark : Avalonia.Styling.ThemeVariant.Light;
                Thread.Sleep(250);
                Dispatcher.UIThread.RunJobs();
                double Top(Visual visual) => visual.TranslatePoint(default, window)!.Value.Y;
                double Bottom(Visual visual) => visual.TranslatePoint(new Point(0, visual.Bounds.Height), window)!.Value.Y;
                T Named<T>(Visual root, string name) where T : Control =>
                    root.GetVisualDescendants().OfType<T>().Single(control => control.Name == name && control.IsEffectivelyVisible);

                // The user's bubble: no header over it, its time under it only once tapped, the attachment
                // inside it, and the width its words need: no column kept for the desktop's hover toolbar.
                var user = window.GetVisualDescendants().OfType<StrataTheme.Controls.StrataChatMessage>()
                    .Single(message => message.DataContext is UserTurnItemViewModel { Id: "u1" });
                Assert.Null(user.Author);
                Assert.Equal(Time(asked), user.Timestamp);
                Assert.False(user.GetVisualDescendants().OfType<WrapPanel>().Single(panel => panel.Name == "PART_HeaderRow").IsVisible);
                var userTime = user.GetVisualDescendants().OfType<TextBlock>()
                    .Single(block => block.Name == "PART_RevealedTimestamp");
                Assert.Equal(Time(asked), userTime.Text);
                Assert.False(userTime.IsVisible);
                user.AreActionsRevealed = true;
                Assert.True(userTime.IsVisible);
                user.AreActionsRevealed = false;
                Assert.DoesNotContain(user.GetVisualDescendants().OfType<Border>(),
                    border => border.Name == "PART_ActionLayer");
                var bubble = user.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "PART_Bubble");
                Assert.True(bubble.Bounds.Width >= 300, $"The bubble is {bubble.Bounds.Width:0} dp wide in a 412 dp window.");
                Assert.Contains(bubble.GetVisualDescendants().OfType<StrataTheme.Controls.StrataFileAttachment>(),
                    file => file.Classes.Contains("transcript-file"));
                var delegated = window.GetVisualDescendants().OfType<StrataTheme.Controls.StrataChatMessage>()
                    .Single(message => message.DataContext is UserTurnItemViewModel { Id: "u2" });
                // Another chat's message isn't the user's: it opens with that chat, whose name opens it, and a long
                // one folds until asked for the rest.
                var relayed = delegated.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "PART_Bubble");
                Assert.Same(window.FindResource(window.ActualThemeVariant, "Brush.GlassFill"), relayed.Background);
                Assert.NotSame(bubble.Background, relayed.Background);
                var sender = Named<Button>(delegated, "MessageSender");
                Assert.True(sender.Bounds.Height >= 48);
                Assert.True(sender.IsEffectivelyEnabled);
                Assert.Equal(["Device checks", Lumi.Mobile.Localization.ChatSessionStrings.Get("Chat_SentFromAnotherChat")], sender.GetVisualDescendants().OfType<TextBlock>()
                    .Where(text => text.IsEffectivelyVisible).Select(text => text.Text));
                var message = Named<StrataTheme.Controls.StrataReadMore>(delegated, "UserMessageFold");
                var copied = StrataTheme.Controls.ChatContentExtractor.ExtractCopyMarkdown(delegated.Content);
                Assert.DoesNotContain("Device checks", copied);
                Assert.Contains("40. Run it on my Fold.", copied);
                var folded = message.Bounds.Height;
                Assert.InRange(folded, 180, 230);
                var readMore = Named<Button>(message, "PART_Toggle");
                Assert.True(readMore.Bounds.Height >= 44, $"Read more is {readMore.Bounds.Height:0} dp tall.");
                ((UserTurnItemViewModel)delegated.DataContext!).IsExpanded = true;
                Dispatcher.UIThread.RunJobs();
                Assert.True(message.Bounds.Height > folded * 3);
                ((UserTurnItemViewModel)delegated.DataContext!).IsExpanded = false;
                Dispatcher.UIThread.RunJobs();

                // The closing answer carries the turn's files, then its sources, then the footer.
                Assert.DoesNotContain(shell.Chat.Turns[0].DisplayItems, item => item is FileItemViewModel);
                var answer = window.GetVisualDescendants().OfType<StrataTheme.Controls.StrataMarkdown>()
                    .Single(markdown => markdown.DataContext is AssistantItemViewModel { Id: "a1" });
                var files = Named<ItemsControl>(window, "AnswerFiles");
                var sources = window.GetVisualDescendants().OfType<StrataTheme.Controls.StrataThink>()
                    .Single(card => card.DataContext is Lumi.UI.AnswerSources);
                var footer = Named<Grid>(window.GetVisualDescendants().OfType<StrataTheme.Controls.StrataChatMessage>()
                    .Single(message => message.DataContext is AssistantItemViewModel { Id: "a1" }), "PART_MetaRow");
                Assert.Single(files.GetVisualDescendants().OfType<StrataTheme.Controls.StrataFileAttachment>());
                Assert.True(Top(files) >= Bottom(answer) - 0.5);
                Assert.True(Top(sources) >= Bottom(files) - 0.5);
                Assert.True(Top(footer) >= Bottom(sources) - 0.5);
                Assert.Equal("Claude Opus 5.5", Named<TextBlock>(footer, "PART_Author").Text);
                Assert.Equal(Time(answered), Named<TextBlock>(footer, "PART_Timestamp").Text);
                AssertChatCardSurface(sources, "PART_Pill");

                // Live work is the desktop's card: what it is doing now, and how far along it is. A lone step at
                // work stands as its own chip with the Strata line under it.
                StrataTheme.Controls.StrataThink Card(string id) => window.GetVisualDescendants().OfType<StrataTheme.Controls.StrataThink>()
                    .Single(card => card.IsEffectivelyVisible && card.DataContext is WorkCardViewModel work && work.Id == id
                                    || card.IsEffectivelyVisible && card.DataContext is FileChangesItemViewModel && id == "files");
                var live = Card("w2");
                Assert.True(live.IsActive);
                // Its steps wait a moment, so work that ends at once never opens the card. No timer runs here.
                live.ActivityRevealDelay = TimeSpan.Zero;
                var work = (WorkCardViewModel)live.DataContext!;
                work.IsActive = false;
                work.IsActive = true;
                Dispatcher.UIThread.RunJobs();
                AssertChatCardSurface(live, "PART_Pill");
                foreach (var words in new[] { "Working on 2 actions", "1/2 done", "Run the device tests", "adb shell" })
                    Assert.Contains(live.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == words && text.IsEffectivelyVisible);
                var lone = Assert.Single(window.GetVisualDescendants().OfType<StrataTheme.Controls.StrataAiToolCall>(), row => row.IsEffectivelyVisible);
                AssertChatCardSurface(lone, "PART_Root");
                Assert.True(window.GetVisualDescendants().OfType<Border>()
                    .Single(border => border.Classes.Contains("single-step-line") && border.DataContext is WorkGroupViewModel { Id: "w3" }).IsVisible);

                // The files a turn changed follow its answer, with the lines they gained and lost.
                var changed = Card("files");
                Assert.True(Top(changed) >= Bottom(footer) - 0.5);
                foreach (var words in new[] { "1 file changed", "+14", "\u22125" })
                    Assert.Contains(changed.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == words && text.IsEffectivelyVisible);

                // Finished work folds behind one line. Opened, its cards are 40 dp pills, 48 dp apart.
                var fold = Assert.Single(window.GetVisualDescendants().OfType<StrataTheme.Controls.StrataTurnSummary>());
                Assert.Equal("Worked for 12s", fold.Label);
                Assert.True(fold.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "PART_Header").Bounds.Height >= 44);
                Assert.IsType<WorkSummaryItemViewModel>(fold.DataContext).OpenAround([
                    WorkCardViewModel.Create(TurnRows.RowOf(new() { Id = "w1", Label = "Finished 3 actions", Meta = "3/3 done", Icon = "edit" }), source: null)]);
                Assert.True(fold.IsExpanded);
                Thread.Sleep(100);
                Dispatcher.UIThread.RunJobs();
                var done = Card("w1");
                Assert.False(done.IsActive);
                Assert.InRange(done.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "PART_Pill").Bounds.Height, 38, 42);
                // Touch has no pointer to bring the chevron out, so it rests in view.
                Assert.True(done.GetVisualDescendants().OfType<StrataTheme.Controls.StrataLineIcon>().Single(icon => icon.Name == "PART_ExpandIcon").Opacity > 0.5);
            });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TranscriptTurnsAndNestedToolCallsRender(bool dark)
    {
        await Run(
            shell =>
            {
                shell.IsPaired = true;
                shell.Chat.Reset(Guid.NewGuid(), "Rendered");
                shell.Chat.ApplyTranscript(new RemoteTranscript
                {
                    ChatId = shell.Chat.ChatId,
                    Title = "Rendered",
                    Revision = 1,
                    Turns =
                    [
                        new RemoteTranscriptTurn
                        {
                            Id = "t1",
                            HasWorkCards = true,
                            Items =
                            [
                                new RemoteTranscriptItem { Id = "u1", Kind = RemoteProtocol.ItemKinds.User, Text = "hi" },
                                new RemoteTranscriptItem
                                {
                                    Id = "row",
                                    Kind = RemoteProtocol.ItemKinds.Activity,
                                    Cards =
                                    [
                                        new() { Id = "r1", Kind = RemoteProtocol.WorkCardKinds.Reasoning, Meta = "thinking" },
                                        new() { Id = "g1", Label = "Finished 2 actions", Icon = "mixed" },
                                        new() { Id = "s1", Kind = RemoteProtocol.WorkCardKinds.Step, Label = "Reading file", Icon = "read" },
                                        new()
                                        {
                                            Id = "term1", Kind = RemoteProtocol.WorkCardKinds.StepAtWork, Label = "Check the date", IsActive = true,
                                            Steps = [new() { Id = "term1", Name = "Check the date", Command = "Get-Date", Status = "InProgress" }]
                                        }
                                    ]
                                },
                                new RemoteTranscriptItem
                                {
                                    Id = "q1",
                                    Kind = RemoteProtocol.ItemKinds.Question,
                                    Question = new RemoteQuestion
                                    {
                                        QuestionId = "question-1",
                                        Text = "Pick one",
                                        Options = ["A", "B"],
                                        AllowFreeText = true
                                    }
                                },
                                new RemoteTranscriptItem
                                {
                                    Id = "file1",
                                    Kind = RemoteProtocol.ItemKinds.File,
                                    Attachments =
                                    [
                                        new RemoteAttachment
                                        {
                                            Path = @"C:\Temp\report.pdf",
                                            FileName = "report.pdf",
                                            Extension = "pdf"
                                        }
                                    ]
                                },
                                new RemoteTranscriptItem
                                {
                                    Id = "err1",
                                    Kind = RemoteProtocol.ItemKinds.Error,
                                    Text = "Something failed"
                                },
                                new RemoteTranscriptItem
                                {
                                    Id = "a1",
                                    Kind = RemoteProtocol.ItemKinds.Assistant,
                                    Text = "**done**",
                                    Sources =
                                    [
                                        new RemoteSource
                                        {
                                            Title = "Lumi docs",
                                            Snippet = "Verified source",
                                            Url = "https://example.test"
                                        }
                                    ]
                                }
                            ]
                        }
                    ]
                });

                shell.Chat.ApplyStatus(new RemoteChatStatus
                {
                    ChatId = shell.Chat.ChatId,
                    PlanContent = "# Plan\n\n- verify every mobile row"
                });
            },
            shell => new MobileShellView { DataContext = shell },
            (window, shell) =>
            {
                window.RequestedThemeVariant = dark
                    ? Avalonia.Styling.ThemeVariant.Dark : Avalonia.Styling.ThemeVariant.Light;
                Thread.Sleep(250);
                Dispatcher.UIThread.RunJobs();
                var transcript = window.GetVisualDescendants().OfType<ItemsControl>()
                    .Single(c => c.Name == "Transcript");

                Assert.Single(shell.Chat.Turns);
                Assert.Equal(9, shell.Chat.Turns[0].Items.Count);
                Assert.Contains(shell.Chat.Turns[0].Items, item => item is ReasoningCardViewModel);
                Assert.Contains(shell.Chat.Turns[0].Items, item => item is WorkGroupViewModel { IsSingleTool: true });
                Assert.Contains(shell.Chat.Turns[0].Items, item => item is QuestionItemViewModel);
                Assert.Contains(shell.Chat.Turns[0].Items, item => item is FileItemViewModel);
                Assert.Contains(shell.Chat.Turns[0].Items, item => item is ErrorItemViewModel);
                Assert.Contains(
                    shell.Chat.Turns[0].Items,
                    item => item is AssistantItemViewModel { HasSources: true });

                // The nested tool template is a second level of deferred content — the level that
                // could not resolve types at runtime. Reaching realized children proves it built.
                Assert.NotEmpty(transcript.GetVisualDescendants().OfType<Control>());
                Assert.NotEmpty(window.GetVisualDescendants().OfType<StrataTheme.Controls.StrataTerminalPreview>());
                Assert.NotEmpty(window.GetVisualDescendants().OfType<StrataTheme.Controls.StrataQuestionCard>());
                Assert.NotEmpty(window.GetVisualDescendants().OfType<StrataTheme.Controls.StrataFileAttachment>());
                var deliverable = Assert.Single(window.GetVisualDescendants()
                    .OfType<StrataTheme.Controls.StrataFileAttachment>(), file => file.Classes.Contains("transcript-file"));
                Assert.False(deliverable.IsCompact);
                Assert.False(deliverable.IsRemovable);
                // The desktop's file chip at touch size: a full target, sized to its name rather than
                // stretched into a row, with the file's type drawn as an icon rather than an emoji.
                Assert.True(deliverable.Bounds.Height >= 48);
                Assert.True(deliverable.Bounds.Width < 320);
                Assert.NotNull(deliverable.IconImage);
                AssertChatCardSurface(deliverable, "PART_Root");
                var fileName = Assert.Single(deliverable.GetVisualDescendants().OfType<TextBlock>(),
                    text => text.Name == "PART_FileName");
                Assert.Equal(14.5, fileName.FontSize);
                var fileOrigin = deliverable.TranslatePoint(default, window)!.Value;
                var answer = window.GetVisualDescendants().OfType<StrataTheme.Controls.StrataMarkdown>()
                    .Single(markdown => markdown.DataContext is AssistantItemViewModel);
                Assert.True(fileOrigin.Y >= answer.TranslatePoint(new Point(0, answer.Bounds.Height), window)!.Value.Y);
                foreach (var card in window.GetVisualDescendants().OfType<Control>()
                             .Where(control => control.IsEffectivelyVisible && control is StrataTheme.Controls.StrataAiToolCall
                                 or StrataTheme.Controls.StrataTerminalPreview))
                    AssertChatCardSurface(card, "PART_Root");
                foreach (var card in window.GetVisualDescendants().OfType<StrataTheme.Controls.StrataThink>().Where(control => control.IsEffectivelyVisible))
                    AssertChatCardSurface(card, "PART_Pill");
                // Sources open in place, onto the pages.
                var sources = window.GetVisualDescendants().OfType<StrataTheme.Controls.StrataThink>()
                    .Single(card => card.DataContext is Lumi.UI.AnswerSources);
                sources.IsExpanded = true;
                Dispatcher.UIThread.RunJobs();
                Assert.Single(sources.GetVisualDescendants().OfType<Button>(), row => row.Classes.Contains("transcript-row"));
                Assert.True(Assert.IsType<Lumi.UI.AnswerSources>(sources.DataContext).IsExpanded);
                Assert.Contains(sources.GetVisualDescendants().OfType<TextBlock>(), text => text.IsEffectivelyVisible && text.Text == "Verified source");

                shell.Chat.OpenRunSettingsSheetCommand.Execute(null);
                window.InvalidateMeasure();
                Dispatcher.UIThread.RunJobs();
                var planButton = window.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.Name == "PlanButton");
                Assert.True(planButton.IsEffectivelyVisible);
                planButton.Command!.Execute(planButton.CommandParameter);
                Assert.False(shell.Chat.IsRunSettingsSheetOpen);
                var planSheet = window.GetVisualDescendants().OfType<StrataTheme.Controls.StrataBottomSheet>()
                    .Single(sheet => sheet.Name == "PlanSheet");
                Assert.True(planSheet.IsOpen);
                Assert.IsType<ScrollViewer>(planSheet.Content);
            });
    }

    [Fact]
    public Task ScopedMobileStyles_StayWithTheirOwningViewsAndSheets() =>
        Run(
            shell =>
            {
                shell.IsPaired = true;
                shell.Chat.Reset(Guid.NewGuid(), "Scope");
                shell.Chat.ApplyTranscript(new RemoteTranscript
                {
                    ChatId = shell.Chat.ChatId, Revision = 1,
                    Turns =
                    [
                        new()
                        {
                            Id = "turn", HasWorkCards = true,
                            Items =
                            [
                                new()
                                {
                                    Id = "row", Kind = RemoteProtocol.ItemKinds.Activity,
                                    Cards = [new() { Id = "w1", Kind = RemoteProtocol.WorkCardKinds.Step, Label = "Reading file" }]
                                }
                            ]
                        }
                    ]
                });
                ((WorkCardViewModel)shell.Chat.Turns[0].Items[0]).IsExpanded = true;
            },
            shell =>
            {
                var view = new ChatDetailView { DataContext = shell };
                // Put decoys for ChatDetailView-internal styles inside ChatDetailView itself (outside
                // the transcript) so the assertions prove the tighter scope.
                var chatRoot = view.FindControl<Panel>("ChatRoot")!;
                chatRoot.Children.Add(new Border { Name = "ForeignWell", Classes = { "transcript-well" } });
                chatRoot.Children.Add(new Button { Name = "ForeignTranscriptChip", Classes = { "transcript-chip" }, Content = "Other" });
                return new StackPanel
                {
                    Children =
                    {
                        view,
                        new Border { Name = "ForeignGroupCard", Classes = { "group-card" } },
                        new Button { Name = "ForeignComposerModel", Classes = { "composer-model" }, Content = "Other" }
                    }
                };
            },
            (window, _) =>
            {
                var view = window.GetVisualDescendants().OfType<ChatDetailView>().Single();
                var foreignCard = window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "ForeignGroupCard");
                var foreignWell = view.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "ForeignWell");
                var foreignModel = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ForeignComposerModel");
                var foreignChip = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ForeignTranscriptChip");

                // Unrelated controls outside their owning view/sheet keep default styling.
                Assert.Equal(default, foreignCard.CornerRadius);
                Assert.Equal(default, foreignWell.CornerRadius);
                Assert.Equal(default, foreignWell.Padding);
                Assert.NotEqual(new Thickness(10, 0, 8, 0), foreignModel.Padding);
                Assert.NotEqual(new CornerRadius(19), foreignChip.CornerRadius);

                // Intended controls inside ChatDetailView and its transcript keep their styling.
                var modelBtn = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ComposerModelButton");
                Assert.Equal(new Thickness(10, 0, 8, 0), modelBtn.Padding);
                var well = view.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "SingleToolDetails");
                Assert.Equal(new CornerRadius(10), well.CornerRadius);
                Assert.Equal(new Thickness(12, 10, 12, 11), well.Padding);
            });

    [Fact]
    public Task LibraryActionsButton_KeepsFloatingGlassStyling() =>
        Run(
            shell =>
            {
                shell.Library.Section = LibrarySection.Jobs;
                shell.Library.Apply(new RemoteLibrary
                {
                    Jobs = [new RemoteJob { Id = Guid.NewGuid(), Name = "Daily check", IsEnabled = true }]
                });
                shell.Library.OpenEntryCommand.Execute(shell.Library.Entries.Single());
            },
            shell => new LibraryView { DataContext = shell.Library },
            (window, _) =>
            {
                var actionsBtn = window.GetVisualDescendants().OfType<Button>()
                    .Single(b => b.Name == "LibraryViewerActionsButton");
                Assert.True(actionsBtn.IsEffectivelyVisible);
                Assert.Equal(new CornerRadius(22), actionsBtn.CornerRadius);
                Assert.Equal(new Thickness(1), actionsBtn.BorderThickness);
                Assert.True(actionsBtn.TryFindResource("Brush.FloatingGlass", actionsBtn.ActualThemeVariant, out var expectedBg));
                Assert.Same(expectedBg, actionsBtn.Background);
            });
}
