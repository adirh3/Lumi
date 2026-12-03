using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using Xunit;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class ChatSuggestionPersistenceTests
{
    [Fact]
    public async Task LoadChatAsync_RestoresPersistedSuggestionsPerChat()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            var firstChat = CreateChatWithSuggestions("First chat", ["Run code review", "Push changes"]);
            var secondChat = CreateChatWithSuggestions("Second chat", ["Plan my day"]);
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false
                },
                Chats = [firstChat, secondChat]
            };

            var viewModel = new ChatViewModel(new DataStore(data), TestCopilot.Shared);

            await viewModel.LoadChatAsync(firstChat);
            Assert.Equal("Run code review", viewModel.SuggestionA);
            Assert.Equal("Push changes", viewModel.SuggestionB);
            Assert.True(viewModel.HasSuggestions);

            await viewModel.LoadChatAsync(secondChat);
            Assert.Equal("Plan my day", viewModel.SuggestionA);
            Assert.Equal("", viewModel.SuggestionB);

            await viewModel.LoadChatAsync(firstChat);
            Assert.Equal("Run code review", viewModel.SuggestionA);
            Assert.Equal("Push changes", viewModel.SuggestionB);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task LoadChatAsync_DoesNotRestoreSuggestionsAfterNewerUserMessage()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            var chat = CreateChatWithSuggestions("Stale suggestions", ["Run code review"]);
            chat.Messages.Add(new ChatMessage
            {
                Role = "user",
                Content = "Actually, do something else"
            });
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false
                },
                Chats = [chat]
            };

            var viewModel = new ChatViewModel(new DataStore(data), TestCopilot.Shared);

            await viewModel.LoadChatAsync(chat);

            Assert.Equal("", viewModel.SuggestionA);
            Assert.False(viewModel.HasSuggestions);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task QueueChatCompletionFollowUps_GeneratesSuggestionsForInactiveChat()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            var activeChat = CreateCompletedChat("Active chat");
            var inactiveChat = CreateCompletedChat("Inactive chat");
            var inactiveAssistantMessage = inactiveChat.Messages.Last(static message => message.Role == "assistant");
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false
                },
                Chats = [activeChat, inactiveChat]
            };

            using var viewModel = new ChatViewModel(new DataStore(data), TestCopilot.Shared)
            {
                FollowUpSuggestionGenerator = _ => Task.FromResult<List<string>?>(["Show me the details"])
            };
            var settled = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
            viewModel.ChatEvents.SuggestionsSettled += (chatId, _) => settled.TrySetResult(chatId);

            await viewModel.LoadChatAsync(activeChat);
            viewModel.QueueChatCompletionFollowUps(inactiveChat);
            Assert.Equal(inactiveChat.Id, await settled.Task.WaitAsync(TimeSpan.FromSeconds(10)));

            Assert.Equal(inactiveAssistantMessage.Id, inactiveChat.FollowUpSuggestionAssistantMessageId);
            Assert.Equal(["Show me the details"], inactiveChat.FollowUpSuggestions);
            Assert.Equal(activeChat.Id, viewModel.CurrentChat?.Id);
            Assert.False(viewModel.IsSuggestionsGenerating);
            Assert.Equal("", viewModel.SuggestionA);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task FinishedReplyTellsPhonesWhenItsSuggestionsSettle()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            var chat = CreateCompletedChat("Phones");
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false
                },
                Chats = [chat]
            };
            using var viewModel = new ChatViewModel(new DataStore(data), TestCopilot.Shared)
            {
                FollowUpSuggestionGenerator = _ => Task.FromResult<List<string>?>(["Show me the details"])
            };
            var settled = new List<(Guid ChatId, IReadOnlyList<string> Suggestions)>();
            var firstSettled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            viewModel.ChatEvents.SuggestionsSettled += (chatId, suggestions) =>
            {
                settled.Add((chatId, suggestions));
                firstSettled.TrySetResult();
            };

            // Phones holding the reply hear once its suggestions are written, whatever came of them.
            viewModel.QueueChatCompletionFollowUps(chat);
            await firstSettled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var first = Assert.Single(settled);
            Assert.Equal(chat.Id, first.ChatId);
            Assert.Equal(["Show me the details"], first.Suggestions);

            // With suggestions off, they hear at once that none are coming.
            data.Settings.SuggestFollowUps = false;
            chat.Messages.Add(new ChatMessage { Role = "user", Content = "And then?" });
            chat.Messages.Add(new ChatMessage { Role = "assistant", Content = "Then this." });
            viewModel.QueueChatCompletionFollowUps(chat);
            Assert.Equal(2, settled.Count);
            Assert.Empty(settled[1].Suggestions);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task MyLumiOffersNoReplyChips_AndPhonesHearNoneAreComing()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            var chat = CreateChatWithSuggestions("Pixel", ["Run code review"]);
            chat.IsCompanion = true;
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false
                },
                Chats = [chat]
            };
            var written = false;
            using var viewModel = new ChatViewModel(new DataStore(data), TestCopilot.Shared)
            {
                FollowUpSuggestionGenerator = _ =>
                {
                    written = true;
                    return Task.FromResult<List<string>?>(["Show me the details"]);
                }
            };
            var settled = new List<IReadOnlyList<string>>();
            viewModel.ChatEvents.SuggestionsSettled += (_, suggestions) => settled.Add(suggestions);

            await viewModel.LoadChatAsync(chat);
            Assert.False(viewModel.HasSuggestions);

            viewModel.QueueChatCompletionFollowUps(chat);
            Assert.False(written);
            Assert.Empty(Assert.Single(settled));
            Assert.False(viewModel.IsSuggestionsGenerating);
        }, CancellationToken.None);
    }

    [Fact]
    public void PendingChatSwitchSuppressesPreviousChatBackgroundSuggestions()
    {
        var activeChat = CreateCompletedChat("Active chat");
        var targetChat = CreateCompletedChat("Target chat");
        var data = new AppData
        {
            Settings = new UserSettings
            {
                AutoSaveChats = false,
                EnableMemoryAutoSave = false
            },
            Chats = [activeChat, targetChat]
        };

        var viewModel = new ChatViewModel(new DataStore(data), TestCopilot.Shared)
        {
            CurrentChat = activeChat
        };
        InvokePrivate(viewModel, "ApplyDisplayedSuggestions", new List<string> { "Active suggestion" });
        Assert.Equal("Active suggestion", viewModel.SuggestionA);

        // Simulate the synchronous start of LoadChatAsync(targetChat): the
        // old chat remains CurrentChat until history loading completes, but
        // background suggestions must no longer be allowed to target it.
        SetPrivateField(viewModel, "_suggestionDisplayChatId", targetChat.Id);
        InvokePrivate(viewModel, "ClearSuggestions");

        InvokePrivate(
            viewModel,
            "TryApplyDisplayedSuggestions",
            activeChat,
            new List<string> { "Wrong chat suggestion" });

        Assert.Equal(activeChat.Id, viewModel.CurrentChat?.Id);
        Assert.Equal("", viewModel.SuggestionA);
        Assert.False(viewModel.HasSuggestions);
    }

    [Fact]
    public async Task SuggestFollowUpsSetting_HidesAndRestoresSuggestions()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            var chat = CreateChatWithSuggestions("Suggestions", ["Run code review", "Push changes"]);
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false,
                    SuggestFollowUps = false
                },
                Chats = [chat]
            };
            var viewModel = new ChatViewModel(new DataStore(data), TestCopilot.Shared);

            await viewModel.LoadChatAsync(chat);
            Assert.False(viewModel.HasSuggestions);

            InvokePrivate(viewModel, "TryApplyDisplayedSuggestions", chat, new List<string> { "Late suggestion" });
            Assert.False(viewModel.HasSuggestions);

            data.Settings.SuggestFollowUps = true;
            viewModel.ApplySuggestFollowUpsSetting();
            Assert.Equal("Run code review", viewModel.SuggestionA);
            Assert.Equal("Push changes", viewModel.SuggestionB);

            data.Settings.SuggestFollowUps = false;
            viewModel.ApplySuggestFollowUpsSetting();
            Assert.Equal("", viewModel.SuggestionA);
            Assert.False(viewModel.HasSuggestions);
        }, CancellationToken.None);
    }

    private static Chat CreateChatWithSuggestions(string title, List<string> suggestions)
    {
        var chat = CreateCompletedChat(title);
        var assistantMessage = chat.Messages.Last(static message => message.Role == "assistant");
        chat.FollowUpSuggestions = suggestions;
        chat.FollowUpSuggestionAssistantMessageId = assistantMessage.Id;
        return chat;
    }

    private static Chat CreateCompletedChat(string title)
    {
        var assistantMessage = new ChatMessage
        {
            Role = "assistant",
            Content = "Done."
        };
        return new Chat
        {
            Title = title,
            Messages =
            [
                new ChatMessage
                {
                    Role = "user",
                    Content = "Can you help?"
                },
                assistantMessage
            ]
        };
    }

    private static void SetPrivateField(object instance, string name, object? value)
        => instance.GetType()
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(instance, value);

    private static void InvokePrivate(object instance, string name, params object[] args)
        => instance.GetType()
            .GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(instance, args);
}
