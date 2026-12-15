using System.Reflection;
using CommunityToolkit.Mvvm.Input;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using Xunit;

namespace Lumi.Tests;

[Trait("Category", "CoreQA")]
public sealed class ChatViewModelEditTests
{
    [Fact]
    public void BeginComposerEdit_LoadsMessageAttachmentsAndTurnSelectionsIntoComposer()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"lumi-edit-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var messageAttachment = Path.Combine(tempRoot, "message-attachment.txt");
        File.WriteAllText(messageAttachment, "message attachment");

        try
        {
            var skill = new Skill
            {
                Id = Guid.NewGuid(),
                Name = "Review skill",
                IconGlyph = "R"
            };
            var agent = new LumiAgent
            {
                Id = Guid.NewGuid(),
                Name = "Review Agent",
                IconGlyph = "A"
            };
            var activeMcp = new McpServer { Name = "docs", IsEnabled = true };
            var inactiveForMessageMcp = new McpServer { Name = "calendar", IsEnabled = true };
            var message = new ChatMessage
            {
                Role = "user",
                Content = "Original message",
                Model = "claude-sonnet-4.6",
                ReasoningEffort = "high",
                ContextWindowTier = ModelContextWindowTiers.LongContext,
                AgentId = agent.Id,
                HasAgentSelection = true,
                ActiveMcpServerNames = [activeMcp.Name],
                HasMcpSelection = true,
                Attachments = [messageAttachment],
                ActiveSkills =
                [
                    new SkillReference
                    {
                        Name = skill.Name,
                        Glyph = skill.IconGlyph,
                        Description = skill.Description
                    }
                ]
            };
            var chat = new Chat
            {
                Id = Guid.NewGuid(),
                Title = "Edit test",
                Messages = [message],
                ActiveMcpServerNames = [inactiveForMessageMcp.Name],
                LastModelUsed = "gpt-5-mini",
                LastContextWindowTierUsed = "default"
            };
            var appData = new AppData
            {
                Settings = new UserSettings { PreferredModel = "gpt-5-mini" },
                Chats = [chat],
                Skills = [skill],
                Agents = [agent],
                McpServers = [activeMcp, inactiveForMessageMcp]
            };
            var viewModel = new ChatViewModel(new DataStore(appData), TestCopilot.Shared)
            {
                CurrentChat = chat,
                PromptText = "Draft before editing"
            };
            viewModel.UpdateModelCapabilities(
                [],
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "claude-sonnet-4.6" });

            InvokeBeginComposerEdit(viewModel, message);

            Assert.True(viewModel.IsEditingMessage);
            Assert.Equal("Original message", viewModel.PromptText);
            Assert.Equal(messageAttachment, Assert.Single(viewModel.PendingAttachments));
            Assert.Same(agent, viewModel.ActiveAgent);
            Assert.Equal(agent.Name, viewModel.SelectedAgentName);
            Assert.Equal("claude-sonnet-4.6", viewModel.SelectedModel);
            Assert.Equal(skill.Id, Assert.Single(viewModel.ActiveSkillIds));
            Assert.Equal(activeMcp.Name, Assert.Single(viewModel.ActiveMcpServerNames));
            Assert.Equal(ModelContextWindowTiers.LongContext, viewModel.GetSelectedContextWindowTier());

            // Hydrating a historical turn is composer-only: merely opening Edit must not mutate the
            // persisted chat or route the live session before the user chooses Send.
            Assert.Null(chat.AgentId);
            Assert.Empty(chat.ActiveSkillIds);
            Assert.Equal(inactiveForMessageMcp.Name, Assert.Single(chat.ActiveMcpServerNames));
            Assert.Equal("gpt-5-mini", chat.LastModelUsed);
            Assert.Equal("default", chat.LastContextWindowTierUsed);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void BeginComposerEdit_WithExplicitEmptyAgentAndMcpSelectionsClearsComposerChips()
    {
        var agent = new LumiAgent
        {
            Id = Guid.NewGuid(),
            Name = "Draft Agent"
        };
        var mcp = new McpServer { Name = "docs", IsEnabled = true };
        var message = new ChatMessage
        {
            Role = "user",
            Content = "Original message",
            HasAgentSelection = true,
            HasMcpSelection = true
        };
        var chat = new Chat
        {
            Id = Guid.NewGuid(),
            Title = "Edit test",
            AgentId = agent.Id,
            ActiveMcpServerNames = [mcp.Name],
            Messages = [message]
        };
        var appData = new AppData
        {
            Chats = [chat],
            Agents = [agent],
            McpServers = [mcp]
        };
        var viewModel = new ChatViewModel(new DataStore(appData), TestCopilot.Shared)
        {
            CurrentChat = chat
        };
        viewModel.SetActiveAgent(agent);
        viewModel.AddMcpServer(mcp.Name);

        InvokeBeginComposerEdit(viewModel, message);

        Assert.Null(viewModel.ActiveAgent);
        Assert.Null(viewModel.SelectedSdkAgentName);
        Assert.Null(viewModel.SelectedAgentName);
        Assert.Empty(viewModel.ActiveMcpServerNames);
        Assert.Empty(viewModel.ActiveMcpChips);
    }

    [Fact]
    public void SwitchingEditedMessageRestoresOriginalComposerSnapshotOnCancel()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"lumi-edit-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var draftAttachment = Path.Combine(tempRoot, "draft.txt");
        var firstMessageAttachment = Path.Combine(tempRoot, "first-message.txt");
        File.WriteAllText(draftAttachment, "draft attachment");
        File.WriteAllText(firstMessageAttachment, "first message attachment");

        try
        {
            var firstMessage = new ChatMessage
            {
                Role = "user",
                Content = "First message",
                Attachments = [firstMessageAttachment]
            };
            var secondMessage = new ChatMessage
            {
                Role = "user",
                Content = "Second message"
            };
            var chat = new Chat
            {
                Id = Guid.NewGuid(),
                Title = "Edit test",
                Messages = [firstMessage, secondMessage]
            };
            var viewModel = new ChatViewModel(new DataStore(new AppData { Chats = [chat] }), TestCopilot.Shared)
            {
                CurrentChat = chat,
                PromptText = "Draft before editing"
            };
            viewModel.AddAttachment(draftAttachment);

            InvokeBeginComposerEdit(viewModel, firstMessage);
            viewModel.PromptText = "Unsaved first edit";

            InvokeBeginComposerEdit(viewModel, secondMessage);
            viewModel.CancelComposerEditCommand.Execute(null);

            Assert.Equal("Draft before editing", viewModel.PromptText);
            var attachment = Assert.Single(viewModel.PendingAttachments);
            Assert.Equal(draftAttachment, attachment);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void CancelComposerEdit_RestoresPersistedModelAndContextTierChangedDuringEdit()
    {
        var message = new ChatMessage { Role = "user", Content = "Original message" };
        var chat = new Chat
        {
            Id = Guid.NewGuid(),
            Title = "Edit test",
            Messages = [message],
            LastModelUsed = "model-A",
            LastReasoningEffortUsed = "high",
            LastContextWindowTierUsed = "default"
        };
        var viewModel = new ChatViewModel(new DataStore(new AppData { Chats = [chat] }), TestCopilot.Shared)
        {
            CurrentChat = chat
        };
        viewModel.UpdateModelCapabilities(
            [],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "model-A", "model-B" });
        viewModel.ApplyModelSelection("model-A", "high", "default");

        InvokeBeginComposerEdit(viewModel, message);

        // Exercise the real composer setters: these mutate per-chat persisted fields and, with a
        // normal composer, queue a mid-session SetModelAsync. Edit mode keeps them transactional.
        viewModel.SelectedModel = "model-B";
        viewModel.SelectedContextWindowTier = "Long";
        Assert.Equal("model-B", viewModel.SelectedModel);
        Assert.Equal(ModelContextWindowTiers.LongContext, viewModel.GetSelectedContextWindowTier());
        Assert.Equal("model-A", chat.LastModelUsed);
        Assert.Equal("default", chat.LastContextWindowTierUsed);

        viewModel.CancelComposerEditCommand.Execute(null);

        // Cancel must roll the visible composer and persisted selection back to the pre-edit values,
        // not leave the chat/session on the discarded in-edit selection.
        Assert.Equal("model-A", viewModel.SelectedModel);
        Assert.Equal("default", viewModel.GetSelectedContextWindowTier());
        Assert.Equal("model-A", chat.LastModelUsed);
        Assert.Equal("high", chat.LastReasoningEffortUsed);
        Assert.Equal("default", chat.LastContextWindowTierUsed);
    }

    [Fact]
    public void ComposerSelectionDivergesFromSnapshot_DetectsAgentAndMcpChanges()
    {
        var agent = new LumiAgent { Id = Guid.NewGuid(), Name = "Agent" };
        var mcp = new McpServer { Name = "docs", IsEnabled = true };
        var chat = new Chat
        {
            Id = Guid.NewGuid(),
            Messages = [new ChatMessage { Role = "user", Content = "x" }]
        };
        var appData = new AppData { Chats = [chat], Agents = [agent], McpServers = [mcp] };
        var viewModel = new ChatViewModel(new DataStore(appData), TestCopilot.Shared) { CurrentChat = chat };

        // Snapshot the baseline (no agent, no MCP, no skills).
        var snapshot = CaptureSnapshot(viewModel);

        // No composer change since the snapshot → the rewound session is still valid.
        Assert.False(InvokeDiverges(viewModel, snapshot));

        // The rewound session must resume with the changed MCP selection.
        viewModel.ActiveMcpServerNames.Add("different-mcp");
        Assert.True(InvokeDiverges(viewModel, snapshot));
    }

    [Fact]
    public void ComposerSelectionDivergesFromSnapshot_WhenActiveSkillStillNeedsInjection()
    {
        var skill = new Skill { Id = Guid.NewGuid(), Name = "Skill" };
        var chat = new Chat
        {
            Id = Guid.NewGuid(),
            CopilotSessionId = "existing-session",
            Messages = [new ChatMessage { Role = "user", Content = "x" }]
        };
        var appData = new AppData { Chats = [chat], Skills = [skill] };
        var viewModel = new ChatViewModel(new DataStore(appData), TestCopilot.Shared) { CurrentChat = chat };

        // A pending skill must be included when the rewound session resumes.
        viewModel.AddSkill(skill);
        var snapshot = CaptureSnapshot(viewModel);

        Assert.True(InvokeDiverges(viewModel, snapshot));
    }

    [Fact]
    public void ComposerSelectionDivergesFromSnapshot_DetectsAgentChange()
    {
        var agent = new LumiAgent { Id = Guid.NewGuid(), Name = "Agent" };
        var chat = new Chat
        {
            Id = Guid.NewGuid(),
            Messages = [new ChatMessage { Role = "user", Content = "x" }]
        };
        var appData = new AppData { Chats = [chat], Agents = [agent] };
        var viewModel = new ChatViewModel(new DataStore(appData), TestCopilot.Shared) { CurrentChat = chat };

        var snapshot = CaptureSnapshot(viewModel);
        Assert.False(InvokeDiverges(viewModel, snapshot));

        viewModel.SetActiveAgent(agent);
        Assert.True(InvokeDiverges(viewModel, snapshot));
    }

    [Fact]
    public async Task CancelComposerEdit_SdkAgentToDraftLumiAgent_RestoresSdkAgent()
    {
        var draftAgent = new LumiAgent { Id = Guid.NewGuid(), Name = "Draft Lumi Agent" };
        var message = new ChatMessage { Role = "user", Content = "Original message" };
        var chat = new Chat
        {
            Id = Guid.NewGuid(),
            SdkAgentName = "sdk-reviewer",
            Messages = [message]
        };
        var appData = new AppData { Chats = [chat], Agents = [draftAgent] };
        var viewModel = new ChatViewModel(new DataStore(appData), TestCopilot.Shared)
        {
            CurrentChat = chat,
            SelectedSdkAgentName = chat.SdkAgentName
        };

        InvokeBeginComposerEdit(viewModel, message);
        viewModel.SelectedAgentName = draftAgent.Name;
        Assert.Same(draftAgent, viewModel.ActiveAgent);
        Assert.Null(viewModel.SelectedSdkAgentName);

        var command = Assert.IsAssignableFrom<IAsyncRelayCommand>(viewModel.CancelComposerEditCommand);
        await command.ExecuteAsync(null);

        Assert.Null(viewModel.ActiveAgent);
        Assert.Equal("sdk-reviewer", viewModel.SelectedSdkAgentName);
        Assert.Equal("sdk-reviewer", chat.SdkAgentName);
        Assert.Null(chat.AgentId);
    }

    [Fact]
    public void BeginComposerEdit_WhileBusy_DoesNotEnterEditMode()
    {
        var message = new ChatMessage { Role = "user", Content = "Original message" };
        var chat = new Chat { Id = Guid.NewGuid(), Messages = [message] };
        var viewModel = new ChatViewModel(
            new DataStore(new AppData { Chats = [chat] }),
            TestCopilot.Shared)
        {
            CurrentChat = chat,
            IsBusy = true
        };

        InvokeBeginComposerEdit(viewModel, message);

        Assert.False(viewModel.IsEditingMessage);
    }

    [Fact]
    public void BeginDifferentMessageWhileEditing_KeepsCurrentEdit()
    {
        var first = new ChatMessage { Role = "user", Content = "First message" };
        var second = new ChatMessage { Role = "user", Content = "Second message" };
        var chat = new Chat { Id = Guid.NewGuid(), Messages = [first, second] };
        var viewModel = new ChatViewModel(
            new DataStore(new AppData { Chats = [chat] }),
            TestCopilot.Shared)
        {
            CurrentChat = chat
        };

        InvokeBeginComposerEdit(viewModel, first);
        viewModel.PromptText = "Unsaved first edit";
        InvokeBeginComposerEdit(viewModel, second);

        Assert.True(viewModel.IsEditingMessage);
        Assert.Equal("Unsaved first edit", viewModel.PromptText);
    }

    [Fact]
    public void EditingAnEarlierMessage_FadesWhatSendingItReplaces()
    {
        var first = new ChatMessage { Role = "user", Content = "First" };
        var second = new ChatMessage { Role = "user", Content = "Second" };
        var third = new ChatMessage { Role = "user", Content = "Third" };
        var chat = new Chat
        {
            Id = Guid.NewGuid(),
            Messages =
            [
                first, new ChatMessage { Role = "assistant", Content = "First reply" },
                second, new ChatMessage { Role = "assistant", Content = "Second reply" },
                third, new ChatMessage { Role = "assistant", Content = "Third reply" },
            ]
        };
        using var viewModel = new ChatViewModel(new DataStore(new AppData { Chats = [chat] }), TestCopilot.Shared)
        {
            CurrentChat = chat
        };
        foreach (var message in chat.Messages)
            viewModel.Messages.Add(new ChatMessageViewModel(message));

        InvokeBeginComposerEdit(viewModel, second);

        // The edited message keeps its place; its reply and everything after it fade.
        var turns = viewModel.TranscriptTurns.ToList();
        var edited = turns.FindIndex(turn => Shows(turn, second));
        Assert.True(edited > 0);
        Assert.All(turns.Take(edited + 1), turn => Assert.False(turn.IsReplacedByEdit));
        Assert.All(turns.Skip(edited + 1), turn => Assert.True(turn.IsReplacedByEdit));
        Assert.Contains(turns.Skip(edited + 1), turn => Shows(turn, third));

        viewModel.CancelComposerEditCommand.Execute(null);

        Assert.False(viewModel.IsEditingMessage);
        Assert.All(viewModel.TranscriptTurns, turn => Assert.False(turn.IsReplacedByEdit));

        static bool Shows(TranscriptTurn turn, ChatMessage message)
            => turn.Items.OfType<UserMessageItem>().Any(item => item.Message.Id == message.Id);
    }

    [Fact]
    public void EditingAnOlderExchange_FadesLaterTurnsEvenIfTheEditedTurnIsEvicted()
    {
        var message = new ChatMessage { Role = "user", Content = "Older", StorageSeq = 5 };
        TranscriptTurn[] turns = [Stored(1), Stored(5), Stored(9), new("turn:live")];
        turns[1].Items.Add(new UserMessageItem(new(message), showTimestamps: false));

        ChatViewModel.MarkTurnsReplacedByEdit(turns, message);

        Assert.Equal([false, false, true, true], turns.Select(static turn => turn.IsReplacedByEdit));

        // A logical viewport keeps no placeholder turn in the built collection after eviction.
        var owner = Assert.IsType<TranscriptHistorySegment>(turns[1].HistorySegment);
        TranscriptTurn[] built = [turns[0], turns[2], turns[3]];
        ChatViewModel.MarkTurnsReplacedByEdit(built, edited: null);
        ChatViewModel.MarkTurnsReplacedByEdit(built, message, owner);
        Assert.Equal([false, true, true], built.Select(static turn => turn.IsReplacedByEdit));

        ChatViewModel.MarkTurnsReplacedByEdit(turns, edited: null);

        Assert.All(turns, turn => Assert.False(turn.IsReplacedByEdit));

        static TranscriptTurn Stored(long startSeq) =>
            new($"turn:{startSeq}")
            {
                HistorySegment = new TranscriptHistorySegment { StartSeq = startSeq, EndSeq = startSeq + 3 }
            };
    }

    private static object CaptureSnapshot(ChatViewModel viewModel)
    {
        var method = typeof(ChatViewModel).GetMethod(
            "CaptureComposerEditSnapshot",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        return method!.Invoke(viewModel, null)!;
    }

    private static bool InvokeDiverges(ChatViewModel viewModel, object snapshot)
    {
        var method = typeof(ChatViewModel).GetMethod(
            "ComposerSelectionDivergesFromSnapshot",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        return (bool)method!.Invoke(viewModel, [snapshot])!;
    }

    private static void InvokeBeginComposerEdit(ChatViewModel viewModel, ChatMessage message)
    {
        var method = typeof(ChatViewModel).GetMethod(
            "BeginComposerEdit",
            BindingFlags.Instance | BindingFlags.NonPublic);

        Assert.NotNull(method);
        method!.Invoke(viewModel, [message]);
    }
}
