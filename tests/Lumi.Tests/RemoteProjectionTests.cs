using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Copilot;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.Remote;
using Lumi.ViewModels;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Tests;

/// <summary>
/// The desktop half of the phone protocol. These cover the projection the phone actually renders and
/// the network gate that decides who is allowed to talk to it at all.
/// </summary>
public sealed class RemoteProjectionTests
{
    private static ChatMessage Message(string role, string content, string? toolName = null,
        string? toolStatus = null, string? questionId = null)
        => new()
        {
            Id = Guid.NewGuid(),
            Role = role,
            Content = content,
            ToolName = toolName,
            ToolStatus = toolStatus,
            QuestionId = questionId,
            Timestamp = DateTime.UtcNow
        };

    private static RemoteTranscript Build(Chat chat, IReadOnlyList<ChatMessage> messages,
        bool showReasoning = true, bool showToolCalls = true)
        => RemoteProjector.BuildTranscript(chat, messages, new RemoteChatStatus { ChatId = chat.Id },
            showReasoning, showToolCalls, revision: 7);

    private static RemoteTranscript BuildCompact(
        Chat chat,
        IReadOnlyList<ChatMessage> messages,
        string? workingDirectory = null)
        => RemoteProjector.BuildTranscript(
            chat,
            messages,
            new RemoteChatStatus { ChatId = chat.Id },
            showReasoning: true,
            showToolCalls: true,
            revision: 7,
            compact: true,
            workingDirectory: workingDirectory);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MobileAttachmentProjectionKeepsInstructionsOffTheVisibleMessage(bool compact)
    {
        const string path = @"C:\Temp\20261009-180001-a1b2c3d4e5f6.pdf";
        var message = Message("user", RemoteUserMessageContent.BuildPrompt("Review this.",
            [new RemoteAttachment { Path = path, FileName = "Quarterly report.pdf" }]));
        message.Author = "Lumi Mobile";
        message.RemoteRequestId = "request-id";
        var transcript = compact ? BuildCompact(new Chat(), [message]) : Build(new Chat(), [message]);
        var projected = Assert.Single(Assert.Single(transcript.Turns).Items);
        Assert.Equal("Review this.", projected.Text);
        Assert.Equal("Quarterly report.pdf", Assert.Single(projected.Attachments!).FileName);
        Assert.Equal(path, projected.Attachments![0].Path);
        Assert.Equal("request-id", projected.RequestId);
        Assert.Contains(path, message.Content);
        Assert.Empty(message.Attachments);
    }

    [Fact]
    public void DesktopJobWakePresentationUsesTheSameDetailsAsMobile()
    {
        var source = Message("user", "Background job triggered: Watcher\nJob instructions:\nReport progress.\nTrigger context:\nWake script exited with code 0.\nStarted: 18:00\nCompleted: 18:01\nBuild complete.\nFull script output:\n{\"status\":\"passed\"}\nRespond as Lumi");
        source.Author = "Lumi Job - Watcher";
        var viewModel = new ChatMessageViewModel(source);
        Assert.True(JobWakeItem.IsJobWakeMessage(viewModel));
        var wake = new JobWakeItem(viewModel, showTimestamps: false);
        Assert.Equal("Watcher", wake.JobName);
        Assert.Equal("Report progress.", wake.Instructions);
        Assert.Equal("Build complete.", wake.WakeSignal);
        Assert.Equal("0", wake.ExitCode);
        Assert.Equal("18:00", wake.StartedText);
        Assert.Equal("18:01", wake.CompletedText);
        Assert.Equal("{\"status\":\"passed\"}", wake.OutputText);
    }

    [Fact]
    public void ExtraMobileAttachmentsAreBoundedWithoutExposingPromptPaths()
    {
        var files = Enumerable.Range(1, RemoteProtocol.MobileAttachmentCountLimit + 1)
            .Select(index => new RemoteAttachment
            {
                Path = $@"C:\uploads\opaque-{index}.png",
                FileName = $"Photo {index}.png"
            }).ToArray();
        var message = Message("user", RemoteUserMessageContent.BuildPrompt("Review these photos.", files));
        message.Author = "Lumi Mobile";
        var item = Assert.Single(Assert.Single(Build(new Chat(), [message]).Turns).Items);
        Assert.Equal("Review these photos.", item.Text);
        Assert.Equal(RemoteProtocol.MobileAttachmentCountLimit, item.Attachments!.Count);
        Assert.Equal("Photo 1.png", item.Attachments[0].FileName);
        Assert.Contains("2 more attachments omitted", item.Attachments[^1].FileName);
        Assert.DoesNotContain(@"C:\uploads", item.Text);
    }

    [Fact]
    public void LibrarySnapshotCarriesMetadataInsteadOfEditableBodies()
    {
        var data = new AppData
        {
            Projects =
            [
                new Project
                {
                    Id = Guid.NewGuid(),
                    Name = "Project",
                    Instructions = new string('p', 8_000),
                    WorkingDirectory = @"C:\private\workspace"
                }
            ],
            Skills =
            [
                .. Enumerable.Range(0, 600).Select(index => new Skill
                {
                    Id = Guid.NewGuid(),
                    Name = $"Skill {index}",
                    Description = new string('d', 2_000),
                    Content = new string('s', 8_000)
                })
            ],
            Agents =
            [
                new LumiAgent
                {
                    Id = Guid.NewGuid(),
                    Name = "Lumi",
                    Description = new string('d', 2_000),
                    SystemPrompt = new string('a', 8_000)
                }
            ],
            Memories =
            [
                new Lumi.Models.Memory { Id = Guid.NewGuid(), Key = "memory", Content = new string('m', 8_000) }
            ],
            McpServers =
            [
                new McpServer
                {
                    Id = Guid.NewGuid(),
                    Name = "MCP",
                    Command = new string('c', 8_000),
                    Url = "https://example.test/private"
                }
            ]
        };

        var library = RemoteProjector.BuildLibrary(new DataStore(data));
        var json = JsonSerializer.SerializeToUtf8Bytes(library, RemoteJsonContext.Default.RemoteLibrary);

        Assert.Null(library.Projects[0].WorkingDirectory);
        Assert.Null(library.Skills[0].Content);
        Assert.Null(library.Lumis[0].SystemPrompt);
        Assert.Null(library.McpServers[0].Command);
        Assert.Null(library.McpServers[0].Url);
        Assert.True(library.Projects[0].Instructions!.Length <= RemoteProtocol.MobileLibraryPreviewLimit);
        Assert.True(library.Memories[0].Content.Length <= RemoteProtocol.MobileLibraryPreviewLimit);
        Assert.True(json.Length < RemoteProtocol.MaxLibraryJsonBytes);
    }

    [Fact]
    public void LibrarySnapshotIdentifiesCodingProjectsWithoutLeakingTheirPath()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"lumi-project-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(directory, ".git"));
        try
        {
            var project = new Project
            {
                Name = "Code",
                WorkingDirectory = directory,
                DefaultNewChatsUseWorktree = true
            };
            var library = RemoteProjector.BuildLibrary(new DataStore(new AppData
            {
                Projects = [project]
            }));

            var remote = Assert.Single(library.Projects);
            Assert.True(remote.IsCodingProject);
            Assert.True(remote.DefaultNewChatsUseWorktree);
            Assert.Null(remote.WorkingDirectory);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ChatStatusCarriesExistingWorktreeStateWithoutLeakingItsPath()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"lumi-worktree-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var chat = new Chat { WorktreePath = directory };
            var dataStore = new DataStore(new AppData { Chats = [chat] });
            using var viewModel = new ChatViewModel(dataStore, TestCopilot.Shared);

            var status = RemoteProjector.BuildStatus(dataStore, viewModel, chat);
            var json = JsonSerializer.Serialize(
                status,
                RemoteJsonContext.Default.RemoteChatStatus);

            Assert.True(status.UsesWorktree);
            Assert.DoesNotContain(directory, json, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void InactiveChatStatusCarriesSavedFollowUpsWithoutOpeningTheDesktopChat()
    {
        var answer = new ChatMessage { Role = "assistant", Content = "The change is ready." };
        var chat = new Chat
        {
            Messages = [answer],
            FollowUpSuggestionAssistantMessageId = answer.Id,
            FollowUpSuggestions = ["Show the diff", "Run the tests"]
        };
        var dataStore = new DataStore(new AppData { Chats = [chat] });
        using var viewModel = new ChatViewModel(dataStore, TestCopilot.Shared);
        Assert.Equal(chat.FollowUpSuggestions, RemoteProjector.BuildStatus(dataStore, viewModel, chat).Suggestions);
        Assert.Null(viewModel.CurrentChat);
        chat.Messages.Clear();
        Assert.Equal(chat.FollowUpSuggestions, RemoteProjector.BuildStatus(dataStore, viewModel, chat).Suggestions);
        chat.Messages.Add(new ChatMessage { Role = "user", Content = "A newer request" });
        Assert.Empty(RemoteProjector.BuildStatus(dataStore, viewModel, chat).Suggestions);
        chat.Messages.Clear();
        dataStore.Data.Settings.SuggestFollowUps = false;
        Assert.Empty(RemoteProjector.BuildStatus(dataStore, viewModel, chat).Suggestions);
    }

    [Fact]
    public void InactiveChatStatus_UsesPersistedModelInsteadOfNull()
    {
        var chat = new Chat
        {
            Id = Guid.NewGuid(),
            Title = "Inactive",
            LastModelUsed = "claude-opus-5",
            LastReasoningEffortUsed = "high",
            PlanContent = "# Plan"
        };
        var dataStore = new DataStore(new AppData { Chats = [chat] });
        using var viewModel = new ChatViewModel(dataStore, TestCopilot.Shared);

        var status = RemoteProjector.BuildStatus(dataStore, viewModel, chat);

        Assert.Equal("claude-opus-5", status.Model);
        Assert.Equal("high", status.Quality);
        Assert.Equal("# Plan", status.PlanContent);
    }

    [Fact]
    public void ActiveChatStatusUsesTheSavedProjectEvenWhenTheComposerLabelIsStale()
    {
        var project = new Project { Name = "Lumi" };
        var chat = new Chat { ProjectId = project.Id };
        var dataStore = new DataStore(new AppData { Projects = [project], Chats = [chat] });
        using var viewModel = new ChatViewModel(dataStore, TestCopilot.Shared) { CurrentChat = chat };
        viewModel.SyncComposerProjectSelectionFromState();
        Assert.Equal(project.Name, viewModel.SelectedProjectName);

        chat.ProjectId = null;
        var status = RemoteProjector.BuildStatus(dataStore, viewModel, chat);

        Assert.Null(status.ProjectId);
        Assert.Null(status.ProjectName);
    }

    [Fact]
    public void ActiveChatStatus_CarriesOwnerSpecificComposerCatalogs()
    {
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Project chat" };
        var dataStore = new DataStore(new AppData { Chats = [chat] });
        using var viewModel = new ChatViewModel(dataStore, TestCopilot.Shared)
        {
            CurrentChat = chat
        };
        viewModel.AvailableAgentChips.Add(new StrataComposerChip("Workspace agent", "◉"));
        viewModel.AvailableSkillChips.Add(new StrataComposerChip("Workspace skill", "✦"));
        viewModel.AvailableMcpChips.Add(new StrataComposerChip("Workspace MCP", "⚙"));

        var status = RemoteProjector.BuildStatus(dataStore, viewModel, chat);

        Assert.True(status.HasComposerCatalogs);
        Assert.Contains(status.AvailableAgents, chip => chip.Name == "Workspace agent");
        Assert.Contains(status.AvailableSkills, chip => chip.Name == "Workspace skill");
        Assert.Contains(status.AvailableMcps, chip => chip.Name == "Workspace MCP");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BackgroundOnlySessionProjectsReadyForActiveAndInactiveChats(bool isCurrentChat)
    {
        var chat = new Chat { Title = "Background session", HasUnreadMessages = true };
        var dataStore = new DataStore(new AppData { Chats = [chat] });
        using var viewModel = new ChatViewModel(dataStore, TestCopilot.Shared)
        {
            CurrentChat = isCurrentChat ? chat : new Chat { Title = "Other foreground chat" },
            IsBusy = !isCurrentChat,
            IsStreaming = !isCurrentChat,
            IsSessionActive = true
        };
        var runtimes = (Dictionary<Guid, ChatRuntimeState>)typeof(ChatViewModel)
            .GetField("_runtimeStates", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(viewModel)!;
        runtimes[chat.Id] = new ChatRuntimeState { Chat = chat, IsSessionActive = true };

        Assert.True(viewModel.IsChatBusy(chat.Id));
        Assert.False(viewModel.IsAssistantBusy(chat.Id));
        var status = RemoteProjector.BuildStatus(dataStore, viewModel, chat);

        Assert.False(status.IsBusy);
        Assert.False(status.IsStreaming);
        Assert.True(status.IsSessionActive);
        Assert.True(status.HasUnreadMessages);

        var transcript = RemoteProjector.BuildTranscript(
            chat,
            [Message("user", "Start the server"), Message("assistant", "Ready")],
            status,
            showReasoning: true,
            showToolCalls: true,
            revision: 1);
        Assert.False(transcript.Status.IsBusy);
        Assert.True(transcript.Status.IsSessionActive);
        Assert.True(transcript.Status.HasUnreadMessages);
    }

    [Fact]
    public void Transcript_StartsANewTurnForEveryUserMessage()
    {
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Trip" };
        var transcript = Build(chat,
        [
            Message("user", "Plan my trip"),
            Message("assistant", "Sure"),
            Message("user", "Add a hotel"),
            Message("assistant", "Booked")
        ]);

        Assert.Equal(2, transcript.Turns.Count);
        Assert.Equal(7, transcript.Revision);
        Assert.Equal(chat.Id, transcript.ChatId);
        Assert.All(transcript.Turns, turn => Assert.Equal(2, turn.Items.Count));
        Assert.Equal(RemoteProtocol.ItemKinds.User, transcript.Turns[0].Items[0].Kind);
        Assert.Equal(RemoteProtocol.ItemKinds.Assistant, transcript.Turns[0].Items[1].Kind);
    }

    [Fact]
    public void TranscriptCarriesTheAcceptedRemoteRequestIdentity()
    {
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Receipt" };
        var message = Message("user", "continue");
        message.RemoteRequestId = "request-123";

        var transcript = Build(chat, [message]);

        Assert.Equal("request-123", Assert.Single(transcript.Turns).Items[0].RequestId);
    }

    [Fact]
    public void Transcript_CarriesTheServerRevisionEpoch()
    {
        const string epoch = "server-generation-a";
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Epoch" };

        var transcript = RemoteProjector.BuildTranscript(
            chat,
            [Message("assistant", "new server")],
            new RemoteChatStatus { ChatId = chat.Id },
            showReasoning: true,
            showToolCalls: true,
            revision: 1,
            revisionEpoch: epoch);

        Assert.Equal(epoch, transcript.RevisionEpoch);
        Assert.Equal(1, transcript.Revision);
    }

    [Theory]
    [InlineData(MessageSteerState.Steering, false)]
    [InlineData(MessageSteerState.Queued, true)]
    [InlineData(MessageSteerState.Queued, false)]
    [InlineData(MessageSteerState.Steered, false)]
    public void Transcript_CarriesSteerDeliveryStateForMobileFeedback(
        MessageSteerState state, bool canSendNowWhenQueued)
    {
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Steer" };
        var user = Message("user", "change direction");
        user.SteerDelivery = state;
        user.CanSendNowWhenQueued = canSendNowWhenQueued;

        var transcript = Build(chat, [user]);

        var projected = Assert.Single(Assert.Single(transcript.Turns).Items);
        Assert.Equal(state.ToString(), projected.SteerState);
        Assert.Equal(new ChatMessageViewModel(user).CanSendNow, projected.CanSendNow);
    }

    [Fact]
    public void Transcript_GroupsConsecutiveToolCallsIntoOneRow()
    {
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Tools" };
        var transcript = Build(chat,
        [
            Message("user", "Check my disk"),
            Message("tool", "listing", toolName: "glob", toolStatus: "Completed"),
            Message("tool", "reading", toolName: "view", toolStatus: "Completed"),
            Message("assistant", "All good")
        ]);

        var items = transcript.Turns[0].Items;
        var group = Assert.Single(items, i => i.Kind == RemoteProtocol.ItemKinds.ToolGroup);
        Assert.Equal(2, group.Tools!.Count);
        Assert.Equal(["glob", "view"], group.Tools.Select(t => t.Name));
    }

    [Fact]
    public void NativeSkill_ProjectsItsDisplayNameInsteadOfItsRuntimeSlug()
    {
        var chat = new Chat { Title = "Native skills" };
        var tool = Message("tool", "{\"skill\":\"native-skill-trial\"}", "skill", "Completed");
        tool.ToolSkillName = "Native Skill Trial";
        var transcript = Build(chat, [Message("user", "Use the skill"), tool]);

        var group = Assert.Single(transcript.Turns[0].Items, item => item.Kind == RemoteProtocol.ItemKinds.ToolGroup);
        var call = Assert.Single(group.Tools!);
        Assert.Equal("skill", call.Name);
        Assert.Equal("Using Native Skill Trial", call.DisplayName);
        Assert.Equal("Native Skill Trial", call.Input);
        Assert.Equal("{\"skill\":\"native-skill-trial\"}", tool.Content);
    }

    [Fact]
    public void Transcript_HonoursTheDesktopsReasoningAndToolPreferences()
    {
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Quiet" };
        List<ChatMessage> messages =
        [
            Message("user", "Hi"),
            Message("reasoning", "thinking hard"),
            Message("tool", "ran", toolName: "bash", toolStatus: "Completed"),
            Message("assistant", "Hello")
        ];

        var full = Build(chat, messages);
        var quiet = Build(chat, messages, showReasoning: false, showToolCalls: false);

        Assert.Contains(full.Turns[0].Items, i => i.Kind == RemoteProtocol.ItemKinds.Reasoning);
        Assert.DoesNotContain(quiet.Turns[0].Items, i => i.Kind == RemoteProtocol.ItemKinds.Reasoning);
        Assert.DoesNotContain(quiet.Turns[0].Items, i => i.Kind == RemoteProtocol.ItemKinds.Terminal);
        Assert.Equal(2, quiet.Turns[0].Items.Count);
    }

    [Fact]
    public void CompactTranscript_CollapsesTechnicalRowsAndSurfacesFileChanges()
    {
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Compact" };
        var search = Message(
            "tool",
            """{"query":"Avalonia mobile patterns"}""",
            toolName: "web_search",
            toolStatus: "Completed");
        search.ToolDurationMs = 1_200;
        search.ToolOutput = new string('s', 4_000);
        var edit = Message(
            "tool",
            """{"filePath":"C:\\repo\\src\\Auth.cs","oldString":"old","newString":"new\nline"}""",
            toolName: "edit",
            toolStatus: "Completed");
        edit.ToolDurationMs = 2_400;
        edit.ToolOutput = new string('e', 4_000);
        var workspaceChange = Message(
            "tool",
            """{"filePath":"C:\\repo\\src\\NewFile.cs","operation":"Create"}""",
            toolName: ToolDisplayHelper.WorkspaceFileChangedToolName,
            toolStatus: "Completed");
        var messages = new List<ChatMessage>
        {
            Message("user", "Improve auth"),
            Message("reasoning", "private chain of thought"),
            search,
            edit,
            workspaceChange,
            Message("assistant", "Authentication is updated.")
        };

        var transcript = BuildCompact(chat, messages, @"C:\repo");
        var items = Assert.Single(transcript.Turns).Items;

        Assert.Collection(
            items,
            item => Assert.Equal(RemoteProtocol.ItemKinds.User, item.Kind),
            item =>
            {
                Assert.Equal(RemoteProtocol.ItemKinds.Activity, item.Kind);
                Assert.Equal(2, item.ActionCount);
                Assert.Equal("Completed", item.Status);
                Assert.Equal(3_600, item.DurationMs);
                Assert.Equal(2, item.FileChanges!.Count);
                Assert.Contains(item.FileChanges, change =>
                    change.Path == "src/Auth.cs"
                    && change.Operation == "Modified"
                    && change.LinesAdded == 2
                    && change.LinesRemoved == 1);
                Assert.Contains(item.FileChanges, change =>
                    change.Path == "src/NewFile.cs" && change.Operation == "Created");
                Assert.Null(item.Tools);
                Assert.False(string.IsNullOrWhiteSpace(item.ActivityId));
            },
            item => Assert.Equal(RemoteProtocol.ItemKinds.Assistant, item.Kind));

        var wire = JsonSerializer.Serialize(transcript, RemoteJsonContext.Default.RemoteTranscript);
        var detailedWire = JsonSerializer.Serialize(
            Build(chat, messages),
            RemoteJsonContext.Default.RemoteTranscript);
        Assert.DoesNotContain("private chain of thought", wire, StringComparison.Ordinal);
        Assert.DoesNotContain("Avalonia mobile patterns", wire, StringComparison.Ordinal);
        Assert.True(
            wire.Length * 3 < detailedWire.Length,
            $"expected compact wire to be at least 3x smaller; compact={wire.Length}, detailed={detailedWire.Length}");
    }

    [Fact]
    public void CompactActivityDetails_LoadRawToolsOnlyOnDemand()
    {
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Details" };
        var search = Message(
            "tool",
            """{"query":"current docs"}""",
            toolName: "web_search",
            toolStatus: "Completed");
        search.ToolOutput = "three sources";
        var verify = Message(
            "tool",
            """{"command":"dotnet test"}""",
            toolName: "powershell",
            toolStatus: "Completed");
        verify.ToolOutput = "12 tests passed";
        var messages = new List<ChatMessage>
        {
            Message("user", "Check it"),
            search,
            verify,
            Message("assistant", "Done")
        };
        var transcript = BuildCompact(chat, messages);
        var activity = Assert.Single(
            Assert.Single(transcript.Turns).Items,
            item => item.Kind == RemoteProtocol.ItemKinds.Activity);
        var transcriptWire = JsonSerializer.Serialize(
            transcript,
            RemoteJsonContext.Default.RemoteTranscript);

        Assert.DoesNotContain("current docs", transcriptWire, StringComparison.Ordinal);
        Assert.DoesNotContain("three sources", transcriptWire, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet test", transcriptWire, StringComparison.Ordinal);
        Assert.DoesNotContain("12 tests passed", transcriptWire, StringComparison.Ordinal);

        var details = Assert.IsType<RemoteActivityDetails>(
            RemoteProjector.BuildActivityDetails(
                chat,
                messages,
                activity.ActivityId!));

        Assert.Equal(chat.Id, details.ChatId);
        Assert.Equal(activity.ActivityId, details.ActivityId);
        Assert.Collection(
            details.Tools,
            tool =>
            {
                Assert.Equal("research", tool.Category);
                Assert.Contains("current docs", tool.Input, StringComparison.Ordinal);
                Assert.Equal("three sources", tool.Output);
            },
            tool =>
            {
                Assert.Equal("verify", tool.Category);
                Assert.Contains("dotnet test", tool.Input, StringComparison.Ordinal);
                Assert.Equal("12 tests passed", tool.Output);
            });
    }

    [Fact]
    public void CompactWorkCarriesTheDesktopsIconsForItsSteps()
    {
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Icons" };
        RemoteTranscriptItem ActivityOf(params ChatMessage[] messages) => Assert.Single(
            Assert.Single(BuildCompact(chat, messages).Turns).Items,
            item => item.Kind == RemoteProtocol.ItemKinds.Activity);
        ChatMessage Read() => Message("tool", """{"filePath":"C:\\repo\\a.cs"}""", toolName: "view", toolStatus: "Completed");
        ChatMessage Shell(string status) => Message("tool", """{"command":"dotnet test"}""", toolName: "powershell", toolStatus: status);

        // Steps of one kind share its icon, a mix of kinds reads as mixed work, and while a step runs its
        // own icon leads: the rule the desktop's tool groups follow.
        Assert.Equal(TranscriptIcons.Read, ActivityOf(Message("user", "Look"), Read(), Read(), Message("assistant", "Done")).Icon);
        Assert.Equal(TranscriptIcons.Mixed, ActivityOf(Message("user", "Check"), Read(), Shell("Completed"), Message("assistant", "Done")).Icon);
        Assert.Equal(TranscriptIcons.Terminal, ActivityOf(Message("user", "Build"), Read(), Shell("InProgress")).Icon);

        var messages = new List<ChatMessage> { Message("user", "Check"), Read(), Shell("Completed"), Message("assistant", "Done") };
        var activity = Assert.Single(Assert.Single(BuildCompact(chat, messages).Turns).Items,
            item => item.Kind == RemoteProtocol.ItemKinds.Activity);
        var details = Assert.IsType<RemoteActivityDetails>(
            RemoteProjector.BuildActivityDetails(chat, messages, activity.ActivityId!));
        Assert.Equal(new[] { TranscriptIcons.Read, TranscriptIcons.Terminal }, details.Tools.Select(tool => tool.Icon));
    }

    [Fact]
    public void CompactTranscript_DoesNotDependOnDesktopToolVisibility()
    {
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Compact" };
        var transcript = RemoteProjector.BuildTranscript(
            chat,
            [
                Message("user", "Work"),
                Message("tool", "{}", toolName: "task", toolStatus: "Completed"),
                Message("assistant", "Done")
            ],
            new RemoteChatStatus { ChatId = chat.Id },
            showReasoning: false,
            showToolCalls: false,
            revision: 1,
            compact: true);

        Assert.Contains(
            Assert.Single(transcript.Turns).Items,
            item => item.Kind == RemoteProtocol.ItemKinds.Activity);
    }

    [Fact]
    public void CompactTranscript_UsesStableFullTurnActivityAcrossPagedWindows()
    {
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Long turn" };
        var reasoning = Message("reasoning", "thinking");
        var messages = new List<ChatMessage>
        {
            Message("user", "Do a lot"),
            reasoning
        };
        messages.AddRange(Enumerable.Range(0, 60).Select(index =>
            Message(
                "tool",
                $$"""{"query":"item {{index}}"}""",
                toolName: "web_search",
                toolStatus: "Completed")));
        messages.Add(Message("assistant", "Finished"));

        var latestWindow = RemoteProjector.SelectTranscriptWindow(
            messages,
            beforeMessageIndex: null,
            maxMessages: 40);
        var latest = RemoteProjector.BuildTranscript(
            chat,
            latestWindow,
            new RemoteChatStatus { ChatId = chat.Id },
            showReasoning: true,
            showToolCalls: true,
            revision: 1,
            compact: true,
            activitySourceMessages: messages);
        var latestActivity = Assert.Single(
            Assert.Single(latest.Turns).Items,
            item => item.Kind == RemoteProtocol.ItemKinds.Activity);

        var earlierWindow = RemoteProjector.SelectTranscriptWindow(
            messages,
            beforeMessageIndex: latestWindow.StartMessageIndex,
            maxMessages: 40);
        var earlier = RemoteProjector.BuildTranscript(
            chat,
            earlierWindow,
            new RemoteChatStatus { ChatId = chat.Id },
            showReasoning: true,
            showToolCalls: true,
            revision: 1,
            compact: true,
            activitySourceMessages: messages);
        var earlierActivity = Assert.Single(
            Assert.Single(earlier.Turns).Items,
            item => item.Kind == RemoteProtocol.ItemKinds.Activity);

        Assert.Equal(reasoning.Id.ToString("N"), latestActivity.ActivityId);
        Assert.Equal(latestActivity.ActivityId, earlierActivity.ActivityId);
        Assert.Equal(60, latestActivity.ActionCount);
        Assert.Equal(60, earlierActivity.ActionCount);

        var details = Assert.IsType<RemoteActivityDetails>(
            RemoteProjector.BuildActivityDetails(
                chat,
                messages,
                latestActivity.ActivityId!));
        Assert.Equal(RemoteProtocol.MobileActivityToolCountLimit, details.Tools.Count);
        Assert.Equal("omitted", details.Tools[^1].Name);
    }

    [Fact]
    public void CompactWindowIncludesTheUserPromptAndCollapsesTechnicalRows()
    {
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Dense turn" };
        var messages = new List<ChatMessage>
        {
            Message("user", "Keep the prompt visible"),
            Message("reasoning", "private")
        };
        messages.AddRange(Enumerable.Range(0, 300).Select(index =>
            Message(
                "tool",
                $$"""{"command":"step {{index}}"}""",
                toolName: "powershell",
                toolStatus: "Completed")));
        messages.Add(Message("assistant", "Done"));

        var window = RemoteProjector.SelectCompactTranscriptWindow(
            messages,
            beforeMessageIndex: null,
            maxVisibleItems: 40);
        var transcript = RemoteProjector.BuildTranscript(
            chat,
            window,
            new RemoteChatStatus { ChatId = chat.Id },
            showReasoning: true,
            showToolCalls: true,
            revision: 1,
            compact: true,
            activitySourceMessages: messages);

        Assert.Equal(0, window.StartMessageIndex);
        Assert.Equal(3, window.Messages.Count);
        Assert.Collection(
            Assert.Single(transcript.Turns).Items,
            item =>
            {
                Assert.Equal(RemoteProtocol.ItemKinds.User, item.Kind);
                Assert.Equal("Keep the prompt visible", item.Text);
            },
            item =>
            {
                Assert.Equal(RemoteProtocol.ItemKinds.Activity, item.Kind);
                Assert.Equal(300, item.ActionCount);
            },
            item => Assert.Equal(RemoteProtocol.ItemKinds.Assistant, item.Kind));
    }

    [Fact]
    public void CompactWindowCountsOnlyRowsThePhoneDisplays()
    {
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Tool-heavy history" };
        var messages = new List<ChatMessage>();
        ChatMessage? secondTurnUser = null;
        for (var turnIndex = 0; turnIndex < 3; turnIndex++)
        {
            var user = Message("user", $"Prompt {turnIndex}");
            if (turnIndex == 1)
                secondTurnUser = user;
            messages.Add(user);
            messages.Add(Message("reasoning", $"hidden reasoning {turnIndex}"));
            for (var toolIndex = 0; toolIndex < 100; toolIndex++)
            {
                var tool = Message(
                    "tool",
                    $$"""{"command":"secret-command-{{turnIndex}}-{{toolIndex}}"}""",
                    toolName: "powershell",
                    toolStatus: "Completed");
                tool.ToolOutput = $"hidden-output-{turnIndex}-{toolIndex}";
                messages.Add(tool);
            }
            messages.Add(Message("assistant", $"Answer {turnIndex}"));
        }

        var latest = RemoteProjector.SelectCompactTranscriptWindow(
            messages,
            beforeMessageIndex: null,
            maxVisibleItems: 6,
            textBudgetCharacters: 128);
        var transcript = RemoteProjector.BuildTranscript(
            chat,
            latest,
            new RemoteChatStatus { ChatId = chat.Id },
            showReasoning: true,
            showToolCalls: true,
            revision: 1,
            compact: true,
            activitySourceMessages: messages);

        Assert.Equal(messages.IndexOf(secondTurnUser!), latest.StartMessageIndex);
        Assert.Equal(messages.Count, latest.EndMessageIndex);
        Assert.Equal(6, latest.Messages.Count);
        Assert.Equal(2, transcript.Turns.Count);
        Assert.All(
            transcript.Turns,
            turn =>
            {
                Assert.Collection(
                    turn.Items,
                    item => Assert.Equal(RemoteProtocol.ItemKinds.User, item.Kind),
                    item =>
                    {
                        Assert.Equal(RemoteProtocol.ItemKinds.Activity, item.Kind);
                        Assert.Equal(100, item.ActionCount);
                        Assert.Null(item.Tools);
                    },
                    item => Assert.Equal(RemoteProtocol.ItemKinds.Assistant, item.Kind));
            });

        var wire = JsonSerializer.Serialize(
            transcript,
            RemoteJsonContext.Default.RemoteTranscript);
        Assert.DoesNotContain("secret-command", wire, StringComparison.Ordinal);
        Assert.DoesNotContain("hidden-output", wire, StringComparison.Ordinal);

        var earlier = RemoteProjector.SelectCompactTranscriptWindow(
            messages,
            beforeMessageIndex: latest.StartMessageIndex,
            maxVisibleItems: 6,
            textBudgetCharacters: 128);
        Assert.Equal(0, earlier.StartMessageIndex);
        Assert.Equal(latest.StartMessageIndex, earlier.EndMessageIndex);
        Assert.Equal(3, earlier.Messages.Count);
    }

    [Fact]
    public void CompactWindowNormalizesAStaleCursorToTheCurrentTurnBoundary()
    {
        var messages = new List<ChatMessage>
        {
            Message("user", "Earlier prompt"),
            Message("assistant", "Earlier answer"),
            Message("user", "Growing prompt"),
            Message(
                "tool",
                """{"command":"step 1"}""",
                toolName: "powershell",
                toolStatus: "Completed")
        };
        var staleCursor = messages.Count;
        messages.Add(Message(
            "tool",
            """{"command":"step 2"}""",
            toolName: "powershell",
            toolStatus: "Completed"));
        messages.Add(Message("assistant", "Growing answer"));
        messages.Add(Message("user", "Newer prompt"));
        messages.Add(Message("assistant", "Newer answer"));

        var window = RemoteProjector.SelectCompactTranscriptWindow(
            messages,
            beforeMessageIndex: staleCursor,
            maxVisibleItems: 3);

        Assert.Equal(2, window.StartMessageIndex);
        Assert.Equal(6, window.EndMessageIndex);
        Assert.True(window.HasLaterMessages);
        Assert.Collection(
            window.Messages,
            message => Assert.Equal("Growing prompt", message.Content),
            message => Assert.Equal("tool", message.Role),
            message => Assert.Equal("Growing answer", message.Content));
    }

    [Fact]
    public void CompactWindowTextBudgetIgnoresHiddenSpecialToolJson()
    {
        var announced = Message(
            "tool",
            $$"""{"filePath":"C:\\out\\report.png","hidden":"{{new string('x', 8_000)}}"}""",
            toolName: "announce_file",
            toolStatus: "Completed");
        var question = Message(
            "tool",
            $$"""{"hidden":"{{new string('y', 8_000)}}"}""",
            toolName: "ask_question",
            toolStatus: "Completed",
            questionId: "question-1");
        question.QuestionText = "Choose one";
        question.QuestionOptions = """["A","B"]""";
        question.ToolOutput = "A";
        var messages = new List<ChatMessage>
        {
            Message("user", "Earlier"),
            Message("assistant", "Visible"),
            Message("user", "Latest"),
            announced,
            question,
            Message("assistant", "Done")
        };

        var window = RemoteProjector.SelectCompactTranscriptWindow(
            messages,
            beforeMessageIndex: null,
            maxVisibleItems: 6,
            textBudgetCharacters: 100);

        Assert.Equal(0, window.StartMessageIndex);
        Assert.Equal(messages.Count, window.EndMessageIndex);
        Assert.Equal(messages.Count, window.Messages.Count);
    }

    [Fact]
    public void CompactTranscript_SummarizesReasoningWithoutSendingItsText()
    {
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Reasoning" };
        var reasoning = Message("reasoning", "private reasoning text");
        var transcript = BuildCompact(
            chat,
            [
                Message("user", "Explain"),
                reasoning,
                Message("assistant", "Answer")
            ]);

        var activity = Assert.Single(
            Assert.Single(transcript.Turns).Items,
            item => item.Kind == RemoteProtocol.ItemKinds.Activity);
        Assert.Equal(reasoning.Id.ToString("N"), activity.ActivityId);
        Assert.Equal(0, activity.ActionCount);
        Assert.Equal("Thought through the response", activity.Label);
        Assert.DoesNotContain(
            "private reasoning text",
            JsonSerializer.Serialize(transcript, RemoteJsonContext.Default.RemoteTranscript),
            StringComparison.Ordinal);
    }

    [Fact]
    public void CompactFileChanges_ExcludeFailuresAndClassifyInsertAndDelete()
    {
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Changes" };
        var transcript = BuildCompact(
            chat,
            [
                Message("user", "Edit"),
                Message(
                    "tool",
                    """{"filePath":"failed.cs","oldString":"a","newString":"b"}""",
                    toolName: "edit",
                    toolStatus: "Failed"),
                Message(
                    "tool",
                    """{"filePath":"existing.cs","insert_text":"line"}""",
                    toolName: "insert",
                    toolStatus: "Completed"),
                Message(
                    "tool",
                    """{"filePath":"authoritative.cs","content":"replacement"}""",
                    toolName: "write_file",
                    toolStatus: "Completed"),
                Message(
                    "tool",
                    """{"filePath":"authoritative.cs","operation":"Modify"}""",
                    toolName: ToolDisplayHelper.WorkspaceFileChangedToolName,
                    toolStatus: "Completed"),
                Message(
                    "tool",
                    """{"filePath":"delete-after-event.cs","operation":"Modify"}""",
                    toolName: ToolDisplayHelper.WorkspaceFileChangedToolName,
                    toolStatus: "Completed"),
                Message(
                    "tool",
                    """{"filePath":"delete-after-event.cs"}""",
                    toolName: "delete_file",
                    toolStatus: "Completed"),
                Message(
                    "tool",
                    """
                    {"patch":"*** Begin Patch\n*** Delete File: removed.cs\n*** End Patch"}
                    """,
                    toolName: "apply_patch",
                    toolStatus: "Completed"),
                Message("assistant", "Done")
            ]);

        var changes = Assert.Single(
            Assert.Single(transcript.Turns).Items,
            item => item.Kind == RemoteProtocol.ItemKinds.Activity).FileChanges!;
        Assert.DoesNotContain(changes, change => change.Path == "failed.cs");
        Assert.Contains(changes, change =>
            change.Path == "existing.cs" && change.Operation == "Modified");
        Assert.Contains(changes, change =>
            change.Path == "authoritative.cs" && change.Operation == "Modified");
        Assert.Contains(changes, change =>
            change.Path == "delete-after-event.cs" && change.Operation == "Deleted");
        Assert.Contains(changes, change =>
            change.Path == "removed.cs" && change.Operation == "Deleted");
    }

    [Fact]
    public void CompactFileChanges_MergeRelativeAndAbsolutePathsAgainstTheExecutionDirectory()
    {
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Workspace" };
        var workingDirectory = Path.Combine(Path.GetTempPath(), "lumi-compact-workspace");
        var absolutePath = Path.Combine(workingDirectory, "src", "Auth.cs");
        var transcript = BuildCompact(
            chat,
            [
                Message("user", "Edit"),
                Message(
                    "tool",
                    """{"filePath":"src/Auth.cs","content":"replacement"}""",
                    toolName: "write_file",
                    toolStatus: "Completed"),
                Message(
                    "tool",
                    JsonSerializer.Serialize(new
                    {
                        filePath = absolutePath,
                        operation = "Modify"
                    }),
                    toolName: ToolDisplayHelper.WorkspaceFileChangedToolName,
                    toolStatus: "Completed"),
                Message("assistant", "Done")
            ],
            workingDirectory);

        var change = Assert.Single(Assert.Single(
            Assert.Single(transcript.Turns).Items,
            item => item.Kind == RemoteProtocol.ItemKinds.Activity).FileChanges!);
        Assert.Equal("src/Auth.cs", change.Path);
        Assert.Equal("Modified", change.Operation);
    }

    [Fact]
    public void CompactActivity_UsesAuthoritativeBackgroundShellState()
    {
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Background" };
        var shell = Message(
            "tool",
            """{"command":"long-running-task"}""",
            toolName: "powershell",
            toolStatus: "Completed");
        shell.ToolCallId = "shell-1";
        var messages = new List<ChatMessage>
        {
            Message("user", "Run it"),
            shell,
            Message("assistant", "Started")
        };
        var running = new HashSet<string>(["shell-1"], StringComparer.Ordinal);

        var transcript = RemoteProjector.BuildTranscript(
            chat,
            messages,
            new RemoteChatStatus { ChatId = chat.Id },
            showReasoning: true,
            showToolCalls: true,
            revision: 1,
            compact: true,
            activitySourceMessages: messages,
            runningBackgroundToolCallIds: running);
        var activity = Assert.Single(
            Assert.Single(transcript.Turns).Items,
            item => item.Kind == RemoteProtocol.ItemKinds.Activity);
        var details = Assert.IsType<RemoteActivityDetails>(
            RemoteProjector.BuildActivityDetails(
                chat,
                messages,
                activity.ActivityId!,
                runningBackgroundToolCallIds: running));

        Assert.Equal("InProgress", activity.Status);
        Assert.Equal("InProgress", Assert.Single(details.Tools).Status);
    }

    [Fact]
    public void ActivityDetailCapRetainsRunningAndFailedActions()
    {
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Capped details" };
        var messages = new List<ChatMessage> { Message("user", "Run many") };
        messages.AddRange(Enumerable.Range(0, 40).Select(index =>
            Message(
                "tool",
                $$"""{"query":"{{index}}"}""",
                toolName: "web_search",
                toolStatus: "Completed")));
        var failed = Message(
            "tool",
            """{"command":"failing-command"}""",
            toolName: "powershell",
            toolStatus: "Failed");
        failed.ToolCallId = "failed-tool";
        messages.Add(failed);
        var runningShell = Message(
            "tool",
            """{"command":"background-command"}""",
            toolName: "powershell",
            toolStatus: "Completed");
        runningShell.ToolCallId = "running-shell";
        messages.Add(runningShell);
        messages.Add(Message("assistant", "Done"));
        var running = new HashSet<string>(["running-shell"], StringComparer.Ordinal);
        var transcript = RemoteProjector.BuildTranscript(
            chat,
            messages,
            new RemoteChatStatus { ChatId = chat.Id },
            showReasoning: true,
            showToolCalls: true,
            revision: 1,
            compact: true,
            activitySourceMessages: messages,
            runningBackgroundToolCallIds: running);
        var activity = Assert.Single(
            Assert.Single(transcript.Turns).Items,
            item => item.Kind == RemoteProtocol.ItemKinds.Activity);

        var details = Assert.IsType<RemoteActivityDetails>(
            RemoteProjector.BuildActivityDetails(
                chat,
                messages,
                activity.ActivityId!,
                runningBackgroundToolCallIds: running));

        Assert.Equal(RemoteProtocol.MobileActivityToolCountLimit, details.Tools.Count);
        Assert.Contains(details.Tools, tool =>
            tool.Id == "failed-tool" && tool.Status == "Failed");
        Assert.Contains(details.Tools, tool =>
            tool.Id == "running-shell" && tool.Status == "InProgress");
        Assert.Contains(details.Tools, tool =>
            tool.Name == "omitted" && tool.Status == "Completed");
    }

    [Fact]
    public void ActivityDetails_StayWithinTheAdvertisedUtf8Limit()
    {
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Bounded" };
        var messages = new List<ChatMessage> { Message("user", "Work") };
        messages.AddRange(Enumerable.Range(0, RemoteProtocol.MobileActivityToolCountLimit).Select(index =>
        {
            var tool = Message(
                "tool",
                JsonSerializer.Serialize(new { command = new string('א', 8_000), index }),
                toolName: "powershell",
                toolStatus: "Completed");
            tool.ToolOutput = new string('界', 24_000);
            return tool;
        }));
        var totalFileChanges = RemoteProtocol.MobileFileChangeCountLimit + 5;
        messages.AddRange(Enumerable.Range(0, totalFileChanges).Select(index =>
            Message(
                "tool",
                JsonSerializer.Serialize(new
                {
                    filePath = $"{index}-{new string('界', RemoteProtocol.MobilePathLimit)}.cs",
                    operation = "Modify"
                }),
                toolName: ToolDisplayHelper.WorkspaceFileChangedToolName,
                toolStatus: "Completed")));
        messages.Add(Message("assistant", "Done"));
        var transcript = BuildCompact(chat, messages);
        var activity = Assert.Single(
            Assert.Single(transcript.Turns).Items,
            item => item.Kind == RemoteProtocol.ItemKinds.Activity);

        var details = Assert.IsType<RemoteActivityDetails>(
            RemoteProjector.BuildActivityDetails(chat, messages, activity.ActivityId!));
        var wire = JsonSerializer.Serialize(
            details,
            RemoteJsonContext.Default.RemoteActivityDetails);

        Assert.InRange(
            Encoding.UTF8.GetByteCount(wire),
            1,
            RemoteProtocol.MaxActivityJsonBytes);
        Assert.Equal(totalFileChanges, activity.FileChangeCount);
        Assert.Equal(totalFileChanges, details.TotalFileChangeCount);
        Assert.Equal(RemoteProtocol.MobileFileChangeCountLimit, details.FileChanges.Count);
        Assert.Equal("Omitted", details.FileChanges[^1].Operation);
    }

    [Fact]
    public void ActivityDetails_PreserveBoundedRawEditInput()
    {
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Raw details" };
        const string raw =
            """{"filePath":"src/Auth.cs","oldString":"before","newString":"after"}""";
        var messages = new List<ChatMessage>
        {
            Message("user", "Edit"),
            Message("tool", raw, toolName: "edit", toolStatus: "Completed"),
            Message("assistant", "Done")
        };
        var transcript = BuildCompact(chat, messages);
        var activity = Assert.Single(
            Assert.Single(transcript.Turns).Items,
            item => item.Kind == RemoteProtocol.ItemKinds.Activity);

        var details = Assert.IsType<RemoteActivityDetails>(
            RemoteProjector.BuildActivityDetails(chat, messages, activity.ActivityId!));

        Assert.Equal(raw, Assert.Single(details.Tools).Input);
    }

    [Fact]
    public void ActivityDetails_NeverTransmitEmbeddedSubagentReasoning()
    {
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Subagent privacy" };
        const string secret = "PRIVATE_SUBAGENT_REASONING";
        var messages = new List<ChatMessage>
        {
            Message("user", "Delegate"),
            Message(
                "tool",
                $$"""
                {"description":"Review the feature","agentDisplayName":"Reviewer","transcript":"Checked the code","reasoning":"{{secret}}"}
                """,
                toolName: "agent:reviewer",
                toolStatus: "Completed"),
            Message("assistant", "Done")
        };
        var transcript = BuildCompact(chat, messages);
        var activity = Assert.Single(
            Assert.Single(transcript.Turns).Items,
            item => item.Kind == RemoteProtocol.ItemKinds.Activity);

        var details = Assert.IsType<RemoteActivityDetails>(
            RemoteProjector.BuildActivityDetails(chat, messages, activity.ActivityId!));
        var wire = JsonSerializer.Serialize(
            details,
            RemoteJsonContext.Default.RemoteActivityDetails);

        Assert.DoesNotContain(secret, wire, StringComparison.Ordinal);
        Assert.DoesNotContain("\"reasoning\"", wire, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Review the feature", Assert.Single(details.Tools).Input, StringComparison.Ordinal);
    }

    [Fact]
    public void Transcript_KeepsQuestionsEvenWhenToolCallsAreHidden()
    {
        // A pending question is the one "tool" the user must be able to answer from their phone.
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Ask" };
        var transcript = Build(chat,
        [
            Message("user", "Pick one"),
            Message("tool", "Which theme?", toolName: "ask_question", questionId: "q1")
        ], showToolCalls: false);

        Assert.Contains(transcript.Turns[0].Items, i => i.Kind == RemoteProtocol.ItemKinds.Question);
    }

    [Fact]
    public void Transcript_RendersShellToolsAsATerminalPanel()
    {
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Shell" };
        var transcript = Build(chat,
        [
            Message("user", "List files"),
            Message("tool", "output", toolName: "powershell", toolStatus: "Completed")
        ]);

        Assert.Contains(transcript.Turns[0].Items, i => i.Kind == RemoteProtocol.ItemKinds.Terminal);
    }

    [Fact]
    public void Transcript_LeavesThePlanOutOfTheConversation()
    {
        // The plan used to be appended to the last turn on every rebuild, which pinned a full-size
        // card to the bottom of the conversation and re-rendered it on every streamed token. It is
        // chat-level state and travels on RemoteChatStatus.PlanContent instead.
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Plan", PlanContent = "- step one" };
        var transcript = Build(chat, [Message("user", "Go"), Message("assistant", "Working")]);

        Assert.DoesNotContain(
            transcript.Turns.SelectMany(t => t.Items),
            i => string.Equals(i.Kind, "plan", StringComparison.Ordinal));
    }

    [Fact]
    public void Transcript_KeepsSourcesModelAndLinkedChatOnTheAssistantRow()
    {
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Embedded metadata" };
        var linkedChatId = Guid.NewGuid();
        var assistant = Message("assistant", "Result");
        assistant.Model = "gpt-5";
        assistant.LinkedChatId = linkedChatId;
        assistant.LinkedChatTitle = "Research follow-up";
        assistant.Sources.Add(new SearchSource
        {
            Title = "Lumi docs",
            Snippet = "Verified source",
            Url = "https://example.test"
        });

        var transcript = Build(chat, [Message("user", "Research"), assistant]);

        var item = Assert.Single(
            transcript.Turns[0].Items,
            candidate => candidate.Kind == RemoteProtocol.ItemKinds.Assistant);
        var source = Assert.Single(item.Sources!);
        Assert.Equal("Lumi docs", source.Title);
        Assert.Equal("gpt-5", item.Model);
        Assert.Equal(linkedChatId, item.LinkedChatId);
        Assert.Equal("Research follow-up", item.Label);
        Assert.DoesNotContain(
            transcript.Turns[0].Items,
            candidate => string.Equals(candidate.Kind, "sources", StringComparison.Ordinal));
    }

    [Fact]
    public void Transcript_ToleratesAnAssistantReplyWithNoUserMessage()
    {
        // Background jobs and agent hand-offs can open a chat with an assistant message.
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Job result" };
        var transcript = Build(chat, [Message("assistant", "Your build finished")]);

        Assert.Single(transcript.Turns);
        Assert.Equal("Your build finished", transcript.Turns[0].Items[0].Text);
    }

    [Fact]
    public void Transcript_ItemIdsAreStableAcrossRebuilds()
    {
        // The phone reconciles by id; unstable ids would rebuild every row on each refresh.
        var chat = new Chat { Id = Guid.NewGuid(), Title = "Stable" };
        List<ChatMessage> messages = [Message("user", "Hi"), Message("assistant", "Hello")];

        var first = Build(chat, messages);
        var second = Build(chat, messages);

        Assert.Equal(
            first.Turns.SelectMany(t => t.Items).Select(i => i.Id),
            second.Turns.SelectMany(t => t.Items).Select(i => i.Id));
    }

    [Fact]
    public void ChatPreviewUsesTheMostRecentMeaningfulConversationText()
    {
        var preview = RemoteProjector.BuildChatPreview(
        [
            Message("user", "First question"),
            Message("assistant", "  The latest\nuseful\tanswer.  "),
            Message("reasoning", "internal scratchpad"),
            Message("tool", "raw tool output", toolName: "powershell")
        ]);

        Assert.Equal("The latest useful answer.", preview);
    }

    [Fact]
    public void Library_ProjectsEveryResourceTheLibraryTabsShow()
    {
        var projectId = Guid.NewGuid();
        var targetChatId = Guid.NewGuid();
        var sourceChatId = Guid.NewGuid();
        var data = new AppData();
        data.Projects.Add(new Project { Id = projectId, Name = "Lumi", Instructions = "Be great" });
        data.Chats.Add(new Chat { Id = targetChatId, Title = "A", ProjectId = projectId });
        data.Chats.Add(new Chat { Id = sourceChatId, Title = "B", ProjectId = projectId });
        data.Skills.Add(new Skill { Id = Guid.NewGuid(), Name = "Doc", Content = "body", IsBuiltIn = true });
        data.Agents.Add(new LumiAgent { Id = Guid.NewGuid(), Name = "Daily", SkillIds = [Guid.NewGuid()] });
        data.Memories.Add(new Memory { Id = Guid.NewGuid(), Key = "Name", Content = "Adir", Category = "Personal" });
        data.McpServers.Add(new McpServer { Id = Guid.NewGuid(), Name = "github", IsEnabled = true });
        data.BackgroundJobs.Add(new BackgroundJob
        {
            Name = "Worker completion",
            ChatId = targetChatId,
            SourceChatId = sourceChatId,
            TriggerType = BackgroundJobTriggerTypes.ChatEvent,
            ChatEventTypes = [ChatLifecycleEventTypes.TurnEnd, ChatLifecycleEventTypes.Idle]
        });

        var library = RemoteProjector.BuildLibrary(new DataStore(data));

        Assert.Equal(2, library.Projects[0].ChatCount);
        Assert.True(library.Skills[0].IsBuiltIn);
        Assert.Equal(1, library.Lumis[0].SkillCount);
        Assert.Equal("Personal", library.Memories[0].Category);
        Assert.True(library.McpServers[0].IsEnabled);
        Assert.Equal(targetChatId, library.Jobs[0].ChatId);
        Assert.Equal(sourceChatId, library.Jobs[0].SourceChatId);
        Assert.Equal("B", library.Jobs[0].SourceChatTitle);
        Assert.Equal(BackgroundJobTriggerTypes.ChatEvent, library.Jobs[0].TriggerType);
        Assert.Equal(
            [ChatLifecycleEventTypes.TurnEnd, ChatLifecycleEventTypes.Idle],
            library.Jobs[0].ChatEventTypes);
    }

    [Fact]
    public void Settings_CarryTheDesktopPreferencesAndModelList()
    {
        var data = new AppData();
        data.Settings.UserName = "Adir";
        data.Settings.ShowReasoning = false;
        data.Settings.PreferredModel = "claude-opus-5";

        var settings = RemoteProjector.BuildSettings(new DataStore(data), ["claude-opus-5", "gpt-5.6-sol"]);

        Assert.Equal("Adir", settings.UserName);
        Assert.False(settings.ShowReasoning);
        Assert.Equal("claude-opus-5", settings.PreferredModel);
        Assert.Equal(2, settings.AvailableModels.Count);
        Assert.Contains("claude-opus-5=Claude Opus 5", settings.ModelDisplayNames);
        Assert.Contains("gpt-5.6-sol=GPT 5.6 Sol", settings.ModelDisplayNames);
        Assert.Empty(settings.ModelDefaults);
    }

    [Theory]
    [InlineData("", "", "Default", "Low")]
    [InlineData("max", "long_context", "Long", "Max")]
    public void SettingsProjectEffectivePerModelDefaultsUsingDesktopResolution(
        string storedEffort, string storedTier, string expectedTier, string expectedFallbackEffort)
    {
        Loc.Load("en");
        var data = new AppData();
        var store = new DataStore(data);
        using var viewModel = new ChatViewModel(store, TestCopilot.Shared)
        {
            CurrentChat = new Chat { LastReasoningEffortUsed = "low", LastContextWindowTierUsed = "default" }
        };
        viewModel.UpdateModelCapabilities(
        [
            new ModelInfo
            {
                Id = "high-model", SupportedReasoningEfforts = ["low", "medium", "high"],
                DefaultReasoningEffort = "medium"
            },
            new ModelInfo
            {
                Id = "catalog-default-model", SupportedReasoningEfforts = ["minimal", "max"],
                DefaultReasoningEffort = "max"
            },
            new ModelInfo { Id = "no-catalog-default-model", SupportedReasoningEfforts = ["minimal", "low", "max"] },
            new ModelInfo { Id = "auto" }
        ],
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "high-model" });
        data.Settings.PreferredModel = "high-model";
        data.Settings.ReasoningEffort = storedEffort;
        data.Settings.ContextWindowTier = storedTier;

        var settings = RemoteProjector.BuildSettings(
            store, ["high-model", "catalog-default-model", "no-catalog-default-model", "auto"], viewModel);
        var defaults = settings.ModelDefaults.ToDictionary(item => item.Model);

        Assert.Equal("High", defaults["high-model"].Quality);
        Assert.Equal(expectedTier, defaults["high-model"].ContextWindowTier);
        Assert.Equal("Max", defaults["catalog-default-model"].Quality);
        Assert.Equal(expectedFallbackEffort, defaults["no-catalog-default-model"].Quality);
        Assert.Null(defaults["catalog-default-model"].ContextWindowTier);
        Assert.Null(defaults["auto"].Quality);
        Assert.Null(defaults["auto"].ContextWindowTier);
        Assert.Equal(storedEffort, data.Settings.ReasoningEffort);
        Assert.Equal(storedTier, data.Settings.ContextWindowTier);
        Assert.Equal("low", viewModel.CurrentChat.LastReasoningEffortUsed);
        Assert.Equal("default", viewModel.CurrentChat.LastContextWindowTierUsed);

        var json = JsonSerializer.Serialize(settings, RemoteJsonContext.Default.RemoteSettings);
        var parsed = JsonSerializer.Deserialize(json, RemoteJsonContext.Default.RemoteSettings)!;
        Assert.Equal(settings.ModelDefaults.Count, parsed.ModelDefaults.Count);
        Assert.Equal(expectedTier, parsed.ModelDefaults[0].ContextWindowTier);
    }

    /// <summary>
    /// The phone lists the desktop picker's own rows: the same names and account groups, the same cost,
    /// context size and status, and the PC's pins first in the order they were pinned.
    /// </summary>
    [Fact]
    public void Settings_CarryThePickerRowsWithTheDesktopsPins()
    {
        Loc.Load("en");
        var data = new AppData();
        data.Settings.ByokEndpoints.Add(new() { Id = "or", Name = "OpenRouter", ConnectionProviderId = "openrouter" });
        data.Settings.ByokModels.Add(new() { Id = "or-model", EndpointId = "or", ModelId = "wire-id", DisplayName = "OpenRouter · Shared model" });
        // A favorite the catalog no longer offers is skipped, as the desktop's picker skips it.
        data.Settings.FavoriteModelIds = ["byok:or-model", "retired-model", "claude-opus-5"];
        var store = new DataStore(data);
        using var viewModel = new ChatViewModel(store, TestCopilot.Shared);
        viewModel.UpdateModelCapabilities(
        [
            new ModelInfo
            {
                Id = "gpt-5.4",
                Capabilities = new ModelCapabilities { Limits = new ModelLimits { MaxContextWindowTokens = 400_000 } },
                Billing = new ModelBilling { Multiplier = 1 }
            },
            new ModelInfo
            {
                Id = "claude-opus-5",
                Capabilities = new ModelCapabilities { Limits = new ModelLimits { MaxContextWindowTokens = 200_000 } },
                Billing = new ModelBilling { Multiplier = 3 },
                Policy = new ModelPolicy { State = ModelPolicyState.Unconfigured }
            },
            new ModelInfo { Id = "auto", Billing = new ModelBilling { Multiplier = 0 } }
        ]);

        var settings = RemoteProjector.BuildSettings(
            store, ["auto", "gpt-5.4", "claude-opus-5", "byok:or-model"], viewModel);

        Assert.Equal(["byok:or-model", "claude-opus-5", "auto", "gpt-5.4"], settings.ModelOptions.Select(row => row.Model));
        var account = settings.ModelOptions[0];
        Assert.Equal(("Shared model", "OpenRouter", "OpenRouter", true),
            (account.DisplayName, account.ProviderName, account.Account, account.IsPinned));
        Assert.Null(account.Cost);
        var opus = settings.ModelOptions[1];
        Assert.Equal(("Claude Opus 5", "GitHub Copilot", true), (opus.DisplayName, opus.ProviderName, opus.IsPinned));
        Assert.Null(opus.Account);
        Assert.Equal(("3\u00d7", "200K", "Needs enabling"), (opus.Cost, opus.ContextSize, opus.Status));
        var auto = settings.ModelOptions[2];
        Assert.Equal("Included", auto.Cost);
        Assert.Null(auto.ContextSize);
        Assert.Null(auto.Status);
        Assert.False(auto.IsPinned);
        var gpt = settings.ModelOptions[3];
        Assert.Equal(("1\u00d7", "400K"), (gpt.Cost, gpt.ContextSize));

        var json = JsonSerializer.Serialize(settings, RemoteJsonContext.Default.RemoteSettings);
        var parsed = JsonSerializer.Deserialize(json, RemoteJsonContext.Default.RemoteSettings)!;
        Assert.Equal(
            settings.ModelOptions.Select(row => (row.Model, row.DisplayName, row.IsPinned, row.Cost, row.Status)),
            parsed.ModelOptions.Select(row => (row.Model, row.DisplayName, row.IsPinned, row.Cost, row.Status)));
        Assert.DoesNotContain("\"isPinned\":false", json);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("192.168.1.42", true)]
    [InlineData("10.0.0.5", true)]
    [InlineData("172.16.4.9", true)]
    [InlineData("172.31.255.254", true)]
    [InlineData("169.254.10.10", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fd00::1", true)]
    // Tailscale: CGNAT 100.64.0.0/10 is only reachable through the WireGuard tunnel, from a device
    // already authenticated into the user's tailnet, so it is as private as the RFC1918 ranges.
    [InlineData("100.64.0.1", true)]
    [InlineData("100.96.82.26", true)]
    [InlineData("100.127.255.254", true)]
    [InlineData("fd7a:115c:a1e0::1", true)]
    // ...but the rest of 100.0.0.0/8 is ordinary routable space and stays refused.
    [InlineData("100.63.255.255", false)]
    [InlineData("100.128.0.1", false)]
    // Anything routable is refused outright: this server is private-network-only by construction.
    [InlineData("8.8.8.8", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("203.0.113.7", false)]
    [InlineData("2001:4860:4860::8888", false)]
    public void OnlyPrivateCallersReachTheServer(string address, bool allowed)
    {
        var endPoint = new IPEndPoint(IPAddress.Parse(address), 51234);

        Assert.Equal(allowed, LumiRemoteServer.IsPrivateCaller(endPoint));
    }

    [Fact]
    public void AnUnknownCallerIsRefused()
    {
        Assert.False(LumiRemoteServer.IsPrivateCaller(null));
    }

    [Fact]
    public void IPv4MappedLoopbackIsTreatedAsLoopback()
    {
        // Dual-mode sockets report IPv4 peers as ::ffff:127.0.0.1.
        var endPoint = new IPEndPoint(IPAddress.Parse("::ffff:127.0.0.1"), 51234);

        Assert.True(LumiRemoteServer.IsPrivateCaller(endPoint));
    }

    [Fact]
    public void RunOptionsProjectOnUserMessagesChatStatusSettingsAndTranscriptVersion()
    {
        var user = Message("user", "Run everything");
        user.RunOptions = ChatRunOptions.Autopilot | ChatRunOptions.Parallel;
        var chat = new Chat { DraftRunOptions = ChatRunOptions.Research };
        var data = new AppData();
        data.Settings.UseBYOKOnly = true;
        var store = new DataStore(data);

        var settings = RemoteProjector.BuildSettings(store, ["gpt-6-luna"]);
        Assert.True(settings.UseByokOnly);

        using var chatVm = new ChatViewModel(store, TestCopilot.Shared);
        var status = RemoteProjector.BuildStatus(store, chatVm, chat);
        Assert.Equal([RemoteProtocol.RunOptions.Research], status.RunOptions);

        var transcript = Build(chat, [LumiRemoteServer.CloneMessageForRemote(user)]);
        var projected = Assert.Single(Assert.Single(transcript.Turns).Items);
        Assert.Equal([RemoteProtocol.RunOptions.Autopilot, RemoteProtocol.RunOptions.Parallel], projected.RunOptions);

        var v1 = RemoteContentVersions.ComputeTranscriptVersion(
            "epoch123", 1, chat, [user], unacknowledgedTailCount: 0, compact: true, limit: 48,
            showReasoning: true, showToolCalls: true, workingDirectory: null,
            runningBackgroundToolCallIds: null, status);
        user.RunOptions = ChatRunOptions.Research;
        var v2 = RemoteContentVersions.ComputeTranscriptVersion(
            "epoch123", 1, chat, [user], unacknowledgedTailCount: 0, compact: true, limit: 48,
            showReasoning: true, showToolCalls: true, workingDirectory: null,
            runningBackgroundToolCallIds: null, status);
        Assert.NotEqual(v1, v2);
    }

    [Fact]
    public void ChatTags_ProjectOnChatsAndLibraryAndIgnoreDanglingIds()
    {
        var workTag = new ChatTag { Name = "Work", Color = "#35C2A8" };
        var taggedChat = new Chat { Title = "Sprint planning", TagId = workTag.Id };
        var untaggedChat = new Chat { Title = "Lunch ideas" };
        var danglingChat = new Chat { Title = "Orphan tag", TagId = Guid.NewGuid() };
        var data = new AppData
        {
            ChatTags = [workTag],
            Chats = [taggedChat, untaggedChat, danglingChat],
            Memories = [new Memory { Key = "pref", Content = "concise" }]
        };
        var store = new DataStore(data);
        using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
            initializeCopilotOnStartup: false);

        var page = RemoteProjector.BuildChatPage(store, main, 0, 50, null, null);
        var projected = page.Groups.SelectMany(group => group.Chats).ToDictionary(chat => chat.Id);

        Assert.Equal(workTag.Id, projected[taggedChat.Id].TagId);
        Assert.Equal("Work", projected[taggedChat.Id].TagName);
        Assert.Equal("#35C2A8", projected[taggedChat.Id].TagColor);

        Assert.Null(projected[untaggedChat.Id].TagId);
        Assert.Null(projected[untaggedChat.Id].TagName);
        Assert.Null(projected[untaggedChat.Id].TagColor);

        Assert.Null(projected[danglingChat.Id].TagId);
        Assert.Null(projected[danglingChat.Id].TagName);
        Assert.Null(projected[danglingChat.Id].TagColor);

        var fullLibrary = RemoteProjector.BuildLibrary(store, catalogOnly: false);
        var fullTag = Assert.Single(fullLibrary.ChatTags);
        Assert.Equal(workTag.Id, fullTag.Id);
        Assert.Equal("Work", fullTag.Name);
        Assert.Equal("#35C2A8", fullTag.Color);
        Assert.Single(fullLibrary.Memories);

        var catalogLibrary = RemoteProjector.BuildLibrary(store, catalogOnly: true);
        var catalogTag = Assert.Single(catalogLibrary.ChatTags);
        Assert.Equal(workTag.Id, catalogTag.Id);
        Assert.Equal("Work", catalogTag.Name);
        Assert.Equal("#35C2A8", catalogTag.Color);
        Assert.Empty(catalogLibrary.Memories);
    }

    [Fact]
    public void ChatPage_FiltersByTagIdMatchesTagNameAndFlattensSubChats()
    {
        var urgentTag = new ChatTag { Name = "Urgent", Color = "#FB7185" };
        var personalTag = new ChatTag { Name = "Personal", Color = "#60A5FA" };
        var companion = new Chat { Title = "My Lumi", IsCompanion = true, TagId = urgentTag.Id };
        var parent = new Chat { Title = "Release prep" };
        var taggedSubChat = new Chat { Title = "Hotfix PR", ParentChatId = parent.Id, TagId = urgentTag.Id };
        var directUrgent = new Chat { Title = "Incident review", TagId = urgentTag.Id };
        var personalChat = new Chat { Title = "Weekend trip", TagId = personalTag.Id };
        var data = new AppData
        {
            ChatTags = [urgentTag, personalTag],
            Chats = [companion, parent, taggedSubChat, directUrgent, personalChat]
        };
        data.Settings.MyLumi.Enabled = true;
        data.Settings.MyLumi.ChatId = companion.Id;
        var store = new DataStore(data);
        using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
            initializeCopilotOnStartup: false);

        // Query matches tag name case-insensitively.
        var byQuery = RemoteProjector.BuildChatPage(store, main, 0, 50, "pers", null);
        Assert.Equal(personalChat.Id, Assert.Single(byQuery.Groups.SelectMany(group => group.Chats)).Id);

        // Tag filter excludes companion, flattens tagged sub-chats, and stamps TagId on the page.
        var byTag = RemoteProjector.BuildChatPage(store, main, 0, 50, null, null, urgentTag.Id);
        var byTagIds = byTag.Groups.SelectMany(group => group.Chats).Select(chat => chat.Id).ToHashSet();
        Assert.Equal(urgentTag.Id, byTag.TagId);
        Assert.Equal(2, byTag.TotalCount);
        Assert.Equal([directUrgent.Id, taggedSubChat.Id], byTagIds);

        // Combined query + tag filter intersects both predicates.
        var combined = RemoteProjector.BuildChatPage(store, main, 0, 50, "hotfix", null, urgentTag.Id);
        Assert.Equal(taggedSubChat.Id, Assert.Single(combined.Groups.SelectMany(group => group.Chats)).Id);

        // Unknown tag ID returns empty page.
        var unknown = RemoteProjector.BuildChatPage(store, main, 0, 50, null, null, Guid.NewGuid());
        Assert.Equal(0, unknown.TotalCount);
        Assert.Empty(unknown.Groups);
    }
}
