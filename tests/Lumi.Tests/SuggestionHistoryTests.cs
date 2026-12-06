using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.LocalApi;
using Lumi.Services.MyLumi;
using Xunit;

namespace Lumi.Tests;

public class SuggestionHistoryTests
{
    [Fact]
    public async Task PromptCompletion_UpdatesWhenTheSamePromptIsSentWithoutAutosave()
    {
        const string text = "Review the current changes";
        var chat = new Chat { Messages = [new() { Role = "user", Content = text }] };
        var store = new DataStore(new AppData { Settings = new() { AutoSaveChats = false }, Chats = [chat] });
        Assert.Null(await store.FindPromptCompletionAsync("Review", null, CancellationToken.None));

        chat.Messages.Add(new ChatMessage { Role = "user", Content = text });
        store.NoteUnsavedPromptChange();

        Assert.Equal(text, await store.FindPromptCompletionAsync("Review", null, CancellationToken.None));
    }

    [Fact]
    public async Task PromptCompletion_UsesRepeatedAuthoredPromptsFromTheCurrentProject()
    {
        var project = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var chat = new Chat
        {
            ProjectId = project,
            Messages =
            [
                new() { Role = "user", Content = "Run tests", Timestamp = now },
                new() { Role = "user", Content = "run tests", Timestamp = now.AddDays(-1) },
                new() { Role = "user", Content = "Run the full build", Timestamp = now.AddMinutes(1) },
                new() { Role = "user", Author = "Lumi Job", Content = "Run the full build", Timestamp = now.AddMinutes(2) },
                new() { Role = "assistant", Content = "Run the full build", Timestamp = now.AddMinutes(3) }
            ]
        };
        var otherChat = new Chat
        {
            Messages = Enumerable.Range(0, 3).Select(_ => new ChatMessage
            {
                Role = "user", Content = "Run the full build", Timestamp = now
            }).ToList()
        };
        var store = new DataStore(new AppData { Chats = [chat, otherChat] });

        Assert.Equal("Run tests", await store.FindPromptCompletionAsync("run t", project, CancellationToken.None));
        Assert.Equal("Run the full build", await store.FindPromptCompletionAsync("Run t", null, CancellationToken.None));
        Assert.Null(await store.FindPromptCompletionAsync("Run tests", project, CancellationToken.None));
        Assert.Null(await store.FindPromptCompletionAsync("Run the", project, CancellationToken.None));
        Assert.Null(await store.FindPromptCompletionAsync("Run t", Guid.NewGuid(), CancellationToken.None));
    }

    [Theory]
    [InlineData("current ch", "current changes")]
    [InlineData("Please REVIEW the curr", "Please REVIEW the current changes")]
    [InlineData("Please check the curr", "Please check the current changes")]
    [InlineData("Please check the current changes", null)]
    [InlineData("Please check the cu", "Please check the current changes")]
    [InlineData("Please check cu", null)]
    [InlineData("preview", null)]
    [InlineData("view", null)]
    [InlineData("Please #curr", null)]
    public async Task PromptCompletion_ContinuesMatchingWordsWithoutReplacingTheOpening(string draft, string? expected)
    {
        var chat = new Chat
        {
            Messages =
            [
                new() { Role = "user", Content = "Review the current changes" },
                new() { Role = "user", Content = "Review the current changes" }
            ]
        };
        var store = new DataStore(new AppData { Chats = [chat] });

        Assert.Equal(expected, await store.FindPromptCompletionAsync(draft, null, CancellationToken.None));
    }

    [Fact]
    public async Task PromptCompletion_PrefersMoreMatchingWordsThenTheStartOfAPromptOverFrequency()
    {
        var chat = new Chat();
        foreach (var (text, count) in new[]
        {
            ("Review the current changes", 2),
            ("Check the current branch", 3),
            ("Current status please", 4),
            ("Show current tasks", 5),
            ("Changes since yesterday", 2)
        })
            for (var i = 0; i < count; i++)
                chat.Messages.Add(new ChatMessage { Role = "user", Content = text });
        var store = new DataStore(new AppData { Chats = [chat] });

        Assert.Equal("Please review the current changes",
            await store.FindPromptCompletionAsync("Please review the curr", null, CancellationToken.None));
        Assert.Equal("Please show me the current branch",
            await store.FindPromptCompletionAsync("Please show me the curr", null, CancellationToken.None));
        Assert.Equal("Current status please",
            await store.FindPromptCompletionAsync("Curr", null, CancellationToken.None));
        Assert.Null(await store.FindPromptCompletionAsync("Please review the current changes", null, CancellationToken.None));
    }

    [Fact]
    public async Task SuggestionHistory_ConcurrentSurfacesShareOneSnapshot()
    {
        var chat = new Chat
        {
            Messages =
            [
                new ChatMessage { Role = "user", Content = "Run code review on these changes" },
                new ChatMessage { Role = "user", Content = "Run code review on these changes" }
            ]
        };
        var store = new DataStore(new AppData { Chats = [chat] });
        var snapshots = new Dictionary<Guid, IReadOnlyList<ChatMessage>> { [chat.Id] = chat.Messages.ToArray() };

        var histories = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(_ => store.GetSuggestionHistoryAsync(snapshots)));

        Assert.Equal(2, histories[0].Count);
        Assert.All(histories, history => Assert.Same(histories[0], history));
    }

    [Fact]
    public async Task SuggestionHistory_DropsRejectedPayloadsWithoutChangingRankedRequests()
    {
        var chat = new Chat();
        var prompts = new[]
        {
            "Commit and push to main",
            "ok, commit and push to main",
            "Run code review on these changes",
            "Run code review on these changes",
            "continue",
            "Background job triggered: scheduled review",
            new string('x', 1_000_000),
        };
        var timestamp = DateTimeOffset.UtcNow;
        chat.Messages = prompts.Select((content, index) => new ChatMessage
        {
            Role = "user",
            Content = content,
            Timestamp = timestamp.AddSeconds(index)
        }).ToList();
        chat.UpdatedAt = chat.Messages[^1].Timestamp;
        var store = new DataStore(new AppData { Chats = [chat] });
        var snapshots = new Dictionary<Guid, IReadOnlyList<ChatMessage>> { [chat.Id] = chat.Messages.ToArray() };
        var raw = await store.GetUserPromptHistoryAsync(DataStore.SuggestionHistoryScanLimit, snapshots);

        var cached = await store.GetSuggestionHistoryAsync(snapshots);

        Assert.Equal(4, cached.Count);
        var project = Guid.NewGuid();
        IReadOnlyList<SuggestionHistoryRanker.UsualReply> Rank(IEnumerable<UserPromptHistoryItem> items)
            => SuggestionHistoryRanker.RankUsualReplies(
                items, new SuggestionHistoryRanker.Scope(Guid.NewGuid(), project, _ => project, timestamp), 8);
        Assert.Equal(["Run code review on these changes", "Commit and push to main"], Rank(raw).Select(static reply => reply.Text));
        Assert.Equal(Rank(raw), Rank(cached));
        var excludedId = chat.Messages[1].Id;
        Assert.Equal(
            Rank(raw.Where(item => item.MessageId != excludedId)),
            Rank(cached.Where(item => item.MessageId != excludedId)));
        Assert.All(cached, item => Assert.True(item.Content.Length < 100));
    }

    [Fact]
    public async Task SuggestionHistory_StaleSnapshotReturnsImmediatelyAndRefreshesOnce()
    {
        var chat = new Chat
        {
            Messages = [new ChatMessage { Role = "user", Content = "Run code review on these changes" }]
        };
        var store = new DataStore(new AppData { Chats = [chat] });
        var original = await store.GetSuggestionHistoryAsync(
            new Dictionary<Guid, IReadOnlyList<ChatMessage>> { [chat.Id] = chat.Messages.ToArray() });
        chat.Messages.Add(new ChatMessage { Role = "user", Content = "Commit and push to main" });
        typeof(DataStore).GetField("_suggestionHistoryAt", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(store, DateTimeOffset.UtcNow.AddMinutes(-3));
        var snapshots = new Dictionary<Guid, IReadOnlyList<ChatMessage>> { [chat.Id] = chat.Messages.ToArray() };

        var stale = await store.GetSuggestionHistoryAsync(snapshots);
        var refresh = (Task<IReadOnlyList<UserPromptHistoryItem>>)typeof(DataStore)
            .GetField("_suggestionHistoryRefresh", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(store)!;
        var fresh = await refresh;

        Assert.Same(original, stale);
        Assert.Equal(2, fresh.Count);
        Assert.Same(fresh, await store.GetSuggestionHistoryAsync(snapshots));
    }

    [Fact]
    public async Task SuggestionHistory_IsIsolatedPerStoreAndClearedWithChats()
    {
        var chat = new Chat
        {
            Messages = [new ChatMessage { Role = "user", Content = "Run code review on these changes" }]
        };
        var store = new DataStore(new AppData { Chats = [chat] });
        var snapshots = new Dictionary<Guid, IReadOnlyList<ChatMessage>> { [chat.Id] = chat.Messages.ToArray() };
        Assert.Single(await store.GetSuggestionHistoryAsync(snapshots));
        var otherStore = new DataStore(new AppData());
        Assert.Empty(await otherStore.GetSuggestionHistoryAsync(snapshots));

        store.Data.Chats.Clear();
        await store.DeleteAllChatFilesAsync();

        Assert.Empty(await store.GetSuggestionHistoryAsync(new Dictionary<Guid, IReadOnlyList<ChatMessage>>()));
    }

    [Fact]
    public async Task SuggestionHistory_ClearedDuringRefresh_DoesNotReturnDeletedHistory()
    {
        var chat = new Chat();
        var store = new DataStore(new AppData { Chats = [chat] });
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var snapshots = new Dictionary<Guid, IReadOnlyList<ChatMessage>>
        {
            [chat.Id] = new BlockingMessageSnapshot(
                [new ChatMessage { Role = "user", Content = "Run code review on these changes" }],
                reading, resume)
        };

        var history = store.GetSuggestionHistoryAsync(snapshots);
        try
        {
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
            store.Data.Chats.Clear();
            await store.DeleteAllChatFilesAsync();
        }
        finally
        {
            resume.Set();
        }

        Assert.Empty(await history.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(await store.GetSuggestionHistoryAsync(new Dictionary<Guid, IReadOnlyList<ChatMessage>>()));
    }

    [Fact]
    public async Task SuggestionHistory_DoesNotRetainRejectedPromptPayloadOrInputSnapshots()
    {
        var chat = new Chat();
        var store = new DataStore(new AppData { Chats = [chat] });
        var rejected = await CacheHistoryWithRejectedPayloadAsync(store, chat);
        await Task.Yield();
        for (var attempt = 0; attempt < 3 && rejected.IsAlive; attempt++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            await Task.Yield();
        }

        Assert.False(rejected.IsAlive);
        GC.KeepAlive(store);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> CacheHistoryWithRejectedPayloadAsync(DataStore store, Chat chat)
    {
        var message = new ChatMessage { Role = "user", Content = new string('x', 1_000_000) };
        var rejected = new WeakReference(message.Content);
        await store.GetSuggestionHistoryAsync(new Dictionary<Guid, IReadOnlyList<ChatMessage>>
        {
            [chat.Id] = [message, new ChatMessage { Role = "user", Content = "Run code review on these changes" }]
        });
        return rejected;
    }

    private sealed class BlockingMessageSnapshot(
        IReadOnlyList<ChatMessage> messages,
        TaskCompletionSource reading,
        ManualResetEventSlim resume) : IReadOnlyList<ChatMessage>
    {
        public int Count => messages.Count;
        public ChatMessage this[int index] => messages[index];

        public IEnumerator<ChatMessage> GetEnumerator()
        {
            reading.TrySetResult();
            if (!resume.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("The history refresh was not released.");
            return messages.GetEnumerator();
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public async Task GetUserPromptHistory_ReturnsRecentUserMessagesAcrossLoadedChats()
    {
        var older = new DateTimeOffset(2026, 4, 23, 8, 0, 0, TimeSpan.Zero);
        var newer = older.AddHours(1);
        var codeReviewMessageId = Guid.NewGuid();
        var pushMessageId = Guid.NewGuid();
        var chatA = new Chat
        {
            Id = Guid.NewGuid(),
            Messages =
            [
                new ChatMessage
                {
                    Id = codeReviewMessageId,
                    Role = "user",
                    Content = "Run code review",
                    Timestamp = older
                },
                new ChatMessage
                {
                    Id = Guid.NewGuid(),
                    Role = "assistant",
                    Content = "Code review finished.",
                    Timestamp = older.AddMinutes(1)
                }
            ]
        };
        var chatB = new Chat
        {
            Id = Guid.NewGuid(),
            Messages =
            [
                new ChatMessage
                {
                    Id = pushMessageId,
                    Role = "user",
                    Content = "Push to main",
                    Timestamp = newer
                }
            ]
        };

        var store = new DataStore(new AppData { Chats = [chatA, chatB] });
        var snapshots = new Dictionary<Guid, IReadOnlyList<ChatMessage>>
        {
            [chatA.Id] = chatA.Messages.ToList(),
            [chatB.Id] = chatB.Messages.ToList()
        };

        var history = await store.GetUserPromptHistoryAsync(maxMessages: 10, snapshots);

        Assert.Equal(["Push to main", "Run code review"], history.Select(static item => item.Content));
        Assert.Equal([pushMessageId, codeReviewMessageId], history.Select(static item => item.MessageId));
    }

    [Fact]
    public async Task GetUserPromptHistory_LeavesOutMessagesTheUserDidNotWrite()
    {
        var at = new DateTimeOffset(2026, 10, 30, 9, 0, 0, TimeSpan.Zero);
        var chat = new Chat
        {
            Messages =
            [
                new ChatMessage { Role = "user", Content = "Commit and push to main", Author = "Adir", Timestamp = at },
                new ChatMessage { Role = "user", Content = "Check the open pull requests", Author = "Lumi Job - PR watcher", Timestamp = at.AddMinutes(1) },
                new ChatMessage { Role = "user", Content = "Summarize what the worker finished", Author = "Lumi Manager · Release", Timestamp = at.AddMinutes(2) },
                new ChatMessage
                {
                    Role = "user",
                    Content = "Use these selected results for the comparison",
                    Timestamp = at.AddMinutes(3),
                    InteractionReceipt = new InteractionReceipt { Title = "Results", Action = "use" }
                },
                new ChatMessage { Role = "user", Content = "Run code review from my phone", Author = "Lumi Mobile", Timestamp = at.AddMinutes(4) },
                new ChatMessage { Role = "user", Content = "greet Kiwi", Author = CompanionText.EventAuthor, Timestamp = at.AddMinutes(5) },
                new ChatMessage { Role = "user", Content = "Sent by a local app", Author = LocalChatTurn.Author, Timestamp = at.AddMinutes(6) },
            ]
        };
        var store = new DataStore(new AppData { Chats = [chat] });

        var history = await store.GetUserPromptHistoryAsync(
            maxMessages: 10,
            new Dictionary<Guid, IReadOnlyList<ChatMessage>> { [chat.Id] = chat.Messages.ToList() });

        Assert.Equal(["Run code review from my phone", "Commit and push to main"], history.Select(static item => item.Content));
    }

    [Fact]
    public async Task PromptRecall_ListsTheChatsOwnPromptsBeforeTheRestOfItsProject()
    {
        var project = Guid.NewGuid();
        var at = new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero);
        var chat = new Chat
        {
            ProjectId = project,
            Messages =
            [
                new() { Role = "user", Content = "Fix the build", Timestamp = at },
                new() { Role = "user", Content = "Continue", Timestamp = at.AddMinutes(1) },
                new() { Role = "user", Content = "Background job triggered: PR watcher\n\nJob instructions:\nCheck the PR", Timestamp = at.AddMinutes(2) },
                new() { Role = "user", Content = "Summarize the run", Author = "Lumi Job - PR watcher", Timestamp = at.AddMinutes(3) },
            ]
        };
        var sibling = new Chat
        {
            ProjectId = project,
            Messages =
            [
                new() { Role = "user", Content = "Open the PR", Timestamp = at.AddMinutes(10) },
                new() { Role = "user", Content = " continue", Timestamp = at.AddMinutes(11) },
            ]
        };
        var outside = new Chat { Messages = [new() { Role = "user", Content = "Plan my trip", Timestamp = at.AddMinutes(20) }] };
        var store = new DataStore(new AppData { Chats = [chat, sibling, outside] });

        Assert.Equal(["Continue", "Fix the build", "Open the PR"],
            await store.GetPromptRecallHistoryAsync(chat.Id, project, CancellationToken.None));
        Assert.Equal(["Plan my trip"], await store.GetPromptRecallHistoryAsync(null, null, CancellationToken.None));
    }
}
