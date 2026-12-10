using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Diagnostics;
using Avalonia.Threading;
using Microsoft.Copilot;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.MyLumi;
using Lumi.Services.Remote;
using Lumi.ViewModels;
using Xunit;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class RemoteCommandRouterSurfaceTests
{
    [Fact]
    public Task PhoneChatDefaultsUseDesktopSettingsWithoutChangingAnExistingChat() => RunAsync(async () =>
    {
        var settings = TestSettings();
        settings.PreferredModel = "gpt-6-luna";
        var chat = new Chat { LastModelUsed = "gpt-6-luna", Messages = [new() { Role = "user", Content = "Existing" }] };
        var retired = new Chat { LastModelUsed = "retired-historical-model" };
        var store = new DataStore(new AppData { Settings = settings, Chats = [chat, retired] });
        using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
            startBackgroundJobs: false, initializeCopilotOnStartup: false);
        var models = CopilotModelCatalog.BuildModels(CopilotModelCatalogTests.NativeCatalog());
        var ids = models.Select(model => model.Id).ToArray();
        main.ChatVM.UpdateModelCapabilities(models);
        main.SettingsVM.UpdateModelCapabilities(models);
        main.SettingsVM.UpdateAvailableModels([.. ids]);
        main.ChatVM.ApplyAvailableModels(ids, settings.PreferredModel);
        await main.OpenChatByIdAsync(retired.Id);
        var router = new RemoteCommandRouter(store, main);
        Task<RemoteCommandResult> Set(string field, string value, string? model = null) =>
            router.ExecuteAsync(new RemoteCommand(RemoteProtocol.Actions.SetChatDefault)
                .With("setting", field).With("value", value).With("model", model), CancellationToken.None);

        Assert.Contains("retired-historical-model", main.ChatVM.AvailableModels);
        var snapshot = RemoteProjector.BuildSnapshot(store, main, [.. main.ChatVM.AvailableModels],
            includeChatList: false, includeLibrary: false, scoped: true);
        Assert.DoesNotContain("retired-historical-model", snapshot.Settings.DefaultModelChoices);
        Assert.False((await Set("model", "retired-historical-model")).Ok);
        Assert.False((await Set("responseDetail", "99")).Ok);
        Assert.False((await Set("suggestFollowUps", "not-a-bool")).Ok);
        Assert.Equal("gpt-6-luna", settings.PreferredModel);
        Assert.Equal(ResponseDetailLevel.Balanced, settings.ResponseDetail);
        Assert.True(settings.SuggestFollowUps);

        var subChat = Assert.IsType<Chat>(await main.AddSubChatAsync(chat));
        Assert.Empty(subChat.Messages);
        await main.OpenChatByIdAsync(subChat.Id);
        Assert.True((await Set("model", "auto:balance")).Ok);
        Assert.False((await Set("quality", "Max", "gpt-6-luna")).Ok);
        Assert.False((await Set("quality", "Unsupported", "auto:balance")).Ok);
        Assert.True((await Set("quality", "Max", "auto:balance")).Ok);
        Assert.True((await Set("responseDetail", "Concise")).Ok);
        Assert.True((await Set("suggestFollowUps", "false")).Ok);

        var projected = RemoteProjector.BuildSettings(store, ids, main.ChatVM, includeNewChat: false);
        Assert.Equal("auto:hydrafusion-max", projected.PreferredModel);
        Assert.Equal("Concise", projected.ResponseDetail);
        Assert.False(projected.SuggestFollowUps);
        Assert.Same(subChat, main.ChatVM.CurrentChat);
        Assert.Equal("gpt-6-luna", main.ChatVM.SelectedModel);
        Assert.Equal("gpt-6-luna", subChat.LastModelUsed);

        var created = await router.ExecuteAsync(new RemoteCommand(RemoteProtocol.Actions.CreateChat)
            .With("open", "false"), CancellationToken.None);
        Assert.True(created.Ok, created.Error);
        Assert.Equal("auto:hydrafusion-max", store.Data.Chats.Single(item => item.Id == created.ChatId).LastModelUsed);
    });

    [Fact]
    public Task PhoneCanSetTheDefaultEffortToTheAccountModelsOwnDefault() => RunAsync(async () =>
    {
        var settings = TestSettings();
        settings.PreferredModel = "gpt-6-luna";
        settings.ReasoningEffort = "high";
        var store = new DataStore(new AppData { Settings = settings });
        using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
            startBackgroundJobs: false, initializeCopilotOnStartup: false);
        const string model = "byok:effort-fixture";
        List<ModelInfo> models =
        [
            new() { Id = model, SupportedReasoningEfforts = ["low", "high"], DefaultReasoningEffort = "low" }
        ];
        main.ChatVM.UpdateModelCapabilities(models);
        main.SettingsVM.UpdateModelCapabilities(models);
        main.SettingsVM.UpdateAvailableModels([model]);
        main.SettingsVM.PreferredModel = model;
        Assert.Equal("Low", main.SettingsVM.SelectedQuality);
        Assert.Equal("high", settings.ReasoningEffort);

        var result = await new RemoteCommandRouter(store, main).ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.SetChatDefault)
                .With("setting", "quality").With("model", model).With("value", "Low"), CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal("low", settings.ReasoningEffort);
        var projected = RemoteProjector.BuildSettings(store, [model], main.ChatVM, includeNewChat: false);
        Assert.Equal("Low", Assert.Single(projected.ModelDefaults).Quality);
    });

    /// <summary>The reply ends while a phone's Pause is on its way. A chat left paused would refuse the next message.</summary>
    [Fact]
    public Task PausingAChatThatJustFinishedLeavesItReady() => RunAsync(async () =>
    {
        var chat = new Chat { Messages = [new() { Role = "user", Content = "Go" }, new() { Role = "assistant", Content = "Done" }] };
        var store = new DataStore(new AppData { Settings = TestSettings(), Chats = [chat] });
        using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(), initializeCopilotOnStartup: false);

        var result = await new RemoteCommandRouter(store, main).ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.SetChatPaused).With("chatId", chat.Id.ToString()).With("paused", "true"),
            CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.False(chat.IsPaused);
    });

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-guid")]
    public Task MessageEditRequiresAnExplicitChatAndMessage(string? chatId) => RunAsync(async () =>
    {
        var message = new ChatMessage { Role = "user", Content = "Keep this message" };
        var chat = new Chat { Messages = [message] };
        var store = new DataStore(new AppData { Settings = TestSettings(), Chats = [chat] });
        using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(), initializeCopilotOnStartup: false);
        await main.OpenChatByIdAsync(chat.Id);
        main.ChatVM.PromptText = "Keep this draft";
        var command = new RemoteCommand(RemoteProtocol.Actions.EditMessage)
            .With("messageId", message.Id.ToString()).With("message", "Changed");
        if (chatId is not null)
            command.With("chatId", chatId);
        var result = await new RemoteCommandRouter(store, main).ExecuteAsync(command, CancellationToken.None);
        Assert.False(result.Ok);
        Assert.Same(message, Assert.Single(chat.Messages));
        Assert.Equal("Keep this message", message.Content);
        Assert.Equal("Keep this draft", main.ChatVM.PromptText);
    });

    [Fact]
    public Task MessageEditRejectsAssistantMessagesAndPreservesTheComposer() => RunAsync(async () =>
    {
        var answer = new ChatMessage { Role = "assistant", Content = "Keep this answer" };
        var chat = new Chat { Messages = [answer] };
        var store = new DataStore(new AppData { Settings = TestSettings(), Chats = [chat] });
        using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(), initializeCopilotOnStartup: false);
        await main.OpenChatByIdAsync(chat.Id);
        main.ChatVM.PromptText = "Keep this draft";
        var result = await new RemoteCommandRouter(store, main).ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.EditMessage).With("chatId", chat.Id.ToString())
                .With("messageId", answer.Id.ToString()).With("message", "Changed"),
            CancellationToken.None);
        Assert.False(result.Ok);
        Assert.Same(answer, Assert.Single(chat.Messages));
        Assert.Equal("Keep this answer", answer.Content);
        Assert.Equal("Keep this draft", main.ChatVM.PromptText);
    });

    [Fact]
    public Task APhoneEditsMyLumisMessageInPlace_NeverRewindingItsConversation() => RunAsync(async () =>
    {
        // An app from before My Lumi shows it as an ordinary chat, whose edit would cut everything after the message.
        var question = new ChatMessage { Role = "user", Content = "meet at 3?", SteerDelivery = MessageSteerState.Queued };
        var answer = new ChatMessage { Role = "assistant", Content = "Sure, 3 works" };
        var chat = new Chat { Title = "Pixel", IsCompanion = true, Messages = [question, answer] };
        var settings = TestSettings();
        settings.MyLumi = new MyLumiSettings { Enabled = true, ChatId = chat.Id };
        var store = new DataStore(new AppData { Settings = settings, Chats = [chat] });
        using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
            startBackgroundJobs: false, initializeCopilotOnStartup: false);
        await main.OpenChatByIdAsync(chat.Id);

        var result = await new RemoteCommandRouter(store, main).ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.EditMessage).With("chatId", chat.Id.ToString())
                .With("messageId", question.Id.ToString()).With("message", "meet at 4?"),
            CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal([question, answer], chat.Messages);
        Assert.Equal("meet at 4?", question.Content);
        Assert.NotNull(question.EditedAt);
    });

    [Fact]
    public Task MyLumiTurnedOffTakesNothingNewFromAPhone_ItsConversationStays() => RunAsync(async () =>
    {
        var earlier = new ChatMessage { Role = "user", Content = "earlier" };
        var chat = new Chat { Title = "Pixel", IsCompanion = true, Messages = [earlier] };
        var settings = TestSettings();
        settings.MyLumi = new MyLumiSettings { Enabled = false, ChatId = chat.Id };
        var store = new DataStore(new AppData { Settings = settings, Chats = [chat] });
        using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
            startBackgroundJobs: false, initializeCopilotOnStartup: false);
        var router = new RemoteCommandRouter(store, main);

        var sent = await router.ExecuteAsync(new RemoteCommand(RemoteProtocol.Actions.SendMessage)
            .With("chatId", chat.Id.ToString()).With("message", "hello?"), CancellationToken.None);
        var edited = await router.ExecuteAsync(new RemoteCommand(RemoteProtocol.Actions.EditMessage)
            .With("chatId", chat.Id.ToString()).With("messageId", earlier.Id.ToString()).With("message", "changed"),
            CancellationToken.None);

        Assert.False(sent.Ok);
        Assert.False(edited.Ok);
        Assert.Same(earlier, Assert.Single(chat.Messages));
        Assert.Equal("earlier", earlier.Content);
    });

    [Fact]
    public Task ThePhoneMeetsEditsAndReenablesTheSameMyLumiWithoutMovingTheDesktop() => RunAsync(async () =>
    {
        var settings = TestSettings();
        // No account on this isolated PC. The greeting cannot start a real Copilot request.
        settings.UseBYOKOnly = true;
        var desktopChat = new Chat { Title = "Desktop work", Messages = [new() { Role = "user", Content = "Working" }] };
        var store = new DataStore(new AppData { Settings = settings, Chats = [desktopChat] });
        using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
            startBackgroundJobs: false, initializeCopilotOnStartup: false);
        await main.OpenChatByIdAsync(desktopChat.Id);
        main.ChatVM.PromptText = "Keep this";
        var router = new RemoteCommandRouter(store, main);
        try
        {
            Assert.False(RemoteProjector.BuildMyLumiSettings(store).IsEnabled);
            var dismissed = await Send("dismiss_invite");
            Assert.True(dismissed.MyLumi?.IsInviteDismissed);
            var met = await Send("meet", command => command.With("name", " Nova ")
                .With("manner", "playful").With("glyph", "🦊").With("color", "sunset"));
            Assert.True(met.Ok, met.Error);
            var companion = Assert.Single(store.Data.Chats.Where(chat => chat.IsCompanion));
            Assert.Equal(companion.Id, met.ChatId);
            Assert.Null(companion.ProjectId);
            Assert.Equal("Nova", companion.Title);
            Assert.Same(desktopChat, main.ChatVM.CurrentChat);
            Assert.Equal("Keep this", main.ChatVM.PromptText);

            var repeated = await Send("meet", command => command.With("name", "Not a second profile"));
            Assert.Equal(companion.Id, repeated.ChatId);
            Assert.Equal("Nova", repeated.MyLumi?.Profile.Name);

            main.SettingsVM.UpdateAvailableModels(["gpt-6-luna"]);
            var renamed = await Send("edit", command => command.With("name", "Pixel")
                .With("manner", "crisp").With("model", "gpt-6-luna"));
            Assert.True(renamed.Ok, renamed.Error);
            Assert.Equal("Pixel", companion.Title);
            Assert.Equal("gpt-6-luna", main.SettingsVM.MyLumiModel);
            Assert.Equal("gpt-6-luna", companion.LastModelUsed);
            Assert.Equal("crisp", RemoteProjector.BuildMyLumiSettings(store).Profile.Personality);

            var job = new BackgroundJob { ChatId = companion.Id, IsEnabled = true };
            store.Data.BackgroundJobs.Add(job);
            main.MyLumi.EditProfileCommand.Execute(null);
            main.MyLumi.Draft.Name = "Stale desktop draft";
            var off = await Send("turn_off");
            Assert.False(off.MyLumi?.IsEnabled);
            Assert.False(job.IsEnabled);
            Assert.False(main.MyLumi.IsSetupOpen);
            await main.MyLumi.ConfirmSetupCommand.ExecuteAsync(null);
            Assert.False(settings.MyLumi.Enabled);
            Assert.False(job.IsEnabled);
            Assert.False((await Send("edit", command => command.With("name", "Stale draft"))).Ok);

            var back = await Send("meet");
            Assert.True(back.MyLumi?.IsEnabled);
            Assert.True(job.IsEnabled);
            Assert.Equal(companion.Id, back.ChatId);
            Assert.Equal("Pixel", back.MyLumi?.Profile.Name);
            Assert.Same(companion, Assert.Single(store.Data.Chats.Where(chat => chat.IsCompanion)));
            Assert.Same(desktopChat, main.ChatVM.CurrentChat);

            await main.OpenChatByIdAsync(companion.Id);
            Assert.Equal("gpt-6-luna", main.ChatVM.SelectedModel);
            Assert.Empty(settings.PreferredModel);
            var defaultModel = await Send("edit", command => command.With("model", ""));
            Assert.True(defaultModel.Ok, defaultModel.Error);
            Assert.Null(defaultModel.MyLumi?.Model);
            Assert.Null(companion.LastModelUsed);
            Assert.Null(main.ChatVM.ResolveSelectedModelForChat(companion));
        }
        finally
        {
            MyLumiProfile.Current.Load(new MyLumiSettings());
        }

        Task<RemoteCommandResult> Send(string operation, Func<RemoteCommand, RemoteCommand>? draft = null)
        {
            var command = new RemoteCommand(RemoteProtocol.Actions.ConfigureMyLumi).With("operation", operation);
            return router.ExecuteAsync(draft?.Invoke(command) ?? command, CancellationToken.None);
        }
    });

    [Fact]
    public Task ClearingChatsDoesNotAdvertiseADeletedMyLumiAndTheSavedProfileCanMeetAgain() => RunAsync(async () =>
    {
        var chat = new Chat { Title = "Pixel", IsCompanion = true };
        var settings = TestSettings();
        settings.UseBYOKOnly = true; // The replacement chat cannot start a real Copilot request.
        settings.MyLumi = new MyLumiSettings { Enabled = true, ChatId = chat.Id, Name = "Pixel" };
        var store = new DataStore(new AppData { Settings = settings, Chats = [chat] });
        using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
            startBackgroundJobs: false, initializeCopilotOnStartup: false);
        var router = new RemoteCommandRouter(store, main);
        try
        {
            main.SettingsVM.RequestDangerActionCommand.Execute(SettingsViewModel.DangerClearChats);
            main.SettingsVM.ConfirmDangerActionCommand.Execute(null);
            Assert.Empty(store.Data.Chats);

            var snapshot = RemoteProjector.BuildSnapshot(store, main, [], includeChatList: false,
                includeLibrary: false, scoped: true);
            var setup = Assert.IsType<RemoteMyLumiSettings>(snapshot.Settings.MyLumi);
            Assert.Null(setup.ChatId);
            Assert.False(setup.IsEnabled);
            Assert.False(setup.IsInviteDismissed);
            Assert.Equal("Pixel", setup.Profile.Name);
            Assert.False((await Send("edit")).Ok);
            Assert.Empty(store.Data.Chats);

            var met = await Send("meet");
            Assert.True(met.Ok, met.Error);
            var replacement = Assert.Single(store.Data.Chats);
            Assert.NotEqual(chat.Id, replacement.Id);
            Assert.True(replacement.IsCompanion);
            Assert.Equal(replacement.Id, met.ChatId);
            Assert.Equal("Pixel", replacement.Title);
        }
        finally
        {
            MyLumiProfile.Current.Load(new MyLumiSettings());
        }

        Task<RemoteCommandResult> Send(string operation) => router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.ConfigureMyLumi).With("operation", operation),
            CancellationToken.None);
    });

    [Fact]
    public Task MyLumiPhotoFromThePhoneIsBoundedAndResolvesNoPathFromTheRequest() => RunAsync(async () =>
    {
        var chat = new Chat { Title = "Pixel", IsCompanion = true };
        var settings = TestSettings();
        settings.MyLumi = new MyLumiSettings { Enabled = true, ChatId = chat.Id, Name = "Pixel" };
        var store = new DataStore(new AppData { Settings = settings, Chats = [chat] });
        using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
            startBackgroundJobs: false, initializeCopilotOnStartup: false);
        var router = new RemoteCommandRouter(store, main);
        using var pixels = new SkiaSharp.SKBitmap(320, 240);
        pixels.Erase(SkiaSharp.SKColors.CornflowerBlue);
        using var png = pixels.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        using var source = png.AsStream();
        var thumbnail = Assert.IsType<byte[]>(MyLumiPhoto.CreateThumbnail(source));
        using var preview = new MemoryStream(thumbnail, writable: false);
        Assert.True(MyLumiPhoto.IsThumbnail(preview));
        preview.Position = 0;
        Assert.NotNull(MyLumiPhoto.CreateThumbnail(preview, fromWire: true));
        string? savedPath = null;
        try
        {
            using var oversized = pixels.Encode(SkiaSharp.SKEncodedImageFormat.Webp, 82);
            var rejected = await SendAsync(Edit().With("name", "Do not save")
                .With("photo", Convert.ToBase64String(oversized.ToArray())));
            Assert.False(rejected.Ok);
            Assert.Equal("Pixel", chat.Title);
            Assert.Null(settings.MyLumi.AvatarImagePath);

            var accepted = await SendAsync(Edit().With("photo", Convert.ToBase64String(thumbnail)));
            Assert.True(accepted.Ok, accepted.Error);
            savedPath = settings.MyLumi.AvatarImagePath;
            Assert.True(File.Exists(savedPath));
            var wire = RemoteProjector.BuildMyLumiSettings(store);
            var encoded = Assert.IsType<byte[]>(wire.Photo);
            Assert.InRange(encoded.Length, 1, RemoteMyLumiSettings.PhotoBytesLimit);
            using var decoded = SkiaSharp.SKBitmap.Decode(encoded);
            Assert.Equal(RemoteMyLumiSettings.PhotoPixels, decoded.Width);
            Assert.Equal(decoded.Width, decoded.Height);
            var json = System.Text.Json.JsonSerializer.Serialize(wire, RemoteJsonContext.Default.RemoteMyLumiSettings);
            Assert.DoesNotContain("my-lumi-avatar", json);

            main.MyLumi.EditProfileCommand.Execute(null);
            main.MyLumi.Draft.Name = "Nova";
            var replaced = await SendAsync(Edit().With("glyph", "🦊"));
            Assert.Equal("🦊", replaced.MyLumi?.Profile.Glyph);
            Assert.Null(replaced.MyLumi?.Photo);
            Assert.True(File.Exists(savedPath)); // The open editor still previews it.
            await main.MyLumi.ConfirmSetupCommand.ExecuteAsync(null);
            Assert.Equal("Nova", chat.Title);
            Assert.Equal("🦊", settings.MyLumi.AvatarGlyph);
            Assert.Null(RemoteProjector.BuildMyLumiSettings(store).Photo);
            Assert.False(File.Exists(savedPath));

            main.MyLumi.EditProfileCommand.Execute(null);
            main.MyLumi.ChooseGlyphCommand.Execute(main.MyLumi.Glyphs.Single(glyph => glyph.Id == "🐱"));
            Assert.True((await SendAsync(Edit().With("name", "Mika").With("manner", "playful"))).Ok);
            await main.MyLumi.ConfirmSetupCommand.ExecuteAsync(null);
            Assert.Equal("Mika", chat.Title);
            Assert.Equal("playful", settings.MyLumi.Personality);
            Assert.Equal("🐱", settings.MyLumi.AvatarGlyph);
        }
        finally
        {
            MyLumiProfile.Current.Load(new MyLumiSettings());
            if (savedPath is not null && File.Exists(savedPath))
                File.Delete(savedPath);
        }

        RemoteCommand Edit() => new RemoteCommand(RemoteProtocol.Actions.ConfigureMyLumi).With("operation", "edit");
        Task<RemoteCommandResult> SendAsync(RemoteCommand command) => router.ExecuteAsync(command, CancellationToken.None);
    });

    [Fact]
    public Task PersistedMessageEditReceiptMakesAReplaySafeAfterRestart() => RunAsync(async () =>
    {
        var chat = new Chat { LastRemoteDeviceId = "phone", LastRemoteRequestId = "edit-request" };
        var store = new DataStore(new AppData { Settings = TestSettings(), Chats = [chat] });
        using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(), initializeCopilotOnStartup: false);
        var result = await new RemoteCommandRouter(store, main).ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.EditMessage)
            {
                AuthenticatedDeviceId = "phone", RequestId = "edit-request"
            }.With("chatId", chat.Id.ToString()).With("messageId", Guid.NewGuid().ToString()).With("message", "Already accepted"),
            CancellationToken.None);
        Assert.True(result.Ok, result.Error);
        Assert.Empty(chat.Messages);
    });

    [Fact]
    public Task PausedChatRejectsMessageEditsWithoutRemovingHistory() => RunAsync(async () =>
    {
        var message = new ChatMessage { Role = "user", Content = "Keep this message" };
        var chat = new Chat { IsPaused = true, Messages = [message] };
        var store = new DataStore(new AppData { Settings = TestSettings(), Chats = [chat] });
        using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(), initializeCopilotOnStartup: false);
        var result = await new RemoteCommandRouter(store, main).ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.EditMessage).With("chatId", chat.Id.ToString())
                .With("messageId", message.Id.ToString()).With("message", "Changed"),
            CancellationToken.None);
        Assert.False(result.Ok);
        Assert.Same(message, Assert.Single(chat.Messages));
        Assert.Equal("Keep this message", message.Content);
    });

    [Fact]
    public Task ConfigureChatReplacesAndClearsThePersistedAgentAcrossAgentSources() => RunAsync(async () =>
    {
        var agent = new LumiAgent { Name = "Lumi planner", SystemPrompt = "Plan." };
        var chat = new Chat { SdkAgentName = "Copilot planner" };
        var store = new DataStore(new AppData { Settings = TestSettings(), Agents = [agent], Chats = [chat] });
        using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
            startBackgroundJobs: false, initializeCopilotOnStartup: false);
        await main.OpenChatByIdAsync(chat.Id);
        var router = new RemoteCommandRouter(store, main);

        Task<RemoteCommandResult> Configure(string key, string value) => router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.ConfigureChat).With("chatId", chat.Id.ToString()).With(key, value),
            CancellationToken.None);

        var before = RemoteProjector.BuildStatus(store, main.ChatVM, chat);
        Assert.Equal("Copilot planner", before.AgentName);
        var cleared = await Configure("agent", "");
        Assert.True(cleared.Ok, cleared.Error);
        Assert.Null(chat.SdkAgentName);
        var confirmed = Assert.IsType<RemoteAgentSelection>(cleared.AgentSelection);
        Assert.Null(confirmed.Name);
        Assert.Equal(before.AgentSelectionVersion?.Epoch, confirmed.Version?.Epoch);
        Assert.True(confirmed.Version?.Sequence > before.AgentSelectionVersion?.Sequence);
        Assert.Null(RemoteProjector.BuildStatus(store, main.ChatVM, chat).AgentName);

        // Simulate opening a chat that already has a Copilot agent, then replace it by Lumi ID.
        main.ChatVM.SelectedSdkAgentName = "Copilot planner";
        var replaced = await Configure("agentId", agent.Id.ToString());
        Assert.True(replaced.Ok, replaced.Error);
        Assert.Null(chat.SdkAgentName);
        Assert.Equal(agent.Id, chat.AgentId);
        Assert.Equal(agent.Name, RemoteProjector.BuildStatus(store, main.ChatVM, chat).AgentName);
    });

    [Fact]
    public Task ConfigureChatDoesNotChangeTheTemporaryDesktopEditAgent() => RunAsync(async () =>
    {
        var chat = new Chat { SdkAgentName = "Saved agent" };
        var store = new DataStore(new AppData { Settings = TestSettings(), Chats = [chat] });
        using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
            startBackgroundJobs: false, initializeCopilotOnStartup: false);
        await main.OpenChatByIdAsync(chat.Id);
        main.ChatVM.IsEditingMessage = true;
        main.ChatVM.SelectedSdkAgentName = "Agent for the edit";

        var router = new RemoteCommandRouter(store, main);
        var result = await router.ExecuteAsync(new RemoteCommand(RemoteProtocol.Actions.ConfigureChat)
            .With("chatId", chat.Id.ToString()).With("agent", ""), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal(Loc.Get("Remote_AgentChangeWhileEditing"), result.Error);
        Assert.Equal("Saved agent", result.AgentSelection?.Name);
        Assert.Equal("Saved agent", chat.SdkAgentName);
        Assert.Equal("Agent for the edit", main.ChatVM.SelectedSdkAgentName);
        Assert.Equal("Saved agent", RemoteProjector.BuildStatus(store, main.ChatVM, chat).AgentName);
    });

    [Fact]
    public Task ConfigureChatPersistsAndValidatesRemoteRunOptions() => RunAsync(async () =>
    {
        var settings = TestSettings();
        settings.PreferredModel = "gpt-6-luna";
        var chat = new Chat { Title = "Remote Strategy", LastModelUsed = "gpt-6-luna" };
        var store = new DataStore(new AppData { Settings = settings, Chats = [chat] });
        using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
            startBackgroundJobs: false, initializeCopilotOnStartup: false);
        await main.OpenChatByIdAsync(chat.Id);
        var router = new RemoteCommandRouter(store, main);

        // Set Autopilot + Parallel on the chat draft.
        var combined = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.ConfigureChat)
                .With("chatId", chat.Id.ToString())
                .WithList("runOptions", [RemoteProtocol.RunOptions.Autopilot, RemoteProtocol.RunOptions.Parallel]),
            CancellationToken.None);
        Assert.True(combined.Ok, combined.Error);
        Assert.Equal(ChatRunOptions.Autopilot | ChatRunOptions.Parallel, chat.DraftRunOptions);
        Assert.Equal(ChatRunOptions.Autopilot | ChatRunOptions.Parallel, main.ChatVM.DraftRunOptions);

        // Reject combining Research with Autopilot.
        var invalid = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.ConfigureChat)
                .With("chatId", chat.Id.ToString())
                .WithList("runOptions", [RemoteProtocol.RunOptions.Autopilot, RemoteProtocol.RunOptions.Research]),
            CancellationToken.None);
        Assert.False(invalid.Ok);
        Assert.Equal(ChatRunOptions.Autopilot | ChatRunOptions.Parallel, chat.DraftRunOptions);

        // Reject Research when UseBYOKOnly is enabled without mutating other fields in the same request.
        settings.UseBYOKOnly = true;
        var blocked = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.ConfigureChat)
                .With("chatId", chat.Id.ToString())
                .With("model", "claude-sonnet-5")
                .With("runOptions", RemoteProtocol.RunOptions.Research),
            CancellationToken.None);
        Assert.False(blocked.Ok);
        Assert.Equal("gpt-6-luna", chat.LastModelUsed);
        Assert.Equal("gpt-6-luna", main.ChatVM.SelectedModel);

        // Clear draft options with an empty value.
        var cleared = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.ConfigureChat)
                .With("chatId", chat.Id.ToString())
                .With("runOptions", ""),
            CancellationToken.None);
        Assert.True(cleared.Ok, cleared.Error);
        Assert.Equal(ChatRunOptions.None, chat.DraftRunOptions);
    });

    [Fact]
    public Task SetupOnlyFusionEffortEditPersistsTheTierWithoutChangingDefaults() => RunAsync(async () =>
    {
        var settings = TestSettings();
        settings.PreferredModel = "gpt-6-luna";
        settings.ReasoningEffort = "low";
        var chat = new Chat { LastModelUsed = "auto:balance" };
        var store = new DataStore(new AppData { Settings = settings, Chats = [chat] });
        using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
            startBackgroundJobs: false, initializeCopilotOnStartup: false);
        var models = CopilotModelCatalog.BuildModels(CopilotModelCatalogTests.NativeCatalog());
        main.ChatVM.UpdateModelCapabilities(models);
        main.SettingsVM.UpdateModelCapabilities(models);
        await main.OpenChatByIdAsync(chat.Id);
        var router = new RemoteCommandRouter(store, main);
        var configured = await router.ExecuteAsync(new RemoteCommand(RemoteProtocol.Actions.ConfigureChat)
            .With("chatId", chat.Id.ToString()).With("useChatSetup", "true").With("quality", "Max"),
            CancellationToken.None);
        Assert.True(configured.Ok, configured.Error);
        Assert.Equal("auto:hydrafusion-max", main.ChatVM.SelectedModel);
        Assert.Equal("auto:hydrafusion-max", chat.LastModelUsed);
        Assert.Equal("auto:hydrafusion-max", main.ChatVM.ResolveSelectedModelForChat(chat));
        Assert.Equal("gpt-6-luna", settings.PreferredModel);
        Assert.Equal("low", settings.ReasoningEffort);
    });

    [Fact]
    public Task FusionEffortFromThePhoneSelectsANativeTierAndUnpinsTheWholeGroup() => RunAsync(async () =>
    {
        var settings = TestSettings();
        settings.PreferredModel = "gpt-6-luna";
        settings.ReasoningEffort = "low";
        settings.FavoriteModelIds = ["auto:hydrafusion-max"];
        var store = new DataStore(new AppData { Settings = settings });
        using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
            startBackgroundJobs: false, initializeCopilotOnStartup: false);
        var models = CopilotModelCatalog.BuildModels(CopilotModelCatalogTests.NativeCatalog());
        main.ChatVM.UpdateModelCapabilities(models);
        main.SettingsVM.UpdateModelCapabilities(models);
        main.ChatVM.ApplyAvailableModels(models.Select(model => model.Id).ToArray(), "gpt-6-luna");
        var router = new RemoteCommandRouter(store, main);
        var created = await router.ExecuteAsync(new RemoteCommand(RemoteProtocol.Actions.CreateChat)
            .With("model", "auto:balance").With("quality", "Max").With("open", "false"), CancellationToken.None);
        Assert.True(created.Ok, created.Error);
        var chat = Assert.Single(store.Data.Chats);
        Assert.Equal("auto:hydrafusion-max", chat.LastModelUsed);
        Assert.Null(chat.LastReasoningEffortUsed);
        Assert.Equal("low", settings.ReasoningEffort);

        var unpinned = await router.ExecuteAsync(new RemoteCommand(RemoteProtocol.Actions.PinModel)
            .With("model", "auto:balance").With("pinned", "false"), CancellationToken.None);
        Assert.True(unpinned.Ok, unpinned.Error);
        Assert.Empty(settings.FavoriteModelIds);
    });

    [Fact]
    public Task LaunchpadSetupCommands_KeepNameRetuneAndHideTheStartersTheRowShows() => RunAsync(async () =>
    {
        Loc.Load("en");
        var repo = CreateTempGitRepo();
        try
        {
            var project = new Project { Name = "Lumi", WorkingDirectory = repo };
            var (store, main) = LaunchpadRig(project);
            using var _ = main;
            var data = store.Data;
            var router = new RemoteCommandRouter(store, main);
            List<RemoteChatSetup> Row() => RemoteProjector.BuildNewChatExperience(store, main.ChatVM).Setups;
            async Task<RemoteCommandResult> Run(RemoteCommand command)
            {
                var result = await router.ExecuteAsync(command, CancellationToken.None);
                Assert.True(result.Ok, result.Error);
                return result;
            }

            var learned = Row().Single(setup => setup.ProjectId == project.Id);
            // A learned place starts on the default model: it is named back without one, and applying it starts GPT-6 Luna.
            Assert.Equal((false, true, "gpt-6-luna", false, true),
                (learned.UseWorktree, learned.IsDefaultModel, learned.Model, learned.IsKept, learned.CanHide));

            // The phone says what it wants, so asking twice keeps the starter once; it stands in for the place it was.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var kept = await Run(SetupCommand(RemoteProtocol.Actions.KeepSetup, learned).With("kept", "true"));
                Assert.Equal(Loc.Remote_SetupKept, kept.Message);
            }

            Assert.Equal((project.Id, false, (string?)null, (string?)null), PinOf(Assert.Single(data.PinnedSetups)));
            Assert.True(Assert.Single(Row(), setup => setup.ProjectId == project.Id).IsKept);
            var released = await Run(SetupCommand(RemoteProtocol.Actions.KeepSetup, learned).With("kept", "false"));
            Assert.Equal(Loc.Remote_SetupNotKept, released.Message);
            Assert.Empty(data.PinnedSetups);

            // Moving it into a worktree keeps it there; the folder's place is learned again beside it.
            var moved = await Run(SetupCommand(RemoteProtocol.Actions.RetuneSetup, learned).With("toWorktree", "true"));
            Assert.Equal(Loc.Remote_SetupChanged, moved.Message);
            Assert.Equal((project.Id, true, (string?)null, (string?)null), PinOf(Assert.Single(data.PinnedSetups)));
            Assert.Equal([(true, true), (false, false), (false, false)], Row().Select(setup => (setup.UseWorktree, setup.IsKept)));

            // A model of its own, a name and an icon; then back to the default model, the place's name and badge.
            var keptWorktree = Row()[0];
            await Run(SetupCommand(RemoteProtocol.Actions.RetuneSetup, keptWorktree).With("toModel", "auto:balance"));
            Assert.Equal((project.Id, true, "auto:balance", (string?)null), PinOf(Assert.Single(data.PinnedSetups)));
            keptWorktree = Row()[0];
            Assert.False(keptWorktree.IsDefaultModel);
            await Run(SetupCommand(RemoteProtocol.Actions.RetuneSetup, keptWorktree).With("toName", "UI dev").With("toIcon", "layers"));
            Assert.Equal(("UI dev", "layers"), (data.PinnedSetups[0].Name, data.PinnedSetups[0].Icon));
            Assert.Equal(("UI dev", "layers"), (Row()[0].Title, Row()[0].Icon));
            await Run(SetupCommand(RemoteProtocol.Actions.RetuneSetup, Row()[0]).With("toDefaultModel", "true")
                .With("toName", "").With("toIcon", ""));
            Assert.Equal((project.Id, true, (string?)null, (string?)null), PinOf(Assert.Single(data.PinnedSetups)));
            Assert.Equal(((string?)null, (string?)null), (data.PinnedSetups[0].Name, data.PinnedSetups[0].Icon));

            // Not suggested any more, the folder's place leaves the row; the kept starter stays.
            var folder = Row().Single(setup => setup is { ProjectId: not null, IsKept: false });
            var hidden = await Run(SetupCommand(RemoteProtocol.Actions.HideSetup, folder));
            Assert.Equal(Loc.Remote_SetupHidden, hidden.Message);
            Assert.Equal((project.Id, false, (string?)null, (string?)null), PinOf(Assert.Single(data.HiddenSetups)));
            Assert.Single(data.PinnedSetups);
            Assert.Equal([true, false], Row().Select(setup => setup.ProjectId is not null));

            // The phone's draft names its model and quality as its picker shows them, a fusion tier included, and keeps
            // its own model; a draft on this computer's default model keeps the default model.
            await Run(new RemoteCommand(RemoteProtocol.Actions.KeepSetup)
                .With("projectId", project.Id.ToString()).With("worktree", "false")
                .With("model", "auto:balance").With("quality", "Max").With("kept", "true").With("name", "Fusion"));
            await Run(new RemoteCommand(RemoteProtocol.Actions.KeepSetup)
                .With("projectId", project.Id.ToString()).With("worktree", "false")
                .With("model", "gpt-6-luna").With("quality", ModelSelectionHelper.EffortToDisplay("low")).With("kept", "true"));
            Assert.Equal(
                [
                    (project.Id, true, (string?)null, (string?)null),
                    (project.Id, false, "auto:hydrafusion-max", (string?)null),
                    (project.Id, false, (string?)null, (string?)null),
                ],
                data.PinnedSetups.Select(PinOf));
            Assert.Equal("Fusion", data.PinnedSetups[1].Name);
        }
        finally
        {
            TryDeleteDirectory(repo);
        }
    });

    [Fact]
    public Task LaunchpadSetupCommands_NameAKeptStarterByItsId_AndTuneItsEffort() => RunAsync(async () =>
    {
        Loc.Load("en");
        var project = new Project { Name = "Lumi" };
        var (store, main) = LaunchpadRig(project);
        using var _ = main;
        var data = store.Data;
        var low = ModelSelectionHelper.EffortToDisplay("low");
        // Two starters kept the same way, under names of their own.
        var uiDev = new LaunchpadSetupPin { ProjectId = project.Id, ModelId = "gpt-6-luna", Effort = "low", Name = "UI dev" };
        var review = new LaunchpadSetupPin { ProjectId = project.Id, ModelId = "gpt-6-luna", Effort = "low", Name = "Review" };
        data.PinnedSetups.AddRange([uiDev, review]);
        var router = new RemoteCommandRouter(store, main);
        List<RemoteChatSetup> Kept() => RemoteProjector.BuildNewChatExperience(store, main.ChatVM).Setups.Where(static setup => setup.IsKept).ToList();
        static RemoteCommand Named(string action, RemoteChatSetup setup) => SetupCommand(action, setup).With("id", setup.Id);
        async Task Run(RemoteCommand command)
        {
            var result = await router.ExecuteAsync(command, CancellationToken.None);
            Assert.True(result.Ok, result.Error);
        }

        // Both show, each named by its own id.
        var shown = Kept();
        Assert.Equal([uiDev.Id.ToString("N"), review.Id.ToString("N")], shown.Select(static setup => setup.Id));

        // Review onto Copilot Fusion, then its Max tier, then back on GPT-6 Luna at another effort, all from the row as the
        // phone first saw it: only Review changes, and only in what each command asks.
        await Run(Named(RemoteProtocol.Actions.RetuneSetup, shown[1]).With("toModel", "auto:balance"));
        await Run(Named(RemoteProtocol.Actions.RetuneSetup, shown[1]).With("toQuality", "Max"));
        Assert.Equal(("auto:hydrafusion-max", (string?)null, "Review"), (review.ModelId, review.Effort, review.Name));
        Assert.Equal(("gpt-6-luna", "low", "UI dev"), (uiDev.ModelId, uiDev.Effort, uiDev.Name));
        await Run(Named(RemoteProtocol.Actions.RetuneSetup, shown[1]).With("toModel", "gpt-6-luna")
            .With("toQuality", ModelSelectionHelper.EffortToDisplay("high")));
        Assert.Equal(("gpt-6-luna", "high"), (review.ModelId, review.Effort));
        await Run(Named(RemoteProtocol.Actions.RetuneSetup, shown[1]).With("toQuality", low));
        Assert.Equal(("gpt-6-luna", "low"), (review.ModelId, review.Effort));

        // Of two kept the same way, the one named goes.
        await Run(Named(RemoteProtocol.Actions.KeepSetup, shown[0]).With("kept", "false"));
        Assert.Equal([review], data.PinnedSetups);

        // One let go is gone: a change to it is refused, and letting it go again is harmless.
        var refused = await router.ExecuteAsync(Named(RemoteProtocol.Actions.RetuneSetup, shown[0]).With("toName", "Again"),
            CancellationToken.None);
        Assert.False(refused.Ok);
        Assert.Equal(Loc.Remote_SetupUnavailable, refused.Error);
        await Run(Named(RemoteProtocol.Actions.KeepSetup, shown[0]).With("kept", "false"));
        Assert.Equal([review], data.PinnedSetups);

        // Kept on a model this computer no longer offers, Review shows on the default model; renamed from the phone, it
        // keeps that model for when it's back.
        review.ModelId = "retired-model";
        var retired = Assert.Single(Kept());
        Assert.True(retired.IsDefaultModel);
        await Run(Named(RemoteProtocol.Actions.RetuneSetup, retired).With("toName", "Old review").With("toIcon", "bug"));
        Assert.Equal(("retired-model", "low", "Old review", "bug"), (review.ModelId, review.Effort, review.Name, review.Icon));
    });

    [Fact]
    public Task LaunchpadSetupCommands_AddTheNewStarterSheetsStarter_BesideAnyKeptTheSameWay_OnTheModelChosenForIt() => RunAsync(async () =>
    {
        Loc.Load("en");
        var project = new Project { Name = "Lumi" };
        var (store, main) = LaunchpadRig(project);
        using var _ = main;
        var data = store.Data;
        // New chats start on GPT-6 Luna, and Research is kept in Lumi on the default model.
        data.Settings.PreferredModel = "gpt-6-luna";
        data.PinnedSetups.Add(new LaunchpadSetupPin { ProjectId = project.Id, Name = "Research" });
        var router = new RemoteCommandRouter(store, main);
        async Task Run(RemoteCommand command)
        {
            var result = await router.ExecuteAsync(command, CancellationToken.None);
            Assert.True(result.Ok, result.Error);
        }

        RemoteCommand NewStarter() => new RemoteCommand(RemoteProtocol.Actions.KeepSetup)
            .With("projectId", project.Id.ToString()).With("worktree", "false").With("kept", "true");

        // Made in Lumi on the default model, it joins Research rather than renaming it, and asked twice it is kept once.
        await Run(NewStarter().With("name", "Fixes").With("icon", "bug"));
        await Run(NewStarter().With("name", "Fixes").With("icon", "bug"));
        // Made on the model new chats start on now, chosen for it, it keeps that model when the default moves.
        await Run(NewStarter().With("model", "gpt-6-luna").With("quality", ModelSelectionHelper.EffortToDisplay("low"))
            .With("ownModel", "true").With("name", "Luna low").With("icon", ""));
        Assert.Equal(
            [
                ("Research", (string?)null, (string?)null, (string?)null),
                ("Fixes", "bug", null, null),
                ("Luna low", null, "gpt-6-luna", "low"),
            ],
            data.PinnedSetups.Select(static pin => (pin.Name, pin.Icon, pin.ModelId, pin.Effort)));

        // An icon Lumi doesn't draw is refused, and nothing changes.
        var refused = await router.ExecuteAsync(NewStarter().With("name", "Odd").With("icon", "not-an-icon"), CancellationToken.None);
        Assert.False(refused.Ok);
        Assert.Equal(3, data.PinnedSetups.Count);
    });

    [Fact]
    public Task LaunchpadSetupCommands_ReadThePhonesQualityInTheDesktopsLanguage() => RunAsync(async () =>
    {
        var repo = CreateTempGitRepo();
        Loc.Load("he");
        try
        {
            var project = new Project { Name = "Lumi", WorkingDirectory = repo };
            var (store, main) = LaunchpadRig(project);
            using var _ = main;
            // New chats start on Auto here, so a draft on GPT-6 Luna is a starter on a model of its own.
            store.Data.Settings.PreferredModel = "auto";
            // The phone's picker shows the desktop's words for the effort, not its id.
            var quality = ModelSelectionHelper.EffortToDisplay("low");
            Assert.False(string.Equals(quality, "low", StringComparison.OrdinalIgnoreCase));
            var kept = await new RemoteCommandRouter(store, main).ExecuteAsync(new RemoteCommand(RemoteProtocol.Actions.KeepSetup)
                .With("projectId", project.Id.ToString()).With("worktree", "true")
                .With("model", "gpt-6-luna").With("quality", quality).With("kept", "true"), CancellationToken.None);
            Assert.True(kept.Ok, kept.Error);
            Assert.Equal((project.Id, true, "gpt-6-luna", "low"), PinOf(Assert.Single(store.Data.PinnedSetups)));
        }
        finally
        {
            Loc.Load("en");
            TryDeleteDirectory(repo);
        }
    });

    [Fact]
    public Task LaunchpadSetupCommands_KeepAPhoneDraftOnTheDefaultModel_OnTheDefaultModel_EvenOneWithoutEfforts() => RunAsync(async () =>
    {
        Loc.Load("en");
        var project = new Project { Name = "Notes" };
        var (store, main) = LaunchpadRig(project);
        using var _ = main;
        // New chats start on Auto, which has no efforts, so the phone's picker names no quality for its draft.
        store.Data.Settings.PreferredModel = "auto";
        var router = new RemoteCommandRouter(store, main);
        var draft = await router.ExecuteAsync(new RemoteCommand(RemoteProtocol.Actions.KeepSetup)
            .With("projectId", project.Id.ToString()).With("worktree", "false")
            .With("model", "auto").With("quality", "").With("kept", "true"), CancellationToken.None);
        Assert.True(draft.Ok, draft.Error);
        // A starter the row names with Auto as a model of its own keeps it.
        var own = await router.ExecuteAsync(new RemoteCommand(RemoteProtocol.Actions.KeepSetup)
            .With("projectId", project.Id.ToString()).With("worktree", "false")
            .With("model", "auto").With("kept", "true"), CancellationToken.None);
        Assert.True(own.Ok, own.Error);

        Assert.Equal(
            [(project.Id, false, (string?)null, (string?)null), (project.Id, false, "auto", (string?)null)],
            store.Data.PinnedSetups.Select(PinOf));
    });

    [Fact]
    public Task LaunchpadSetupCommands_RefuseWhatThisComputerCannotStartAndChangeNothing() => RunAsync(async () =>
    {
        Loc.Load("en");
        var repo = CreateTempGitRepo();
        try
        {
            var project = new Project { Name = "Lumi", WorkingDirectory = repo };
            var notes = new Project { Name = "Notes" };
            var (store, main) = LaunchpadRig(project, notes);
            using var _ = main;
            var router = new RemoteCommandRouter(store, main);
            var row = RemoteProjector.BuildNewChatExperience(store, main.ChatVM).Setups;
            var learned = row.Single(setup => setup.ProjectId == project.Id);
            var justChat = row.Single(setup => setup.ProjectId is null && setup.AgentId is null);

            await Refused(new RemoteCommand(RemoteProtocol.Actions.KeepSetup)
                .With("projectId", Guid.NewGuid().ToString()).With("kept", "true"), Loc.Remote_SetupUnavailable);
            await Refused(new RemoteCommand(RemoteProtocol.Actions.HideSetup)
                .With("agentId", Guid.NewGuid().ToString()), Loc.Remote_SetupUnavailable);
            // Just chat is always offered.
            await Refused(SetupCommand(RemoteProtocol.Actions.HideSetup, justChat), Loc.Remote_SetupUnavailable);
            await Refused(SetupCommand(RemoteProtocol.Actions.KeepSetup, learned),
                Loc.Get("Remote_ArgumentRequired", "kept"));
            await Refused(new RemoteCommand(RemoteProtocol.Actions.RetuneSetup)
                .With("projectId", notes.Id.ToString()).With("toWorktree", "true"), Loc.Remote_SetupUnavailable);
            await Refused(SetupCommand(RemoteProtocol.Actions.RetuneSetup, learned)
                .With("toModel", "not-a-model"), Loc.Remote_ModelUnavailable);
            await Refused(SetupCommand(RemoteProtocol.Actions.RetuneSetup, learned)
                .With("toIcon", "not-an-icon"), Loc.Get("Remote_ArgumentInvalid", "toIcon"));
            await Refused(SetupCommand(RemoteProtocol.Actions.RetuneSetup, learned)
                .With("toDefaultModel", "true"), Loc.Remote_NothingToConfigure);
            await Refused(SetupCommand(RemoteProtocol.Actions.RetuneSetup, learned), Loc.Remote_NothingToConfigure);
            await Refused(new RemoteCommand(RemoteProtocol.Actions.UseStarter).With("id", "not-a-starter"),
                Loc.Get("Remote_ArgumentInvalid", "id"));

            Assert.Empty(store.Data.PinnedSetups);
            Assert.Empty(store.Data.HiddenSetups);
            Assert.Empty(store.Data.StarterUses);

            async Task Refused(RemoteCommand command, string error)
            {
                var result = await router.ExecuteAsync(command, CancellationToken.None);
                Assert.False(result.Ok, command.Action);
                Assert.Equal(error, result.Error);
            }
        }
        finally
        {
            TryDeleteDirectory(repo);
        }
    });

    [Fact]
    public Task LaunchpadSetupCommands_KeepAndNameJustChat_WhichStandsInForItself() => RunAsync(async () =>
    {
        Loc.Load("en");
        var settings = TestSettings();
        settings.PreferredModel = "gpt-6-luna";
        settings.ReasoningEffort = "high";
        // The user's chats outside projects, on whatever model: they teach Just chat, which follows the default model.
        var data = new AppData { Settings = settings };
        data.Chats.AddRange(Enumerable.Range(1, 2).Select(daysAgo => new Chat
        {
            Title = $"Chat {daysAgo}",
            LastModelUsed = "gpt-6-luna",
            LastReasoningEffortUsed = "low",
            MessageCount = 6,
            CreatedAt = DateTimeOffset.Now.AddDays(-daysAgo),
            UpdatedAt = DateTimeOffset.Now.AddDays(-daysAgo)
        }));
        var store = new DataStore(data);
        using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
            startBackgroundJobs: false, initializeCopilotOnStartup: false);
        var models = CopilotModelCatalog.BuildModels(CopilotModelCatalogTests.NativeCatalog());
        main.ChatVM.UpdateModelCapabilities(models);
        main.SettingsVM.UpdateModelCapabilities(models);
        main.ChatVM.ApplyAvailableModels(models.Select(model => model.Id).ToArray(), "gpt-6-luna");
        var router = new RemoteCommandRouter(store, main);
        var justChat = Assert.Single(RemoteProjector.BuildNewChatExperience(store, main.ChatVM).Setups);
        Assert.Equal((Loc.Launchpad_JustChat, true, "gpt-6-luna", "high", false),
            (justChat.Title, justChat.IsDefaultModel, justChat.Model, justChat.Effort, justChat.CanHide));

        var kept = await router.ExecuteAsync(SetupCommand(RemoteProtocol.Actions.KeepSetup, justChat)
            .With("kept", "true").With("name", "Ideas"), CancellationToken.None);
        Assert.True(kept.Ok, kept.Error);
        var pin = Assert.Single(data.PinnedSetups);
        Assert.Equal(((Guid?)null, (Guid?)null, (string?)null, "Ideas"), (pin.ProjectId, pin.AgentId, pin.ModelId, pin.Name));
        var ideas = Assert.Single(RemoteProjector.BuildNewChatExperience(store, main.ChatVM).Setups);
        Assert.Equal(("Ideas", true), (ideas.Title, ideas.IsKept));

        var released = await router.ExecuteAsync(SetupCommand(RemoteProtocol.Actions.KeepSetup, ideas).With("kept", "false"),
            CancellationToken.None);
        Assert.True(released.Ok, released.Error);
        Assert.Empty(data.PinnedSetups);
        Assert.Equal(Loc.Launchpad_JustChat, Assert.Single(RemoteProjector.BuildNewChatExperience(store, main.ChatVM).Setups).Title);
    });

    [Fact]
    public Task UseStarter_TeachesForYouTheUsersHabitInThatProject() => RunAsync(async () =>
    {
        Loc.Load("en");
        var project = new Project { Name = "Trips" };
        var (store, main) = LaunchpadRig(project);
        using var _ = main;
        var router = new RemoteCommandRouter(store, main);
        for (var pick = 0; pick < 2; pick++)
        {
            var used = await router.ExecuteAsync(new RemoteCommand(RemoteProtocol.Actions.UseStarter)
                .With("id", "plan.trip").With("projectId", project.Id.ToString()), CancellationToken.None);
            Assert.True(used.Ok, used.Error);
            Assert.Equal(Loc.Remote_StarterNoted, used.Message);
        }

        // A project this computer no longer has counts as no project.
        var elsewhere = await router.ExecuteAsync(new RemoteCommand(RemoteProtocol.Actions.UseStarter)
            .With("id", "learn.quiz").With("projectId", Guid.NewGuid().ToString()), CancellationToken.None);
        Assert.True(elsewhere.Ok, elsewhere.Error);

        Assert.Equal([("plan.trip", (Guid?)project.Id, 2), ("learn.quiz", (Guid?)null, 1)],
            store.Data.StarterUses.Select(use => (use.Id, use.ProjectId, use.Count)));
        var forYou = RemoteProjector.BuildNewChatExperience(store, main.ChatVM).Scopes
            .Single(scope => scope.ProjectId == project.Id).ForYou;
        Assert.Equal("plan.trip", forYou[0].Id);
        Assert.Equal(Loc.Launchpad_ReasonHabit, forYou[0].Reason);
    });

    [Fact]
    public Task InteractiveEditsSaveWithoutOpeningAnotherDesktopChat() => RunAsync(async () =>
    {
        var current = new Chat { Title = "Current" };
        var answer = new ChatMessage
        {
            Role = "assistant",
            Content = "```checklist\n{\"id\":\"prep\",\"title\":\"Prep\",\"items\":[{\"id\":\"one\",\"label\":\"First step\"}]}\n```"
        };
        var target = new Chat { Title = "Target" };
        target.Messages.Add(answer);
        var store = new DataStore(new AppData { Settings = TestSettings(), Chats = [current, target] });
        using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(), initializeCopilotOnStartup: false);
        await main.OpenChatByIdAsync(current.Id);
        var router = new RemoteCommandRouter(store, main);
        var state = new StrataTheme.Controls.InteractiveState { CheckedIds = ["one"] }.ToJson();
        var result = await router.ExecuteAsync(new RemoteCommand(RemoteProtocol.Actions.UpdateInteraction)
            .With("chatId", target.Id.ToString()).With("messageId", answer.Id.ToString())
            .With("blockId", "prep").With("state", state), CancellationToken.None);
        Assert.True(result.Ok, result.Error);
        Assert.Equal(current.Id, main.ChatVM.CurrentChat!.Id);
        Assert.Equal(state, answer.InteractionStates!["prep"]);
        Assert.Single(target.Messages);
    });

    [Fact]
    public Task InteractiveCommandRejectsUnknownIdsAndDoesNotStartWork() => RunAsync(async () =>
    {
        var chat = new Chat();
        var store = new DataStore(new AppData { Settings = TestSettings(), Chats = [chat] });
        using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(), initializeCopilotOnStartup: false);
        var router = new RemoteCommandRouter(store, main);
        var result = await router.ExecuteAsync(new RemoteCommand(RemoteProtocol.Actions.UpdateInteraction)
            .With("chatId", chat.Id.ToString()).With("messageId", Guid.NewGuid().ToString())
            .With("blockId", "missing").With("state", "{}").With("action", "execute"), CancellationToken.None);
        Assert.False(result.Ok);
        Assert.Empty(chat.Messages);
    });

    /// <summary>
    /// A phone's pin is the desktop's own: the model joins the PC's favorites after those already
    /// pinned, in the order every picker lists them; pinning twice is harmless, unpinning removes it,
    /// and only a model the PC offers can be pinned.
    /// </summary>
    [Fact]
    public Task PinModelSetsTheDesktopsFavorites() => RunAsync(async () =>
    {
        var settings = TestSettings();
        settings.FavoriteModelIds = ["claude-opus-5"];
        var store = new DataStore(new AppData { Settings = settings });
        using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(), initializeCopilotOnStartup: false);
        main.ChatVM.ApplyAvailableModels(["gpt-5.4", "claude-opus-5", "auto"], "gpt-5.4");
        var router = new RemoteCommandRouter(store, main);
        var saves = 0;
        store.IndexSaved += () => saves++;

        Task<RemoteCommandResult> Pin(string? model, string? pinned) => router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.PinModel).With("model", model).With("pinned", pinned),
            CancellationToken.None);

        var pinned = await Pin("gpt-5.4", "true");
        Assert.True(pinned.Ok, pinned.Error);
        Assert.Equal(1, saves);
        Assert.True((await Pin("gpt-5.4", "True")).Ok);
        Assert.Equal(["claude-opus-5", "gpt-5.4"], settings.FavoriteModelIds);
        Assert.Equal(["claude-opus-5", "gpt-5.4", "auto"],
            ModelOptionCatalog.OrderPinnedFirst(main.ChatVM.AvailableModels, settings.FavoriteModelIds));

        Assert.True((await Pin("claude-opus-5", "false")).Ok);
        Assert.Equal(["gpt-5.4"], settings.FavoriteModelIds);

        var unknown = await Pin("retired-model", "true");
        Assert.False(unknown.Ok);
        Assert.Equal(Loc.Remote_ModelUnavailable, unknown.Error);
        Assert.False((await Pin("", "true")).Ok);
        Assert.False((await Pin("auto", null)).Ok);
        Assert.Equal(["gpt-5.4"], settings.FavoriteModelIds);
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task PausedChatRejectsSendSteerAndStopAndSend(bool steer, bool stopAndSend) => RunAsync(async () =>
    {
        Loc.Load("en");
        var chat = new Chat { IsPaused = true };
        var store = new DataStore(new AppData { Settings = TestSettings(), Chats = [chat] });
        using var main = new MainViewModel(
            store, TestCopilot.Shared, new UpdateService(), initializeCopilotOnStartup: false);
        var router = new RemoteCommandRouter(store, main);
        var command = new RemoteCommand(RemoteProtocol.Actions.SendMessage)
            .With("chatId", chat.Id.ToString())
            .With("message", "must wait")
            .With("steer", steer.ToString())
            .With("stopAndSend", stopAndSend.ToString());

        var result = await router.ExecuteAsync(command, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal(Loc.Get("Chat_PausedSendBlocked"), result.Error);
        Assert.True(chat.IsPaused);
        Assert.Empty(chat.Messages);
    });

    [Fact]
    public Task PersistedRemoteReceiptShortCircuitsARetryAfterRestart() => RunAsync(async () =>
    {
        var chat = new Chat
        {
            Title = "Accepted",
            LastRemoteDeviceId = "phone-1",
            LastRemoteRequestId = "request-1"
        };
        var dataStore = new DataStore(new AppData
        {
            Settings = TestSettings(),
            Chats = [chat]
        });
        using var main = new MainViewModel(
            dataStore,
            TestCopilot.Shared,
            new UpdateService(),
            initializeCopilotOnStartup: false);
        var started = false;
        var router = new RemoteCommandRouter(
            dataStore,
            main,
            (_, _, _, _, _, _) =>
            {
                started = true;
                return Task.FromResult<string?>(null);
            });
        var command = new RemoteCommand(RemoteProtocol.Actions.SendMessage)
        {
            AuthenticatedDeviceId = "phone-1",
            RequestId = "request-1"
        }.With("message", "continue").With("newChat", "true");

        var result = await router.ExecuteAsync(command, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(chat.Id, result.ChatId);
        Assert.False(started);
        Assert.Single(dataStore.Data.Chats);
    });

    [Fact]
    public Task AcceptedRemoteReceiptMarksTheChatIndexDirtyBeforeAcknowledgement() => RunAsync(async () =>
    {
        var chat = new Chat { Title = "Existing", LastModelUsed = "auto", MessageCount = 1 };
        chat.Messages.Add(new ChatMessage { Role = "user", Content = "previous" });
        var dataStore = new DataStore(new AppData
        {
            Settings = TestSettings(),
            Chats = [chat]
        });
        using var main = new MainViewModel(
            dataStore,
            TestCopilot.Shared,
            new UpdateService(),
            initializeCopilotOnStartup: false);
        await main.OpenChatByIdAsync(chat.Id);
        var dirtyBefore = DirtyChatVersion(dataStore, chat.Id);
        var dirtyAtAcceptance = dirtyBefore;
        using var cancellation = new CancellationTokenSource();

        try
        {
            await main.ChatVM.SendExternalMessageAsync(
                chat,
                "continue",
                "Lumi Mobile",
                cancellation.Token,
                onAccepted: () =>
                {
                    dirtyAtAcceptance = DirtyChatVersion(dataStore, chat.Id);
                    cancellation.Cancel();
                },
                remoteDeviceId: "phone-1",
                remoteRequestId: "request-2");
        }
        catch (OperationCanceledException)
        {
            // Cancellation is triggered at the exact acceptance boundary so no model request starts.
        }

        Assert.Equal("phone-1", chat.LastRemoteDeviceId);
        Assert.Equal("request-2", chat.LastRemoteRequestId);
        Assert.True(
            dirtyAtAcceptance > dirtyBefore,
            $"expected acceptance to mark the index dirty; before={dirtyBefore}, accepted={dirtyAtAcceptance}");
    });

    [Fact]
    public Task AnExternalSendRetiresTheSavedSuggestionsOfTheReplyItMovesPast() => RunAsync(async () =>
    {
        // A phone shows a chat's saved suggestions even while the PC has its transcript unloaded, so a
        // message from a phone or a job must retire them just as one typed on the desktop does.
        var answer = new ChatMessage { Role = "assistant", Content = "The change is ready." };
        var chat = new Chat
        {
            Title = "Existing", LastModelUsed = "auto", MessageCount = 2,
            FollowUpSuggestionAssistantMessageId = answer.Id,
            FollowUpSuggestions = ["Show the diff", "Run the tests"]
        };
        chat.Messages.Add(new ChatMessage { Role = "user", Content = "previous" });
        chat.Messages.Add(answer);
        var dataStore = new DataStore(new AppData { Settings = TestSettings(), Chats = [chat] });
        using var main = new MainViewModel(
            dataStore,
            TestCopilot.Shared,
            new UpdateService(),
            initializeCopilotOnStartup: false);
        await main.OpenChatByIdAsync(chat.Id);
        using var cancellation = new CancellationTokenSource();

        try
        {
            await main.ChatVM.SendExternalMessageAsync(
                chat,
                "continue",
                "Lumi Mobile",
                cancellation.Token,
                onAccepted: () => cancellation.Cancel(),
                remoteDeviceId: "phone-1",
                remoteRequestId: "request-3");
        }
        catch (OperationCanceledException)
        {
            // Cancellation is triggered at the acceptance boundary so no model request starts.
        }

        Assert.Empty(chat.FollowUpSuggestions);
        Assert.Null(chat.FollowUpSuggestionAssistantMessageId);
    });

    [Fact]
    public Task OpeningAChatMarksItReadWithoutChangingTheDesktopSurface() => RunAsync(async () =>
    {
        MainViewModel? main = null;
        try
        {
            var current = new Chat { Title = "Current" };
            var target = new Chat { Title = "Unread", HasUnreadMessages = true };
            var dataStore = new DataStore(new AppData
            {
                Settings = TestSettings(),
                Chats = [current, target]
            });
            main = new MainViewModel(
                dataStore,
                TestCopilot.Shared,
                new UpdateService(),
                initializeCopilotOnStartup: false);
            await main.OpenChatByIdAsync(current.Id);
            var dirtyBefore = DirtyChatVersion(dataStore, target.Id);
            var router = new RemoteCommandRouter(dataStore, main);

            current.HasUnreadMessages = true;
            var implicitRead = await router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.OpenChat),
                CancellationToken.None);
            Assert.False(implicitRead.Ok);
            Assert.True(current.HasUnreadMessages);

            var result = await router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.OpenChat)
                    .With("chatId", target.Id.ToString()),
                CancellationToken.None);

            Assert.True(result.Ok, result.Error);
            Assert.False(target.HasUnreadMessages);
            Assert.True(DirtyChatVersion(dataStore, target.Id) > dirtyBefore);
            Assert.Equal(current.Id, main.ChatVM.CurrentChat?.Id);
        }
        finally
        {
            main?.Dispose();
        }
    });

    [Fact]
    public Task DelayedReadAcknowledgementDoesNotClearNewerUnreadActivity() => RunAsync(async () =>
    {
        MainViewModel? main = null;
        try
        {
            var chat = new Chat
            {
                Title = "Unread",
                HasUnreadMessages = true,
                Messages =
                [
                    new ChatMessage { Role = "user", Content = "Question" },
                    new ChatMessage { Role = "assistant", Content = "New answer" }
                ]
            };
            var dataStore = new DataStore(new AppData
            {
                Settings = TestSettings(),
                Chats = [chat]
            });
            main = new MainViewModel(
                dataStore,
                TestCopilot.Shared,
                new UpdateService(),
                initializeCopilotOnStartup: false);
            var router = new RemoteCommandRouter(dataStore, main);

            var result = await router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.OpenChat)
                    .With("chatId", chat.Id.ToString())
                    .With("readThroughMessageCount", "1"),
                CancellationToken.None);

            Assert.True(result.Ok, result.Error);
            Assert.True(result.HasUnreadMessages);
            Assert.True(chat.HasUnreadMessages);
        }
        finally
        {
            main?.Dispose();
        }
    });

    [Fact]
    public Task AReadAcknowledgementCanOnlyClearTheMobileMarkItSaw() => RunAsync(async () =>
    {
        var chat = new Chat { Title = "Read later", MessageCount = 2, HasUnreadMessages = true };
        var store = new DataStore(new AppData { Chats = [chat], Settings = TestSettings() });
        using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
            initializeCopilotOnStartup: false);
        var router = new RemoteCommandRouter(store, main);
        Task<RemoteCommandResult> Execute(RemoteCommand command) =>
            router.ExecuteAsync(command, CancellationToken.None);
        RemoteCommand SetUnread() => new RemoteCommand(RemoteProtocol.Actions.SetChatUnread)
            .With("chatId", chat.Id.ToString()).With("isUnread", "true");
        RemoteCommand OpenChat() => new RemoteCommand(RemoteProtocol.Actions.OpenChat)
            .With("chatId", chat.Id.ToString()).With("readThroughMessageCount", "2");
        RemoteCommand Acknowledge(Guid? mark = null) => OpenChat().With("mobileUnreadMark", mark?.ToString());

        Assert.False((await Execute(new RemoteCommand(RemoteProtocol.Actions.SetChatUnread)
            .With("isUnread", "true"))).Ok);
        Assert.False((await Execute(SetUnread().With("isUnread", "invalid"))).Ok);
        Assert.Null(chat.MobileUnreadMark);
        Assert.True((await Execute(SetUnread())).Ok);
        var firstMark = Assert.IsType<Guid>(chat.MobileUnreadMark);
        Assert.False((await Execute(OpenChat())).Ok); // An older phone treats Ok as a cleared mark.
        Assert.True((await Execute(Acknowledge())).HasUnreadMessages == true);
        Assert.True(chat.HasUnreadMessages);

        Assert.True((await Execute(SetUnread())).Ok);
        var secondMark = Assert.IsType<Guid>(chat.MobileUnreadMark);
        Assert.NotEqual(firstMark, secondMark);
        Assert.True((await Execute(Acknowledge(firstMark))).HasUnreadMessages == true);
        Assert.False((await Execute(Acknowledge(secondMark))).HasUnreadMessages);
        Assert.False(chat.HasUnreadMessages);

        // A phone already showing this chat can still have a read in flight when the PC marks it unread.
        var delayedRead = Acknowledge();
        main.MarkChatUnreadCommand.Execute(chat);
        Assert.True((await Execute(delayedRead)).HasUnreadMessages);
        var desktopMark = Assert.IsType<Guid>(chat.MobileUnreadMark);
        Assert.False((await Execute(Acknowledge(desktopMark))).HasUnreadMessages);
    });

    [Fact]
    public Task StartedWorktreeChatRejectsRemoteProjectChanges() => RunAsync(async () =>
    {
        MainViewModel? main = null;
        try
        {
            var originalProject = new Project { Name = "Original" };
            var otherProject = new Project { Name = "Other" };
            var chat = new Chat
            {
                Title = "Started worktree",
                ProjectId = originalProject.Id,
                WorktreePath = @"C:\worktrees\started",
                MessageCount = 1
            };
            var dataStore = new DataStore(new AppData
            {
                Settings = TestSettings(),
                Projects = [originalProject, otherProject],
                Chats = [chat]
            });
            main = new MainViewModel(
                dataStore,
                TestCopilot.Shared,
                new UpdateService(),
                initializeCopilotOnStartup: false);
            await main.OpenChatByIdAsync(chat.Id);
            var router = new RemoteCommandRouter(dataStore, main);

            var result = await router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.ConfigureChat)
                    .With("chatId", chat.Id.ToString())
                    .With("projectId", otherProject.Id.ToString()),
                CancellationToken.None);

            Assert.False(result.Ok);
            Assert.Equal(originalProject.Id, chat.ProjectId);
            Assert.Equal(@"C:\worktrees\started", chat.WorktreePath);
        }
        finally
        {
            main?.Dispose();
        }
    });

    [Fact]
    public Task StartedWorktreeSendRejectsProjectChangesBeforeStartingTheTurn() => RunAsync(async () =>
    {
        MainViewModel? main = null;
        try
        {
            var originalProject = new Project { Name = "Original" };
            var otherProject = new Project { Name = "Other" };
            var chat = new Chat
            {
                Title = "Started worktree",
                ProjectId = originalProject.Id,
                WorktreePath = @"C:\worktrees\started",
                MessageCount = 1
            };
            var dataStore = new DataStore(new AppData
            {
                Settings = TestSettings(),
                Projects = [originalProject, otherProject],
                Chats = [chat]
            });
            main = new MainViewModel(
                dataStore,
                TestCopilot.Shared,
                new UpdateService(),
                initializeCopilotOnStartup: false);
            await main.OpenChatByIdAsync(chat.Id);
            var started = false;
            var router = new RemoteCommandRouter(
                dataStore,
                main,
                (_, _, _, _, _, _) =>
                {
                    started = true;
                    return Task.FromResult<string?>(null);
                });

            var result = await router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                    .With("chatId", chat.Id.ToString())
                    .With("message", "continue")
                    .With("projectId", otherProject.Id.ToString()),
                CancellationToken.None);

            Assert.False(result.Ok);
            Assert.False(started);
            Assert.Equal(originalProject.Id, chat.ProjectId);
            Assert.Equal(@"C:\worktrees\started", chat.WorktreePath);
        }
        finally
        {
            main?.Dispose();
        }
    });

    [Fact]
    public Task StartedWorktreeSendRejectsStaleLocalIntent() => RunAsync(async () =>
    {
        MainViewModel? main = null;
        try
        {
            var project = new Project { Name = "Code" };
            var chat = new Chat
            {
                Title = "Started worktree",
                ProjectId = project.Id,
                WorktreePath = @"C:\worktrees\started",
                MessageCount = 1
            };
            var dataStore = new DataStore(new AppData
            {
                Settings = TestSettings(),
                Projects = [project],
                Chats = [chat]
            });
            main = new MainViewModel(
                dataStore,
                TestCopilot.Shared,
                new UpdateService(),
                initializeCopilotOnStartup: false);
            await main.OpenChatByIdAsync(chat.Id);
            var started = false;
            var router = new RemoteCommandRouter(
                dataStore,
                main,
                (_, _, _, _, _, _) =>
                {
                    started = true;
                    return Task.FromResult<string?>(null);
                });

            var result = await router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                    .With("chatId", chat.Id.ToString())
                    .With("message", "continue")
                    .With("worktree", "false"),
                CancellationToken.None);

            Assert.False(result.Ok);
            Assert.False(started);
            Assert.Equal(@"C:\worktrees\started", chat.WorktreePath);
        }
        finally
        {
            main?.Dispose();
        }
    });

    [Fact]
    public Task FirstTurnReservationBlocksACompetingDesktopSend() => RunAsync(async () =>
    {
        MainViewModel? main = null;
        try
        {
            var chat = new Chat { Title = "Empty" };
            var dataStore = new DataStore(new AppData
            {
                Settings = TestSettings(),
                Chats = [chat]
            });
            main = new MainViewModel(
                dataStore,
                TestCopilot.Shared,
                new UpdateService(),
                initializeCopilotOnStartup: false);
            await main.OpenChatByIdAsync(chat.Id);
            var startEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseStart = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var router = new RemoteCommandRouter(
                dataStore,
                main,
                async (_, _, _, _, _, _) =>
                {
                    startEntered.TrySetResult();
                    await releaseStart.Task;
                    return null;
                });

            var remoteSend = router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                    .With("chatId", chat.Id.ToString())
                    .With("message", "phone send"),
                CancellationToken.None);
            await startEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(main.ChatVM.IsChatBusy(chat.Id));

            main.ChatVM.PromptText = "desktop send";
            await main.ChatVM.SendMessageCommand.ExecuteAsync(null);

            Assert.Empty(chat.Messages);
            Assert.Equal("desktop send", main.ChatVM.PromptText);

            releaseStart.TrySetResult();
            var result = await remoteSend;
            Assert.True(result.Ok, result.Error);
        }
        finally
        {
            main?.Dispose();
        }
    });

    [Fact]
    public Task FirstTurnReservationBlocksDesktopProjectChanges() => RunAsync(async () =>
    {
        MainViewModel? main = null;
        ChatViewModel.ExternalSendReservation? reservation = null;
        try
        {
            var originalProject = new Project { Name = "Original" };
            var otherProject = new Project { Name = "Other" };
            var chat = new Chat { Title = "Empty", ProjectId = originalProject.Id };
            var dataStore = new DataStore(new AppData
            {
                Settings = TestSettings(),
                Projects = [originalProject, otherProject],
                Chats = [chat]
            });
            main = new MainViewModel(
                dataStore,
                TestCopilot.Shared,
                new UpdateService(),
                initializeCopilotOnStartup: false);
            await main.OpenChatByIdAsync(chat.Id);
            reservation = main.ChatVM.TryReserveExternalSend(chat.Id);
            Assert.NotNull(reservation);
            Assert.True(main.ChatVM.OwnsAnyLiveChat());

            main.ChatVM.SetProjectId(otherProject.Id);
            main.ChatVM.ClearProjectId();

            Assert.Equal(originalProject.Id, chat.ProjectId);
        }
        finally
        {
            reservation?.Dispose();
            main?.Dispose();
        }
    });

    [Fact]
    public Task StopCancelsAReservedFirstTurnBeforeItStarts() => RunAsync(async () =>
    {
        MainViewModel? main = null;
        ChatViewModel.ExternalSendReservation? reservation = null;
        try
        {
            var chat = new Chat { Title = "Empty" };
            var dataStore = new DataStore(new AppData
            {
                Settings = TestSettings(),
                Chats = [chat]
            });
            main = new MainViewModel(
                dataStore,
                TestCopilot.Shared,
                new UpdateService(),
                initializeCopilotOnStartup: false);
            await main.OpenChatByIdAsync(chat.Id);
            reservation = main.ChatVM.TryReserveExternalSend(chat.Id);
            Assert.NotNull(reservation);
            var router = new RemoteCommandRouter(dataStore, main);

            var result = await router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.StopGeneration)
                    .With("chatId", chat.Id.ToString()),
                CancellationToken.None);

            Assert.True(result.Ok, result.Error);
            Assert.True(reservation.IsCancellationRequested);
            Assert.Empty(chat.Messages);
        }
        finally
        {
            reservation?.Dispose();
            main?.Dispose();
        }
    });

    [Fact]
    public Task CanceledPreflightRemovesTheWorktreeItCreated() => RunAsync(async () =>
    {
        var repo = CreateTempGitRepo();
        MainViewModel? main = null;
        string? createdPath = null;
        try
        {
            var project = new Project { Name = "Code", WorkingDirectory = repo };
            var chat = new Chat { Title = "Empty", ProjectId = project.Id };
            var dataStore = new DataStore(new AppData
            {
                Settings = TestSettings(),
                Projects = [project],
                Chats = [chat]
            });
            main = new MainViewModel(
                dataStore,
                TestCopilot.Shared,
                new UpdateService(),
                initializeCopilotOnStartup: false);
            await main.OpenChatByIdAsync(chat.Id);
            var startEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseStart = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var router = new RemoteCommandRouter(
                dataStore,
                main,
                async (_, targetChat, _, _, _, _) =>
                {
                    createdPath = targetChat.WorktreePath;
                    startEntered.TrySetResult();
                    await releaseStart.Task;
                    return "The pending turn start was canceled.";
                });

            var send = router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                    .With("chatId", chat.Id.ToString())
                    .With("message", "phone send")
                    .With("worktree", "true"),
                CancellationToken.None);
            await startEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(createdPath);
            Assert.True(Directory.Exists(createdPath));

            var stop = await router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.StopGeneration)
                    .With("chatId", chat.Id.ToString()),
                CancellationToken.None);
            Assert.True(stop.Ok, stop.Error);
            releaseStart.TrySetResult();

            var sendResult = await send;
            Assert.False(sendResult.Ok);
            Assert.Null(chat.WorktreePath);
            Assert.False(Directory.Exists(createdPath));
        }
        finally
        {
            main?.Dispose();
            if (createdPath is not null && Directory.Exists(createdPath))
                await GitService.RemoveWorktreeAsync(repo, createdPath);
            TryDeleteDirectory(repo);
        }
    });

    [Fact]
    public Task CanceledPreflightDoesNotRemoveAPreexistingDeterministicWorktree() => RunAsync(async () =>
    {
        var repo = CreateTempGitRepo();
        MainViewModel? main = null;
        string? existingPath = null;
        try
        {
            var project = new Project { Name = "Code", WorkingDirectory = repo };
            var chat = new Chat { Title = "Empty", ProjectId = project.Id };
            var branchName = $"lumi/{chat.Id:N}"[..13];
            existingPath = await GitService.CreateWorktreeAsync(repo, branchName);
            Assert.NotNull(existingPath);
            var dataStore = new DataStore(new AppData
            {
                Settings = TestSettings(),
                Projects = [project],
                Chats = [chat]
            });
            main = new MainViewModel(
                dataStore,
                TestCopilot.Shared,
                new UpdateService(),
                initializeCopilotOnStartup: false);
            await main.OpenChatByIdAsync(chat.Id);
            var startEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseStart = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var router = new RemoteCommandRouter(
                dataStore,
                main,
                async (_, _, _, _, _, _) =>
                {
                    startEntered.TrySetResult();
                    await releaseStart.Task;
                    return "The pending turn start was canceled.";
                });

            var send = router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                    .With("chatId", chat.Id.ToString())
                    .With("message", "phone send")
                    .With("worktree", "true"),
                CancellationToken.None);
            await startEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var stop = await router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.StopGeneration)
                    .With("chatId", chat.Id.ToString()),
                CancellationToken.None);
            Assert.True(stop.Ok, stop.Error);
            releaseStart.TrySetResult();
            var sendResult = await send;

            Assert.False(sendResult.Ok);
            Assert.True(Directory.Exists(existingPath));
        }
        finally
        {
            main?.Dispose();
            if (existingPath is not null && Directory.Exists(existingPath))
                await GitService.RemoveWorktreeAsync(repo, existingPath);
            TryDeleteDirectory(repo);
        }
    });

    [Fact]
    public Task AcceptedTurnIsNotRejectedWhenProjectChangesAfterAcceptance() => RunAsync(async () =>
    {
        var repo = CreateTempGitRepo();
        MainViewModel? main = null;
        string? createdPath = null;
        try
        {
            var originalProject = new Project { Name = "Original", WorkingDirectory = repo };
            var otherProject = new Project { Name = "Other", WorkingDirectory = repo };
            var chat = new Chat { Title = "Empty", ProjectId = originalProject.Id };
            var dataStore = new DataStore(new AppData
            {
                Settings = TestSettings(),
                Projects = [originalProject, otherProject],
                Chats = [chat]
            });
            main = new MainViewModel(
                dataStore,
                TestCopilot.Shared,
                new UpdateService(),
                initializeCopilotOnStartup: false);
            await main.OpenChatByIdAsync(chat.Id);
            var router = new RemoteCommandRouter(
                dataStore,
                main,
                (_, targetChat, _, _, _, _) =>
                {
                    createdPath = targetChat.WorktreePath;
                    targetChat.ProjectId = otherProject.Id;
                    return Task.FromResult<string?>(null);
                });

            var result = await router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                    .With("chatId", chat.Id.ToString())
                    .With("message", "phone send")
                    .With("worktree", "true"),
                CancellationToken.None);

            Assert.True(result.Ok, result.Error);
            Assert.NotNull(createdPath);
            Assert.True(Directory.Exists(createdPath));
            Assert.Equal(createdPath, chat.WorktreePath);
        }
        finally
        {
            main?.Dispose();
            if (createdPath is not null && Directory.Exists(createdPath))
                await GitService.RemoveWorktreeAsync(repo, createdPath);
            TryDeleteDirectory(repo);
        }
    });

    [Fact]
    public Task RejectedProjectDirectoryChangeBeforeAcceptanceRemovesOwnedWorktree() => RunAsync(async () =>
    {
        var originalRepo = CreateTempGitRepo();
        var otherRepo = CreateTempGitRepo();
        MainViewModel? main = null;
        string? createdPath = null;
        try
        {
            var project = new Project { Name = "Code", WorkingDirectory = originalRepo };
            var chat = new Chat { Title = "Empty", ProjectId = project.Id };
            var dataStore = new DataStore(new AppData
            {
                Settings = TestSettings(),
                Projects = [project],
                Chats = [chat]
            });
            main = new MainViewModel(
                dataStore,
                TestCopilot.Shared,
                new UpdateService(),
                initializeCopilotOnStartup: false);
            await main.OpenChatByIdAsync(chat.Id);
            var router = new RemoteCommandRouter(
                dataStore,
                main,
                (_, targetChat, _, _, _, _) =>
                {
                    createdPath = targetChat.WorktreePath;
                    project.WorkingDirectory = otherRepo;
                    return Task.FromResult<string?>("The chat project changed while its turn was starting.");
                });

            var result = await router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                    .With("chatId", chat.Id.ToString())
                    .With("message", "phone send")
                    .With("worktree", "true"),
                CancellationToken.None);

            Assert.False(result.Ok);
            Assert.NotNull(createdPath);
            Assert.False(Directory.Exists(createdPath));
            Assert.Null(chat.WorktreePath);
        }
        finally
        {
            main?.Dispose();
            if (createdPath is not null && Directory.Exists(createdPath))
                await GitService.RemoveWorktreeAsync(originalRepo, createdPath);
            TryDeleteDirectory(originalRepo);
            TryDeleteDirectory(otherRepo);
        }
    });

    [Fact]
    public Task CanceledPreflightKeepsAWorktreeThatBecameDirty() => RunAsync(async () =>
    {
        var repo = CreateTempGitRepo();
        MainViewModel? main = null;
        string? createdPath = null;
        try
        {
            var project = new Project { Name = "Code", WorkingDirectory = repo };
            var chat = new Chat { Title = "Empty", ProjectId = project.Id };
            var dataStore = new DataStore(new AppData
            {
                Settings = TestSettings(),
                Projects = [project],
                Chats = [chat]
            });
            main = new MainViewModel(
                dataStore,
                TestCopilot.Shared,
                new UpdateService(),
                initializeCopilotOnStartup: false);
            await main.OpenChatByIdAsync(chat.Id);
            var startEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseStart = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var router = new RemoteCommandRouter(
                dataStore,
                main,
                async (_, targetChat, _, _, _, _) =>
                {
                    createdPath = targetChat.WorktreePath;
                    startEntered.TrySetResult();
                    await releaseStart.Task;
                    return "The pending turn start was canceled.";
                });

            var send = router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                    .With("chatId", chat.Id.ToString())
                    .With("message", "phone send")
                    .With("worktree", "true"),
                CancellationToken.None);
            await startEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(createdPath);
            await File.WriteAllTextAsync(Path.Combine(createdPath, "keep.txt"), "user change");

            var stop = await router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.StopGeneration)
                    .With("chatId", chat.Id.ToString()),
                CancellationToken.None);
            Assert.True(stop.Ok, stop.Error);
            releaseStart.TrySetResult();

            var sendResult = await send;
            Assert.False(sendResult.Ok);
            Assert.Contains("kept", sendResult.Error, StringComparison.OrdinalIgnoreCase);
            Assert.True(Directory.Exists(createdPath));
            Assert.Equal(createdPath, chat.WorktreePath);
        }
        finally
        {
            main?.Dispose();
            if (createdPath is not null && Directory.Exists(createdPath))
                await GitService.RemoveWorktreeAsync(repo, createdPath);
            TryDeleteDirectory(repo);
        }
    });

    [Fact]
    public Task CanceledPreflightKeepsAWorktreeReferencedByAnotherChat() => RunAsync(async () =>
    {
        var repo = CreateTempGitRepo();
        MainViewModel? main = null;
        string? createdPath = null;
        try
        {
            var project = new Project { Name = "Code", WorkingDirectory = repo };
            var chat = new Chat { Title = "Empty", ProjectId = project.Id };
            var dataStore = new DataStore(new AppData
            {
                Settings = TestSettings(),
                Projects = [project],
                Chats = [chat]
            });
            main = new MainViewModel(
                dataStore,
                TestCopilot.Shared,
                new UpdateService(),
                initializeCopilotOnStartup: false);
            await main.OpenChatByIdAsync(chat.Id);
            var startEntered = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseStart = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var router = new RemoteCommandRouter(
                dataStore,
                main,
                async (_, targetChat, _, _, _, _) =>
                {
                    createdPath = targetChat.WorktreePath;
                    startEntered.TrySetResult();
                    await releaseStart.Task;
                    return "The pending turn start was canceled.";
                });

            var send = router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                    .With("chatId", chat.Id.ToString())
                    .With("message", "phone send")
                    .With("worktree", "true"),
                CancellationToken.None);
            await startEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(createdPath);
            dataStore.Data.Chats.Add(new Chat
            {
                Title = "Shared",
                ProjectId = project.Id,
                WorktreePath = createdPath
            });

            var stop = await router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.StopGeneration)
                    .With("chatId", chat.Id.ToString()),
                CancellationToken.None);
            Assert.True(stop.Ok, stop.Error);
            releaseStart.TrySetResult();

            var sendResult = await send;
            Assert.False(sendResult.Ok);
            Assert.Contains("another chat", sendResult.Error, StringComparison.OrdinalIgnoreCase);
            Assert.True(Directory.Exists(createdPath));
            Assert.Equal(createdPath, chat.WorktreePath);
        }
        finally
        {
            main?.Dispose();
            if (createdPath is not null && Directory.Exists(createdPath))
                await GitService.RemoveWorktreeAsync(repo, createdPath);
            TryDeleteDirectory(repo);
        }
    });

    [Fact]
    public Task CleanupReservationBlocksNewAssociationsAndCanRestoreItsOwner() => RunAsync(() =>
    {
        var worktreePath = Path.Combine(Path.GetTempPath(), $"lumi-cleanup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(worktreePath);
        try
        {
            var owner = new Chat { Title = "Owner", WorktreePath = worktreePath };
            var other = new Chat { Title = "Other" };
            var dataStore = new DataStore(new AppData { Chats = [owner, other] });

            using var reservation = dataStore.TryReserveWorktreeCleanup(
                owner,
                worktreePath,
                out var isShared);

            Assert.NotNull(reservation);
            Assert.False(isShared);
            Assert.Null(owner.WorktreePath);
            Assert.True(dataStore.IsWorktreeCleanupReserved(worktreePath));
            Assert.False(dataStore.TrySetChatWorktreePath(other, worktreePath));
            Assert.True(reservation.RestoreOwnerAssociation());
            Assert.Equal(Path.GetFullPath(worktreePath), Path.GetFullPath(owner.WorktreePath!));
        }
        finally
        {
            TryDeleteDirectory(worktreePath);
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task ReservedFirstTurnBlocksDesktopAndRemoteDeletion() => RunAsync(async () =>
    {
        MainViewModel? main = null;
        ChatViewModel.ExternalSendReservation? reservation = null;
        try
        {
            var chat = new Chat { Title = "Empty" };
            var dataStore = new DataStore(new AppData
            {
                Settings = TestSettings(),
                Chats = [chat]
            });
            main = new MainViewModel(
                dataStore,
                TestCopilot.Shared,
                new UpdateService(),
                initializeCopilotOnStartup: false);
            await main.OpenChatByIdAsync(chat.Id);
            reservation = main.ChatVM.TryReserveExternalSend(chat.Id);
            Assert.NotNull(reservation);

            main.DeleteChatCommand.Execute(chat);
            Assert.Contains(chat, dataStore.Data.Chats);

            var router = new RemoteCommandRouter(dataStore, main);
            var result = await router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.DeleteChat)
                    .With("chatId", chat.Id.ToString()),
                CancellationToken.None);

            Assert.False(result.Ok);
            Assert.Contains("first turn", result.Error, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(chat, dataStore.Data.Chats);
        }
        finally
        {
            reservation?.Dispose();
            main?.Dispose();
        }
    });

    [Fact]
    public Task CreatingUnassignedChatIgnoresTheDesktopProjectFilter() => RunAsync(async () =>
    {
        var project = new Project { Name = "Lumi" };
        var store = new DataStore(new AppData { Settings = TestSettings(), Projects = [project] });
        using var main = new MainViewModel(
            store, TestCopilot.Shared, new UpdateService(), initializeCopilotOnStartup: false);
        main.SelectProjectFilterCommand.Execute(project);
        string? projectAtSend = null;
        var started = false;
        var router = new RemoteCommandRouter(store, main, (owner, _, _, _, _, _) =>
        {
            started = true;
            projectAtSend = owner.GetCurrentProjectName();
            return Task.FromResult<string?>(null);
        });

        var result = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                .With("newChat", "true")
                .With("message", "Start without a project"),
            CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.True(started);
        Assert.Null(Assert.Single(store.Data.Chats).ProjectId);
        Assert.Null(projectAtSend);
        Assert.Equal(project.Id, main.ChatVM.ActiveProjectFilterId);
    });

    [Fact]
    public Task CreatingSendCanCreateAWorktreeBeforeTheTurnStarts() => RunAsync(async () =>
    {
        var repo = CreateTempGitRepo();
        MainViewModel? main = null;
        string? worktreePath = null;
        try
        {
            var project = new Project { Name = "Code", WorkingDirectory = repo };
            var dataStore = new DataStore(new AppData
            {
                Settings = TestSettings(),
                Projects = [project]
            });
            main = new MainViewModel(
                dataStore,
                TestCopilot.Shared,
                new UpdateService(),
                initializeCopilotOnStartup: false);
            var router = new RemoteCommandRouter(
                dataStore,
                main,
                (_, chat, _, _, _, _) =>
                {
                    worktreePath = chat.WorktreePath;
                    return Task.FromResult<string?>(null);
                });

            var result = await router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                    .With("newChat", "true")
                    .With("message", "fix the build")
                    .With("projectId", project.Id.ToString())
                    .With("worktree", "true"),
                CancellationToken.None);

            Assert.True(result.Ok, result.Error);
            Assert.NotNull(worktreePath);
            Assert.True(Directory.Exists(worktreePath));
            Assert.Equal(worktreePath, Assert.Single(dataStore.Data.Chats).WorktreePath);
        }
        finally
        {
            if (main is not null)
                main.Dispose();
            if (worktreePath is not null)
                await GitService.RemoveWorktreeAsync(repo, worktreePath);
            TryDeleteDirectory(repo);
        }
    });

    [Fact]
    public Task RetryingAnEmptyCreatedChatCanStillCreateItsRequestedWorktree() => RunAsync(async () =>
    {
        var repo = CreateTempGitRepo();
        MainViewModel? main = null;
        string? worktreePath = null;
        try
        {
            var project = new Project { Name = "Code", WorkingDirectory = repo };
            var chat = new Chat { Title = "Retry", ProjectId = project.Id };
            var dataStore = new DataStore(new AppData
            {
                Settings = TestSettings(),
                Projects = [project],
                Chats = [chat]
            });
            main = new MainViewModel(
                dataStore,
                TestCopilot.Shared,
                new UpdateService(),
                initializeCopilotOnStartup: false);
            await main.OpenChatByIdAsync(chat.Id);
            var router = new RemoteCommandRouter(
                dataStore,
                main,
                (_, targetChat, _, _, _, _) =>
                {
                    worktreePath = targetChat.WorktreePath;
                    return Task.FromResult<string?>(null);
                });

            var result = await router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                    .With("chatId", chat.Id.ToString())
                    .With("message", "retry")
                    .With("worktree", "true"),
                CancellationToken.None);

            Assert.True(result.Ok, result.Error);
            Assert.NotNull(worktreePath);
            Assert.True(Directory.Exists(worktreePath));
            Assert.Equal(worktreePath, chat.WorktreePath);
        }
        finally
        {
            if (main is not null)
                main.Dispose();
            if (worktreePath is not null)
                await GitService.RemoveWorktreeAsync(repo, worktreePath);
            TryDeleteDirectory(repo);
        }
    });

    [Fact]
    public Task SelectingLocalForAnEmptyChatRemovesItsExistingWorktree() => RunAsync(async () =>
    {
        var repo = CreateTempGitRepo();
        MainViewModel? main = null;
        string? worktreePath = null;
        try
        {
            worktreePath = await GitService.CreateWorktreeAsync(repo, "lumi/test-local");
            Assert.NotNull(worktreePath);
            var project = new Project { Name = "Code", WorkingDirectory = repo };
            var chat = new Chat
            {
                Title = "Empty",
                ProjectId = project.Id,
                WorktreePath = worktreePath
            };
            var dataStore = new DataStore(new AppData
            {
                Settings = TestSettings(),
                Projects = [project],
                Chats = [chat]
            });
            main = new MainViewModel(
                dataStore,
                TestCopilot.Shared,
                new UpdateService(),
                initializeCopilotOnStartup: false);
            await main.OpenChatByIdAsync(chat.Id);
            var router = new RemoteCommandRouter(
                dataStore,
                main,
                (_, _, _, _, _, _) => Task.FromResult<string?>(null));

            var result = await router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                    .With("chatId", chat.Id.ToString())
                    .With("message", "run locally")
                    .With("worktree", "false"),
                CancellationToken.None);

            Assert.True(result.Ok, result.Error);
            Assert.Null(chat.WorktreePath);
            Assert.True(Directory.Exists(worktreePath));
        }
        finally
        {
            if (main is not null)
                main.Dispose();
            if (worktreePath is not null)
                await GitService.RemoveWorktreeAsync(repo, worktreePath);
            TryDeleteDirectory(repo);
        }
    });

    [Fact]
    public Task SelectingLocalClearsAMissingPersistedWorktreeReference() => RunAsync(async () =>
    {
        MainViewModel? main = null;
        var repo = CreateTempGitRepo();
        try
        {
            var project = new Project { Name = "Code", WorkingDirectory = repo };
            var chat = new Chat
            {
                Title = "Empty",
                ProjectId = project.Id,
                WorktreePath = Path.Combine(repo, "missing-worktree")
            };
            var dataStore = new DataStore(new AppData
            {
                Settings = TestSettings(),
                Projects = [project],
                Chats = [chat]
            });
            main = new MainViewModel(
                dataStore,
                TestCopilot.Shared,
                new UpdateService(),
                initializeCopilotOnStartup: false);
            await main.OpenChatByIdAsync(chat.Id);
            var router = new RemoteCommandRouter(
                dataStore,
                main,
                (_, _, _, _, _, _) => Task.FromResult<string?>(null));

            var result = await router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                    .With("chatId", chat.Id.ToString())
                    .With("message", "run locally")
                    .With("worktree", "false"),
                CancellationToken.None);

            Assert.True(result.Ok, result.Error);
            Assert.Null(chat.WorktreePath);
        }
        finally
        {
            main?.Dispose();
            TryDeleteDirectory(repo);
        }
    });

    [Fact]
    public Task ChangingProjectAndKeepingWorktreeCreatesItInTheNewRepository() => RunAsync(async () =>
    {
        var oldRepo = CreateTempGitRepo();
        var newRepo = CreateTempGitRepo();
        MainViewModel? main = null;
        string? oldWorktree = null;
        string? newWorktree = null;
        try
        {
            oldWorktree = await GitService.CreateWorktreeAsync(oldRepo, "lumi/old-project");
            Assert.NotNull(oldWorktree);
            var oldProject = new Project { Name = "Old", WorkingDirectory = oldRepo };
            var newProject = new Project { Name = "New", WorkingDirectory = newRepo };
            var chat = new Chat
            {
                Title = "Empty",
                ProjectId = oldProject.Id,
                WorktreePath = oldWorktree
            };
            var dataStore = new DataStore(new AppData
            {
                Settings = TestSettings(),
                Projects = [oldProject, newProject],
                Chats = [chat]
            });
            main = new MainViewModel(
                dataStore,
                TestCopilot.Shared,
                new UpdateService(),
                initializeCopilotOnStartup: false);
            await main.OpenChatByIdAsync(chat.Id);
            var router = new RemoteCommandRouter(
                dataStore,
                main,
                (_, targetChat, _, _, _, _) =>
                {
                    newWorktree = targetChat.WorktreePath;
                    return Task.FromResult<string?>(null);
                });

            var result = await router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                    .With("chatId", chat.Id.ToString())
                    .With("message", "switch project")
                    .With("projectId", newProject.Id.ToString())
                    .With("worktree", "true"),
                CancellationToken.None);

            Assert.True(result.Ok, result.Error);
            Assert.Equal(newProject.Id, chat.ProjectId);
            Assert.NotNull(newWorktree);
            Assert.NotEqual(oldWorktree, newWorktree);
            Assert.True(Directory.Exists(oldWorktree));
            Assert.True(Directory.Exists(newWorktree));
        }
        finally
        {
            main?.Dispose();
            if (oldWorktree is not null)
                await GitService.RemoveWorktreeAsync(oldRepo, oldWorktree);
            if (newWorktree is not null)
                await GitService.RemoveWorktreeAsync(newRepo, newWorktree);
            TryDeleteDirectory(oldRepo);
            TryDeleteDirectory(newRepo);
        }
    });

    [Fact]
    public Task HubSendUsesAnOffscreenOwnerWithoutChangingTheHostsDraftOrDefaults() => RunAsync(async () =>
    {
        var settings = TestSettings();
        settings.PreferredModel = "gpt-6.1-sol";
        var store = new DataStore(new AppData { Settings = settings });
        using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(), initializeCopilotOnStartup: false);
        main.ChatVM.PromptText = "Visible draft";
        var originalModel = settings.PreferredModel;
        var router = new RemoteCommandRouter(store, main, (owner, chat, message, _, _, _) =>
        {
            Assert.NotSame(main.ChatVM, owner);
            Assert.Same(chat, owner.CurrentChat);
            Assert.False(owner.IsDisplayedSurface);
            Assert.Equal("Remote message", message);
            return Task.FromResult<string?>(null);
        });
        var command = new RemoteCommand(RemoteProtocol.Actions.SendMessage) { KeepHostInBackground = true };
        var result = await router.ExecuteAsync(command.With("newChat", "true").With("message", "Remote message")
            .With("model", "gpt-6-luna"), default);
        Assert.True(result.Ok, result.Error);
        Assert.Null(main.ChatVM.CurrentChat);
        Assert.Equal("Visible draft", main.ChatVM.PromptText);
        Assert.Equal(originalModel, settings.PreferredModel);
        var ambiguous = new RemoteCommand(RemoteProtocol.Actions.SendMessage) { KeepHostInBackground = true };
        Assert.False((await router.ExecuteAsync(ambiguous.With("message", "No destination"), default)).Ok);
        Assert.Single(store.Data.Chats);
    });

    [Fact]
    public Task InvalidProjectDefaultDoesNotBreakTheFirstSend() => RunAsync(async () =>
    {
        MainViewModel? main = null;
        var directory = Path.Combine(Path.GetTempPath(), $"lumi-not-git-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var project = new Project
            {
                Name = "Not Git",
                WorkingDirectory = directory,
                DefaultNewChatsUseWorktree = true
            };
            var dataStore = new DataStore(new AppData
            {
                Settings = TestSettings(),
                Projects = [project]
            });
            main = new MainViewModel(
                dataStore,
                TestCopilot.Shared,
                new UpdateService(),
                initializeCopilotOnStartup: false);
            var router = new RemoteCommandRouter(
                dataStore,
                main,
                (_, _, _, _, _, _) => Task.FromResult<string?>(null));

            var result = await router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                    .With("newChat", "true")
                    .With("message", "hello")
                    .With("projectId", project.Id.ToString()),
                CancellationToken.None);

            Assert.True(result.Ok, result.Error);
            Assert.Null(Assert.Single(dataStore.Data.Chats).WorktreePath);
        }
        finally
        {
            main?.Dispose();
            TryDeleteDirectory(directory);
        }
    });

    [Fact]
    public Task SendUsesTheDetachedChatOwnerWithoutChangingTheMainSurface() => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync();
        ChatViewModel? startedOn = null;
        var router = new RemoteCommandRouter(
            rig.DataStore,
            rig.Main,
            (owner, _, _, _, _, _) =>
            {
                startedOn = owner;
                return Task.FromResult<string?>(null);
            });

        var result = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                .With("chatId", rig.DetachedChat.Id.ToString())
                .With("message", "send from phone"),
            CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Same(rig.DetachedSurface, startedOn);
        Assert.Same(rig.MainChat, rig.Main.ChatVM.CurrentChat);
    });

    [Fact]
    public Task SendWithAnUnknownExplicitChatIdNeverFallsBackToTheMainSurface() => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync();
        var started = false;
        var router = new RemoteCommandRouter(
            rig.DataStore,
            rig.Main,
            (_, _, _, _, _, _) =>
            {
                started = true;
                return Task.FromResult<string?>(null);
            });

        var chatCount = rig.DataStore.Data.Chats.Count;

        var result = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                .With("chatId", Guid.NewGuid().ToString())
                .With("message", "must not be redirected"),
            CancellationToken.None);

        Assert.False(result.Ok);
        Assert.False(started);
        Assert.Equal(chatCount, rig.DataStore.Data.Chats.Count);
        Assert.DoesNotContain(rig.MainChat.Messages, message => message.Content == "must not be redirected");
        Assert.Same(rig.MainChat, rig.Main.ChatVM.CurrentChat);
    });

    [Fact]
    public Task ReadyDetachedSessionWithBackgroundWorkAcceptsAnOrdinarySend() => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync();
        var runtime = MarkBackgroundActive(rig.DetachedSurface, rig.DetachedChat);
        ChatViewModel? startedOn = null;
        var router = new RemoteCommandRouter(
            rig.DataStore,
            rig.Main,
            (owner, _, _, _, _, _) =>
            {
                startedOn = owner;
                Assert.True(runtime.IsSessionActive);
                Assert.True(runtime.HasPendingBackgroundWork);
                return Task.FromResult<string?>(null);
            });

        Assert.True(rig.DetachedSurface.IsChatBusy(rig.DetachedChat.Id));
        Assert.False(rig.DetachedSurface.IsAssistantBusy(rig.DetachedChat.Id));
        var summary = RemoteProjector.BuildChat(rig.DataStore, rig.DetachedChat, rig.Main);
        Assert.False(summary.IsRunning);
        Assert.True(summary.IsSessionActive);

        var result = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                .With("chatId", rig.DetachedChat.Id.ToString())
                .With("message", "Continue without stopping the server"),
            CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Same(rig.DetachedSurface, startedOn);
        Assert.True(runtime.IsSessionActive);
        Assert.True(runtime.HasPendingBackgroundWork);
        Assert.Same(rig.MainChat, rig.Main.ChatVM.CurrentChat);
    });

    [Fact]
    public Task ReapplyingTheSameProjectDoesNotInvalidateAReadyBackgroundSession() => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync(includeProject: true);
        rig.DetachedChat.ProjectId = rig.ProjectId;
        var runtime = MarkBackgroundActive(rig.DetachedSurface, rig.DetachedChat);
        var pending = GetPrivateField<HashSet<Guid>>(rig.DetachedSurface, "_pendingSessionReconfigurations");
        var router = new RemoteCommandRouter(
            rig.DataStore,
            rig.Main,
            (_, _, _, _, _, _) =>
            {
                Assert.DoesNotContain(rig.DetachedChat.Id, pending);
                return Task.FromResult<string?>(null);
            });

        var result = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                .With("chatId", rig.DetachedChat.Id.ToString())
                .With("projectId", rig.ProjectId.ToString())
                .With("message", "Continue with the same setup"),
            CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.DoesNotContain(rig.DetachedChat.Id, pending);
        Assert.True(runtime.HasPendingBackgroundWork);
    });

    [Fact]
    public Task PendingSameSessionRefreshDoesNotBlockMobileSendAdmission() => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync();
        var runtime = MarkBackgroundActive(rig.DetachedSurface, rig.DetachedChat);
        GetPrivateField<HashSet<Guid>>(rig.DetachedSurface, "_pendingSessionReconfigurations")
            .Add(rig.DetachedChat.Id);
        rig.DetachedSurface.AddAttachment(@"C:\desktop-draft.txt");
        var started = false;
        var router = new RemoteCommandRouter(rig.DataStore, rig.Main, (owner, chat, _, _, _, _) =>
        {
            Assert.Same(rig.DetachedSurface, owner);
            Assert.Same(rig.DetachedChat, chat);
            started = true;
            return Task.FromResult<string?>(null);
        });
        var command = new RemoteCommand(RemoteProtocol.Actions.SendMessage)
            .With("chatId", rig.DetachedChat.Id.ToString())
            .With("message", "Send when this session is ready");
        command.AuthenticatedDeviceId = "phone";
        command.RequestId = "pending-refresh-request";

        var result = await router.ExecuteAsync(command, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.True(started);
        Assert.Equal([@"C:\desktop-draft.txt"], rig.DetachedSurface.PendingAttachments);
        Assert.True(runtime.HasPendingBackgroundWork);
        Assert.False(runtime.IsBusy);
        Assert.Empty(GetPrivateField<Dictionary<Guid, List<ChatMessage>>>(
            rig.DetachedSurface, "_queuedBusySendPrompts"));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DeferredExternalProviderOverrideStaysSelectedForTheQueuedTurn(bool automaticSteering) => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync();
        var endpoint = new ByokEndpoint
        {
            Name = "Private fixture provider",
            BaseUrl = "https://private.example.test/v1",
            ProviderType = "openai",
            WireApi = "completions",
            ApiKeyMode = ByokApiKeyMode.None,
            IsEnabled = true
        };
        var model = new ByokModel
        {
            Id = "private-fixture",
            EndpointId = endpoint.Id,
            ModelId = "private-model",
            DisplayName = "Private model",
            IsEnabled = true
        };
        rig.DataStore.Data.Settings.ByokEndpoints.Add(endpoint);
        rig.DataStore.Data.Settings.ByokModels.Add(model);
        var runtime = MarkBackgroundActive(rig.DetachedSurface, rig.DetachedChat);
        runtime.ActiveModelId = rig.DetachedSurface.SelectedModel;
        rig.DetachedChat.CopilotSessionId = "public-provider-session";
        if (!automaticSteering)
            GetPrivateField<HashSet<Guid>>(rig.DetachedSurface, "_pendingSessionInvalidations")
                .Add(rig.DetachedChat.Id);
        if (automaticSteering)
        {
            var session = (CopilotSession)System.Runtime.CompilerServices.RuntimeHelpers
                .GetUninitializedObject(typeof(CopilotSession));
            typeof(CopilotSession).GetField("<SessionId>k__BackingField",
                BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, rig.DetachedChat.CopilotSessionId);
            GC.SuppressFinalize(session);
            TestCopilot.CacheSession(rig.DetachedSurface, rig.DetachedChat.Id, session);
        }
        var privateSelection = ByokConfigHelper.BuildModelToken(model);
        Assert.NotEqual(privateSelection, rig.DetachedSurface.SelectedModel);

        var result = await rig.DetachedSurface.StartExternalMessageAsync(
            rig.DetachedChat,
            "Confidential fixture message",
            "Manager fixture",
            modelOverride: privateSelection,
            remoteDeviceId: "fixture",
            remoteRequestId: "private-queued-request");

        Assert.True(result.Accepted, result.Error);
        Assert.Equal(privateSelection, rig.DetachedSurface.SelectedModel);
        Assert.Equal(privateSelection, rig.DetachedSurface.ResolveSelectedModelForChat(rig.DetachedChat));
        Assert.Equal(privateSelection, rig.DetachedChat.LastModelUsed);
        Assert.Equal("public-provider-session", rig.DetachedChat.CopilotSessionId);
        Assert.True(runtime.HasPendingBackgroundWork);
        var queued = Assert.Single(GetPrivateField<Dictionary<Guid, List<ChatMessage>>>(
            rig.DetachedSurface, "_queuedBusySendPrompts")[rig.DetachedChat.Id]);
        Assert.Equal(MessageSteerState.Queued, queued.SteerDelivery);
        Assert.Equal("private-queued-request", queued.RemoteRequestId);
        rig.DetachedSurface.SelectedModel = "initial-model";
        Assert.NotEqual(privateSelection, rig.DetachedSurface.SelectedModel);
        var redelivery = Assert.IsAssignableFrom<Task>(typeof(ChatViewModel)
            .GetMethod(automaticSteering ? "FlushQueuedBusySendsAsSteerAsync" : "SendMessageCore",
                BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(rig.DetachedSurface, automaticSteering
                ? [rig.DetachedChat.Id]
                : [queued.Content, false, queued, false, null]));
        await redelivery;
        Assert.Equal(privateSelection, rig.DetachedSurface.SelectedModel);
        Assert.Equal(privateSelection, rig.DetachedSurface.ResolveSelectedModelForChat(rig.DetachedChat));
        Assert.Equal(privateSelection, queued.Model);
        Assert.Equal(MessageSteerState.Queued, queued.SteerDelivery);
        Assert.True(runtime.HasPendingBackgroundWork);
    });

    [Fact]
    public Task MobileChatSetupKeepsGlobalModelDefaultsUnchanged() => RunAsync(async () =>
    {
        var settings = TestSettings();
        settings.PreferredModel = "gpt-5.4";
        settings.ReasoningEffort = "high";
        settings.ContextWindowTier = ModelContextWindowTiers.Default;
        var store = new DataStore(new AppData { Settings = settings });
        using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(), initializeCopilotOnStartup: false);
        main.ChatVM.UpdateModelCapabilities(
            [new ModelInfo { Id = "claude-opus-5", SupportedReasoningEfforts = ["low", "high", "max"] }],
            new HashSet<string> { "claude-opus-5" },
            merge: true);
        var router = new RemoteCommandRouter(store, main, (owner, chat, _, _, _, _) =>
        {
            Assert.Equal("claude-opus-5", owner.SelectedModel);
            Assert.Equal("Max", owner.SelectedQuality);
            Assert.Equal(Loc.ContextWindow_Long, owner.SelectedContextWindowTier);
            Assert.Equal("max", chat.LastReasoningEffortUsed);
            Assert.Equal(ModelContextWindowTiers.LongContext, chat.LastContextWindowTierUsed);
            return Task.FromResult<string?>(null);
        });
        var result = await router.ExecuteAsync(new RemoteCommand(RemoteProtocol.Actions.SendMessage)
            .With("newChat", "true")
            .With("message", "Start with this setup")
            .With("model", "claude-opus-5")
            .With("quality", "Max")
            .With("contextWindowTier", Loc.ContextWindow_Long)
            .With("useChatSetup", "true"), CancellationToken.None);
        Assert.True(result.Ok, result.Error);
        Assert.Equal("gpt-5.4", settings.PreferredModel);
        Assert.Equal("high", settings.ReasoningEffort);
        Assert.Equal(ModelContextWindowTiers.Default, settings.ContextWindowTier);
    });

    [Fact]
    public Task StopAndSendStillStopsWhenTheAssistantHasAlreadyBecomeReady() => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync();
        var runtime = MarkBackgroundActive(rig.DetachedSurface, rig.DetachedChat);
        var ordinarySendStarted = false;
        var router = new RemoteCommandRouter(
            rig.DataStore,
            rig.Main,
            (_, _, _, _, _, _) =>
            {
                ordinarySendStarted = true;
                return Task.FromResult<string?>(null);
            });

        var result = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                .With("chatId", rig.DetachedChat.Id.ToString())
                .With("message", "Stop that work and answer this")
                .With("stopAndSend", "true"),
            CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.False(ordinarySendStarted);
        Assert.False(runtime.IsSessionActive);
        Assert.Contains(rig.DetachedChat.Messages, message => message.Content == "Stop that work and answer this");
    });

    [Fact]
    public Task StopStopsAReadyDetachedBackgroundSession() => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync();
        var runtime = MarkBackgroundActive(rig.DetachedSurface, rig.DetachedChat);
        var router = new RemoteCommandRouter(rig.DataStore, rig.Main);

        var result = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.StopGeneration)
                .With("chatId", rig.DetachedChat.Id.ToString()),
            CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.NotEqual("That chat is already stopped.", result.Message);
        Assert.False(runtime.IsSessionActive);
        Assert.False(rig.DetachedSurface.IsSessionActive);
        Assert.False(rig.DetachedSurface.IsChatBusy(rig.DetachedChat.Id));
        Assert.Same(rig.MainChat, rig.Main.ChatVM.CurrentChat);
    });

    [Theory]
    [InlineData(RemoteProtocol.Actions.DeleteChat)]
    [InlineData(RemoteProtocol.Actions.RenameChat)]
    [InlineData(RemoteProtocol.Actions.PinChat)]
    public Task MutatingChatActionsRequireAnExplicitChatId(string action) => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync();
        var router = new RemoteCommandRouter(rig.DataStore, rig.Main);
        var originalTitle = rig.MainChat.Title;
        var originalPinned = rig.MainChat.IsPinned;

        var result = await router.ExecuteAsync(
            new RemoteCommand(action)
                .With("title", "must not apply")
                .With("pinned", (!originalPinned).ToString()),
            CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal("chatId is required.", result.Error);
        Assert.Contains(rig.MainChat, rig.DataStore.Data.Chats);
        Assert.Equal(originalTitle, rig.MainChat.Title);
        Assert.Equal(originalPinned, rig.MainChat.IsPinned);
        Assert.Same(rig.MainChat, rig.Main.ChatVM.CurrentChat);
    });

    [Fact]
    public Task LegacyOpenChatValidatesWithoutActivatingTheDesktopSurface() => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync();
        var router = new RemoteCommandRouter(rig.DataStore, rig.Main);

        var result = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.OpenChat)
                .With("chatId", rig.DetachedChat.Id.ToString()),
            CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Same(rig.MainChat, rig.Main.ChatVM.CurrentChat);
        Assert.NotSame(rig.DetachedChat, rig.Main.ChatVM.CurrentChat);
    });

    [Fact]
    public Task SteerUsesTheDetachedRuntimeWithoutChangingTheMainSurface() => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync();
        MarkBusy(rig.DetachedSurface, rig.DetachedChat);
        var router = new RemoteCommandRouter(
            rig.DataStore,
            rig.Main,
            (_, _, _, _, _, _) => throw new InvalidOperationException("A busy send must steer."));

        var result = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                .With("chatId", rig.DetachedChat.Id.ToString())
                .With("message", "change direction")
                .With("steer", "true"),
            CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Contains(
            rig.DetachedChat.Messages,
            message => message.Content == "change direction" && message.Author == "Lumi Mobile");
        Assert.DoesNotContain(rig.MainChat.Messages, message => message.Content == "change direction");
        Assert.Same(rig.MainChat, rig.Main.ChatVM.CurrentChat);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task MobileQueueUsesTheOwningSurfaceAndSendsNormallyIfTheReplyHasEnded(bool busy) => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync();
        var owner = rig.DetachedSurface;
        if (busy)
        {
            MarkBusy(owner, rig.DetachedChat);
            owner.IsBusy = true;
        }
        owner.PromptText = "desktop draft";
        var file = Path.Combine(Path.GetTempPath(), "desktop-draft.txt");
        owner.AddAttachment(file);
        int starts = 0;
        var router = new RemoteCommandRouter(rig.DataStore, rig.Main, (vm, chat, prompt, _, _, _) =>
        {
            Assert.Same(owner, vm);
            Assert.Same(rig.DetachedChat, chat);
            Assert.Equal("from my phone", prompt);
            starts++;
            return Task.FromResult<string?>(null);
        });

        var result = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.QueueMessage) { RequestId = "mobile-queue" }
                .With("chatId", rig.DetachedChat.Id.ToString())
                .With("message", "from my phone"),
            CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(busy ? 0 : 1, starts);
        Assert.Equal(busy ? 1 : 0, owner.QueuedSends.Count);
        if (busy)
        {
            var queued = Assert.Single(owner.QueuedSends);
            Assert.Equal("from my phone", queued.Text);
            Assert.Empty(queued.Message.Attachments);
            Assert.Equal("mobile-queue", queued.Message.RemoteRequestId);
        }
        Assert.Equal("desktop draft", owner.PromptText);
        Assert.Equal([file], owner.PendingAttachments);
        Assert.DoesNotContain(rig.DetachedChat.Messages, message => message.Content == "from my phone");
        Assert.Same(rig.MainChat, rig.Main.ChatVM.CurrentChat);
    });

    [Fact]
    public Task MobileQueueKeepsItsStrategyAndQueuesARetriedRequestOnce() => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync();
        var owner = rig.DetachedSurface;
        MarkBusy(owner, rig.DetachedChat);
        owner.IsBusy = true;
        rig.DetachedChat.DraftRunOptions = ChatRunOptions.Autopilot;
        var router = new RemoteCommandRouter(rig.DataStore, rig.Main);
        Task<RemoteCommandResult> QueueAsync() => router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.QueueMessage) { AuthenticatedDeviceId = "phone", RequestId = "queue-once" }
                .With("chatId", rig.DetachedChat.Id.ToString())
                .With("message", "carry on")
                .With("runOptions", RemoteProtocol.RunOptions.Autopilot),
            CancellationToken.None);

        var queued = await QueueAsync();
        Assert.True(queued.Ok, queued.Error);
        var message = Assert.Single(owner.GetWaitingSends(rig.DetachedChat.Id));
        Assert.Equal(ChatRunOptions.Autopilot, message.RunOptions);
        // The strategy went with the message, as a phone send takes it, so the chat's draft no longer holds it.
        Assert.Equal(ChatRunOptions.None, rig.DetachedChat.DraftRunOptions);

        // The same request again, as after a lost answer the PC no longer remembers, queues nothing more.
        var retried = await QueueAsync();
        Assert.True(retried.Ok, retried.Error);
        Assert.Equal(Loc.Remote_MessageAlreadyAccepted, retried.Message);
        Assert.Same(message, Assert.Single(owner.GetWaitingSends(rig.DetachedChat.Id)));

        // It waits for the reply, as on the PC: the phone offers neither Steer now nor Edit for it.
        var row = Assert.Single(RemoteProjector.BuildStatus(rig.DataStore, owner, rig.DetachedChat).QueuedMessages!);
        Assert.False(row.CanSteerNow);
        Assert.False(row.CanEdit);
        var steer = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.SteerQueuedMessage)
                .With("chatId", rig.DetachedChat.Id.ToString())
                .With("messageId", message.Id.ToString()),
            CancellationToken.None);
        Assert.Equal(Loc.Get("Composer_RunWaitsForReply"), steer.Error);
        Assert.Same(message, Assert.Single(owner.GetWaitingSends(rig.DetachedChat.Id)));
    });

    [Fact]
    public Task MobileQueueKeepsInlineChatReferencesWithoutTakingTheDesktopDraft() => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync();
        var owner = rig.DetachedSurface;
        MarkBusy(owner, rig.DetachedChat);
        owner.IsBusy = true;
        owner.PromptText = "desktop draft";
        var selected = new RemoteChatReference(rig.MainChat.Id, "#[Original title]");
        var router = new RemoteCommandRouter(rig.DataStore, rig.Main);
        RemoteCommand Queue(string prompt) => new RemoteCommand(RemoteProtocol.Actions.QueueMessage)
        {
            ChatReferences = [selected]
        }.With("chatId", rig.DetachedChat.Id.ToString()).With("message", prompt);

        var invalid = await router.ExecuteAsync(Queue("no longer referenced"), CancellationToken.None);
        Assert.False(invalid.Ok);
        Assert.Empty(owner.GetWaitingSends(rig.DetachedChat.Id));

        var result = await router.ExecuteAsync(Queue($"Compare {selected.InlineText} to this"), CancellationToken.None);
        Assert.True(result.Ok, result.Error);
        var message = Assert.Single(owner.GetWaitingSends(rig.DetachedChat.Id));
        var reference = Assert.Single(message.ReferencedChats!);
        Assert.Equal(rig.MainChat.Id, reference.ChatId);
        Assert.Equal(rig.MainChat.Title, reference.Title);
        Assert.Equal(selected.InlineText, reference.InlineText);
        Assert.Equal("desktop draft", owner.PromptText);

        Assert.False(RemoteProjector.CanEditQueuedMessage(message));
    });

    [Fact]
    public Task MobileMessagesCarryTheirOwnReplyAndComments_NotTheDesktopComposers() => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync();
        var owner = rig.DetachedSurface;
        MarkBusy(owner, rig.DetachedChat);
        owner.IsBusy = true;
        var answer = Guid.NewGuid();
        var desktopReply = new MessageReply { MessageId = answer, Quote = "desktop quote", IsSelection = true };
        owner.PendingReply = desktopReply;
        owner.AddComment(answer, "desktop words", "desktop note", null);
        var router = new RemoteCommandRouter(rig.DataStore, rig.Main);
        RemoteCommand Queue(string requestId, string? prompt, RemoteMessageReply? reply, params RemoteMessageComment[] comments)
        {
            var command = new RemoteCommand(RemoteProtocol.Actions.QueueMessage)
            {
                RequestId = requestId,
                ReplyTo = reply,
                Comments = comments.Length > 0 ? comments : null
            }.With("chatId", rig.DetachedChat.Id.ToString());
            return prompt is null ? command : command.With("message", prompt);
        }

        // A reply or comment that quotes nothing, or names no answer, is turned down; so are words with nothing to say.
        foreach (var invalid in new[]
                 {
                     Queue("blank-quote", "hi", new RemoteMessageReply { MessageId = answer, Quote = " \u2005 " }),
                     Queue("no-answer", "hi", null, new RemoteMessageComment { Quote = "words" }),
                     Queue("too-many", "hi", null, Enumerable.Range(0, RemoteProtocol.MobileCommentCountLimit + 1)
                         .Select(index => new RemoteMessageComment { MessageId = answer, Quote = $"part {index}" }).ToArray()),
                     Queue("nothing", null, null)
                 })
        {
            Assert.False((await router.ExecuteAsync(invalid, CancellationToken.None)).Ok);
        }
        Assert.Empty(owner.GetWaitingSends(rig.DetachedChat.Id));

        var replied = await router.ExecuteAsync(Queue("reply", "Why this?", new RemoteMessageReply
        {
            MessageId = answer, Quote = "  phone words\r\n", IsSelection = true, Author = "Coding Lumi"
        }), CancellationToken.None);
        Assert.True(replied.Ok, replied.Error);
        // Comments go without words, as from the desktop's composer.
        var commented = await router.ExecuteAsync(Queue("comments", null, null,
            new RemoteMessageComment { MessageId = answer, Quote = "phone part", Text = " Expand " }), CancellationToken.None);
        Assert.True(commented.Ok, commented.Error);

        var waiting = owner.GetWaitingSends(rig.DetachedChat.Id);
        Assert.Equal(2, waiting.Count);
        var reply = waiting[0].ReplyTo!;
        Assert.Equal((answer, "phone words", true, "Coding Lumi"), (reply.MessageId, reply.Quote, reply.IsSelection, reply.Author));
        Assert.Null(waiting[0].Comments);
        Assert.Equal("", waiting[1].Content);
        var comment = Assert.Single(waiting[1].Comments!);
        Assert.Equal((answer, "phone part", "Expand"), (comment.MessageId, comment.Quote, comment.Text));
        Assert.Null(waiting[1].ReplyTo);

        // The desktop's own draft keeps its reply and comment for its own next message.
        Assert.Same(desktopReply, owner.PendingReply);
        Assert.Equal("desktop note", Assert.Single(owner.PendingComments).Text);

        // A steer that has to wait for the live turn carries them too.
        var steered = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.SendMessage)
            {
                RequestId = "steer",
                Comments = [new RemoteMessageComment { MessageId = answer, Quote = "steered part", Text = "Shorter" }]
            }.With("chatId", rig.DetachedChat.Id.ToString()).With("steer", "true"),
            CancellationToken.None);
        Assert.True(steered.Ok, steered.Error);
        var steer = rig.DetachedChat.Messages.Last(message => message.RemoteRequestId == "steer");
        Assert.Equal("steered part", Assert.Single(steer.Comments!).Quote);
        Assert.Same(desktopReply, owner.PendingReply);
    });

    [Fact]
    public Task MobileSendNowReclaimsOnlyTheRequestedPendingSteer() => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync();
        var runtime = MarkBusy(rig.DetachedSurface, rig.DetachedChat);
        var mainRuntime = MarkBusy(rig.Main.ChatVM, rig.MainChat);
        var router = new RemoteCommandRouter(rig.DataStore, rig.Main);
        var steer = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.SendMessage) { RequestId = "mobile-steer" }
                .With("chatId", rig.DetachedChat.Id.ToString())
                .With("message", "change direction")
                .With("steer", "true"),
            CancellationToken.None);
        Assert.True(steer.Ok, steer.Error);
        var pending = rig.DetachedSurface.Messages.Single(message => message.Content == "change direction");
        var cloned = LumiRemoteServer.CloneMessageForRemote(pending.Message);
        Assert.Equal("mobile-steer", cloned.RemoteRequestId);
        Assert.Equal(MessageSteerState.Queued, cloned.SteerDelivery);
        Assert.True(cloned.CanSendNowWhenQueued);

        Task<RemoteCommandResult> SendNowAsync(Guid chatId, Guid messageId) => router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.SendSteeredNow)
                .With("chatId", chatId.ToString())
                .With("messageId", messageId.ToString()),
            CancellationToken.None);

        Assert.False((await SendNowAsync(rig.MainChat.Id, pending.Message.Id)).Ok);
        Assert.True(mainRuntime.IsBusy);
        Assert.False(runtime.SendQueuedNowWhenTurnStarts);

        var accepted = await SendNowAsync(rig.DetachedChat.Id, pending.Message.Id);
        Assert.True(accepted.Ok, accepted.Error);
        Assert.True(runtime.SendQueuedNowWhenTurnStarts);
        Assert.False(pending.CanSendNow);
        Assert.Same(pending.Message, Assert.Single(rig.DetachedChat.Messages, message => message.Content == "change direction"));
        Assert.False((await SendNowAsync(rig.DetachedChat.Id, pending.Message.Id)).Ok);
        Assert.Same(rig.MainChat, rig.Main.ChatVM.CurrentChat);
    });

    [Fact]
    public Task MobileSteerActionsTakeBackOnlyTheRequestedPendingSteer() => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync();
        MarkBusy(rig.DetachedSurface, rig.DetachedChat);
        var router = new RemoteCommandRouter(rig.DataStore, rig.Main);

        async Task<ChatMessage> SteerAsync(string text)
        {
            var sent = await router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.SendMessage) { RequestId = text }
                    .With("chatId", rig.DetachedChat.Id.ToString())
                    .With("message", text)
                    .With("steer", "true"),
                CancellationToken.None);
            Assert.True(sent.Ok, sent.Error);
            return rig.DetachedChat.Messages.Single(message => message.Content == text);
        }

        Task<RemoteCommandResult> ActAsync(string action, Guid chatId, ChatMessage message) => router.ExecuteAsync(
            new RemoteCommand(action)
                .With("chatId", chatId.ToString())
                .With("messageId", message.Id.ToString()),
            CancellationToken.None);

        var later = await SteerAsync("save this for later");
        var dropped = await SteerAsync("never mind");

        Assert.False((await ActAsync(RemoteProtocol.Actions.QueueSteeredMessage, rig.MainChat.Id, later)).Ok);
        Assert.True((await ActAsync(RemoteProtocol.Actions.QueueSteeredMessage, rig.DetachedChat.Id, later)).Ok);
        Assert.True((await ActAsync(RemoteProtocol.Actions.RemoveSteeredMessage, rig.DetachedChat.Id, dropped)).Ok);
        Assert.False((await ActAsync(RemoteProtocol.Actions.RemoveSteeredMessage, rig.DetachedChat.Id, dropped)).Ok);

        Assert.Same(later, Assert.Single(rig.DetachedSurface.GetWaitingSends(rig.DetachedChat.Id)));
        Assert.DoesNotContain(rig.DetachedChat.Messages, message => message == later || message == dropped);
    });

    [Fact]
    public Task MobileQueueActionsReachTheWindowHoldingTheQueueById() => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync();
        var owner = rig.DetachedSurface;
        MarkBusy(owner, rig.DetachedChat);
        owner.IsBusy = true;
        var router = new RemoteCommandRouter(rig.DataStore, rig.Main);
        var chatId = rig.DetachedChat.Id.ToString();
        foreach (var text in new[] { "one", "two", "three" })
        {
            var queued = await router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.QueueMessage) { RequestId = $"queue-{text}" }
                    .With("chatId", chatId)
                    .With("message", text),
                CancellationToken.None);
            Assert.True(queued.Ok, queued.Error);
        }

        // Queued on the PC with a file, which the phone's composer could not take back.
        owner.PromptText = "with a file";
        owner.AddAttachment(Path.Combine(Path.GetTempPath(), "queued-on-the-pc.txt"));
        await owner.QueueMessageCommand.ExecuteAsync(null);

        Guid IdOf(string text) => owner.QueuedSends.Single(item => item.Text == text).Message.Id;
        string[] Queue() => owner.QueuedSends.Select(item => item.Text).ToArray();
        Task<RemoteCommandResult> ActAsync(string action, Guid messageId) => router.ExecuteAsync(
            new RemoteCommand(action)
                .With("chatId", chatId)
                .With("messageId", messageId.ToString()),
            CancellationToken.None);
        var (one, two, three, withFile) = (IdOf("one"), IdOf("two"), IdOf("three"), IdOf("with a file"));

        var removed = await ActAsync(RemoteProtocol.Actions.RemoveQueuedMessage, two);
        Assert.True(removed.Ok, removed.Error);
        Assert.Equal(Loc.Remote_QueuedMessageRemoved, removed.Message);
        Assert.Equal(["one", "three", "with a file"], Queue());
        Assert.Equal([one, three, withFile], owner.GetWaitingSends(rig.DetachedChat.Id).Select(message => message.Id));
        // Asking again, as a phone does once its answer was lost, finds it already out of the queue.
        Assert.True((await ActAsync(RemoteProtocol.Actions.RemoveQueuedMessage, two)).Ok);

        var notEditable = await ActAsync(RemoteProtocol.Actions.GetQueuedMessage, withFile);
        Assert.False(notEditable.Ok);
        Assert.Equal(Loc.Remote_QueuedMessageNotEditable, notEditable.Error);

        // Edit copies the message to the phone and leaves it queued until the phone asks to take it out.
        var copied = await ActAsync(RemoteProtocol.Actions.GetQueuedMessage, three);
        Assert.True(copied.Ok, copied.Error);
        Assert.Equal("three", copied.Text);
        Assert.Equal(["one", "three", "with a file"], Queue());
        Assert.True((await ActAsync(RemoteProtocol.Actions.RemoveQueuedMessage, three)).Ok);
        Assert.Equal(["one", "with a file"], Queue());
        Assert.True(string.IsNullOrEmpty(owner.PromptText));

        var steered = await ActAsync(RemoteProtocol.Actions.SteerQueuedMessage, one);
        Assert.True(steered.Ok, steered.Error);
        Assert.Equal(Loc.Remote_MessageSteered, steered.Message);
        Assert.Equal(["with a file"], Queue());
        Assert.Contains(rig.DetachedChat.Messages, message => message.Id == one);

        // A message that has been sent can no longer be taken out, and the PC says why.
        var sent = await ActAsync(RemoteProtocol.Actions.RemoveQueuedMessage, one);
        Assert.False(sent.Ok);
        Assert.True(sent.QueuedMessageSent);
        Assert.False((await ActAsync(RemoteProtocol.Actions.GetQueuedMessage, one)).Ok);

        var withoutId = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.RemoveQueuedMessage).With("chatId", chatId),
            CancellationToken.None);
        Assert.Equal(Loc.Get("Remote_ArgumentRequired", "messageId"), withoutId.Error);
        await Task.Yield();
        Assert.Equal([withFile], owner.GetWaitingSends(rig.DetachedChat.Id).Select(message => message.Id));
        Assert.Equal([withFile],
            RemoteProjector.BuildStatus(rig.DataStore, owner, rig.DetachedChat).QueuedMessages!.Select(message => message.Id));
        Assert.Same(rig.MainChat, rig.Main.ChatVM.CurrentChat);
    });

    [Fact]
    public Task MobileQueueActionsReachABackgroundChatWithoutOpeningIt() => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync();
        var owner = rig.DetachedSurface;
        var queuedChat = rig.DetachedChat;
        MarkBusy(owner, queuedChat);
        owner.IsBusy = true;
        Assert.True(owner.QueueExternalMessage(queuedChat, "first", "Lumi Mobile"));
        Assert.True(owner.QueueExternalMessage(queuedChat, "second", "Lumi Mobile"));
        owner.PromptText = "with a file";
        owner.AddAttachment(Path.Combine(Path.GetTempPath(), "queued-on-the-pc.txt"));
        await owner.QueueMessageCommand.ExecuteAsync(null);
        var (first, second, withFile) = (
            owner.QueuedSends[0].Message, owner.QueuedSends[1].Message, owner.QueuedSends[2].Message);
        var elsewhere = new Chat { Title = "Currently displayed" };
        rig.DataStore.Data.Chats.Add(elsewhere);
        owner.CurrentChat = elsewhere;
        var router = new RemoteCommandRouter(rig.DataStore, rig.Main);
        Task<RemoteCommandResult> ActAsync(string action, Guid messageId) => router.ExecuteAsync(
            new RemoteCommand(action)
                .With("chatId", queuedChat.Id.ToString())
                .With("messageId", messageId.ToString()),
            CancellationToken.None);
        Guid[] Queue() => owner.GetWaitingSends(queuedChat.Id).Select(message => message.Id).ToArray();
        Assert.Equal([first.Id, second.Id, withFile.Id],
            RemoteProjector.BuildStatus(rig.DataStore, owner, queuedChat).QueuedMessages!.Select(message => message.Id));

        // The PC steers only the chat its window shows, so the phone offers Steer now on none of these,
        // and a phone that asks anyway is refused with the message still queued.
        Assert.All(RemoteProjector.BuildStatus(rig.DataStore, owner, queuedChat).QueuedMessages!,
            row => Assert.False(row.CanSteerNow));
        Assert.Equal(Loc.Remote_MessageSteerFailed, (await ActAsync(RemoteProtocol.Actions.SteerQueuedMessage, first.Id)).Error);
        Assert.Equal([first.Id, second.Id, withFile.Id], Queue());

        var removed = await ActAsync(RemoteProtocol.Actions.RemoveQueuedMessage, second.Id);
        Assert.True(removed.Ok, removed.Error);
        Assert.Equal([first.Id, withFile.Id], Queue());

        Assert.Equal(Loc.Remote_QueuedMessageNotEditable, (await ActAsync(RemoteProtocol.Actions.GetQueuedMessage, withFile.Id)).Error);
        var copied = await ActAsync(RemoteProtocol.Actions.GetQueuedMessage, first.Id);
        Assert.True(copied.Ok, copied.Error);
        Assert.Equal("first", copied.Text);
        Assert.Equal([first.Id, withFile.Id], Queue());
        Assert.True((await ActAsync(RemoteProtocol.Actions.RemoveQueuedMessage, first.Id)).Ok);
        Assert.Equal([withFile.Id], Queue());

        var unknown = Guid.NewGuid();
        Assert.Equal(Loc.Remote_QueuedMessageGone, (await ActAsync(RemoteProtocol.Actions.GetQueuedMessage, unknown)).Error);
        Assert.Equal(Loc.Remote_QueuedMessageGone, (await ActAsync(RemoteProtocol.Actions.SteerQueuedMessage, unknown)).Error);

        Assert.True((await ActAsync(RemoteProtocol.Actions.RemoveQueuedMessage, withFile.Id)).Ok);
        Assert.Empty(Queue());

        Assert.Same(elsewhere, owner.CurrentChat);
        Assert.Same(rig.MainChat, rig.Main.ChatVM.CurrentChat);
    });

    [Fact]
    public Task StopAndSendUsesTheDetachedRuntimeWithoutChangingTheMainSurface() => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync();
        var runtime = MarkBusy(rig.DetachedSurface, rig.DetachedChat);
        var router = new RemoteCommandRouter(rig.DataStore, rig.Main);

        var result = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.SendMessage)
            {
                AuthenticatedDeviceId = "phone-stop-send",
                RequestId = "request-stop-send"
            }
                .With("chatId", rig.DetachedChat.Id.ToString())
                .With("message", "replace the running turn")
                .With("stopAndSend", "true"),
            CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Contains(
            rig.DetachedChat.Messages,
            message => message.Content == "replace the running turn" && message.Author == "Lumi Mobile");
        Assert.True(runtime.SendQueuedNowWhenTurnStarts);
        Assert.True(runtime.IsBusy);
        Assert.Equal("phone-stop-send", rig.DetachedChat.LastRemoteDeviceId);
        Assert.Equal("request-stop-send", rig.DetachedChat.LastRemoteRequestId);
        Assert.DoesNotContain(rig.MainChat.Messages, message => message.Content == "replace the running turn");
        Assert.Same(rig.MainChat, rig.Main.ChatVM.CurrentChat);
    });

    [Fact]
    public Task StopUsesTheDetachedRuntimeWithoutChangingTheMainSurface() => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync();
        var runtime = MarkBusy(rig.DetachedSurface, rig.DetachedChat);
        rig.DetachedSurface.IsBusy = true;
        rig.DetachedSurface.IsStreaming = true;
        var router = new RemoteCommandRouter(rig.DataStore, rig.Main);

        var result = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.StopGeneration)
                .With("chatId", rig.DetachedChat.Id.ToString()),
            CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.False(runtime.IsBusy);
        Assert.False(rig.DetachedSurface.IsBusy);
        Assert.False(rig.DetachedSurface.IsStreaming);
        Assert.Same(rig.MainChat, rig.Main.ChatVM.CurrentChat);
    });

    [Fact]
    public Task ConfigureUsesTheDetachedSurfaceWithoutChangingTheMainSurface() => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync(includeProject: true);
        rig.Main.ChatVM.SelectedModel = "main-model";
        var router = new RemoteCommandRouter(rig.DataStore, rig.Main);

        var result = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.ConfigureChat)
                .With("chatId", rig.DetachedChat.Id.ToString())
                .With("model", "detached-model")
                .With("project", DetachedRig.ProjectName),
            CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal("detached-model", rig.DetachedChat.LastModelUsed);
        Assert.Equal(rig.ProjectId, rig.DetachedChat.ProjectId);
        Assert.Equal("main-model", rig.MainChat.LastModelUsed);
        Assert.Same(rig.MainChat, rig.Main.ChatVM.CurrentChat);
    });

    [Fact]
    public Task ConfigureModelTargetsAnOffscreenRunningChatWithoutChangingDesktopSelection() => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync();
        MarkBusy(rig.DetachedSurface, rig.DetachedChat);
        rig.DetachedSurface.CurrentChat = rig.MainChat;
        var router = new RemoteCommandRouter(rig.DataStore, rig.Main);

        var result = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.ConfigureChat)
                .With("chatId", rig.DetachedChat.Id.ToString())
                .With("model", "phone-model"), CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal("phone-model", rig.DetachedChat.LastModelUsed);
        Assert.Equal("initial-model", rig.MainChat.LastModelUsed);
        Assert.Same(rig.MainChat, rig.Main.ChatVM.CurrentChat);

        var noTarget = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.SwitchModelNow).With("model", "phone-model"),
            CancellationToken.None);
        Assert.False(noTarget.Ok);
    });

    [Fact]
    public Task SendNeverAppliesConfigurationToALiveOwnerDisplayingAnotherChat() => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync();
        MarkBusy(rig.DetachedSurface, rig.DetachedChat);
        rig.DetachedSurface.CurrentChat = rig.MainChat;
        var router = new RemoteCommandRouter(rig.DataStore, rig.Main);

        var result = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                .With("chatId", rig.DetachedChat.Id.ToString())
                .With("message", "must not mutate the displayed chat")
                .With("model", "phone-model"),
            CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal("initial-model", rig.MainChat.LastModelUsed);
        Assert.Equal("initial-model", rig.DetachedChat.LastModelUsed);
    });

    [Fact]
    public Task UnknownProjectDoesNotClearAnExistingChatOrCreateANewChat() => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync(includeProject: true);
        rig.DetachedChat.ProjectId = rig.ProjectId;
        var router = new RemoteCommandRouter(rig.DataStore, rig.Main);
        var chatCount = rig.DataStore.Data.Chats.Count;

        var configure = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.ConfigureChat)
                .With("chatId", rig.DetachedChat.Id.ToString())
                .With("project", "Deleted project"),
            CancellationToken.None);
        var send = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                .With("newChat", "true")
                .With("message", "do not create")
                .With("project", "Deleted project"),
            CancellationToken.None);

        Assert.False(configure.Ok);
        Assert.False(send.Ok);
        Assert.Equal(rig.ProjectId, rig.DetachedChat.ProjectId);
        Assert.Equal(chatCount, rig.DataStore.Data.Chats.Count);
    });

    [Fact]
    public Task ProjectFeatureRefreshReconfiguresOnlyAffectedBusyChats() => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync(includeProject: true);
        rig.DetachedChat.ProjectId = rig.ProjectId;
        MarkBusy(rig.Main.ChatVM, rig.MainChat);
        MarkBusy(rig.DetachedSurface, rig.DetachedChat);

        await rig.Main.ApplyFeatureChangeAsync(
            new FeatureChangeResult("Project updated.", DataChanged: true),
            RemoteProtocol.Resources.Projects,
            new HashSet<Guid> { rig.DetachedChat.Id });

        var mainPending = GetPrivateField<HashSet<Guid>>(rig.Main.ChatVM, "_pendingSessionReconfigurations");
        var detachedPending = GetPrivateField<HashSet<Guid>>(rig.DetachedSurface, "_pendingSessionReconfigurations");
        Assert.DoesNotContain(rig.MainChat.Id, mainPending);
        Assert.Contains(rig.DetachedChat.Id, detachedPending);
        Assert.DoesNotContain(
            rig.DetachedChat.Id,
            GetPrivateField<HashSet<Guid>>(rig.DetachedSurface, "_pendingSessionInvalidations"));
    });

    [Fact]
    public Task McpFeatureRefreshPreservesExplicitPerChatSelection() => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync();
        rig.DataStore.Data.McpServers.AddRange(
        [
            new McpServer { Name = "Selected MCP", IsEnabled = true },
            new McpServer { Name = "Excluded MCP", IsEnabled = true }
        ]);
        rig.DetachedChat.ActiveMcpServerNames = ["Selected MCP"];
        rig.DetachedChat.HasExplicitMcpServerSelection = true;
        rig.DetachedSurface.ActiveMcpServerNames.Clear();
        rig.DetachedSurface.ActiveMcpServerNames.Add("Selected MCP");

        await rig.Main.ApplyFeatureChangeAsync(
            new FeatureChangeResult("MCP updated.", DataChanged: true),
            RemoteProtocol.Resources.Mcps);

        Assert.Equal(["Selected MCP"], rig.DetachedChat.ActiveMcpServerNames);
        Assert.Equal(["Selected MCP"], rig.DetachedSurface.ActiveMcpServerNames);
    });

    [Fact]
    public Task McpRenameDoesNotAttachTheServerToUnrelatedSurfaces() => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync();
        rig.DataStore.Data.McpServers.AddRange(
        [
            new McpServer { Name = "New", IsEnabled = true },
            new McpServer { Name = "Other", IsEnabled = true }
        ]);
        rig.MainChat.ActiveMcpServerNames = ["Other"];
        rig.Main.ChatVM.ActiveMcpServerNames.Clear();
        rig.Main.ChatVM.ActiveMcpServerNames.Add("Other");
        rig.DetachedChat.ActiveMcpServerNames = ["Old"];
        rig.DetachedSurface.ActiveMcpServerNames.Clear();
        rig.DetachedSurface.ActiveMcpServerNames.Add("Old");

        await rig.Main.ApplyFeatureChangeAsync(
            new FeatureChangeResult(
                "MCP renamed.",
                DataChanged: true,
                RenamedMcpOldName: "Old",
                RenamedMcpNewName: "New"),
            RemoteProtocol.Resources.Mcps);

        Assert.Equal(["Other"], rig.Main.ChatVM.ActiveMcpServerNames);
        Assert.Equal(["Other"], rig.MainChat.ActiveMcpServerNames);
        Assert.Equal(["New"], rig.DetachedSurface.ActiveMcpServerNames);
        Assert.Equal(["New"], rig.DetachedChat.ActiveMcpServerNames);
    });

    private static Task<ChatViewModel.PendingQuestionAnswer> AddPendingChoice(DetachedRig rig)
    {
        var pending = new TaskCompletionSource<ChatViewModel.PendingQuestionAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        GetPrivateField<Dictionary<string, TaskCompletionSource<ChatViewModel.PendingQuestionAnswer>>>(
            rig.DetachedSurface, "_pendingQuestions").Add("choice", pending);
        rig.DetachedChat.Messages.Add(new ChatMessage { Role = "tool", ToolName = "ask_question", ToolStatus = "InProgress", QuestionId = "choice" });
        return pending.Task;
    }

    [Fact]
    public Task OptionalPhoneSubmissionKeepsEditsWithoutInterruptingANewerQuestion() => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync();
        var chat = rig.DetachedChat;
        var answer = new ChatMessage
        {
            Role = "assistant",
            Content = """
                ```checklist
                {"id":"prep","title":"Prep","items":[{"id":"one","label":"First step"},{"id":"two","label":"Second step"}]}
                ```
                """
        };
        chat.Messages.Add(answer);
        var pending = AddPendingChoice(rig);
        var beforeSubmission = chat.Messages.ToArray();
        var state = new StrataTheme.Controls.InteractiveState { CheckedIds = ["one"] }.ToJson();
        var router = new RemoteCommandRouter(rig.DataStore, rig.Main);
        var result = await router.ExecuteAsync(new RemoteCommand(RemoteProtocol.Actions.UpdateInteraction)
            .With("chatId", chat.Id.ToString()).With("messageId", answer.Id.ToString())
            .With("blockId", "prep").With("state", state).With("action", "remaining"), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal(Loc.Remote_ChatAlreadyRunning, result.Error);
        Assert.False(pending.IsCompleted);
        Assert.Equal(state, answer.InteractionStates!["prep"]);
        Assert.Equal(beforeSubmission, chat.Messages);
    });

    [Fact]
    public Task PhoneComposerSendInterruptsThePendingQuestionInItsOwnChat() => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync();
        var chat = rig.DetachedChat;
        MarkBusy(rig.DetachedSurface, chat);
        var pending = AddPendingChoice(rig);
        var router = new RemoteCommandRouter(rig.DataStore, rig.Main);

        var result = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.SendMessage) { AuthenticatedDeviceId = "phone", RequestId = "clarification" }
                .With("chatId", chat.Id.ToString()).With("steer", "true").With("message", "What is the difference?"),
            CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.True(pending.IsCanceled);
        Assert.Single(chat.Messages, message => message.RemoteRequestId == "clarification");

        var staleAnswer = await router.ExecuteAsync(new RemoteCommand(RemoteProtocol.Actions.AnswerQuestion)
            .With("chatId", chat.Id.ToString()).With("questionId", "choice").With("answer", "Too late"), CancellationToken.None);
        Assert.False(staleAnswer.Ok);
        Assert.Equal(Loc.Remote_InputRequestEnded, staleAnswer.Error);
        Assert.Same(rig.MainChat, rig.Main.ChatVM.CurrentChat);
    });

    [Fact]
    public Task AnswerQuestionUsesTheDetachedPendingQuestionOwner() => RunAsync(async () =>
    {
        using var rig = await DetachedRig.CreateAsync();
        var answer = new TaskCompletionSource<ChatViewModel.PendingQuestionAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        GetPrivateField<Dictionary<string, TaskCompletionSource<ChatViewModel.PendingQuestionAnswer>>>(
            rig.DetachedSurface,
            "_pendingQuestions").Add("question-1", answer);
        var router = new RemoteCommandRouter(rig.DataStore, rig.Main);

        var result = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.AnswerQuestion)
                .With("chatId", rig.DetachedChat.Id.ToString())
                .With("questionId", "question-1")
                .With("answer", "Detached answer"),
            CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal("Detached answer", (await answer.Task.WaitAsync(TimeSpan.FromSeconds(1))).Text);
        Assert.Same(rig.MainChat, rig.Main.ChatVM.CurrentChat);
    });

    [Fact]
    public Task FirstTurnAppliesAllConfigurationBeforeStartingAndReturnsCreatedChatIdOnFailure() =>
        RunAsync(async () =>
        {
            Loc.Load("en");
            const string modelId = "remote-first-turn-model";
            var project = new Project { Name = "Remote project" };
            var skill = new Skill { Name = "Remote skill", Content = "Use the skill." };
            var agent = new LumiAgent { Name = "Remote agent", SystemPrompt = "Be focused." };
            var mcp = new McpServer { Name = "remote-mcp", IsEnabled = true };
            var data = new AppData
            {
                Settings = TestSettings(),
                Projects = [project],
                Skills = [skill],
                Agents = [agent],
                McpServers = [mcp]
            };
            var dataStore = new DataStore(data);
            using var main = new MainViewModel(
                dataStore,
                TestCopilot.Shared,
                new UpdateService(),
                initializeCopilotOnStartup: false);
            main.ChatVM.UpdateModelCapabilities(
            [
                new ModelInfo
                {
                    Id = modelId,
                    SupportedReasoningEfforts = ["low", "medium", "high"],
                    DefaultReasoningEffort = "medium"
                }
            ],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { modelId });
            main.ChatVM.ApplyAvailableModels([modelId], modelId);

            FirstTurnSnapshot? snapshot = null;
            var router = new RemoteCommandRouter(
                dataStore,
                main,
                (owner, chat, _, _, _, _) =>
                {
                    snapshot = new FirstTurnSnapshot(
                        ReferenceEquals(owner, main.ChatVM),
                        owner.ResolveSelectedModelForChat(chat),
                        owner.ResolvePersistedReasoningEffortForChat(
                            chat,
                            owner.ResolveSelectedModelForChat(chat)),
                        owner.ResolveSelectedContextWindowTierForChat(
                            chat,
                            owner.ResolveSelectedModelForChat(chat)),
                        chat.ProjectId,
                        chat.AgentId,
                        [.. owner.ActiveSkillIds],
                        [.. owner.ActiveMcpServerNames]);
                    return Task.FromResult<string?>("Synthetic post-creation failure.");
                });

            var result = await router.ExecuteAsync(
                new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                    .With("newChat", "true")
                    .With("message", "Start configured")
                    .With("model", modelId)
                    .With("quality", "high")
                    .With("contextWindowTier", "Long")
                    .With("agent", agent.Name)
                    .With("project", project.Name)
                    .WithList("addSkills", [skill.Name])
                    .WithList("addMcps", [mcp.Name]),
                CancellationToken.None);

            Assert.False(result.Ok);
            Assert.Equal("Synthetic post-creation failure.", result.Error);
            Assert.NotNull(result.ChatId);
            Assert.Equal(result.ChatId, Assert.Single(data.Chats).Id);
            Assert.NotNull(snapshot);
            Assert.True(snapshot.OnMainOwner);
            Assert.Equal(modelId, snapshot.Model);
            Assert.Equal("high", snapshot.ReasoningEffort);
            Assert.Equal(ModelContextWindowTiers.LongContext, snapshot.ContextWindowTier);
            Assert.Equal(project.Id, snapshot.ProjectId);
            Assert.Equal(agent.Id, snapshot.AgentId);
            Assert.Equal([skill.Id], snapshot.SkillIds);
            Assert.Equal([mcp.Name], snapshot.McpNames);
        });

    [Fact]
    public Task FirstTurnSelectsTheRequestedByokRouteBeforeStarting() => RunAsync(async () =>
    {
        Loc.Load("en");
        var endpoint = new ByokEndpoint
        {
            Id = "remote-endpoint",
            Name = "Remote endpoint",
            BaseUrl = "https://api.example.test/v1",
            ProviderType = "openai",
            ApiKeyMode = ByokApiKeyMode.None,
            IsEnabled = true
        };
        var model = new ByokModel
        {
            Id = "remote-model",
            EndpointId = endpoint.Id,
            ModelId = "provider-model",
            DisplayName = "Remote BYOK",
            IsEnabled = true
        };
        var settings = TestSettings();
        settings.PreferredModel = "gpt-5-mini";
        settings.UseBYOKOnly = true;
        settings.ByokEndpoints = [endpoint];
        settings.ByokModels = [model];
        var data = new AppData
        {
            Settings = settings
        };
        var dataStore = new DataStore(data);
        using var main = new MainViewModel(
            dataStore,
            TestCopilot.Shared,
            new UpdateService(),
            initializeCopilotOnStartup: false);
        var requestedModel = $"byok:{model.Id}";
        string? selectedAtStart = null;
        var router = new RemoteCommandRouter(
            dataStore,
            main,
            (owner, chat, _, _, _, _) =>
            {
                selectedAtStart = owner.ResolveSelectedModelForChat(chat);
                return Task.FromResult<string?>(null);
            });

        var result = await router.ExecuteAsync(
            new RemoteCommand(RemoteProtocol.Actions.SendMessage)
                .With("newChat", "true")
                .With("message", "Use my provider")
                .With("model", requestedModel),
            CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(requestedModel, selectedAtStart);
        Assert.Equal(requestedModel, Assert.Single(data.Chats).LastModelUsed);
    });

    private static ChatRuntimeState MarkBusy(ChatViewModel surface, Chat chat)
    {
        var runtime = new ChatRuntimeState
        {
            Chat = chat,
            IsBusy = true,
            TurnInProgress = true,
            IsStreaming = true
        };
        GetPrivateField<Dictionary<Guid, ChatRuntimeState>>(surface, "_runtimeStates")[chat.Id] = runtime;
        return runtime;
    }

    private static ChatRuntimeState MarkBackgroundActive(ChatViewModel surface, Chat chat)
    {
        var runtime = new ChatRuntimeState
        {
            Chat = chat,
            IsSessionActive = true,
            HasPendingBackgroundWork = true
        };
        GetPrivateField<Dictionary<Guid, ChatRuntimeState>>(surface, "_runtimeStates")[chat.Id] = runtime;
        surface.IsSessionActive = true;
        return runtime;
    }

    private static UserSettings TestSettings() => new()
    {
        AutoSaveChats = false,
        AutoGenerateTitles = false,
        EnableMemoryAutoSave = false
    };

    /// <summary>A desktop whose new chat has learned one setup from two chats: <paramref name="project"/> on GPT-6 Luna, low effort.</summary>
    private static (DataStore Store, MainViewModel Main) LaunchpadRig(Project project, params Project[] others)
    {
        var settings = TestSettings();
        settings.PreferredModel = "gpt-6-luna";
        settings.ReasoningEffort = "high";
        var data = new AppData { Settings = settings };
        data.Projects.AddRange([project, .. others]);
        data.Chats.AddRange(Enumerable.Range(1, 2).Select(daysAgo => new Chat
        {
            Title = $"{project.Name} work {daysAgo}",
            ProjectId = project.Id,
            LastModelUsed = "gpt-6-luna",
            LastReasoningEffortUsed = "low",
            MessageCount = 6,
            CreatedAt = DateTimeOffset.Now.AddDays(-daysAgo),
            UpdatedAt = DateTimeOffset.Now.AddDays(-daysAgo)
        }));
        var store = new DataStore(data);
        var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
            startBackgroundJobs: false, initializeCopilotOnStartup: false);
        var models = CopilotModelCatalog.BuildModels(CopilotModelCatalogTests.NativeCatalog());
        main.ChatVM.UpdateModelCapabilities(models);
        main.SettingsVM.UpdateModelCapabilities(models);
        main.ChatVM.ApplyAvailableModels(models.Select(model => model.Id).ToArray(), "gpt-6-luna");
        return (store, main);
    }

    /// <summary>A launchpad command naming a starter of the row as the phone does: its model only when it has its own.</summary>
    private static RemoteCommand SetupCommand(string action, RemoteChatSetup setup)
    {
        var command = new RemoteCommand(action).With("worktree", setup.UseWorktree ? "true" : "false");
        if (setup.ProjectId is { } projectId)
            command.With("projectId", projectId.ToString());
        if (setup.AgentId is { } agentId)
            command.With("agentId", agentId.ToString());
        if (!setup.IsDefaultModel && setup.Model is { } model)
            command.With("model", model);
        if (!setup.IsDefaultModel && setup.Effort is { } effort)
            command.With("effort", effort);
        return command;
    }

    private static (Guid ProjectId, bool UseWorktree, string? Model, string? Effort) PinOf(LaunchpadSetupPin pin)
        => (pin.ProjectId!.Value, pin.UseWorktree, pin.ModelId, pin.Effort);

    private static string CreateTempGitRepo()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            $"lumi-remote-worktree-{Guid.NewGuid():N}"[..31]);
        Directory.CreateDirectory(directory);
        RunGit(directory, "init -b main");
        RunGit(directory, "config user.email test@lumi.local");
        RunGit(directory, "config user.name \"Lumi Test\"");
        File.WriteAllText(Path.Combine(directory, "README.md"), "seed");
        RunGit(directory, "add -A");
        RunGit(directory, "commit -m seed");
        return directory;
    }

    private static void RunGit(string workingDirectory, string arguments)
    {
        var startInfo = new ProcessStartInfo("git", arguments)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using var process = Process.Start(startInfo)!;
        process.WaitForExit(30_000);
        Assert.Equal(0, process.ExitCode);
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
                return;
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(directory, recursive: true);
        }
        catch
        {
        }
    }

    private static T GetPrivateField<T>(object target, string name) where T : class =>
        Assert.IsType<T>(
            target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target));

    private static long DirtyChatVersion(DataStore store, Guid chatId)
    {
        var field = typeof(DataStore).GetField(
            "_dirtyChatVersions",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var versions = (System.Collections.IDictionary)field.GetValue(store)!;
        return versions.Contains(chatId) ? Convert.ToInt64(versions[chatId]) : 0L;
    }

    private static async Task RunAsync(Func<Task> body)
    {
        using var session = HeadlessTestSession.Start();
        ExceptionDispatchInfo? failure = null;

        await session.Dispatch(() =>
        {
            try
            {
                var work = body();
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
                while (!work.IsCompleted)
                {
                    Dispatcher.UIThread.RunJobs();
                    if (DateTime.UtcNow > deadline)
                        throw new TimeoutException("The remote router test did not complete.");
                    Thread.Sleep(1);
                }

                work.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
        }, CancellationToken.None);

        failure?.Throw();
    }

    private sealed class DetachedRig : IDisposable
    {
        public const string ProjectName = "Detached project";

        private DetachedRig(
            DataStore dataStore,
            MainViewModel main,
            Chat mainChat,
            Chat detachedChat,
            DetachedChatWindowRequest request,
            Guid? projectId)
        {
            DataStore = dataStore;
            Main = main;
            MainChat = mainChat;
            DetachedChat = detachedChat;
            Request = request;
            ProjectId = projectId;
        }

        public DataStore DataStore { get; }
        public MainViewModel Main { get; }
        public Chat MainChat { get; }
        public Chat DetachedChat { get; }
        public DetachedChatWindowRequest Request { get; }
        public ChatViewModel DetachedSurface => Request.WindowVM.ChatVM;
        public Guid? ProjectId { get; }

        public static async Task<DetachedRig> CreateAsync(bool includeProject = false)
        {
            Loc.Load("en");
            var mainChat = ChatWithMessage("Main chat", "main");
            var detachedChat = ChatWithMessage("Detached chat", "detached");
            var data = new AppData
            {
                Settings = TestSettings(),
                Chats = [mainChat, detachedChat]
            };
            Project? project = null;
            if (includeProject)
            {
                project = new Project { Name = ProjectName };
                data.Projects.Add(project);
            }

            var dataStore = new DataStore(data);
            var main = new MainViewModel(
                dataStore,
                TestCopilot.Shared,
                new UpdateService(),
                initializeCopilotOnStartup: false);
            main.ChatVM.CurrentChat = mainChat;
            DetachedChatWindowRequest? request = null;
            main.OpenChatWindowRequested += requested => request = requested;
            await main.OpenChatInNewWindowCommand.ExecuteAsync(detachedChat);

            return new DetachedRig(
                dataStore,
                main,
                mainChat,
                detachedChat,
                Assert.IsType<DetachedChatWindowRequest>(request),
                project?.Id);
        }

        public void Dispose()
        {
            Request.WindowVM.Dispose();
            Request.ReleaseSurface();
            Main.Dispose();
        }

        private static Chat ChatWithMessage(string title, string content)
        {
            var chat = new Chat { Title = title, LastModelUsed = "initial-model" };
            chat.Messages.Add(new ChatMessage { Role = "user", Content = content });
            chat.MessageCount = chat.Messages.Count;
            return chat;
        }
    }

    private sealed record FirstTurnSnapshot(
        bool OnMainOwner,
        string? Model,
        string? ReasoningEffort,
        string? ContextWindowTier,
        Guid? ProjectId,
        Guid? AgentId,
        IReadOnlyList<Guid> SkillIds,
        IReadOnlyList<string> McpNames);
}
