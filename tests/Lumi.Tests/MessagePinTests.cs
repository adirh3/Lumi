using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using Xunit;

namespace Lumi.Tests;

/// <summary>Pinning single messages of a chat, and the chat's "Pinned messages" list.</summary>
public sealed class MessagePinTests
{
    // ── The pins themselves ──

    [Fact]
    public void Toggle_PinsInOrder_ThenUnpins_ReplacingTheListEachTime()
    {
        var chat = new Chat();
        var question = new ChatMessage { Role = "user", Content = "What is a monad?" };
        var answer = new ChatMessage { Role = "assistant", Content = "A monad is a pattern." };

        Assert.True(MessagePins.Toggle(chat, answer, DateTimeOffset.Now));
        var afterFirst = chat.PinnedMessages;
        Assert.True(MessagePins.Toggle(chat, question, DateTimeOffset.Now));

        // A save in progress may still be reading the previous list, so it is never changed in place.
        Assert.Single(afterFirst);
        Assert.Equal([answer.Id, question.Id], chat.PinnedMessages.Select(static pin => pin.MessageId));
        Assert.True(MessagePins.IsPinned(chat, question.Id));

        Assert.False(MessagePins.Toggle(chat, answer, DateTimeOffset.Now));
        Assert.Equal(question.Id, Assert.Single(chat.PinnedMessages).MessageId);
    }

    [Theory]
    [InlineData("tool")]
    [InlineData("reasoning")]
    [InlineData("system")]
    [InlineData("error")]
    public void Toggle_OnlyPinsWhatTheUserAndTheAssistantSaid(string role)
    {
        var chat = new Chat();

        Assert.False(MessagePins.Toggle(chat, new ChatMessage { Role = role, Content = "x" }, DateTimeOffset.Now));
        Assert.Empty(chat.PinnedMessages);
    }

    [Fact]
    public void RemoveAll_DropsOnlyTheGivenMessagesPins()
    {
        var chat = new Chat();
        var messages = Enumerable.Range(0, 3).Select(i => new ChatMessage { Role = "user", Content = $"m{i}" }).ToList();
        foreach (var message in messages)
            MessagePins.Toggle(chat, message, DateTimeOffset.Now);

        Assert.True(MessagePins.RemoveAll(chat, [messages[1].Id, messages[2].Id, Guid.NewGuid()]));
        Assert.Equal(messages[0].Id, Assert.Single(chat.PinnedMessages).MessageId);
        Assert.False(MessagePins.RemoveAll(chat, [Guid.NewGuid()]));
    }

    [Fact]
    public void BuildPreview_IsOneShortLine()
    {
        var message = new ChatMessage { Role = "assistant", Content = "First line\n\nsecond " + new string('x', 400) };

        var preview = MessagePins.BuildPreview(message);

        Assert.StartsWith("First line second", preview);
        Assert.DoesNotContain('\n', preview);
        Assert.True(preview.Length <= PinnedMessage.PreviewLength, $"{preview.Length} characters");
    }

    // ── The chat's pinned list and its messages ──

    [Fact]
    public void PinningAMessage_ListsIt_MarksIt_AndItsUnpinClearsBoth()
    {
        using var host = PinHost.Create();
        var answer = host.AddMessage("assistant", "Keep methods small.");

        host.ViewModel.TogglePinMessage(answer.Id);

        var listed = Assert.Single(host.ViewModel.WorkspacePinned.Items);
        Assert.Equal(answer.Id, listed.MessageId);
        Assert.Equal(Loc.Author_Lumi, listed.Author);
        Assert.Equal("Keep methods small.", listed.Preview);
        Assert.True(host.ViewModel.WorkspacePinned.HasItems);
        Assert.True(host.Item(answer.Id).IsPinned);
        Assert.Single(host.Chat.PinnedMessages);

        host.Item(answer.Id).UnpinCommand.Execute(null);

        Assert.Empty(host.ViewModel.WorkspacePinned.Items);
        Assert.False(host.ViewModel.WorkspacePinned.HasItems);
        Assert.False(host.Item(answer.Id).IsPinned);
        Assert.Empty(host.Chat.PinnedMessages);
    }

    [Fact]
    public void ChoosingAPin_JumpsToItsMessage_AndAMissedJumpDropsThePin()
    {
        using var host = PinHost.Create();
        var question = host.AddMessage("user", "Where is the config?");
        host.ViewModel.TogglePinMessage(question.Id);

        Assert.Equal(Loc.Author_You, Assert.Single(host.ViewModel.WorkspacePinned.Items).Author);
        host.ViewModel.JumpToPinnedMessageCommand.Execute(question.Id);
        Assert.Equal(question.Id, host.ViewModel.TakePendingMessageJump());

        host.ViewModel.OnMessageJumpMissed(question.Id);

        Assert.Empty(host.Chat.PinnedMessages);
        Assert.Empty(host.ViewModel.WorkspacePinned.Items);
        Assert.Equal(Loc.Chat_PinnedMessageGone, host.ViewModel.StatusText);
    }

    [Fact]
    public void PinsAreAWorkspaceSection_NewestFirst_WithTheirOwnChip()
    {
        using var host = PinHost.Create();
        var question = host.AddMessage("user", "Where is the config?");
        var answer = host.AddMessage("assistant", "In appsettings.json.");
        var chip = host.ViewModel.WorkspaceCategories.Single(static c => c.Category == WorkspaceCategory.Pinned);
        Assert.False(chip.IsAvailable);

        host.ViewModel.TogglePinMessage(question.Id);
        host.ViewModel.TogglePinMessage(answer.Id);

        Assert.Equal([answer.Id, question.Id], host.ViewModel.WorkspacePinned.Items.Select(static pin => pin.MessageId));
        Assert.True(host.ViewModel.HasWorkspaceContent);
        Assert.True(chip.IsAvailable);
        Assert.Equal("2", chip.CountLabel);

        host.ViewModel.WorkspaceSearchText = "appsettings";
        Assert.Equal(answer.Id, Assert.Single(host.ViewModel.WorkspacePinned.Items).MessageId);
        host.ViewModel.WorkspaceSearchText = "";

        host.ViewModel.WorkspacePinned.Items[0].UnpinCommand.Execute(answer.Id);
        Assert.Equal(question.Id, Assert.Single(host.ViewModel.WorkspacePinned.Items).MessageId);
        Assert.Equal("1", chip.CountLabel);
    }

    [Fact]
    public void EachChatShowsItsOwnPins()
    {
        using var host = PinHost.Create();
        var answer = host.AddMessage("assistant", "Pinned here");
        host.ViewModel.TogglePinMessage(answer.Id);
        var other = new Chat { Title = "other" };
        host.DataStore.Data.Chats.Add(other);

        host.ViewModel.CurrentChat = other;
        Assert.Empty(host.ViewModel.WorkspacePinned.Items);

        host.ViewModel.CurrentChat = host.Chat;
        Assert.Equal(answer.Id, Assert.Single(host.ViewModel.WorkspacePinned.Items).MessageId);
    }

    private sealed class PinHost : IDisposable
    {
        private PinHost(ChatViewModel viewModel, DataStore dataStore, Chat chat)
        {
            ViewModel = viewModel;
            DataStore = dataStore;
            Chat = chat;
        }

        public ChatViewModel ViewModel { get; }
        public DataStore DataStore { get; }
        public Chat Chat { get; }

        public static PinHost Create()
        {
            var dataStore = new DataStore(new AppData
            {
                Settings = new UserSettings { AutoSaveChats = false, EnableMemoryAutoSave = false, NotificationsEnabled = false }
            });
            var chat = new Chat { Title = "pins" };
            dataStore.Data.Chats.Add(chat);
            return new PinHost(new ChatViewModel(dataStore, TestCopilot.Shared) { CurrentChat = chat }, dataStore, chat);
        }

        public ChatMessage AddMessage(string role, string content)
        {
            var message = new ChatMessage { Role = role, Content = content, Author = role == "assistant" ? "Lumi" : null };
            Chat.Messages.Add(message);
            ViewModel.Messages.Add(new ChatMessageViewModel(message));
            return message;
        }

        public MessageItem Item(Guid messageId)
            => ViewModel.TranscriptTurns
                .SelectMany(static turn => turn.Items)
                .OfType<IMessageActionsHost>()
                .Where(host => host.MessageId == messageId)
                .Select(static host => host switch
                {
                    UserMessageItem user => new MessageItem(() => user.IsPinned, user.UnpinCommand),
                    AssistantMessageItem answer => new MessageItem(() => answer.IsPinned, answer.UnpinCommand),
                    _ => throw new InvalidOperationException(host.GetType().Name),
                })
                .Single();

        public void Dispose() => ViewModel.Dispose();
    }

    private sealed record MessageItem(Func<bool> Pinned, System.Windows.Input.ICommand UnpinCommand)
    {
        public bool IsPinned => Pinned();
    }
}
