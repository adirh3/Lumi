using Microsoft.Copilot;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.Capabilities;
using Lumi.Services.Permissions;
using Lumi.ViewModels;
using Microsoft.Extensions.AI;
using System.Reflection;
using System.Text.Json;
using Xunit;

namespace Lumi.Tests;

public sealed class ChatViewModelAgentRoutingTests
{
    [Fact]
    public void GetSessionSdkAgentName_DoesNotUseSelectedAgentFromAnotherChat()
    {
        var targetChat = new Chat { Id = Guid.NewGuid(), Title = "Job chat" };
        var visibleChat = new Chat
        {
            Id = Guid.NewGuid(),
            Title = "Visible chat",
            SdkAgentName = "Project B Agent"
        };

        var agentName = ChatViewModel.GetSessionSdkAgentName(
            targetChat,
            visibleChat,
            selectedSdkAgentName: "Project B Agent");

        Assert.Null(agentName);
    }

    [Fact]
    public void GetSessionSdkAgentName_UsesTargetChatPersistedAgent()
    {
        var targetChat = new Chat
        {
            Id = Guid.NewGuid(),
            Title = "Job chat",
            SdkAgentName = "Project A Agent"
        };
        var visibleChat = new Chat
        {
            Id = Guid.NewGuid(),
            Title = "Visible chat",
            SdkAgentName = "Project B Agent"
        };

        var agentName = ChatViewModel.GetSessionSdkAgentName(
            targetChat,
            visibleChat,
            selectedSdkAgentName: "Project B Agent");

        Assert.Equal("Project A Agent", agentName);
    }

    [Fact]
    public void ResolveSessionAgentName_RoutesDiscoveredAgentThroughSessionConfig()
    {
        // A discovered agent is registered with the runtime as a custom agent, so it is applied by
        // name rather than by concatenating its body onto Lumi's system prompt — which would make
        // every agent switch require a brand-new session.
        var agentName = ChatViewModel.ResolveSessionAgentName(
            activeAgent: null,
            routedAgentName: "Workspace Agent");

        Assert.Equal("Workspace Agent", agentName);
    }

    [Fact]
    public void ResolveSessionAgentName_DoesNotRouteUnavailableSdkAgent()
    {
        var agentName = ChatViewModel.ResolveSessionAgentName(
            activeAgent: null,
            routedAgentName: null);

        Assert.Null(agentName);
    }

    [Fact]
    public void ResolveSessionAgentName_RoutesLumiAgent()
    {
        var lumiAgent = new LumiAgent { Name = "Coding Lumi" };

        var agentName = ChatViewModel.ResolveSessionAgentName(lumiAgent, routedAgentName: null);

        Assert.Equal("Coding Lumi", agentName);
    }

    [Theory]
    [InlineData("Lumi QA")]
    [InlineData("lumi-qa")]
    [InlineData("LUMI_QA")]
    public void ResolveRoutedAgentName_ReturnsTheCanonicalNameTheSessionRegistered(string savedName)
    {
        // The runtime matches config.Agent against a registered agent's name exactly, but a saved
        // selection can hold an older or slugged spelling — routing it verbatim would activate
        // nothing at all.
        var routed = InvokeResolveRoutedAgentName(SnapshotWithAgent("Lumi QA"), savedName);

        Assert.Equal("Lumi QA", routed);
    }

    [Fact]
    public void ResolveRoutedAgentName_RejectsASubagentOnlyAgent()
    {
        // UserInvocable=false means the agent may be delegated to but never becomes the persona.
        var snapshot = SnapshotWithAgent("Delegate Only", isUserInvocable: false);

        Assert.Null(InvokeResolveRoutedAgentName(snapshot, "Delegate Only"));
    }

    [Fact]
    public void ResolveRoutedAgentName_RejectsALumiAgent()
    {
        var snapshot = new CapabilitySnapshot(
            CapabilityQuery.Empty,
            [
                new CapabilityDescriptor
                {
                    Kind = CapabilityKind.Agent,
                    Name = "Coding Lumi",
                    Origin = CapabilityOrigin.Lumi,
                    LumiId = Guid.NewGuid(),
                },
            ],
            isComplete: true);

        Assert.Null(InvokeResolveRoutedAgentName(snapshot, "Coding Lumi"));
    }

    private static CapabilitySnapshot SnapshotWithAgent(string name, bool isUserInvocable = true)
        => new(
            CapabilityQuery.Empty,
            [
                new CapabilityDescriptor
                {
                    Kind = CapabilityKind.Agent,
                    Name = name,
                    Origin = CapabilityOrigin.Personal,
                    IsUserInvocable = isUserInvocable,
                },
            ],
            isComplete: true);

    private static string? InvokeResolveRoutedAgentName(CapabilitySnapshot capabilities, string? name)
    {
        var method = typeof(ChatViewModel).GetMethod(
            "ResolveRoutedAgentName",
            BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        return (string?)method!.Invoke(null, [capabilities, name]);
    }

    [Fact]
    public void IsRootAgentEvent_TrueWithoutNestedAgentIdentity()
    {
        var message = new AssistantMessageEvent
        {
            Data = new AssistantMessageData { MessageId = "main", Content = "Configured agent reply" }
        };

        Assert.True(ChatViewModel.IsRootAgentEvent(message));
    }

    [Fact]
    public void IsRootAgentEvent_FalseForNestedAgentIdentity()
    {
        var message = new AssistantMessageEvent
        {
            AgentId = "child",
            Data = new AssistantMessageData { MessageId = "nested", Content = "Nested reply" }
        };

        Assert.False(ChatViewModel.IsRootAgentEvent(message));
    }

    [Fact]
    public void ResolveSelectedModelForChat_DoesNotUseVisibleChatSelectionForHiddenChat()
    {
        var targetChat = new Chat { Id = Guid.NewGuid(), Title = "Job chat" };
        var visibleChat = CreateChatWithMessage("Visible chat");
        using var harness = CreateHarness(new AppData
        {
            Settings = new UserSettings { PreferredModel = "global-model" },
            Chats = [targetChat, visibleChat]
        });
        harness.ViewModel.CurrentChat = visibleChat;
        harness.ViewModel.SelectedModel = "visible-chat-model";

        var model = harness.ViewModel.ResolveSelectedModelForChat(targetChat);

        Assert.Equal("global-model", model);
    }

    [Fact]
    public void ResolveSelectedModelForChat_UsesVisibleSelectionForCurrentChat()
    {
        var currentChat = new Chat { Id = Guid.NewGuid(), Title = "Current chat" };
        using var harness = CreateHarness(new AppData { Chats = [currentChat] });
        harness.ViewModel.CurrentChat = currentChat;
        harness.ViewModel.SelectedModel = "current-chat-model";

        var model = harness.ViewModel.ResolveSelectedModelForChat(currentChat);

        Assert.Equal("current-chat-model", model);
    }

    [Fact]
    public void SelectingByokModelOnExistingChat_PersistsByokToken()
    {
        var currentChat = CreateChatWithMessage("Current chat");
        currentChat.LastModelUsed = "claude-haiku-4.5";
        using var harness = CreateHarness(new AppData
        {
            Chats = [currentChat],
            Settings = new UserSettings { PreferredModel = "claude-haiku-4.5" }
        });
        harness.ViewModel.CurrentChat = currentChat;

        harness.ViewModel.SelectedModel = "byok:glm51";

        Assert.Equal("byok:glm51", currentChat.LastModelUsed);
        Assert.Equal("byok:glm51", harness.ViewModel.ResolveSelectedModelForChat(currentChat));
    }

    [Fact]
    public void SelectingModelOnAnotherProvider_WithLiveSession_DoesNotQueueSessionInvalidation()
    {
        var currentChat = CreateChatWithMessage("Current chat");
        currentChat.LastModelUsed = "claude-haiku-4.5";
        currentChat.CopilotSessionId = "session-1";
        var endpoint = new ByokEndpoint
        {
            Id = "ep1",
            Name = "Local OpenAI",
            BaseUrl = "https://api.example.com/v1",
            ProviderType = "openai",
            ApiKeyMode = ByokApiKeyMode.None,
            IsEnabled = true
        };
        var model = new ByokModel
        {
            Id = "glm51",
            EndpointId = "ep1",
            ModelId = "GLM-5.1",
            DisplayName = "GLM-5.1",
            IsEnabled = true
        };
        using var harness = CreateHarness(new AppData
        {
            Chats = [currentChat],
            Settings = new UserSettings
            {
                PreferredModel = "claude-haiku-4.5",
                ByokEndpoints = [endpoint],
                ByokModels = [model]
            }
        });
        harness.ViewModel.CurrentChat = currentChat;

        harness.ViewModel.SelectedModel = "byok:glm51";

        var pendingInvalidations = GetPrivateField<HashSet<Guid>>(harness.ViewModel, "_pendingSessionInvalidations");
        Assert.DoesNotContain(currentChat.Id, pendingInvalidations);
    }

    [Fact]
    public async Task EnsureSession_PreservesPersistedSessionId_WhenByokSelectedAfterRestart()
    {
        // All configured providers coexist in a single session: selecting a BYOK model after
        // restart keeps the persisted CopilotSessionId so ResumeSessionAsync can resume it
        // with the full provider catalog instead of detaching and replaying.
        var currentChat = CreateChatWithMessage("BYOK chat");
        currentChat.LastModelUsed = "byok:glm51";
        currentChat.CopilotSessionId = "github-session-id";
        var endpoint = new ByokEndpoint
        {
            Id = "ep1",
            Name = "Local OpenAI",
            BaseUrl = "https://api.example.com/v1",
            ProviderType = "openai",
            ApiKeyMode = ByokApiKeyMode.None,
            IsEnabled = true
        };
        var model = new ByokModel
        {
            Id = "glm51",
            EndpointId = "ep1",
            ModelId = "GLM-5.1",
            DisplayName = "GLM-5.1",
            IsEnabled = true
        };
        using var harness = CreateHarness(new AppData
        {
            Chats = [currentChat],
            Settings = new UserSettings
            {
                PreferredModel = "byok:glm51",
                ByokEndpoints = [endpoint],
                ByokModels = [model]
            }
        });
        harness.ViewModel.CurrentChat = currentChat;
        harness.ViewModel.SelectedModel = "byok:glm51";

        Assert.NotNull(currentChat.CopilotSessionId);
        // Without a connected client/server session, resume cannot succeed when create fallback is off,
        // but EnsureSessionAsync must NOT detach CopilotSessionId just because the provider changed.
        var resumed = await harness.ViewModel.EnsureSessionAsync(
            currentChat, CancellationToken.None, allowCreateFallback: false);

        Assert.False(resumed);
        Assert.Equal("github-session-id", currentChat.CopilotSessionId);
    }

    [Fact]
    public async Task SendMessage_ByokOnlyWithActiveNonByokTurn_BlocksBeforeSteeringAndPreservesDraft()
    {
        var currentChat = new Chat
        {
            Id = Guid.NewGuid(),
            Title = "Active Copilot chat",
            LastModelUsed = "gpt-4o",
        };
        using var harness = CreateHarness(new AppData
        {
            Chats = [currentChat],
            Settings = new UserSettings
            {
                PreferredModel = "gpt-4o",
                UseBYOKOnly = true,
            }
        });
        harness.ViewModel.CurrentChat = currentChat;
        harness.ViewModel.SelectedModel = "gpt-4o";
        harness.ViewModel.PromptText = "keep this private";
        var runtimes = GetPrivateField<Dictionary<Guid, ChatRuntimeState>>(
            harness.ViewModel,
            "_runtimeStates");
        runtimes[currentChat.Id] = new ChatRuntimeState
        {
            Chat = currentChat,
            TurnInProgress = true,
            IsBusy = true,
        };

        await InvokeSendMessageCoreAsync(harness.ViewModel, "keep this private", consumeComposerPrompt: true);

        Assert.Equal("keep this private", harness.ViewModel.PromptText);
        Assert.DoesNotContain(currentChat.Messages, message => message.Role == "user");
        Assert.Empty(GetPrivateField<Dictionary<Guid, List<Lumi.Models.ChatMessage>>>(
            harness.ViewModel,
            "_queuedBusySendPrompts"));
    }

    [Fact]
    public async Task SendMessage_ActiveGithubTurn_ByokSelected_PendingInvalidation_QueuesInsteadOfSteering()
    {
        // The reviewer's exact regression scenario: a GitHub-backed turn is active, the user then
        // selects a BYOK model (so a session invalidation is pending), and sends again. The prompt
        // must NOT be steered through the old GitHub session — it must queue for a fresh turn that
        // will build a BYOK session.
        var currentChat = new Chat
        {
            Id = Guid.NewGuid(),
            Title = "Active Copilot chat",
            LastModelUsed = "gpt-4o",
            CopilotSessionId = "github-session-1",
        };
        var endpoint = new ByokEndpoint
        {
            Id = "ep1",
            Name = "Local OpenAI",
            BaseUrl = "https://api.example.com/v1",
            ProviderType = "openai",
            ApiKeyMode = ByokApiKeyMode.None,
            IsEnabled = true,
        };
        var model = new ByokModel
        {
            Id = "glm51",
            EndpointId = "ep1",
            ModelId = "GLM-5.1",
            DisplayName = "GLM-5.1",
            IsEnabled = true,
        };
        using var harness = CreateHarness(new AppData
        {
            Chats = [currentChat],
            Settings = new UserSettings
            {
                PreferredModel = "byok:glm51",
                ByokEndpoints = [endpoint],
                ByokModels = [model],
            },
        });
        harness.ViewModel.CurrentChat = currentChat;
        // Selecting the BYOK model queues a pending invalidation (OnSelectedModelChanged does this).
        harness.ViewModel.SelectedModel = "byok:glm51";

        var pendingInvalidations = GetPrivateField<HashSet<Guid>>(harness.ViewModel, "_pendingSessionInvalidations");
        // If the selection side-effect didn't add it (timing/guard dependent), add it directly so the
        // regression isolates the routing gate rather than the selection wiring.
        if (!pendingInvalidations.Contains(currentChat.Id))
            pendingInvalidations.Add(currentChat.Id);

        // Seed an active runtime so the non-routing steering gates (TurnInProgress) would otherwise
        // pass — isolating the routing gate as the reason the prompt is queued.
        var runtimes = GetPrivateField<Dictionary<Guid, ChatRuntimeState>>(harness.ViewModel, "_runtimeStates");
        runtimes[currentChat.Id] = new ChatRuntimeState
        {
            Chat = currentChat,
            TurnInProgress = true,
            IsBusy = true,
        };

        await InvokeSendMessageCoreAsync(harness.ViewModel, "route me to byok", consumeComposerPrompt: false);

        // The prompt must be queued for a fresh turn (SteerDelivery = Queued), NOT steered through the
        // stale GitHub session. A queued message IS shown in the transcript with a "Queued…" pill, so
        // we assert on the delivery state, not on message absence.
        var queued = GetPrivateField<Dictionary<Guid, List<Lumi.Models.ChatMessage>>>(
            harness.ViewModel,
            "_queuedBusySendPrompts");
        Assert.True(queued.TryGetValue(currentChat.Id, out var queuedPrompts));
        Assert.NotEmpty(queuedPrompts);
        Assert.All(queuedPrompts, m => Assert.Equal(MessageSteerState.Queued, m.SteerDelivery));
        // No message was registered as an in-flight steer (those would carry SteerState = Steering).
        Assert.DoesNotContain(currentChat.Messages, m =>
            m.Content == "route me to byok" && m.SteerDelivery == MessageSteerState.Steering);
    }

    [Fact]
    public void PendingSessionReconfiguration_MakesCachedSessionNonSteerable()
    {
        var currentChat = CreateChatWithMessage("Current chat");
        currentChat.LastModelUsed = "gpt-4o";
        currentChat.CopilotSessionId = "session-1";
        using var harness = CreateHarness(new AppData
        {
            Chats = [currentChat],
            Settings = new UserSettings { PreferredModel = "gpt-4o" }
        });
        harness.ViewModel.CurrentChat = currentChat;
        GetPrivateField<HashSet<Guid>>(
            harness.ViewModel,
            "_pendingSessionReconfigurations").Add(currentChat.Id);
        var session = CreateDetachedSession(currentChat.CopilotSessionId!);

        var method = typeof(ChatViewModel).GetMethod(
            "IsCachedSessionReadyForUse",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var consistent = Assert.IsType<bool>(method!.Invoke(
            harness.ViewModel,
            [currentChat.Id]));

        Assert.False(consistent);
    }

    [Fact]
    public void RequeueMaterializedSteer_PreservesMessageAttachmentsStateAndFrontOrder()
    {
        var chat = CreateChatWithMessage("Active chat");
        using var harness = CreateHarness(new AppData { Chats = [chat] });
        harness.ViewModel.CurrentChat = chat;
        var materializedMessage = new Lumi.Models.ChatMessage
        {
            Role = "user",
            Content = "route me after rate limit",
            Attachments = ["C:\\attachments\\report.txt"]
        };
        chat.Messages.Add(materializedMessage);
        var materializedViewModel = new ChatMessageViewModel(materializedMessage)
        {
            SteerState = MessageSteerState.Steering
        };
        harness.ViewModel.Messages.Add(materializedViewModel);
        var queued = GetPrivateField<Dictionary<Guid, List<Lumi.Models.ChatMessage>>>(
            harness.ViewModel,
            "_queuedBusySendPrompts");
        var newerQueuedMessage = new Lumi.Models.ChatMessage { Role = "user", Content = "newer queued send" };
        queued[chat.Id] = [newerQueuedMessage];

        InvokePrivate(
            harness.ViewModel,
            "RequeueMaterializedSteer",
            chat.Id,
            materializedMessage.Content,
            materializedMessage,
            materializedViewModel);

        Assert.Equal(MessageSteerState.Queued, materializedViewModel.SteerState);
        Assert.Single(chat.Messages, message => message.Content == materializedMessage.Content);
        Assert.Equal(["C:\\attachments\\report.txt"], materializedMessage.Attachments);
        Assert.Same(materializedMessage, queued[chat.Id][0]);
        Assert.Same(newerQueuedMessage, queued[chat.Id][1]);
    }

    [Fact]
    public async Task SendMessage_ActiveByokTurn_GithubSelected_UnderByokOnly_BlocksAndPreservesDraft()
    {
        // Symmetric privacy case: an active BYOK turn, the user selects a GitHub model while
        // UseBYOKOnly is on. The first gate (BlockSendForByokOnly) must block before steering,
        // preserve the composer draft, and leave the busy queue empty.
        var currentChat = new Chat
        {
            Id = Guid.NewGuid(),
            Title = "Active BYOK chat",
            LastModelUsed = "byok:glm51",
            CopilotSessionId = "byok-session-1",
        };
        var endpoint = new ByokEndpoint
        {
            Id = "ep1",
            Name = "Local OpenAI",
            BaseUrl = "https://api.example.com/v1",
            ProviderType = "openai",
            ApiKeyMode = ByokApiKeyMode.None,
            IsEnabled = true,
        };
        var model = new ByokModel
        {
            Id = "glm51",
            EndpointId = "ep1",
            ModelId = "GLM-5.1",
            DisplayName = "GLM-5.1",
            IsEnabled = true,
        };
        using var harness = CreateHarness(new AppData
        {
            Chats = [currentChat],
            Settings = new UserSettings
            {
                PreferredModel = "byok:glm51",
                UseBYOKOnly = true,
                ByokEndpoints = [endpoint],
                ByokModels = [model],
            },
        });
        harness.ViewModel.CurrentChat = currentChat;
        harness.ViewModel.SelectedModel = "gpt-4o";
        harness.ViewModel.PromptText = "keep this on my endpoint";
        var runtimes = GetPrivateField<Dictionary<Guid, ChatRuntimeState>>(harness.ViewModel, "_runtimeStates");
        runtimes[currentChat.Id] = new ChatRuntimeState
        {
            Chat = currentChat,
            TurnInProgress = true,
            IsBusy = true,
        };

        await InvokeSendMessageCoreAsync(harness.ViewModel, "keep this on my endpoint", consumeComposerPrompt: true);

        // First gate blocked: draft preserved, no user message, nothing queued.
        Assert.Equal("keep this on my endpoint", harness.ViewModel.PromptText);
        Assert.DoesNotContain(currentChat.Messages, m => m.Role == "user");
        Assert.Empty(GetPrivateField<Dictionary<Guid, List<Lumi.Models.ChatMessage>>>(
            harness.ViewModel,
            "_queuedBusySendPrompts"));
    }

    [Fact]
    public void ResolvePersistedReasoningEffortForChat_DoesNotUseVisibleChatSelectionForHiddenChat()
    {
        var targetChat = new Chat { Id = Guid.NewGuid(), Title = "Job chat" };
        var visibleChat = CreateChatWithMessage("Visible chat");
        using var harness = CreateHarness(new AppData
        {
            Settings = new UserSettings { ReasoningEffort = "medium" },
            Chats = [targetChat, visibleChat]
        });
        harness.ViewModel.CurrentChat = visibleChat;
        harness.ViewModel.SelectedQuality = "high";

        var effort = harness.ViewModel.ResolvePersistedReasoningEffortForChat(targetChat, modelId: "gpt-5.4");

        Assert.Equal("medium", effort);
    }

    [Fact]
    public void ResolvePersistedReasoningEffortForChat_DropsEffort_ForEffortLessModel_WhenCatalogLoaded()
    {
        // Regression guard for the manage_chats send/create override on effort-less models (e.g.
        // claude-sonnet-4.5). With a loaded catalog, a stored/global effort must NOT be forwarded to a model
        // that has no reasoning-effort support — doing so errors the turn on session setup (and is swallowed on a
        // mid-session switch, silently keeping the previous model and defeating the model override).
        var targetChat = new Chat { Id = Guid.NewGuid(), Title = "Job chat" };
        var visibleChat = CreateChatWithMessage("Visible chat");
        using var harness = CreateHarness(new AppData
        {
            Settings = new UserSettings { ReasoningEffort = "high" },
            Chats = [targetChat, visibleChat]
        });
        harness.ViewModel.UpdateModelCapabilities([CreateModel("effort-capable", "low", "medium", "high")]);
        harness.ViewModel.CurrentChat = visibleChat;

        var effort = harness.ViewModel.ResolvePersistedReasoningEffortForChat(targetChat, modelId: "effort-less");

        Assert.Null(effort);
    }

    [Fact]
    public void ResolvePersistedReasoningEffortForChat_KeepsEffort_ForEffortCapableModel_WhenCatalogLoaded()
    {
        var targetChat = new Chat { Id = Guid.NewGuid(), Title = "Job chat" };
        var visibleChat = CreateChatWithMessage("Visible chat");
        using var harness = CreateHarness(new AppData
        {
            Settings = new UserSettings { ReasoningEffort = "low" },
            Chats = [targetChat, visibleChat]
        });
        harness.ViewModel.UpdateModelCapabilities([CreateModel("effort-capable", "low", "medium", "high")]);
        harness.ViewModel.CurrentChat = visibleChat;

        var effort = harness.ViewModel.ResolvePersistedReasoningEffortForChat(targetChat, modelId: "effort-capable");

        Assert.Equal("low", effort);
    }

    [Fact]
    public void ResolvePersistedReasoningEffortForChat_DropsEffort_ForEffortLessModel_WhenChatIsCurrentSurface()
    {
        // The manage_chats orchestration executor loads the target chat as its OWN CurrentChat, so
        // ResolvePersistedReasoningEffortForChat takes the CurrentChat branch (live UI preference) rather
        // than the hidden-chat branch. That branch must STILL validate the effort against the resolved
        // model: a stored "low" on an effort-less model such as claude-sonnet-4.5 must be dropped, not
        // forwarded to the SDK (which errors the session on setup). Direct regression guard for the live
        // bug where manage_chats create/send model=claude-sonnet-4.5 reasoningEffort=low errored the worker
        // turn even though the model catalog was fully loaded — the older code returned the raw preference
        // here and skipped model validation entirely.
        var currentChat = new Chat
        {
            Id = Guid.NewGuid(),
            Title = "Worker chat",
            LastReasoningEffortUsed = "low",
            Messages = [new Lumi.Models.ChatMessage { Role = "user", Content = "hello" }]
        };
        using var harness = CreateHarness(new AppData
        {
            Settings = new UserSettings { ReasoningEffort = "high" },
            Chats = [currentChat]
        });
        harness.ViewModel.UpdateModelCapabilities([CreateModel("effort-capable", "low", "medium", "high")]);
        harness.ViewModel.CurrentChat = currentChat;

        var effort = harness.ViewModel.ResolvePersistedReasoningEffortForChat(currentChat, modelId: "effort-less");

        Assert.Null(effort);
    }

    [Fact]
    public void ResolvePersistedReasoningEffortForChat_KeepsEffort_ForEffortCapableModel_WhenChatIsCurrentSurface()
    {
        // Companion to the effort-less current-surface guard: the CurrentChat branch must still return a
        // supported effort for a model that DOES support it, so an orchestrated create/send with a valid
        // model+effort override isn't silently downgraded.
        var currentChat = new Chat
        {
            Id = Guid.NewGuid(),
            Title = "Worker chat",
            LastReasoningEffortUsed = "low",
            Messages = [new Lumi.Models.ChatMessage { Role = "user", Content = "hello" }]
        };
        using var harness = CreateHarness(new AppData
        {
            Settings = new UserSettings { ReasoningEffort = "high" },
            Chats = [currentChat]
        });
        harness.ViewModel.UpdateModelCapabilities([CreateModel("effort-capable", "low", "medium", "high")]);
        harness.ViewModel.CurrentChat = currentChat;

        var effort = harness.ViewModel.ResolvePersistedReasoningEffortForChat(currentChat, modelId: "effort-capable");

        Assert.Equal("low", effort);
    }

    [Fact]
    public void ResolveReasoningEffortForModel_PreservesStoredEffort_WhenCatalogNotLoaded()
    {
        // Before the model catalog loads NormalizeEffort returns null for every model; the stored effort must be
        // preserved so a pre-load selection/override isn't lost (distinct from a known effort-less model).
        using var harness = CreateHarness(new AppData());

        var effort = harness.ViewModel.ResolveReasoningEffortForModel("high", "any-model");

        Assert.Equal("high", effort);
    }

    [Fact]
    public void ResolveReasoningEffortForModel_DropsEffort_ForEffortLessModel_WhenCatalogLoaded()
    {
        using var harness = CreateHarness(new AppData());
        harness.ViewModel.UpdateModelCapabilities([CreateModel("effort-capable", "low", "medium", "high")]);

        var effort = harness.ViewModel.ResolveReasoningEffortForModel("high", "effort-less");

        Assert.Null(effort);
    }

    [Fact]
    public void FindSkillReferenceByName_DoesNotResolveExternalSkills()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"lumi-fetch-skill-route-test-{Guid.NewGuid():N}");
        var targetWorkDir = Path.Combine(tempRoot, "target");
        var visibleWorkDir = Path.Combine(tempRoot, "visible");

        try
        {
            Directory.CreateDirectory(Path.Combine(targetWorkDir, ".github", "skills"));
            Directory.CreateDirectory(Path.Combine(visibleWorkDir, ".github", "skills"));
            File.WriteAllText(
                Path.Combine(targetWorkDir, ".github", "skills", "shared-skill.md"),
                """
                ---
                name: Shared Skill
                description: Target project version
                ---

                Use the target project version.
                """);
            File.WriteAllText(
                Path.Combine(visibleWorkDir, ".github", "skills", "shared-skill.md"),
                """
                ---
                name: Shared Skill
                description: Visible project version
                ---

                Use the visible project version.
                """);

            var visibleProject = new Project { Id = Guid.NewGuid(), Name = "Visible", WorkingDirectory = visibleWorkDir };
            var visibleChat = CreateChatWithMessage("Visible chat");
            visibleChat.ProjectId = visibleProject.Id;
            using var harness = CreateHarness(new AppData
            {
                Projects = [visibleProject],
                Chats = [visibleChat]
            });
            harness.ViewModel.CurrentChat = visibleChat;

            Assert.Null(harness.ViewModel.FindSkillReferenceByName("Shared Skill", targetWorkDir));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void BuildCustomTools_UsesLumiBrowserNamespace()
    {
        using var harness = CreateHarness(new AppData());

        var toolNames = InvokeBuildCustomTools(harness.ViewModel)
            .Select(tool => tool.Name)
            .ToArray();

        var available = NativeBrowserLogic.IsEmbeddedBrowserAvailable;
        Assert.Equal(available, toolNames.Contains(ToolDisplayHelper.BrowserOpenToolName));
        Assert.Equal(available, toolNames.Contains(ToolDisplayHelper.BrowserLookToolName));
        Assert.Equal(available, toolNames.Contains(ToolDisplayHelper.BrowserFindToolName));
        Assert.Equal(available, toolNames.Contains(ToolDisplayHelper.BrowserDoToolName));
        Assert.Equal(available, toolNames.Contains(ToolDisplayHelper.BrowserJsToolName));
        Assert.Equal(available, toolNames.Contains(ToolDisplayHelper.BrowserTabsToolName));
        Assert.Equal(available, toolNames.Contains(ToolDisplayHelper.BrowserScreenshotToolName));

        // Regardless of platform, no tool should use the bare "browser" namespace.
        Assert.DoesNotContain("browser", toolNames);
        Assert.DoesNotContain(toolNames, static name => name.StartsWith("browser_", StringComparison.Ordinal));
    }

    [Fact]
    public void BuildCustomTools_RestrictedAgentCanAllowOnePreloadedBrowserTool()
    {
        var agent = new LumiAgent
        {
            Name = "Browser Lumi",
            HasExplicitToolSelection = true,
            ToolNames = [ToolDisplayHelper.BrowserOpenToolName]
        };
        using var harness = CreateHarness(new AppData());

        var tools = InvokeBuildCustomTools(harness.ViewModel, agent);
        var config = SessionConfigBuilder.Build(
            "prompt", null, null, null, [], [], tools, null, null, null, null);

        if (!NativeBrowserLogic.IsEmbeddedBrowserAvailable)
        {
            Assert.Empty(tools);
            Assert.Null(config.Tools.Definitions);
            return;
        }

        var tool = Assert.Single(config.Tools.Definitions!);
        Assert.Equal(ToolDisplayHelper.BrowserOpenToolName, tool.Name);
        Assert.Equal(CopilotToolDefer.Never,
            Assert.IsType<CopilotToolDefer>(tool.AdditionalProperties["defer"]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BuildCustomTools_DefersOnlyPluginAndSettingsManagementForCreateAndResume(bool resume)
    {
        using var harness = CreateHarness(new AppData());
        var tools = InvokeBuildCustomTools(harness.ViewModel);
        SessionOptionsBase config = resume
            ? SessionConfigBuilder.BuildForResume(
                "prompt", null, null, null, [], [], tools, null, null, null, null)
            : SessionConfigBuilder.Build(
                "prompt", null, null, null, [], [], tools, null, null, null, null);

        Assert.NotNull(config.Tools);
        Assert.NotNull(config.Tools.Definitions);
        Assert.Equal(tools.Select(tool => tool.Name), config.Tools.Definitions.Select(tool => tool.Name));
        string[] progressive = ["manage_plugins", "manage_settings"];
        foreach (var name in progressive)
        {
            var tool = Assert.Single(config.Tools.Definitions, t => t.Name == name);
            Assert.False(tool.AdditionalProperties.ContainsKey("skip_permission"));
            Assert.Equal(ApprovalPolicy.LumiDataGroup, ApprovalPolicy.GroupOf(name));
            Assert.Equal(["action"], tool.JsonSchema.GetProperty("required").EnumerateArray().Select(p => p.GetString()));
        }
        Assert.All(config.Tools.Definitions, tool =>
        {
            Assert.True(tool.AdditionalProperties.TryGetValue("defer", out var defer));
            Assert.Equal(progressive.Contains(tool.Name) ? CopilotToolDefer.Auto : CopilotToolDefer.Never,
                Assert.IsType<CopilotToolDefer>(defer));
        });
    }

    [SkippableFact, Trait("Category", "Integration")]
    public async Task ProgressiveManagement_SmallAgentLoadsOnlyTheRequestedToolAndCanSearchAfterResume()
    {
        Skip.If(Environment.GetEnvironmentVariable("LUMI_INTEGRATION_TESTS") != "1", "Requires the bundled Copilot runtime.");
        using var harness = CreateHarness(new AppData());
        var agent = new LumiAgent { ToolNames = ["manage_settings", "manage_plugins", "manage_projects"] };
        var tools = InvokeBuildCustomTools(harness.ViewModel, agent);
        using var inference = new ByokSubagentIntegrationTests.LoopbackResponsesServer();
        var root = Directory.CreateDirectory(Path.Combine(TestProfile.Root, "progressive-tools")).FullName;
        var runtime = RuntimeConnection.ForSpawnedStdio(TestCopilot.BundledRuntimePath);
        runtime.BaseDirectory = Path.Combine(root, "copilot");
        runtime.WorkingDirectory = root;
        await using var client = new CopilotClient(new CopilotClientOptions
        {
            Mode = CopilotClientMode.CodingAgent, Runtime = runtime,
            GitHub = new ClientGitHubOptions { UseLoggedInUser = false }
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var ct = timeout.Token;
        await client.StartAsync(ct);
        var provider = new ProviderConfig { Type = "openai", BaseUrl = inference.BaseUrl, WireApi = "responses", ApiKey = "fixture" };
        var config = SessionConfigBuilder.Build(null, "test-model", root, null, [], [], tools, null, null, null, null,
            provider: provider, enableCapabilityDiscovery: false, disableGitHubCapi: true);
        string id;
        await using (var session = await client.CreateSessionAsync(config, ct))
        {
            id = session.SessionId;
            inference.NextToolCall = ("tool_search_tool", """{"query":"manage_settings","limit":1}""");
            await session.SendAndWaitAsync(new MessageOptions { Prompt = "Find the settings tool." }, TimeSpan.FromSeconds(30), ct);
            var first = inference.Requests.First().Body;
            var initial = Definitions(first);
            Assert.Contains("manage_projects", initial);
            Assert.Contains("tool_search_tool", initial);
            Assert.DoesNotContain("manage_settings", initial);
            Assert.DoesNotContain("manage_plugins", initial);
            Assert.DoesNotContain(tools.Single(t => t.Name == "manage_settings").Description, first);
            Assert.DoesNotContain(tools.Single(t => t.Name == "manage_plugins").Description, first);
            var afterLookup = Definitions(inference.Requests.Last().Body);
            Assert.Contains("manage_settings", afterLookup);
            Assert.DoesNotContain("manage_plugins", afterLookup);
        }

        var resume = SessionConfigBuilder.BuildForResume(null, "test-model", root, null, [], [], tools, null, null, null, null,
            provider: provider, enableCapabilityDiscovery: false, disableGitHubCapi: true);
        await using var resumed = await client.ResumeSessionAsync(id, resume, ct);
        inference.NextToolCall = ("tool_search_tool", """{"query":"manage_plugins","limit":1}""");
        await resumed.SendAndWaitAsync(new MessageOptions { Prompt = "Find the plugins tool." }, TimeSpan.FromSeconds(30), ct);
        Assert.Contains("manage_plugins", Definitions(inference.Requests.Last().Body));

        static string?[] Definitions(string body)
        {
            using var request = JsonDocument.Parse(body);
            return request.RootElement.GetProperty("tools").EnumerateArray()
                .Select(t => t.TryGetProperty("name", out var name) ? name.GetString() : null).ToArray();
        }
    }

    [Fact]
    public void BuildCustomTools_BrowserToolsPreserveRequiredArgumentsAndPlatformOptions()
    {
        using var harness = CreateHarness(new AppData());
        var tools = InvokeBuildCustomTools(harness.ViewModel).ToDictionary(tool => tool.Name);
        if (!NativeBrowserLogic.IsEmbeddedBrowserAvailable)
        {
            Assert.DoesNotContain(tools.Keys, static name => name.StartsWith("lumi_browser_", StringComparison.Ordinal));
            return;
        }
        var isWindows = OperatingSystem.IsWindows();
        var expectedArguments = new Dictionary<string, string[]>
        {
            [ToolDisplayHelper.BrowserOpenToolName] = isWindows ? ["url", "diagnostics"] : ["url"],
            [ToolDisplayHelper.BrowserLookToolName] = ["filter"],
            [ToolDisplayHelper.BrowserFindToolName] = ["query", "limit"],
            [ToolDisplayHelper.BrowserDoToolName] = isWindows
                ? ["action", "target", "value", "diagnostics"] : ["action", "target", "value"],
            [ToolDisplayHelper.BrowserJsToolName] = isWindows ? ["script", "timeoutMs"] : ["script"],
            [ToolDisplayHelper.BrowserTabsToolName] = ["action", "tabId", "url"],
            [ToolDisplayHelper.BrowserScreenshotToolName] = ["tabId"]
        };

        foreach (var (name, parameters) in expectedArguments)
            Assert.Equal(parameters, tools[name].JsonSchema.GetProperty("properties").EnumerateObject().Select(p => p.Name));

        foreach (var (name, required) in new[]
        {
            (ToolDisplayHelper.BrowserOpenToolName, "url"),
            (ToolDisplayHelper.BrowserDoToolName, "action"),
            (ToolDisplayHelper.BrowserJsToolName, "script")
        })
            Assert.Equal([required], tools[name].JsonSchema.GetProperty("required").EnumerateArray().Select(p => p.GetString()));

        var tabs = tools[ToolDisplayHelper.BrowserTabsToolName];
        Assert.Equal(["action"], tabs.JsonSchema.GetProperty("required").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal(["action"], tools[ToolDisplayHelper.BrowserDoToolName].JsonSchema.GetProperty("required").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal(["query"], tools[ToolDisplayHelper.BrowserFindToolName].JsonSchema.GetProperty("required").EnumerateArray().Select(p => p.GetString()));
        Assert.Contains("stable IDs", tabs.Description);
        Assert.Contains("partial fill blocks subsequent steps", tools[ToolDisplayHelper.BrowserDoToolName].Description);
        Assert.Contains("own visible, enabled target", tools[ToolDisplayHelper.BrowserDoToolName].Description);
        Assert.Contains("returned Promises", tools[ToolDisplayHelper.BrowserJsToolName].Description);
        if (!isWindows)
        {
            Assert.DoesNotContain("diagnostics=true", tools[ToolDisplayHelper.BrowserDoToolName].Description);
            Assert.Contains("await and returned Promises are not supported",
                tools[ToolDisplayHelper.BrowserJsToolName].Description);
        }
    }

    [Fact]
    public void BuildCustomTools_BrowserJobFieldsMatchHostCapability()
    {
        using var harness = CreateHarness(new AppData());
        var tool = InvokeBuildCustomTools(harness.ViewModel).Single(tool => tool.Name == "manage_jobs");
        var fields = tool.JsonSchema.GetProperty("properties");
        var available = NativeBrowserLogic.IsBrowserScriptAvailable;
        Assert.Equal(available, fields.TryGetProperty("browserUrl", out _));
        Assert.Equal(available, fields.TryGetProperty("browserReadySelector", out _));
        Assert.Equal(available, fields.TryGetProperty("browserTimeoutSeconds", out _));
    }

    [Fact]
    public void BuildCustomTools_BrowserDownloadGuidanceMatchesHostCapabilities()
    {
        using var harness = CreateHarness(new AppData());
        var tools = InvokeBuildCustomTools(harness.ViewModel).ToDictionary(tool => tool.Name);
        if (!NativeBrowserLogic.IsEmbeddedBrowserAvailable)
        {
            Assert.DoesNotContain(tools.Keys, static name => name.StartsWith("lumi_browser_", StringComparison.Ordinal));
            return;
        }
        var open = tools[ToolDisplayHelper.BrowserOpenToolName];
        var interact = tools[ToolDisplayHelper.BrowserDoToolName];
        var properties = interact.JsonSchema.GetProperty("properties");
        var actionDescription = properties.GetProperty("action").GetProperty("description").GetString();

        if (!OperatingSystem.IsWindows())
        {
            Assert.Contains("Embedded browser downloads are unsupported on Linux and macOS", open.Description);
            Assert.Contains("Embedded browser downloads are unsupported on Linux and macOS", interact.Description);
            Assert.Contains("curl", interact.Description);
            Assert.Contains("verified direct URL", interact.Description);
            Assert.Contains("do not inherit browser login cookies", interact.Description);
            Assert.DoesNotContain("wait, download, clear", interact.Description);
            Assert.DoesNotContain("download", actionDescription);
            Assert.DoesNotContain("file pattern", properties.GetProperty("target").GetProperty("description").GetString());
            Assert.DoesNotContain("download is detected automatically", open.Description);
        }
        else
        {
            Assert.Contains("wait, download, clear", interact.Description);
            Assert.Contains("wait, download, clear", actionDescription);
            Assert.Contains("Download URLs report the download instead of a page snapshot", open.Description);
            Assert.DoesNotContain("Embedded browser downloads are unsupported", open.Description);
        }
    }

    [Fact]
    public void BuildCustomTools_RestrictedBrowserSelectionOnlyInjectsSelectedNewTools()
    {
        using var harness = CreateHarness(new AppData());
        var agent = new LumiAgent
        {
            Name = "Browser observer",
            ToolNames = [ToolDisplayHelper.BrowserTabsToolName, ToolDisplayHelper.BrowserScreenshotToolName],
            HasExplicitToolSelection = true
        };
        var toolNames = InvokeBuildCustomTools(harness.ViewModel, agent).Select(tool => tool.Name).ToArray();

        Assert.Equal(NativeBrowserLogic.IsEmbeddedBrowserAvailable ? agent.ToolNames.ToArray() : [], toolNames);
    }

    [Fact]
    public void BuildCustomTools_DoesNotExposeRetiredCodingHelpers()
    {
        using var harness = CreateHarness(new AppData());

        var toolNames = InvokeBuildCustomTools(harness.ViewModel).Select(tool => tool.Name).ToArray();

        Assert.DoesNotContain(toolNames, static name => name is "code_review" or "generate_tests" or "explain_code" or "analyze_project");
        Assert.Contains("lumi_fetch", toolNames);
    }

    [Fact]
    public void BuildCustomTools_RetiredOnlyAgentDoesNotGainOtherLumiTools()
    {
        var agent = new LumiAgent
        {
            Name = "Legacy reviewer",
            ToolNames = ["code_review", "generate_tests", "explain_code", "analyze_project"]
        };
        var data = new AppData { Agents = [agent] };
        Assert.True(DataStore.RemoveRetiredCodingHelpers(data));
        using var harness = CreateHarness(data);

        Assert.Empty(InvokeBuildCustomTools(harness.ViewModel, agent));
        Assert.True(agent.HasToolRestrictions);
    }

    [Fact]
    public void BuildCustomTools_NoAgentInjectsAllLumiToolCategories()
    {
        using var harness = CreateHarness(new AppData());

        var toolNames = InvokeBuildCustomTools(harness.ViewModel)
            .Select(tool => tool.Name)
            .ToArray();

        Assert.Contains("lumi_fetch", toolNames);
        Assert.Contains("ask_question", toolNames);
        Assert.Contains("manage_current_chat", toolNames);
        Assert.Contains("manage_lumis", toolNames);
        Assert.Equal(NativeBrowserLogic.IsEmbeddedBrowserAvailable,
            toolNames.Contains(ToolDisplayHelper.BrowserOpenToolName));
        if (OperatingSystem.IsWindows())
        {
            Assert.Contains("ui_list_windows", toolNames);
        }
        else
        {
            Assert.DoesNotContain(toolNames, static name => name.StartsWith("ui_", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void BuildCustomAgents_ForwardsADiscoveredAgentsAuthoredRestrictions()
    {
        // Regression: only the prompt was forwarded, so an agent authored with a restricted tool
        // list was registered with none — and an empty allowlist means "no restriction", silently
        // granting it every tool.
        using var harness = CreateHarness(new AppData());
        var snapshot = new CapabilitySnapshot(
            CapabilityQuery.Empty,
            [
                new CapabilityDescriptor
                {
                    Kind = CapabilityKind.Agent,
                    Name = "Auditor",
                    Origin = CapabilityOrigin.Personal,
                    Content = "You audit code.",
                    Behavior = new AgentBehavior(["read_file", "grep"], "claude-opus-5", ["Code Helper"]),
                },
            ],
            isComplete: true);

        var config = Assert.Single(InvokeBuildCustomAgents(harness.ViewModel, snapshot));

        Assert.Equal("Auditor", config.Name);
        Assert.Equal(["read_file", "grep"], config.Tools);
        Assert.Equal("claude-opus-5", config.Model);
        Assert.Equal(["Code Helper"], config.Skills);
    }

    [Fact]
    public void BuildCustomAgents_DoesNotApplyAuthoredToolsToTheActivePersona()
    {
        // Regression: CustomAgentConfig.Tools is an SDK-wide allowlist while an agent is active, so
        // forwarding an author's `tools:` for the persona stripped Copilot built-ins and every Lumi
        // tool from the chat. Those settings belong to delegation only.
        using var harness = CreateHarness(new AppData());
        var snapshot = new CapabilitySnapshot(
            CapabilityQuery.Empty,
            [
                new CapabilityDescriptor
                {
                    Kind = CapabilityKind.Agent,
                    Name = "Auditor",
                    Origin = CapabilityOrigin.Project,
                    Content = "You audit code.",
                    Behavior = new AgentBehavior(["read_file"], "claude-opus-5", null),
                },
            ],
            isComplete: true);

        var asPersona = Assert.Single(InvokeBuildCustomAgents(harness.ViewModel, snapshot, "Auditor"));
        Assert.Null(asPersona.Tools);
        Assert.Null(asPersona.Model);
        Assert.Equal("You audit code.", asPersona.Prompt);

        // The same agent keeps its authored restrictions when it is only a delegation target.
        var asSubagent = Assert.Single(InvokeBuildCustomAgents(harness.ViewModel, snapshot, "Someone Else"));
        Assert.Equal(["read_file"], asSubagent.Tools);
        Assert.Equal("claude-opus-5", asSubagent.Model);
    }

    [Fact]
    public void BuildCustomAgents_ForwardsAnAuthoredEmptyToolAllowlistAsEmpty()
    {
        // The two SDK contracts are inverted: AgentInfo.Tools == [] means "no tools", while
        // CustomAgentConfig.Tools == null means "every tool". Collapsing one into the other would
        // hand an agent authored to use nothing the entire toolset.
        using var harness = CreateHarness(new AppData());
        var snapshot = new CapabilitySnapshot(
            CapabilityQuery.Empty,
            [
                new CapabilityDescriptor
                {
                    Kind = CapabilityKind.Agent,
                    Name = "Talker",
                    Origin = CapabilityOrigin.Personal,
                    Content = "You only talk.",
                    Behavior = new AgentBehavior([], null, null),
                },
            ],
            isComplete: true);

        var config = Assert.Single(InvokeBuildCustomAgents(harness.ViewModel, snapshot));

        Assert.NotNull(config.Tools);
        Assert.Empty(config.Tools!);
    }

    [Fact]
    public void BuildCustomAgents_LeavesAnUnrestrictedDiscoveredAgentUnrestricted()
    {
        using var harness = CreateHarness(new AppData());
        var snapshot = new CapabilitySnapshot(
            CapabilityQuery.Empty,
            [
                new CapabilityDescriptor
                {
                    Kind = CapabilityKind.Agent,
                    Name = "Helper",
                    Origin = CapabilityOrigin.Project,
                    Content = "You help.",
                    Behavior = new AgentBehavior(null, null, null),
                },
            ],
            isComplete: true);

        var config = Assert.Single(InvokeBuildCustomAgents(harness.ViewModel, snapshot));

        Assert.Null(config.Tools);
        Assert.Null(config.Model);
    }

    [Fact]
    public void BuildCustomAgents_DoesNotSetSdkToolAllowlist()
    {
        var agent = new LumiAgent
        {
            Name = "Restricted Lumi",
            ToolNames = ["lumi_fetch"]
        };
        using var harness = CreateHarness(new AppData { Agents = [agent] });

        var config = Assert.Single(InvokeBuildCustomAgents(harness.ViewModel));

        Assert.Null(config.Tools);
    }

    [Fact]
    public void LumiAgentSkills_AreNativePreloadsForDelegationButNotDuplicatedForActivePersona()
    {
        var skill = new Skill { Name = "Code Helper", Content = "Instructions" };
        var agent = new LumiAgent { Name = "Coding Lumi", SkillIds = [skill.Id] };
        using var harness = CreateHarness(new AppData { Skills = [skill], Agents = [agent] });

        var delegated = Assert.Single(InvokeBuildCustomAgents(harness.ViewModel));
        Assert.Equal(["code-helper"], delegated.Skills);
        var active = Assert.Single(InvokeBuildCustomAgents(harness.ViewModel, activeAgentName: agent.Name));
        Assert.Null(active.Skills);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ActivePersonaAndSharedSkill_ReachCreateAndResumeOnlyOnce(bool resume)
    {
        var skill = new Skill { Name = "Shared helper", Content = "SHARED_PRELOADED_SKILL_BODY" };
        var agent = new LumiAgent
        {
            Name = "Focused agent",
            SystemPrompt = "AUTHORED_PERSONA_INSTRUCTIONS",
            SkillIds = [skill.Id],
            ToolNames = ["lumi_fetch"]
        };
        var data = new AppData { Skills = [skill], Agents = [agent] };
        using var harness = CreateHarness(data);
        var agents = InvokeBuildCustomAgents(harness.ViewModel, activeAgentName: agent.Name);
        var prompt = SystemPromptBuilder.Build(
            data.Settings, agent, project: null, allSkills: data.Skills,
            activeSkills: [skill], memories: []);
        var agentName = ChatViewModel.ResolveSessionAgentName(agent, routedAgentName: null);

        SessionOptionsBase config = resume
            ? SessionConfigBuilder.BuildForResume(
                prompt, "gpt-5.4", null, null, [], agents, [], null, null, null, null, agentName: agentName)
            : SessionConfigBuilder.Build(
                prompt, "gpt-5.4", null, null, [], agents, [], null, null, null, null, agentName: agentName);

        var persona = Assert.Single(config.Agents.Definitions!);
        Assert.Equal(agent.Name, config.Agents.Selected);
        Assert.Equal(agent.SystemPrompt, persona.Prompt);
        Assert.Null(persona.Tools);
        Assert.Null(persona.Model);
        Assert.Null(persona.Skills);
        Assert.Contains("--- Active Agent: Focused agent ---", config.SystemMessage!.Content);
        Assert.DoesNotContain(agent.SystemPrompt, config.SystemMessage.Content);
        Assert.Equal(1, config.SystemMessage.Content!.Split(skill.Content, StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void DelegatedLumiSkills_UseTheProvidersCollisionFreeRuntimeName()
    {
        var skill = new Skill { Name = "Code Helper", Content = "Lumi instructions" };
        var agent = new LumiAgent { Name = "Coding Lumi", SkillIds = [skill.Id] };
        using var harness = CreateHarness(new AppData { Skills = [skill], Agents = [agent] });
        var snapshot = new CapabilitySnapshot(CapabilityQuery.Empty,
        [
            new CapabilityDescriptor
            {
                Kind = CapabilityKind.Skill, Name = "code-helper", Origin = CapabilityOrigin.Project,
            },
        ], isComplete: true);

        var delegated = Assert.Single(InvokeBuildCustomAgents(harness.ViewModel, snapshot));
        Assert.Equal([$"code-helper-{skill.Id:N}"], delegated.Skills);
    }

    [Fact]
    public void BuildCustomTools_DoesNotRegisterEitherSkillLoaderAsACustomTool()
    {
        using var harness = CreateHarness(new AppData());
        var names = InvokeBuildCustomTools(harness.ViewModel).Select(tool => tool.Name).ToArray();

        Assert.DoesNotContain("fetch_skill", names);
        Assert.DoesNotContain("skill", names);
    }

    [Fact]
    public async Task ManageSkillsTool_ListsCallableNamesFromItsOwnProvider()
    {
        var skill = new Skill { Name = "\u05db\u05ea\u05d9\u05d1\u05d4", Content = "Instructions" };
        var data = new AppData { Skills = [skill] };
        using var harness = CreateHarness(data);
        var provider = new LumiSkillProvider(_ => Task.FromResult<IReadOnlyList<Skill>>(data.Skills));
        var descriptor = Assert.Single(await provider.ListSkillsAsync());
        var tool = Assert.Single(
            InvokeBuildCustomTools(harness.ViewModel, skillProvider: provider),
            candidate => candidate.Name == "manage_skills");

        var result = await tool.InvokeAsync(new AIFunctionArguments { ["action"] = "list" });
        Assert.Contains($"skill({{\"skill\":\"{descriptor.Name}\"}})",
            Assert.IsType<System.Text.Json.JsonElement>(result).GetString());
    }

    [Fact]
    public void BuildCustomTools_RestrictedAgentFiltersOnlyLumiInjectedTools()
    {
        var agent = new LumiAgent
        {
            Name = "Research Lumi",
            ToolNames = ["web_search", "lumi_fetch"]
        };
        using var harness = CreateHarness(new AppData());

        var tools = InvokeBuildCustomTools(harness.ViewModel, agent);
        var config = SessionConfigBuilder.Build(
            "prompt", null, null, null, [], [], tools, null, null, null, null);
        var tool = Assert.Single(config.Tools.Definitions!);

        Assert.Equal("lumi_fetch", tool.Name);
        Assert.Null(config.Tools.Search);
        Assert.Equal(CopilotToolDefer.Never,
            Assert.IsType<CopilotToolDefer>(tool.AdditionalProperties["defer"]));
    }

    [Fact]
    public void BuildCustomTools_ExplicitEmptySelectionInjectsNoLumiTools()
    {
        var agent = new LumiAgent
        {
            Name = "Prompt-only Lumi",
            HasExplicitToolSelection = true
        };
        using var harness = CreateHarness(new AppData());

        Assert.Empty(InvokeBuildCustomTools(harness.ViewModel, agent));
    }

    [Fact]
    public void SetActiveAgent_BusySessionDefersToolReconfiguration()
    {
        var chat = new Chat
        {
            Id = Guid.NewGuid(),
            Title = "Busy chat",
            CopilotSessionId = "session-1"
        };
        var agent = new LumiAgent { Id = Guid.NewGuid(), Name = "Restricted Lumi" };
        using var harness = CreateHarness(new AppData { Chats = [chat], Agents = [agent] });
        harness.ViewModel.CurrentChat = chat;

        var cancellationSources = GetPrivateField<Dictionary<Guid, CancellationTokenSource>>(
            harness.ViewModel,
            "_ctsSources");
        using var turnCts = new CancellationTokenSource();
        cancellationSources[chat.Id] = turnCts;

        harness.ViewModel.SetActiveAgent(agent);

        var pendingReconfigurations = GetPrivateField<HashSet<Guid>>(
            harness.ViewModel,
            "_pendingSessionReconfigurations");
        Assert.Contains(chat.Id, pendingReconfigurations);
        Assert.Equal(agent.Id, chat.AgentId);
    }

    [Fact]
    public void SetActiveAgent_DeselectingBusySessionBeforeSessionCreationDefersToolReconfiguration()
    {
        var chat = new Chat
        {
            Id = Guid.NewGuid(),
            Title = "First-turn chat"
        };
        var agent = new LumiAgent { Id = Guid.NewGuid(), Name = "Restricted Lumi" };
        using var harness = CreateHarness(new AppData { Chats = [chat], Agents = [agent] });
        harness.ViewModel.CurrentChat = chat;
        harness.ViewModel.SetActiveAgent(agent);

        var cancellationSources = GetPrivateField<Dictionary<Guid, CancellationTokenSource>>(
            harness.ViewModel,
            "_ctsSources");
        using var turnCts = new CancellationTokenSource();
        cancellationSources[chat.Id] = turnCts;

        harness.ViewModel.SetActiveAgent(null);

        var pendingReconfigurations = GetPrivateField<HashSet<Guid>>(
            harness.ViewModel,
            "_pendingSessionReconfigurations");
        Assert.Contains(chat.Id, pendingReconfigurations);
        Assert.Null(chat.AgentId);
        Assert.Null(harness.ViewModel.ActiveAgent);
        Assert.Null(chat.CopilotSessionId);
    }

    private static TestHarness CreateHarness(AppData data)
    {
        var store = new DataStore(data);
        return new TestHarness(new ChatViewModel(store, TestCopilot.Shared));
    }

    private static Chat CreateChatWithMessage(string title)
    {
        return new Chat
        {
            Id = Guid.NewGuid(),
            Title = title,
            Messages = [new Lumi.Models.ChatMessage { Role = "user", Content = "hello" }]
        };
    }

    private static CopilotSession CreateDetachedSession(string sessionId)
    {
        var session = (CopilotSession)System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(CopilotSession));
        typeof(CopilotSession)
            .GetField("<SessionId>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(session, sessionId);
        GC.SuppressFinalize(session);
        return session;
    }

    private static ModelInfo CreateModel(string id, params string[] efforts)
        => new()
        {
            Id = id,
            Name = id,
            SupportedReasoningEfforts = efforts.ToList(),
            DefaultReasoningEffort = efforts.Length > 0 ? "high" : null
        };

    private static List<CustomAgentConfig> InvokeBuildCustomAgents(
        ChatViewModel viewModel,
        CapabilitySnapshot? capabilities = null,
        string? activeAgentName = null)
    {
        var method = typeof(ChatViewModel).GetMethod(
            "BuildCustomAgents",
            BindingFlags.Instance | BindingFlags.NonPublic);

        Assert.NotNull(method);
        return Assert.IsType<List<CustomAgentConfig>>(
            method!.Invoke(viewModel, [capabilities, activeAgentName]));
    }

    internal static List<AIFunction> InvokeBuildCustomTools(
        ChatViewModel viewModel, LumiAgent? agent = null, LumiSkillProvider? skillProvider = null, Guid? chatId = null)
    {
        var method = typeof(ChatViewModel).GetMethod(
            "BuildCustomTools",
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            types: [typeof(Guid), typeof(string), typeof(LumiAgent), typeof(LumiSkillProvider)],
            modifiers: null);

        Assert.NotNull(method);
        return Assert.IsType<List<AIFunction>>(method!.Invoke(viewModel, [chatId ?? Guid.NewGuid(), TestProfile.Root, agent, skillProvider]));
    }

    private static T GetPrivateField<T>(ChatViewModel viewModel, string fieldName)
    {
        var field = typeof(ChatViewModel).GetField(
            fieldName,
            BindingFlags.Instance | BindingFlags.NonPublic);

        Assert.NotNull(field);
        return Assert.IsType<T>(field!.GetValue(viewModel));
    }

    private static T GetPrivateField<T>(object target, string name)
    {
        var field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return Assert.IsType<T>(field!.GetValue(target));
    }

    private static async Task InvokeSendMessageCoreAsync(
        ChatViewModel viewModel,
        string prompt,
        bool consumeComposerPrompt)
    {
        var method = typeof(ChatViewModel).GetMethod(
            "SendMessageCore",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var result = method!.Invoke(viewModel, [prompt, consumeComposerPrompt, null, false]);
        await Assert.IsAssignableFrom<Task>(result);
    }

    private static void InvokePrivate(ChatViewModel viewModel, string methodName, params object?[] arguments)
    {
        var method = typeof(ChatViewModel).GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        method!.Invoke(viewModel, arguments);
    }

    private sealed record TestHarness(ChatViewModel ViewModel) : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
