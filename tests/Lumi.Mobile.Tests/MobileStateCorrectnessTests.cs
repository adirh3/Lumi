using System.ComponentModel;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Views;
using Lumi.Remote.Protocol;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Mobile.Tests;

public sealed class MobileStateCorrectnessTests
{
    [Fact]
    public async Task ReassignedWifiAddressDoesNotRenameThePairingBeingForgotten()
    {
        await using var hub = new HubViewModel(new WifiDevices(isDesktop: false));
        await hub.RefreshCommand.ExecuteAsync(null);
        var saved = Assert.Single(hub.Rows, row => row.CanForget);
        Assert.Equal("Studio", saved.Name);
        hub.AskForgetCommand.Execute(saved);
        Assert.Equal("Studio", hub.TargetName);
    }

    [Fact]
    public async Task ReturningToThisPcKeepsDiscoveredComputersInSettings()
    {
        await using var hub = new HubViewModel(new WifiDevices(isDesktop: true));
        var store = new MobileSettingsStore(Path.Combine(TestProfile.Root, Guid.NewGuid().ToString("N")));
        store.Save(new() { BaseUrl = WifiDevices.Address, HostName = "Studio", Token = "studio" });
        hub.Session = new MobileShellViewModel(null, null, store, action => action(), null, null, hub);
        hub.Open();
        Assert.Equal("Studio", Assert.Single(hub.Rows, row => row.IsCurrent).Name);
        Assert.Equal("Office", Assert.Single(hub.Rows, row => row.IsNew).Name);

        await hub.LocalCommand.ExecuteAsync(null);
        Assert.False(hub.IsRemote);
        Assert.Equal("Office", Assert.Single(hub.Rows, row => row.IsNew).Name);
    }

    private sealed class WifiDevices(bool isDesktop) : HubDeviceStore
    {
        public const string Address = "http://192.168.1.50:47653";
        public override bool IsDesktop => isDesktop;
        public override RemoteNetwork Network => RemoteNetwork.LocalNetwork;
        public override IEnumerable<RemoteComputer> Computers => [new("Studio", Address)];
        public override Task<List<RemoteComputer>> DiscoverAsync(LumiRemoteClient? connected, CancellationToken cancellationToken) =>
            Task.FromResult<List<RemoteComputer>>([new("Laptop", Address), new("Office", "http://192.168.1.51:47653")]);
        public override Task<MobileConnectionSettings> LoadAsync(RemoteComputer computer) => throw new NotSupportedException();
        public override Task RememberAsync(MobileConnectionSettings settings) => throw new NotSupportedException();
        public override Task ForgetAsync(RemoteComputer computer) => throw new NotSupportedException();
        public override LumiRemoteClient CreateClient(MobileConnectionSettings settings) => throw new NotSupportedException();
    }

    [Fact]
    public async Task HubKeepsTheOriginalPhonePairingAndActivatesOnlyTheChosenComputer()
    {
        var store = new MobileSettingsStore(Path.Combine(TestProfile.Root, Guid.NewGuid().ToString("N")));
        var first = store.Load();
        first.HostName = "Desktop";
        first.BaseUrl = "http://100.75.1.1:47653";
        first.Token = "first-pair";
        first.Theme = "Light";
        first.NotificationsEnabled = true;
        store.Save(first);

        var devices = new PhoneHubDeviceStore(store);
        var original = Assert.Single(devices.Computers);
        var laptop = new RemoteComputer("Laptop", "http://100.75.1.2:47653");
        var next = await devices.LoadAsync(laptop);
        Assert.Empty(next.Token);
        Assert.Equal(first.BaseUrl, store.Load().BaseUrl);
        next.Token = "second-pair";
        await devices.RememberAsync(next);
        var reopened = new PhoneHubDeviceStore(store);
        Assert.Equal([laptop, original], reopened.Computers);
        Assert.Equal("second-pair", store.Load().Token);
        var back = await reopened.LoadAsync(original);
        Assert.Equal(first.Token, back.Token);
        Assert.Equal(first.DeviceId, back.DeviceId);
        Assert.True(back.NotificationsEnabled);
        Assert.Equal("Light", back.Theme);
        await reopened.RememberAsync(back);
        await reopened.ForgetAsync(laptop);
        Assert.Equal(original, Assert.Single(reopened.Computers));
        Assert.Equal(first.Token, store.Load().Token);
    }

    [Theory]
    [InlineData("http://192.168.2.11:47653", RemoteNetwork.LocalNetwork)]
    [InlineData("http://100.78.1.2:47653", RemoteNetwork.Tailscale)]
    [InlineData("https://studio.example.ts.net:8443", RemoteNetwork.Tailscale)]
    [InlineData("https://studio-47653.uks1.devtunnels.ms", RemoteNetwork.DevTunnel)]
    [InlineData("https://example.org", null)]
    [InlineData("http://studio.example.ts.net", null)]
    [InlineData("https://studio.ts.net.example.org", null)]
    [InlineData("http://user@100.78.1.2:47653", null)]
    [InlineData("http://100.78.1.2:47653/other", null)]
    [InlineData("", null)]
    public void HubKnowsWhichNetworkAnAddressBelongsTo(string address, RemoteNetwork? expected) =>
        Assert.Equal(expected, HubPickerViewModel.NetworkOf(address));

    [Fact]
    public async Task FollowUpsSendOnTapEditOnHoldAndBelongToAnIdleLatestChat()
    {
        var sink = new RecordingSink();
        var chat = new MobileChatViewModel(sink);
        var id = Guid.NewGuid();
        chat.Reset(id, "Suggestions");
        chat.ApplyStatus(new RemoteChatStatus
        {
            ChatId = id, Suggestions = ["Show the diff", "Run the tests", " ", "Show the diff"]
        });
        Assert.Equal(["Show the diff", "Run the tests"], chat.Suggestions);
        Assert.True(chat.ShowFollowUpSuggestions);

        // Holding one puts its words in the composer to finish first, and sends nothing.
        chat.SelectFollowUpCommand.Execute("Show the diff");
        Assert.Equal("Show the diff", chat.PromptText);
        Assert.Empty(sink.Commands);
        Assert.False(chat.ShowFollowUpSuggestions);
        // Neither gesture replaces a draft.
        chat.SelectFollowUpCommand.Execute("Run the tests");
        await chat.SendFollowUpCommand.ExecuteAsync("Run the tests");
        Assert.Equal("Show the diff", chat.PromptText);
        Assert.Empty(sink.Commands);
        chat.PromptText = "";

        // Only what the PC suggested can be sent this way.
        await chat.SendFollowUpCommand.ExecuteAsync("Something the PC never suggested");
        Assert.Empty(sink.Commands);
        Assert.Empty(chat.PromptText);

        chat.IsBusy = true;
        Assert.False(chat.ShowFollowUpSuggestions);
        chat.IsBusy = false;
        chat.IsStreaming = true;
        Assert.False(chat.ShowFollowUpSuggestions);
        chat.IsStreaming = false;
        chat.IsAwaitingInput = true;
        Assert.False(chat.ShowFollowUpSuggestions);
        chat.IsAwaitingInput = false;
        chat.IsLatestWindow = false;
        Assert.False(chat.ShowFollowUpSuggestions);
        chat.IsLatestWindow = true;
        chat.IsLoading = true;
        Assert.False(chat.ShowFollowUpSuggestions);
        chat.IsLoading = false;
        chat.Attachments.Add(new PendingAttachment("notes.txt", "notes.txt"));
        Assert.False(chat.ShowFollowUpSuggestions);
        await chat.SendFollowUpCommand.ExecuteAsync("Run the tests");
        Assert.Empty(chat.PromptText);
        Assert.Empty(sink.Commands);
        chat.Attachments.Clear();
        Assert.True(chat.ShowFollowUpSuggestions);

        // A tap sends it as it reads, as the desktop's chip does, and the row steps aside.
        await chat.SendFollowUpCommand.ExecuteAsync("Run the tests");
        var send = Assert.Single(sink.Commands, command => command.Action == RemoteProtocol.Actions.SendMessage);
        Assert.Equal(id.ToString(), send.Get("chatId"));
        Assert.Equal("Run the tests", send.Get("message"));
        Assert.Empty(chat.PromptText);
        Assert.False(chat.ShowFollowUpSuggestions);

        chat.Reset(Guid.NewGuid(), "Another chat");
        Assert.False(chat.ShowFollowUpSuggestions);
        chat.ApplyStatus(new RemoteChatStatus { ChatId = id, Suggestions = ["Stale suggestion"] });
        Assert.Empty(chat.Suggestions);
        chat.Reset(Guid.Empty, "New chat");
        Assert.False(chat.ShowFollowUpSuggestions);
    }

    [Fact]
    public async Task FusionIsOneModelRowAndItsEffortChangesTheNativeSelectionNotReasoning()
    {
        var sink = new RecordingSink();
        var chat = new MobileChatViewModel(sink);
        string[] variants = ["auto:balance", "auto:hydrafusion", "auto:hydrafusion-max"];
        string[] labels = ["Standard", "High", "Max"];
        chat.ApplyCatalogs(new RemoteSettings
        {
            PreferredModel = variants[2],
            AvailableModels = ["auto", .. variants],
            ModelOptions =
            [
                new RemoteModelOption
                {
                    Model = variants[0], DisplayName = "Copilot Fusion", ProviderName = "GitHub Copilot",
                    SelectionAliases = ["auto", .. variants]
                }
            ],
            ModelReasoningEfforts = [.. variants.Select(model => $"{model}=Standard,High,Max")],
            ModelDefaults = [.. variants.Select((model, index) => new RemoteModelDefaults { Model = model, Quality = labels[index] })]
        });
        chat.Reset(Guid.Empty, "New Fusion chat");
        Assert.Equal("Copilot Fusion", Assert.Single(chat.ModelOptions).Label);
        Assert.True(chat.ModelOptions[0].IsSelected);
        Assert.Equal("Max", chat.Quality);
        Assert.Equal("Copilot Fusion · Max", chat.ModelSummary);

        chat.PickModelCommand.Execute(variants[0]);
        Assert.Equal(variants[2], chat.Model);
        chat.Quality = "High";
        Assert.Equal(variants[1], chat.Model);
        Assert.Equal("High", chat.Quality);
        chat.PromptText = "Use the selected native Fusion tier.";
        await chat.SendCommand.ExecuteAsync(null);
        var command = Assert.Single(sink.Commands);
        Assert.Equal(variants[1], command.Get("model"));
        Assert.Null(command.Get("quality"));
        Assert.Null(command.Get("reasoningEffort"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BlankChatDefaultsSelectDesktopValuesBeforeAChatExists(bool catalogBeforeReset)
    {
        var sink = new RecordingSink();
        var chat = new MobileChatViewModel(sink);
        if (catalogBeforeReset)
            chat.ApplyCatalogs(NewChatDefaultSettings());

        chat.Reset(Guid.Empty, "New chat");
        if (!catalogBeforeReset)
            chat.ApplyCatalogs(NewChatDefaultSettings());

        Assert.Equal(Guid.Empty, chat.ChatId);
        Assert.Equal("model-a", chat.Model);
        Assert.Equal("Max", chat.Quality);
        Assert.Equal("Max", chat.EffortLabel);
        Assert.Equal(3, chat.EffortIndex);
        Assert.Equal("Long", chat.ContextWindowLabel);
        Assert.Equal("Max", Assert.Single(chat.QualityOptions, option => option.IsSelected).Name);
        Assert.Equal("Long", Assert.Single(chat.ContextTierOptions, option => option.IsSelected).Name);
        Assert.False(chat.HasPendingConfiguration);
        Assert.False(chat.HasStagedBlankState);
        Assert.Empty(sink.Commands);

        chat.Quality = "Low";
        chat.ContextWindowTier = "Default";
        chat.Reset(Guid.Empty, "Another new chat");

        Assert.Equal("Max", chat.Quality);
        Assert.Equal("Long", chat.ContextWindowTier);
        Assert.False(chat.HasPendingConfiguration);

        var changedDefaults = NewChatDefaultSettings();
        changedDefaults.PreferredModel = "model-b";
        chat.ApplyCatalogs(changedDefaults);
        Assert.Equal("model-b", chat.Model);
        Assert.Equal("Medium", chat.Quality);
        Assert.False(chat.HasPendingConfiguration);
    }

    [Fact]
    public async Task BlankChatModelChangesUseDesktopDefaultsAndDropUnsupportedSettings()
    {
        var sink = new RecordingSink();
        var chat = new MobileChatViewModel(sink);
        chat.ApplyCatalogs(NewChatDefaultSettings());
        chat.Reset(Guid.Empty, "New chat");

        chat.Model = "model-b";
        Assert.Equal("Medium", chat.Quality);
        Assert.Equal(1, chat.EffortIndex);
        Assert.Equal("Long", chat.ContextWindowTier);

        chat.Quality = "Low";
        chat.ContextWindowTier = "Default";
        chat.Model = "model-a";
        chat.ApplyCatalogs(NewChatDefaultSettings());
        Assert.Equal("Low", chat.Quality);
        Assert.Equal("Default", chat.ContextWindowTier);
        Assert.Equal("Default", Assert.Single(chat.ContextTierOptions, option => option.IsSelected).Name);

        chat.Quality = "Max";
        chat.Model = "model-b";
        Assert.Equal("Medium", chat.Quality);
        Assert.Equal("Default", chat.ContextWindowTier);

        chat.Model = "auto";
        Assert.Null(chat.Quality);
        Assert.Null(chat.ContextWindowTier);
        Assert.Empty(chat.QualityLevels);
        Assert.Empty(chat.ContextWindowTiers);
        Assert.Equal("Not supported", chat.EffortLabel);
        Assert.Equal("Not supported", chat.ContextWindowLabel);

        chat.PromptText = "Start with the selected model";
        await chat.SendCommand.ExecuteAsync(null);
        var command = Assert.Single(sink.Commands);
        Assert.Equal("auto", command.Get("model"));
        Assert.Null(command.Get("quality"));
        Assert.Null(command.Get("reasoningEffort"));
        Assert.Null(command.Get("contextWindowTier"));
    }

    [Fact]
    public async Task BlankChatDefaultRefreshPreservesAllExplicitChoicesAndDrafts()
    {
        var sink = new RecordingSink();
        var chat = new MobileChatViewModel(sink);
        chat.ApplyCatalogs(NewChatDefaultSettings());
        chat.Reset(Guid.Empty, "New chat");
        var projectId = Guid.NewGuid().ToString();
        var agentId = Guid.NewGuid().ToString();
        chat.Model = "model-b";
        chat.Quality = "Low";
        chat.ContextWindowTier = "Default";
        chat.ProjectValue = projectId;
        chat.AgentValue = agentId;
        chat.SkillChips.Add(new StrataComposerChip("Documents", "✦"));
        chat.McpChips.Add(new StrataComposerChip("Files", "⚙"));
        chat.Attachments.Add(new PendingAttachment("notes.txt", @"C:\uploads\notes.txt"));
        chat.PromptText = "Keep my choices";

        chat.ApplyCatalogs(NewChatDefaultSettings());

        Assert.Equal("model-b", chat.Model);
        Assert.Equal("Low", chat.Quality);
        Assert.Equal("Default", chat.ContextWindowTier);
        Assert.Equal("Keep my choices", chat.PromptText);
        Assert.Single(chat.Attachments);
        await chat.SendCommand.ExecuteAsync(null);

        var command = Assert.Single(sink.Commands);
        Assert.Equal("model-b", command.Get("model"));
        Assert.Equal("Low", command.Get("quality"));
        Assert.Equal("Default", command.Get("contextWindowTier"));
        Assert.Equal(projectId, command.Get("projectId"));
        Assert.Equal(agentId, command.Get("agentId"));
        Assert.Equal(["Documents"], Assert.IsType<string[]>(command.GetList("addSkills")));
        Assert.Equal(["Files"], Assert.IsType<string[]>(command.GetList("addMcps")));
        Assert.Contains(@"C:\uploads\notes.txt", command.Get("message"));
    }

    [Fact]
    public async Task BlankFirstSendFreezesDisplayedDefaultsUntilDesktopAcceptance()
    {
        var sink = new ControllableSink();
        var chat = new MobileChatViewModel(sink);
        chat.ChatCreated += (id, generation) => chat.TryAdoptCreatedChat(id, generation);
        chat.ApplyCatalogs(NewChatDefaultSettings());
        chat.Reset(Guid.Empty, "New chat");
        chat.PromptText = "First message";

        var send = chat.SendCommand.ExecuteAsync(null);
        var command = await sink.CommandStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(Guid.Empty, chat.ChatId);
        Assert.True(command.GetBool("newChat"));
        Assert.Null(command.Get("chatId"));
        Assert.Equal("model-a", command.Get("model"));
        Assert.Equal("Max", command.Get("quality"));
        Assert.Equal("Long", command.Get("contextWindowTier"));

        var changedDefaults = NewChatDefaultSettings();
        changedDefaults.PreferredModel = "model-b";
        changedDefaults.ModelDefaults[0].Quality = "Low";
        changedDefaults.ModelDefaults[0].ContextWindowTier = "Default";
        chat.ApplyCatalogs(changedDefaults);
        chat.PromptText = "My next draft";

        Assert.Equal("model-a", chat.Model);
        Assert.Equal("Max", chat.Quality);
        Assert.Equal("Long", chat.ContextWindowTier);
        var createdId = Guid.NewGuid();
        sink.CommandResult.SetResult(new RemoteCommandResult { Ok = true, ChatId = createdId });
        await send;

        Assert.Equal(createdId, chat.ChatId);
        Assert.Equal("My next draft", chat.PromptText);
        Assert.False(chat.HasPendingConfiguration);
    }

    [Fact]
    public async Task BlankFirstSendKeepsANewerModelSelectionAndItsDefaults()
    {
        var sink = new SequencedCommandSink(commandCount: 2);
        var chat = new MobileChatViewModel(sink);
        chat.ChatCreated += (id, generation) => chat.TryAdoptCreatedChat(id, generation);
        chat.ApplyCatalogs(NewChatDefaultSettings());
        chat.Reset(Guid.Empty, "New chat");
        chat.PromptText = "First message";
        var send = chat.SendCommand.ExecuteAsync(null);
        var first = await sink.WaitForCommandAsync(0);

        chat.Model = "model-b";
        chat.PromptText = "Next draft";
        Assert.Equal("Medium", chat.Quality);
        Assert.Equal("model-a", first.Get("model"));
        Assert.Equal("Max", first.Get("quality"));

        var createdId = Guid.NewGuid();
        sink.Complete(0, new RemoteCommandResult { Ok = true, ChatId = createdId });
        await send;
        var configure = await sink.WaitForCommandAsync(1);
        Assert.Equal(RemoteProtocol.Actions.ConfigureChat, configure.Action);
        Assert.Equal(createdId.ToString(), configure.Get("chatId"));
        Assert.Equal("model-b", configure.Get("model"));
        Assert.Equal("Medium", configure.Get("quality"));
        Assert.Equal("Long", configure.Get("contextWindowTier"));
        sink.Complete(1, new RemoteCommandResult { Ok = true });
        await chat.FlushPendingConfigurationAsync();

        Assert.Equal("Next draft", chat.PromptText);
        Assert.Equal("model-b", chat.Model);
        Assert.Equal("Medium", chat.Quality);
        Assert.False(chat.HasPendingConfiguration);
    }

    [Fact]
    public void HostResetClearsModelCatalogsAndEffectiveDefaults()
    {
        var chat = new MobileChatViewModel(new RecordingSink());
        chat.ApplyCatalogs(NewChatDefaultSettings());
        chat.ResetHostState();

        Assert.Null(chat.Model);
        Assert.Null(chat.Quality);
        Assert.Null(chat.ContextWindowTier);
        Assert.Empty(chat.AvailableModels);
        Assert.Empty(chat.QualityLevels);
        Assert.Empty(chat.ContextWindowTiers);
        Assert.False(chat.HasPendingConfiguration);

        var otherHost = NewChatDefaultSettings();
        otherHost.PreferredModel = "model-b";
        chat.ApplyCatalogs(otherHost);
        Assert.Equal("model-b", chat.Model);
        Assert.Equal("Medium", chat.Quality);
    }

    [Fact]
    public void OlderDesktopDefaultsRemainUnknownRatherThanGuessingAnOption()
    {
        var chat = new MobileChatViewModel(new RecordingSink());
        var settings = NewChatDefaultSettings();
        settings.ModelDefaults.Clear();
        settings.ReasoningEffort = "max";
        chat.ApplyCatalogs(settings);
        chat.Reset(Guid.Empty, "New chat");

        Assert.Null(chat.Quality);
        Assert.Null(chat.ContextWindowTier);
        Assert.Equal("Set by desktop", chat.EffortLabel);
        Assert.Equal("Set by desktop", chat.ContextWindowLabel);
        Assert.DoesNotContain(chat.QualityOptions, option => option.IsSelected);
        Assert.DoesNotContain(chat.ContextTierOptions, option => option.IsSelected);
    }

    private static RemoteSettings NewChatDefaultSettings() => new()
    {
        PreferredModel = "model-a",
        AvailableModels = ["model-a", "model-b", "auto"],
        ModelReasoningEfforts = ["model-a=Low,Medium,High,Max", "model-b=Low,Medium"],
        ModelContextWindowTiers = ["model-a=Default,Long", "model-b=Default,Long"],
        ModelDefaults =
        [
            new() { Model = "model-a", Quality = "Max", ContextWindowTier = "Long" },
            new() { Model = "model-b", Quality = "Medium", ContextWindowTier = "Long" },
            new() { Model = "auto" }
        ]
    };

    [Fact]
    public void HostResetClearsDraftsAttachmentsAndPendingConfiguration()
    {
        var chat = new MobileChatViewModel(new ImmediateSink());
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "PC A chat");
        chat.PromptText = "secret draft from PC A";
        chat.Attachments.Add(new PendingAttachment("secret.txt", @"C:\pc-a\secret.txt"));
        chat.Model = "gpt-5.6-sol";
        chat.Reset(Guid.NewGuid(), "Another chat");
        chat.Reset(chatId, "PC A chat");
        Assert.Equal("secret draft from PC A", chat.PromptText);

        chat.ResetHostState();
        chat.Reset(chatId, "Same id on PC B");

        Assert.Equal("", chat.PromptText);
        Assert.Empty(chat.Attachments);
        Assert.False(chat.HasPendingConfiguration);
    }

    [Fact]
    public async Task HostResetDiscardsLateFailedSendFromPreviousPc()
    {
        var sink = new ControllableSink();
        var chat = new MobileChatViewModel(sink);
        var collidingChatId = Guid.NewGuid();
        chat.Reset(collidingChatId, "PC A chat");
        chat.PromptText = "PC A secret draft";

        var send = chat.SendCommand.ExecuteAsync(null);
        await sink.CommandStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        chat.ResetHostState();
        chat.Reset(collidingChatId, "PC B chat");
        chat.PromptText = "PC B draft";

        sink.CommandResult.SetResult(new RemoteCommandResult
        {
            Ok = false,
            Error = "late PC A failure"
        });
        await send;

        Assert.Equal("PC B draft", chat.PromptText);
        Assert.Null(chat.ErrorText);
        Assert.Empty(chat.Attachments);
        Assert.False(chat.IsBusy);
    }

    [Fact]
    public async Task HostResetDiscardsLateUploadFromPreviousPc()
    {
        var sink = new ControllableSink();
        var chat = new MobileChatViewModel(sink);
        var collidingChatId = Guid.NewGuid();
        chat.Reset(collidingChatId, "PC A chat");

        var upload = chat.AttachFileAsync("pc-a-secret.txt", new byte[] { 1, 2, 3 });
        await sink.UploadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        chat.ResetHostState();
        chat.Reset(collidingChatId, "PC B chat");
        chat.PromptText = "PC B draft";

        sink.UploadResult.SetResult(new RemoteUploadResponse
        {
            Ok = true,
            FileName = "pc-a-secret.txt",
            Path = @"C:\pc-a\pc-a-secret.txt"
        });
        await upload;

        Assert.Equal("PC B draft", chat.PromptText);
        Assert.Null(chat.ErrorText);
        Assert.Empty(chat.Attachments);
        Assert.False(chat.IsUploading);
    }

    [Fact]
    public void LibraryHostResetClosesEditorAndRowActions()
    {
        var library = new LibraryViewModel(new ImmediateSink());
        library.BeginCreateCommand.Execute(null);
        library.EditName = "PC A project";
        var entry = new LibraryEntryViewModel
        {
            Section = LibrarySection.Projects,
            Identifier = Guid.NewGuid().ToString(),
            Name = "PC A"
        };
        library.OpenRowActionsCommand.Execute(entry);

        library.ResetHostState();

        Assert.False(library.IsEditing);
        Assert.False(library.IsRowActionsOpen);
        Assert.Null(library.ActionEntry);
        Assert.Equal("", library.EditName);
        Assert.Empty(library.Entries);
    }

    [Fact]
    public async Task DuplicateComposerLabelsSendStableProjectAndLumiValues()
    {
        var sink = new RecordingSink();
        var chat = new MobileChatViewModel(sink);
        var projectId = Guid.NewGuid();
        var agentId = Guid.NewGuid();
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "Chat");
        chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = chatId,
            Revision = 1,
            TotalRawMessageCount = 1,
            Status = new RemoteChatStatus { ChatId = chatId }
        });
        chat.ApplyLibraryCatalogs(new RemoteLibrary
        {
            Projects =
            [
                new RemoteProject { Id = Guid.NewGuid(), Name = "Duplicate" },
                new RemoteProject { Id = projectId, Name = "Duplicate" }
            ],
            Lumis =
            [
                new RemoteLumi { Id = Guid.NewGuid(), Name = "Duplicate Lumi" },
                new RemoteLumi { Id = agentId, Name = "Duplicate Lumi" }
            ]
        });

        chat.ProjectValue = projectId.ToString();
        chat.ProjectName = "Duplicate";
        await WaitForCommandAsync(sink, "projectId");
        Assert.Equal(projectId.ToString(), sink.LastCommand!.Get("projectId"));
        Assert.Null(sink.LastCommand.Get("project"));

        chat.AgentValue = agentId.ToString();
        chat.AgentName = "Duplicate Lumi";
        await WaitForCommandAsync(sink, "agentId");
        Assert.Equal(agentId.ToString(), sink.LastCommand!.Get("agentId"));
        Assert.Null(sink.LastCommand.Get("agent"));
    }

    [Fact]
    public async Task SwitchingChatsWhileSendIsInFlight_DoesNotMutateTheNewChat()
    {
        var sink = new ControllableSink();
        var chat = new MobileChatViewModel(sink);
        var originChatId = Guid.NewGuid();
        var nextChatId = Guid.NewGuid();

        chat.Reset(originChatId, "Origin");
        chat.PromptText = "send from origin";
        var send = chat.SendCommand.ExecuteAsync(null);
        await sink.CommandStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(chat.IsBusy);
        Assert.NotEmpty(chat.Turns);

        chat.Reset(nextChatId, "Next");
        chat.PromptText = "draft for next";

        sink.CommandResult.SetResult(new RemoteCommandResult
        {
            Ok = false,
            Error = "origin failed"
        });
        await send;

        Assert.Equal(nextChatId, chat.ChatId);
        Assert.Equal("draft for next", chat.PromptText);
        Assert.Null(chat.ErrorText);
        Assert.Empty(chat.Turns);
        Assert.False(chat.IsBusy);

        chat.Reset(originChatId, "Origin");
        Assert.Equal("send from origin", chat.PromptText);
        Assert.Equal("origin failed", chat.ErrorText);
    }

    [Fact]
    public async Task ExistingChatSendRaisesImmediateDrawerPromotion()
    {
        var sink = new ControllableSink();
        var chatId = Guid.NewGuid();
        var chat = new MobileChatViewModel(sink);
        Guid promotedId = Guid.Empty;
        string? promotedPreview = null;
        chat.ChatActivitySubmitted += (id, preview) =>
        {
            promotedId = id;
            promotedPreview = preview;
        };
        chat.Reset(chatId, "Existing");
        chat.PromptText = "move this chat to the top";

        var send = chat.SendCommand.ExecuteAsync(null);
        await sink.CommandStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(chatId, promotedId);
        Assert.Equal("move this chat to the top", promotedPreview);
        sink.CommandResult.SetResult(new RemoteCommandResult { Ok = true, ChatId = chatId });
        await send;
    }

    [Fact]
    public async Task FailedExistingChatSendRequestsDrawerReconciliation()
    {
        var sink = new ControllableSink();
        var chatId = Guid.NewGuid();
        var chat = new MobileChatViewModel(sink);
        Guid failedChatId = Guid.Empty;
        chat.ChatActivitySubmissionFailed += id => failedChatId = id;
        chat.Reset(chatId, "Existing");
        chat.PromptText = "this will fail";

        var send = chat.SendCommand.ExecuteAsync(null);
        await sink.CommandStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        sink.CommandResult.SetResult(new RemoteCommandResult
        {
            Ok = false,
            Error = "Rejected"
        });
        await send;

        Assert.Equal(chatId, failedChatId);
    }

    [Fact]
    public async Task NavigatingAwayAndBackToTheSameChat_MergesOldFailureWithoutOverwritingNewDraft()
    {
        var sink = new ControllableSink();
        var chat = new MobileChatViewModel(sink);
        var originChatId = Guid.NewGuid();

        chat.Reset(originChatId, "Origin");
        chat.PromptText = "old send";
        var send = chat.SendCommand.ExecuteAsync(null);
        await sink.CommandStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        chat.Reset(Guid.NewGuid(), "Other");
        chat.Reset(originChatId, "Origin");
        chat.PromptText = "new draft after returning";

        sink.CommandResult.SetResult(new RemoteCommandResult
        {
            Ok = false,
            Error = "old send failed"
        });
        await send;

        Assert.Equal(originChatId, chat.ChatId);
        Assert.Equal("new draft after returning", chat.PromptText);
        Assert.Equal("old send failed", chat.ErrorText);
        Assert.Empty(chat.Turns);
    }

    [Fact]
    public async Task StartingAnotherBlankChatWhileSendIsInFlight_IgnoresTheOldCreationResult()
    {
        var sink = new ControllableSink();
        var chat = new MobileChatViewModel(sink);
        var adopted = false;
        chat.ChatCreated += (chatId, generation) =>
            adopted = chat.TryAdoptCreatedChat(chatId, generation);

        chat.Reset(Guid.Empty, "First new chat");
        chat.PromptText = "create the first chat";
        var send = chat.SendCommand.ExecuteAsync(null);
        var command = await sink.CommandStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(command.GetBool("newChat"));

        chat.Reset(Guid.Empty, "Second new chat");
        chat.PromptText = "draft for the second chat";

        sink.CommandResult.SetResult(new RemoteCommandResult
        {
            Ok = true,
            ChatId = Guid.NewGuid()
        });
        await send;

        Assert.Equal(Guid.Empty, chat.ChatId);
        Assert.Equal("draft for the second chat", chat.PromptText);
        Assert.Empty(chat.Turns);
        Assert.False(adopted);
    }

    [Fact]
    public async Task DraftsAndAttachments_AreIsolatedPerChatAndFreshBlankSurfacesStartClear()
    {
        var sink = new ImmediateSink();
        var chat = new MobileChatViewModel(sink);
        var firstChatId = Guid.NewGuid();
        var secondChatId = Guid.NewGuid();

        chat.Reset(firstChatId, "First");
        chat.PromptText = "first draft";
        await chat.AttachFileAsync("first.txt", new byte[] { 1 });

        chat.Reset(secondChatId, "Second");
        Assert.Equal("", chat.PromptText);
        Assert.Empty(chat.Attachments);

        chat.PromptText = "second draft";
        await chat.AttachFileAsync("second.txt", new byte[] { 2 });

        chat.Reset(firstChatId, "First");
        Assert.Equal("first draft", chat.PromptText);
        Assert.Equal("first.txt", Assert.Single(chat.Attachments).FileName);

        chat.Reset(secondChatId, "Second");
        Assert.Equal("second draft", chat.PromptText);
        Assert.Equal("second.txt", Assert.Single(chat.Attachments).FileName);

        chat.Reset(Guid.Empty, "New chat");
        chat.PromptText = "abandoned blank draft";
        await chat.AttachFileAsync("blank.txt", new byte[] { 3 });

        chat.Reset(Guid.Empty, "Another new chat");
        Assert.Equal("", chat.PromptText);
        Assert.Empty(chat.Attachments);
    }

    [Fact]
    public async Task FileSuggestionsUseExplicitChatAndSelectionStagesExistingPcFile()
    {
        var chatId = Guid.NewGuid();
        var path = @"C:\repo\src\Lumi\Views\ChatView.axaml";
        var sink = new FileSuggestionSink(new RemoteFileSuggestions
        {
            Items =
            [
                new RemoteChip
                {
                    Name = "ChatView.axaml",
                    Glyph = "📄",
                    Description = "src/Lumi/Views",
                    Value = path
                }
            ]
        });
        var chat = new MobileChatViewModel(sink);
        chat.Reset(chatId, "Existing");

        await chat.SearchFilesCommand.ExecuteAsync("chat");

        Assert.Equal(chatId, sink.ChatId);
        Assert.Null(sink.ProjectId);
        Assert.Equal("chat", sink.Query);
        var suggestion = Assert.Single(chat.AvailableFiles);
        Assert.Equal("ChatView.axaml", suggestion.Name);
        Assert.Equal(path, suggestion.Value);

        chat.SelectFileCommand.Execute(path);

        Assert.Equal(
            new PendingAttachment("ChatView.axaml", path),
            Assert.Single(chat.Attachments));
        Assert.Empty(chat.AvailableFiles);
    }

    [Theory]
    [InlineData(@"C:\repo\src\Lumi\Views\ChatView.axaml", "ChatView.axaml")]
    [InlineData("/repo/src/Lumi/Views/ChatView.axaml", "ChatView.axaml")]
    public void RemoteFileNamesUseBothDesktopPathSeparators(string path, string expected)
    {
        Assert.Equal(expected, MobileChatViewModel.FileNameFromRemotePath(path));
    }

    [Fact]
    public async Task FileSuggestionSearchAllowsNewQueryToSupersedeInFlightRequest()
    {
        var sink = new DeferredFileSuggestionSink();
        var chat = new MobileChatViewModel(sink);
        chat.Reset(Guid.NewGuid(), "Existing");

        var first = chat.SearchFilesCommand.ExecuteAsync("");
        await sink.WaitForQueryAsync("");
        var second = chat.SearchFilesCommand.ExecuteAsync("chat");
        await sink.WaitForQueryAsync("chat");

        sink.Complete("chat", new RemoteFileSuggestions
        {
            Items = [new RemoteChip { Name = "ChatView.axaml", Value = "chat-path" }]
        });
        await second;
        sink.Complete("", new RemoteFileSuggestions
        {
            Items = [new RemoteChip { Name = "README.md", Value = "readme-path" }]
        });
        await first;

        var suggestion = Assert.Single(chat.AvailableFiles);
        Assert.Equal("ChatView.axaml", suggestion.Name);
    }

    [Fact]
    public async Task UploadCompletingAfterAChatSwitch_DoesNotAttachToTheNewSurface()
    {
        var sink = new ControllableSink();
        var chat = new MobileChatViewModel(sink);
        var originChatId = Guid.NewGuid();

        chat.Reset(originChatId, "Origin");
        var upload = chat.AttachFileAsync("origin.txt", new byte[] { 1, 2, 3 });
        await sink.UploadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var nextChatId = Guid.NewGuid();
        chat.Reset(nextChatId, "Next");
        chat.PromptText = "next draft";

        sink.UploadResult.SetResult(new RemoteUploadResponse
        {
            Ok = true,
            FileName = "origin.txt",
            Path = @"C:\uploads\origin.txt"
        });
        await upload;

        Assert.Equal(nextChatId, chat.ChatId);
        Assert.Equal("next draft", chat.PromptText);
        Assert.Empty(chat.Attachments);
        Assert.Null(chat.ErrorText);
        Assert.False(chat.IsUploading);

        chat.Reset(originChatId, "Origin");
        Assert.Equal("origin.txt", Assert.Single(chat.Attachments).FileName);
    }

    [Fact]
    public async Task APhotoStaysWithTheDraftItWasTakenForAndHoldsOnlyThatDraftsSend()
    {
        var sink = new ControllableSink();
        var chat = new MobileChatViewModel(sink);
        var originChatId = Guid.NewGuid();
        chat.Reset(originChatId, "Origin");
        chat.PromptText = "What is this?";
        Assert.True(chat.SendCommand.CanExecute(null));

        chat.BeginPhotoCapture();
        Assert.False(chat.SendCommand.CanExecute(null));

        // Another chat opened while the camera is up keeps its own Send, and the photo still goes home.
        chat.Reset(Guid.NewGuid(), "Next");
        chat.PromptText = "next draft";
        Assert.True(chat.SendCommand.CanExecute(null));
        var upload = chat.AttachPhotoAsync("IMG_20261207_175238.jpg", new byte[] { 1, 2, 3 });
        await sink.UploadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(chat.IsUploading);
        sink.UploadResult.SetResult(new RemoteUploadResponse
        {
            Ok = true,
            FileName = "IMG_20261207_175238.jpg",
            Path = @"C:\uploads\IMG_20261207_175238.jpg"
        });
        await upload;
        Assert.Empty(chat.Attachments);

        chat.Reset(originChatId, "Origin");
        Assert.Equal("IMG_20261207_175238.jpg", Assert.Single(chat.Attachments).FileName);
        Assert.False(chat.SendCommand.CanExecute(null));
        chat.EndPhotoCapture();
        Assert.True(chat.SendCommand.CanExecute(null));
    }

    [Fact]
    public async Task APhotoTakenBeforeAnotherPcWasPairedIsDropped()
    {
        var sink = new ControllableSink();
        var chat = new MobileChatViewModel(sink);
        chat.Reset(Guid.NewGuid(), "PC A chat");
        chat.BeginPhotoCapture();

        chat.ResetHostState();
        chat.Reset(Guid.NewGuid(), "PC B chat");
        chat.PromptText = "PC B draft";
        Assert.True(chat.SendCommand.CanExecute(null));
        await chat.AttachPhotoAsync("IMG_20261207_175238.jpg", new byte[] { 1, 2, 3 });
        chat.EndPhotoCapture();

        Assert.False(sink.UploadStarted.Task.IsCompleted, "PC B never receives PC A's photo.");
        Assert.Empty(chat.Attachments);
        Assert.Null(chat.ErrorText);
    }

    [Fact]
    public async Task UpdateSafetyKeepsUploadsUnsafeAcrossChatSwitchesUntilTheirAttachmentIsCleared()
    {
        var sink = new ControllableSink();
        var chat = new MobileChatViewModel(sink);
        var original = Guid.NewGuid();
        var safetySignals = 0;
        chat.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(chat.HasUnsentWork))
                safetySignals++;
        };
        chat.Reset(original, "Original");
        var upload = chat.AttachFileAsync("notes.txt", new byte[] { 1, 2, 3 });
        await sink.UploadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        chat.Reset(Guid.NewGuid(), "Other chat");
        Assert.False(chat.IsUploading);
        Assert.True(chat.HasUnsentWork);
        sink.UploadResult.SetResult(new RemoteUploadResponse
        {
            Ok = true, FileName = "notes.txt", Path = @"C:\uploads\notes.txt"
        });
        await upload;
        Assert.True(chat.HasUnsentWork);
        Assert.Empty(chat.Attachments);
        chat.Reset(original, "Original");
        chat.RemoveAttachmentCommand.Execute(Assert.Single(chat.Attachments));
        Assert.False(chat.HasUnsentWork);
        Assert.True(safetySignals >= 4);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdateSafetyTracksAnExplicitSendUntilFailureRestoresItsDraft(bool queue)
    {
        var sink = new ControllableSink();
        var chat = new MobileChatViewModel(sink);
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "Existing chat");
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsBusy = true, SupportsQueuedSends = true });
        chat.PromptText = "Keep this replacement";
        chat.Attachments.Add(new PendingAttachment("notes.txt", @"C:\uploads\notes.txt"));
        var safetySignals = new List<bool>();
        chat.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(chat.HasUnsentWork))
                safetySignals.Add(chat.HasUnsentWork);
        };

        var sendCommand = queue ? chat.QueueSendCommand : chat.StopAndSendCommand;
        var send = sendCommand.ExecuteAsync(null);
        var request = await sink.CommandStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        try
        {
            Assert.Equal(queue ? RemoteProtocol.Actions.QueueMessage : RemoteProtocol.Actions.SendMessage, request.Action);
            Assert.Contains(@"C:\uploads\notes.txt", request.Get("message"));
            Assert.True(sendCommand.IsRunning);
            Assert.False(chat.SendCommand.IsRunning);
            Assert.Empty(chat.PromptText);
            Assert.Empty(chat.Attachments);
            Assert.True(chat.HasUnsentWork);
        }
        finally
        {
            sink.CommandResult.TrySetResult(new RemoteCommandResult
            {
                Ok = false, Error = "Microsoft sign-in is required."
            });
            await send;
        }

        Assert.Equal("Keep this replacement", chat.PromptText);
        Assert.Equal("notes.txt", Assert.Single(chat.Attachments).FileName);
        Assert.True(chat.HasUnsentWork);
        chat.PromptText = "";
        chat.RemoveAttachmentCommand.Execute(Assert.Single(chat.Attachments));
        Assert.False(chat.HasUnsentWork);
        Assert.False(safetySignals[^1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdateSafetyIgnoresErrorOnlyInactiveUploadsButKeepsActualDrafts(bool hasDraft)
    {
        var sink = new ControllableSink();
        var chat = new MobileChatViewModel(sink);
        var original = Guid.NewGuid();
        chat.Reset(original, "Original");
        if (hasDraft)
            chat.PromptText = "Keep my actual draft";
        var upload = chat.AttachFileAsync("notes.txt", new byte[] { 1, 2, 3 });
        await sink.UploadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        chat.Reset(Guid.NewGuid(), "Other chat");
        Assert.True(chat.HasUnsentWork);
        sink.UploadResult.SetResult(new RemoteUploadResponse
        {
            Ok = false, Error = "The upload failed."
        });
        await upload;

        Assert.Equal(hasDraft, chat.HasUnsentWork);
        chat.Reset(original, "Original");
        Assert.Equal("The upload failed.", chat.ErrorText);
        Assert.Equal(hasDraft ? "Keep my actual draft" : "", chat.PromptText);
        Assert.Equal(hasDraft, chat.HasUnsentWork);
    }

    [Fact]
    public async Task UpdateSafetyNotifiesWhenPendingConfigurationIsConfirmed()
    {
        var sink = new ControllableSink();
        var chat = new MobileChatViewModel(sink);
        var signals = new List<bool>();
        chat.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(chat.HasUnsentWork))
                signals.Add(chat.HasUnsentWork);
        };
        chat.Reset(Guid.NewGuid(), "Existing chat");
        chat.Model = "model-b";
        await sink.CommandStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(chat.HasUnsentWork);
        sink.CommandResult.SetResult(new RemoteCommandResult { Ok = true });
        await chat.FlushPendingConfigurationAsync();
        Assert.False(chat.HasUnsentWork);
        Assert.Contains(true, signals);
        Assert.False(signals[^1]);
    }

    [Fact]
    public async Task BlankChatAdoption_KeepsAnInFlightUploadOnTheSameSurface()
    {
        var sink = new ControllableSink();
        var chat = new MobileChatViewModel(sink);
        var createdChatId = Guid.NewGuid();
        chat.ChatCreated += (chatId, generation) =>
            Assert.True(chat.TryAdoptCreatedChat(chatId, generation));

        chat.Reset(Guid.Empty, "New chat");
        var upload = chat.AttachFileAsync("after-create.txt", new byte[] { 1, 2, 3 });
        await sink.UploadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        chat.PromptText = "create this chat";
        var send = chat.SendCommand.ExecuteAsync(null);
        await sink.CommandStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        sink.CommandResult.SetResult(new RemoteCommandResult
        {
            Ok = true,
            ChatId = createdChatId
        });
        await send;

        Assert.Equal(createdChatId, chat.ChatId);
        Assert.True(chat.IsUploading);

        sink.UploadResult.SetResult(new RemoteUploadResponse
        {
            Ok = true,
            FileName = "after-create.txt",
            Path = @"C:\uploads\after-create.txt"
        });
        await upload;

        Assert.False(chat.IsUploading);
        Assert.Equal("after-create.txt", Assert.Single(chat.Attachments).FileName);
    }

    [Fact]
    public async Task FailedCreatingSendWithChatId_AdoptsCreatedChatAndRestoresItsDraft()
    {
        var sink = new ControllableSink();
        var chat = new MobileChatViewModel(sink);
        var createdChatId = Guid.NewGuid();
        chat.ChatCreated += (chatId, generation) =>
            Assert.True(chat.TryAdoptCreatedChat(chatId, generation));

        chat.Reset(Guid.Empty, "New chat");
        chat.Model = "gpt-5.6";
        chat.PromptText = "restore after creation";
        var send = chat.SendCommand.ExecuteAsync(null);
        await sink.CommandStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        sink.CommandResult.SetResult(new RemoteCommandResult
        {
            Ok = false,
            ChatId = createdChatId,
            Error = "turn failed after chat creation"
        });
        await send;

        Assert.Equal(createdChatId, chat.ChatId);
        Assert.Equal("restore after creation", chat.PromptText);
        Assert.Equal("turn failed after chat creation", chat.ErrorText);
        Assert.True(chat.HasPendingConfiguration);
    }

    [Fact]
    public async Task LateFailedCreatingSend_MapsItsDraftToTheReturnedChatId()
    {
        var sink = new ControllableSink();
        var chat = new MobileChatViewModel(sink);
        var createdChatId = Guid.NewGuid();
        var adopted = false;
        chat.ChatCreated += (chatId, generation) =>
            adopted = chat.TryAdoptCreatedChat(chatId, generation);

        chat.Reset(Guid.Empty, "First new chat");
        chat.PromptText = "first blank payload";
        var send = chat.SendCommand.ExecuteAsync(null);
        await sink.CommandStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        chat.Reset(Guid.Empty, "Second new chat");
        chat.PromptText = "second blank draft";
        sink.CommandResult.SetResult(new RemoteCommandResult
        {
            Ok = false,
            ChatId = createdChatId,
            Error = "created, but the first turn failed"
        });
        await send;

        Assert.False(adopted);
        Assert.Equal(Guid.Empty, chat.ChatId);
        Assert.Equal("second blank draft", chat.PromptText);
        Assert.Null(chat.ErrorText);

        chat.Reset(createdChatId, "Created chat");
        Assert.Equal("first blank payload", chat.PromptText);
        Assert.Equal("created, but the first turn failed", chat.ErrorText);
    }

    [Fact]
    public async Task CreatingSendCarriesAllStagedConfigurationAndAccumulatedLists()
    {
        var sink = new ControllableSink();
        var chat = new MobileChatViewModel(sink);
        chat.Reset(Guid.Empty, "New chat");
        chat.Model = "gpt-5.6";
        chat.Quality = "high";
        chat.ContextWindowTier = "Long context";
        chat.AgentName = "Researcher";
        chat.ProjectName = "Apollo";
        chat.SkillChips.Add(new StrataComposerChip("Documents", "✦"));
        chat.SkillChips.Add(new StrataComposerChip("Web", "✦"));
        chat.SkillChips.Add(new StrataComposerChip("Documents", "✦"));
        chat.McpChips.Add(new StrataComposerChip("Browser", "⚙"));
        chat.McpChips.Add(new StrataComposerChip("Files", "⚙"));
        chat.PromptText = "configured first turn";

        var send = chat.SendCommand.ExecuteAsync(null);
        var command = await sink.CommandStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal("gpt-5.6", command.Get("model"));
        Assert.Equal("high", command.Get("quality"));
        Assert.Equal("high", command.Get("reasoningEffort"));
        Assert.Equal("Long context", command.Get("contextWindowTier"));
        Assert.Equal("Researcher", command.Get("agent"));
        Assert.Equal("Apollo", command.Get("project"));
        Assert.Equal("Apollo", command.Get("projectName"));
        Assert.Equal(["Documents", "Web"], Assert.IsType<string[]>(command.GetList("addSkills")));
        Assert.Equal(["Browser", "Files"], Assert.IsType<string[]>(command.GetList("addMcps")));

        sink.CommandResult.SetResult(new RemoteCommandResult { Ok = true });
        await send;
        Assert.False(chat.HasPendingConfiguration);
    }

    [Fact]
    public async Task UnchangedTimeoutRetry_ReusesTheRequestId()
    {
        var sink = new SequencedCommandSink(commandCount: 2);
        var chat = new MobileChatViewModel(sink);
        var originChatId = Guid.NewGuid();
        chat.Reset(originChatId, "Existing chat");
        await chat.AttachFileAsync("notes.txt", new byte[] { 1, 2, 3 });
        chat.PromptText = "retry exactly";

        var firstSend = chat.SendCommand.ExecuteAsync(null);
        var first = await sink.WaitForCommandAsync(0);
        chat.Reset(Guid.NewGuid(), "Other chat");
        sink.Complete(
            0,
            new RemoteCommandResult
            {
                Ok = false,
                Error = "The request timed out.",
                IsTimeout = true,
                RequestId = first.RequestId
            });
        await firstSend;

        Assert.False(string.IsNullOrWhiteSpace(first.RequestId));
        Assert.Equal("", chat.PromptText);
        Assert.Empty(chat.Attachments);

        chat.Reset(originChatId, "Existing chat");
        Assert.Equal("retry exactly", chat.PromptText);
        Assert.Equal("notes.txt", Assert.Single(chat.Attachments).FileName);

        // The server may publish busy status while the timed-out operation continues. Reusing its
        // idempotency key must still replay the exact original arguments rather than adding steer.
        chat.IsBusy = true;
        var retry = chat.SendCommand.ExecuteAsync(null);
        var second = await sink.WaitForCommandAsync(1);
        sink.Complete(1, new RemoteCommandResult { Ok = true });
        await retry;

        Assert.Equal(first.RequestId, second.RequestId);
        Assert.Null(first.GetBool("steer"));
        Assert.Null(second.GetBool("steer"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnchangedAmbiguousTransportRetry_ReusesTheRequestIdAndAction(bool queue)
    {
        var sink = new SequencedCommandSink(commandCount: 2);
        var chat = new MobileChatViewModel(sink);
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "Existing chat");
        if (queue)
            chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsBusy = true, SupportsQueuedSends = true });
        chat.PromptText = "retry exactly";

        var firstSend = (queue ? chat.QueueSendCommand : chat.SendCommand).ExecuteAsync(null);
        var first = await sink.WaitForCommandAsync(0);
        sink.Complete(
            0,
            new RemoteCommandResult
            {
                Ok = false,
                Error = "connection reset",
                IsOutcomeUnknown = true,
                RequestId = first.RequestId
            });
        await firstSend;

        var retry = chat.SendCommand.ExecuteAsync(null);
        var second = await sink.WaitForCommandAsync(1);
        sink.Complete(1, new RemoteCommandResult { Ok = true });
        await retry;

        Assert.Equal(first.RequestId, second.RequestId);
        Assert.Equal(first.Action, second.Action);
    }

    [Fact]
    public async Task SendNowUsesTheAuthoritativeMessageIdAndHidesAfterDelivery()
    {
        var sink = new ScriptedCommandSink(new RemoteCommandResult { Ok = true }, new RemoteCommandResult { Ok = true });
        var chatId = Guid.NewGuid();
        var messageId = Guid.NewGuid().ToString("N");
        var chat = new MobileChatViewModel(sink);
        chat.Reset(chatId, "Existing chat");
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsBusy = true });
        chat.PromptText = "change direction";
        await chat.SendCommand.ExecuteAsync(null);
        var steer = Assert.Single(sink.Commands);
        var bubble = Assert.Single(Assert.Single(chat.Turns).Items.OfType<UserTurnItemViewModel>());
        Assert.False(bubble.CanSendNow);

        ApplySteer(revision: 1, "Steering", canSendNow: true);
        Assert.Same(bubble, Assert.Single(Assert.Single(chat.Turns).Items.OfType<UserTurnItemViewModel>()));
        Assert.True(bubble.CanSendNow);
        Assert.Equal(messageId, bubble.Id);

        await chat.SendSteeredNowCommand.ExecuteAsync(bubble);
        var sendNow = sink.Commands.Last();
        Assert.Equal(RemoteProtocol.Actions.SendSteeredNow, sendNow.Action);
        Assert.Equal(chatId.ToString(), sendNow.Get("chatId"));
        Assert.Equal(messageId, sendNow.Get("messageId"));
        Assert.Null(sendNow.Get("message"));
        Assert.False(bubble.CanSendNow);

        ApplySteer(revision: 2, "Steered", canSendNow: false);
        Assert.False(bubble.CanSendNow);
        Assert.Same(bubble, Assert.Single(Assert.Single(chat.Turns).Items.OfType<UserTurnItemViewModel>()));

        void ApplySteer(long revision, string state, bool canSendNow) => chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = chatId,
            Revision = revision,
            TotalRawMessageCount = 1,
            Status = new RemoteChatStatus { ChatId = chatId, IsBusy = true },
            Turns = [new()
            {
                Id = "confirmed-turn",
                Items = [new()
                {
                    Id = messageId,
                    Kind = RemoteProtocol.ItemKinds.User,
                    Text = "change direction",
                    RequestId = steer.RequestId,
                    SteerState = state,
                    CanSendNow = canSendNow
                }]
            }]
        });
    }

    [Fact]
    public async Task PendingSteerIsTakenBackOnlyWhenThePcOffersIt_AndEditTakesItBackInOneStep()
    {
        var sink = new ScriptedCommandSink(
            new RemoteCommandResult { Ok = true },
            new RemoteCommandResult { Ok = true, Text = "use tea" });
        var chatId = Guid.NewGuid();
        var messageId = Guid.NewGuid().ToString("N");
        var chat = new MobileChatViewModel(sink);
        chat.Reset(chatId, "Existing chat");
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsBusy = true });

        // A PC from before these actions, or one not showing the chat, doesn't offer them.
        await chat.CancelSteeredMessageCommand.ExecuteAsync(ApplySteer(revision: 1, canWithdraw: false));
        Assert.Empty(sink.Commands);

        var bubble = ApplySteer(revision: 2, canWithdraw: true);
        await chat.CancelSteeredMessageCommand.ExecuteAsync(bubble);
        var cancel = Assert.Single(sink.Commands);
        Assert.Equal(RemoteProtocol.Actions.RemoveSteeredMessage, cancel.Action);
        Assert.Equal(chatId.ToString(), cancel.Get("chatId"));
        Assert.Equal(messageId, cancel.Get("messageId"));
        Assert.False(bubble.CanWithdraw);
        Assert.False(bubble.CanSendNow);

        // A message the phone's composer can't take back whole (say, with files) keeps Edit on the PC.
        await chat.EditSteeredMessageCommand.ExecuteAsync(ApplySteer(revision: 3, canWithdraw: true, canEdit: false));
        Assert.Single(sink.Commands);

        // Edit has the PC take the message back and hand it over in one step, never through the PC's queue,
        // where the reply ending could send it unchanged.
        chat.PromptText = "and more";
        var edited = ApplySteer(revision: 4, canWithdraw: true);
        await chat.EditSteeredMessageCommand.ExecuteAsync(edited);

        Assert.Equal(
            [RemoteProtocol.Actions.RemoveSteeredMessage, RemoteProtocol.Actions.EditSteeredMessage],
            sink.Commands.Select(command => command.Action));
        Assert.Equal(messageId, sink.Commands[1].Get("messageId"));
        Assert.Equal("use tea\n\nand more", chat.PromptText);
        Assert.Empty(chat.QueuedMessages);
        Assert.False(edited.CanEditSteer);
        Assert.False(edited.CanWithdraw);

        UserTurnItemViewModel ApplySteer(long revision, bool canWithdraw, bool canEdit = true)
            => ApplyPendingSteer(chat, chatId, messageId, revision, canWithdraw, canEdit);
    }

    [Fact]
    public async Task APendingSteersOwnButtons_AskThePcForWhatTheyShow_Once()
    {
        var sink = new SequencedCommandSink(3);
        var chatId = Guid.NewGuid();
        var ids = new[] { Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N") };
        var chat = new MobileChatViewModel(sink);
        chat.Reset(chatId, "Existing chat");
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsBusy = true });
        var asked = new List<RemoteCommand>();

        // The shared message template binds the message's own commands: each asks the PC for its action, for that
        // message, and a second tap while the PC answers asks nothing more.
        var queued = ApplyPendingSteer(chat, chatId, ids[0], revision: 1, canWithdraw: true, canEdit: true);
        queued.QueueSteerCommand!.Execute(null);
        queued.QueueSteerCommand.Execute(null);
        asked.Add(await sink.WaitForCommandAsync(0));
        await Task.Delay(50);
        Assert.False(sink.HasStarted(1));
        sink.Complete(0, new RemoteCommandResult { Ok = true });
        await chat.QueueSteeredMessageCommand.ExecutionTask!;

        ApplyPendingSteer(chat, chatId, ids[1], revision: 2, canWithdraw: true, canEdit: true).CancelSteerCommand!.Execute(null);
        asked.Add(await sink.WaitForCommandAsync(1));
        sink.Complete(1, new RemoteCommandResult { Ok = true });
        await chat.CancelSteeredMessageCommand.ExecutionTask!;
        ApplyPendingSteer(chat, chatId, ids[2], revision: 3, canWithdraw: true, canEdit: true).EditSteerCommand!.Execute(null);
        asked.Add(await sink.WaitForCommandAsync(2));
        sink.Complete(2, new RemoteCommandResult { Ok = true, Text = "use tea" });
        await chat.EditSteeredMessageCommand.ExecutionTask!;

        Assert.Equal(
            [RemoteProtocol.Actions.QueueSteeredMessage, RemoteProtocol.Actions.RemoveSteeredMessage, RemoteProtocol.Actions.EditSteeredMessage],
            asked.Select(command => command.Action));
        Assert.Equal(ids, asked.Select(command => command.Get("messageId") ?? ""));
        Assert.Null(chat.ErrorText);
        Assert.Equal("use tea", chat.PromptText);
    }

    [Fact]
    public async Task SteerEditWhoseAnswerWasLost_AsksAgainUnderTheSameRequestOnceThePcIsHeardFrom()
    {
        var chatId = Guid.NewGuid();
        var sink = new ScriptedCommandSink(
            new RemoteCommandResult { Ok = false, Error = "connection reset", IsOutcomeUnknown = true },
            // Asking again meets a tunnel that wants a sign-in: that never reached the PC, so it settles nothing.
            new RemoteCommandResult { Ok = false, Error = "Sign in again" },
            new RemoteCommandResult { Ok = true, ChatId = chatId, Text = "use tea" });
        var chat = new MobileChatViewModel(sink);
        chat.Reset(chatId, "Existing chat");
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsBusy = true });

        await chat.EditSteeredMessageCommand.ExecuteAsync(
            ApplyPendingSteer(chat, chatId, Guid.NewGuid().ToString("N"), revision: 1, canWithdraw: true, canEdit: true));
        Assert.Equal("connection reset", chat.ErrorText);
        Assert.Equal("", chat.PromptText);
        // The PC may have taken it out already, and only its answer carries the words.
        Assert.True(chat.HasUnsentWork);

        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsBusy = true });
        Assert.Equal("Sign in again", chat.ErrorText);
        Assert.NotNull(chat.CaptureSteerEdits());

        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsBusy = true });

        Assert.Equal(3, sink.Commands.Count);
        Assert.All(sink.Commands, command => Assert.Equal(RemoteProtocol.Actions.EditSteeredMessage, command.Action));
        Assert.Single(sink.Commands.Select(command => command.RequestId).Distinct());
        Assert.Equal("use tea", chat.PromptText);
        Assert.Null(chat.ErrorText);
        Assert.Null(chat.CaptureSteerEdits());
    }

    [Fact]
    public async Task SteerEditWhoseAnswerCanNoLongerCome_GivesThePhonesCopyBackUnsent_EvenAfterAReload()
    {
        var now = DateTimeOffset.UtcNow;
        var chatId = Guid.NewGuid();
        var sink = new ScriptedCommandSink(
            new RemoteCommandResult { Ok = false, Error = "connection reset", IsOutcomeUnknown = true });
        var chat = new MobileChatViewModel(sink, () => now);
        chat.Reset(chatId, "Existing chat");
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsBusy = true });
        await chat.EditSteeredMessageCommand.ExecuteAsync(
            ApplyPendingSteer(chat, chatId, Guid.NewGuid().ToString("N"), revision: 1, canWithdraw: true, canEdit: true));
        Assert.Equal("", chat.PromptText);

        // The PC may have taken the message out with that lost answer: a reload keeps the phone's copy with the request.
        var saved = Assert.Single(chat.CaptureSteerEdits()!);
        Assert.Equal("use tea", saved.Text);
        var reloaded = new MobileChatViewModel(sink, () => now);
        reloaded.Reset(chatId, "Existing chat");
        reloaded.RestoreSteerEdits([saved]);
        reloaded.PromptText = "and more";

        // The PC is heard from only once it no longer keeps that answer: the copy goes back, and nothing is sent.
        now += TimeSpan.FromMinutes(10);
        reloaded.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsBusy = true });

        Assert.Equal("use tea\n\nand more", reloaded.PromptText);
        Assert.Single(sink.Commands);
        Assert.Null(reloaded.CaptureSteerEdits());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SteerEditRefusedWhenAskedAgain_GivesThePhonesCopyBackUnsent(bool firstAnswerLost)
    {
        var chatId = Guid.NewGuid();
        var refusal = new RemoteCommandResult { Ok = false, ChatId = chatId, Error = "That message is gone" };
        var sink = firstAnswerLost
            ? new ScriptedCommandSink(
                new RemoteCommandResult { Ok = false, Error = "connection reset", IsOutcomeUnknown = true },
                // Lumi on the PC restarted since: it forgot that answer, and the message it took out is gone.
                refusal)
            : new ScriptedCommandSink(refusal);
        var chat = new MobileChatViewModel(sink);
        chat.Reset(chatId, "Existing chat");
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsBusy = true });
        chat.PromptText = "and more";

        await chat.EditSteeredMessageCommand.ExecuteAsync(
            ApplyPendingSteer(chat, chatId, Guid.NewGuid().ToString("N"), revision: 1, canWithdraw: true, canEdit: true));
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsBusy = true });

        // Refusing the first request settles it, since the PC still holds the message. Refusing it asked again says
        // nothing of what the first did, so the phone's copy comes back, and nothing is sent.
        Assert.Equal(firstAnswerLost ? "use tea\n\nand more" : "and more", chat.PromptText);
        Assert.Null(chat.CaptureSteerEdits());
        Assert.Equal(firstAnswerLost ? 2 : 1, sink.Commands.Count);
        Assert.All(sink.Commands, command => Assert.Equal(RemoteProtocol.Actions.EditSteeredMessage, command.Action));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SteerEditTextForAChatThatIsntOpen_WaitsInThatChatsDraft(bool pcAnswers)
    {
        var now = DateTimeOffset.UtcNow;
        var chatId = Guid.NewGuid();
        var otherChatId = Guid.NewGuid();
        var lost = new RemoteCommandResult { Ok = false, Error = "connection reset", IsOutcomeUnknown = true };
        var sink = pcAnswers
            ? new ScriptedCommandSink(lost, new RemoteCommandResult { Ok = true, ChatId = chatId, Text = "use tea" })
            : new ScriptedCommandSink(lost);
        var chat = new MobileChatViewModel(sink, () => now);
        chat.Reset(chatId, "Existing chat");
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsBusy = true });
        await chat.EditSteeredMessageCommand.ExecuteAsync(
            ApplyPendingSteer(chat, chatId, Guid.NewGuid().ToString("N"), revision: 1, canWithdraw: true, canEdit: true));

        // In another chat, the PC answers, or is heard from only once it can no longer answer.
        chat.Reset(otherChatId, "Other chat");
        if (!pcAnswers)
            now += TimeSpan.FromMinutes(10);
        chat.ApplyStatus(new RemoteChatStatus { ChatId = otherChatId, IsBusy = true });

        // The text waits in its own chat's draft, which the app keeps with the others across a reload, so the Edit is done.
        Assert.Equal("", chat.PromptText);
        Assert.Null(chat.CaptureSteerEdits());
        var parked = Assert.Single(chat.CaptureParkedDrafts());
        Assert.Equal((chatId, "use tea"), (parked.ChatId, parked.Text));

        // Opening that chat shows the text once.
        chat.Reset(chatId, "Existing chat");
        Assert.Equal("use tea", chat.PromptText);
        Assert.Equal(pcAnswers ? 2 : 1, sink.Commands.Count);
        Assert.All(sink.Commands, command => Assert.Equal(RemoteProtocol.Actions.EditSteeredMessage, command.Action));
    }

    private static UserTurnItemViewModel ApplyPendingSteer(
        MobileChatViewModel chat, Guid chatId, string messageId, long revision, bool canWithdraw, bool canEdit)
    {
        chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = chatId,
            Revision = revision,
            TotalRawMessageCount = 1,
            Status = new RemoteChatStatus { ChatId = chatId, IsBusy = true },
            Turns = [new()
            {
                Id = "steer-turn",
                Items = [new()
                {
                    Id = messageId,
                    Kind = RemoteProtocol.ItemKinds.User,
                    Text = "use tea",
                    SteerState = "Steering",
                    CanSendNow = true,
                    CanWithdraw = canWithdraw,
                    CanEditSteer = canWithdraw && canEdit
                }]
            }]
        });
        return Assert.Single(Assert.Single(chat.Turns).Items.OfType<UserTurnItemViewModel>());
    }

    [Fact]
    public async Task AuthoritativeTranscriptClearsAnAmbiguousRetryThatWasAccepted()
    {
        var sink = new ScriptedCommandSink(new RemoteCommandResult
        {
            Ok = false,
            Error = "connection reset",
            IsOutcomeUnknown = true
        });
        var chatId = Guid.NewGuid();
        var chat = new MobileChatViewModel(sink);
        chat.Reset(chatId, "Existing chat");
        chat.PromptText = "accepted remotely";

        await chat.SendCommand.ExecuteAsync(null);
        Assert.Equal("accepted remotely", chat.PromptText);
        Assert.NotNull(chat.ErrorText);

        chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = chatId,
            RevisionEpoch = "server-a",
            Revision = 2,
            TotalRawMessageCount = 1,
            Turns =
            [
                new RemoteTranscriptTurn
                {
                    Id = "turn-1",
                    Items =
                    [
                        new RemoteTranscriptItem
                        {
                            Id = "user-1",
                            Kind = RemoteProtocol.ItemKinds.User,
                            Text = "accepted remotely",
                            RequestId = Assert.Single(sink.Commands).RequestId
                        }
                    ]
                }
            ],
            Status = new RemoteChatStatus { ChatId = chatId }
        });

        Assert.Equal("", chat.PromptText);
        Assert.Null(chat.ErrorText);
        Assert.Single(sink.Commands);
    }

    [Fact]
    public async Task AcceptedSendReceiptPreservesNewerComposerTextAttachmentsAndError()
    {
        var sink = new ScriptedCommandSink(new RemoteCommandResult
        {
            Error = "Socket closed", IsOutcomeUnknown = true
        });
        var chat = new MobileChatViewModel(sink);
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "Existing");
        chat.PromptText = "Sent draft";
        chat.Attachments.Add(new PendingAttachment("sent.txt", @"C:\sent.txt"));
        await chat.SendCommand.ExecuteAsync(null);

        chat.PromptText = "A newer draft";
        var newerAttachment = new PendingAttachment("new.txt", @"C:\new.txt");
        chat.Attachments.Add(newerAttachment);
        chat.ErrorText = "A newer upload failed";
        var request = Assert.Single(chat.GetPendingSendReconciliations());

        Assert.True(chat.TryReconcilePendingSend(request, AcceptedSendReceipt(chatId, request.RequestId)));
        Assert.Equal("A newer draft", chat.PromptText);
        Assert.Equal(newerAttachment, Assert.Single(chat.Attachments));
        Assert.Equal("A newer upload failed", chat.ErrorText);
        Assert.Empty(chat.GetPendingSendReconciliations());
        Assert.Single(sink.Commands);
    }

    [Fact]
    public async Task AcceptedStoredBlankSendIsMappedWithoutStealingTheNewBlankSurface()
    {
        var chat = new MobileChatViewModel(new ScriptedCommandSink(new RemoteCommandResult
        {
            Error = "Socket closed", IsOutcomeUnknown = true
        }));
        chat.ChatCreated += (id, generation) => chat.TryAdoptCreatedChat(id, generation);
        chat.Reset(Guid.Empty, "Original blank");
        chat.PromptText = "Accepted first send";
        await chat.SendCommand.ExecuteAsync(null);
        var request = Assert.Single(chat.GetPendingSendReconciliations());

        chat.Reset(Guid.Empty, "Another blank");
        chat.PromptText = "Work on another chat";
        var createdId = Guid.NewGuid();
        Assert.True(chat.TryReconcilePendingSend(request, AcceptedSendReceipt(createdId, request.RequestId)));

        Assert.Equal(Guid.Empty, chat.ChatId);
        Assert.Equal("Work on another chat", chat.PromptText);
        Assert.Null(chat.ErrorText);
        Assert.Empty(chat.GetPendingSendReconciliations());
        chat.Reset(createdId, "Accepted chat from the sidebar");
        Assert.Equal("", chat.PromptText);
        Assert.Null(chat.ErrorText);
    }

    [Fact]
    public async Task PendingSendReceiptFromPreviousHostCannotApplyAfterHostReset()
    {
        var chat = new MobileChatViewModel(new ScriptedCommandSink(new RemoteCommandResult
        {
            Error = "Socket closed", IsOutcomeUnknown = true
        }));
        chat.PromptText = "PC A send";
        await chat.SendCommand.ExecuteAsync(null);
        var oldRequest = Assert.Single(chat.GetPendingSendReconciliations());

        chat.ResetHostState();
        chat.PromptText = "PC B draft";
        Assert.False(chat.TryReconcilePendingSend(
            oldRequest, AcceptedSendReceipt(Guid.NewGuid(), oldRequest.RequestId)));
        Assert.Equal(Guid.Empty, chat.ChatId);
        Assert.Equal("PC B draft", chat.PromptText);
        Assert.Null(chat.ErrorText);
    }

    [Fact]
    public async Task AuthoritativeSendRejectionRemainsAnExplicitRetryWithoutReceiptProbing()
    {
        var sink = new ScriptedCommandSink(new RemoteCommandResult { Error = "Turn could not start" });
        var chat = new MobileChatViewModel(sink);
        chat.PromptText = "Not accepted";
        await chat.SendCommand.ExecuteAsync(null);

        Assert.Equal("Not accepted", chat.PromptText);
        Assert.Equal("Turn could not start", chat.ErrorText);
        Assert.True(chat.SendCommand.CanExecute(null));
        Assert.Empty(chat.GetPendingSendReconciliations());
        Assert.Single(sink.Commands);
    }

    private static RemoteTranscript AcceptedSendReceipt(Guid chatId, string requestId) => new()
    {
        ChatId = chatId,
        TotalRawMessageCount = 1,
        Status = new RemoteChatStatus { ChatId = chatId },
        Turns =
        [
            new()
            {
                Id = "accepted-turn",
                Items = [new() { Id = "accepted-user", Kind = RemoteProtocol.ItemKinds.User, RequestId = requestId }]
            }
        ]
    };

    [Fact]
    public async Task IdenticalHistoricalPromptDoesNotClearAnAmbiguousRetry()
    {
        var sink = new ScriptedCommandSink(new RemoteCommandResult
        {
            Ok = false,
            Error = "connection reset",
            IsOutcomeUnknown = true
        });
        var chatId = Guid.NewGuid();
        var chat = new MobileChatViewModel(sink);
        chat.Reset(chatId, "Existing chat");
        chat.PromptText = "continue";
        await chat.SendCommand.ExecuteAsync(null);

        chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = chatId,
            Revision = 2,
            TotalRawMessageCount = 1,
            Turns =
            [
                new RemoteTranscriptTurn
                {
                    Id = "old-turn",
                    Items =
                    [
                        new RemoteTranscriptItem
                        {
                            Id = "old-user",
                            Kind = RemoteProtocol.ItemKinds.User,
                            Text = "continue",
                            RequestId = "different-request"
                        }
                    ]
                }
            ],
            Status = new RemoteChatStatus { ChatId = chatId }
        });

        Assert.Equal("continue", chat.PromptText);
        Assert.NotNull(chat.ErrorText);
    }

    [Fact]
    public async Task ServerEpochChangeBlocksAnUnsafeAmbiguousReplay()
    {
        var sink = new ScriptedCommandSink(new RemoteCommandResult
        {
            Ok = false,
            Error = "connection reset",
            IsOutcomeUnknown = true
        });
        var chatId = Guid.NewGuid();
        var chat = new MobileChatViewModel(sink);
        chat.Reset(chatId, "Existing chat");
        chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = chatId,
            RevisionEpoch = "server-a",
            Revision = 1,
            Status = new RemoteChatStatus { ChatId = chatId }
        });
        chat.PromptText = "unknown outcome";
        await chat.SendCommand.ExecuteAsync(null);

        chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = chatId,
            RevisionEpoch = "server-b",
            Revision = 1,
            Status = new RemoteChatStatus { ChatId = chatId }
        });
        await chat.SendCommand.ExecuteAsync(null);

        Assert.Single(sink.Commands);
        Assert.Contains("safely replay", chat.ErrorText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExpiredAmbiguousRetryIsNotReplayedWithAnEvictedRequestId()
    {
        var now = DateTimeOffset.UtcNow;
        var sink = new ScriptedCommandSink(new RemoteCommandResult
        {
            Ok = false,
            Error = "The request timed out.",
            IsTimeout = true
        });
        var chat = new MobileChatViewModel(sink, () => now);
        chat.Reset(Guid.NewGuid(), "Existing chat");
        chat.PromptText = "unknown outcome";
        await chat.SendCommand.ExecuteAsync(null);

        now += TimeSpan.FromMinutes(10);
        await chat.SendCommand.ExecuteAsync(null);

        Assert.Single(sink.Commands);
        Assert.Contains("safely replay", chat.ErrorText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void IncompatibleDesktopHidesAtomicWorktreeSelection()
    {
        var chat = new MobileChatViewModel(new RecordingSink());
        var projectId = Guid.NewGuid();
        chat.ApplyProjectCatalog(
        [
            new RemoteProject { Id = projectId, Name = "Code", IsCodingProject = true }
        ]);
        chat.Reset(Guid.NewGuid(), "Empty");
        chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = chat.ChatId,
            Revision = 1,
            Status = new RemoteChatStatus { ChatId = chat.ChatId }
        });
        chat.ProjectValue = projectId.ToString();
        chat.ProjectName = "Code";
        Assert.True(chat.CanChooseWorktree);

        chat.ApplyRemoteProtocolVersion(3);

        Assert.False(chat.CanChooseWorktree);
        Assert.False(chat.UseWorktree);
    }

    [Fact]
    public async Task EditedTimeoutDraft_UsesANewRequestId()
    {
        var sink = new ScriptedCommandSink(
            new RemoteCommandResult
            {
                Ok = false,
                Error = "The request timed out.",
                IsTimeout = true
            },
            new RemoteCommandResult { Ok = true });
        var chat = new MobileChatViewModel(sink);
        chat.Reset(Guid.NewGuid(), "Existing chat");
        chat.PromptText = "original";

        await chat.SendCommand.ExecuteAsync(null);
        var firstRequestId = Assert.Single(sink.Commands).RequestId;

        chat.PromptText = "edited";
        await chat.SendCommand.ExecuteAsync(null);

        Assert.Equal(2, sink.Commands.Count);
        Assert.NotEqual(firstRequestId, sink.Commands[1].RequestId);
    }

    [Fact]
    public async Task RemoveAfterTimeout_SurvivesOriginalReplayAndFlushesAfterAcknowledgement()
    {
        var sink = new SequencedCommandSink(commandCount: 3);
        var chat = new MobileChatViewModel(sink);
        var createdChatId = Guid.NewGuid();
        var skill = new StrataComposerChip("Documents", "✦");
        chat.ChatCreated += (chatId, generation) =>
            Assert.True(chat.TryAdoptCreatedChat(chatId, generation));

        chat.Reset(Guid.Empty, "New chat");
        chat.SkillChips.Add(skill);
        chat.PromptText = "create with a skill";

        var firstSend = chat.SendCommand.ExecuteAsync(null);
        var first = await sink.WaitForCommandAsync(0);
        Assert.Equal(["Documents"], Assert.IsType<string[]>(first.GetList("addSkills")));

        sink.Complete(
            0,
            new RemoteCommandResult
            {
                Ok = false,
                Error = "Lumi took too long to answer.",
                IsTimeout = true,
                RequestId = first.RequestId
            });
        await firstSend;

        await chat.RemoveSkillCommand.ExecuteAsync(skill);
        Assert.Empty(chat.SkillChips);

        var retry = chat.SendCommand.ExecuteAsync(null);
        var replay = await sink.WaitForCommandAsync(1);
        Assert.Equal(first.RequestId, replay.RequestId);
        Assert.Equal(["Documents"], Assert.IsType<string[]>(replay.GetList("addSkills")));
        Assert.Null(replay.GetList("removeSkills"));

        sink.Complete(1, new RemoteCommandResult { Ok = true, ChatId = createdChatId });
        await retry;
        Assert.Equal(createdChatId, chat.ChatId);
        Assert.True(chat.HasPendingConfiguration);

        var flush = chat.FlushPendingConfigurationAsync();
        var removal = await sink.WaitForCommandAsync(2);
        Assert.Null(removal.GetList("addSkills"));
        Assert.Equal(["Documents"], Assert.IsType<string[]>(removal.GetList("removeSkills")));

        sink.Complete(2, new RemoteCommandResult { Ok = true });
        await flush;
        Assert.False(chat.HasPendingConfiguration);
    }

    [Fact]
    public async Task PendingSkillAndMcpOperations_RespectAddRemoveReAddOrder()
    {
        var sink = new ControllableSink();
        var chat = new MobileChatViewModel(sink);
        var readdedSkill = new StrataComposerChip("Readded skill", "✦");
        var removedSkill = new StrataComposerChip("Removed skill", "✦");
        var readdedMcp = new StrataComposerChip("Readded MCP", "⚙");
        var removedMcp = new StrataComposerChip("Removed MCP", "⚙");

        chat.Reset(Guid.Empty, "New chat");
        chat.SkillChips.Add(readdedSkill);
        chat.SkillChips.Add(removedSkill);
        await chat.RemoveSkillCommand.ExecuteAsync(readdedSkill);
        await chat.RemoveSkillCommand.ExecuteAsync(removedSkill);
        chat.SkillChips.Add(new StrataComposerChip(readdedSkill.Name, readdedSkill.Glyph));

        chat.McpChips.Add(readdedMcp);
        chat.McpChips.Add(removedMcp);
        await chat.RemoveMcpCommand.ExecuteAsync(readdedMcp);
        await chat.RemoveMcpCommand.ExecuteAsync(removedMcp);
        chat.McpChips.Add(new StrataComposerChip(readdedMcp.Name, readdedMcp.Glyph));

        Assert.Equal(readdedSkill.Name, Assert.Single(chat.SkillChips).Name);
        Assert.Equal(readdedMcp.Name, Assert.Single(chat.McpChips).Name);

        chat.PromptText = "ordered configuration";
        var send = chat.SendCommand.ExecuteAsync(null);
        var command = await sink.CommandStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal([readdedSkill.Name], Assert.IsType<string[]>(command.GetList("addSkills")));
        Assert.Equal([removedSkill.Name], Assert.IsType<string[]>(command.GetList("removeSkills")));
        Assert.Equal([readdedMcp.Name], Assert.IsType<string[]>(command.GetList("addMcps")));
        Assert.Equal([removedMcp.Name], Assert.IsType<string[]>(command.GetList("removeMcps")));

        sink.CommandResult.SetResult(new RemoteCommandResult { Ok = true });
        await send;
    }

    [Fact]
    public async Task BlankRemovalCommands_UpdateLocalSelectionsBeforeAServerChatExists()
    {
        var sink = new ControllableSink();
        var chat = new MobileChatViewModel(sink);
        var skill = new StrataComposerChip("Local skill", "✦");
        var mcp = new StrataComposerChip("Local MCP", "⚙");

        chat.Reset(Guid.Empty, "New chat");
        chat.AgentName = "Local agent";
        chat.ProjectName = "Local project";
        chat.SkillChips.Add(skill);
        chat.McpChips.Add(mcp);

        await chat.RemoveAgentCommand.ExecuteAsync(null);
        await chat.RemoveProjectCommand.ExecuteAsync(null);
        await chat.RemoveSkillCommand.ExecuteAsync(skill);
        await chat.RemoveMcpCommand.ExecuteAsync(mcp);

        Assert.Null(chat.AgentName);
        Assert.Null(chat.ProjectName);
        Assert.Empty(chat.SkillChips);
        Assert.Empty(chat.McpChips);
        Assert.False(sink.CommandStarted.Task.IsCompleted);

        chat.PromptText = "send the cleared configuration";
        var send = chat.SendCommand.ExecuteAsync(null);
        var command = await sink.CommandStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal("", command.Get("agent"));
        Assert.Equal("", command.Get("project"));
        Assert.Equal(["Local skill"], Assert.IsType<string[]>(command.GetList("removeSkills")));
        Assert.Equal(["Local MCP"], Assert.IsType<string[]>(command.GetList("removeMcps")));
        Assert.Null(command.GetList("addSkills"));
        Assert.Null(command.GetList("addMcps"));

        sink.CommandResult.SetResult(new RemoteCommandResult { Ok = true });
        await send;
    }

    [Fact]
    public async Task MappedCreatedChatLateFailure_MergesIntoCurrentReactivation()
    {
        var sink = new SequencedCommandSink(commandCount: 1);
        var chat = new MobileChatViewModel(sink);
        var createdChatId = Guid.NewGuid();
        var newerAttachment = new PendingAttachment("newer.txt", @"C:\uploads\newer.txt");

        chat.Model = "old-model";
        chat.PromptText = "original text";
        await chat.AttachFileAsync("original.txt", new byte[] { 1, 2, 3 });

        var send = chat.SendCommand.ExecuteAsync(null);
        await sink.WaitForCommandAsync(0);

        // A snapshot can expose and open the just-created chat before the command response returns.
        // The blank origin is already mapped, but Reset gives that same logical chat a new activation.
        chat.Model = "new-model";
        Assert.True(chat.TryAdoptCreatedChat(createdChatId, blankGeneration: 0));
        chat.Reset(createdChatId, "Created chat");
        chat.PromptText = "newer text";
        chat.Attachments.Add(newerAttachment);
        chat.IsBusy = true;

        sink.Complete(
            0,
            new RemoteCommandResult
            {
                Ok = false,
                ChatId = createdChatId,
                Error = "the creating turn failed"
            });
        await send;

        Assert.Equal(createdChatId, chat.ChatId);
        Assert.Equal("newer text", chat.PromptText);
        Assert.Equal("new-model", chat.Model);
        Assert.Equal("the creating turn failed", chat.ErrorText);
        Assert.True(chat.IsBusy);
        Assert.Contains(newerAttachment, chat.Attachments);
        Assert.Contains(
            chat.Attachments,
            attachment => attachment.FileName == "original.txt");
    }

    [Fact]
    public async Task UnknownSizeRead_StopsAtTheLimitPlusOneWithoutGrowingPastIt()
    {
        const int limit = 1024;
        await using var source = new CountingReadStream(limit + 500);

        var read = await MobileAttachmentReader.ReadBoundedAsync(source, limit);
        await using var buffer = read.Buffer;

        Assert.True(read.IsTooLarge);
        Assert.Equal(limit + 1, source.BytesRead);
        Assert.Equal(limit + 1, buffer.Length);
        Assert.Equal(0, buffer.Position);
        Assert.InRange(buffer.Capacity, 0, limit + 1);
    }

    [Fact]
    public async Task FailedSend_DoesNotOverwriteNewerTextOnTheSameSurface()
    {
        var sink = new ControllableSink();
        var chat = new MobileChatViewModel(sink);
        chat.Reset(Guid.NewGuid(), "Chat");
        chat.PromptText = "first message";

        var send = chat.SendCommand.ExecuteAsync(null);
        await sink.CommandStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        chat.PromptText = "newer draft";

        sink.CommandResult.SetResult(new RemoteCommandResult
        {
            Ok = false,
            Error = "send failed"
        });
        await send;

        Assert.Equal("newer draft", chat.PromptText);
        Assert.Equal("send failed", chat.ErrorText);
    }

    [Fact]
    public async Task RejectedClarification_ReturnsBeforeNewerTextWithItsChatReference()
    {
        var sink = new ControllableSink();
        var chat = new MobileChatViewModel(sink);
        var id = Guid.NewGuid();
        chat.Reset(id, "Existing chat");
        chat.ApplyStatus(new RemoteChatStatus { ChatId = id, IsBusy = true, IsAwaitingInput = true });
        var reference = new RemoteChatReference(Guid.NewGuid(), "#[Deployment]");
        chat.PromptText = "What about #[Deployment]?";
        chat.RestoreChatReferences([reference]);

        var send = chat.SendCommand.ExecuteAsync(null);
        var request = await sink.CommandStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(reference, Assert.Single(request.ChatReferences!));
        chat.PromptText = "Keep my next thought";
        chat.IsAwaitingInput = false;
        sink.CommandResult.SetResult(new RemoteCommandResult { Ok = false, ChatId = id, Error = "Choose another model." });
        await send;

        Assert.Equal("What about #[Deployment]?\n\nKeep my next thought", chat.PromptText);
        Assert.Equal(reference, Assert.Single(chat.CaptureChatReferences()));
        Assert.Empty(chat.Turns);
    }

    [Fact]
    public async Task RejectedQueueRequest_ReturnsAheadOfANewerDraftWithEveryFile()
    {
        var sink = new ControllableSink();
        var chat = new MobileChatViewModel(sink);
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "Existing chat");
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsBusy = true, SupportsQueuedSends = true });
        var queuedFile = new PendingAttachment("first.txt", @"C:\uploads\first.txt");
        chat.PromptText = "first";
        chat.Attachments.Add(queuedFile);
        var caretMoves = 0;
        chat.ComposerCaretToEndRequested += () => caretMoves++;

        var queue = chat.QueueSendCommand.ExecuteAsync(null);
        var request = await sink.CommandStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(RemoteProtocol.Actions.QueueMessage, request.Action);

        var newerFile = new PendingAttachment("second.txt", @"C:\uploads\second.txt");
        chat.PromptText = "second";
        chat.Attachments.Add(newerFile);
        sink.CommandResult.SetResult(new RemoteCommandResult { Ok = false, Error = "This chat is paused." });
        await queue;

        Assert.Equal("first\n\nsecond", chat.PromptText);
        Assert.Equal([newerFile, queuedFile], chat.Attachments);
        Assert.Equal("This chat is paused.", chat.ErrorText);
        Assert.Equal(1, caretMoves);
        Assert.True(chat.IsBusy);
        Assert.Empty(chat.Turns);
    }

    [Fact]
    public async Task QueuedEditWithALostAnswer_KeepsItsRowAndAsksAgainWithTheSameRequest()
    {
        const string gone = "That queued message was already sent or removed.";
        var sink = new ScriptedCommandSink(
            new RemoteCommandResult { Ok = true, Text = "ask this next" },
            new RemoteCommandResult { Error = "connection lost", IsOutcomeUnknown = true },
            // The PC took the message out, then forgot that answer (it expired, or the PC restarted).
            new RemoteCommandResult { Ok = true },
            new RemoteCommandResult { Ok = true, Text = "already on its way" },
            new RemoteCommandResult { Ok = false, Error = gone, QueuedMessageSent = true });
        var chat = new MobileChatViewModel(sink);
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "Queue");
        var (returned, sent) = (Guid.NewGuid(), Guid.NewGuid());
        ApplyQueue(returned, sent);
        var returnedRow = chat.QueuedMessages.Single(item => item.Id == returned);
        var sentRow = chat.QueuedMessages.Single(item => item.Id == sent);
        chat.PromptText = "typed meanwhile";

        // Edit copies the whole message before asking the PC to take it out. That answer never arrived,
        // so the row keeps the copy and stays, even once the PC no longer lists the message.
        await returnedRow.EditCommand.ExecuteAsync(null);
        Assert.Equal("connection lost", chat.ErrorText);
        Assert.Equal("typed meanwhile", chat.PromptText);
        ApplyQueue(sent);
        Assert.Contains(returnedRow, chat.QueuedMessages);

        // Asking again repeats that removal, and the copy comes back although the PC has no answer to repeat.
        await returnedRow.EditCommand.ExecuteAsync(null);
        Assert.Equal(
            [RemoteProtocol.Actions.GetQueuedMessage, RemoteProtocol.Actions.RemoveQueuedMessage, RemoteProtocol.Actions.RemoveQueuedMessage],
            sink.Commands.Select(command => command.Action));
        Assert.Equal(sink.Commands[1].RequestId, sink.Commands[2].RequestId);
        Assert.NotEqual(sink.Commands[0].RequestId, sink.Commands[1].RequestId);
        Assert.Equal(returned.ToString(), sink.Commands[2].Get("messageId"));
        Assert.Equal("ask this next\n\ntyped meanwhile", chat.PromptText);
        Assert.Null(chat.ErrorText);
        Assert.Same(sentRow, Assert.Single(chat.QueuedMessages));

        // A message the PC sent before it could be taken out leaves no copy in the draft.
        await sentRow.EditCommand.ExecuteAsync(null);
        Assert.Empty(chat.QueuedMessages);
        Assert.Equal(gone, chat.ErrorText);
        Assert.Equal("ask this next\n\ntyped meanwhile", chat.PromptText);

        void ApplyQueue(params Guid[] ids) => chat.ApplyStatus(new RemoteChatStatus
        {
            ChatId = chatId,
            IsBusy = true,
            SupportsQueuedSends = true,
            QueuedMessages = ids.Length > 0
                ? ids.Select(id => new RemoteQueuedMessage { Id = id, Text = $"message {id}", CanEdit = true, CanSteerNow = true }).ToList()
                : null
        });
    }

    [Fact]
    public async Task QueuedEditWithALostAnswerSurvivesChatSwitchAndRetriesOnlyInItsChat()
    {
        var sink = new SequencedCommandSink(3);
        var chat = new MobileChatViewModel(sink);
        var queuedChatId = Guid.NewGuid();
        var otherChatId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        chat.Reset(queuedChatId, "Queue");
        chat.ApplyStatus(new RemoteChatStatus
        {
            ChatId = queuedChatId,
            SupportsQueuedSends = true,
            QueuedMessages = [new RemoteQueuedMessage { Id = messageId, Text = "queued draft", CanEdit = true, CanSteerNow = true }]
        });
        var row = Assert.Single(chat.QueuedMessages);
        chat.PromptText = "newer draft";
        var file = new PendingAttachment("notes.txt", @"C:\uploads\notes.txt");
        chat.Attachments.Add(file);

        var edit = row.EditCommand.ExecuteAsync(null);
        Assert.Equal(RemoteProtocol.Actions.GetQueuedMessage, (await sink.WaitForCommandAsync(0)).Action);
        sink.Complete(0, new RemoteCommandResult { Ok = true, Text = "queued draft" });
        var original = await sink.WaitForCommandAsync(1);
        Assert.Equal(RemoteProtocol.Actions.RemoveQueuedMessage, original.Action);
        chat.Reset(otherChatId, "Other");
        chat.ApplyStatus(new RemoteChatStatus { ChatId = otherChatId, SupportsQueuedSends = true });
        sink.Complete(1, new RemoteCommandResult { Error = "connection lost", IsOutcomeUnknown = true });
        await edit;
        Assert.Empty(chat.QueuedMessages);
        Assert.Empty(chat.PromptText);

        chat.Reset(queuedChatId, "Queue");
        chat.ApplyStatus(new RemoteChatStatus { ChatId = queuedChatId, SupportsQueuedSends = true });
        Assert.Same(row, Assert.Single(chat.QueuedMessages));
        Assert.Equal("queued draft", row.Text);
        Assert.True(row.EditCommand.CanExecute(null));
        Assert.False(row.RemoveCommand.CanExecute(null));
        Assert.False(row.SteerNowCommand.CanExecute(null));

        var retry = row.EditCommand.ExecuteAsync(null);
        var repeated = await sink.WaitForCommandAsync(2);
        Assert.Equal(RemoteProtocol.Actions.RemoveQueuedMessage, repeated.Action);
        Assert.Equal(original.RequestId, repeated.RequestId);
        Assert.Equal(queuedChatId.ToString(), repeated.Get("chatId"));
        Assert.Equal(messageId.ToString(), repeated.Get("messageId"));
        chat.Reset(otherChatId, "Other");
        chat.PromptText = "unrelated draft";
        sink.Complete(2, new RemoteCommandResult { Ok = true });
        await retry;
        Assert.Equal("unrelated draft", chat.PromptText);
        Assert.Empty(chat.QueuedMessages);

        chat.Reset(queuedChatId, "Queue");
        chat.ApplyStatus(new RemoteChatStatus { ChatId = queuedChatId, SupportsQueuedSends = true });
        Assert.Empty(chat.QueuedMessages);
        Assert.Equal("queued draft\n\nnewer draft", chat.PromptText);
        Assert.Equal(file, Assert.Single(chat.Attachments));
    }

    [Fact]
    public async Task QueuedEditRetryIsClearedWhenTheConnectedPcChanges()
    {
        var sink = new ScriptedCommandSink(
            new RemoteCommandResult { Ok = true, Text = "old PC" },
            new RemoteCommandResult { Error = "connection lost", IsOutcomeUnknown = true });
        var chat = new MobileChatViewModel(sink);
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "Old PC");
        chat.ApplyStatus(new RemoteChatStatus
        {
            ChatId = chatId,
            SupportsQueuedSends = true,
            QueuedMessages = [new RemoteQueuedMessage { Id = Guid.NewGuid(), Text = "old PC", CanEdit = true }]
        });
        await Assert.Single(chat.QueuedMessages).EditCommand.ExecuteAsync(null);
        Assert.True(chat.HasUnsentWork);

        chat.ResetHostState();
        chat.Reset(chatId, "New PC");
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, SupportsQueuedSends = true });

        Assert.Empty(chat.QueuedMessages);
        Assert.False(chat.HasUnsentWork);
    }

    [Fact]
    public async Task SendTransportException_RestoresTheActiveDraftWithoutThrowing()
    {
        var chat = new MobileChatViewModel(new ThrowingCommandSink());
        chat.Reset(Guid.NewGuid(), "Chat");
        chat.PromptText = "retry me";

        var exception = await Record.ExceptionAsync(() => chat.SendCommand.ExecuteAsync(null));

        Assert.Null(exception);
        Assert.Equal("retry me", chat.PromptText);
        Assert.False(chat.IsBusy);
        Assert.NotNull(chat.ErrorText);
        Assert.Empty(chat.Turns);
    }

    [Fact]
    public async Task BlankCodingChatSendsTheSelectedWorktreeIntentAtomically()
    {
        var sink = new RecordingSink();
        var chat = new MobileChatViewModel(sink);
        var projectId = Guid.NewGuid();
        chat.ApplyProjectCatalog(
        [
            new RemoteProject
            {
                Id = projectId,
                Name = "Lumi",
                IsCodingProject = true,
                DefaultNewChatsUseWorktree = false
            }
        ]);
        chat.Reset(Guid.Empty, "New chat");
        chat.ProjectValue = projectId.ToString();
        chat.ProjectName = "Lumi";
        chat.SelectNewWorktreeCommand.Execute(null);
        chat.PromptText = "fix the build";

        await chat.SendCommand.ExecuteAsync(null);

        Assert.Equal(RemoteProtocol.Actions.SendMessage, sink.LastCommand?.Action);
        Assert.Equal("true", sink.LastCommand?.Get("newChat"));
        Assert.Equal(projectId.ToString(), sink.LastCommand?.Get("projectId"));
        Assert.Equal("true", sink.LastCommand?.Get("worktree"));
    }

    [Fact]
    public async Task StopDoesNotUnlockBlankProjectMutationWhileCreationIsUnresolved()
    {
        var sink = new ControllableSink();
        var chat = new MobileChatViewModel(sink);
        var projectId = Guid.NewGuid();
        chat.ApplyProjectCatalog(
        [
            new RemoteProject
            {
                Id = projectId,
                Name = "Lumi",
                IsCodingProject = true,
                DefaultNewChatsUseWorktree = true
            }
        ]);
        chat.Reset(Guid.Empty, "New chat");
        chat.ProjectValue = projectId.ToString();
        chat.ProjectName = "Lumi";
        chat.PromptText = "create it";

        var send = chat.SendCommand.ExecuteAsync(null);
        await sink.CommandStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await chat.StopCommand.ExecuteAsync(null);
        await chat.RemoveProjectCommand.ExecuteAsync(null);

        Assert.False(chat.CanChangeProjectSelection);
        Assert.Equal(projectId.ToString(), chat.ProjectValue);
        Assert.Equal("Lumi", chat.ProjectName);

        var createdChatId = Guid.NewGuid();
        sink.CommandResult.SetResult(new RemoteCommandResult
        {
            Ok = true,
            ChatId = createdChatId
        });
        await send;

        Assert.True(chat.TryAdoptCreatedChat(createdChatId, blankGeneration: 1));
        Assert.True(chat.CanChangeProjectSelection);
    }

    [Fact]
    public void SessionOnlyStatusShowsBackgroundActivityWithoutAssistantProgress()
    {
        var chat = new MobileChatViewModel(new RecordingSink());
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "Background");
        var notifications = new List<string?>();
        chat.PropertyChanged += (_, args) => notifications.Add(args.PropertyName);

        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsSessionActive = true });

        Assert.False(chat.IsBusy);
        Assert.False(chat.IsStreaming);
        Assert.False(chat.ShowThinking);
        Assert.True(chat.IsSessionActive);
        Assert.True(chat.HasBackgroundActivity);
        Assert.Contains(nameof(MobileChatViewModel.HasBackgroundActivity), notifications);

        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId });
        Assert.False(chat.IsSessionActive);
        Assert.False(chat.HasBackgroundActivity);
    }

    [Fact]
    public async Task ReadyBackgroundSendDoesNotRequestSteeringOrStop()
    {
        var sink = new RecordingSink();
        var chat = new MobileChatViewModel(sink);
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "Background");
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsSessionActive = true });
        chat.PromptText = "Continue while the server stays open";

        await chat.SendCommand.ExecuteAsync(null);

        Assert.Equal(RemoteProtocol.Actions.SendMessage, sink.LastCommand?.Action);
        Assert.Null(sink.LastCommand?.Get("steer"));
        Assert.Null(sink.LastCommand?.Get("stopAndSend"));
        Assert.True(chat.IsSessionActive);
    }

    [Fact]
    public void ChatAndHostResetClearBackgroundSessionActivity()
    {
        var chat = new MobileChatViewModel(new RecordingSink());
        chat.Reset(Guid.NewGuid(), "First");
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chat.ChatId, IsSessionActive = true });

        chat.Reset(Guid.NewGuid(), "Second");
        Assert.False(chat.IsSessionActive);
        Assert.False(chat.HasBackgroundActivity);

        chat.ApplyStatus(new RemoteChatStatus { ChatId = chat.ChatId, IsSessionActive = true });
        chat.ResetHostState();
        Assert.False(chat.IsSessionActive);
        Assert.False(chat.HasBackgroundActivity);
    }

    [Fact]
    public void DelayedTranscriptCannotRestoreAnAlreadyDrainedSession()
    {
        var chat = new MobileChatViewModel(new RecordingSink());
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "Background");
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsSessionActive = true });
        var requestedAt = chat.StatusVersion;
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId });

        chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = chatId,
            Revision = 1,
            Status = new RemoteChatStatus { ChatId = chatId, IsSessionActive = true }
        }, requestedAt);

        Assert.False(chat.IsSessionActive);
        Assert.False(chat.HasBackgroundActivity);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedBackgroundStopKeepsRetryControlsRegardlessOfStatusOrdering(bool statusFirst)
    {
        var sink = new SequencedCommandSink(commandCount: 2);
        var chat = new MobileChatViewModel(sink);
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "Background session");
        var active = new RemoteChatStatus { ChatId = chatId, IsSessionActive = true };
        chat.ApplyStatus(active);

        var stop = chat.StopCommand.ExecuteAsync(null);
        var first = await sink.WaitForCommandAsync(0);
        if (statusFirst)
            chat.ApplyStatus(active);
        sink.Complete(0, new RemoteCommandResult
        {
            Ok = false, ChatId = chatId, RequestId = first.RequestId,
            Error = "Copilot could not stop background task preview."
        });
        await stop;
        if (!statusFirst)
            chat.ApplyStatus(active);

        Assert.True(chat.IsSessionActive);
        Assert.True(chat.HasBackgroundActivity);
        Assert.False(chat.IsBusy);
        Assert.Contains("could not stop", chat.ErrorText);

        var retry = chat.StopCommand.ExecuteAsync(null);
        var second = await sink.WaitForCommandAsync(1);
        Assert.NotEqual(first.RequestId, second.RequestId);
        sink.Complete(1, new RemoteCommandResult { Ok = true, ChatId = chatId });
        await retry;
        Assert.False(chat.IsSessionActive);
        Assert.False(chat.HasBackgroundActivity);
    }

    [Fact]
    public async Task BackgroundStatusDoesNotCompleteAnUnacknowledgedSessionStop()
    {
        var sink = new SequencedCommandSink(commandCount: 2);
        var chat = new MobileChatViewModel(sink);
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "Background");
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsSessionActive = true });

        var firstStop = chat.StopCommand.ExecuteAsync(null);
        var first = await sink.WaitForCommandAsync(0);
        Assert.Equal(RemoteProtocol.Actions.StopGeneration, first.Action);
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsSessionActive = true });
        sink.Complete(0, new RemoteCommandResult
        {
            Error = "connection reset",
            IsOutcomeUnknown = true,
            RequestId = first.RequestId
        });
        await firstStop;

        Assert.True(chat.HasBackgroundActivity);
        var retry = chat.StopCommand.ExecuteAsync(null);
        var second = await sink.WaitForCommandAsync(1);
        Assert.Equal(first.RequestId, second.RequestId);
        sink.Complete(1, new RemoteCommandResult { Ok = true });
        await retry;

        Assert.False(chat.IsSessionActive);
        Assert.False(chat.HasBackgroundActivity);
        Assert.False(chat.IsBusy);
    }

    [Fact]
    public async Task AmbiguousStopReusesItsRequestId()
    {
        var sink = new SequencedCommandSink(commandCount: 2);
        var chat = new MobileChatViewModel(sink);
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "Running");
        chat.IsBusy = true;

        var firstStop = chat.StopCommand.ExecuteAsync(null);
        var first = await sink.WaitForCommandAsync(0);
        sink.Complete(
            0,
            new RemoteCommandResult
            {
                Ok = false,
                Error = "connection reset",
                IsOutcomeUnknown = true,
                RequestId = first.RequestId
            });
        await firstStop;

        Assert.True(chat.IsBusy);
        Assert.Equal("Stopping…", chat.StatusText);

        var retry = chat.StopCommand.ExecuteAsync(null);
        var second = await sink.WaitForCommandAsync(1);
        sink.Complete(1, new RemoteCommandResult { Ok = true });
        await retry;

        Assert.Equal(first.RequestId, second.RequestId);
        Assert.False(chat.IsBusy);
        Assert.False(chat.IsStreaming);
    }

    [Fact]
    public async Task NewSendInvalidatesAnAmbiguousStopRequestId()
    {
        var sink = new SequencedCommandSink(commandCount: 3);
        var chat = new MobileChatViewModel(sink);
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "Running");
        chat.IsBusy = true;

        var firstStop = chat.StopCommand.ExecuteAsync(null);
        var firstStopCommand = await sink.WaitForCommandAsync(0);
        sink.Complete(
            0,
            new RemoteCommandResult
            {
                Ok = false,
                Error = "connection reset",
                IsOutcomeUnknown = true,
                RequestId = firstStopCommand.RequestId
            });
        await firstStop;

        chat.PromptText = "start another turn";
        var send = chat.SendCommand.ExecuteAsync(null);
        await sink.WaitForCommandAsync(1);
        sink.Complete(1, new RemoteCommandResult { Ok = true, ChatId = chatId });
        await send;

        chat.IsBusy = true;
        var secondStop = chat.StopCommand.ExecuteAsync(null);
        var secondStopCommand = await sink.WaitForCommandAsync(2);
        sink.Complete(2, new RemoteCommandResult { Ok = true });
        await secondStop;

        Assert.NotEqual(firstStopCommand.RequestId, secondStopCommand.RequestId);
    }

    [Fact]
    public async Task LateSuccessfulStopDoesNotClearANewerTurn()
    {
        var sink = new SequencedCommandSink(commandCount: 2);
        var chat = new MobileChatViewModel(sink);
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "Running");
        chat.IsBusy = true;

        var stop = chat.StopCommand.ExecuteAsync(null);
        await sink.WaitForCommandAsync(0);

        chat.PromptText = "new turn";
        var send = chat.SendCommand.ExecuteAsync(null);
        await sink.WaitForCommandAsync(1);
        sink.Complete(1, new RemoteCommandResult { Ok = true, ChatId = chatId });
        await send;
        Assert.True(chat.IsBusy);

        sink.Complete(0, new RemoteCommandResult { Ok = true, ChatId = chatId });
        await stop;

        Assert.True(chat.IsBusy);
    }

    [Fact]
    public async Task IdleStatusCompletesAnAmbiguousStop()
    {
        var sink = new SequencedCommandSink(commandCount: 1);
        var chat = new MobileChatViewModel(sink);
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "Running");
        chat.IsBusy = true;

        var stop = chat.StopCommand.ExecuteAsync(null);
        var command = await sink.WaitForCommandAsync(0);
        sink.Complete(
            0,
            new RemoteCommandResult
            {
                Ok = false,
                Error = "connection reset",
                IsOutcomeUnknown = true,
                RequestId = command.RequestId
            });
        await stop;

        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId });

        Assert.False(chat.IsBusy);
        Assert.False(chat.IsStreaming);
        Assert.Null(chat.StatusText);
    }

    [Fact]
    public async Task IdleStatusBeforeAnAmbiguousStopResponseDoesNotRearmStopping()
    {
        var sink = new ControllableSink();
        var chat = new MobileChatViewModel(sink);
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "Running");
        chat.IsBusy = true;

        var stop = chat.StopCommand.ExecuteAsync(null);
        var command = await sink.CommandStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId });
        sink.CommandResult.SetResult(new RemoteCommandResult
        {
            Ok = false,
            Error = "connection reset",
            IsOutcomeUnknown = true,
            RequestId = command.RequestId
        });
        await stop;

        Assert.False(chat.IsBusy);
        Assert.False(chat.IsStreaming);
        Assert.Null(chat.StatusText);
    }

    /// <summary>
    /// #116: the PC stopped the reply, but a command Copilot can't stop still runs, and the success says so. The
    /// session stays active, so Stop session stays for another try, even when the PC's status arrived first.
    /// </summary>
    [Fact]
    public async Task StopThatLeavesACommandRunningKeepsStopSession()
    {
        var sink = new ControllableSink();
        var chat = new MobileChatViewModel(sink);
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "Dev server");
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsBusy = true, IsSessionActive = true });

        var stop = chat.StopCommand.ExecuteAsync(null);
        await sink.CommandStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsSessionActive = true });
        const string note = "Copilot can't stop a command it started on its own, so it keeps running.";
        sink.CommandResult.SetResult(new RemoteCommandResult
        {
            Ok = true,
            Message = "Stopped.",
            Error = note,
            ChatId = chatId
        });
        await stop;

        Assert.False(chat.IsBusy);
        Assert.False(chat.IsStreaming);
        Assert.True(chat.IsSessionActive);
        Assert.True(chat.HasBackgroundActivity);
        Assert.Equal(note, chat.ErrorText);
    }

    /// <summary>
    /// The PC stopped the reply and started the next one from its queue, whose status reached the phone before
    /// the Stop's response. That reply keeps working, and the response only adds its note. Such a status could
    /// also be the stopped reply's own, sent just before the stop, so the idle that follows still ends progress.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopResponseAfterTheNextReplysStatus_KeepsThatReplyWorking(bool leftCommandRunning)
    {
        var sink = new ControllableSink();
        var chat = new MobileChatViewModel(sink);
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "Dev server");
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsBusy = true, IsSessionActive = true });

        var stop = chat.StopCommand.ExecuteAsync(null);
        await sink.CommandStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        chat.ApplyStatus(new RemoteChatStatus
        {
            ChatId = chatId,
            IsBusy = true,
            IsStreaming = true,
            IsSessionActive = true,
            StatusText = "Writing…"
        });
        const string note = "Copilot can't stop a command it started on its own, so it keeps running.";
        sink.CommandResult.SetResult(new RemoteCommandResult
        {
            Ok = true,
            Message = "Stopped.",
            Error = leftCommandRunning ? note : null,
            ChatId = chatId
        });
        await stop;

        Assert.True(chat.IsBusy);
        Assert.True(chat.IsStreaming);
        Assert.True(chat.IsSessionActive);
        Assert.Equal("Writing…", chat.StatusText);
        Assert.Equal(leftCommandRunning ? note : null, chat.ErrorText);

        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsSessionActive = leftCommandRunning });

        Assert.False(chat.IsBusy);
        Assert.False(chat.IsStreaming);
        Assert.False(chat.ShowThinking);
        Assert.Equal(leftCommandRunning, chat.IsSessionActive);
    }

    /// <summary>
    /// The PC reported the stopped reply idle (the phone holds its progress for a first visible row) and then the
    /// reply it started next, before the Stop's response. That reply keeps its Thinking row. The idle that follows
    /// ends it rather than holding it, since the stop may have stopped that reply before it showed anything.
    /// </summary>
    [Fact]
    public async Task StopResponseAfterTheStoppedReplyWentIdle_KeepsTheNextReplysThinkingRowUntilItsIdle()
    {
        var sink = new ControllableSink();
        var chat = new MobileChatViewModel(sink);
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "Dev server");
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsBusy = true, IsSessionActive = true });

        var stop = chat.StopCommand.ExecuteAsync(null);
        await sink.CommandStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsSessionActive = true });
        chat.ApplyStatus(new RemoteChatStatus
        {
            ChatId = chatId,
            IsBusy = true,
            IsSessionActive = true,
            StatusText = "Thinking…"
        });
        const string note = "Copilot can't stop a command it started on its own, so it keeps running.";
        sink.CommandResult.SetResult(new RemoteCommandResult
        {
            Ok = true,
            Message = "Stopped.",
            Error = note,
            ChatId = chatId
        });
        await stop;

        Assert.True(chat.IsBusy);
        Assert.True(chat.ShowThinking);
        Assert.True(chat.IsSessionActive);
        Assert.Equal("Thinking…", chat.StatusText);
        Assert.Equal(note, chat.ErrorText);

        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsSessionActive = true });

        Assert.False(chat.IsBusy);
        Assert.False(chat.ShowThinking);
        Assert.True(chat.IsSessionActive);
    }

    /// <summary>
    /// A transcript refresh showed the reply the PC started next before the Stop's response, while no pushed status
    /// had come since the Stop went out. That reply keeps working, the response only adds its note, and the idle
    /// that follows ends it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopResponseAfterATranscriptShowedTheNextReply_KeepsThatReplyWorking(bool leftCommandRunning)
    {
        var sink = new ControllableSink();
        var chat = new MobileChatViewModel(sink);
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "Dev server");
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsBusy = true, IsSessionActive = true });

        var stop = chat.StopCommand.ExecuteAsync(null);
        await sink.CommandStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        chat.ApplyTranscript(
            new RemoteTranscript
            {
                ChatId = chatId,
                Revision = 1,
                Status = new RemoteChatStatus
                {
                    ChatId = chatId,
                    IsBusy = true,
                    IsStreaming = true,
                    IsSessionActive = true,
                    StatusText = "Writing…"
                }
            },
            chat.StatusVersion);
        const string note = "Copilot can't stop a command it started on its own, so it keeps running.";
        sink.CommandResult.SetResult(new RemoteCommandResult
        {
            Ok = true,
            Message = "Stopped.",
            Error = leftCommandRunning ? note : null,
            ChatId = chatId
        });
        await stop;

        Assert.True(chat.IsBusy);
        Assert.True(chat.IsStreaming);
        Assert.True(chat.IsSessionActive);
        Assert.Equal("Writing…", chat.StatusText);
        Assert.Equal(leftCommandRunning ? note : null, chat.ErrorText);

        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, IsSessionActive = leftCommandRunning });

        Assert.False(chat.IsBusy);
        Assert.False(chat.IsStreaming);
        Assert.False(chat.ShowThinking);
        Assert.Equal(leftCommandRunning, chat.IsSessionActive);
    }

    [Fact]
    public async Task StartedWorktreeChatCannotRemoveItsProject()
    {
        var sink = new RecordingSink();
        var chat = new MobileChatViewModel(sink);
        var projectId = Guid.NewGuid();
        chat.ApplyProjectCatalog(
        [
            new RemoteProject
            {
                Id = projectId,
                Name = "Lumi",
                IsCodingProject = true
            }
        ]);
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "Started");
        chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = chatId,
            Revision = 1,
            TotalRawMessageCount = 1,
            Status = new RemoteChatStatus
            {
                ChatId = chatId,
                ProjectId = projectId,
                ProjectName = "Lumi",
                UsesWorktree = true
            }
        });

        await chat.RemoveProjectCommand.ExecuteAsync(null);

        Assert.False(chat.CanChangeProjectSelection);
        Assert.Equal(projectId.ToString(), chat.ProjectValue);
        Assert.Equal("Lumi", chat.ProjectName);
        Assert.Null(sink.LastCommand);
    }

    [Fact]
    public void StartedWorktreeChatRejectsDirectProjectPropertyChanges()
    {
        var sink = new RecordingSink();
        var chat = new MobileChatViewModel(sink);
        var originalProjectId = Guid.NewGuid();
        var otherProjectId = Guid.NewGuid();
        chat.ApplyProjectCatalog(
        [
            new RemoteProject
            {
                Id = originalProjectId,
                Name = "Original",
                IsCodingProject = true
            },
            new RemoteProject
            {
                Id = otherProjectId,
                Name = "Other",
                IsCodingProject = true
            }
        ]);
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "Started");
        chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = chatId,
            Revision = 1,
            TotalRawMessageCount = 1,
            Status = new RemoteChatStatus
            {
                ChatId = chatId,
                ProjectId = originalProjectId,
                ProjectName = "Original",
                UsesWorktree = true
            }
        });

        chat.ProjectValue = otherProjectId.ToString();
        chat.ProjectName = "Other";

        Assert.Equal(originalProjectId.ToString(), chat.ProjectValue);
        Assert.Equal("Original", chat.ProjectName);
        Assert.Null(sink.LastCommand);
    }

    [Fact]
    public void StartedWorktreeTranscriptDiscardsStagedProjectIntent()
    {
        var sink = new RecordingSink();
        var chat = new MobileChatViewModel(sink);
        var originalProjectId = Guid.NewGuid();
        var stagedProjectId = Guid.NewGuid();
        chat.ApplyProjectCatalog(
        [
            new RemoteProject
            {
                Id = originalProjectId,
                Name = "Original",
                IsCodingProject = true
            },
            new RemoteProject
            {
                Id = stagedProjectId,
                Name = "Staged",
                IsCodingProject = true
            }
        ]);
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "Empty");
        chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = chatId,
            Revision = 1,
            TotalRawMessageCount = 0,
            Status = new RemoteChatStatus
            {
                ChatId = chatId,
                ProjectId = originalProjectId,
                ProjectName = "Original",
                UsesWorktree = true
            }
        });
        chat.ProjectValue = stagedProjectId.ToString();
        chat.ProjectName = "Staged";

        chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = chatId,
            Revision = 2,
            TotalRawMessageCount = 1,
            Status = new RemoteChatStatus
            {
                ChatId = chatId,
                ProjectId = originalProjectId,
                ProjectName = "Original",
                UsesWorktree = true
            }
        });

        Assert.Equal(originalProjectId.ToString(), chat.ProjectValue);
        Assert.Equal("Original", chat.ProjectName);
    }

    [Fact]
    public async Task SwitchingBlankProjectsRecomputesTheWorkspaceDefault()
    {
        var sink = new RecordingSink();
        var chat = new MobileChatViewModel(sink);
        var localProjectId = Guid.NewGuid();
        var worktreeProjectId = Guid.NewGuid();
        chat.ApplyProjectCatalog(
        [
            new RemoteProject
            {
                Id = localProjectId,
                Name = "Local",
                IsCodingProject = true,
                DefaultNewChatsUseWorktree = false
            },
            new RemoteProject
            {
                Id = worktreeProjectId,
                Name = "Worktree",
                IsCodingProject = true,
                DefaultNewChatsUseWorktree = true
            }
        ]);
        chat.Reset(Guid.Empty, "New chat");

        chat.ProjectValue = localProjectId.ToString();
        chat.ProjectName = "Local";
        Assert.False(chat.UseWorktree);

        chat.ProjectValue = worktreeProjectId.ToString();
        chat.ProjectName = "Worktree";
        Assert.True(chat.UseWorktree);

        chat.ProjectValue = null;
        chat.ProjectName = null;
        chat.PromptText = "hello";
        await chat.SendCommand.ExecuteAsync(null);

        Assert.False(chat.UseWorktree);
        Assert.Null(sink.LastCommand?.Get("projectId"));
        Assert.Null(sink.LastCommand?.Get("worktree"));
    }

    [Fact]
    public async Task RemovingTheSelectedProjectClearsPendingWorktreeIntent()
    {
        var sink = new RecordingSink();
        var chat = new MobileChatViewModel(sink);
        var projectId = Guid.NewGuid();
        chat.ApplyProjectCatalog(
        [
            new RemoteProject
            {
                Id = projectId,
                Name = "Lumi",
                IsCodingProject = true
            }
        ]);
        chat.Reset(Guid.Empty, "New chat");
        chat.ProjectValue = projectId.ToString();
        chat.ProjectName = "Lumi";
        chat.SelectNewWorktreeCommand.Execute(null);

        await chat.RemoveProjectCommand.ExecuteAsync(null);
        chat.PromptText = "hello";
        await chat.SendCommand.ExecuteAsync(null);

        Assert.False(chat.UseWorktree);
        Assert.Null(sink.LastCommand?.Get("projectId"));
        Assert.Null(sink.LastCommand?.Get("worktree"));
    }

    [Fact]
    public async Task FailedWorktreeCreationKeepsTheIntentForTheAdoptedChatRetry()
    {
        var createdChatId = Guid.NewGuid();
        var sink = new WorktreeRetrySink(createdChatId);
        var chat = new MobileChatViewModel(sink);
        var projectId = Guid.NewGuid();
        chat.ApplyProjectCatalog(
        [
            new RemoteProject
            {
                Id = projectId,
                Name = "Lumi",
                IsCodingProject = true
            }
        ]);
        chat.Reset(Guid.Empty, "New chat");
        chat.ProjectValue = projectId.ToString();
        chat.ProjectName = "Lumi";
        chat.SelectNewWorktreeCommand.Execute(null);
        chat.ChatCreated += (chatId, generation) =>
            Assert.True(chat.TryAdoptCreatedChat(chatId, generation));
        chat.PromptText = "fix the build";

        await chat.SendCommand.ExecuteAsync(null);
        chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = createdChatId,
            Revision = 1,
            TotalRawMessageCount = 0,
            Status = new RemoteChatStatus
            {
                ChatId = createdChatId,
                ProjectId = projectId,
                ProjectName = "Lumi",
                UsesWorktree = false
            }
        });
        await chat.FlushPendingConfigurationAsync();

        Assert.Equal(createdChatId, chat.ChatId);
        Assert.True(chat.UseWorktree);
        Assert.True(chat.CanChooseWorktree);
        Assert.Equal("fix the build", chat.PromptText);
        Assert.DoesNotContain(
            sink.Commands,
            command => command.Action == RemoteProtocol.Actions.ConfigureChat);

        await chat.SendCommand.ExecuteAsync(null);

        var sends = sink.Commands
            .Where(command => command.Action == RemoteProtocol.Actions.SendMessage)
            .ToArray();
        Assert.Equal(2, sends.Length);
        Assert.Equal(createdChatId.ToString(), sends[1].Get("chatId"));
        Assert.Equal("true", sends[1].Get("worktree"));
    }

    [Fact]
    public void EmptyExistingChatReflectsItsPersistedWorktreeState()
    {
        var chat = new MobileChatViewModel(new RecordingSink());
        var projectId = Guid.NewGuid();
        chat.ApplyProjectCatalog(
        [
            new RemoteProject
            {
                Id = projectId,
                Name = "Lumi",
                IsCodingProject = true
            }
        ]);
        var chatId = Guid.NewGuid();
        chat.Reset(chatId, "Empty");

        chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = chatId,
            Revision = 1,
            TotalRawMessageCount = 0,
            Status = new RemoteChatStatus
            {
                ChatId = chatId,
                ProjectId = projectId,
                ProjectName = "Lumi",
                UsesWorktree = true
            }
        });

        Assert.True(chat.CanChooseWorktree);
        Assert.True(chat.UseWorktree);
        Assert.Equal("New worktree", chat.WorkspaceSummary);
    }

    [Fact]
    public void CatalogRefreshDoesNotOverrideAnExistingChatsLocalWorkspace()
    {
        var projectId = Guid.NewGuid();
        var chatId = Guid.NewGuid();
        var project = new RemoteProject
        {
            Id = projectId,
            Name = "Lumi",
            IsCodingProject = true,
            DefaultNewChatsUseWorktree = true
        };
        var chat = new MobileChatViewModel(new RecordingSink());
        chat.ApplyProjectCatalog([project]);
        chat.Reset(chatId, "Empty");
        chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = chatId,
            Revision = 1,
            TotalRawMessageCount = 0,
            Status = new RemoteChatStatus
            {
                ChatId = chatId,
                ProjectId = projectId,
                ProjectName = "Lumi",
                UsesWorktree = false
            }
        });

        chat.ApplyProjectCatalog([project]);

        Assert.False(chat.UseWorktree);
        Assert.True(chat.IsLocalWorkspaceSelected);
    }

    [Fact]
    public async Task LocalSelectionStagesDetachEvenWhenMissingWorktreeProjectsAsLocal()
    {
        var sink = new RecordingSink();
        var projectId = Guid.NewGuid();
        var chatId = Guid.NewGuid();
        var chat = new MobileChatViewModel(sink);
        chat.ApplyProjectCatalog(
        [
            new RemoteProject { Id = projectId, Name = "Lumi", IsCodingProject = true }
        ]);
        chat.Reset(chatId, "Empty");
        chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = chatId,
            Revision = 1,
            TotalRawMessageCount = 0,
            Status = new RemoteChatStatus
            {
                ChatId = chatId,
                ProjectId = projectId,
                ProjectName = "Lumi",
                UsesWorktree = false
            }
        });

        chat.SelectLocalWorkspaceCommand.Execute(null);
        chat.PromptText = "run locally";
        await chat.SendCommand.ExecuteAsync(null);

        var send = Assert.Single(
            sink.Commands,
            command => command.Action == RemoteProtocol.Actions.SendMessage);
        Assert.Equal("false", send.Get("worktree"));
    }

    [Fact]
    public async Task AuthoritativeFirstTurnClearsStaleDeferredWorktreeIntent()
    {
        var sink = new RecordingSink();
        var projectId = Guid.NewGuid();
        var chatId = Guid.NewGuid();
        var chat = new MobileChatViewModel(sink);
        chat.ApplyProjectCatalog(
        [
            new RemoteProject { Id = projectId, Name = "Lumi", IsCodingProject = true }
        ]);
        chat.Reset(chatId, "Empty");
        chat.ProjectValue = projectId.ToString();
        chat.ProjectName = "Lumi";
        chat.SelectNewWorktreeCommand.Execute(null);

        chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = chatId,
            Revision = 1,
            TotalRawMessageCount = 1,
            Status = new RemoteChatStatus
            {
                ChatId = chatId,
                ProjectId = projectId,
                ProjectName = "Lumi",
                UsesWorktree = false
            }
        });
        chat.PromptText = "follow up";
        await chat.SendCommand.ExecuteAsync(null);

        var send = Assert.Single(
            sink.Commands,
            command => command.Action == RemoteProtocol.Actions.SendMessage);
        Assert.Null(send.Get("worktree"));
    }

    [Fact]
    public async Task TranscriptInvalidationRevokesEmptyHistoryAuthorityAndWorkspaceIntent()
    {
        var sink = new RecordingSink();
        var projectId = Guid.NewGuid();
        var chatId = Guid.NewGuid();
        var chat = new MobileChatViewModel(sink);
        chat.ApplyProjectCatalog(
        [
            new RemoteProject { Id = projectId, Name = "Lumi", IsCodingProject = true }
        ]);
        chat.Reset(chatId, "Empty");
        chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = chatId,
            Revision = 1,
            TotalRawMessageCount = 0,
            Status = new RemoteChatStatus
            {
                ChatId = chatId,
                ProjectId = projectId,
                ProjectName = "Lumi",
                UsesWorktree = false
            }
        });
        chat.SelectNewWorktreeCommand.Execute(null);
        Assert.True(chat.CanChooseWorktree);

        chat.InvalidateTranscriptAuthority();
        chat.PromptText = "send safely";
        await chat.SendCommand.ExecuteAsync(null);

        Assert.False(chat.CanChooseWorktree);
        var send = Assert.Single(
            sink.Commands,
            command => command.Action == RemoteProtocol.Actions.SendMessage);
        Assert.Null(send.Get("worktree"));
    }

    [Fact]
    public async Task EmptyChatStagesProjectAndWorkspaceTogetherUntilSend()
    {
        var sink = new RecordingSink();
        var oldProjectId = Guid.NewGuid();
        var newProjectId = Guid.NewGuid();
        var chatId = Guid.NewGuid();
        var chat = new MobileChatViewModel(sink);
        chat.ApplyProjectCatalog(
        [
            new RemoteProject { Id = oldProjectId, Name = "Old", IsCodingProject = true },
            new RemoteProject { Id = newProjectId, Name = "New", IsCodingProject = true }
        ]);
        chat.Reset(chatId, "Empty");
        chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = chatId,
            Revision = 1,
            TotalRawMessageCount = 0,
            Status = new RemoteChatStatus
            {
                ChatId = chatId,
                ProjectId = oldProjectId,
                ProjectName = "Old",
                UsesWorktree = true
            }
        });

        chat.ProjectValue = newProjectId.ToString();
        chat.ProjectName = "New";
        chat.SelectNewWorktreeCommand.Execute(null);
        await Task.Delay(50);

        Assert.DoesNotContain(
            sink.Commands,
            command => command.Action == RemoteProtocol.Actions.ConfigureChat
                       && command.Get("projectId") == newProjectId.ToString());

        chat.PromptText = "switch";
        await chat.SendCommand.ExecuteAsync(null);

        var send = Assert.Single(
            sink.Commands,
            command => command.Action == RemoteProtocol.Actions.SendMessage);
        Assert.Equal(newProjectId.ToString(), send.Get("projectId"));
        Assert.Equal("true", send.Get("worktree"));
    }

    [Fact]
    public async Task ReopeningStagedProjectSwitchDoesNotFlushProjectBeforeWorkspace()
    {
        var sink = new RecordingSink();
        var oldProjectId = Guid.NewGuid();
        var newProjectId = Guid.NewGuid();
        var chatId = Guid.NewGuid();
        var chat = new MobileChatViewModel(sink);
        chat.ApplyProjectCatalog(
        [
            new RemoteProject { Id = oldProjectId, Name = "Old", IsCodingProject = true },
            new RemoteProject { Id = newProjectId, Name = "New", IsCodingProject = true }
        ]);
        chat.Reset(chatId, "Empty");
        chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = chatId,
            Revision = 1,
            TotalRawMessageCount = 0,
            Status = new RemoteChatStatus
            {
                ChatId = chatId,
                ProjectId = oldProjectId,
                ProjectName = "Old",
                UsesWorktree = true
            }
        });
        chat.ProjectValue = newProjectId.ToString();
        chat.ProjectName = "New";
        chat.SelectNewWorktreeCommand.Execute(null);

        chat.Reset(Guid.NewGuid(), "Other");
        sink.Commands.Clear();
        chat.Reset(chatId, "Empty");
        await Task.Delay(50);

        Assert.DoesNotContain(
            sink.Commands,
            command => command.Action == RemoteProtocol.Actions.ConfigureChat
                       && command.Get("projectId") == newProjectId.ToString());

        chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = chatId,
            Revision = 2,
            TotalRawMessageCount = 0,
            Status = new RemoteChatStatus
            {
                ChatId = chatId,
                ProjectId = oldProjectId,
                ProjectName = "Old",
                UsesWorktree = true
            }
        });
        chat.PromptText = "switch";
        await chat.SendCommand.ExecuteAsync(null);

        var send = Assert.Single(
            sink.Commands,
            command => command.Action == RemoteProtocol.Actions.SendMessage);
        Assert.Equal(newProjectId.ToString(), send.Get("projectId"));
        Assert.Equal("true", send.Get("worktree"));
    }

    [Fact]
    public async Task AmbiguousRetryLocksWorkspaceChoiceUntilItIsResolved()
    {
        var projectId = Guid.NewGuid();
        var chatId = Guid.NewGuid();
        var chat = new MobileChatViewModel(new TimeoutCommandSink());
        chat.ApplyProjectCatalog(
        [
            new RemoteProject { Id = projectId, Name = "Lumi", IsCodingProject = true }
        ]);
        chat.Reset(chatId, "Empty");
        chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = chatId,
            Revision = 1,
            TotalRawMessageCount = 0,
            Status = new RemoteChatStatus
            {
                ChatId = chatId,
                ProjectId = projectId,
                ProjectName = "Lumi",
                UsesWorktree = true
            }
        });
        Assert.True(chat.UseWorktree);
        chat.PromptText = "retry";

        await chat.SendCommand.ExecuteAsync(null);
        Assert.True(chat.UseWorktree);
        chat.SelectLocalWorkspaceCommand.Execute(null);

        Assert.False(chat.CanChooseWorktree);
        Assert.True(chat.UseWorktree);
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    public void SendIsDisabledUntilLatestTranscriptAndUploadsAreReady(
        bool isLoading,
        bool isLatestWindow,
        bool isUploading)
    {
        var chat = new MobileChatViewModel(new RecordingSink())
        {
            PromptText = "send me",
            IsLoading = isLoading,
            IsLatestWindow = isLatestWindow,
            IsUploading = isUploading
        };

        Assert.False(chat.SendCommand.CanExecute(null));
    }

    [Fact]
    public async Task ProjectEditorPreservesInstructionsAndWorkingDirectorySeparately()
    {
        var sink = new RecordingSink();
        var library = new LibraryViewModel(sink);
        var projectId = Guid.NewGuid();
        library.Apply(new RemoteLibrary
        {
            Projects =
            [
                new RemoteProject
                {
                    Id = projectId,
                    Name = "Lumi",
                    Instructions = "Use .NET",
                    WorkingDirectory = @"C:\repo"
                }
            ]
        });
        sink.LibraryItem = new RemoteLibraryItem
        {
            Resource = RemoteProtocol.Resources.Projects,
            Identifier = projectId.ToString(),
            Name = "Lumi",
            Body = "Use .NET",
            WorkingDirectory = @"C:\repo"
        };

        var entry = Assert.Single(library.Entries);
        await library.BeginEditCommand.ExecuteAsync(entry);

        Assert.Equal("Use .NET", library.EditBody);
        Assert.Equal(@"C:\repo", library.EditWorkingDirectory);

        await library.SaveCommand.ExecuteAsync(null);

        Assert.Equal(RemoteProtocol.Actions.ConfigureFeature, sink.LastCommand?.Action);
        Assert.Equal("Use .NET", sink.LastCommand?.Get("instructions"));
        Assert.Equal(@"C:\repo", sink.LastCommand?.Get("workingDirectory"));
    }

    [Fact]
    public async Task LibraryEditorSavesFullDetailInsteadOfTruncatedProjection()
    {
        var suffix = new string('z', 4096);
        var fullContent = new string('x', RemoteProtocol.MobileToolInputLimit) + suffix;
        var skillId = Guid.NewGuid();
        var sink = new RecordingSink
        {
            LibraryItem = new RemoteLibraryItem
            {
                Resource = RemoteProtocol.Resources.Skills,
                Identifier = skillId.ToString(),
                Name = "Long skill",
                Description = "Description",
                Body = fullContent,
                Glyph = "✦"
            }
        };
        var library = new LibraryViewModel(sink);
        library.SectionIndex = (int)LibrarySection.Skills;
        library.Apply(new RemoteLibrary
        {
            Skills =
            [
                new RemoteSkill
                {
                    Id = skillId,
                    Name = "Long skill",
                    Content = RemoteProtocol.TruncateForMobile(
                        fullContent,
                        RemoteProtocol.MobileToolInputLimit)
                }
            ]
        });

        await library.BeginEditCommand.ExecuteAsync(Assert.Single(library.Entries));
        await library.SaveCommand.ExecuteAsync(null);

        Assert.Equal(fullContent, sink.LastCommand?.Get("content"));
        Assert.EndsWith(suffix, sink.LastCommand?.Get("content"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DelayedLibrarySaveDoesNotCloseANewerEditor()
    {
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var sink = new DeferredLibrarySink(
            new RemoteLibraryItem
            {
                Resource = RemoteProtocol.Resources.Skills,
                Identifier = firstId.ToString(),
                Name = "First",
                Body = "First body"
            },
            new RemoteLibraryItem
            {
                Resource = RemoteProtocol.Resources.Skills,
                Identifier = secondId.ToString(),
                Name = "Second",
                Body = "Second body"
            });
        var library = new LibraryViewModel(sink) { SectionIndex = (int)LibrarySection.Skills };
        library.Apply(new RemoteLibrary
        {
            Skills =
            [
                new RemoteSkill { Id = firstId, Name = "First" },
                new RemoteSkill { Id = secondId, Name = "Second" }
            ]
        });

        await library.BeginEditCommand.ExecuteAsync(library.Entries[0]);
        var saveFirst = library.SaveCommand.ExecuteAsync(null);
        await sink.CommandStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        library.CancelEditCommand.Execute(null);
        await library.BeginEditCommand.ExecuteAsync(library.Entries[1]);
        library.EditBody = "Unsaved second edit";

        sink.CommandResult.SetResult(new RemoteCommandResult { Ok = true });
        await saveFirst;

        Assert.True(library.IsEditing);
        Assert.Equal(secondId.ToString(), library.SelectedEntry?.Identifier);
        Assert.Equal("Unsaved second edit", library.EditBody);
    }

    [Fact]
    public async Task ExistingChatChipConfigurationCompletesBeforeSendStarts()
    {
        var sink = new SequencedCommandSink(commandCount: 2);
        var chat = new MobileChatViewModel(sink);
        chat.Reset(Guid.NewGuid(), "Existing chat");

        chat.SkillChips.Add(new StrataComposerChip("Documents", "✦"));
        var configure = await sink.WaitForCommandAsync(0);
        chat.PromptText = "use the skill";
        var send = chat.SendCommand.ExecuteAsync(null);

        await Task.Delay(30);
        Assert.Equal(RemoteProtocol.Actions.ConfigureChat, configure.Action);
        Assert.False(sink.HasStarted(1));

        sink.Complete(0, new RemoteCommandResult { Ok = true });
        var sendCommand = await sink.WaitForCommandAsync(1);
        Assert.Equal(RemoteProtocol.Actions.SendMessage, sendCommand.Action);
        sink.Complete(1, new RemoteCommandResult { Ok = true });
        await send;
    }

    [Fact]
    public void DelayedTranscriptStatusCannotRevertNewerLocalConfiguration()
    {
        var chatId = Guid.NewGuid();
        var chat = new MobileChatViewModel(new ImmediateSink());
        chat.Reset(chatId, "Chat");
        chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, Model = "model-a" });
        var requestStatusVersion = chat.StatusVersion;
        chat.Model = "model-b";

        chat.ApplyTranscript(
            new RemoteTranscript
            {
                ChatId = chatId,
                Revision = 1,
                Status = new RemoteChatStatus { ChatId = chatId, Model = "model-a" }
            },
            requestStatusVersion);

        Assert.Equal("model-b", chat.Model);
    }

    [Fact]
    public void ProjectLibraryUpdateClearsStaleScopeAndPublishesComposerCatalogs()
    {
        var chat = new MobileChatViewModel(new ImmediateSink());
        chat.Reset(Guid.Empty, "New chat");
        chat.ProjectName = "Deleted project";

        chat.ApplyLibraryCatalogs(new RemoteLibrary
        {
            Projects = [new RemoteProject { Id = Guid.NewGuid(), Name = "Renamed project" }],
            Skills = [new RemoteSkill { Id = Guid.NewGuid(), Name = "Project skill", IconGlyph = "✦" }],
            Lumis = [new RemoteLumi { Id = Guid.NewGuid(), Name = "Project Lumi", IconGlyph = "◉" }],
            McpServers = [new RemoteMcpServer { Id = Guid.NewGuid(), Name = "Project MCP", IsEnabled = true }]
        });

        Assert.Null(chat.ProjectName);
        Assert.False(chat.HasPendingConfiguration);
        Assert.Contains(chat.AvailableProjects, chip => chip.Name == "Renamed project");
        Assert.Contains(chat.AvailableSkills, chip => chip.Name == "Project skill");
        Assert.Contains(chat.AvailableAgents, chip => chip.Name == "Project Lumi");
        Assert.Contains(chat.AvailableMcps, chip => chip.Name == "Project MCP");
    }

    [Fact]
    public async Task LibraryFrameClearsADeletedActiveProjectFilter()
    {
        await using var scope = new ShellScope();
        var shell = scope.Shell;
        shell.ActiveProjectId = Guid.NewGuid();
        var applyLibrary = typeof(MobileShellViewModel).GetMethod(
            "ApplyLibrary",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(applyLibrary);

        applyLibrary!.Invoke(shell,
        [
            new RemoteLibrary
            {
                Projects = [new RemoteProject { Id = Guid.NewGuid(), Name = "Remaining project" }]
            },
            true, // reconcileSelections
            false // catalogOnly
        ]);

        Assert.Null(shell.ActiveProject);
        Assert.Null(shell.ChatList.ProjectFilterId);
        Assert.Equal("Remaining project", Assert.Single(shell.Projects).Name);
    }

    [Fact]
    public async Task DelayedStopCompletionDoesNotMutateAnotherChat()
    {
        var sink = new SequencedCommandSink(commandCount: 1);
        var chat = new MobileChatViewModel(sink);
        chat.Reset(Guid.NewGuid(), "A");
        chat.IsBusy = true;
        var stop = chat.StopCommand.ExecuteAsync(null);
        await sink.WaitForCommandAsync(0);

        var chatB = Guid.NewGuid();
        chat.Reset(chatB, "B");
        chat.IsBusy = true;
        chat.IsStreaming = true;
        chat.StatusText = "B is running";

        sink.Complete(0, new RemoteCommandResult { Ok = true });
        await stop;

        Assert.Equal(chatB, chat.ChatId);
        Assert.True(chat.IsBusy);
        Assert.True(chat.IsStreaming);
        Assert.Equal("B is running", chat.StatusText);
    }

    [Fact]
    public async Task RemovedSelectedChatResetsTheActiveSurface()
    {
        await using var scope = new ShellScope();
        var shell = scope.Shell;
        var chatId = Guid.NewGuid();
        shell.ChatList.Apply(
        [
            new RemoteChatGroup
            {
                Label = "Today",
                Chats = [new RemoteChat { Id = chatId, Title = "Deleted chat" }]
            }
        ]);
        shell.Chat.Reset(chatId, "Deleted chat");
        shell.ChatList.SelectedChatId = chatId;

        shell.ChatList.Apply([]);

        Assert.Equal(Guid.Empty, shell.Chat.ChatId);
        Assert.Equal(Guid.Empty, shell.ChatList.SelectedChatId);
        Assert.Empty(shell.Chat.Turns);
    }

    [Fact]
    public async Task BackDismissesEveryChatSheetThenReturnsToTheChatListOnAPhone()
    {
        await using var scope = new ShellScope();
        var shell = scope.Shell;
        shell.IsPaired = true;
        shell.UpdateLayout(393, 852);
        shell.Chat.Reset(Guid.NewGuid(), "Reading");
        shell.Chat.IsRunSettingsSheetOpen = true;
        shell.Chat.IsModelSheetOpen = true;
        shell.Chat.IsContextSheetOpen = true;
        shell.Chat.IsEffortSheetOpen = true;
        shell.Chat.IsPlanOpen = true;

        // The pickers draw over the plan (beside a wide chat it is a panel they open over).
        shell.GoBackCommand.Execute(null);
        Assert.False(shell.Chat.IsEffortSheetOpen);
        Assert.True(shell.Chat.IsContextSheetOpen);

        shell.GoBackCommand.Execute(null);
        Assert.False(shell.Chat.IsContextSheetOpen);
        Assert.True(shell.Chat.IsModelSheetOpen);

        shell.GoBackCommand.Execute(null);
        Assert.False(shell.Chat.IsModelSheetOpen);
        Assert.True(shell.Chat.IsRunSettingsSheetOpen);

        shell.GoBackCommand.Execute(null);
        Assert.False(shell.Chat.IsRunSettingsSheetOpen);
        Assert.True(shell.Chat.IsPlanOpen);

        shell.GoBackCommand.Execute(null);
        Assert.False(shell.Chat.IsPlanOpen);
        Assert.False(shell.IsDrawerOpen);

        // The chat list is home: back returns to it, and from it the system takes over.
        Assert.True(shell.CanGoBack);
        shell.GoBackCommand.Execute(null);
        Assert.True(shell.IsDrawerOpen);
        Assert.False(shell.CanGoBack);
    }

    /// <summary>
    /// However wide a single pane is (a phone or the Fold cover held sideways, a small tablet), the
    /// list is home: Back from a chat returns to it, and Back from it leaves the app instead of
    /// trading places with the chat forever.
    /// </summary>
    [Theory]
    [InlineData(640, 900)]
    [InlineData(852, 393)]
    [InlineData(968, 412)]
    public async Task BackOnAWiderSinglePaneReturnsToTheListThenLeaves(double width, double height)
    {
        await using var scope = new ShellScope();
        var shell = scope.Shell;
        shell.IsPaired = true;
        shell.UpdateLayout(width, height);
        Assert.False(shell.IsTwoPane);
        Assert.False(shell.IsPhoneLayout);
        shell.Chat.Reset(Guid.NewGuid(), "Reading");
        shell.IsDrawerOpen = false;

        Assert.True(shell.CanGoBack);
        shell.GoBackCommand.Execute(null);
        Assert.True(shell.IsDrawerOpen);
        Assert.True(shell.IsChatPage);

        Assert.False(shell.CanGoBack);
    }

    [Fact]
    public void McpAndJobRowsDoNotAdvertiseUnsupportedDetailEditing()
    {
        Assert.False(new LibraryEntryViewModel
        {
            Section = LibrarySection.McpServers,
            Identifier = "mcp"
        }.CanEdit);
        Assert.False(new LibraryEntryViewModel
        {
            Section = LibrarySection.Jobs,
            Identifier = "job"
        }.CanEdit);
    }

    [Fact]
    public async Task BackDismissesLibraryActionsThenEditorThenPage()
    {
        await using var scope = new ShellScope();
        var shell = scope.Shell;
        shell.Page = MobilePage.Library;
        shell.Library.IsEditing = true;
        shell.Library.IsRowActionsOpen = true;

        shell.GoBackCommand.Execute(null);
        Assert.False(shell.Library.IsRowActionsOpen);
        Assert.True(shell.Library.IsEditing);
        Assert.Equal(MobilePage.Library, shell.Page);

        shell.GoBackCommand.Execute(null);
        Assert.False(shell.Library.IsEditing);
        Assert.Equal(MobilePage.Library, shell.Page);

        shell.GoBackCommand.Execute(null);
        Assert.Equal(MobilePage.Chat, shell.Page);
        Assert.False(shell.CanGoBack);
    }

    [Fact]
    public async Task BackDismissesChatActionsThenLeavesThePlaceForTheChatListThenFallsThrough()
    {
        await using var scope = new ShellScope();
        var shell = scope.Shell;
        shell.IsPaired = true;
        shell.UpdateLayout(393, 852);
        shell.Page = MobilePage.Settings;
        shell.IsChatActionsOpen = true;

        shell.GoBackCommand.Execute(null);
        Assert.False(shell.IsChatActionsOpen);
        Assert.Equal(MobilePage.Settings, shell.Page);

        shell.OpenSettingsSectionCommand.Execute("Connection");
        shell.GoBackCommand.Execute(null);
        Assert.Equal(SettingsSection.None, shell.SettingsSection);
        Assert.Equal(MobilePage.Settings, shell.Page);

        shell.GoBackCommand.Execute(null);
        Assert.Equal(MobilePage.Chat, shell.Page);
        Assert.True(shell.IsDrawerOpen);
        Assert.False(shell.CanGoBack);
    }

    [Fact]
    public async Task MemoriesIsASettingsPageAndBackReturnsToSettings()
    {
        await using var scope = new ShellScope();
        var shell = scope.Shell;
        shell.IsPaired = true;
        shell.UpdateLayout(393, 852);
        shell.SelectPlace(MobilePlace.Settings);
        shell.ShowMemoriesCommand.Execute(null);
        Assert.Equal(MobilePage.Library, shell.Page);
        Assert.Equal(LibraryScope.Memories, shell.Library.Scope);
        Assert.Equal(MobilePlace.Settings, shell.Place);
        Assert.Equal(LibrarySection.Memories, shell.Library.Section);

        shell.GoBackCommand.Execute(null);
        Assert.Equal(MobilePage.Settings, shell.Page);
    }

    [Fact]
    public async Task CanGoBackNotifiesWheneverSheetStateChanges()
    {
        await using var scope = new ShellScope();
        var shell = scope.Shell;

        AssertNotifies(shell, value => shell.Chat.IsRunSettingsSheetOpen = value);
        AssertNotifies(shell, value => shell.Chat.IsModelSheetOpen = value);
        AssertNotifies(shell, value => shell.Chat.IsContextSheetOpen = value);
        AssertNotifies(shell, value => shell.Chat.IsEffortSheetOpen = value);
        AssertNotifies(shell, value => shell.Chat.IsPlanOpen = value);
        AssertNotifies(shell, value => shell.IsChatActionsOpen = value);

        shell.Page = MobilePage.Library;
        AssertNotifies(shell, value => shell.Library.IsRowActionsOpen = value);
        AssertNotifies(shell, value => shell.Library.IsEditing = value);
    }

    private static void AssertNotifies(MobileShellViewModel shell, Action<bool> setState)
    {
        var notifications = 0;
        PropertyChangedEventHandler handler = (_, e) =>
        {
            if (e.PropertyName == nameof(MobileShellViewModel.CanGoBack))
                notifications++;
        };

        shell.PropertyChanged += handler;
        try
        {
            setState(true);
            Assert.True(notifications > 0);

            notifications = 0;
            setState(false);
            Assert.True(notifications > 0);
        }
        finally
        {
            shell.PropertyChanged -= handler;
        }
    }

    private sealed class ControllableSink : IRemoteCommandSink
    {
        public TaskCompletionSource<RemoteCommand> CommandStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<RemoteCommandResult> CommandResult { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<string> UploadStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<RemoteUploadResponse> UploadResult { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command)
        {
            CommandStarted.TrySetResult(command);
            return await CommandResult.Task;
        }

        public async Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content)
        {
            UploadStarted.TrySetResult(fileName);
            return await UploadResult.Task;
        }
    }

    private sealed class ImmediateSink : IRemoteCommandSink
    {
        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command) =>
            Task.FromResult(new RemoteCommandResult { Ok = true });

        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) =>
            Task.FromResult(new RemoteUploadResponse
            {
                Ok = true,
                FileName = fileName,
                Path = $@"C:\uploads\{fileName}"
            });
    }

    private sealed class FileSuggestionSink(RemoteFileSuggestions response) :
        IRemoteCommandSink,
        IRemoteFileSuggestionSink
    {
        public Guid? ChatId { get; private set; }
        public Guid? ProjectId { get; private set; }
        public string? Query { get; private set; }

        public Task<RemoteFileSuggestions?> GetFileSuggestionsAsync(
            Guid? chatId,
            Guid? projectId,
            string query,
            CancellationToken cancellationToken)
        {
            ChatId = chatId;
            ProjectId = projectId;
            Query = query;
            return Task.FromResult<RemoteFileSuggestions?>(response);
        }

        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command) =>
            Task.FromResult(new RemoteCommandResult { Ok = true });

        public Task<RemoteUploadResponse> UploadAsync(
            string fileName,
            ReadOnlyMemory<byte> content) =>
            Task.FromResult(new RemoteUploadResponse
            {
                Ok = true,
                FileName = fileName,
                Path = $@"C:\uploads\{fileName}"
            });
    }

    private sealed class DeferredFileSuggestionSink :
        IRemoteCommandSink,
        IRemoteFileSuggestionSink
    {
        private readonly Dictionary<string, TaskCompletionSource<RemoteFileSuggestions?>> _responses = [];
        private readonly Dictionary<string, TaskCompletionSource> _started = [];

        public Task<RemoteFileSuggestions?> GetFileSuggestionsAsync(
            Guid? chatId,
            Guid? projectId,
            string query,
            CancellationToken cancellationToken)
        {
            var response = new TaskCompletionSource<RemoteFileSuggestions?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _responses[query] = response;
            _started.GetValueOrDefault(query)?.TrySetResult();
            return response.Task;
        }

        public Task WaitForQueryAsync(string query)
        {
            if (_responses.ContainsKey(query))
                return Task.CompletedTask;

            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _started[query] = started;
            return started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }

        public void Complete(string query, RemoteFileSuggestions response) =>
            _responses[query].TrySetResult(response);

        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command) =>
            Task.FromResult(new RemoteCommandResult { Ok = true });

        public Task<RemoteUploadResponse> UploadAsync(
            string fileName,
            ReadOnlyMemory<byte> content) =>
            Task.FromResult(new RemoteUploadResponse { Ok = true });
    }

    private sealed class ThrowingCommandSink : IRemoteCommandSink
    {
        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command) =>
            throw new OperationCanceledException("connection closed");

        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) =>
            Task.FromResult(new RemoteUploadResponse { Ok = true });
    }

    private sealed class RecordingSink : IRemoteCommandSink, IRemoteLibraryDetailSink
    {
        public RemoteCommand? LastCommand { get; private set; }
        public List<RemoteCommand> Commands { get; } = [];
        public RemoteLibraryItem? LibraryItem { get; set; }

        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command)
        {
            LastCommand = command;
            Commands.Add(command);
            return Task.FromResult(new RemoteCommandResult { Ok = true });
        }

        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) =>
            Task.FromResult(new RemoteUploadResponse { Ok = true });

        public Task<RemoteLibraryItem?> GetLibraryItemAsync(string resource, string identifier) =>
            Task.FromResult(LibraryItem);
    }

    private sealed class WorktreeRetrySink(Guid createdChatId) : IRemoteCommandSink
    {
        private int _sendCount;

        public List<RemoteCommand> Commands { get; } = [];

        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command)
        {
            Commands.Add(command);
            if (command.Action == RemoteProtocol.Actions.SendMessage && ++_sendCount == 1)
            {
                return Task.FromResult(new RemoteCommandResult
                {
                    Error = "Lumi could not create the worktree.",
                    ChatId = createdChatId
                });
            }

            return Task.FromResult(new RemoteCommandResult
            {
                Ok = true,
                ChatId = createdChatId
            });
        }

        public Task<RemoteUploadResponse> UploadAsync(
            string fileName,
            ReadOnlyMemory<byte> content) =>
            Task.FromResult(new RemoteUploadResponse { Ok = true });
    }

    private sealed class TimeoutCommandSink : IRemoteCommandSink
    {
        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command) =>
            Task.FromResult(new RemoteCommandResult
            {
                Error = "Lumi took too long to answer.",
                RequestId = command.RequestId,
                IsTimeout = true
            });

        public Task<RemoteUploadResponse> UploadAsync(
            string fileName,
            ReadOnlyMemory<byte> content) =>
            Task.FromResult(new RemoteUploadResponse { Ok = true });
    }

    private static async Task WaitForCommandAsync(RecordingSink sink, string argument)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (DateTime.UtcNow < deadline)
        {
            if (sink.LastCommand?.Arguments.ContainsKey(argument) == true)
                return;
            await Task.Delay(10);
        }

        throw new TimeoutException($"No command containing '{argument}' was sent.");
    }

    private sealed class CountingReadStream(int length) : Stream
    {
        private int _remaining = length;

        public int BytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            var count = Math.Min(buffer.Length, _remaining);
            if (count == 0)
                return ValueTask.FromResult(0);

            buffer.Span[..count].Fill(0x5A);
            _remaining -= count;
            BytesRead += count;
            return ValueTask.FromResult(count);
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) =>
            throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }

    private sealed class ScriptedCommandSink(params RemoteCommandResult[] results) : IRemoteCommandSink
    {
        private readonly Queue<RemoteCommandResult> _results = new(results);

        public List<RemoteCommand> Commands { get; } = [];

        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command)
        {
            Commands.Add(command);
            return Task.FromResult(_results.Dequeue());
        }

        public Task<RemoteUploadResponse> UploadAsync(
            string fileName,
            ReadOnlyMemory<byte> content) =>
            Task.FromResult(new RemoteUploadResponse
            {
                Ok = true,
                FileName = fileName,
                Path = $@"C:\uploads\{fileName}"
            });
    }

    private sealed class SequencedCommandSink(int commandCount) : IRemoteCommandSink
    {
        private readonly TaskCompletionSource<RemoteCommand>[] _started =
            CreateSources<RemoteCommand>(commandCount);
        private readonly TaskCompletionSource<RemoteCommandResult>[] _results =
            CreateSources<RemoteCommandResult>(commandCount);
        private int _nextCommand;

        public Task<RemoteCommand> WaitForCommandAsync(int index) =>
            _started[index].Task.WaitAsync(TimeSpan.FromSeconds(2));

        public void Complete(int index, RemoteCommandResult result) =>
            _results[index].SetResult(result);

        public bool HasStarted(int index) => _started[index].Task.IsCompleted;

        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command)
        {
            var index = _nextCommand++;
            _started[index].SetResult(command);
            return _results[index].Task;
        }

        public Task<RemoteUploadResponse> UploadAsync(
            string fileName,
            ReadOnlyMemory<byte> content) =>
            Task.FromResult(new RemoteUploadResponse
            {
                Ok = true,
                FileName = fileName,
                Path = $@"C:\uploads\{fileName}"
            });

        private static TaskCompletionSource<T>[] CreateSources<T>(int count) =>
            Enumerable.Range(0, count)
                .Select(_ => new TaskCompletionSource<T>(
                    TaskCreationOptions.RunContinuationsAsynchronously))
                .ToArray();
    }

    private sealed class DeferredLibrarySink(params RemoteLibraryItem[] items) :
        IRemoteCommandSink,
        IRemoteLibraryDetailSink
    {
        private readonly Dictionary<string, RemoteLibraryItem> _items =
                items.ToDictionary(item => item.Identifier, StringComparer.Ordinal);

        public TaskCompletionSource<RemoteCommand> CommandStarted { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<RemoteCommandResult> CommandResult { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command)
        {
                CommandStarted.TrySetResult(command);
                return CommandResult.Task;
        }

        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) =>
                Task.FromResult(new RemoteUploadResponse { Ok = true });

        public Task<RemoteLibraryItem?> GetLibraryItemAsync(string resource, string identifier) =>
                Task.FromResult(_items.GetValueOrDefault(identifier));
    }

    private sealed class ShellScope : IAsyncDisposable
    {
        private readonly string _directory =
            Path.Combine(Path.GetTempPath(), "lumi-mobile-tests", Guid.NewGuid().ToString("n"));

        public ShellScope()
        {
            Shell = new MobileShellViewModel(
                store: new MobileSettingsStore(_directory),
                post: action => action());
        }

        public MobileShellViewModel Shell { get; }

        public async ValueTask DisposeAsync()
        {
            await Shell.DisposeAsync();

            try
            {
                if (Directory.Exists(_directory))
                    Directory.Delete(_directory, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
