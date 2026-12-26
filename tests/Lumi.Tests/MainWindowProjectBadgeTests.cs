using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.UI;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using Lumi.Views;
using Lumi.Views.Controls;
using Xunit;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class MainWindowProjectBadgeTests
{
    [Theory]
    [InlineData("Lumi", null, false)]
    [InlineData("Fluent Search", null, false)]
    [InlineData("A project name that is much too long to fit inside the chats sidebar", null, true)]
    [InlineData("A project name that is much too long to fit inside the chats sidebar",
        "An important tag with a long name", true)]
    public async Task ProjectAndTagFitOnTheirOwnLineBelowTheChatTitle(
        string projectName, string? tagName, bool shouldTrim)
    {
        using var session = HeadlessTestSession.Start(typeof(SkiaHeadlessTestApp));

        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var project = new Project { Name = projectName };
            var tag = tagName is null ? null : new ChatTag { Name = tagName };
            var chat = new Chat
            {
                Title = "Project layout",
                ProjectId = project.Id,
                TagId = tag?.Id,
            };
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    IsOnboarded = true,
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false,
                },
                Projects = [project],
                Chats = [chat],
            };
            if (tag is not null)
                data.ChatTags.Add(tag);

            using var viewModel = new MainViewModel(
                new DataStore(data),
                TestCopilot.Shared,
                new UpdateService(),
                startBackgroundJobs: false,
                initializeCopilotOnStartup: false);
            var window = new MainWindow
            {
                DataContext = viewModel,
                Width = 1100,
                Height = 820,
            };

            window.Show();
            try
            {
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                window.UpdateLayout();

                Assert.Equal(TextRenderingMode.Unspecified,
                    TextOptions.GetTextRenderingMode(window.FindControl<Panel>("SidebarChat")!));
                Assert.Equal(TextRenderingMode.Unspecified,
                    TextOptions.GetTextRenderingMode(window.FindControl<Panel>("SidebarJobs")!));
                Assert.Equal(TextRenderingMode.Antialias,
                    TextOptions.GetTextRenderingMode(window.FindControl<Border>("SidebarBorder")!));
                Assert.Equal(TextRenderingMode.Unspecified, TextOptions.GetTextRenderingMode(window));

                var row = window.GetVisualDescendants()
                    .OfType<ListBoxItem>()
                    .Single(item => ReferenceEquals(item.DataContext, chat));
                var projectBadge = row.GetVisualDescendants()
                    .OfType<Border>()
                    .Single(border => border.Name == "ProjectBadge");
                var label = AssertLabelFits(projectBadge);

                Assert.Equal(projectName, label.Text);
                Assert.Null(projectBadge.Background);
                Assert.Equal(tagName is null ? projectName : $"{projectName} · {tagName}", AutomationProperties.GetHelpText(row));
                Assert.Equal(shouldTrim, label.TextLayout.TextLines.Any(line => line.HasCollapsed));

                var badgeOffset = projectBadge.TranslatePoint(default, row);
                Assert.NotNull(badgeOffset);
                Assert.True(badgeOffset.Value.X + projectBadge.Bounds.Width
                    <= row.Bounds.Width - row.Padding.Right + 1);

                var title = row.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Name == "ChatTitleText");
                var titleOffset = title.TranslatePoint(default, row)!.Value;
                var heading = window.FindControl<ItemsControl>("ChatGroupsHost")!.GetVisualDescendants()
                    .OfType<TextBlock>().Single(t => t.Classes.Contains("chat-group"));
                Assert.Equal(heading.TranslatePoint(default, window)!.Value.X,
                    title.TranslatePoint(default, window)!.Value.X, 1);
                Assert.Equal(titleOffset.X, badgeOffset.Value.X, 1);
                Assert.True(badgeOffset.Value.Y >= titleOffset.Y + title.Bounds.Height);
                var tagBadge = row.GetVisualDescendants()
                    .OfType<Border>()
                    .Single(border => border.Name == "ChatTagBadge");
                Assert.Equal(tag is not null, tagBadge.IsVisible);
                if (tag is not null)
                {
                    var tagLabel = AssertLabelFits(tagBadge);
                    Assert.Contains(tagLabel.TextLayout.TextLines, line => line.HasCollapsed);
                    var tagOffset = tagBadge.TranslatePoint(default, row);
                    Assert.NotNull(tagOffset);
                    Assert.True(badgeOffset.Value.X + projectBadge.Bounds.Width <= tagOffset.Value.X);
                    Assert.True(tagOffset.Value.X + tagBadge.Bounds.Width
                        <= row.Bounds.Width - row.Padding.Right + 1,
                        "The tag must trim inside the row instead of running past it.");
                }

                var surface = row.GetVisualDescendants().OfType<Border>()
                    .Single(border => border.Name == "LayoutRoot");
                surface.Transitions = null;
                Assert.Equal(FontWeight.Normal, title.FontWeight);
                chat.HasUnreadMessages = true;
                Assert.Equal(FontWeight.SemiBold, title.FontWeight);
                row.IsSelected = true;
                if (viewModel.OpenChatCommand.ExecutionTask is { } opening)
                    await opening;
                Assert.Equal(FontWeight.Normal, title.FontWeight);
                Assert.True(window.TryFindResource("Brush.SubtlePressed", window.ActualThemeVariant, out var selection));
                Assert.Equal(Assert.IsAssignableFrom<ISolidColorBrush>(selection).Color,
                    Assert.IsAssignableFrom<ISolidColorBrush>(surface.Background).Color);
                var marker = row.GetVisualDescendants().OfType<Border>()
                    .Single(border => border.Name == "PART_SelectedPipe");
                Assert.True(marker.IsVisible);
                Assert.Equal(1, marker.Opacity);

                chat.IsRunning = true;
                window.UpdateLayout();
                var dot = row.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "BusyIndicator");
                Assert.True(dot.IsEffectivelyVisible);
                var left = dot.TranslatePoint(default, row)!.Value.X;
                var titleStart = title.TranslatePoint(default, row)!.Value.X;
                Assert.Equal(titleOffset.X, titleStart, 1);
                Assert.True(left - titleStart - title.Bounds.Width >= dot.Bounds.Width, "Leave a dot's width after the title.");
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task CompactHidesDetailsWithoutTakingTitleWidth_AndClearingTheFilterRestoresTheList()
    {
        using var session = HeadlessTestSession.Start(typeof(SkiaHeadlessTestApp));
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var work = new Project { Name = "Fluent Search" };
            var lumi = new Project { Name = "Lumi" };
            var tag = new ChatTag { Name = "Review" };
            var now = DateTimeOffset.Now;
            var rows = Enumerable.Range(0, 36).Select(i => new Chat
            {
                Title = $"Chat {i}", UpdatedAt = now.AddSeconds(-i),
                Messages = [new() { Role = "user", Content = "Example" }]
            }).ToList();
            var source = rows[12];
            var destination = rows[4];
            destination.ProjectId = work.Id;
            var longChat = rows[10];
            longChat.ProjectId = work.Id;
            longChat.TagId = tag.Id;
            longChat.Title = "Compare indexing on internal and removable storage after the latest update";
            var tagged = rows[13];
            tagged.ProjectId = lumi.Id;
            tagged.TagId = tag.Id;
            tagged.HasUnreadMessages = true;
            tagged.Title = "Keep drafts when switching between chats";
            var data = new AppData
            {
                Projects = [work, lumi], ChatTags = [tag], Chats = rows,
                Settings = new UserSettings { IsOnboarded = true, AutoSaveChats = false, ShowAnimations = false }
            };
            using var vm = new MainViewModel(new DataStore(data), TestCopilot.Shared, new UpdateService(),
                startBackgroundJobs: false, initializeCopilotOnStartup: false);
            var window = new MainWindow { DataContext = vm, Width = 980, Height = 660 };
            window.Show();
            try
            {
                async Task Settle()
                {
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    window.UpdateLayout();
                }
                await vm.OpenChatByIdAsync(source.Id);
                await Settle();
                var sidebar = window.FindControl<Border>("SidebarBorder")!;
                var scroll = window.FindControl<ScrollViewer>("ChatListScroller")!;
                var scope = window.FindControl<TextBlock>("ProjectSwitchTitleText")!;
                var row = scroll.GetVisualDescendants().OfType<ListBoxItem>().Single(x => x.DataContext == tagged);
                var title = row.GetVisualDescendants().OfType<TextBlock>().Single(x => x.Name == "ChatTitleText");
                var projectLabel = row.GetVisualDescendants().OfType<Border>().Single(x => x.Name == "ProjectBadge");
                var tagBadge = row.GetVisualDescendants().OfType<Border>().Single(x => x.Name == "ChatTagBadge");
                var longRow = scroll.GetVisualDescendants().OfType<ListBoxItem>().Single(x => x.DataContext == longChat);
                var longTitle = longRow.GetVisualDescendants().OfType<TextBlock>().Single(x => x.Name == "ChatTitleText");
                var longBadge = longRow.GetVisualDescendants().OfType<Border>().Single(x => x.Name == "ProjectBadge");
                var plainRow = scroll.GetVisualDescendants().OfType<ListBoxItem>().Single(x => x.DataContext == source);
                foreach (var width in new[] { 420, 280, 240 })
                {
                    sidebar.Width = width;
                    await Settle();
                    Assert.DoesNotContain(scope.TextLayout.TextLines, line => line.HasCollapsed);
                    Assert.DoesNotContain(AssertLabelFits(projectLabel).TextLayout.TextLines, line => line.HasCollapsed);
                    Assert.DoesNotContain(AssertLabelFits(tagBadge).TextLayout.TextLines, line => line.HasCollapsed);
                    Assert.True(projectLabel.IsEffectivelyVisible);
                    Assert.True(row.Bounds.Height > plainRow.Bounds.Height);
                    Assert.Equal(width < 420, Assert.Single(title.TextLayout.TextLines).HasCollapsed);
                    Assert.True(Assert.Single(longTitle.TextLayout.TextLines).HasCollapsed);
                    Assert.True(longBadge.TranslatePoint(default, longTitle)!.Value.Y >= longTitle.Bounds.Height);
                    var tagPoint = tagBadge.TranslatePoint(default, projectLabel)!.Value;
                    Assert.True(tagPoint.X >= projectLabel.Bounds.Width);
                    Assert.Equal(0, tagPoint.Y, 1);
                    var titleWidth = longTitle.Bounds.Width;

                    vm.SettingsVM.IsCompactDensity = true;
                    await Settle();
                    Assert.False(projectLabel.IsEffectivelyVisible);
                    Assert.False(tagBadge.IsEffectivelyVisible);
                    Assert.Equal("Lumi · Review", AutomationProperties.GetHelpText(row));
                    Assert.Equal(plainRow.Bounds.Height, row.Bounds.Height);
                    Assert.Equal(titleWidth, longTitle.Bounds.Width);
                    vm.SettingsVM.IsCompactDensity = false;
                    await Settle();
                }

                scroll.Offset = new Vector(0, 280);
                await Settle();
                var offset = scroll.Offset;
                Assert.True(offset.Y > 0);
                new ButtonAutomationPeer(window.FindControl<Button>("ProjectSwitchButton")!).Invoke();
                await Settle();
                var project = window.FindControl<ChatFilterShelf>("ProjectSwitchRevealHost")!.Choices.FindControl<ItemsControl>("ProjectFilterResults")!.GetVisualDescendants()
                    .OfType<Button>().Single(b => b.Tag is ChatFilterOption entry && entry.Id == work.Id);
                new ButtonAutomationPeer(project).Invoke();
                await Settle();
                Assert.Equal(work.Id, vm.SelectedProjectFilter);
                Assert.Same(destination, vm.ChatVM.CurrentChat);
                Assert.Equal(work.Name, scope.Text);
                Assert.DoesNotContain(scope.TextLayout.TextLines, line => line.HasCollapsed);

                var clear = window.FindControl<Button>("ClearProjectFilterButton")!;
                var filter = window.FindControl<Panel>("ProjectSwitcherRoot")!;
                var center = clear.TranslatePoint(new Point(clear.Bounds.Width / 2, clear.Bounds.Height / 2), filter)!.Value;
                Assert.Equal(filter.Bounds.Height / 2, center.Y, 1.0);
                Assert.Equal(clear.Bounds.Width / 2, filter.Bounds.Width - center.X, 1.0);
                new ButtonAutomationPeer(clear).Invoke();
                await Settle();
                Assert.Null(vm.SelectedProjectFilter);
                Assert.Same(source, vm.ChatVM.CurrentChat);
                Assert.Equal(offset, scroll.Offset);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task CompanionAndPinsStayVisibleAboveTheDatedChatsInBothDensities()
    {
        using var session = HeadlessTestSession.Start(typeof(SkiaHeadlessTestApp));
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var companion = new Chat { IsCompanion = true, UpdatedAt = DateTimeOffset.Now, MessageCount = 2 };
            var pinned = new Chat { Title = "First", IsPinned = true, HasUnreadMessages = true };
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    IsOnboarded = true, AutoSaveChats = false, ShowAnimations = false,
                    MyLumi = new() { ChatId = companion.Id, Enabled = true }
                },
                Chats = [companion, pinned, new() { Title = "Second" }]
            };
            using var vm = new MainViewModel(new DataStore(data), TestCopilot.Shared, new UpdateService(),
                startBackgroundJobs: false, initializeCopilotOnStartup: false);
            var window = new MainWindow { DataContext = vm, Width = 980, Height = 660 };
            window.Show();
            try
            {
                var groupList = window.FindControl<ItemsControl>("ChatGroupsHost")!;
                var friend = window.FindControl<CompanionRow>("MyLumiRow")!;
                var header = window.FindControl<Button>("ProjectSwitchButton")!;
                var preview = friend.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Name == "MyLumiRowPreview");
                Assert.Equal(Loc.MyLumi_RowEmpty, preview.Text);
                // Opening a stored chat loads its tail without replacing the chat object.
                companion.Messages.Add(new() { Role = "assistant", Content = "How about burgers and a movie?" });
                Assert.True(await vm.OpenChatByIdAsync(companion.Id));
                foreach (var compact in new[] { false, true })
                {
                    vm.SettingsVM.IsCompactDensity = compact;
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    window.UpdateLayout();
                    Assert.True(friend.IsEffectivelyVisible);
                    Assert.Equal(vm.MyLumi.Profile.DisplayName, friend.DisplayName);
                    Assert.Equal("How about burgers and a movie?", preview.Text);
                    Assert.Equal(vm.MyLumi.TimeText, friend.Time);
                    Assert.True(friend.TranslatePoint(default, header)!.Value.Y + friend.Bounds.Height <= 0);
                    var first = groupList.GetVisualDescendants().OfType<ListBoxItem>().First();
                    Assert.Same(pinned, first.DataContext);
                    Assert.DoesNotContain(groupList.GetVisualDescendants().OfType<TextBlock>(),
                        t => t.IsEffectivelyVisible && t.Text == Loc.ChatGroup_Pinned);
                    var pin = first.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ChatPinButton");
                    var dot = first.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "UnreadIndicator");
                    var title = first.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "ChatTitleText");
                    Assert.True(pin.IsEffectivelyVisible && dot.IsEffectivelyVisible);
                    Assert.True(pin.TranslatePoint(default, title)!.Value.X >= title.Bounds.Width);
                    Assert.True(dot.TranslatePoint(default, pin)!.Value.X >= pin.Bounds.Width / 2);
                }
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(240)]
    [InlineData(302)]
    [InlineData(420)]
    public async Task TheChatSidebarStartsAndEndsOnTwoLines_WithEveryStateInOneColumn(double width)
    {
        using var session = HeadlessTestSession.Start(typeof(SkiaHeadlessTestApp));
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var project = new Project { Name = "Lumi" };
            var now = DateTimeOffset.Now;
            var companion = new Chat { IsCompanion = true, UpdatedAt = now, MessageCount = 2, HasUnreadMessages = true };
            Chat Chat(string title, Action<Chat>? state = null)
            {
                var chat = new Chat { Title = title, ProjectId = project.Id, UpdatedAt = now = now.AddSeconds(-1) };
                state?.Invoke(chat);
                return chat;
            }
            var pinned = Chat("Pinned", chat => chat.IsPinned = true);
            var idle = Chat("Idle");
            Chat[] states =
            [
                Chat("Working", chat => chat.IsRunning = true), Chat("Unread", chat => chat.HasUnreadMessages = true),
                Chat("Needs you", chat => chat.IsAwaitingInput = true), Chat("Paused", chat => { chat.IsRunning = true; chat.IsPaused = true; }),
                Chat("Background", chat => chat.IsSessionActive = true),
                Chat("Paused, needs you", chat => chat.IsPaused = chat.IsAwaitingInput = true),
            ];
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    IsOnboarded = true, AutoSaveChats = false, ShowAnimations = false,
                    MyLumi = new() { ChatId = companion.Id, Enabled = true }
                },
                Projects = [project], Chats = [companion, pinned, idle, .. states]
            };
            using var vm = new MainViewModel(new DataStore(data), TestCopilot.Shared, new UpdateService(),
                startBackgroundJobs: false, initializeCopilotOnStartup: false);
            var window = new MainWindow { DataContext = vm, Width = 1100, Height = 820 };
            window.Show();
            try
            {
                var sidebar = window.FindControl<Border>("SidebarBorder")!;
                sidebar.Width = width;
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                window.UpdateLayout();

                double Left(Visual part) => part.TranslatePoint(default, sidebar)!.Value.X;
                double Right(Visual part) => Left(part) + part.Bounds.Width;
                double Center(Visual part) => (Left(part) + Right(part)) / 2;
                T Named<T>(string name) where T : Control => window.GetVisualDescendants().OfType<T>().First(part => part.Name == name);
                var list = Named<ItemsControl>("ChatGroupsHost");
                ListBoxItem Row(Chat chat) => list.GetVisualDescendants().OfType<ListBoxItem>().Single(row => row.DataContext == chat);
                T In<T>(Chat chat, Func<T, bool> match) where T : Control => Row(chat).GetVisualDescendants().OfType<T>().Single(match);

                var starts = new List<Visual>
                {
                    Named<Panel>("SidebarToggleGlyph"), Named<TextBlock>("ProjectSwitchTitleText"),
                    Named<Button>("MyLumiRow").GetVisualDescendants().OfType<CompanionAvatarView>().Single(),
                    list.GetVisualDescendants().OfType<TextBlock>().First(text => text.IsEffectivelyVisible && text.Classes.Contains("chat-group")),
                };
                starts.AddRange(new[] { pinned, idle }.Concat(states).Select(chat => In<TextBlock>(chat, text => text.Name == "ChatTitleText")));
                Assert.All(starts, part => Assert.Equal(18, Left(part), 1.0));

                var pin = In<Button>(pinned, button => button.Name == "ChatPinButton");
                Assert.All(new Visual[]
                {
                    Named<TextBlock>("UnreadSummaryLabel"), Named<TextBlock>("MyLumiRowTime"),
                    pin.GetVisualDescendants().OfType<PathIcon>().Single(),
                    In<TextBlock>(idle, text => text.Name == "ChatTitleText")
                }, part => Assert.Equal(width - 18, Right(part), 1.0));

                // New chat, the pins and every state share one column.
                var column = Center(Named<Button>("SidebarNewChatButton"));
                Assert.Equal(column, Center(pin), 1.0);
                Assert.Equal(column, Center(Named<Border>("MyLumiUnreadDot")), 1.0);
                Assert.All(states, chat =>
                {
                    var state = Assert.Single(In<Panel>(chat, panel => panel.Classes.Contains("chat-state")).Children, mark => mark.IsVisible);
                    Assert.Equal(column, Center(state), 1.0);
                    Assert.Equal(Row(chat).Bounds.Height / 2,
                        state.TranslatePoint(new Point(0, state.Bounds.Height / 2), Row(chat))!.Value.Y, 1.0);
                });
                Assert.False(In<Panel>(idle, panel => panel.Classes.Contains("chat-state")).IsVisible);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ARowRecycledWhileItsStateChangesKeepsTheSidebarsStyles()
    {
        using var session = HeadlessTestSession.Start(typeof(SkiaHeadlessTestApp));
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var now = DateTimeOffset.Now;
            var chats = Enumerable.Range(0, 3).Select(i => new Chat { Title = $"Chat {i}", UpdatedAt = now.AddSeconds(-10 - i) }).ToList();
            var data = new AppData
            {
                Settings = new UserSettings { IsOnboarded = true, AutoSaveChats = false, ShowAnimations = false },
                Chats = [.. chats]
            };
            using var vm = new MainViewModel(new DataStore(data), TestCopilot.Shared, new UpdateService(),
                startBackgroundJobs: false, initializeCopilotOnStartup: false);
            var window = new MainWindow { DataContext = vm, Width = 980, Height = 660 };
            window.Show();
            try
            {
                async Task Settle()
                {
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    window.UpdateLayout();
                }
                await Settle();

                // A chat starts working in the same frame that newer chats push its row down the list.
                foreach (var chat in chats)
                    chat.IsRunning = true;
                data.Chats.AddRange(Enumerable.Range(0, 5).Select(i => new Chat { Title = $"Newer {i}", UpdatedAt = now.AddSeconds(i) }));
                vm.RefreshChatList();
                await Settle();

                var rows = window.FindControl<ItemsControl>("ChatGroupsHost")!.GetVisualDescendants().OfType<ListBoxItem>().ToList();
                Assert.Equal(8, rows.Count);
                Assert.All(rows, row =>
                {
                    Assert.Equal(rows[0].Margin, row.Margin);
                    Assert.Equal(rows[0].Padding, row.Padding);
                    Assert.Equal(((Chat)row.DataContext!).Title, AutomationProperties.GetName(row));
                });
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task RetitlingATaggedChatTypesTheTitleNotTheTag()
    {
        using var session = HeadlessTestSession.Start(typeof(SkiaHeadlessTestApp));

        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var tag = new ChatTag { Name = "Bug" };
            var chat = new Chat { Title = "Untitled chat", TagId = tag.Id };
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    IsOnboarded = true,
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false,
                },
                Chats = [chat],
            };
            data.ChatTags.Add(tag);

            using var viewModel = new MainViewModel(
                new DataStore(data),
                TestCopilot.Shared,
                new UpdateService(),
                startBackgroundJobs: false,
                initializeCopilotOnStartup: false);
            var window = new MainWindow
            {
                DataContext = viewModel,
                Width = 1100,
                Height = 820,
            };

            window.Show();
            try
            {
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                window.UpdateLayout();
                var row = window.GetVisualDescendants()
                    .OfType<ListBoxItem>()
                    .Single(item => ReferenceEquals(item.DataContext, chat));
                var title = row.GetVisualDescendants().OfType<TextBlock>()
                    .Single(text => text.Name == "ChatTitleText");
                var tagLabel = row.GetVisualDescendants().OfType<Border>()
                    .Single(border => border.Name == "ChatTagBadge")
                    .GetVisualDescendants().OfType<TextBlock>().Single();

                // A generated title is typed into the sidebar row, 30 ms a character. The binding shows the
                // whole title at once, so only a partial value proves the typing reached the title.
                var shown = new List<string?>();
                title.PropertyChanged += (_, e) =>
                {
                    if (e.Property == TextBlock.TextProperty)
                        shown.Add(e.NewValue as string);
                };
                bool TypedIntoTitle() => shown.Any(text =>
                    text is { Length: > 0 and < 7 } && "Renamed".StartsWith(text, StringComparison.Ordinal));

                typeof(ChatViewModel)
                    .GetMethod("ApplyChatTitle", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(viewModel.ChatVM, [chat, "Renamed", null]);
                var typing = Stopwatch.StartNew();
                while (typing.ElapsedMilliseconds < 5000 && (!TypedIntoTitle() || title.Text != "Renamed"))
                    await Task.Delay(25);

                Assert.True(TypedIntoTitle(), "The new title should be typed into the row's title.");
                Assert.Equal("Renamed", title.Text);
                Assert.Equal("Bug", tagLabel.Text);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    private static TextBlock AssertLabelFits(Border badge)
    {
        Assert.True(badge.IsVisible);
        Assert.True(badge.Bounds.Width > 0);
        var label = badge.GetVisualDescendants().OfType<TextBlock>().Single();
        var offset = label.TranslatePoint(default, badge);
        Assert.NotNull(offset);
        Assert.True(offset.Value.X >= badge.Padding.Left);
        Assert.True(offset.Value.X + label.Bounds.Width
            <= badge.Bounds.Width - badge.Padding.Right + 1,
            $"Label extends past its space: label right={offset.Value.X + label.Bounds.Width}, available width={badge.Bounds.Width}.");
        Assert.True(label.TextLayout.Width <= label.Bounds.Width + 1);
        return label;
    }
}
