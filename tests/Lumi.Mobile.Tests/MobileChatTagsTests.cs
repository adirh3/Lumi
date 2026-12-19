using System.Collections.Concurrent;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Views;
using Lumi.Remote.Protocol;
using Xunit;

namespace Lumi.Mobile.Tests;

public sealed class MobileChatTagsTests
{
    [Fact]
    public void ChatTagBrushes_ParsesHexAppliesSubtleAlphaAndFallsBackOnInvalidInput()
    {
        var solid = Assert.IsAssignableFrom<ISolidColorBrush>(ChatTagBrushes.FromHex("#35C2A8"));
        Assert.Equal(Color.Parse("#35C2A8"), solid.Color);

        var subtle = Assert.IsAssignableFrom<ISolidColorBrush>(ChatTagBrushes.FromHex("#35C2A8", subtle: true));
        Assert.Equal(0x2E, subtle.Color.A);
        Assert.Equal(solid.Color.R, subtle.Color.R);
        Assert.Equal(solid.Color.G, subtle.Color.G);
        Assert.Equal(solid.Color.B, subtle.Color.B);

        var fallback = Assert.IsAssignableFrom<ISolidColorBrush>(ChatTagBrushes.FromHex("not-a-color"));
        Assert.Equal(Color.Parse("#6E8BFF"), fallback.Color);

        // Cached instance reuse avoids allocating duplicate brushes per render.
        Assert.Same(solid, ChatTagBrushes.FromHex("  #35c2a8  "));
    }

    [Fact]
    public void RemoteProtocol_RoundTripsChatTagFieldsThroughSourceGeneratedJson()
    {
        var tagId = Guid.NewGuid();
        var snapshot = new RemoteSnapshot
        {
            HostName = "TEST-PC",
            Chats = new RemoteChatPage
            {
                TagId = tagId,
                TotalCount = 1,
                Groups =
                [
                    new RemoteChatGroup
                    {
                        Label = "Today",
                        Chats =
                        [
                            new RemoteChat
                            {
                                Id = Guid.NewGuid(),
                                Title = "Design review",
                                TagId = tagId,
                                TagName = "Design",
                                TagColor = "#A78BFA"
                            }
                        ]
                    }
                ]
            },
            Library = new RemoteLibrary
            {
                ChatTags =
                [
                    new RemoteChatTag { Id = tagId, Name = "Design", Color = "#A78BFA" }
                ]
            }
        };

        var json = JsonSerializer.Serialize(snapshot, RemoteJsonContext.Default.RemoteSnapshot);
        var roundTripped = JsonSerializer.Deserialize(json, RemoteJsonContext.Default.RemoteSnapshot);

        Assert.NotNull(roundTripped);
        Assert.Equal(tagId, roundTripped.Chats.TagId);
        var chat = Assert.Single(roundTripped.Chats.Groups.SelectMany(group => group.Chats));
        Assert.Equal(tagId, chat.TagId);
        Assert.Equal("Design", chat.TagName);
        Assert.Equal("#A78BFA", chat.TagColor);
        var tag = Assert.Single(roundTripped.Library.ChatTags);
        Assert.Equal(tagId, tag.Id);
        Assert.Equal("Design", tag.Name);
        Assert.Equal("#A78BFA", tag.Color);
    }

    [Fact]
    public Task SearchTagFilter_FiltersCombinesWithQuerySearchesByTagNameClearsAndReconciles() =>
        RunOnUiThreadAsync(async ui =>
    {
        await using var desktop = new FakeLumiDesktop();
        var workTag = new RemoteChatTag { Id = Guid.NewGuid(), Name = "Work", Color = "#35C2A8" };
        var homeTag = new RemoteChatTag { Id = Guid.NewGuid(), Name = "Personal", Color = "#F59E0B" };
        var sprintChat = new RemoteChat
        {
            Id = Guid.NewGuid(),
            Title = "Sprint triage",
            TagId = workTag.Id,
            TagName = workTag.Name,
            TagColor = workTag.Color,
            MessageCount = 3
        };
        var releaseChat = new RemoteChat
        {
            Id = Guid.NewGuid(),
            Title = "Release checklist",
            TagId = workTag.Id,
            TagName = workTag.Name,
            TagColor = workTag.Color,
            MessageCount = 2
        };
        var tripChat = new RemoteChat
        {
            Id = Guid.NewGuid(),
            Title = "Summer vacation",
            TagId = homeTag.Id,
            TagName = homeTag.Name,
            TagColor = homeTag.Color,
            MessageCount = 4
        };
        var untaggedChat = new RemoteChat
        {
            Id = Guid.NewGuid(),
            Title = "Quick question",
            MessageCount = 1
        };

        desktop.Snapshot = new RemoteSnapshot
        {
            HostName = "TEST-PC",
            IsConnected = true,
            ActiveChatId = sprintChat.Id,
            ActiveChat = sprintChat,
            Chats = new RemoteChatPage
            {
                TotalCount = 4,
                Groups =
                [
                    new RemoteChatGroup
                    {
                        Label = "Today",
                        Chats = [sprintChat, releaseChat, tripChat, untaggedChat]
                    }
                ]
            },
            Library = new RemoteLibrary
            {
                ChatTags = [workTag, homeTag]
            }
        };
        desktop.Capabilities.Add(RemoteProtocol.Capabilities.ScopedPayloadsV1);
        desktop.Start();

        await using var shell = CreateShell(ui);
        await PairAsync(shell, desktop);

        await WaitAsync(() => shell.ChatTags.Count == 2 && shell.ChatList.TotalChats == 4,
            "initial chat tags and chats to load");
        Assert.True(shell.HasChatTags);

        var loadedSprint = shell.ChatList.Groups
            .SelectMany(group => group.Chats)
            .Single(chat => chat.Id == sprintChat.Id);
        Assert.True(loadedSprint.HasTag);
        Assert.Equal("Work", loadedSprint.TagName);
        Assert.Equal("#35C2A8", loadedSprint.TagColor);
        Assert.Contains("Work", loadedSprint.AccessibilityName);

        var loadedUntagged = shell.ChatList.Groups
            .SelectMany(group => group.Chats)
            .Single(chat => chat.Id == untaggedChat.Id);
        Assert.False(loadedUntagged.HasTag);

        // Open Search and wait for the server-paged chat fetch before exercising tag/query filters.
        var initialSearchRequests = desktop.ChatRequestCount;
        shell.OpenSearchCommand.Execute(null);
        await WaitAsync(() => desktop.ChatRequestCount > initialSearchRequests
            && !shell.SearchChatList.IsRefreshing
            && shell.SearchChatList.MatchingChatCount == 4, "all 4 chats in search from server");

        var beforeTagRequests = desktop.ChatRequestCount;
        var workFilter = shell.ChatTags.Single(tag => tag.Id == workTag.Id);
        shell.ToggleSearchTagFilterCommand.Execute(workFilter);
        await WaitAsync(() => desktop.ChatRequestCount > beforeTagRequests
            && !shell.SearchChatList.IsRefreshing
            && shell.SearchChatList.MatchingChatCount == 2, "work tag filter to return 2 chats");
        Assert.True(workFilter.IsSelected);
        Assert.True(shell.SearchChatList.HasTagFilter);
        Assert.True(shell.SearchChatList.HasActiveFilter);
        Assert.Equal([sprintChat.Id, releaseChat.Id],
            shell.SearchChatList.Groups.SelectMany(group => group.Chats).Select(chat => chat.Id).ToHashSet());

        // Combine tag filter with a search query.
        var beforeCombinedRequests = desktop.ChatRequestCount;
        shell.SearchChatList.SearchText = "release";
        await WaitAsync(() => desktop.ChatRequestCount > beforeCombinedRequests
            && !shell.SearchChatList.IsRefreshing
            && shell.SearchChatList.MatchingChatCount == 1, "combined tag + query filter");
        Assert.Equal(releaseChat.Id,
            Assert.Single(shell.SearchChatList.Groups.SelectMany(group => group.Chats)).Id);

        // ClearSearch clears both search text and tag filter together in a single server request.
        var beforeClearRequests = desktop.ChatRequestCount;
        shell.SearchChatList.ClearSearchCommand.Execute(null);
        await WaitAsync(() => desktop.ChatRequestCount > beforeClearRequests
            && !shell.SearchChatList.IsRefreshing
            && shell.SearchChatList.MatchingChatCount == 4, "clearing search and tag filter");
        Assert.False(workFilter.IsSelected);
        Assert.False(shell.SearchChatList.HasActiveFilter);
        Assert.Equal(beforeClearRequests + 1, desktop.ChatRequestCount);

        // Free-text query matches chats by tag name too.
        var beforeTagNameSearchRequests = desktop.ChatRequestCount;
        shell.SearchChatList.SearchText = "personal";
        await WaitAsync(() => desktop.ChatRequestCount > beforeTagNameSearchRequests
            && !shell.SearchChatList.IsRefreshing
            && shell.SearchChatList.MatchingChatCount == 1, "searching by tag name");
        Assert.Equal(tripChat.Id,
            Assert.Single(shell.SearchChatList.Groups.SelectMany(group => group.Chats)).Id);

        // Reopening Search resets the tag filter, refreshes catalog updates with libraryCatalogOnly
        // (scoped=true without library=true or chats=true), and keeps Search subscribed to SSE library updates.
        var beforeResetSearchRequests = desktop.ChatRequestCount;
        shell.SearchChatList.ClearSearchCommand.Execute(null);
        await WaitAsync(() => desktop.ChatRequestCount > beforeResetSearchRequests
            && !shell.SearchChatList.IsRefreshing
            && shell.SearchChatList.MatchingChatCount == 4, "clearing tag-name search settled");

        var beforeReselectWorkRequests = desktop.ChatRequestCount;
        shell.ToggleSearchTagFilterCommand.Execute(workFilter);
        await WaitAsync(() => shell.SearchChatList.TagFilterId == workTag.Id
            && desktop.ChatRequestCount > beforeReselectWorkRequests
            && !shell.SearchChatList.IsRefreshing
            && shell.SearchChatList.MatchingChatCount == 2, "tag filter reload settled");

        var newTag = new RemoteChatTag { Id = Guid.NewGuid(), Name = "Urgent", Color = "#FB7185" };
        desktop.Snapshot.Library.ChatTags = [workTag, homeTag, newTag];
        shell.Page = MobilePage.Chat;
        await WaitAsync(() => desktop.LastSubscription?.IncludeLibrary == false,
            "Chat page subscription to exclude library");

        var beforeReopenRequests = desktop.ChatRequestCount;
        shell.OpenSearchCommand.Execute(null);
        await WaitAsync(() => shell.ChatTags.Any(tag => tag.Id == newTag.Id),
            "new tag from desktop to appear after reopening Search");
        await WaitAsync(() => desktop.LastSubscription?.IncludeLibrary == true,
            "Search page subscription to include library updates");
        await WaitAsync(() => desktop.ChatRequestCount > beforeReopenRequests
            && !shell.SearchChatList.IsRefreshing, "OpenSearch chat fetch settled");
        Assert.Null(shell.SearchChatList.TagFilterId);
        Assert.Contains("scoped=true", desktop.LastSnapshotQuery ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("library=true", desktop.LastSnapshotQuery ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("chats=true", desktop.LastSnapshotQuery ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.True(desktop.ChatRequestCount - beforeReopenRequests <= 1,
            $"Expected at most 1 /lumi/chats fetch on OpenSearch, got {desktop.ChatRequestCount - beforeReopenRequests}.");

        // Deleting an actively selected tag over SSE library broadcast clears the stale filter.
        var urgentFilter = shell.ChatTags.Single(tag => tag.Id == newTag.Id);
        shell.ToggleSearchTagFilterCommand.Execute(urgentFilter);
        await WaitAsync(() => shell.SearchChatList.TagFilterId == newTag.Id, "urgent tag selected");

        var updatedLibrary = new RemoteLibrary { ChatTags = [workTag, homeTag] };
        desktop.Snapshot.Library = updatedLibrary;
        await desktop.PushAsync(RemoteProtocol.Events.Library,
            JsonSerializer.Serialize(updatedLibrary, RemoteJsonContext.Default.RemoteLibrary));
        await WaitAsync(() => shell.SearchChatList.TagFilterId is null && shell.ChatTags.Count == 2,
            "deleted tag filter to reconcile cleanly");

        // Updating active chat status keeps its tag metadata intact in the drawer list.
        await desktop.PushAsync(RemoteProtocol.Events.ChatStatus,
            JsonSerializer.Serialize(new RemoteChatStatus
            {
                ChatId = sprintChat.Id,
                IsBusy = true,
                StatusText = "Working"
            }, RemoteJsonContext.Default.RemoteChatStatus));
        await WaitAsync(() => shell.ChatList.Groups
            .SelectMany(group => group.Chats)
            .Single(chat => chat.Id == sprintChat.Id).IsRunning, "active chat to reflect running status");
        var promotedSprint = shell.ChatList.Groups
            .SelectMany(group => group.Chats)
            .Single(chat => chat.Id == sprintChat.Id);
        Assert.Equal(workTag.Id, promotedSprint.TagId);
        Assert.Equal("Work", promotedSprint.TagName);
        Assert.Equal("#35C2A8", promotedSprint.TagColor);
    });

    [Fact]
    public Task PromoteActiveChat_AndPromoteChat_DoNotResurrectRemovedOrDeletedTag() =>
        RunOnUiThreadAsync(async ui =>
    {
        var workTag = new RemoteChatTag { Id = Guid.NewGuid(), Name = "Work", Color = "#35C2A8" };
        var sprintChat = new RemoteChat
        {
            Id = Guid.NewGuid(),
            Title = "Sprint planning",
            TagId = workTag.Id,
            TagName = workTag.Name,
            TagColor = workTag.Color,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        await using var desktop = new FakeLumiDesktop
        {
            Snapshot = new RemoteSnapshot
            {
                ActiveChatId = sprintChat.Id,
                Chats = new RemoteChatPage
                {
                    TotalCount = 1,
                    Groups = [new RemoteChatGroup { Label = "Today", Chats = [sprintChat] }]
                },
                Library = new RemoteLibrary { ChatTags = [workTag] }
            },
            Transcript = new RemoteTranscript { ChatId = sprintChat.Id, Title = sprintChat.Title }
        };
        desktop.Start();

        await using var shell = CreateShell(ui);
        await PairAsync(shell, desktop);

        // Open the chat from Search so _adoptedChatSummary captures the tagged copy.
        shell.OpenSearchCommand.Execute(null);
        await WaitAsync(() => shell.SearchChatList.MatchingChatCount == 1, "search list loaded");
        var searchRow = shell.SearchChatList.Groups.SelectMany(group => group.Chats).Single();
        shell.SearchChatList.OpenChatCommand.Execute(searchRow);
        await WaitAsync(() => shell.Page == MobilePage.Chat && shell.Chat.ChatId == sprintChat.Id,
            "opened sprint chat");

        // Desktop untags the chat and pushes Events.Chats.
        var untaggedSprint = new RemoteChat
        {
            Id = sprintChat.Id,
            Title = sprintChat.Title,
            UpdatedAt = DateTimeOffset.UtcNow.AddSeconds(1)
        };
        desktop.Snapshot.Chats.Groups[0].Chats = [untaggedSprint];
        await desktop.PushAsync(RemoteProtocol.Events.Chats,
            JsonSerializer.Serialize(new RemoteChatPage
            {
                TotalCount = 1,
                Groups = [new RemoteChatGroup { Label = "Today", Chats = [untaggedSprint] }]
            }, RemoteJsonContext.Default.RemoteChatPage));
        await WaitAsync(() => !shell.ChatList.Groups.SelectMany(group => group.Chats).Single().HasTag,
            "untagged chat row to apply");

        // Active chat status promotion must NOT resurrect the stale tag from _adoptedChatSummary.
        await desktop.PushAsync(RemoteProtocol.Events.ChatStatus,
            JsonSerializer.Serialize(new RemoteChatStatus
            {
                ChatId = sprintChat.Id,
                IsBusy = true,
                StatusText = "Working"
            }, RemoteJsonContext.Default.RemoteChatStatus));
        await WaitAsync(() => shell.ChatList.Groups.SelectMany(group => group.Chats).Single().IsRunning,
            "active chat status update to apply");
        var rowAfterStatus = shell.ChatList.Groups.SelectMany(group => group.Chats).Single();
        Assert.False(rowAfterStatus.HasTag);
        Assert.Null(rowAfterStatus.TagName);
        Assert.Null(shell.ChatList.FindLoadedChat(sprintChat.Id)?.TagId);

        // Direct ChatList.PromoteChat with a stale tagged incoming copy must also preserve the live untagged row.
        shell.ChatList.PromoteChat(new RemoteChat
        {
            Id = sprintChat.Id,
            Title = sprintChat.Title,
            TagId = workTag.Id,
            TagName = workTag.Name,
            TagColor = workTag.Color,
            UpdatedAt = DateTimeOffset.UtcNow.AddSeconds(2)
        });
        var rowAfterDirectPromote = shell.ChatList.Groups.SelectMany(group => group.Chats).Single();
        Assert.False(rowAfterDirectPromote.HasTag);
        Assert.Null(rowAfterDirectPromote.TagName);
        Assert.Null(shell.ChatList.FindLoadedChat(sprintChat.Id)?.TagId);
    });

    [Fact]
    public Task ApplyLibrary_ReconcilesRenamedAndDeletedTagsAcrossPagedInChats() =>
        RunOnUiThreadAsync(async ui =>
    {
        var workTag = new RemoteChatTag { Id = Guid.NewGuid(), Name = "Work", Color = "#35C2A8" };
        var tempTag = new RemoteChatTag { Id = Guid.NewGuid(), Name = "Temp", Color = "#FB7185" };
        var now = DateTimeOffset.UtcNow;

        // Build 122 chats so the last two live past the initial 120-row page (offset >= 120).
        var allChats = Enumerable.Range(0, 120)
            .Select(i => new RemoteChat
            {
                Id = Guid.NewGuid(),
                Title = $"Chat {i:D3}",
                TagId = i == 0 ? workTag.Id : null,
                TagName = i == 0 ? workTag.Name : null,
                TagColor = i == 0 ? workTag.Color : null,
                UpdatedAt = now.AddMinutes(-i)
            })
            .ToList();
        var pagedWorkChat = new RemoteChat
        {
            Id = Guid.NewGuid(),
            Title = "Paged work chat",
            TagId = workTag.Id,
            TagName = workTag.Name,
            TagColor = workTag.Color,
            UpdatedAt = now.AddMinutes(-200)
        };
        var pagedTempChat = new RemoteChat
        {
            Id = Guid.NewGuid(),
            Title = "Paged temp chat",
            TagId = tempTag.Id,
            TagName = tempTag.Name,
            TagColor = tempTag.Color,
            UpdatedAt = now.AddMinutes(-201)
        };
        allChats.Add(pagedWorkChat);
        allChats.Add(pagedTempChat);

        var page0 = allChats.Take(RemoteProtocol.ChatPageSize).ToList();
        await using var desktop = new FakeLumiDesktop
        {
            ChatCatalog = [new RemoteChatGroup { Label = "Recent", Chats = allChats }],
            Snapshot = new RemoteSnapshot
            {
                ActiveChatId = allChats[0].Id,
                Chats = new RemoteChatPage
                {
                    TotalCount = allChats.Count,
                    HasMore = true,
                    Groups = [new RemoteChatGroup { Label = "Recent", Chats = page0 }]
                },
                Library = new RemoteLibrary { ChatTags = [workTag, tempTag] }
            },
            Transcript = new RemoteTranscript { ChatId = allChats[0].Id, Title = allChats[0].Title }
        };
        desktop.Start();

        await using var shell = CreateShell(ui);
        await PairAsync(shell, desktop);

        // Load page 2 into the drawer list so pagedWorkChat and pagedTempChat are loaded beyond offset 120.
        await shell.ChatList.LoadMoreChatsCommand.ExecuteAsync(null);
        await WaitAsync(() => shell.ChatList.Groups.SelectMany(group => group.Chats)
            .Any(chat => chat.Id == pagedTempChat.Id), "second page of drawer chats loaded");

        // Open Search so IncludeLibrary is active, then push a library update that renames workTag and deletes tempTag.
        shell.OpenSearchCommand.Execute(null);
        await WaitAsync(() => desktop.LastSubscription?.IncludeLibrary == true,
            "Search subscription active for library events");

        var renamedWorkTag = new RemoteChatTag { Id = workTag.Id, Name = "Product", Color = "#F59E0B" };
        var updatedLibrary = new RemoteLibrary { ChatTags = [renamedWorkTag] };
        desktop.Snapshot.Library = updatedLibrary;
        await desktop.PushAsync(RemoteProtocol.Events.Library,
            JsonSerializer.Serialize(updatedLibrary, RemoteJsonContext.Default.RemoteLibrary));

        await WaitAsync(() =>
        {
            var pagedWork = shell.ChatList.FindLoadedChat(pagedWorkChat.Id);
            var pagedTemp = shell.ChatList.FindLoadedChat(pagedTempChat.Id);
            return pagedWork?.TagName == "Product"
                && pagedWork.TagColor == "#F59E0B"
                && pagedTemp?.TagId is null;
        }, "renamed and deleted tags to reconcile on paged-in rows");

        var page0Work = shell.ChatList.FindLoadedChat(allChats[0].Id);
        Assert.NotNull(page0Work);
        Assert.Equal("Product", page0Work.TagName);
        Assert.Equal("#F59E0B", page0Work.TagColor);

        var pagedTempRow = shell.ChatList.Groups.SelectMany(group => group.Chats)
            .Single(chat => chat.Id == pagedTempChat.Id);
        Assert.False(pagedTempRow.HasTag);
        Assert.Null(pagedTempRow.TagName);
    });

    [Fact]
    public Task UnpairReset_ClearsFiltersWithoutTriggeringFetchesOrLoadErrors() =>
        RunOnUiThreadAsync(async ui =>
    {
        var workTag = new RemoteChatTag { Id = Guid.NewGuid(), Name = "Work", Color = "#35C2A8" };
        var projectId = Guid.NewGuid();
        var chat = new RemoteChat
        {
            Id = Guid.NewGuid(),
            Title = "Sprint planning",
            ProjectId = projectId,
            ProjectName = "Core",
            TagId = workTag.Id,
            TagName = workTag.Name,
            TagColor = workTag.Color,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        await using var desktop = new FakeLumiDesktop
        {
            Snapshot = new RemoteSnapshot
            {
                ActiveChatId = chat.Id,
                Chats = new RemoteChatPage
                {
                    TotalCount = 1,
                    Groups = [new RemoteChatGroup { Label = "Today", Chats = [chat] }]
                },
                Library = new RemoteLibrary
                {
                    Projects = [new RemoteProject { Id = projectId, Name = "Core" }],
                    ChatTags = [workTag]
                }
            },
            Transcript = new RemoteTranscript { ChatId = chat.Id, Title = chat.Title }
        };
        desktop.Start();

        await using var shell = CreateShell(ui);
        await PairAsync(shell, desktop);

        shell.ActiveProjectId = projectId;
        await WaitAsync(() => !shell.ChatList.IsRefreshing, "project filter reload settled");
        shell.OpenSearchCommand.Execute(null);
        await WaitAsync(() => !shell.SearchChatList.IsRefreshing && shell.SearchChatList.MatchingChatCount == 1,
            "search loaded");
        shell.ToggleSearchTagFilterCommand.Execute(shell.ChatTags.Single());
        await WaitAsync(() => shell.SearchChatList.TagFilterId == workTag.Id && !shell.SearchChatList.IsRefreshing,
            "tag filter reload settled");
        var beforeSearchTextRequests = desktop.ChatRequestCount;
        shell.SearchChatList.SearchText = "sprint";
        await WaitAsync(() => desktop.ChatRequestCount > beforeSearchTextRequests && !shell.SearchChatList.IsRefreshing,
            "debounced search reload settled");

        var requestsBeforeUnpair = desktop.ChatRequestCount;
        await shell.ForgetPcCommand.ExecuteAsync(null);
        await Task.Delay(250);

        Assert.Equal(requestsBeforeUnpair, desktop.ChatRequestCount);
        Assert.Null(shell.ChatList.TagFilterId);
        Assert.Null(shell.SearchChatList.TagFilterId);
        Assert.Equal("", shell.SearchChatList.SearchText);
        Assert.Null(shell.ChatList.LoadErrorText);
        Assert.Null(shell.SearchChatList.LoadErrorText);
    });

    private static MobileShellViewModel CreateShell(TestUiDispatcher ui)
    {
        var dir = Path.Combine(Path.GetTempPath(), "lumi-mobile-tag-tests", Guid.NewGuid().ToString("n"));
        return new MobileShellViewModel(
            new LumiRemoteClient("device-tags", "Test Phone"),
            new LumiDiscoveryClient(),
            new MobileSettingsStore(dir),
            ui.PostAction);
    }

    private static Task RunOnUiThreadAsync(Func<TestUiDispatcher, Task> body)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = new TestUiDispatcher(ex => tcs.TrySetException(ex));
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(dispatcher);
            dispatcher.AttachCurrentThread();
            _ = RunAsync();
            dispatcher.RunLoop();

            async Task RunAsync()
            {
                try
                {
                    await body(dispatcher);
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
                finally
                {
                    dispatcher.Complete();
                }
            }
        })
        {
            IsBackground = true,
            Name = "MobileChatTagsTests-UI"
        };
        thread.Start();
        return tcs.Task;
    }

    private sealed class TestUiDispatcher(Action<Exception> onUnhandled) : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
        private int _threadId;

        public void AttachCurrentThread() => _threadId = Environment.CurrentManagedThreadId;

        public void PostAction(Action action)
        {
            if (Environment.CurrentManagedThreadId == _threadId)
                action();
            else
                Post(_ => action(), null);
        }

        public override void Post(SendOrPostCallback d, object? state)
        {
            try
            {
                _queue.Add((d, state));
            }
            catch (InvalidOperationException)
            {
                // Ignore late posts after the test UI loop has completed or disposed.
            }
        }

        public void Complete()
        {
            try
            {
                _queue.CompleteAdding();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void RunLoop()
        {
            try
            {
                foreach (var (callback, state) in _queue.GetConsumingEnumerable())
                {
                    try
                    {
                        callback(state);
                    }
                    catch (Exception ex)
                    {
                        onUnhandled(ex);
                        Complete();
                        break;
                    }
                }
            }
            finally
            {
                _queue.Dispose();
            }
        }
    }

    private static async Task PairAsync(MobileShellViewModel shell, FakeLumiDesktop desktop)
    {
        shell.Connect.ManualAddress = desktop.BaseUrl;
        await shell.Connect.ConnectManuallyCommand.ExecuteAsync(null);
        shell.Connect.PairingCode = desktop.PairingCode!;
        await shell.Connect.SubmitCodeCommand.ExecuteAsync(null);
        await WaitAsync(() => shell.IsConnected, "shell to connect");
        await desktop.SubscriberConnected.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static async Task WaitAsync(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return;
            await Task.Delay(25);
        }

        Assert.Fail($"Timed out waiting for: {because}");
    }
}

[Collection("Headless mobile UI")]
public sealed class MobileChatTagsUiTests
{
    [Fact]
    public async Task DrawerAndSearch_RenderTagBadgesAndTouchSafeTagFilterPills()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            await using var model = new MobileShellViewModel(store: session.NewStore(), post: action => action());
            model.IsPaired = model.IsConnected = model.IsHostReady = true;
            model.HostName = "Preview PC";

            var workTag = new RemoteChatTag { Id = Guid.NewGuid(), Name = "Work", Color = "#35C2A8" };
            var personalTag = new RemoteChatTag { Id = Guid.NewGuid(), Name = "Personal", Color = "#FB7185" };
            var taggedChat = new RemoteChat
            {
                Id = Guid.NewGuid(),
                Title = "Architecture notes",
                TagId = workTag.Id,
                TagName = workTag.Name,
                TagColor = workTag.Color,
                MessageCount = 5
            };
            var untaggedChat = new RemoteChat
            {
                Id = Guid.NewGuid(),
                Title = "Untagged thread",
                MessageCount = 2
            };

            model.ChatList.Apply([new RemoteChatGroup
            {
                Label = "Today",
                Chats = [taggedChat, untaggedChat]
            }]);
            model.ChatTags.Add(new ChatTagFilterItemViewModel { Id = workTag.Id, Name = workTag.Name, Color = workTag.Color });
            model.ChatTags.Add(new ChatTagFilterItemViewModel { Id = personalTag.Id, Name = personalTag.Name, Color = personalTag.Color });

            var view = new MobileShellView { DataContext = model };
            var window = new Window { Width = 390, Height = 844, Content = view };
            try
            {
                window.Show();
                model.IsNavigationOpen = true;
                await SettleAsync(window);

                // Drawer renders #ChatTagBadge ONLY for tagged chats, never for untagged chats.
                var drawer = view.GetVisualDescendants().OfType<MobileDrawerView>()
                    .Single(control => control.Name == "DrawerContent");
                var visibleBadges = drawer.GetVisualDescendants().OfType<Border>()
                    .Where(border => border.Name == "ChatTagBadge" && border.IsEffectivelyVisible)
                    .ToArray();
                var badge = Assert.Single(visibleBadges);
                var badgeLabel = Assert.Single(badge.GetVisualDescendants().OfType<TextBlock>());
                Assert.Equal("Work", badgeLabel.Text);
                var badgeDot = Assert.Single(
                    badge.GetVisualDescendants().OfType<Border>(),
                    border => border.Classes.Contains("chat-tag-dot"));
                Assert.Equal(Color.Parse("#35C2A8"),
                    Assert.IsAssignableFrom<ISolidColorBrush>(badgeDot.Background).Color);

                // Open Search: tag filter bar is visible with touch-safe >= 48dp pills and result tag badges.
                model.OpenSearchCommand.Execute(null);
                await SettleAsync(window);

                var searchView = view.GetVisualDescendants().OfType<MobileSearchView>().Single();
                var filterBar = searchView.GetVisualDescendants().OfType<ScrollViewer>()
                    .Single(scroll => scroll.Name == "SearchTagFilterBar");
                Assert.True(filterBar.IsEffectivelyVisible);

                var filterButtons = filterBar.GetVisualDescendants().OfType<ToggleButton>()
                    .Where(button => button.Classes.Contains("search-tag-filter") && button.IsEffectivelyVisible)
                    .ToArray();
                Assert.Equal(2, filterButtons.Length);
                Assert.All(filterButtons, button =>
                {
                    Assert.True(button.Bounds.Height >= 48 - 0.5,
                        $"Expected >= 48dp touch target, got {button.Bounds.Height:0.##}dp.");
                    Assert.Equal(false, button.IsChecked);

                    // Strata's ToggleButton PART_Surface must stay transparent so only the chip surface paints.
                    var surface = button.GetVisualDescendants().OfType<Border>()
                        .FirstOrDefault(border => border.Name == "PART_Surface");
                    if (surface is not null)
                    {
                        var bg = surface.Background as ISolidColorBrush;
                        Assert.True(bg is null || bg.Color.A == 0,
                            $"Expected transparent PART_Surface background, got {bg?.Color}.");
                    }
                });

                var searchBadges = searchView.GetVisualDescendants().OfType<Border>()
                    .Where(border => border.Name == "SearchChatTagBadge" && border.IsEffectivelyVisible)
                    .ToArray();
                var searchBadge = Assert.Single(searchBadges);
                Assert.Equal("Work",
                    Assert.Single(searchBadge.GetVisualDescendants().OfType<TextBlock>()).Text);

                async Task TapAsync(ToggleButton button)
                {
                    var center = button.TranslatePoint(
                        new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                    window.MouseDown(center, MouseButton.Left);
                    window.MouseUp(center, MouseButton.Left);
                    await SettleAsync(window);
                }

                // Tapping pill 0 selects Work and keeps ToggleButton.IsChecked in sync.
                await TapAsync(filterButtons[0]);
                Assert.True(model.ChatTags[0].IsSelected);
                Assert.Equal(true, filterButtons[0].IsChecked);
                Assert.Equal(false, filterButtons[1].IsChecked);
                Assert.Equal(1, model.SearchChatList.MatchingChatCount);

                // Tapping pill 1 switches selection cleanly from Work to Personal.
                await TapAsync(filterButtons[1]);
                Assert.False(model.ChatTags[0].IsSelected);
                Assert.True(model.ChatTags[1].IsSelected);
                Assert.Equal(false, filterButtons[0].IsChecked);
                Assert.Equal(true, filterButtons[1].IsChecked);
                Assert.Equal(0, model.SearchChatList.MatchingChatCount);

                // Tapping pill 1 again clears the filter and restores all rows.
                await TapAsync(filterButtons[1]);
                Assert.False(model.ChatTags[1].IsSelected);
                Assert.Equal(false, filterButtons[1].IsChecked);
                Assert.Equal(2, model.SearchChatList.MatchingChatCount);

                // Selecting via tap and then clearing programmatically via ClearSearch keeps IsChecked in sync.
                await TapAsync(filterButtons[0]);
                Assert.Equal(true, filterButtons[0].IsChecked);
                model.SearchChatList.ClearSearchCommand.Execute(null);
                await SettleAsync(window);
                Assert.False(model.ChatTags[0].IsSelected);
                Assert.Equal(false, filterButtons[0].IsChecked);
                Assert.Equal(2, model.SearchChatList.MatchingChatCount);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    private static async Task SettleAsync(Window window)
    {
        window.InvalidateMeasure();
        Dispatcher.UIThread.RunJobs();
        await Task.Delay(220);
        window.InvalidateMeasure();
        Dispatcher.UIThread.RunJobs();
    }
}
