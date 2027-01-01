using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.Remote;
using Lumi.Services.Storage;
using Lumi.ViewModels;
using Lumi.Views;
using Xunit;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class ChatArchiveTests
{
    private static AppData CreateData(params Chat[] chats) => new()
    {
        Settings = new UserSettings
        {
            IsOnboarded = true,
            AutoSaveChats = false,
            EnableMemoryAutoSave = false,
            AutoGenerateTitles = false,
            ShowAnimations = false
        },
        Chats = [.. chats]
    };

    private static MainViewModel CreateMain(DataStore store)
    {
        var registry = new ChatSurfaceRegistry();
        var sessions = new ChatSessionStore(store, TestCopilot.Shared, registry, static (surface, chat) =>
        {
            surface.CurrentChat = chat;
            surface.RebuildTranscript();
            return Task.CompletedTask;
        });
        return new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
            chatSurfaceRegistry: registry, chatSessionStore: sessions,
            startBackgroundJobs: false, initializeCopilotOnStartup: false);
    }

    private static Chat[] Rows(IEnumerable<ChatGroup> groups) => groups.SelectMany(group => group.Chats).ToArray();

    [Fact]
    public async Task MultiSelect_AllMatchingIgnoresPagingAndPins_AndBatchArchiveNeverLoadsHistory()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var project = new Project { Name = "Scope" };
            var tag = new ChatTag { Name = "Match" };
            const int count = 10_000;
            var chats = Enumerable.Range(0, count).Select(index => new Chat
            {
                Title = $"Chat {index}", ProjectId = project.Id, TagId = tag.Id,
                IsPinned = index % 3 == 0
            }).ToArray();
            var excluded = new Chat { Title = "Another project", TagId = tag.Id };
            var otherTag = new Chat { Title = "Another tag", ProjectId = project.Id };
            var archived = new Chat { Title = "Archived", ProjectId = project.Id, TagId = tag.Id, IsArchived = true };
            var data = CreateData([.. chats, excluded, otherTag, archived]);
            data.Projects.Add(project);
            data.ChatTags.Add(tag);
            var store = new DataStore(data);
            using var main = CreateMain(store);
            main.SelectedProjectFilter = project.Id;
            main.SetChatFilter(new ChatListFilter([tag.Id]));
            Assert.Equal(50, Rows(main.ChatGroups).Length);

            main.SelectAllMatchingChatsCommand.Execute(null);

            Assert.Equal(count, main.SelectedChatCount);
            Assert.All(chats, chat => Assert.True(main.IsChatSelected(chat.Id)));
            Assert.False(main.IsChatSelected(archived.Id));
            var dates = chats.Select(chat => chat.UpdatedAt).ToArray();
            var saves = 0;
            var refreshes = 0;
            store.IndexSaved += () => saves++;
            main.ChatFilterCountsChanged += () => refreshes++;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await main.ArchiveSelectedChatsCommand.ExecuteAsync(null);
            Assert.Equal(1, saves);
            Assert.Equal(1, refreshes);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5),
                $"Archiving {count} metadata rows took {watch.Elapsed}.");

            Assert.All(chats, chat =>
            {
                Assert.True(chat.IsArchived);
                Assert.Empty(chat.Messages);
            });
            Assert.All(chats, chat => Assert.False(chat.IsPinned));
            Assert.Equal(dates, chats.Select(chat => chat.UpdatedAt));
            Assert.False(excluded.IsArchived);
            Assert.False(otherTag.IsArchived);
            Assert.False(main.IsSelectingChats);

            main.IsArchiveExpanded = true;
            main.SelectAllMatchingChatsCommand.Execute(null);
            Assert.Equal(count + 1, main.SelectedChatCount);
            await main.RestoreSelectedChatsCommand.ExecuteAsync(null);
            Assert.False(archived.IsArchived);
            Assert.All(chats, chat => Assert.False(chat.IsArchived));
            Assert.All(chats, chat => Assert.False(chat.IsPinned));
        }, CancellationToken.None);
    }

    [Fact]
    public async Task MultiSelect_MovesLargeChildOnlySelectionWithoutMovingParents()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var tag = new ChatTag { Name = "Children" };
            var destination = new Project { Name = "Destination" };
            var parents = Enumerable.Range(0, 10_000).Select(index => new Chat { Title = $"Parent {index}" }).ToArray();
            var children = parents.Select(parent => new Chat
            {
                Title = "Selected child", ParentChatId = parent.Id, TagId = tag.Id
            }).ToArray();
            var data = CreateData([.. parents, .. children]);
            data.ChatTags.Add(tag);
            data.Projects.Add(destination);
            var store = new DataStore(data);
            using var main = CreateMain(store);
            main.SetChatFilter(new ChatListFilter([tag.Id]));
            main.SelectAllMatchingChatsCommand.Execute(null);
            Assert.Equal(children.Length, main.SelectedChatCount);
            var saves = 0;
            store.IndexSaved += () => saves++;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await main.MoveSelectedChatsCommand.ExecuteAsync(destination);
            Assert.Equal(1, saves);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5),
                $"Moving {children.Length} selected sub-chats took {watch.Elapsed}.");
            Assert.All(parents, parent => Assert.Null(parent.ProjectId));
            Assert.All(children, child =>
            {
                Assert.Equal(destination.Id, child.ProjectId);
                Assert.Null(child.ParentChatId);
                Assert.Empty(child.Messages);
            });
        }, CancellationToken.None);
    }

    [Fact]
    public async Task MultiSelect_RangeBetweenActiveAndArchivedUsesOnlyLoadedRows()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            var active = Enumerable.Range(0, 200).Select(index => new Chat
            {
                Title = $"Active {index}", UpdatedAt = DateTimeOffset.Now.AddMinutes(-index)
            }).ToArray();
            var archived = new Chat { Title = "Archived", IsArchived = true };
            using var main = CreateMain(new DataStore(CreateData([.. active, archived])));
            main.IsArchiveExpanded = true;
            var lastLoaded = Rows(main.ChatGroups).Last();
            main.SelectChat(lastLoaded, false, true);
            main.SelectChat(archived, true, false);
            Assert.Equal(2, main.SelectedChatCount);
            Assert.True(main.IsChatSelected(lastLoaded.Id));
            Assert.True(main.IsChatSelected(archived.Id));
            Assert.False(main.IsChatSelected(active.Last().Id));
            return Task.CompletedTask;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task MultiSelect_PersistsBatchMetadataWithAutoSaveDisabled()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var first = new Chat
            {
                Title = "Bulk archive first", IsPinned = true,
                Messages = [new() { Role = "user", Content = "Keep the first transcript" }]
            };
            var second = new Chat
            {
                Title = "Bulk archive second",
                Messages = [new() { Role = "user", Content = "Keep the second transcript" }]
            };
            var store = new DataStore();
            try
            {
                store.Data.Chats.AddRange([first, second]);
                await store.SaveChatAsync(first);
                await store.SaveChatAsync(second);
                store.Data.Settings.AutoSaveChats = false;
                using var main = CreateMain(store);
                main.SelectChat(first, false, true);
                main.SelectChat(second, false, true);
                await main.ArchiveSelectedChatsCommand.ExecuteAsync(null);
            }
            finally
            {
                store.CloseChatStorage();
            }
            var reopened = new DataStore();
            try
            {
                var savedFirst = reopened.FindChat(first.Id)!;
                var savedSecond = reopened.FindChat(second.Id)!;
                Assert.True(savedFirst.IsArchived);
                Assert.True(savedSecond.IsArchived);
                Assert.False(savedFirst.IsPinned);
                Assert.False(savedSecond.IsPinned);
                Assert.Equal("Keep the first transcript",
                    Assert.Single(await reopened.ReadChatMessagesAsync(savedFirst)).Content);
                Assert.Equal("Keep the second transcript",
                    Assert.Single(await reopened.ReadChatMessagesAsync(savedSecond)).Content);
            }
            finally
            {
                reopened.CloseChatStorage();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task MultiSelect_RangeCrossesGroups_AndScopeChangesClearTheSelection()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            var pinned = new Chat { Title = "Pinned", IsPinned = true };
            var recent = new Chat { Title = "Recent", UpdatedAt = DateTimeOffset.Now };
            var older = new Chat { Title = "Older", UpdatedAt = DateTimeOffset.Now.AddDays(-2) };
            var last = new Chat { Title = "Last", UpdatedAt = DateTimeOffset.Now.AddDays(-20) };
            using var main = CreateMain(new DataStore(CreateData(pinned, recent, older, last)));
            main.SelectChat(pinned, false, true);
            main.SelectChat(older, true, false);
            Assert.Equal(3, main.SelectedChatCount);
            Assert.False(main.IsChatSelected(last.Id));
            main.SelectChat(recent, false, true);
            Assert.False(main.IsChatSelected(recent.Id));
            Assert.Equal(2, main.SelectedChatCount);
            main.SetChatFilter(new ChatListFilter(Status: ChatFilterStatus.Read));
            Assert.False(main.IsSelectingChats);
            Assert.Equal(0, main.SelectedChatCount);
            main.SelectChat(last, false, false);
            main.SelectedProjectFilter = Guid.NewGuid();
            Assert.False(main.IsSelectingChats);
            Assert.Equal(0, main.SelectedChatCount);
            return Task.CompletedTask;
        }, CancellationToken.None);
    }

    [Fact]
    public async Task MultiSelect_BulkActionsKeepFamilies_AndTagOnlyTheSelectedRows()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var parent = new Chat { Title = "Parent" };
            var child = new Chat { Title = "Child", ParentChatId = parent.Id };
            var untouched = new Chat { Title = "Untouched", IsPinned = true };
            var project = new Project { Name = "Destination" };
            var tag = new ChatTag { Name = "Chosen" };
            var data = CreateData(parent, child, untouched);
            data.Projects.Add(project);
            data.ChatTags.Add(tag);
            using var main = CreateMain(new DataStore(data));
            main.SelectChat(parent, false, true);
            main.SelectChat(child, false, true);
            await main.ArchiveSelectedChatsCommand.ExecuteAsync(null);
            Assert.True(parent.IsArchived);
            Assert.True(child.IsArchived);
            Assert.False(untouched.IsArchived);

            main.IsArchiveExpanded = true;
            main.SelectChat(child, false, true);
            await main.PinSelectedChatsCommand.ExecuteAsync(null);
            Assert.True(parent.IsPinned);
            main.SelectChat(child, false, true);
            await main.UnpinSelectedChatsCommand.ExecuteAsync(null);
            Assert.False(parent.IsPinned);
            Assert.True(untouched.IsPinned);

            main.SelectChat(parent, false, true);
            main.SelectChat(child, false, true);
            await main.MoveSelectedChatsCommand.ExecuteAsync(project);
            Assert.Equal(project.Id, parent.ProjectId);
            Assert.Equal(project.Id, child.ProjectId);
            Assert.Equal(parent.Id, child.ParentChatId);
            main.SelectChat(child, false, true);
            await main.TagSelectedChatsCommand.ExecuteAsync(tag);
            Assert.Equal(tag.Id, child.TagId);
            Assert.Null(parent.TagId);
            Assert.Null(untouched.TagId);
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("he")]
    public async Task MultiSelect_ModifierAndRangeClicksDoNotOpenChats_AndEscapeRestoresNormalClicks(string language)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load(language);
            var chats = Enumerable.Range(0, 4).Select(index => new Chat
            {
                Title = $"Chat {index}", UpdatedAt = DateTimeOffset.Now.AddMinutes(-index)
            }).ToArray();
            using var main = CreateMain(new DataStore(CreateData(chats)));
            var window = new MainWindow { DataContext = main, Width = 1100, Height = 820 };
            window.Show();
            try
            {
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                window.UpdateLayout();
                Assert.All(window.GetVisualDescendants().OfType<Button>().Where(button => button.Name == "ChatPinButton"),
                    pin => Assert.False(pin.IsEffectivelyVisible));
                var original = main.ActiveChatId;
                var command = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
                void Click(Chat chat, RawInputModifiers modifiers)
                {
                    window.UpdateLayout();
                    var row = window.GetVisualDescendants().OfType<ListBoxItem>()
                        .First(item => ReferenceEquals(item.DataContext, chat));
                    var point = row.TranslatePoint(new Point(30, row.Bounds.Height / 2), window)!.Value;
                    window.MouseDown(point, MouseButton.Left, modifiers);
                    window.MouseUp(point, MouseButton.Left, modifiers);
                }
                Click(chats[0], command);
                Assert.True(main.IsSelectingChats);
                Assert.Equal(original, main.ActiveChatId);
                Assert.All(window.GetVisualDescendants().OfType<Button>().Where(button => button.Name == "ChatPinButton"),
                    pin => Assert.False(pin.IsEffectivelyVisible));
                Click(chats[2], RawInputModifiers.Shift);
                Assert.Equal(3, main.SelectedChatCount);
                Assert.Equal(original, main.ActiveChatId);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Assert.True(window.FindControl<Border>("ChatSelectionBar")!.IsVisible);
                Assert.Contains("3", main.ChatSelectionCountText);
                Assert.Equal(language == "he" ? "בחירת שיחות" : "Select chats", Loc.Get("ChatSelection_Start"));
                var touchRow = window.GetVisualDescendants().OfType<ListBoxItem>()
                    .First(item => ReferenceEquals(item.DataContext, chats[3]));
                var start = touchRow.TranslatePoint(new Point(30, touchRow.Bounds.Height / 2), window)!.Value;
                var drag = window.TouchBegin(start);
                Assert.False(main.IsChatSelected(chats[3].Id));
                window.TouchMove(drag, start - new Vector(0, 24));
                window.TouchEnd(drag, start - new Vector(0, 24));
                Assert.False(main.IsChatSelected(chats[3].Id));
                window.UpdateLayout();
                start = touchRow.TranslatePoint(new Point(30, touchRow.Bounds.Height / 2), window)!.Value;
                window.TouchEnd(window.TouchBegin(start), start);
                Assert.True(main.IsChatSelected(chats[3].Id));
                window.TouchEnd(window.TouchBegin(start), start);
                Assert.False(main.IsChatSelected(chats[3].Id));
                window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
                Assert.False(main.IsSelectingChats);
                Assert.Equal(0, main.SelectedChatCount);
                Click(chats[3], RawInputModifiers.None);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (main.ActiveChatId != chats[3].Id)
                    await Task.Delay(10, timeout.Token);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public void MetadataAndSnapshot_PreserveArchiveWithoutChangingOldChats()
    {
        var chat = new Chat { Title = "Keep this", IsArchived = true };
        var json = ChatStorageJson.SerializeChat(chat);
        Assert.True(ChatStorageJson.DeserializeChat(json).IsArchived);
        Assert.True(Assert.Single(AppDataSnapshotFactory.CreateIndexSnapshot(CreateData(chat)).Chats).IsArchived);

        var active = ChatStorageJson.SerializeChat(new Chat { Title = "Old chat" });
        Assert.DoesNotContain("isArchived", active);
        Assert.False(ChatStorageJson.DeserializeChat(active).IsArchived);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ArchiveCommand_PersistsAcrossReopen_WithAutoSaveEnabledOrDisabled(bool autoSave)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Assert.True(DataStore.UsesIsolatedProfile);
            Assert.StartsWith(TestProfile.Root, DataStore.AppDirectory);
            var chat = new Chat
            {
                Title = "Saved archive", IsPinned = true,
                Messages = [new() { Role = "user", Content = "Saved history" }]
            };
            var updatedAt = chat.UpdatedAt;
            var store = new DataStore();
            try
            {
                store.Data.Settings.AutoSaveChats = true;
                store.Data.Chats.Add(chat);
                await store.SaveChatAsync(chat);
                store.Data.Settings.AutoSaveChats = autoSave;
                using var main = CreateMain(store);
                await main.ToggleChatArchiveCommand.ExecuteAsync(chat);
            }
            finally
            {
                store.CloseChatStorage();
            }

            var reopened = new DataStore();
            try
            {
                var archived = Assert.Single(reopened.Data.Chats, item => item.Id == chat.Id);
                Assert.True(archived.IsArchived);
                Assert.False(archived.IsPinned);
                Assert.Equal(updatedAt, archived.UpdatedAt);
                Assert.Equal("Saved history", Assert.Single(await reopened.ReadChatMessagesAsync(archived)).Content);
                using var main = CreateMain(reopened);
                await main.ToggleChatArchiveCommand.ExecuteAsync(archived);
            }
            finally
            {
                reopened.CloseChatStorage();
            }

            var restoredStore = new DataStore();
            try
            {
                var restored = Assert.Single(restoredStore.Data.Chats, item => item.Id == chat.Id);
                Assert.False(restored.IsArchived);
                Assert.False(restored.IsPinned);
                Assert.Equal("Saved history", Assert.Single(await restoredStore.ReadChatMessagesAsync(restored)).Content);
            }
            finally
            {
                restoredStore.CloseChatStorage();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Toggle_UnpinsFamilyAndKeepsHistoryAndActiveSession_AndNewChildrenInheritArchive()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var parent = new Chat
            {
                Title = "Parent", IsPinned = true,
                Messages = [new() { Role = "user", Content = "Keep my history" }]
            };
            var child = new Chat { Title = "Child", ParentChatId = parent.Id, IsRunning = true };
            var other = new Chat { Title = "Other" };
            var data = CreateData(parent, child, other);
            using var main = CreateMain(new DataStore(data));
            await main.RevealChatAsync(parent);
            var updatedAt = parent.UpdatedAt;

            await main.ToggleChatArchiveCommand.ExecuteAsync(child);

            Assert.True(parent.IsArchived);
            Assert.True(child.IsArchived);
            Assert.False(other.IsArchived);
            Assert.True(child.IsRunning);
            Assert.False(parent.IsPinned);
            Assert.False(child.IsPinned);
            Assert.Equal(updatedAt, parent.UpdatedAt);
            Assert.Equal("Keep my history", Assert.Single(parent.Messages).Content);
            Assert.Same(parent, main.ChatVM.CurrentChat);
            Assert.DoesNotContain(parent, Rows(main.ChatGroups));
            Assert.False(main.IsArchiveExpanded);
            Assert.Empty(main.ArchivedChatGroups);

            var created = await main.CreateSubChatAsync(parent);
            Assert.NotNull(created);
            Assert.True(created.IsArchived);
            Assert.True(main.IsArchiveExpanded);

            await main.ToggleChatArchiveCommand.ExecuteAsync(created);
            Assert.All(new[] { parent, child, created }, chat => Assert.False(chat.IsArchived));
            Assert.All(new[] { parent, child, created }, chat => Assert.False(chat.IsPinned));
            Assert.Contains(parent, Rows(main.ChatGroups));
            Assert.False(main.HasArchivedChats);
            if (data.Chats.FirstOrDefault(chat => chat.IsCompanion) is { } companion)
            {
                await main.ToggleChatArchiveCommand.ExecuteAsync(companion);
                Assert.False(companion.IsArchived);
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManagedSubChats_InheritRootArchive_AndToggleTheFamily(bool archived)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var parent = new Chat { Title = "Parent", IsArchived = archived };
            var store = new DataStore(CreateData(parent));
            using var main = CreateMain(store);
            using var registry = new ChatSurfaceRegistry();
            using var sessions = new ChatSessionStore(store, TestCopilot.Shared, registry);
            using var service = new ChatOrchestrationService(store, registry, sessions);

            await service.ManageChatsAsync("create", title: "Child", sourceChatId: parent.Id, subChat: true);
            var child = store.Data.Chats.Single(chat => chat.Title == "Child");
            await service.ManageChatsAsync("create", title: "Sibling", sourceChatId: child.Id, subChat: true);
            var sibling = store.Data.Chats.Single(chat => chat.Title == "Sibling");
            main.RefreshChatList();
            main.IsArchiveExpanded = true;

            Assert.All(new[] { child, sibling }, chat =>
            {
                Assert.Equal(parent.Id, chat.ParentChatId);
                Assert.Equal(archived, chat.IsArchived);
                Assert.DoesNotContain(chat, Rows(archived ? main.ChatGroups : main.ArchivedChatGroups));
            });
            var menu = new MenuItem();
            ChatMenuBuilder.UpdateArchiveItem(menu, main, child);
            Assert.Equal(archived ? Loc.Menu_Unarchive : Loc.Menu_Archive, menu.Header);

            await main.ToggleChatArchiveCommand.ExecuteAsync(child);
            Assert.All(new[] { parent, child, sibling }, chat => Assert.Equal(!archived, chat.IsArchived));
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AnotherDevicesList_LeavesArchivedChatsToSearch()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var parent = new Chat { Title = "Old plan" };
            var child = new Chat { Title = "Its details", ParentChatId = parent.Id };
            var kept = new Chat { Title = "New plan" };
            var store = new DataStore(CreateData(parent, child, kept));
            using var main = CreateMain(store);
            var before = RemoteProjector.BuildChatPage(store, main, 0, 60, null, null);
            Assert.Equal(3, before.TotalCount);

            await main.ToggleChatArchiveCommand.ExecuteAsync(parent);

            var after = RemoteProjector.BuildChatPage(store, main, 0, 60, null, null);
            Assert.Equal([kept.Id], Listed(after));
            Assert.Equal(1, RemoteProjector.BuildChatFilterOptions(store, null).Statuses.Values.Sum());
            // A phone that filters reads its list again when this changes.
            Assert.NotEqual(before.FilterVersion, after.FilterVersion);
            Assert.Equal([parent.Id], Listed(RemoteProjector.BuildChatPage(store, main, 0, 60, "old plan", null)));

            static IEnumerable<Guid> Listed(RemoteChatPage page) => page.Groups.SelectMany(group => group.Chats).Select(chat => chat.Id);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task CommandPalette_RevealsArchivedResultFromAnotherProject()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var project = new Project { Name = "Selected" };
            var otherProject = new Project { Name = "Other" };
            var active = new Chat { Title = "Active", ProjectId = project.Id };
            var archived = new Chat { Title = "Archived search target", ProjectId = otherProject.Id, IsArchived = true };
            var data = CreateData(active, archived);
            data.Projects.AddRange([project, otherProject]);
            using var main = CreateMain(new DataStore(data));
            var window = new MainWindow { DataContext = main, Width = 1100, Height = 820 };
            window.Show();
            try
            {
                await main.RevealChatAsync(active);
                main.SelectedProjectFilter = project.Id;
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                var command = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
                window.KeyPress(Key.K, command, PhysicalKey.None, null);
                Assert.True(main.SearchOverlayVM.IsOpen);
                main.SearchOverlayVM.SearchQuery = archived.Title;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (!main.SearchOverlayVM.FlatResults.Any(result => ReferenceEquals(result.Item, archived)))
                    await Task.Delay(10, timeout.Token);
                main.SearchOverlayVM.SelectedIndex = main.SearchOverlayVM.FlatResults.ToList()
                    .FindIndex(result => ReferenceEquals(result.Item, archived));
                main.SearchOverlayVM.SelectCurrent();
                while (main.ActiveChatId != archived.Id)
                    await Task.Delay(10, timeout.Token);
                window.UpdateLayout();

                Assert.False(main.SearchOverlayVM.IsOpen);
                Assert.Equal(otherProject.Id, main.SelectedProjectFilter);
                Assert.True(main.IsArchiveExpanded);
                Assert.True(archived.IsArchived);
                var host = window.FindControl<ItemsControl>("ArchivedChatGroupsHost")!;
                Assert.Contains(host.GetVisualDescendants().OfType<ListBoxItem>(),
                    row => ReferenceEquals(row.DataContext, archived));
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("en", false, "Archive", "Unarchive")]
    [InlineData("en", true, "Archive", "Unarchive")]
    [InlineData("he", false, "העברה לארכיון", "הוצאה מהארכיון")]
    [InlineData("he", true, "העברה לארכיון", "הוצאה מהארכיון")]
    public async Task Sidebar_StartsCollapsed_ReusesRows_AndMenusArchiveAndRestore(
        string language, bool dark, string archiveLabel, string unarchiveLabel)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load(language);
            var active = new Chat { Title = "Active" };
            var archived = new Chat { Title = "Archived", IsArchived = true };
            using var main = CreateMain(new DataStore(CreateData(active, archived)));
            var window = new MainWindow
            {
                DataContext = main, Width = 1100, Height = 820,
                RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light,
                FlowDirection = Loc.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight
            };
            window.Show();
            try
            {
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                window.UpdateLayout();
                var toggle = window.FindControl<ToggleButton>("ArchivedChatsToggle")!;
                var archivedHost = window.FindControl<ItemsControl>("ArchivedChatGroupsHost")!;
                Assert.False(toggle.IsChecked);
                Assert.Empty(archivedHost.Items);
                toggle.IsChecked = true;
                window.UpdateLayout();

                var row = archivedHost.GetVisualDescendants().OfType<ListBoxItem>()
                    .Single(item => ReferenceEquals(item.DataContext, archived));
                var target = row.GetVisualDescendants().OfType<Panel>().Single(panel => panel.ContextMenu is not null);
                var menu = target.ContextMenu!;
                var point = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)!.Value;
                window.MouseDown(point, MouseButton.Right);
                window.MouseUp(point, MouseButton.Right);
                Dispatcher.UIThread.RunJobs();
                Assert.True(menu.IsOpen);
                var archive = menu.Items.OfType<MenuItem>()
                    .Single(item => item.Name == "ToggleArchiveChatMenuItem");
                Assert.Equal(unarchiveLabel, archive.Header);
                Assert.Same(archived, archive.CommandParameter);
                Assert.Same(main.ToggleChatArchiveCommand, archive.Command);
                menu.Close();
                await main.ToggleChatArchiveCommand.ExecuteAsync(archive.CommandParameter);
                Assert.False(archived.IsArchived);
                Assert.Contains(archived, Rows(main.ChatGroups));

                window.UpdateLayout();
                var activeRow = window.GetVisualDescendants().OfType<ListBoxItem>()
                    .Single(item => ReferenceEquals(item.DataContext, active));
                var activeTarget = activeRow.GetVisualDescendants().OfType<Panel>().Single(panel => panel.ContextMenu is not null);
                var activeMenu = activeTarget.ContextMenu!;
                activeMenu.Open(activeTarget);
                var activeArchive = activeMenu.Items.OfType<MenuItem>()
                    .Single(item => item.Name == "ToggleArchiveChatMenuItem");
                Assert.Equal(archiveLabel, activeArchive.Header);
                activeMenu.Close();
                await main.RevealChatAsync(active);
                window.UpdateLayout();
                var titleButton = window.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.Name == "ChatTitleButton");
                var titleMenu = Assert.IsType<MenuFlyout>(titleButton.Flyout);
                titleMenu.ShowAt(titleButton);
                var titleArchive = titleMenu.Items.OfType<MenuItem>()
                    .Single(item => item.Name == "ChatTitleArchiveItem");
                Assert.Equal(archiveLabel, titleArchive.Header);
                Assert.Same(active, titleArchive.CommandParameter);
                Assert.Same(main.ToggleChatArchiveCommand, titleArchive.Command);
                titleMenu.Hide();
                await main.ToggleChatArchiveCommand.ExecuteAsync(titleArchive.CommandParameter);
                Assert.True(active.IsArchived);
                Assert.DoesNotContain(active, Rows(main.ChatGroups));
            }
            finally
            {
                window.Close();
                Loc.Load("en");
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ProjectTagAndStatusFilters_ApplyToBothLists_AndRevealLoadsArchivedPage()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var project = new Project { Name = "Selected" };
            var otherProject = new Project { Name = "Other" };
            var tag = new ChatTag { Name = "Review" };
            var active = new Chat { Title = "Active", ProjectId = project.Id, TagId = tag.Id };
            var other = new Chat { Title = "Other archive", ProjectId = otherProject.Id, IsArchived = true };
            var archives = Enumerable.Range(0, 55).Select(index => new Chat
            {
                Title = $"Archive {index}", IsArchived = true, ProjectId = project.Id, TagId = tag.Id,
                UpdatedAt = DateTimeOffset.Now.AddDays(-index - 1)
            }).ToArray();
            var data = CreateData([active, other, .. archives]);
            data.Projects.Add(project);
            data.Projects.Add(otherProject);
            data.ChatTags.Add(tag);
            using var main = CreateMain(new DataStore(data));
            main.SelectedProjectFilter = project.Id;
            main.SetChatFilter(new ChatListFilter([tag.Id], ChatFilterStatus.Read));
            main.IsArchiveExpanded = true;
            Assert.Contains(active, Rows(main.ChatGroups));
            Assert.Equal(50, Rows(main.ArchivedChatGroups).Length);
            Assert.DoesNotContain(other, Rows(main.ArchivedChatGroups));
            Assert.True(main.HasMoreArchivedChats);
            main.LoadMoreArchivedChatsCommand.Execute(null);
            Assert.Equal(55, Rows(main.ArchivedChatGroups).Length);
            Assert.False(main.HasMoreArchivedChats);

            main.SetChatFilter(new ChatListFilter([tag.Id], ChatFilterStatus.Working));
            Assert.Empty(main.ChatGroups);
            Assert.False(main.HasArchivedChats);
            Assert.True(main.ShowChatFilterEmpty);
            main.RefreshChatList();
            main.IsArchiveExpanded = false;
            Assert.True(await main.RevealChatAsync(archives[^1]));
            Assert.True(main.IsArchiveExpanded);
            Assert.Contains(archives[^1], Rows(main.ArchivedChatGroups));
            Assert.True(archives[^1].IsArchived);
            Assert.Same(archives[^1], main.ChatVM.CurrentChat);

            main.SelectedProjectFilter = otherProject.Id;
            Assert.Equal(other, Assert.Single(Rows(main.ArchivedChatGroups)));
        }, CancellationToken.None);
    }
}
