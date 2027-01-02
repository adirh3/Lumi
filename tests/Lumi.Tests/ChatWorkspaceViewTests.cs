using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.LogicalTree;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using Lumi.Views;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class ChatWorkspaceViewTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DetachedWindowRestoresOnlyAnOpenBrowserAndKeepsItsToggleWorking(bool wasOpen)
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var data = CreateAppData();
            var chat = new Chat { Title = "Chat with a browser" };
            data.Chats.Add(chat);
            var store = new DataStore(data);
            using var chatVm = new ChatViewModel(store, TestCopilot.Shared) { CurrentChat = chat };
            chatVm.GetOrCreateBrowserService(chat.Id);
            chatVm.HasUsedBrowser = true;
            chatVm.IsBrowserOpen = wasOpen;
            using var windowVm = new ChatWindowViewModel(chatVm);
            var window = new ChatWindow(store, windowVm);
            window.Show();
            try
            {
                await WaitForBrowserStateAsync(wasOpen);
                var workspace = window.FindControl<ChatWorkspaceView>("DetachedChatView")!;
                Assert.Equal(wasOpen, workspace.IsBrowserOpen);
                Assert.Equal(wasOpen, chatVm.IsBrowserOpen);

                chatVm.ToggleBrowserVisibilityCommand.Execute(null);
                await WaitForBrowserStateAsync(!wasOpen);
                Assert.Equal(!wasOpen, workspace.IsBrowserOpen);
                Assert.Equal(!wasOpen, chatVm.IsBrowserOpen);

                chatVm.ToggleBrowserVisibilityCommand.Execute(null);
                await WaitForBrowserStateAsync(wasOpen);
                Assert.Equal(wasOpen, workspace.IsBrowserOpen);
                Assert.Equal(wasOpen, chatVm.IsBrowserOpen);
                Assert.NotNull(chatVm.GetBrowserServiceForChat(chat.Id));

                async Task WaitForBrowserStateAsync(bool expected)
                {
                    var deadline = DateTime.UtcNow.AddSeconds(3);
                    await PumpAsync();
                    while (chatVm.IsBrowserOpen != expected && DateTime.UtcNow < deadline)
                    {
                        await Task.Delay(10);
                        await PumpAsync();
                    }
                }
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("he")]
    public async Task DetachedWindowShowsTheSharedHeaderAndOwnsItsRenameDialog(string language)
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            Loc.Load(language);
            var data = CreateAppData();
            var chat = new Chat { Title = "A separate chat" };
            data.Chats.Add(chat);
            var store = new DataStore(data);
            using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService());
            using var chatVm = new ChatViewModel(store, TestCopilot.Shared) { CurrentChat = chat };
            using var windowVm = new ChatWindowViewModel(chatVm, main);
            var window = new ChatWindow(store, windowVm)
            {
                FlowDirection = Loc.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
            };
            window.Show();
            try
            {
                await PumpAsync();
                window.UpdateLayout();
                var workspace = window.FindControl<ChatWorkspaceView>("DetachedChatView")!;
                var view = workspace.ChatView!;
                var shell = view.FindControl<StrataTheme.Controls.StrataChatShell>("ChatShell")!;
                var header = shell.GetVisualDescendants().OfType<Border>()
                    .Single(border => border.Name == "PART_HeaderChrome");
                var title = view.FindControl<Button>("ChatTitleButton")!;
                Assert.True(workspace.UseChatIslandChrome);
                Assert.DoesNotContain("flat-window", shell.Classes);
                Assert.True(header.IsVisible);
                Assert.True(title.IsVisible);
                Assert.True(header.Bounds.Height > 0);
                Assert.Equal(chat.Title, view.FindControl<Button>("ChatTitleButton")!.GetLogicalDescendants().OfType<TextBlock>().First(text => text.Name == "ChatTitleText").Text);

                var menu = Assert.IsType<MenuFlyout>(title.Flyout);
                menu.ShowAt(title);
                await PumpAsync();
                var items = menu.Items.OfType<MenuItem>().ToDictionary(item => item.Name!);
                Assert.False(items["ChatTitleNewWindowItem"].IsVisible);
                var pin = items["ChatTitlePinItem"];
                pin.Command!.Execute(pin.CommandParameter);
                Assert.True(chat.IsPinned);
                Assert.NotNull(Assert.IsType<PathIcon>(pin.Icon).Data);
                var rename = items["ChatTitleRenameItem"];
                Assert.NotNull(Assert.IsType<PathIcon>(rename.Icon).Data);
                menu.Hide();
                rename.Command!.Execute(rename.CommandParameter);
                await PumpAsync();
                Assert.True(window.FindControl<Panel>("RenameOverlay")!.IsVisible);
                Assert.Null(main.RenamingChat);
                var editor = window.FindControl<TextBox>("RenameTextBox")!;
                Assert.True(editor.IsFocused);
                Assert.Equal(chat.Title.Length, editor.SelectionEnd);

                windowVm.RenamingTitle = "Renamed in this window";
                editor.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
                await PumpAsync();
                Assert.False(windowVm.IsRenaming);
                Assert.Equal("Renamed in this window", window.Title);
                Assert.Equal(window.Title, view.FindControl<Button>("ChatTitleButton")!.GetLogicalDescendants().OfType<TextBlock>().First(text => text.Name == "ChatTitleText").Text);

                windowVm.StartRenameChatCommand.Execute(chat);
                windowVm.RenamingTitle = "Discard this";
                editor.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
                Assert.False(windowVm.IsRenaming);
                Assert.Equal("Renamed in this window", chat.Title);
            }
            finally
            {
                window.Close();
                Loc.Load("en");
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DetachedDialogsHidePageContentWithoutClosingTheBrowser(bool rename)
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var store = new DataStore(CreateAppData());
            var chat = new Chat { Title = "Browser and dialog" };
            using var chatVm = new ChatViewModel(store, TestCopilot.Shared) { CurrentChat = chat };
            chatVm.GetOrCreateBrowserService(chat.Id);
            chatVm.IsBrowserOpen = true;
            using var windowVm = new ChatWindowViewModel(chatVm);
            var window = new ChatWindow(store, windowVm);
            window.Show();
            try
            {
                await PumpAsync();
                var workspace = window.FindControl<ChatWorkspaceView>("DetachedChatView")!;
                var page = workspace.FindControl<ContentControl>("WorkspacePageHost")!;
                Assert.True(workspace.IsBrowserOpen);
                Assert.True(page.IsEffectivelyVisible);

                if (rename)
                    windowVm.StartRenameChatCommand.Execute(chat);
                else
                    windowVm.IsWorktreeDeleteDialogOpen = true;
                await PumpAsync();
                Assert.False(workspace.IsPageContentVisible);
                Assert.False(page.IsEffectivelyVisible);
                Assert.True(workspace.IsBrowserOpen);
                Assert.True(chatVm.IsBrowserOpen);

                if (rename)
                    windowVm.CancelRenameChatCommand.Execute(null);
                else
                    windowVm.CancelDeleteWorktreeDialogCommand.Execute(null);
                await PumpAsync();
                Assert.True(workspace.IsPageContentVisible);
                Assert.True(page.IsEffectivelyVisible);
                Assert.True(workspace.IsBrowserOpen);
                Assert.True(chatVm.IsBrowserOpen);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ProjectShelfMakesRoomOverTheBrowserWithoutClosingIt()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var data = CreateAppData();
            data.Settings.IsOnboarded = true;
            data.Settings.ShowAnimations = false;
            data.Projects.Add(new Project { Name = "Work" });
            var chat = new Chat { Title = "Browser" };
            data.Chats.Add(chat);
            using var vm = new MainViewModel(new DataStore(data), TestCopilot.Shared, new UpdateService(),
                startBackgroundJobs: false, initializeCopilotOnStartup: false);
            var window = new MainWindow { DataContext = vm };
            window.Show();
            try
            {
                window.Width = 980;
                Assert.True(await vm.OpenChatByIdAsync(chat.Id));
                vm.ChatVM.GetOrCreateBrowserService(chat.Id);
                vm.ChatVM.RequestShowBrowser();
                var workspace = window.FindControl<ChatWorkspaceView>("ChatContentGrid")!;
                var page = workspace.FindControl<ContentControl>("WorkspacePageHost")!;
                var trigger = new ButtonAutomationPeer(window.FindControl<Button>("ProjectSwitchButton")!);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                while (!vm.ChatVM.IsBrowserOpen)
                    await Task.Delay(10, timeout.Token);
                await PumpAsync();
                Assert.True(page.IsEffectivelyVisible);

                trigger.Invoke();
                await PumpAsync();
                var shelf = window.FindControl<Border>("ProjectSwitchRevealHost")!;
                Assert.True(shelf.IsEffectivelyVisible);
                Assert.False(page.IsEffectivelyVisible);
                Assert.True(workspace.IsBrowserOpen);
                trigger.Invoke();
                await PumpAsync();
                Assert.True(page.IsEffectivelyVisible);
                Assert.True(vm.ChatVM.IsBrowserOpen);

                window.Width = 1720;
                await PumpAsync();
                trigger.Invoke();
                await PumpAsync();
                Assert.True(shelf.IsEffectivelyVisible);
                Assert.True(page.IsEffectivelyVisible);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task FullScreenViewerHidesPageContentWithoutClosingTheBrowser()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var store = new DataStore(CreateAppData());
            var chat = new Chat { Title = "Browser and image" };
            using var chatVm = new ChatViewModel(store, TestCopilot.Shared) { CurrentChat = chat };
            chatVm.GetOrCreateBrowserService(chat.Id);
            chatVm.IsBrowserOpen = true;
            using var windowVm = new ChatWindowViewModel(chatVm);
            var window = new ChatWindow(store, windowVm);
            window.Show();
            try
            {
                await PumpAsync();
                var workspace = window.FindControl<ChatWorkspaceView>("DetachedChatView")!;
                var page = workspace.FindControl<ContentControl>("WorkspacePageHost")!;
                Assert.True(page.IsEffectivelyVisible);

                var viewer = StrataFullScreenOverlay.Open(workspace, "ImageViewer", new Border(), () => { });
                Assert.NotNull(viewer);
                await PumpAsync();
                Assert.False(page.IsEffectivelyVisible);
                Assert.True(workspace.IsPageContentVisible);
                Assert.True(workspace.IsBrowserOpen);

                // A host dialog still hides the page after the viewer closes.
                windowVm.IsWorktreeDeleteDialogOpen = true;
                viewer.Close();
                await PumpAsync();
                Assert.False(page.IsEffectivelyVisible);

                windowVm.CancelDeleteWorktreeDialogCommand.Execute(null);
                await PumpAsync();
                Assert.True(page.IsEffectivelyVisible);
                Assert.True(workspace.IsBrowserOpen);
                Assert.True(chatVm.IsBrowserOpen);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task FullScreenViewerReturnsFocusToItsOpenerOnThePage()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var store = new DataStore(CreateAppData());
            var chat = new Chat { Title = "Diagram" };
            using var chatVm = new ChatViewModel(store, TestCopilot.Shared) { CurrentChat = chat };
            chatVm.GetOrCreateBrowserService(chat.Id);
            chatVm.IsBrowserOpen = true;
            using var windowVm = new ChatWindowViewModel(chatVm);
            var window = new ChatWindow(store, windowVm);
            window.Show();
            try
            {
                await PumpAsync();
                var workspace = window.FindControl<ChatWorkspaceView>("DetachedChatView")!;
                var page = workspace.FindControl<ContentControl>("WorkspacePageHost")!;
                // Stands in for a page's own viewer button, such as the expand button of a plan's diagram.
                var opener = new Button { Content = "Expand" };
                page.Content = opener;
                await PumpAsync();
                Assert.True(opener.Focus());

                var content = new Button { Content = "Diagram" };
                var viewer = StrataFullScreenOverlay.Open(opener, "DiagramViewer", content, () => content.Focus());
                Assert.NotNull(viewer);
                await PumpAsync();
                Assert.False(page.IsEffectivelyVisible);
                Assert.True(content.IsFocused);

                viewer.Close();
                Assert.True(page.IsEffectivelyVisible);
                Assert.True(opener.IsFocused);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ChatIslandHighlightFollowsTheOuterRimAboveTheHeaderGlass()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(() =>
        {
            Loc.Load("en");
            using var chatVm = new ChatViewModel(new DataStore(CreateAppData()), TestCopilot.Shared);
            using var workspace = new ChatWorkspaceView
            {
                DataContext = chatVm,
                IsPresenceEnabled = false,
            };
            var window = new Window { Width = 1000, Height = 720, Content = workspace };

            window.Show();
            try
            {
                window.UpdateLayout();
                var grid = workspace.FindControl<Grid>("WorkspaceGrid")!;
                var island = workspace.FindControl<Border>("ChatIsland")!;
                var highlight = workspace.FindControl<Border>("ChatIslandHighlight")!;

                Assert.Same(grid, highlight.GetVisualParent());
                Assert.True(grid.Children.IndexOf(highlight) > grid.Children.IndexOf(island));
                Assert.Equal(island.Bounds, highlight.Bounds);
                Assert.Equal(island.CornerRadius, highlight.CornerRadius);
                Assert.Equal(new Thickness(1), highlight.BorderThickness);
                Assert.True(island.ClipToBounds);
                Assert.False(highlight.IsHitTestVisible);

                var fade = Assert.IsType<LinearGradientBrush>(highlight.OpacityMask);
                Assert.Equal(255, fade.GradientStops.First().Color.A);
                Assert.Equal(0, fade.GradientStops.Last().Color.A);
                var clip = Assert.IsType<RectangleGeometry>(highlight.Clip);
                var lit = new Rect(0, 0, island.Bounds.Width, fade.EndPoint.ToPixels(island.Bounds.Size).Y);
                Assert.True(clip.Rect.Contains(lit));
                Assert.True(clip.Rect.Bottom < island.Bounds.Height / 2);

                workspace.UseChatIslandChrome = false;
                window.UpdateLayout();

                Assert.False(highlight.IsVisible);
                Assert.Equal(new CornerRadius(0), island.CornerRadius);
                Assert.Equal(new Thickness(0), island.BorderThickness);
                Assert.False(island.ClipToBounds);

                workspace.UseChatIslandChrome = true;
                window.UpdateLayout();

                Assert.True(highlight.IsVisible);
                Assert.Equal(island.Bounds, highlight.Bounds);
                Assert.Equal(island.CornerRadius, highlight.CornerRadius);
                Assert.Equal(island.BorderThickness, highlight.BorderThickness);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task WorkspaceHostsChatAndOneWorkspacePanel()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var data = CreateAppData();
            var dataStore = new DataStore(data);
            using var chatVm = new ChatViewModel(dataStore, TestCopilot.Shared);
            var workspace = new ChatWorkspaceView
            {
                DataContext = chatVm,
                DataStore = dataStore,
                ShowInternalTitle = false,
                UseChatIslandChrome = false,
                WorkspacePanelMargin = new Thickness(0, 8, 8, 8),
            };
            var window = new Window
            {
                Width = 1000,
                Height = 720,
                Content = workspace,
            };

            window.Show();
            try
            {
                await Task.Delay(50);

                Assert.Same(chatVm, workspace.DataContext);
                Assert.NotNull(workspace.ChatView);
                Assert.False(workspace.ChatView!.ShowInternalTitle);
                Assert.Equal(new Thickness(0, 8, 8, 8), workspace.WorkspacePanelMargin);
                Assert.NotNull(workspace.FindControl<Grid>("WorkspaceGrid"));
                Assert.NotNull(workspace.FindControl<Border>("WorkspacePanel"));
                Assert.NotNull(workspace.FindControl<WorkspaceOverview>("WorkspaceOverview"));
                Assert.NotNull(workspace.FindControl<ContentControl>("WorkspacePageHost"));
                Assert.NotNull(workspace.ChatView.FindControl<Button>("DesktopPreviewButton"));
                // Plans, agents, diffs and previews now open inside the Workspace, not beside it.
                Assert.Null(workspace.FindControl<Border>("PlanIsland"));
                Assert.Null(workspace.FindControl<Border>("SubagentIsland"));
                Assert.Null(workspace.FindControl<Border>("WorkspaceRail"));
                Assert.Null(workspace.FindControl<Border>("DesktopIsland"));
                Assert.False(workspace.ChatView!.UseShellChrome);
                Assert.Contains("flat-window", workspace.ChatView!.FindControl<StrataTheme.Controls.StrataChatShell>("ChatShell")!.Classes);
            }
            finally
            {
                window.Close();
                workspace.Dispose();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task WorkspacePageMethodsAreSafeAcrossRetargets()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var data = CreateAppData();
            var dataStore = new DataStore(data);
            using var chatVm = new ChatViewModel(dataStore, TestCopilot.Shared);
            using var nextChatVm = new ChatViewModel(dataStore, TestCopilot.Shared);
            var workspace = new ChatWorkspaceView
            {
                DataContext = chatVm,
                DataStore = dataStore,
            };
            var window = new Window
            {
                Width = 1100,
                Height = 760,
                Content = workspace,
            };

            window.Show();
            try
            {
                workspace.CloseWorkspacePages();
                Assert.False(workspace.IsBrowserOpen);
                Assert.Equal(WorkspacePage.Overview, workspace.WorkspacePage);

                workspace.DataContext = nextChatVm;
                workspace.CloseWorkspacePages();
                Assert.Same(nextChatVm, workspace.DataContext);
                Assert.Equal(WorkspacePage.Overview, workspace.WorkspacePage);
            }
            finally
            {
                window.Close();
                workspace.Dispose();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public void WorkspaceIndexesUserMessagesNewestFirst()
    {
        Loc.Load("en");
        var dataStore = new DataStore(CreateAppData());
        using var chatVm = new ChatViewModel(dataStore, TestCopilot.Shared);
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();

        chatVm.Messages.Add(new ChatMessageViewModel(new ChatMessage
        {
            Id = firstId,
            Role = "user",
            Content = "First prompt\nwith another line",
            Timestamp = new DateTimeOffset(2026, 6, 28, 20, 10, 0, TimeSpan.Zero),
            Attachments = ["C:\\Temp\\design.png"],
        }));
        chatVm.Messages.Add(new ChatMessageViewModel(new ChatMessage
        {
            Role = "assistant",
            Content = "Answer",
        }));
        chatVm.Messages.Add(new ChatMessageViewModel(new ChatMessage
        {
            Role = "user",
            Author = "Lumi Job - Daily summary",
            Content = "Background job triggered: Daily summary",
        }));
        chatVm.Messages.Add(new ChatMessageViewModel(new ChatMessage
        {
            Id = secondId,
            Role = "user",
            Content = "Second prompt about auth",
            Timestamp = new DateTimeOffset(2026, 6, 28, 20, 15, 0, TimeSpan.Zero),
            ActiveSkills = [new SkillReference { Name = "Code Helper" }],
        }));

        chatVm.RebuildTranscript();

        var messages = chatVm.Workspace.Messages;
        List<string> jumps = [];
        chatVm.WorkspaceJumpToTurnRequested += jumps.Add;
        Assert.True(messages.HasItems);
        Assert.True(chatVm.Workspace.HasContent);
        Assert.False(chatVm.Workspace.ShowEmptyState);
        Assert.Equal("2", messages.CountLabel);
        // The overview answers "what just happened", so the latest ask leads; numbers stay chronological.
        Assert.Collection(
            messages.Items,
            second =>
            {
                Assert.Equal("#2", second.NumberLabel);
                Assert.Equal("Second prompt about auth", second.Preview);
                Assert.Contains("1 skill", second.MetaText);
                Assert.True(second.CanJump);
                second.JumpCommand.Execute(null);
            },
            first =>
            {
                Assert.Equal("#1", first.NumberLabel);
                Assert.Equal("First prompt with another line", first.Preview);
                Assert.Contains("1 file", first.MetaText);
                Assert.True(first.CanJump);
                first.JumpCommand.Execute(null);
            });
        Assert.Equal([$"turn:message:{secondId}", $"turn:message:{firstId}"], jumps);
        Assert.Equal([secondId, firstId], messages.Items.Select(static message => message.Message.Id));

        chatVm.Workspace.SearchText = "auth";

        Assert.Equal("#2", Assert.Single(messages.Items).NumberLabel);
        Assert.Equal("1", messages.CountLabel);
        Assert.False(chatVm.Workspace.SearchHasNoMatches);

        chatVm.Workspace.SearchText = "nothing matches this";

        Assert.False(messages.HasItems);
        Assert.True(chatVm.Workspace.SearchHasNoMatches);

        chatVm.Workspace.ClearSearchCommand.Execute(null);

        Assert.Equal(2, messages.Items.Count);
        Assert.False(chatVm.Workspace.SearchHasNoMatches);
    }

    [Fact]
    public void WorkspaceResetClearsUserMessages()
    {
        Loc.Load("en");
        var dataStore = new DataStore(CreateAppData());
        using var chatVm = new ChatViewModel(dataStore, TestCopilot.Shared);

        chatVm.Messages.Add(new ChatMessageViewModel(new ChatMessage
        {
            Role = "user",
            Content = "Prompt that should disappear",
        }));
        chatVm.RebuildTranscript();

        Assert.True(chatVm.Workspace.Messages.HasItems);
        Assert.Single(chatVm.Workspace.Messages.Items);

        chatVm.Messages.Clear();

        Assert.False(chatVm.Workspace.Messages.HasItems);
        Assert.False(chatVm.Workspace.HasContent);
        Assert.True(chatVm.Workspace.ShowEmptyState);
        Assert.Empty(chatVm.Workspace.Messages.Items);
        Assert.Equal("0", chatVm.Workspace.Messages.CountLabel);
    }

    [Fact]
    public void WorkspaceIndexesLinksFromAssistantOutput()
    {
        Loc.Load("en");
        var dataStore = new DataStore(CreateAppData());
        using var chatVm = new ChatViewModel(dataStore, TestCopilot.Shared);

        chatVm.Messages.Add(new ChatMessageViewModel(new ChatMessage
        {
            Role = "user",
            Content = "Do not index [this user link](https://user.example/request).",
        }));
        chatVm.Messages.Add(new ChatMessageViewModel(new ChatMessage
        {
            Role = "assistant",
            Content = """
                Read the [Lumi guide](https://example.com/lumi/guide) and
                [Lumi repository](https://github.com/adirh3/Lumi).

                A third link: [Avalonia docs](https://avaloniaui.net/docs).
                Duplicate: [same guide](https://example.com/lumi/guide).

                Inline code `[ignored](https://ignored.example/inline)` is not a link.
                ![Image](https://ignored.example/image.png)

                ```text
                [ignored](https://ignored.example/fenced)
                ```
                """,
        }));

        chatVm.RebuildTranscript();

        var links = chatVm.Workspace.Links;
        Assert.True(links.HasItems);
        Assert.True(chatVm.Workspace.HasContent);
        Assert.Equal("3", links.CountLabel);
        Assert.Collection(
            links.Items,
            avalonia =>
            {
                Assert.Equal("Avalonia docs", avalonia.Title);
                Assert.Equal("https://avaloniaui.net/docs", avalonia.Url);
            },
            github =>
            {
                Assert.Equal("Lumi repository", github.Title);
                Assert.Equal("https://github.com/adirh3/Lumi", github.Url);
            },
            guide =>
            {
                Assert.Equal("Lumi guide", guide.Title);
                Assert.Equal("example.com", guide.Domain);
                Assert.Equal("https://example.com/lumi/guide", guide.Url);
            });

        chatVm.Workspace.SearchText = "github";

        Assert.Equal("github.com", Assert.Single(links.Items).Domain);

        chatVm.Messages.Clear();

        Assert.False(links.HasItems);
        Assert.Empty(links.Items);
        Assert.Equal("0", links.CountLabel);
    }

    [Fact]
    public void WorkspaceCachesAssistantLinksUntilMessageContentChanges()
    {
        Loc.Load("en");
        var dataStore = new DataStore(CreateAppData());
        using var chatVm = new ChatViewModel(dataStore, TestCopilot.Shared);
        var assistantVm = new ChatMessageViewModel(new ChatMessage
        {
            Role = "assistant",
            Content = "[First](https://example.com/first)",
        });
        chatVm.Messages.Add(assistantVm);

        chatVm.RebuildTranscript();
        var firstCachedItem = Assert.Single(chatVm.Workspace.Links.Items);

        chatVm.RebuildWorkspacePanel();

        Assert.Same(firstCachedItem, Assert.Single(chatVm.Workspace.Links.Items));

        assistantVm.Message.Content += "\n[Second](https://example.com/second)";
        assistantVm.NotifyContentChanged();
        chatVm.RebuildWorkspacePanel();

        Assert.Equal(2, chatVm.Workspace.Links.Items.Count);
        var updatedFirst = chatVm.Workspace.Links.Items.Single(link => link.Url == "https://example.com/first");
        Assert.NotSame(firstCachedItem, updatedFirst);

        chatVm.Messages.Clear();
        Assert.Empty(chatVm.Workspace.Links.Items);

        chatVm.Messages.Add(assistantVm);
        chatVm.RebuildWorkspacePanel();

        Assert.NotSame(updatedFirst, chatVm.Workspace.Links.Items.Single(link => link.Url == "https://example.com/first"));
    }

    [Fact]
    public void MainAndDetachedHostXamlUseSameWorkspaceComponent()
    {
        var root = FindRepoRoot();
        var mainWindowXaml = File.ReadAllText(Path.Combine(root, "src", "Lumi", "Views", "MainWindow.axaml"));
        var chatWindowXaml = File.ReadAllText(Path.Combine(root, "src", "Lumi", "Views", "ChatWindow.axaml"));

        Assert.Contains("<views:ChatWorkspaceView x:Name=\"ChatContentGrid\"", mainWindowXaml);
        Assert.Contains("UseChatIslandChrome=\"True\"", mainWindowXaml);
        Assert.Contains("ShowInternalTitle=\"True\"", mainWindowXaml);
        Assert.DoesNotContain("x:Name=\"BrowserIsland\"", mainWindowXaml);
        Assert.DoesNotContain("x:Name=\"DiffIsland\"", mainWindowXaml);
        Assert.DoesNotContain("x:Name=\"PlanIsland\"", mainWindowXaml);

        Assert.Contains("<views:ChatWorkspaceView x:Name=\"DetachedChatView\"", chatWindowXaml);
        Assert.Contains("UseChatIslandChrome=\"True\"", chatWindowXaml);
        Assert.Contains("ShowInternalTitle=\"True\"", chatWindowXaml);
        Assert.Contains("Margin=\"6,0,6,6\"", chatWindowXaml);
        Assert.Contains("RowDefinitions=\"38,*\"", chatWindowXaml);
        Assert.Contains("Grid.Row=\"1\"", chatWindowXaml);
        Assert.Contains("x:Name=\"TitleDragRegion\"", chatWindowXaml);
        Assert.Contains("chrome:WindowDecorationProperties.ElementRole=\"TitleBar\"", chatWindowXaml);
        Assert.DoesNotContain("Text=\"{Binding WindowTitle}\"", chatWindowXaml);
        Assert.Contains("x:Name=\"AcrylicFallback\"", chatWindowXaml);
        Assert.DoesNotContain("x:Name=\"WindowIsland\"", chatWindowXaml);
        Assert.DoesNotContain("<Grid Height=\"10\"", chatWindowXaml);
        Assert.Contains("Panel.ZIndex=\"10\"", chatWindowXaml);
        Assert.True(chatWindowXaml.IndexOf("x:Name=\"TitleDragRegion\"", StringComparison.Ordinal) <
            chatWindowXaml.IndexOf("x:Name=\"DetachedChatView\"", StringComparison.Ordinal));
        var workspaceXaml = File.ReadAllText(Path.Combine(root, "src", "Lumi", "Views", "ChatWorkspaceView.axaml"));
        Assert.Contains("UseShellChrome=\"{Binding UseChatIslandChrome", workspaceXaml);
        Assert.Contains("<views:WorkspaceOverview x:Name=\"WorkspaceOverview\"", workspaceXaml);
        Assert.Contains("x:Name=\"WorkspacePageHost\"", workspaceXaml);
        var overviewXaml = File.ReadAllText(Path.Combine(root, "src", "Lumi.UI", "Controls", "WorkspaceOverview.axaml"));
        Assert.Contains("Section=\"{Binding Links}\"", overviewXaml);
        Assert.Contains("Section=\"{Binding Messages}\"", overviewXaml);
        Assert.Contains("Command=\"{Binding OpenPlanCommand}\"", overviewXaml);
        Assert.Contains("Command=\"{Binding OpenAgentsCommand}\"", overviewXaml);
        Assert.Contains("Command=\"{Binding OpenGitCommand}\"", overviewXaml);
        var chatViewXaml = File.ReadAllText(Path.Combine(root, "src", "Lumi", "Views", "ChatView.axaml"));
        var chatThemesXaml = File.ReadAllText(Path.Combine(root, "src", "Lumi", "Views", "ChatThemes.axaml"));
        Assert.Contains("^.flat-window /template/ Border#PART_Root", chatThemesXaml);
        Assert.Contains("^.flat-window /template/ Border#PART_HeaderChrome", chatThemesXaml);
        // Agents live in the Workspace: the header's agents pill opens its Agents page, beside one Workspace toggle.
        Assert.DoesNotContain("SubagentToggleButton", chatViewXaml);
        Assert.Contains("x:Name=\"WorkspaceToggleButton\"", chatViewXaml);
        Assert.DoesNotContain("x:Name=\"BrowserIsland\"", chatWindowXaml);
        Assert.DoesNotContain("x:Name=\"DiffIsland\"", chatWindowXaml);
        Assert.DoesNotContain("x:Name=\"PlanIsland\"", chatWindowXaml);
    }

    [Fact]
    public void ChatViewKeepsTheCheckoutVisibleForCodingProjects()
    {
        var root = FindRepoRoot();
        var chatViewXaml = File.ReadAllText(Path.Combine(root, "src", "Lumi", "Views", "ChatView.axaml"));
        string Shared(string control) => File.ReadAllText(Path.Combine(root, "src", "Lumi.UI", "Controls", control + ".axaml"));

        // A new chat's checkout is a composer chip; a started chat's is the header's git pill.
        Assert.Contains("<lc:CheckoutChip x:Name=\"ComposerGitChip\">", chatViewXaml);
        Assert.Contains("IsVisible=\"{Binding ShowComposerCheckout}\"", Shared("CheckoutChip"));
        Assert.Contains("x:Name=\"HeaderGitPill\" IsVisible=\"{Binding ShowHeaderCheckout}\"", chatViewXaml);
        Assert.Contains("<lc:CheckoutLabel", chatViewXaml);
        Assert.Contains("Text=\"{Binding GitBranchLabel}\"", Shared("CheckoutLabel"));
    }

    [Fact]
    public async Task MainWindowChatListDoubleClickRequestsDetachedWindow()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var now = DateTimeOffset.Now.AddMinutes(-1);
            var chat = new Chat
            {
                Title = "Open by double click",
                CreatedAt = now,
                UpdatedAt = now,
            };
            var data = CreateAppData();
            data.Settings.IsOnboarded = true;
            data.Chats.Add(chat);
            var dataStore = new DataStore(data);
            var viewModel = new MainViewModel(
                dataStore,
                TestCopilot.Shared,
                new UpdateService(),
                startBackgroundJobs: false,
                initializeCopilotOnStartup: false);
            DetachedChatWindowRequest? request = null;
            viewModel.OpenChatWindowRequested += requested => request = requested;

            var window = new MainWindow
            {
                DataContext = viewModel,
                Width = 1100,
                Height = 820,
            };

            window.Show();
            try
            {
                // Draining dispatcher jobs alone does not realize the sidebar's list containers.
                window.UpdateLayout();
                await PumpAsync();
                window.UpdateLayout();

                Assert.Contains(viewModel.ChatGroups.SelectMany(group => group.Chats),
                    item => ReferenceEquals(item, chat));
                var deadline = DateTime.UtcNow.AddSeconds(3);
                while (!window.GetVisualDescendants().OfType<ListBoxItem>()
                    .Any(item => ReferenceEquals(item.DataContext, chat)) && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(20);
                    window.UpdateLayout();
                }
                var listItem = Assert.Single(window.GetVisualDescendants()
                    .OfType<ListBoxItem>(), item => ReferenceEquals(item.DataContext, chat));
                Assert.True(listItem.Bounds.Width > 0 && listItem.Bounds.Height > 0);
                var topLeft = listItem.TranslatePoint(new Point(0, 0), window)
                    ?? throw new InvalidOperationException("Chat list item is not attached.");
                var point = topLeft + new Point(listItem.Bounds.Width / 2, listItem.Bounds.Height / 2);

                window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
                window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
                await Task.Delay(80);
                window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
                window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
                await PumpAsync();

                Assert.Same(chat, request?.Chat);
            }
            finally
            {
                window.Close();
                viewModel.Dispose();
                request?.WindowVM.Dispose();
                request?.WindowVM.ChatVM.Dispose();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public void BrowserViewReparentsNativeWebViewBeforeBoundsUpdates()
    {
        var root = FindRepoRoot();
        var browserViewCode = File.ReadAllText(Path.Combine(root, "src", "Lumi", "Views", "BrowserView.axaml.cs"));
        var browserServiceCode = File.ReadAllText(Path.Combine(root, "src", "Lumi", "Services", "BrowserService.cs"));

        Assert.Contains("_browserService.SetParentHwnd(platformHandle.Handle)", browserViewCode);
        Assert.Contains("controller.ParentWindow = hwnd", browserServiceCode);
        Assert.Contains("controller.NotifyParentWindowPositionChanged()", browserServiceCode);
        Assert.Contains("_webViewHwnd = IntPtr.Zero", browserServiceCode);
    }

    private static AppData CreateAppData() => new()
    {
        Settings = new UserSettings
        {
            AutoSaveChats = false,
            EnableMemoryAutoSave = false,
        },
    };

    private static string FindRepoRoot([CallerFilePath] string sourceFilePath = "")
    {
        foreach (var startPath in new[]
                 {
                     AppContext.BaseDirectory,
                     Directory.GetCurrentDirectory(),
                     Path.GetDirectoryName(sourceFilePath) ?? "",
                 })
        {
            if (string.IsNullOrWhiteSpace(startPath))
                continue;

            var directory = new DirectoryInfo(startPath);
            while (directory is not null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "Lumi.slnx")))
                    return directory.FullName;
                directory = directory.Parent;
            }
        }

        throw new InvalidOperationException("Could not locate Lumi repository root.");
    }

    private static async Task PumpAsync()
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Input);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }
}
