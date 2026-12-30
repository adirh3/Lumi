using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using StrataTheme.Controls;
using Lumi.Models;
using Lumi.Localization;
using Lumi.Remote.Protocol;
using Lumi.Services.MyLumi;
using Lumi.ViewModels;
using MyLumiOperations = Lumi.Remote.Protocol.RemoteProtocol.MyLumiOperations;

namespace Lumi.Services.Remote;

/// <summary>
/// Executes remote commands against the live Lumi view models. Every handler runs on the UI thread
/// and drives the exact same commands and services the desktop UI uses, so a phone never takes a
/// second code path that could drift from the desktop behaviour.
/// </summary>
internal sealed partial class RemoteCommandRouter
{
    private readonly record struct ProjectSelection(bool IsSpecified, Guid? ProjectId);
    private readonly record struct AgentSelection(bool IsSpecified, LumiAgent? Agent, string? ExternalName);

    private readonly DataStore _dataStore;
    private readonly MainViewModel _main;
    private readonly Func<
        ChatViewModel,
        Chat,
        string,
        CancellationToken,
        string?,
        string?,
        Task<string?>>? _startExternalMessageAsync;

    /// <summary>
    /// Raised after a phone edit changes projects/skills/lumis/memories/MCPs/jobs, so the event hub
    /// can push the new library to every connected device. The desktop's own
    /// <c>FeatureManagementStateChanged</c> never fires for these, because the edit bypasses the
    /// agent tooling entirely.
    /// </summary>
    public RemoteCommandRouter(DataStore dataStore, MainViewModel main)
        : this(dataStore, main, null)
    {
    }

    internal RemoteCommandRouter(
        DataStore dataStore,
        MainViewModel main,
        Func<ChatViewModel, Chat, string, CancellationToken, string?, string?, Task<string?>>?
            startExternalMessageAsync)
    {
        _dataStore = dataStore;
        _main = main;
        _startExternalMessageAsync = startExternalMessageAsync;
    }

    public async Task<RemoteCommandResult> ExecuteAsync(RemoteCommand command, CancellationToken cancellationToken)
    {
        var action = command.Action.Trim().Replace('-', '_').ToLowerInvariant();
        return action switch
        {
            RemoteProtocol.Actions.CreateChat => await CreateChatAsync(command),
            RemoteProtocol.Actions.OpenChat => await MarkChatReadAsync(command),
            RemoteProtocol.Actions.SetChatUnread => SetChatUnread(command),
            RemoteProtocol.Actions.DeleteChat => await DeleteChatAsync(command),
            RemoteProtocol.Actions.RenameChat => await RenameChatAsync(command),
            RemoteProtocol.Actions.PinChat => await PinChatAsync(command),
            RemoteProtocol.Actions.SetAllChatsPaused => await SetAllChatsPausedAsync(command),
            RemoteProtocol.Actions.MarkAllChatsRead => MarkAllChatsRead(),
            RemoteProtocol.Actions.SetChatPaused => await SetChatPausedAsync(command),
            RemoteProtocol.Actions.CompactContext => await CompactContextAsync(command),
            RemoteProtocol.Actions.CreateSubChat => await CreateSubChatAsync(command),
            RemoteProtocol.Actions.PromoteSubChat => await PromoteSubChatAsync(command),
            RemoteProtocol.Actions.SendMessage => await SendMessageAsync(command, cancellationToken),
            RemoteProtocol.Actions.QueueMessage => await SendMessageAsync(command, cancellationToken, queue: true),
            RemoteProtocol.Actions.SendSteeredNow => await SendSteeredNowAsync(command),
            RemoteProtocol.Actions.QueueSteeredMessage => await WithdrawSteeredMessageAsync(command, PendingSteerAction.Queue),
            RemoteProtocol.Actions.RemoveSteeredMessage => await WithdrawSteeredMessageAsync(command, PendingSteerAction.Cancel),
            RemoteProtocol.Actions.EditSteeredMessage => await WithdrawSteeredMessageAsync(command, PendingSteerAction.Edit),
            RemoteProtocol.Actions.SteerQueuedMessage => await SteerQueuedMessageAsync(command),
            RemoteProtocol.Actions.GetQueuedMessage => GetQueuedMessage(command),
            RemoteProtocol.Actions.RemoveQueuedMessage => await RemoveQueuedMessageAsync(command, cancellationToken),
            RemoteProtocol.Actions.EditMessage => await EditMessageAsync(command, cancellationToken),
            RemoteProtocol.Actions.RetryError => await RetryErrorAsync(command, cancellationToken),
            RemoteProtocol.Actions.CancelPausedTask => await StopGenerationAsync(command, cancelPause: true),
            RemoteProtocol.Actions.StopGeneration => await StopGenerationAsync(command),
            RemoteProtocol.Actions.AnswerQuestion => await AnswerQuestionAsync(command),
            RemoteProtocol.Actions.AnswerApproval => await AnswerApprovalAsync(command),
            RemoteProtocol.Actions.GetApprovalDetails => GetApprovalDetails(command),
            RemoteProtocol.Actions.UpdateInteraction => await UpdateInteractionAsync(command, cancellationToken),
            RemoteProtocol.Actions.ConfigureChat => await ConfigureChatAsync(command),
            RemoteProtocol.Actions.SwitchModelNow => await SwitchModelNowAsync(command),
            RemoteProtocol.Actions.ConfigureFeature => await ConfigureFeatureAsync(command),
            RemoteProtocol.Actions.PinModel => await PinModelAsync(command),
            RemoteProtocol.Actions.SetChatDefault => await SetChatDefaultAsync(command),
            RemoteProtocol.Actions.KeepSetup => await KeepSetupAsync(command),
            RemoteProtocol.Actions.HideSetup => await HideSetupAsync(command),
            RemoteProtocol.Actions.RetuneSetup => await RetuneSetupAsync(command),
            RemoteProtocol.Actions.UseStarter => await UseStarterAsync(command),
            RemoteProtocol.Actions.ReactToMessage => await ReactToMessageAsync(command, cancellationToken),
            RemoteProtocol.Actions.ConfigureMyLumi => await ConfigureMyLumiAsync(command),
            _ => Fail(Loc.Get("Remote_UnknownAction", command.Action))
        };
    }

    private static RemoteCommandResult Fail(string error, Guid? chatId = null) =>
        new() { Ok = false, Error = error, ChatId = chatId };

    private static RemoteCommandResult Success(string message, Guid? chatId = null) =>
        new() { Ok = true, Message = message, ChatId = chatId };

    private async Task<RemoteCommandResult> SetChatDefaultAsync(RemoteCommand command)
    {
        var settings = _main.SettingsVM;
        var value = command.Get("value");
        switch (command.Get("setting"))
        {
            case RemoteProtocol.ChatDefaults.Model:
                if (value is null || !settings.AvailableDefaultModels.Contains(value, StringComparer.Ordinal))
                    return Fail(Loc.Remote_ModelUnavailable);
                settings.DefaultModel = value;
                break;
            case RemoteProtocol.ChatDefaults.Quality when AgentRuntimeRegistry.IsAgentModel(settings.DefaultModel):
                return Fail(Loc.Get("AgentRuntime_Incompatible"));
            case RemoteProtocol.ChatDefaults.Quality:
                if (command.Get("model") != settings.PreferredModel)
                    return Fail(Loc.Get("Remote_DefaultModelChanged"));
                var quality = settings.QualityLevels?.FirstOrDefault(level =>
                    string.Equals(level, value, StringComparison.OrdinalIgnoreCase));
                if (quality is null)
                    return Fail(Loc.Get("Remote_ArgumentInvalid", "quality"));
                settings.SelectDefaultQuality(quality);
                break;
            case RemoteProtocol.ChatDefaults.ResponseDetail:
                if (!Enum.TryParse<ResponseDetailLevel>(value, out var detail) || !Enum.IsDefined(detail) || value != detail.ToString())
                    return Fail(Loc.Get("Remote_ArgumentInvalid", "responseDetail"));
                settings.ResponseDetail = detail;
                break;
            case RemoteProtocol.ChatDefaults.SuggestFollowUps:
                if (command.GetBool("value") is not { } enabled)
                    return Fail(Loc.Get("Remote_ArgumentInvalid", "suggestFollowUps"));
                settings.SuggestFollowUps = enabled;
                break;
            default:
                return Fail(Loc.Get("Remote_ArgumentInvalid", "setting"));
        }

        await _dataStore.SaveAsync().ConfigureAwait(true);
        return new RemoteCommandResult { Ok = true };
    }

    private async Task<RemoteCommandResult> ConfigureMyLumiAsync(RemoteCommand command)
    {
        var settings = _dataStore.Data.Settings.MyLumi;
        var operations = _main.MyLumi;
        var operation = command.Get("operation");
        var hasChat = _dataStore.FindChat(settings.ChatId) is { IsCompanion: true };
        switch (operation)
        {
            case MyLumiOperations.DismissInvite:
                await operations.DismissInviteAsync();
                return Saved();
            case MyLumiOperations.TurnOff:
                if (settings.Enabled)
                    await operations.TurnOffCommand.ExecuteAsync(null);
                return Saved();
            case MyLumiOperations.Meet when settings.Enabled && hasChat:
                return Saved(); // A repeated hello must not start a second greeting or overwrite an already-set profile.
            case MyLumiOperations.Edit when !settings.Enabled || !hasChat:
                return new RemoteCommandResult
                {
                    Error = settings.Enabled ? Loc.Remote_ChatNotFound : Loc.MyLumi_OffSendBlocked,
                    MyLumi = RemoteProjector.BuildMyLumiSettings(_dataStore)
                };
            case MyLumiOperations.Meet:
            case MyLumiOperations.Edit:
                break;
            default:
                return Invalid("operation");
        }

        var draft = new MyLumiProfile();
        draft.Load(settings);
        if (command.Get("name") is { } name)
        {
            if (name.Length > RemoteMyLumiSettings.NameLimit)
                return Invalid("name");
            draft.Name = name;
        }
        if (command.Get("color") is { } color)
        {
            if (!MyLumiProfile.Colors.Any(item => item.Id == color))
                return Invalid("color");
            draft.ColorId = color;
        }
        if (command.Get("manner") is { } manner)
        {
            if (!MyLumiProfile.Personalities.Any(item => item.Id == manner))
                return Invalid("manner");
            draft.Personality = manner;
        }

        var model = settings.Model;
        if (command.Get("model") is { } selection)
        {
            if (selection.Length > 0 && !_main.SettingsVM.AvailableModels.Contains(selection, StringComparer.Ordinal)
                && !_main.ChatVM.OffersAgentModel(selection))
                return Fail(Loc.Remote_ModelUnavailable);
            model = selection.Length == 0 ? null : selection;
        }

        var previousPhoto = settings.AvatarImagePath;
        if (command.Get("photo") is { } encoded)
        {
            if (command.Get("glyph") is not null || encoded.Length > 4 * ((RemoteMyLumiSettings.PhotoBytesLimit + 2) / 3))
                return Invalid("photo");
            try
            {
                var bytes = Convert.FromBase64String(encoded);
                using var input = new MemoryStream(bytes, writable: false);
                var thumbnail = bytes.Length <= RemoteMyLumiSettings.PhotoBytesLimit
                    ? MyLumiPhoto.CreateThumbnail(input, fromWire: true)
                    : null;
                if (thumbnail is null)
                    return Invalid("photo");
                draft.ImagePath = MyLumiViewModel.StoreRemotePhoto(thumbnail);
                draft.Glyph = MyLumiSettings.AvatarMark;
            }
            catch (FormatException)
            {
                return Invalid("photo");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning($"[My Lumi] Could not store the phone's photo: {ex.Message}");
                return Fail(Loc.Get("Share_SaveFailed", Loc.SettingsGroup_MyLumi));
            }
        }
        else if (command.Get("glyph") is { } glyph)
        {
            if (glyph.Length > 0 && !MyLumiProfile.Glyphs.Contains(glyph, StringComparer.Ordinal))
                return Invalid("glyph");
            draft.Glyph = glyph;
            draft.ImagePath = null;
        }

        var changedModel = settings.Model != model;
        var (chat, isNew) = await operations.SaveProfileAsync(draft, model);
        operations.RemoveReplacedPhoto(previousPhoto);
        if (changedModel)
            _main.SettingsVM.NotifyMyLumiModelChanged();
        if (isNew)
            await _main.GreetMyLumiFromPhoneAsync(chat);
        return Saved();

        RemoteCommandResult Saved()
        {
            var setup = RemoteProjector.BuildMyLumiSettings(_dataStore);
            return new RemoteCommandResult { Ok = true, ChatId = setup.ChatId, MyLumi = setup };
        }

        static RemoteCommandResult Invalid(string field) => Fail(Loc.Get("Remote_ArgumentInvalid", field));
    }

    private Chat? ResolveChat(RemoteCommand command)
    {
        if (command.Arguments.TryGetValue("chatId", out var rawChatId))
        {
            return Guid.TryParse(rawChatId, out var id)
                ? _dataStore.Data.Chats.FirstOrDefault(chat => chat.Id == id)
                : null;
        }

        return command.KeepHostInBackground ? null : _main.ChatVM.CurrentChat;
    }

    private Chat? ResolveExplicitChat(RemoteCommand command) =>
        command.Arguments.ContainsKey("chatId") ? ResolveChat(command) : null;

    private bool IsSleepingCompanion(Chat? chat) => _dataStore.Data.Settings.MyLumi.IsAsleep(chat);

    /// <summary>A chat's surface, held for one command. One that no window shows could otherwise be evicted meanwhile.</summary>
    private readonly record struct ChatOwner(ChatViewModel? Surface, MainViewModel? RetainedBy = null) : IDisposable
    {
        public void Dispose()
        {
            if (Surface is not null)
                RetainedBy?.ReleaseChatSurface(Surface);
        }
    }

    /// <summary>
    /// Finds the surface that owns a chat without disturbing another window. A chat with no registered owner is
    /// acquired into the main surface, or into one no window shows when the command keeps to the background.
    /// </summary>
    private Task<ChatOwner> ResolveChatOwnerAsync(Chat chat, RemoteCommand command) =>
        ResolveChatOwnerAsync(chat, command.KeepHostInBackground);

    private async Task<ChatOwner> ResolveChatOwnerAsync(Chat chat, bool inBackground)
    {
        var owner = TryResolveRegisteredOwner(chat.Id);
        if (inBackground)
        {
            if (owner is null)
                owner = await _main.AcquireChatSurfaceAsync(chat).ConfigureAwait(true);
            else
                _main.RetainChatSurface(owner);
            return new(owner, _main);
        }

        if (owner is not null)
            return new(owner);
        if (!await _main.OpenChatByIdAsync(chat.Id).ConfigureAwait(true))
            return default;

        return new(TryResolveRegisteredOwner(chat.Id)
                   ?? (_main.ChatVM.CurrentChat?.Id == chat.Id ? _main.ChatVM : null));
    }

    private ChatViewModel? TryResolveRegisteredOwner(Guid chatId)
    {
        var displayingLiveOwner = _main.ChatSurfaceRegistry
            .SnapshotSurfaces()
            .FirstOrDefault(surface =>
                surface.CurrentChat?.Id == chatId && surface.OwnsLiveChat(chatId));
        if (displayingLiveOwner is not null)
            return displayingLiveOwner;

        if (_main.ChatSurfaceRegistry.TryGetOwner(chatId, out var owner))
            return owner;

        if (_main.ChatSurfaceRegistry.TryGetLiveOwner(chatId, out var liveOwner))
            return liveOwner;

        return null;
    }

    private async Task<RemoteCommandResult> CreateChatAsync(RemoteCommand command)
    {
        var now = DateTimeOffset.Now;
        var settings = _dataStore.Data.Settings;
        if (!TryResolveProjectSelection(command, out var projectSelection, out var projectError))
            return Fail(projectError);
        if (!TryResolveAgentSelection(command, out var agentSelection, out var agentError))
            return Fail(agentError);

        var model = command.Get("model") ?? settings.NewChatModel;
        model = _main.ChatVM.ResolveModelQualitySelection(
            model, command.Get("quality") ?? command.Get("reasoningEffort"));

        var chat = new Chat
        {
            Title = command.Get("title") is { Length: > 0 } title ? title : Loc.Get("Sidebar_NewChat"),
            CreatedAt = now,
            UpdatedAt = now,
            ProjectId = projectSelection.ProjectId,
            AgentId = agentSelection.Agent?.Id,
            LastModelUsed = model,
            // Reconcile against the chosen model. Copying the setting verbatim handed the SDK an
            // effort the model may not accept — with "auto" (the common default) every first
            // message from the phone failed with "Reasoning effort is not supported".
            LastReasoningEffortUsed = _main.ChatVM.DefaultReasoningEffortFor(model),
            LastContextWindowTierUsed =
                _main.ChatVM.NormalizeContextWindowTierFor(model, settings.ContextWindowTier)
        };

        _dataStore.Data.Chats.Add(chat);
        try
        {
            _dataStore.MarkChatChanged(chat);
            await _dataStore.SaveChatAsync(chat).ConfigureAwait(true);
            await _dataStore.SaveAsync().ConfigureAwait(true);
            _main.RefreshChatList();

            if (!command.KeepHostInBackground && (command.GetBool("open") ?? true))
                await _main.OpenChatByIdAsync(chat.Id).ConfigureAwait(true);

            return Success(Loc.Remote_ChatCreated, chat.Id);
        }

        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Fail(ex.Message, chat.Id);
        }
    }

    private async Task<RemoteCommandResult> MarkChatReadAsync(RemoteCommand command)
    {
        if (ResolveExplicitChat(command) is not { } chat)
            return Fail(Loc.Remote_ChatNotFound);

        RemoteCommandResult Result(string message) => new()
        {
            Ok = true,
            Message = message,
            ChatId = chat.Id,
            HasUnreadMessages = chat.HasUnreadMessages
        };

        if (!chat.HasUnreadMessages)
            return Result(Loc.Remote_ChatAvailable);

        // Older phones treat any successful acknowledgement as read, even if the mark remains.
        if (chat.MobileUnreadMark.HasValue && !command.Arguments.ContainsKey("mobileUnreadMark"))
            return Fail(Loc.Remote_NewerActivityUnread, chat.Id);

        // A refresh (including one already in flight) cannot undo a deliberate mark.
        if (chat.MobileUnreadMark != command.GetGuid("mobileUnreadMark")
            || (command.GetInt("readThroughMessageCount") is { } readThroughMessageCount
                && _dataStore.GetTotalMessageCount(chat) > readThroughMessageCount))
        {
            return Result(Loc.Remote_NewerActivityUnread);
        }

        chat.HasUnreadMessages = false;
        _dataStore.MarkChatChanged(chat);
        await _dataStore.SaveAsync().ConfigureAwait(true);
        _main.RefreshChatList();
        return Result(Loc.Remote_ChatMarkedRead);
    }

    private RemoteCommandResult SetChatUnread(RemoteCommand command)
    {
        if (ResolveExplicitChat(command) is not { } chat)
            return Fail(Loc.Remote_ChatNotFound);
        if (command.GetBool("isUnread") is not { } isUnread)
            return Fail(Loc.Get("Remote_ArgumentRequired", "isUnread"), chat.Id);

        _main.SetChatUnread(chat, isUnread, fromMobile: true);
        return new RemoteCommandResult { Ok = true, ChatId = chat.Id, HasUnreadMessages = chat.HasUnreadMessages };
    }

    private async Task<RemoteCommandResult> DeleteChatAsync(RemoteCommand command)
    {
        if (!command.Arguments.ContainsKey("chatId"))
            return Fail(Loc.Get("Remote_ArgumentRequired", "chatId"));
        if (ResolveExplicitChat(command) is not { } chat)
            return Fail(Loc.Remote_ChatNotFound);
        if (_main.IsDeleteFamilyReserved(chat))
            return Fail(Loc.Remote_FirstTurnDeleteBlocked, chat.Id);
        // A parent is deleted with its sub-chats only when the phone's confirmation counted as many as there are now.
        // A phone from before sub-chats sends no count, so it deletes only a chat without sub-chats; a count that
        // changed (to none included) is refused with the current one, which the phone's confirmation then shows.
        var subChats = _dataStore.GetSubChats(chat.Id);
        var confirmedCount = command.GetInt("subChatCount");
        if (confirmedCount is { } counted ? counted != subChats.Count : subChats.Count > 0)
        {
            var refused = Fail(
                confirmedCount is null ? Loc.Remote_SubChatsDeleteBlocked : Loc.Remote_SubChatsChangedDeleteBlocked,
                chat.Id);
            refused.SubChatCount = subChats.Count;
            return refused;
        }

        if (!await _main.DeleteChatKeepingWorktreeAsync(chat).ConfigureAwait(true))
            return Fail(Loc.Remote_ChatDeleteFailed, chat.Id);

        // The phone lets go of exactly these, whatever its list believed of the family.
        var deleted = Success(Loc.Remote_ChatDeleted, chat.Id);
        deleted.RemovedChatIds = [chat.Id, .. subChats.Select(subChat => subChat.Id)];
        return deleted;
    }

    private async Task<RemoteCommandResult> RenameChatAsync(RemoteCommand command)
    {
        if (!command.Arguments.ContainsKey("chatId"))
            return Fail(Loc.Get("Remote_ArgumentRequired", "chatId"));
        if (ResolveExplicitChat(command) is not { } chat)
            return Fail(Loc.Remote_ChatNotFound);
        if (command.Get("title") is not { Length: > 0 } title)
            return Fail(Loc.Get("Remote_ArgumentRequired", "title"));

        chat.Title = title.Trim();
        chat.UpdatedAt = DateTimeOffset.Now;
        _dataStore.MarkChatChanged(chat);
        await _dataStore.SaveAsync().ConfigureAwait(true);
        _main.RefreshChatList();
        return Success(Loc.Remote_ChatRenamed, chat.Id);
    }

    /// <summary>
    /// Reacts to a message in My Lumi from the phone, without opening the chat on the PC: a surface showing it
    /// updates the bubble, and the save brings the reaction to the phone. The message may be in an older exchange
    /// the phone read from storage.
    /// </summary>
    private async Task<RemoteCommandResult> ReactToMessageAsync(RemoteCommand command, CancellationToken cancellationToken)
    {
        if (ResolveExplicitChat(command) is not { IsCompanion: true } chat)
            return Fail(Loc.Remote_ChatNotFound);
        if (command.GetGuid("messageId") is not { } messageId)
            return Fail(Loc.Get("Remote_ArgumentRequired", "messageId"), chat.Id);
        if (command.Get("emoji")?.Trim() is not { Length: > 0 and <= 16 } emoji)
            return Fail(Loc.Get("Remote_ArgumentRequired", "emoji"), chat.Id);

        await _dataStore.LoadChatMessagesAsync(chat, cancellationToken).ConfigureAwait(true);
        var owner = TryResolveRegisteredOwner(chat.Id);
        var message = owner?.FindInteractionMessage(chat, messageId)
            ?? chat.Messages.LastOrDefault(candidate => candidate.Id == messageId);
        if (message is null
            && await _dataStore.FindChatMessageAsync(chat, messageId, cancellationToken).ConfigureAwait(true) is { } stored)
        {
            // A message of an older exchange, only in storage: react to it in place so saving stores it.
            _dataStore.AttachHistoryMessages(chat, [stored]);
            message = stored;
        }
        if (message is null)
            return Fail(Loc.Remote_ResourceNotFound, chat.Id);

        (owner ?? _main.ChatVM).ReactToCompanionMessage(chat, message, emoji);
        return new RemoteCommandResult { Ok = true, ChatId = chat.Id };
    }

    private async Task<RemoteCommandResult> PinChatAsync(RemoteCommand command)
    {
        if (!command.Arguments.ContainsKey("chatId"))
            return Fail(Loc.Get("Remote_ArgumentRequired", "chatId"));
        if (ResolveExplicitChat(command) is not { } chat)
            return Fail(Loc.Remote_ChatNotFound);

        var pinned = command.GetBool("pinned") ?? !chat.IsPinned;
        // A sub-chat stays under its parent, as on the PC. A phone from before sub-chats offers Pin on every row.
        if (pinned && chat.IsSubChat)
            return Fail(Loc.Remote_SubChatPinBlocked, chat.Id);

        chat.IsPinned = pinned;
        _dataStore.MarkChatChanged(chat);
        await _dataStore.SaveAsync().ConfigureAwait(true);
        _main.RefreshChatList();
        return Success(chat.IsPinned ? Loc.Remote_ChatPinned : Loc.Remote_ChatUnpinned, chat.Id);
    }

    /// <summary>Starts a sub-chat in the chat's family without opening it on the PC. The phone opens it.</summary>
    private async Task<RemoteCommandResult> CreateSubChatAsync(RemoteCommand command)
    {
        if (!command.Arguments.ContainsKey("chatId"))
            return Fail(Loc.Get("Remote_ArgumentRequired", "chatId"));
        if (ResolveExplicitChat(command) is not { } chat)
            return Fail(Loc.Remote_ChatNotFound);

        // My Lumi has no sub-chats (its rows don't offer one), and a chat whose family is being deleted starts none.
        return await _main.AddSubChatAsync(chat).ConfigureAwait(true) is { } subChat
            ? Success(Loc.Remote_ChatCreated, subChat.Id)
            : Fail(Loc.Get("Remote_ArgumentInvalid", "chatId"), chat.Id);
    }

    private async Task<RemoteCommandResult> PromoteSubChatAsync(RemoteCommand command)
    {
        if (!command.Arguments.ContainsKey("chatId"))
            return Fail(Loc.Get("Remote_ArgumentRequired", "chatId"));
        if (ResolveExplicitChat(command) is not { } chat)
            return Fail(Loc.Remote_ChatNotFound);

        await _main.MoveSubChatToTopLevelAsync(chat).ConfigureAwait(true);
        return new RemoteCommandResult { Ok = true, ChatId = chat.Id };
    }

    /// <summary>
    /// Pins or unpins a model in the picker. Pins are the app-wide favorites every picker on the PC
    /// lists first, so this is the desktop's own pin; its pickers read the pins again as they open.
    /// The phone states the pin it wants rather than toggling, so a repeated request is harmless.
    /// </summary>
    private async Task<RemoteCommandResult> PinModelAsync(RemoteCommand command)
    {
        if (command.Get("model") is not { Length: > 0 } model)
            return Fail(Loc.Get("Remote_ArgumentRequired", "model"));
        if (command.GetBool("pinned") is not { } pinned)
            return Fail(Loc.Get("Remote_ArgumentRequired", "pinned"));

        var models = _main.ChatVM.NewChatModels;
        if (pinned && !models.Contains(model, StringComparer.Ordinal))
            return Fail(Loc.Remote_ModelUnavailable);
        var option = _main.ChatVM.CreateModelOptions(models)
            .FirstOrDefault(candidate => ((IStrataModelOption)candidate).MatchesModelId(model));
        ModelOptionCatalog.SetPinned(_dataStore.Data.Settings, option ?? new ModelOption(model), pinned);

        await _dataStore.SaveAsync().ConfigureAwait(true);
        return Success(pinned ? Loc.Remote_ModelPinned : Loc.Remote_ModelUnpinned);
    }

    /// <summary>
    /// The starter a launchpad command names (its project, agent, checkout, and its model and effort unless it starts with
    /// the default model); null when it names a project or agent this
    /// computer no longer has. A starter from the row names its effort as the row holds it (<c>effort</c>); the phone
    /// names a model and effort as its picker shows them (<c>quality</c>, in the desktop's language, and empty for a model
    /// without efforts), which is read as the desktop reads its own draft, and a draft on this computer's default model is
    /// a starter on the default model, as the desktop keeps one, unless the model was chosen for it (<c>ownModel</c>).
    /// </summary>
    private LaunchpadSetupSpec? ReadSetup(RemoteCommand command)
    {
        var data = _dataStore.Data;
        var projectId = command.GetGuid("projectId");
        var agentId = command.GetGuid("agentId");
        if (projectId is { } project && !data.Projects.ToArray().Any(candidate => candidate.Id == project))
            return null;
        if (agentId is { } agent && !data.Agents.ToArray().Any(candidate => candidate.Id == agent))
            return null;

        var model = command.Get("model") is { Length: > 0 } requestedModel ? requestedModel : null;
        string? effort = null;
        if (command.Get("effort") is { Length: > 0 } rowEffort)
        {
            effort = rowEffort;
        }
        else if (command.Get("quality") is { } quality)
        {
            if (quality.Length > 0 && model is not null)
                (model, effort) = _main.ChatVM.ResolveModelQuality(model, quality);

            if (model is not null
                && command.GetBool("ownModel") != true
                && string.Equals(model, LaunchpadViewModel.PlainSetupFor(_dataStore, _main.ChatVM).ModelId, StringComparison.Ordinal))
            {
                (model, effort) = (null, null);
            }
        }

        return new LaunchpadSetupSpec(
            projectId,
            agentId,
            projectId is not null && command.GetBool("worktree") == true,
            model,
            model is null ? null : effort);
    }

    private List<LaunchpadSetupChoice> LaunchpadRow() =>
        LaunchpadViewModel.BuildSetupChoices(_dataStore, _main.ChatVM, DateTimeOffset.Now);

    /// <summary>
    /// The kept starter a launchpad command names by its id (<see cref="LaunchpadSetupPin.Id"/>), as the row shows it now:
    /// <c>Found</c> is false when the command names one that is no longer kept, and the choice is null when it names none
    /// (a learned starter, or a phone that names starters only by their recipe).
    /// </summary>
    private static (bool Found, LaunchpadSetupChoice? Choice) FindKeptStarter(RemoteCommand command, IReadOnlyList<LaunchpadSetupChoice> row)
    {
        if (command.GetGuid("id") is not { } id)
            return (true, null);

        var choice = row.FirstOrDefault(candidate => candidate.Pin?.Id == id);
        return (choice is not null, choice);
    }

    /// <summary>
    /// Keeps a starter on new chats, or lets it go, as the launchpad's Keep, its draft's pin, its new starter card and its
    /// Remove do: one made in the new starter sheet (named, or wearing an icon) joins any other kept the same way. The
    /// phone states what it wants rather than toggling, so a repeated request is harmless.
    /// </summary>
    private async Task<RemoteCommandResult> KeepSetupAsync(RemoteCommand command)
    {
        var row = LaunchpadRow();
        if (ReadSetup(command) is not { } spec)
            return Fail(Loc.Remote_SetupUnavailable);
        if (command.GetBool("kept") is not { } kept)
            return Fail(Loc.Get("Remote_ArgumentRequired", "kept"));

        var name = command.Get("name");
        var icon = command.Get("icon");
        if (icon is { Length: > 0 } && !LaunchpadPlanner.StarterIcons.Contains(icon))
            return Fail(Loc.Get("Remote_ArgumentInvalid", "icon"));

        if (kept && (name is not null || icon is not null))
        {
            LaunchpadSetupKeeper.Add(_dataStore.Data, spec, name, icon);
        }
        else if (kept)
        {
            LaunchpadSetupKeeper.Keep(_dataStore.Data, row, spec);
        }
        else
        {
            var (found, starter) = FindKeptStarter(command, row);
            if (starter?.Pin is { } pin)
                LaunchpadSetupKeeper.StopKeeping(_dataStore.Data, pin);
            else if (found)
                LaunchpadSetupKeeper.StopKeeping(_dataStore.Data, row, spec);
        }

        await _dataStore.SaveAsync().ConfigureAwait(true);
        return Success(kept ? Loc.Remote_SetupKept : Loc.Remote_SetupNotKept);
    }

    /// <summary>Stops suggesting a learned starter's place, as the launchpad's "Don't suggest this" does; Just chat stays.</summary>
    private async Task<RemoteCommandResult> HideSetupAsync(RemoteCommand command)
    {
        var row = LaunchpadRow();
        if (ReadSetup(command) is not { } spec || spec.IsJustChat)
            return Fail(Loc.Remote_SetupUnavailable);

        LaunchpadSetupKeeper.Hide(_dataStore.Data, spec);
        await _dataStore.SaveAsync().ConfigureAwait(true);
        return Success(Loc.Remote_SetupHidden);
    }

    /// <summary>
    /// Changes a starter from now on (its checkout, its model and effort, its name, its icon), as the launchpad's card does,
    /// which keeps a learned one so the change holds. A kept starter named by its id changes as the row shows it now, so a
    /// phone a change behind still changes only what it asks for.
    /// </summary>
    private async Task<RemoteCommandResult> RetuneSetupAsync(RemoteCommand command)
    {
        var row = LaunchpadRow();
        if (ReadSetup(command) is not { } named)
            return Fail(Loc.Remote_SetupUnavailable);
        var (found, starter) = FindKeptStarter(command, row);
        if (!found)
            return Fail(Loc.Remote_SetupUnavailable);

        // A kept starter named only by its recipe is the one the row shows for it; a learned one has no pin yet. A kept one
        // changes from what it holds, so a model this computer no longer offers survives a change to anything else.
        var pin = starter?.Pin ?? LaunchpadSetupKeeper.FindPin(_dataStore.Data, row, named);
        var spec = starter?.Spec ?? named;
        var recipe = pin is not null ? LaunchpadSetupKeeper.SpecOf(pin) : spec;
        var changed = recipe;
        if (command.GetBool("toWorktree") is { } useWorktree)
        {
            var project = _dataStore.Data.Projects.ToArray().FirstOrDefault(candidate => candidate.Id == spec.ProjectId);
            if (useWorktree && !LaunchpadViewModel.CanUseWorktree(project))
                return Fail(Loc.Remote_SetupUnavailable);
            changed = changed with { UseWorktree = useWorktree };
        }

        if (command.GetBool("toDefaultModel") == true)
        {
            changed = changed.Place;
        }
        else if (command.Get("toModel") is { Length: > 0 } model)
        {
            if (!_main.ChatVM.NewChatModels.Contains(model, StringComparer.Ordinal))
                return Fail(Loc.Remote_ModelUnavailable);
            changed = command.Get("toQuality") is { Length: > 0 } quality
                ? ApplyQuality(model, quality)
                : changed with { ModelId = model, Effort = _main.ChatVM.ResolveReasoningEffortForModel(spec.Effort, model) };
        }
        else if (command.Get("toQuality") is { Length: > 0 } quality)
        {
            if (spec.ModelId is not { } current)
                return Fail(Loc.Get("Remote_ArgumentInvalid", "toQuality"));
            changed = ApplyQuality(current, quality);
        }

        var name = command.Get("toName");
        var icon = command.Get("toIcon");
        if (icon is { Length: > 0 } && !LaunchpadPlanner.StarterIcons.Contains(icon))
            return Fail(Loc.Get("Remote_ArgumentInvalid", "toIcon"));
        if (changed == recipe && name is null && icon is null)
            return Fail(Loc.Remote_NothingToConfigure);

        if (LaunchpadSetupKeeper.Edit(_dataStore.Data, row, pin, changed, name, icon) is null)
            return Fail(Loc.Remote_SetupUnavailable);
        await _dataStore.SaveAsync().ConfigureAwait(true);
        return Success(Loc.Remote_SetupChanged);

        // A quality as the composer's picker applies it: a Copilot Fusion tier, or the model's reasoning effort.
        LaunchpadSetupSpec ApplyQuality(string model, string quality)
        {
            var (tuned, effort) = _main.ChatVM.ResolveModelQuality(model, quality);
            return changed with { ModelId = tuned, Effort = effort };
        }
    }

    /// <summary>Remembers a starter the phone picked, so For you learns the user's habits wherever they start chats.</summary>
    private async Task<RemoteCommandResult> UseStarterAsync(RemoteCommand command)
    {
        if (command.Get("id") is not { Length: > 0 } id || LaunchpadStarterCatalog.Find(id) is null)
            return Fail(Loc.Get("Remote_ArgumentInvalid", "id"));
        var projectId = command.GetGuid("projectId");
        if (projectId is { } project && !_dataStore.Data.Projects.ToArray().Any(candidate => candidate.Id == project))
            projectId = null;

        LaunchpadStarterUse.Record(_dataStore.Data.StarterUses, id, projectId, DateTimeOffset.Now);
        await _dataStore.SaveAsync().ConfigureAwait(true);
        return Success(Loc.Remote_StarterNoted);
    }

    private async Task<RemoteCommandResult> RetryErrorAsync(RemoteCommand command, CancellationToken cancellationToken)
    {
        if (ResolveExplicitChat(command) is not { } chat || IsSleepingCompanion(chat))
            return Fail(Loc.Remote_ChatNotFound);
        if (command.GetGuid("errorId") is not { } errorId)
            return Fail(Loc.Get("Remote_ArgumentRequired", "errorId"), chat.Id);

        using var lease = await ResolveChatOwnerAsync(chat, inBackground: true);
        if (lease.Surface is not { } owner)
            return Fail(Loc.Remote_ChatOpenFailed, chat.Id);
        var error = await owner.RetryErrorAsync(chat, errorId, cancellationToken);
        return error is null ? Success(Loc.Remote_MessageSent, chat.Id) : Fail(error, chat.Id);
    }

    private async Task<RemoteCommandResult> EditMessageAsync(RemoteCommand command, CancellationToken cancellationToken)
    {
        if (ResolveExplicitChat(command) is not { } chat || IsSleepingCompanion(chat))
            return Fail(Loc.Remote_ChatNotFound);
        if (command.GetGuid("messageId") is not { } messageId)
            return Fail(Loc.Get("Remote_ArgumentRequired", "messageId"), chat.Id);
        if (string.IsNullOrWhiteSpace(command.Get("message")))
            return Fail(Loc.Get("Remote_ArgumentRequired", "message"), chat.Id);

        if (command.AuthenticatedDeviceId is { Length: > 0 } deviceId
            && command.RequestId is { Length: > 0 } requestId
            && chat.LastRemoteDeviceId == deviceId && chat.LastRemoteRequestId == requestId)
            return Success(Loc.Remote_MessageAlreadyAccepted, chat.Id);

        using var lease = await ResolveChatOwnerAsync(chat, command).ConfigureAwait(true);
        var owner = lease.Surface;
        if (owner is null)
            return Fail(Loc.Remote_ChatOpenFailed, chat.Id);
        var result = await owner.StartExternalMessageEditAsync(
            chat, messageId, command.Get("message")!, command.AuthenticatedDeviceId,
            command.RequestId, cancellationToken, usesChatSettings: command.Get("settings") == "chat").ConfigureAwait(true);
        return result.Accepted
            ? Success(Loc.Remote_MessageSent, chat.Id)
            : Fail(result.Error ?? Loc.Remote_MessageStartFailed, chat.Id);
    }

    private bool TryResolveChatReferences(
        RemoteChatReference[]? requested, Guid? targetChatId, string message, out List<ChatReference>? references)
    {
        references = null;
        if (requested is not { Length: > 0 })
            return true;

        var ids = new HashSet<Guid>();
        var markers = new HashSet<string>(StringComparer.Ordinal);
        var resolved = new List<ChatReference>(requested.Length);
        foreach (var reference in requested)
        {
            if (reference?.InlineText is not { Length: > 3 } marker
                || !marker.StartsWith("#[", StringComparison.Ordinal) || marker[^1] != ']'
                || !message.Contains(marker, StringComparison.Ordinal)
                || !markers.Add(marker) || !ids.Add(reference.ChatId)
                || reference.ChatId == targetChatId
                || _dataStore.Data.Chats.Find(chat => chat.Id == reference.ChatId) is not { } chat)
                return false;

            resolved.Add(new ChatReference { ChatId = chat.Id, Title = chat.Title, InlineText = marker });
        }

        references = resolved;
        return true;
    }

    /// <summary>
    /// The reply and comments a phone's message carries, normalized as the desktop's composer makes them. False, with
    /// the argument at fault, when one names no answer or quotes nothing, or the message carries more comments than a
    /// phone sends.
    /// </summary>
    private bool TryResolveQuotes(
        RemoteCommand command, out MessageReply? replyTo, out List<MessageComment>? comments, out string invalidArgument)
    {
        replyTo = null;
        comments = null;
        invalidArgument = "replyTo";
        if (command.ReplyTo is { } reply)
        {
            replyTo = reply.MessageId == Guid.Empty
                ? null
                : MessageReplyFormatter.Create(reply.MessageId, reply.Quote, reply.IsSelection, BoundAuthor(reply.Author));
            if (replyTo is null)
                return false;
        }

        invalidArgument = "comments";
        if (command.Comments is not { Length: > 0 } requested)
            return true;
        if (requested.Length > RemoteProtocol.MobileCommentCountLimit)
            return false;

        comments = new List<MessageComment>(requested.Length);
        foreach (var comment in requested)
        {
            if (comment?.BrowserSelectionId is { } id)
            {
#if WINDOWS
                if (command.GetGuid("chatId") is not { } chatId ||
                    _dataStore.SnapshotRemotePairedDevices().FirstOrDefault(d => d.DeviceId == command.AuthenticatedDeviceId)
                        is not { AllowLiveBrowser: true } device ||
                    RemoteProjector.ResolveChatOwner(_main, chatId)?.GetBrowserServiceForChat(chatId)
                        ?.ResolveMobilePick(id, device) is not { } selected)
                    return false;
                selected.Text = MessageCommentFormatter.NormalizeText(comment.Text);
                comments.Add(selected);
                continue;
#else
                return false;
#endif
            }
            if (comment is null || comment.MessageId == Guid.Empty
                || MessageCommentFormatter.Create(comment.MessageId, comment.Quote, comment.Text, BoundAuthor(comment.Author))
                    is not { } created)
                return false;
            comments.Add(created);
        }

        return true;

        static string? BoundAuthor(string? author) =>
            author is { Length: > RemoteProtocol.MobileStatusValueLimit } ? author[..RemoteProtocol.MobileStatusValueLimit] : author;
    }

    private async Task<RemoteCommandResult> SendMessageAsync(
        RemoteCommand command,
        CancellationToken cancellationToken,
        InteractionReceipt? interactionReceipt = null,
        bool queue = false)
    {
        if (!TryResolveQuotes(command, out var replyTo, out var comments, out var invalidQuote))
            return Fail(Loc.Get("Remote_ArgumentInvalid", invalidQuote));
        // Comments can go without words, as they can from the desktop's composer.
        var message = command.Get("message") ?? "";
        if (string.IsNullOrWhiteSpace(message) && comments is null)
            return Fail(Loc.Get("Remote_ArgumentRequired", "message"));
        if (queue && !command.Arguments.ContainsKey("chatId"))
            return Fail(Loc.Get("Remote_ArgumentRequired", "chatId"));

        if (command is
            {
                AuthenticatedDeviceId: { Length: > 0 } deviceId,
                RequestId: { Length: > 0 } requestId
            })
        {
            var acceptedChat = _dataStore.Data.Chats.FirstOrDefault(candidate =>
                string.Equals(candidate.LastRemoteDeviceId, deviceId, StringComparison.Ordinal)
                && string.Equals(candidate.LastRemoteRequestId, requestId, StringComparison.Ordinal));
            if (acceptedChat is not null)
                return Success(Loc.Remote_MessageAlreadyAccepted, acceptedChat.Id);
        }

        // A phone that defers chat creation has no id to send. Falling through to ResolveChat there
        // would resolve to "whichever chat the desktop currently has open" and post into an unrelated
        // conversation, so the intent is explicit rather than inferred from a missing field.
        var startsNewChat = !queue && command.GetBool("newChat") == true;
        var chat = startsNewChat ? null : ResolveChat(command);
        if (!startsNewChat && (command.KeepHostInBackground || command.Arguments.ContainsKey("chatId")) && chat is null)
            return Fail(Loc.Remote_ChatNotFound);
        // My Lumi turned off keeps its conversation, but takes no new messages until it is back.
        if (IsSleepingCompanion(chat))
            return Fail(Loc.Remote_ChatNotFound, chat!.Id);
        if (chat is not null && PicksAnotherAgent(chat, command))
            return Fail(Loc.Get("AgentRuntime_Locked"), chat.Id);

        if (queue && chat is not null && command.RequestId is { Length: > 0 } queueRequestId
            && HoldsQueuedRequest(chat, queueRequestId))
            return Success(Loc.Remote_MessageAlreadyAccepted, chat.Id);

        if (!TryResolveChatReferences(command.ChatReferences, chat?.Id, message, out var chatReferences))
            return Fail(Loc.Get("Remote_ArgumentInvalid", "chatReferences"), chat?.Id);

        var createdChat = false;
        if (chat is null)
        {
            var created = await CreateChatAsync(new RemoteCommand(RemoteProtocol.Actions.CreateChat)
                .With("title", command.Get("title"))
                .With("projectId", command.Get("projectId"))
                // Stable IDs are authoritative. Names remain a compatibility fallback for external
                // clients, but duplicate project labels must never decide where work runs.
                .With("projectName", command.Get("projectName") ?? command.Get("project"))
                .With("agentId", command.Get("agentId"))
                .With("model", command.Get("model"))
                .With("open", command.KeepHostInBackground ? "false" : "true")).ConfigureAwait(true);
            if (!created.Ok || created.ChatId is not { } createdId)
                return created;
            chat = _dataStore.Data.Chats.First(candidate => candidate.Id == createdId);
            createdChat = true;
        }

        try
        {
            if (!TryResolveProjectSelection(command, out var projectSelection, out var projectError))
                return Fail(projectError, chat.Id);
            if (!TryResolveAgentSelection(command, out var agentSelection, out var agentError))
                return Fail(agentError, chat.Id);
            if (!TryParseRunOptions(command, out _, out var runOptions, out var runOptionsError))
                return Fail(runOptionsError, chat.Id);

            using var lease = await ResolveChatOwnerAsync(chat, command).ConfigureAwait(true);
            var owner = lease.Surface;
            if (owner is null)
                return Fail(Loc.Remote_ChatOpenFailed, chat.Id);
            if (owner.CurrentChat?.Id != chat.Id)
                return Fail(Loc.Remote_ChatSurfaceActivationFailed, chat.Id);

            if (owner.StrategyStartError(chat, runOptions, command.Get("model")) is { } startError)
                return Fail(startError, chat.Id);

            if (chat.IsPaused)
                return Fail(Loc.Get("Chat_PausedSendBlocked"), chat.Id);

            if (owner.IsExternalSendReserved(chat.Id))
                return Fail(Loc.Remote_ChatAlreadyStartingTurn, chat.Id);

            if (agentSelection.IsSpecified && owner.IsEditingMessage)
                return Fail(Loc.Get("Remote_AgentChangeWhileEditing"), chat.Id);

            // A follow-up from an optional card must go through the normal receipt path, never
            // interrupt a question that arrived while the phone was saving the edits.
            if (interactionReceipt is not null && owner.IsChatBusyForSend(chat.Id))
                return Fail(Loc.Remote_ChatAlreadyRunning, chat.Id);

            var composerSend = !queue && interactionReceipt is null;
            var explicitStop = composerSend && command.GetBool("stopAndSend") == true;
            var questionId = composerSend && !explicitStop ? owner.GetInterruptibleQuestionId(chat) : null;
            if (questionId is not null || explicitStop && owner.IsChatBusy(chat.Id))
            {
                if ((runOptions & ChatRunOptions.Research) != 0
                    && owner.GetResearchUnavailableReasonForChat(chat) is { } researchReason)
                    return Fail(researchReason, chat.Id);

                var outcome = await owner
                    .StopAndSendExternalMessageAsync(
                        chat,
                        message,
                        "Lumi Mobile",
                        command.AuthenticatedDeviceId,
                        command.RequestId,
                        cancellationToken,
                        runOptions,
                        chatReferences,
                        replyTo,
                        comments,
                        onlyForQuestionId: questionId)
                    .ConfigureAwait(true);
                return outcome switch
                {
                    ChatViewModel.StopAndSendResult.Stopped => Success(Loc.Remote_TurnStoppedMessageQueued, chat.Id),
                    ChatViewModel.StopAndSendResult.Queued => Success(Loc.Steer_Queued, chat.Id),
                    _ => Fail(Loc.Remote_StopAndSendFailed, chat.Id)
                };
            }

            // Readiness chooses send versus steer, never whether to honor an explicit session Stop.
            if (!queue && owner.IsAssistantBusy(chat.Id))
            {
                if (runOptions != ChatRunOptions.None)
                    return Fail(Loc.Get("Composer_RunWaitsForReply"), chat.Id);
                if (command.GetBool("steer") != true)
                    return Fail(Loc.Remote_ChatAlreadyRunning, chat.Id);

                // Real steering injects into the live Copilot turn. Route through the surface that
                // owns that runtime; a detached chat must never steer the main window's surface.
                var accepted = await owner
                    .SteerExternalMessageAsync(chat, message, "Lumi Mobile", command.RequestId, chatReferences, replyTo, comments)
                    .ConfigureAwait(true);
                return accepted
                    ? Success(Loc.Remote_MessageSteered, chat.Id)
                    : Fail(Loc.Remote_MessageSteerFailed, chat.Id);
            }

            var initiallyEmpty = chat.MessageCount == 0 && chat.Messages.Count == 0;
            using var firstTurnReservation = initiallyEmpty
                ? owner.TryReserveExternalSend(chat.Id)
                : null;
            if (initiallyEmpty && firstTurnReservation is null)
                return Fail(Loc.Remote_ChatAlreadyStartingTurn, chat.Id);
            if (!initiallyEmpty && owner.IsExternalSendReserved(chat.Id))
                return Fail(Loc.Remote_ChatAlreadyStartingTurn, chat.Id);

            var previousProjectId = chat.ProjectId;
            var previousWorktreePath = chat.WorktreePath;
            if (firstTurnReservation?.IsCancellationRequested == true)
                return Fail(Loc.Remote_PendingTurnStartCanceled, chat.Id);

            var projectChangeError = await PrepareProjectChangeAsync(
                    owner,
                    chat,
                    projectSelection)
                .ConfigureAwait(true);
            if (projectChangeError is not null)
                return Fail(projectChangeError, chat.Id);
            if (firstTurnReservation?.IsCancellationRequested == true)
            {
                if (previousWorktreePath is { Length: > 0 }
                    && chat.ProjectId == previousProjectId
                    && string.IsNullOrWhiteSpace(chat.WorktreePath))
                {
                    var restoreError = await owner
                        .RestoreWorktreeForExternalChatAsync(chat, previousWorktreePath)
                        .ConfigureAwait(true);
                    if (restoreError is not null)
                        return Fail(restoreError, chat.Id);
                }

                return Fail(Loc.Remote_PendingTurnStartCanceled, chat.Id);
            }

            var explicitWorktree = command.GetBool("worktree");
            var chatHasStarted = chat.MessageCount > 0 || chat.Messages.Count > 0;
            if (explicitWorktree == false &&
                chatHasStarted &&
                !string.IsNullOrWhiteSpace(chat.WorktreePath))
            {
                return Fail(
                    Loc.Remote_WorktreeDetachBeforeFirstMessage,
                    chat.Id);
            }

            // A deferred phone chat is created by this send. Apply every staged run-setting before
            // StartExternalMessageAsync snapshots model/provider/effort/context/agent/skill/MCP state.
            ApplyChatConfiguration(owner, command, projectSelection, agentSelection);

            if (queue && owner.CanQueueExternalMessage(chat))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if ((runOptions & ChatRunOptions.Research) != 0
                    && owner.GetResearchUnavailableReasonForChat(chat) is { } queueResearchReason)
                    return Fail(queueResearchReason, chat.Id);

                return owner.QueueExternalMessage(
                        chat, message, "Lumi Mobile", command.RequestId, runOptions, chatReferences, replyTo, comments)
                    ? Success(Loc.Steer_Queued, chat.Id)
                    : Fail(Loc.Remote_MessageStartFailed, chat.Id);
            }

            var project = chat.ProjectId is { } projectId
                ? _dataStore.Data.Projects.FirstOrDefault(candidate => candidate.Id == projectId)
                : null;
            var useWorktree = explicitWorktree
                              ?? (createdChat
                                  && project?.DefaultNewChatsUseWorktree == true
                                  && GitService.IsGitRepo(project.WorkingDirectory ?? ""));
            var projectChanged = previousProjectId != chat.ProjectId;
            var reservedProjectId = firstTurnReservation is null ? null : chat.ProjectId;
            var reservedProjectDirectory = firstTurnReservation is null
                ? null
                : project?.WorkingDirectory;
            var hadWorktreeReference = previousWorktreePath is { Length: > 0 };
            var hadReusableWorktree = hadWorktreeReference
                                      && Directory.Exists(previousWorktreePath);
            var emptyChat = chat.MessageCount == 0 && chat.Messages.Count == 0;
            ChatViewModel.ExternalWorktreeCreationResult worktreeCreation = default;

            if (hadWorktreeReference && emptyChat && (explicitWorktree == false || projectChanged))
            {
                var clearError = await owner
                    .ClearWorktreeForExternalChatAsync(chat)
                    .ConfigureAwait(true);
                if (clearError is not null)
                    return Fail(clearError, chat.Id);
                hadReusableWorktree = false;
            }

            if (useWorktree == true)
            {
                var canCreateWorktree = createdChat
                                        || emptyChat;
                if (!hadReusableWorktree && !canCreateWorktree)
                    return Fail(Loc.Remote_WorktreeCreateBeforeFirstMessage, chat.Id);

                if (!hadReusableWorktree)
                {
                    var worktreeResult = await owner
                        .CreateWorktreeForExternalChatAsync(chat)
                        .ConfigureAwait(true);
                    if (worktreeResult.Error is not null)
                        return Fail(worktreeResult.Error, chat.Id);
                    if (worktreeResult.CreatedByThisCall)
                        worktreeCreation = worktreeResult;
                }
            }

            if (firstTurnReservation?.IsCancellationRequested == true)
            {
                var cleanupError = await CleanupCanceledWorktreeAsync(
                        owner,
                        chat,
                        worktreeCreation)
                    .ConfigureAwait(true);
                if (cleanupError is not null)
                    return Fail(cleanupError, chat.Id);

                return Fail(Loc.Remote_PendingTurnStartCanceled, chat.Id);
            }

            // Acknowledge only after the message has been persisted and the runtime marked active.
            // A newly-created chat already carries these settings on its owner, so do not apply a
            // second per-send override after the configuration snapshot.
            var model = createdChat ? null : command.Get("model");
            var effort = createdChat ? null : command.Get("reasoningEffort") ?? command.Get("quality");
            var startResult = _startExternalMessageAsync is null
                ? await owner.StartExternalMessageAsync(
                        chat,
                        message,
                        "Lumi Mobile",
                        cancellationToken,
                        model,
                        effort,
                        firstTurnReservation?.Token,
                        reservedProjectId,
                        reservedProjectDirectory,
                        command.AuthenticatedDeviceId,
                        command.RequestId,
                        interactionReceipt,
                        runOptions,
                        chatReferences,
                        replyTo,
                        comments)
                    .ConfigureAwait(true)
                : await StartInjectedMessageAsync().ConfigureAwait(true);

            // Once the user message is persisted and the runtime is active, success is irrevocable.
            // A later project edit or Stop is a new action; reporting this accepted request as failed
            // would invite a duplicate retry and could remove the worktree from under the live turn.
            if (startResult.Accepted)
                return Success(Loc.Remote_MessageSent, chat.Id);

            if (firstTurnReservation is not null &&
                !owner.IsExternalProjectContextCurrent(
                    chat,
                    reservedProjectId,
                    reservedProjectDirectory))
            {
                var cleanupError = await CleanupCanceledWorktreeAsync(
                        owner,
                        chat,
                        worktreeCreation)
                    .ConfigureAwait(true);
                if (cleanupError is not null)
                    return Fail(cleanupError, chat.Id);

                return Fail(Loc.Remote_ProjectChangedWhileStartingTurn, chat.Id);
            }
            if (firstTurnReservation?.IsCancellationRequested == true)
            {
                var cleanupError = await CleanupCanceledWorktreeAsync(
                        owner,
                        chat,
                        worktreeCreation)
                    .ConfigureAwait(true);
                if (cleanupError is not null)
                    return Fail(cleanupError, chat.Id);

                return Fail(Loc.Remote_PendingTurnStartCanceled, chat.Id);
            }
            if (!string.IsNullOrWhiteSpace(startResult.Error))
                return Fail(startResult.Error, chat.Id);

            return Fail(Loc.Remote_MessageStartFailed, chat.Id);

            async Task<ChatViewModel.ExternalMessageStartResult> StartInjectedMessageAsync()
            {
                var error = await _startExternalMessageAsync!(
                        owner,
                        chat,
                        message,
                        cancellationToken,
                        model,
                        effort)
                    .ConfigureAwait(true);
                return string.IsNullOrWhiteSpace(error)
                    ? ChatViewModel.ExternalMessageStartResult.Success
                    : ChatViewModel.ExternalMessageStartResult.Rejected(error);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Once creation succeeds the phone must be able to adopt the chat even when subsequent
            // configuration/preflight fails; otherwise retrying creates a trail of blank chats.
            return Fail(ex.Message, chat.Id);
        }
    }

    private static async Task<string?> CleanupCanceledWorktreeAsync(
        ChatViewModel owner,
        Chat chat,
        ChatViewModel.ExternalWorktreeCreationResult worktreeCreation)
    {
        if (!worktreeCreation.CreatedByThisCall ||
            worktreeCreation.WorktreePath is not { Length: > 0 } createdWorktreePath ||
            worktreeCreation.ProjectDirectory is not { Length: > 0 } projectDirectory)
        {
            return null;
        }

        return await owner
            .RemoveCreatedWorktreeForExternalChatAsync(
                chat,
                createdWorktreePath,
                projectDirectory)
            .ConfigureAwait(true);
    }

    private RemoteCommandResult MarkAllChatsRead()
    {
        _main.MarkAllChatsReadCommand.Execute(null);
        return new RemoteCommandResult { Ok = true };
    }

    private async Task<RemoteCommandResult> SetAllChatsPausedAsync(RemoteCommand command)
    {
        if (command.GetBool("paused") is not { } paused)
            return Fail(Loc.Get("Remote_ArgumentInvalid", "paused"));

        var error = await _main.SetAllChatsPausedAsync(paused);
        return error is null ? new RemoteCommandResult { Ok = true } : Fail(error);
    }

    private async Task<RemoteCommandResult> StopGenerationAsync(RemoteCommand command, bool cancelPause = false)
    {
        if ((cancelPause ? ResolveExplicitChat(command) : ResolveChat(command)) is not { } chat)
            return Fail(Loc.Remote_ChatNotFound);

        var pauseId = command.GetGuid("pauseId");
        if (cancelPause && (pauseId is null || chat.PauseId != pauseId))
            return Fail(Loc.Get("Remote_ChatActionExpired"), chat.Id);

        using var lease = await ResolveChatOwnerAsync(chat, cancelPause || command.KeepHostInBackground).ConfigureAwait(true);
        var owner = lease.Surface;
        if (owner is null || owner.CurrentChat?.Id != chat.Id)
            return Fail(Loc.Remote_ChatLiveSurfaceActivationFailed, chat.Id);

        // A settled pause has no live work. Conversely, a newer send (even one still starting)
        // is never what the pause bar asked to cancel.
        if (cancelPause)
        {
            if (chat.PauseId != pauseId || owner.DescribeContinuation(chat).State is not
                (RemoteContinuation.Paused or RemoteContinuation.Pausing))
                return Fail(Loc.Get("Remote_ChatActionExpired"), chat.Id);
        }
        else if (owner.CancelExternalSendReservation(chat.Id) && !owner.IsChatRuntimeActive(chat.Id))
            return Success(Loc.Remote_PendingTurnStartCanceledSuccess, chat.Id);
        else if (!owner.IsChatBusy(chat.Id))
            return Success(Loc.Remote_ChatAlreadyStopped, chat.Id);

        var error = await owner.TryStopGenerationAsync().ConfigureAwait(true);
        if (error is not null)
            return Fail(error, chat.Id);

        var result = Success(Loc.Remote_GenerationStopped, chat.Id);
        // The reply stopped, but a command Copilot can't stop still runs: the phone shows why.
        if (owner.KeepsDetachedCommands(chat.Id))
            result.Error = Loc.Chat_BackgroundCommandsKept;
        return result;
    }

    private async Task<RemoteCommandResult> SendSteeredNowAsync(RemoteCommand command)
    {
        if (ResolveExplicitChat(command) is not { } chat)
            return Fail(Loc.Remote_ChatNotFound);
        if (command.GetGuid("messageId") is not { } messageId)
            return Fail(Loc.Get("Remote_ArgumentRequired", "messageId"), chat.Id);

        // A pending steer already has a live owner. A stale request must not open a historical chat.
        var owner = TryResolveRegisteredOwner(chat.Id);
        if (owner is null || owner.CurrentChat?.Id != chat.Id)
            return Fail(Loc.Remote_MessageStartFailed, chat.Id);

        var error = await owner.TrySendExternalSteerNowAsync(chat, messageId).ConfigureAwait(true);
        return error is null
            ? Success(Loc.Remote_TurnStoppedMessageQueued, chat.Id)
            : Fail(error, chat.Id);
    }

    /// <summary>
    /// Takes a message still on its way into the running reply back into the queue or drops it, as Move to
    /// queue and Cancel beside it on the PC do. Edit drops it too and hands it whole to the phone's composer,
    /// so the PC never holds it where it could be sent. Fails once the reply has read it.
    /// </summary>
    private async Task<RemoteCommandResult> WithdrawSteeredMessageAsync(RemoteCommand command, PendingSteerAction action)
    {
        // Every answer names the chat, which tells the phone's Edit that the PC itself answered.
        if (ResolveExplicitChat(command) is not { } chat)
            return Fail(Loc.Remote_ChatNotFound, command.GetGuid("chatId"));
        if (command.GetGuid("messageId") is not { } messageId)
            return Fail(Loc.Get("Remote_ArgumentRequired", "messageId"), chat.Id);

        // Like Send now, only the window showing the chat holds its pending steers.
        if (RemoteProjector.ResolveSteerOwner(_main, chat.Id) is not { } owner)
            return Fail(Loc.Remote_ChatLiveSurfaceActivationFailed, chat.Id);
        if (chat.Messages.FirstOrDefault(message => message.Id == messageId) is not { } message)
            return Fail(Loc.Remote_QueuedMessageGone, chat.Id);
        if (action is PendingSteerAction.Edit && !RemoteProjector.CanEditQueuedMessage(message))
            return Fail(Loc.Remote_QueuedMessageNotEditable, chat.Id);

        var content = message.Content;
        var outcome = await owner
            .WithdrawPendingSteerAsync(message, action is PendingSteerAction.Edit ? PendingSteerAction.Cancel : action)
            .ConfigureAwait(true);
        return outcome switch
        {
            SteerWithdrawal.Taken when action is PendingSteerAction.Edit =>
                new RemoteCommandResult { Ok = true, ChatId = chat.Id, Text = content },
            SteerWithdrawal.Taken => Success(
                action == PendingSteerAction.Queue ? Loc.Steer_Queued : Loc.Remote_QueuedMessageRemoved, chat.Id),
            SteerWithdrawal.ReplyStopped => Fail(Loc.Remote_SteerReadReplyStopped, chat.Id),
            _ => Fail(Loc.Remote_QueuedMessageGone, chat.Id)
        };
    }

    /// <summary>
    /// A phone's queue request already queued its message: it still waits in the chat, or it has
    /// been sent since and is in the chat's live tail.
    /// </summary>
    private static bool HoldsQueuedRequest(Chat chat, string requestId) =>
        chat.WaitingSends.Any(message => string.Equals(message.RemoteRequestId, requestId, StringComparison.Ordinal))
        || chat.Messages.Any(message => string.Equals(message.RemoteRequestId, requestId, StringComparison.Ordinal));

    /// <summary>
    /// Takes a queued message out of the queue without sending it. A message that already left the
    /// queue unsent stays out, so asking again after a lost answer succeeds even once that answer
    /// has expired; only a message that has been sent fails, and says so.
    /// </summary>
    private async Task<RemoteCommandResult> RemoveQueuedMessageAsync(RemoteCommand command, CancellationToken cancellationToken)
    {
        if (ResolveExplicitChat(command) is not { } chat)
            return Fail(Loc.Remote_ChatNotFound);
        if (command.GetGuid("messageId") is not { } messageId)
            return Fail(Loc.Get("Remote_ArgumentRequired", "messageId"), chat.Id);

        var owner = TryResolveRegisteredOwner(chat.Id) ?? _main.ChatVM;
        if (owner.RemoveWaitingSendById(chat.Id, messageId)
            || await _dataStore.FindChatMessageAsync(chat, messageId, cancellationToken).ConfigureAwait(true) is null)
            return Success(Loc.Remote_QueuedMessageRemoved, chat.Id);

        var sent = Fail(Loc.Remote_QueuedMessageGone, chat.Id);
        sent.QueuedMessageSent = true;
        return sent;
    }

    /// <summary>
    /// Returns a queued message whole for the phone's composer and leaves it queued: Edit on the phone
    /// takes it out of the queue only once the phone holds this copy. Only a message the phone's
    /// composer can take back whole goes.
    /// </summary>
    private RemoteCommandResult GetQueuedMessage(RemoteCommand command)
    {
        if (ResolveExplicitChat(command) is not { } chat)
            return Fail(Loc.Remote_ChatNotFound);
        if (command.GetGuid("messageId") is not { } messageId)
            return Fail(Loc.Get("Remote_ArgumentRequired", "messageId"), chat.Id);

        if (_main.ChatVM.FindWaitingSend(chat.Id, messageId) is not { } message)
            return Fail(Loc.Remote_QueuedMessageGone, chat.Id);
        if (!RemoteProjector.CanEditQueuedMessage(message))
            return Fail(Loc.Remote_QueuedMessageNotEditable, chat.Id);

        return new RemoteCommandResult { Ok = true, ChatId = chat.Id, Text = message.Content };
    }

    /// <summary>Steers a queued message into the running reply now, as Steer now on the PC does.</summary>
    private async Task<RemoteCommandResult> SteerQueuedMessageAsync(RemoteCommand command)
    {
        if (ResolveExplicitChat(command) is not { } chat)
            return Fail(Loc.Remote_ChatNotFound);
        if (command.GetGuid("messageId") is not { } messageId)
            return Fail(Loc.Get("Remote_ArgumentRequired", "messageId"), chat.Id);

        if (_main.ChatVM.FindWaitingSend(chat.Id, messageId) is not { } message)
            return Fail(Loc.Remote_QueuedMessageGone, chat.Id);

        var owner = TryResolveRegisteredOwner(chat.Id);
        if (owner is null || owner.CurrentChat?.Id != chat.Id)
            return Fail(Loc.Remote_MessageSteerFailed, chat.Id);

        if (await owner.SteerWaitingSendNowAsync(chat, messageId).ConfigureAwait(true))
            return Success(Loc.Remote_MessageSteered, chat.Id);

        // A message with a strategy waits for the reply, as Steer now on the PC leaves it.
        return Fail(message.RunOptions != ChatRunOptions.None
            ? Loc.Get("Composer_RunWaitsForReply")
            : Loc.Remote_MessageSteerFailed, chat.Id);
    }

    private async Task<RemoteCommandResult> UpdateInteractionAsync(RemoteCommand command, CancellationToken cancellationToken)
    {
        if (ResolveExplicitChat(command) is not { } chat)
            return Fail(Loc.Remote_ExistingChatRequired);
        if (!Guid.TryParse(command.Get("messageId"), out var messageId)
            || command.Get("blockId") is not { Length: > 0 } blockId
            || command.Get("state") is not { Length: > 0 } stateJson)
            return Fail(Loc.Remote_InteractionArgumentsRequired, chat.Id);

        try
        {
            await _dataStore.LoadChatMessagesAsync(chat, cancellationToken).ConfigureAwait(true);
            var owner = TryResolveRegisteredOwner(chat.Id);
            var message = owner?.FindInteractionMessage(chat, messageId)
                ?? chat.Messages.FirstOrDefault(candidate => candidate.Id == messageId);
            if (message is null
                && await _dataStore.FindChatMessageAsync(chat, messageId, cancellationToken).ConfigureAwait(true) is { } stored)
            {
                // An answer in an older exchange, only in storage: edit it in place so saving stores it.
                _dataStore.AttachHistoryMessages(chat, [stored]);
                message = stored;
            }

            if (message is null)
                return Fail(Loc.Remote_AnswerNoLongerInChat, chat.Id);
            if (message.ToolName == "ask_input")
            {
                if (owner is null)
                    return Fail(Loc.Remote_InputRequestEnded, chat.Id);
                var inputResult = await owner.RequestInputInteractionAsync(
                    chat, message, blockId, stateJson, command.Get("action")).ConfigureAwait(true);
                return inputResult.Accepted ? Success(Loc.Remote_InputsReceived, chat.Id) : Fail(inputResult.Error!, chat.Id);
            }
            var updated = InteractiveResponseState.Update(message, blockId, stateJson);
            _dataStore.MarkChatChanged(chat);
            owner?.RefreshInteractionState(messageId);
            await SaveInteractionChatAsync(chat, cancellationToken).ConfigureAwait(true);
            var action = command.Get("action");
            if (string.IsNullOrEmpty(action))
                return Success(Loc.Remote_InteractionSaved, chat.Id);
            var text = InteractiveSubmission.Build(updated.Definition, updated.State, action);
            var receipt = InteractiveResponseState.CreateReceipt(message, updated.Definition, updated.State, action, Loc.Culture.Name);
            var result = await SendMessageAsync(
                command.With("message", text).With("newChat", "false").With("steer", "false").With("stopAndSend", "false"),
                cancellationToken, receipt).ConfigureAwait(true);
            if (result.Ok)
            {
                InteractiveResponseState.Acknowledge(message, blockId, updated.Definition, action, updated.State);
                _dataStore.MarkChatChanged(chat);
                TryResolveRegisteredOwner(chat.Id)?.RefreshInteractionState(messageId);
                await SaveInteractionChatAsync(chat, cancellationToken).ConfigureAwait(true);
            }
            return result;
        }
        catch (Exception error) when (error is FormatException or JsonException or IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("[RemoteInteractiveResponse] {0}", error);
            return Fail(error.Message, chat.Id);
        }
    }

    /// <summary>Interaction edits follow the desktop's Auto-Save Chats setting.</summary>
    private Task SaveInteractionChatAsync(Chat chat, CancellationToken cancellationToken) =>
        _dataStore.Data.Settings.AutoSaveChats ? _dataStore.SaveChatAsync(chat, cancellationToken) : Task.CompletedTask;

    private async Task<RemoteCommandResult> AnswerQuestionAsync(RemoteCommand command)
    {
        if (command.Get("questionId") is not { Length: > 0 } questionId)
            return Fail(Loc.Get("Remote_ArgumentRequired", "questionId"));

        if (ResolveChat(command) is not { } chat)
            return Fail(Loc.Remote_ChatNotFound);

        using var lease = await ResolveChatOwnerAsync(chat, command).ConfigureAwait(true);
        var owner = lease.Surface;
        if (owner is null)
            return Fail(Loc.Remote_ChatLiveSurfaceNotFound, chat.Id);

        return owner.TryAnswerPendingQuestion(questionId, command.Get("answer") ?? "")
            ? Success(Loc.Remote_AnswerSubmitted, chat.Id)
            : Fail(Loc.Remote_InputRequestEnded, chat.Id);
    }

    /// <summary>
    /// Applies composer configuration as the desktop picker does. A live chat's model settings can
    /// target its runtime directly when the owner is displaying another chat.
    ///
    /// Only arguments actually present are applied. That matters because the phone sends one picker
    /// at a time — echoing the whole configuration back would re-apply values the user did not touch
    /// and fight the desktop for control of the chat.
    /// </summary>
    private async Task<RemoteCommandResult> ConfigureChatAsync(RemoteCommand command)
    {
        if (ResolveChat(command) is not { } chat)
            return Fail(Loc.Remote_ChatNotFound);
        if (PicksAnotherAgent(chat, command))
            return Fail(Loc.Get("AgentRuntime_Locked"), chat.Id);
        if (!TryResolveProjectSelection(command, out var projectSelection, out var projectError))
            return Fail(projectError, chat.Id);
        if (!TryResolveAgentSelection(command, out var agentSelection, out var agentError))
            return Fail(agentError, chat.Id);
        if (!TryParseRunOptions(command, out var runOptionsSpecified, out var runOptions, out var runOptionsError))
            return Fail(runOptionsError, chat.Id);

        // Model-only picks can target an offscreen chat without taking over the desktop window.
        var registeredOwner = TryResolveRegisteredOwner(chat.Id);
        if (registeredOwner is not null && registeredOwner.CurrentChat?.Id != chat.Id
            && command.Arguments.Keys.All(key => key is "chatId" or "model" or "quality" or "reasoningEffort" or "contextWindowTier"))
        {
            var quality = command.Get("quality") ?? command.Get("reasoningEffort");
            var tier = command.Get("contextWindowTier");
            var requestedModel = command.Get("model");
            var model = requestedModel ?? registeredOwner.ResolveSelectedModelForChat(chat);
            if (string.IsNullOrWhiteSpace(model) || (requestedModel is null && quality is null && tier is null))
                return Fail(Loc.Remote_NothingToConfigure, chat.Id);

            await registeredOwner.ConfigureBackgroundModelAsync(
                chat, registeredOwner.ResolveModelQualitySelection(model, quality), quality, tier);
            await _dataStore.SaveAsync().ConfigureAwait(true);
            return Success(Loc.Get("Remote_ConfigurationUpdated", Loc.Chat_ContextWindow_Model), chat.Id);
        }

        using var lease = await ResolveChatOwnerAsync(chat, command).ConfigureAwait(true);
        var chatVm = lease.Surface;
        if (chatVm is null || chatVm.CurrentChat?.Id != chat.Id)
            return Fail(Loc.Remote_ChatSurfaceActivationFailed, chat.Id);

        if (agentSelection.IsSpecified && chatVm.IsEditingMessage)
        {
            var refused = Fail(Loc.Get("Remote_AgentChangeWhileEditing"), chat.Id);
            refused.AgentSelection = RemoteProjector.BuildAgentSelection(_dataStore, chatVm, chat);
            return refused;
        }

        if (projectSelection.IsSpecified && chatVm.IsExternalSendReserved(chat.Id))
            return Fail(Loc.Remote_ChatAlreadyStartingTurn, chat.Id);

        if (chatVm.StrategyStartError(chat, runOptions, command.Get("model")) is { } startError)
            return Fail(startError, chat.Id);

        if (runOptionsSpecified && (runOptions & ChatRunOptions.Research) != 0)
        {
            var effectiveModel = command.Get("model") ?? chatVm.SelectedModel;
            if (effectiveModel is not null)
                effectiveModel = chatVm.ResolveModelQualitySelection(
                    effectiveModel, command.Get("quality") ?? command.Get("reasoningEffort"));
            if (chatVm.ResearchUnavailableReason(effectiveModel) is { } researchReason)
                return Fail(researchReason, chat.Id);
        }

        var projectChangeError = await PrepareProjectChangeAsync(
                chatVm,
                chat,
                projectSelection)
            .ConfigureAwait(true);
        if (projectChangeError is not null)
            return Fail(projectChangeError, chat.Id);

        var applied = ApplyChatConfiguration(chatVm, command, projectSelection, agentSelection);
        if (runOptionsSpecified)
        {
            chatVm.SetPersistedDraftRunOptions(chat, runOptions);
            applied.Add(Loc.Get("Composer_Strategy"));
        }
        if (applied.Count == 0)
            return Fail(Loc.Remote_NothingToConfigure, chat.Id);

        await _dataStore.SaveAsync().ConfigureAwait(true);
        var result = Success(Loc.Get("Remote_ConfigurationUpdated", string.Join(", ", applied.Distinct())), chat.Id);
        if (agentSelection.IsSpecified)
            result.AgentSelection = RemoteProjector.BuildAgentSelection(_dataStore, chatVm, chat);
        return result;
    }

    private async Task<RemoteCommandResult> SwitchModelNowAsync(RemoteCommand command)
    {
        if (ResolveExplicitChat(command) is not { } chat)
            return Fail(Loc.Remote_ChatNotFound);
        if (TryResolveRegisteredOwner(chat.Id) is not { } owner)
            return Fail(Loc.Get("ModelSwitch_NoLongerPending"), chat.Id);

        var error = await owner.TrySwitchModelNowAsync(chat, command.Get("model"));
        return error is null ? Success(Loc.Get("ModelSwitch_SwitchNow"), chat.Id) : Fail(error, chat.Id);
    }

    /// <summary>A started chat stays with the agent that runs it.</summary>
    private static bool PicksAnotherAgent(Chat chat, RemoteCommand command)
        => command.Get("model") is { Length: > 0 } model && !AgentRuntimeRegistry.CanSelect(chat, model);

    private List<string> ApplyChatConfiguration(
        ChatViewModel chatVm,
        RemoteCommand command,
        ProjectSelection projectSelection,
        AgentSelection agentSelection)
    {
        var applied = new List<string>();
        var setupChat = (command.KeepHostInBackground || command.GetBool("useChatSetup") == true)
                        && chatVm.CurrentChat is { MessageCount: 0, Messages.Count: 0 } emptyChat
            ? emptyChat
            : null;
        var requestedModel = command.Get("model");
        var selectedModel = requestedModel ?? chatVm.SelectedModel;
        if (selectedModel is not null)
            selectedModel = chatVm.ResolveModelQualitySelection(
                selectedModel, command.Get("quality") ?? command.Get("reasoningEffort"));
        var changesModel = requestedModel is not null || selectedModel != chatVm.SelectedModel;
        if (setupChat is not null)
        {
            chatVm.ApplyModelSelection(
                selectedModel,
                command.Get("quality") ?? command.Get("reasoningEffort") ?? chatVm.SelectedQuality,
                command.Get("contextWindowTier") ?? chatVm.SelectedContextWindowTier);
        }

        if (selectedModel is { Length: > 0 } model
            && changesModel)
        {
            if (setupChat is not null)
                setupChat.LastModelUsed = model;
            else
                chatVm.SelectedModel = model;
            applied.Add(Loc.Chat_ContextWindow_Model);
        }

        // Quality and tier are set after the model on purpose: changing the model rebuilds both
        // catalogs, which would otherwise clobber a value applied in the same request.
        if ((command.Get("quality") ?? command.Get("reasoningEffort")) is { Length: > 0 } quality)
        {
            if (setupChat is not null)
                setupChat.LastReasoningEffortUsed =
                    chatVm.NormalizeReasoningEffortFor(chatVm.SelectedModel, quality);
            else
                chatVm.SelectedQuality = quality;
            applied.Add(Loc.Remote_ConfigurationQuality);
        }

        if (command.Get("contextWindowTier") is { Length: > 0 } tier)
        {
            if (setupChat is not null)
                setupChat.LastContextWindowTierUsed =
                    chatVm.NormalizeContextWindowTierFor(chatVm.SelectedModel, tier);
            else
                chatVm.SelectedContextWindowTier = tier;
            applied.Add(Loc.Chat_ContextWindow_Title);
        }

        if (agentSelection.IsSpecified)
        {
            if (agentSelection.Agent is { } selectedAgent)
            {
                chatVm.SelectedSdkAgentName = null;
                chatVm.SetActiveAgent(selectedAgent);
            }
            else if (agentSelection.ExternalName is { Length: > 0 } externalName)
                chatVm.SelectAgentByName(externalName);
            else
                chatVm.ApplyComposerAgentSelection(null);

            applied.Add(Loc.Capability_KindLumi);
        }

        if (projectSelection.IsSpecified)
        {
            if (chatVm.CurrentChat is { } chat && chat.ProjectId != projectSelection.ProjectId)
            {
                chat.ProjectId = projectSelection.ProjectId;
                _dataStore.MarkChatChanged(chat);
                chatVm.OnCurrentChatProjectChangedExternally();
                _main.KeepChatFamilyTogether(chat);
            }
            applied.Add(Loc.Library_Field_Project);
        }

        foreach (var skill in command.GetList("addSkills") ?? [])
        {
            chatVm.AddSkillByName(skill);
            applied.Add(Loc.Capability_KindSkill);
        }

        foreach (var skill in command.GetList("removeSkills") ?? [])
        {
            chatVm.RemoveSkillByName(skill);
            applied.Add(Loc.Capability_KindSkill);
        }

        foreach (var mcp in command.GetList("addMcps") ?? [])
        {
            chatVm.AddMcpServer(mcp);
            applied.Add(Loc.Capability_KindMcp);
        }

        foreach (var mcp in command.GetList("removeMcps") ?? [])
        {
            chatVm.RemoveMcpByName(mcp);
            applied.Add(Loc.Capability_KindMcp);
        }

        return applied;
    }

    private static bool TryParseRunOptions(
        RemoteCommand command,
        out bool isSpecified,
        out ChatRunOptions options,
        out string error)
    {
        options = ChatRunOptions.None;
        error = "";
        if (!command.Arguments.TryGetValue("runOptions", out var raw))
        {
            isSpecified = false;
            return true;
        }

        isSpecified = true;
        if (string.IsNullOrWhiteSpace(raw))
            return true;

        // Chat strategies are exclusive and only a user's composer can start one. Do not add them to
        // the per-message parser shared with manage_chats.
        if (ChatStrategies.Definitions.FirstOrDefault(item => item.Id.Equals(raw.Trim(), StringComparison.OrdinalIgnoreCase)) is { } strategy)
        {
            options = strategy.Activation;
            return true;
        }

        if (ChatRunOptionsParser.TryParse(
                raw.Split(['\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                out options))
            return true;

        error = Loc.Get("Remote_ArgumentInvalid", "runOptions");
        return false;
    }

    private async Task<string?> PrepareProjectChangeAsync(
        ChatViewModel chatVm,
        Chat chat,
        ProjectSelection projectSelection)
    {
        if (!projectSelection.IsSpecified ||
            projectSelection.ProjectId == chat.ProjectId ||
            string.IsNullOrWhiteSpace(chat.WorktreePath))
        {
            return null;
        }

        if (chat.MessageCount > 0 || chat.Messages.Count > 0)
        {
            return Loc.Remote_WorktreeProjectChangeBlocked;
        }

        return await chatVm
            .ClearWorktreeForExternalChatAsync(chat)
            .ConfigureAwait(true);
    }

    private bool TryResolveProjectSelection(
        RemoteCommand command,
        out ProjectSelection selection,
        out string error)
    {
        if (command.Arguments.TryGetValue("projectId", out var rawProjectId)
            && rawProjectId is not null)
        {
            if (string.IsNullOrWhiteSpace(rawProjectId))
            {
                selection = new ProjectSelection(true, null);
                error = "";
                return true;
            }

            if (!Guid.TryParse(rawProjectId, out var projectId)
                || !_dataStore.Data.Projects.Any(project => project.Id == projectId))
            {
                selection = default;
                error = Loc.Remote_ProjectNotFound;
                return false;
            }

            selection = new ProjectSelection(true, projectId);
            error = "";
            return true;
        }

        if (GetAliasedArgument(command, "project", "projectName") is not { } projectName)
        {
            selection = default;
            error = "";
            return true;
        }

        if (string.IsNullOrWhiteSpace(projectName))
        {
            selection = new ProjectSelection(true, null);
            error = "";
            return true;
        }

        var project = _dataStore.Data.Projects.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, projectName, StringComparison.Ordinal));
        if (project is null)
        {
            selection = default;
            error = Loc.Remote_ProjectNotFound;
            return false;
        }

        selection = new ProjectSelection(true, project.Id);
        error = "";
        return true;
    }

    private bool TryResolveAgentSelection(
        RemoteCommand command,
        out AgentSelection selection,
        out string error)
    {
        if (command.Arguments.TryGetValue("agentId", out var rawAgentId))
        {
            if (string.IsNullOrWhiteSpace(rawAgentId))
            {
                selection = new AgentSelection(true, null, null);
                error = "";
                return true;
            }

            if (!Guid.TryParse(rawAgentId, out var agentId)
                || _dataStore.Data.Agents.FirstOrDefault(agent => agent.Id == agentId) is not { } agent)
            {
                selection = default;
                error = Loc.Remote_AgentNotFound;
                return false;
            }

            selection = new AgentSelection(true, agent, null);
            error = "";
            return true;
        }

        if (GetAliasedArgument(command, "agent", "agentName") is not { } agentName)
        {
            selection = default;
            error = "";
            return true;
        }

        selection = string.IsNullOrWhiteSpace(agentName)
            ? new AgentSelection(true, null, null)
            : new AgentSelection(true, null, agentName);
        error = "";
        return true;
    }

    private static string? GetAliasedArgument(RemoteCommand command, string primary, string alias)
    {
        if (command.Arguments.TryGetValue(primary, out var value))
            return value;
        return command.Arguments.TryGetValue(alias, out value) ? value : null;
    }

    private async Task<RemoteCommandResult> ConfigureFeatureAsync(RemoteCommand command)
    {
        var resource = (command.Get("resource") ?? "").Trim().Replace('-', '_').ToLowerInvariant();
        var action = command.Get("featureAction") ?? "list";
        var manager = new LumiFeatureManager(_dataStore, localizeOutput: true);
        IReadOnlySet<Guid>? affectedProjectChatIds = null;
        if (NormalizeFeatureResource(resource) == RemoteProtocol.Resources.Projects
            && action is "update" or "delete"
            && ResolveFeatureProject(command.Get("identifier")) is { } affectedProject)
        {
            affectedProjectChatIds = _dataStore.Data.Chats
                .Where(chat => chat.ProjectId == affectedProject.Id)
                .Select(chat => chat.Id)
                .ToHashSet();
        }

        FeatureChangeResult result;
        try
        {
            result = resource switch
            {
                RemoteProtocol.Resources.Projects or "project" => manager.ManageProjects(
                    action,
                    command.Get("identifier"),
                    command.Get("name"),
                    command.Get("instructions"),
                    command.Get("workingDirectory"),
                    command.GetBool("clearWorkingDirectory")),
                RemoteProtocol.Resources.Skills or "skill" => manager.ManageSkills(
                    action,
                    command.Get("identifier"),
                    command.Get("name"),
                    command.Get("description"),
                    command.Get("content"),
                    command.Get("iconGlyph")),
                RemoteProtocol.Resources.Lumis or "agents" or "agent" or "lumi" => manager.ManageLumis(
                    action,
                    command.Get("identifier"),
                    command.Get("name"),
                    command.Get("description"),
                    command.Get("systemPrompt"),
                    command.Get("iconGlyph"),
                    command.GetList("skillIdentifiers"),
                    command.GetList("toolNames"),
                    command.GetList("mcpServerIdentifiers")),
                RemoteProtocol.Resources.Mcps or "mcp" or "mcp_servers" => manager.ManageMcps(
                    action,
                    command.Get("identifier"),
                    command.Get("name"),
                    command.Get("description"),
                    command.Get("serverType"),
                    command.Get("command"),
                    command.GetList("args"),
                    command.Get("url"),
                    command.GetList("envEntries"),
                    command.GetList("headerEntries"),
                    command.GetList("toolNames"),
                    command.GetInt("timeout"),
                    command.GetBool("clearTimeout"),
                    command.GetBool("isEnabled")),
                RemoteProtocol.Resources.Memories or "memory" => manager.ManageMemories(
                    action,
                    command.Get("identifier"),
                    command.Get("key"),
                    command.Get("content"),
                    command.Get("category")),
                RemoteProtocol.Resources.Jobs or "background_jobs" => manager.ManageJobs(
                    action,
                    command.Get("identifier"),
                    command.Get("name"),
                    command.Get("description"),
                    command.Get("prompt"),
                    command.Get("chatIdentifier"),
                    command.Get("triggerType"),
                    command.Get("scheduleType"),
                    command.GetInt("intervalMinutes"),
                    command.Get("dailyTime"),
                    command.Get("daysOfWeek"),
                    command.GetInt("monthlyDay"),
                    command.Get("cronExpression"),
                    command.Get("runAt"),
                    command.Get("scriptContent"),
                    command.Get("scriptLanguage"),
                    command.GetBool("isTemporary"),
                    command.GetBool("isEnabled"),
                    command.GetBool("runNow"),
                    null,
                    _main.ChatVM.CurrentChat?.Id,
                    command.Get("sourceChatIdentifier"),
                    command.GetList("chatEventTypes")),
                _ => throw new InvalidOperationException(Loc.Get("Remote_UnknownFeatureResource", resource))
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return Fail(ex.Message);
        }

        var isReadOnly = action is "list" or "show" or "search";
        if (!result.DataChanged && !isReadOnly)
            return Fail(result.Message);

        if (result.DataChanged)
        {
            await _main
                .ApplyFeatureChangeAsync(
                    result,
                    NormalizeFeatureResource(resource),
                    affectedProjectChatIds)
                .ConfigureAwait(true);
        }

        return Success(result.Message);
    }

    private static string NormalizeFeatureResource(string resource) => resource switch
    {
        RemoteProtocol.Resources.Projects or "project" => RemoteProtocol.Resources.Projects,
        RemoteProtocol.Resources.Skills or "skill" => RemoteProtocol.Resources.Skills,
        RemoteProtocol.Resources.Lumis or "agents" or "agent" or "lumi" => RemoteProtocol.Resources.Lumis,
        RemoteProtocol.Resources.Mcps or "mcp" or "mcp_servers" => RemoteProtocol.Resources.Mcps,
        RemoteProtocol.Resources.Memories or "memory" => RemoteProtocol.Resources.Memories,
        RemoteProtocol.Resources.Jobs or "background_jobs" => RemoteProtocol.Resources.Jobs,
        _ => resource
    };

    private Project? ResolveFeatureProject(string? identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
            return null;
        return Guid.TryParse(identifier, out var id)
            ? _dataStore.Data.Projects.FirstOrDefault(project => project.Id == id)
            : _dataStore.Data.Projects.FirstOrDefault(project =>
                string.Equals(project.Name, identifier, StringComparison.OrdinalIgnoreCase));
    }

}
