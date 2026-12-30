using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services.Capabilities;
using Lumi.Services.Sources;
using Lumi.UI;
using Lumi.ViewModels;
using StrataTheme.Controls;

namespace Lumi.Services.Remote;

internal sealed record TranscriptMessageWindow(
    IReadOnlyList<ChatMessage> Messages,
    int StartMessageIndex,
    int EndMessageIndex,
    int TotalMessageCount)
{
    public bool HasEarlierMessages => StartMessageIndex > 0;
    public bool HasLaterMessages => EndMessageIndex < TotalMessageCount;
    public bool IsLatestWindow => EndMessageIndex == TotalMessageCount;

    /// <summary>
    /// Exchanges inside the window whose messages the pager stepped over without reading them, oldest first. Quiet job runs
    /// show nothing on the page and are not in <see cref="Messages"/>; of one whose turn is known, only the wake is.
    /// </summary>
    public IReadOnlyList<HiddenExchange> HiddenExchanges { get; init; } = [];

    /// <summary>The exchanges the pager read whole, less quiet job runs and the chat's newest.</summary>
    public IReadOnlyList<WindowExchange> Exchanges { get; init; } = [];
}

/// <summary>An exchange a page steps over: positions [Start, End), and its wake (the user message at Start).</summary>
/// <param name="Turn">What the page shows of it, when an earlier read worked that out.</param>
internal sealed record HiddenExchange(int Start, int End, ChatMessage Wake, FinishedTurn? Turn = null, bool ShowWake = false);

/// <summary>An exchange a page holds: positions [Start, End), and what it counted for.</summary>
internal sealed record WindowExchange(int Start, int End, int VisibleItems, long TextCharacters);

/// <summary>
/// Maps Lumi's in-process domain and view-model state onto the wire contract in
/// <c>Lumi.Remote.Protocol</c>. Everything here is a pure read-side projection: it never mutates
/// Lumi state, so hosting a phone client can't change how the desktop behaves.
/// </summary>
internal static class RemoteProjector
{
    private const string ExternalAgentGlyph = "🤖";

    /// <summary>Tools whose output reads better as a terminal panel than as a tool card.</summary>
    private static readonly HashSet<string> TerminalTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "bash", "shell", "powershell", "run_command", "execute_command", "terminal"
    };

    public static RemoteSnapshot BuildSnapshot(
        DataStore dataStore,
        MainViewModel main,
        IReadOnlyList<string> models,
        bool includeChatList = true,
        bool includeLibrary = true,
        bool isPartial = false,
        bool scoped = false,
        bool includeLaunchpad = false,
        bool libraryCatalogOnly = false)
    {
        var activeChat = main.ChatVM.CurrentChat;
        var settings = BuildSettings(dataStore, models, main.ChatVM, includeNewChat: !scoped);
        settings.DefaultModelChoices = [.. main.SettingsVM.AvailableDefaultModels];
        return new RemoteSnapshot
        {
            Capabilities = ServerCapabilities(dataStore),
            IsPartial = isPartial,
            HostName = dataStore.Data.Settings.DeviceDisplayName,
            IsConnected = main.IsConnected,
            ConnectionStatus = main.ConnectionStatus,
            ActiveChatId = activeChat?.Id,
            ActiveChat = activeChat is null ? null : BuildChat(dataStore, activeChat, main),
            Chats = includeChatList
                ? BuildChatPage(
                    dataStore,
                    main,
                    offset: 0,
                    limit: RemoteProtocol.ChatPageSize,
                    query: null,
                    projectId: null)
                : new RemoteChatPage(),
            ChatsOmitted = !includeChatList,
            Library = includeLibrary ? BuildLibrary(dataStore, libraryCatalogOnly) : new RemoteLibrary(),
            LibraryCatalogOnly = libraryCatalogOnly,
            Settings = settings,
            NewChat = scoped && includeLaunchpad ? BuildNewChatExperience(dataStore, main.ChatVM) : null
        };
    }

    private static RemoteChatTag ProjectTag(ChatTag tag) =>
        new(tag.Id, BoundRequired(tag.Name, RemoteProtocol.MobileMetadataTextLimit), tag.Color);

    /// <param name="projectsFor">Counts each project's chats too, those that match this filter.</param>
    public static RemoteChatFilterOptions BuildChatFilterOptions(DataStore store, Guid? projectId, ChatListFilter? projectsFor = null)
    {
        var options = new RemoteChatFilterOptions();
        var projects = new Dictionary<Guid, (int Chats, int Shown)>();
        var tags = store.Data.ChatTags.ToDictionary(tag => tag.Id,
            tag => new RemoteChatTagCounts(ProjectTag(tag), []));
        var recent = new Dictionary<Guid, DateTimeOffset>();
        foreach (var chat in store.Data.Chats)
        {
            if (chat.IsCompanion)
                continue;
            if (chat.ProjectId is { } id)
            {
                if (recent.GetValueOrDefault(id) < chat.UpdatedAt)
                    recent[id] = chat.UpdatedAt;
                if (projectsFor is { } filter)
                {
                    var isShown = !chat.IsArchived && (filter == default ? chat.HasUnreadMessages : filter.Matches(chat));
                    var counts = projects.GetValueOrDefault(id);
                    projects[id] = (counts.Chats + 1, counts.Shown + (isShown ? 1 : 0));
                }
            }
            if (chat.IsArchived || projectId.HasValue && chat.ProjectId != projectId)
                continue;

            var status = ChatListFilter.StatusOf(chat);
            options.Statuses[status] = options.Statuses.GetValueOrDefault(status) + 1;
            if (chat.TagId is { } tagId && tags.TryGetValue(tagId, out var tag))
                tag.Counts[status] = tag.Counts.GetValueOrDefault(status) + 1;
        }
        options.Tags = [.. tags.Values.OrderBy(t => t.Tag.Name, StringComparer.CurrentCultureIgnoreCase)];
        options.RecentProjects = [.. store.Data.Projects.OrderByDescending(p => recent.GetValueOrDefault(p.Id, p.CreatedAt))
            .Take(8).Select(p => p.Id)];
        if (projectsFor is not null)
        {
            options.Projects = store.Data.Projects.ToDictionary(p => p.Id, p =>
            {
                var (chats, shown) = projects.GetValueOrDefault(p.Id);
                return new RemoteProjectCounts(chats, shown, p.IsRunning);
            });
        }
        return options;
    }

    public static RemoteChatPage BuildChatPage(
        DataStore dataStore,
        MainViewModel main,
        int offset,
        int limit,
        string? query,
        Guid? projectId,
        ChatListFilter filter = default,
        bool groupByStatus = false,
        Guid? retained = null)
    {
        var context = ChatProjectionContext.Create(dataStore, main);
        offset = Math.Max(0, offset);
        limit = Math.Clamp(limit, 1, RemoteProtocol.MaxChatPageSize);
        query = string.IsNullOrWhiteSpace(query) ? null : query.Trim();

        // My Lumi leads the pinned chats while it is on (off, its conversation waits out of sight, as on the PC).
        var companionShown = dataStore.Data.Settings.MyLumi.Enabled && filter == default;
        var listed = dataStore.Data.Chats
            .Where(chat => !chat.IsCompanion || companionShown && projectId is null)
            .Where(chat => projectId is null || chat.ProjectId == projectId)
            // The PC keeps archived chats in a section of their own. Here, searching finds them.
            .Where(chat => query is null ? !chat.IsArchived : filter.Matches(chat) && MatchesQuery(chat, query, context))
            .ToList();
        // The list nests sub-chats under their parents as the PC's sidebar does; search results stand alone, as the
        // PC's search lists them. Each entry carries the chat heading its family, which decides its group.
        var families = query is null ? new ChatFamilies(listed) : null;
        List<(Chat Chat, Chat Root)> matching = families is null
            ?
            [
                .. listed
                    .OrderByDescending(chat => chat.IsCompanion)
                    .ThenByDescending(chat => chat.IsPinned)
                    .ThenByDescending(chat => chat.UpdatedAt)
                    .Select(chat => (chat, chat))
            ]
            :
            [
                .. MainViewModel.OrderedParents(families, filter, groupByStatus, retained)
                    .SelectMany(root => families.SubChatsOf(root).Prepend(root).Select(chat => (chat, root)))
            ];
        var start = Math.Min(offset, matching.Count);
        var end = start + Math.Min(matching.Count - start, limit);
        // A family comes whole, so the phone never shows a parent without its sub-chats.
        while (end < matching.Count && !ReferenceEquals(matching[end].Chat, matching[end].Root))
            end++;
        var pageChats = matching.GetRange(start, end - start);

        var today = DateTimeOffset.Now.Date;
        var yesterday = today.AddDays(-1);
        var weekAgo = today.AddDays(-7);
        string[] labels =
        [
            Loc.ChatGroup_Pinned, Loc.ChatGroup_Today, Loc.ChatGroup_Yesterday, Loc.ChatGroup_Previous7Days,
            Loc.ChatGroup_Older
        ];
        var buckets = new List<RemoteChat>?[labels.Length];
        var byStatus = groupByStatus && families is not null;
        var index = 0;
        Chat? previous = null;
        foreach (var (chat, root) in pageChats)
        {
            if (previous != root)
                index = GroupIndex(root);
            (buckets[index] ??= []).Add(BuildChat(chat, context));
            previous = root;
        }

        var groups = new List<RemoteChatGroup>();
        for (var i = 0; i < labels.Length; i++)
        {
            if (buckets[i] is not { } chats)
                continue;
            ChatFilterStatus? status = byStatus && i > 0 ? (ChatFilterStatus)(i - 1) : null;
            groups.Add(new RemoteChatGroup
            {
                Label = status is { } key ? ChatListFilter.Label(key) : labels[i], Status = status, Chats = chats
            });
        }

        return new RemoteChatPage
        {
            Offset = offset,
            TotalCount = matching.Count,
            HasMore = end < matching.Count,
            Query = query,
            ProjectId = projectId,
            FilterVersion = context.FilterVersion,
            Inbox = offset == 0 && query is null && projectId is null && filter == default && !groupByStatus
                ? BuildChatInbox(main, context) : null,
            PinnedGroupLabel = Loc.ChatGroup_Pinned,
            TodayGroupLabel = Loc.ChatGroup_Today,
            Groups = groups
        };

        // As the PC's sidebar groups them: by the family's latest activity, after the pinned chats.
        int GroupIndex(Chat root)
        {
            if (root.IsPinned || root.IsCompanion)
                return 0;
            if (byStatus)
                return 1 + (int)MainViewModel.FamilyStatus(families!, root, filter, retained)!.Value;

            var date = (families?.LatestActivity(root) ?? root.UpdatedAt).Date;
            return date == today ? 1
                : date == yesterday ? 2
                : date < yesterday && date >= weekAgo ? 3
                : 4;
        }
    }

    // The drawer is open while the launchpad is not. Use the PC's existing notification list, not
    // the phone's first page or a second subscription to all the launchpad's starters and projects.
    private static RemoteChatInbox BuildChatInbox(MainViewModel main, ChatProjectionContext context)
    {
        var waiting = main.NotificationChats.Count - main.UnreadChats.Count;
        var alsoUnread = main.NotificationChats.Take(waiting).Count(entry => entry.Chat.HasUnreadMessages);
        return new RemoteChatInbox(waiting, waiting + main.UnreadChatCount - alsoUnread,
            main.NotificationChats.Take(MaxLaunchpadNeedsYouChats).Select(entry =>
            {
                var chat = entry.Chat;
                var title = BoundRequired(entry.Title, RemoteProtocol.MobileMetadataTextLimit);
                var parent = chat.ParentChatId is { } parentId ? context.Parents.GetValueOrDefault(parentId) : null;
                return new RemoteLaunchpadChat
                {
                    ChatId = chat.Id,
                    Title = title,
                    IsWaiting = entry.NeedsInput,
                    StateLabel = entry.StateLabel,
                    Meta = BoundRequired(entry.NeedsInput ? entry.AskHint : entry.ProjectName ?? Loc.Unread_NoProject,
                        RemoteProtocol.MobileMetadataTextLimit),
                    TimeLabel = entry.TimeLabel,
                    At = ToTheMinute(entry.PendingRequest?.RequestedAt ?? chat.UpdatedAt),
                    // Keep step activity and previews out: they would resend the inbox on every tool call.
                    Summary = new RemoteChat
                    {
                        Id = chat.Id,
                        Title = title,
                        ProjectId = chat.ProjectId,
                        ProjectName = BoundOptional(entry.ProjectName, RemoteProtocol.MobileMetadataTextLimit),
                        Tag = chat.TagId is { } tagId ? context.Tags.GetValueOrDefault(tagId) : null,
                        IsPinned = chat.IsPinned,
                        IsCompanion = chat.IsCompanion,
                        ParentChatId = parent?.Id,
                        ParentChatTitle = BoundOptional(parent?.Title, RemoteProtocol.MobileMetadataTextLimit),
                        SubChatCount = context.SubChatCounts.GetValueOrDefault(chat.Id)
                    }
                };
            }).ToList())
        {
            RunningCount = main.RunningChatCount,
            PausedCount = main.PausedChatCount
        };
    }

    private static DateTimeOffset ToTheMinute(DateTimeOffset moment) =>
        moment.AddTicks(-(moment.Ticks % TimeSpan.TicksPerMinute));

    private static bool MatchesQuery(Chat chat, string query, ChatProjectionContext context)
    {
        if (chat.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
            || (chat.Preview?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
            || chat.TagId is { } tagId && context.Tags.TryGetValue(tagId, out var tag)
                && tag.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return chat.ProjectId is { } projectId
               && context.Projects.TryGetValue(projectId, out var project)
               && project.Name.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    public static RemoteChat BuildChat(DataStore dataStore, Chat chat, MainViewModel main)
        => BuildChat(chat, ChatProjectionContext.Create(dataStore, main));

    private static RemoteChat BuildChat(Chat chat, ChatProjectionContext context)
    {
        context.Owners.TryGetValue(chat.Id, out var owner);
        var isRunning = owner?.IsAssistantBusy(chat.Id) ?? chat.IsRunning;
        var project = chat.ProjectId is { } projectId
            ? context.Projects.GetValueOrDefault(projectId)
            : null;
        var agent = chat.AgentId is { } agentId
            ? context.Agents.GetValueOrDefault(agentId)
            : null;
        var parent = chat.ParentChatId is { } parentId
            ? context.Parents.GetValueOrDefault(parentId)
            : null;

        return new RemoteChat
        {
            Id = chat.Id,
            Title = chat.Title,
            ProjectId = chat.ProjectId,
            ProjectName = project?.Name,
            Tag = chat.TagId is { } tagId ? context.Tags.GetValueOrDefault(tagId) : null,
            AgentId = chat.AgentId,
            AgentName = agent?.Name,
            AgentGlyph = agent?.IconGlyph,
            MessageCount = GetEffectiveMessageCount(chat),
            UpdatedAt = chat.UpdatedAt,
            IsPinned = chat.IsPinned,
            IsRunning = isRunning,
            IsPaused = chat.IsPaused,
            IsSessionActive = owner?.IsSessionActive == true
                              || chat.IsSessionActive || chat.IsRunning || isRunning,
            HasUnreadMessages = chat.HasUnreadMessages,
            IsAwaitingInput = chat.IsAwaitingInput || chat.IsAwaitingApproval,
            ReplyAwaitsInput = chat.ReplyAwaitsInput,
            LastModelUsed = chat.LastModelUsed,
            Preview = GetChatPreview(chat, owner),
            IsCompanion = chat.IsCompanion,
            Companion = chat.IsCompanion ? BuildCompanionProfile() : null,
            ParentChatId = parent?.Id,
            ParentChatTitle = parent?.Title,
            SubChatCount = context.SubChatCounts.GetValueOrDefault(chat.Id)
        };
    }

    private static RemoteCompanionProfile BuildCompanionProfile()
    {
        var profile = MyLumiProfile.Current;
        return new RemoteCompanionProfile
        {
            Name = profile.DisplayName,
            Glyph = profile.UsesGlyph ? profile.Glyph : null,
            ColorId = profile.ColorId,
            Personality = profile.Personality,
        };
    }

    internal static RemoteMyLumiSettings BuildMyLumiSettings(DataStore store)
    {
        var settings = store.Data.Settings.MyLumi;
        var chatId = store.FindChat(settings.ChatId) is { IsCompanion: true } chat ? chat.Id : (Guid?)null;
        return new RemoteMyLumiSettings
        {
            IsEnabled = settings.Enabled && chatId.HasValue,
            IsInviteDismissed = settings.InviteDismissed,
            ChatId = chatId,
            Model = settings.Model,
            DefaultModel = store.Data.Settings.NewChatModel,
            Profile = BuildCompanionProfile(),
            Photo = MyLumiProfile.Current.RemoteThumbnail,
        };
    }

    internal static int GetEffectiveMessageCount(Chat chat) =>
        Math.Max(chat.MessageCount, chat.Messages.Count);

    private sealed record ChatProjectionContext(
        Dictionary<Guid, Project> Projects,
        Dictionary<Guid, RemoteChatTag> Tags,
        string FilterVersion,
        Dictionary<Guid, LumiAgent> Agents,
        Dictionary<Guid, ChatViewModel> Owners,
        Dictionary<Guid, Chat> Parents,
        Dictionary<Guid, int> SubChatCounts)
    {
        public static ChatProjectionContext Create(DataStore dataStore, MainViewModel main)
        {
            var owners = new Dictionary<Guid, ChatViewModel>();
            foreach (var surface in main.ChatSurfaceRegistry.SnapshotSurfaces())
            {
                if (surface.CurrentChat is { } chat)
                    owners.TryAdd(chat.Id, surface);
            }

            if (main.ChatVM.CurrentChat is { } current)
                owners[current.Id] = main.ChatVM;

            // An older chat can enter a filter without changing any first-page row. Ignore
            // activity timestamps and tool progress: they must not make phones re-read a list.
            var version = new RemoteContentHash();
            var tags = dataStore.Data.ChatTags.ToDictionary(tag => tag.Id, ProjectTag);
            foreach (var tag in tags.Values)
            {
                version.Add(tag.Id);
                version.Add(tag.Name);
                version.Add(tag.Color);
            }
            var subChatCounts = new Dictionary<Guid, int>();
            foreach (var chat in dataStore.Data.Chats)
            {
                if (chat.ParentChatId is { } parentId)
                    subChatCounts[parentId] = subChatCounts.GetValueOrDefault(parentId) + 1;
                if (chat.IsCompanion)
                    continue;
                version.Add(chat.Id);
                version.Add(chat.Title);
                version.Add(chat.TagId);
                version.Add(chat.ProjectId);
                version.Add(chat.ParentChatId);
                version.Add(chat.IsPinned);
                version.Add(chat.IsArchived);
                version.Add((int)ChatListFilter.StatusOf(chat));
            }

            var parents = new Dictionary<Guid, Chat>(subChatCounts.Count);
            if (subChatCounts.Count > 0)
            {
                foreach (var chat in dataStore.Data.Chats)
                {
                    if (subChatCounts.ContainsKey(chat.Id))
                        parents.TryAdd(chat.Id, chat);
                }
            }

            return new ChatProjectionContext(
                dataStore.Data.Projects.ToDictionary(static project => project.Id),
                tags,
                RemoteContentHash.Format(version.Value),
                dataStore.Data.Agents.ToDictionary(static agent => agent.Id),
                owners,
                parents,
                subChatCounts);
        }
    }

    internal static ChatViewModel? ResolveChatOwner(MainViewModel main, Guid chatId)
    {
        var displayingLiveOwner = main.ChatSurfaceRegistry
            .SnapshotSurfaces()
            .FirstOrDefault(surface =>
                surface.CurrentChat?.Id == chatId && surface.OwnsLiveChat(chatId));
        if (displayingLiveOwner is not null)
            return displayingLiveOwner;

        if (main.ChatSurfaceRegistry.TryGetOwner(chatId, out var owner))
            return owner;
        if (main.ChatSurfaceRegistry.TryGetLiveOwner(chatId, out var liveOwner))
            return liveOwner;
        return main.ChatVM.CurrentChat?.Id == chatId ? main.ChatVM : null;
    }

    internal static List<string> ServerCapabilities(DataStore store) =>
        OffersLiveBrowser(store)
            ? [.. RemoteProtocol.Capabilities.Server, RemoteProtocol.Capabilities.LiveBrowserV1]
            : [.. RemoteProtocol.Capabilities.Server];

    internal static bool OffersLiveBrowser(DataStore store) =>
        OperatingSystem.IsWindows() && !store.Data.Settings.RemoteAllowInsecureLan;

    /// <summary>
    /// The window that can take back the messages still on their way into a chat's reply: its owner, while it
    /// shows the chat. The phone offers taking one back only while there is one.
    /// </summary>
    internal static ChatViewModel? ResolveSteerOwner(MainViewModel main, Guid chatId) =>
        ResolveChatOwner(main, chatId) is { } owner && owner.CurrentChat?.Id == chatId ? owner : null;

    private static string? GetChatPreview(Chat chat, ChatViewModel? owner)
    {
        if (owner?.CurrentChat?.Id == chat.Id && owner.Messages.Count > 0)
        {
            if (chat.IsCompanion)
                return ChatPreviewHelper.FromMessages(owner.Messages.Select(static vm => vm.Message).ToList(), companion: true)
                       ?? chat.Preview;

            var messages = owner.Messages.Select(static vm => vm.Message).ToList();
            var quiet = ChatRunVisibility.QuietMask(messages);
            for (var index = messages.Count - 1; index >= 0; index--)
            {
                var message = messages[index];
                if (quiet[index] || message.Role is not ("user" or "assistant"))
                    continue;

                var preview = ChatPreviewHelper.FromContent(message.Content);
                if (preview is not null)
                    return preview;
            }
        }

        return chat.Messages.Count > 0
            ? ChatPreviewHelper.FromMessages(chat.Messages, chat.IsCompanion)
            : chat.Preview;
    }

    internal static string? BuildChatPreview(IReadOnlyList<ChatMessage> messages)
        => ChatPreviewHelper.FromMessages(messages);

    /// <summary>
    /// The run whose wake preceded the page, so a page starting inside it keeps the same visibility rules.
    /// </summary>
    internal static ChatRunRecord? RunAtStart(IReadOnlyList<ChatMessage> messages, int index)
    {
        if (index < messages.Count && messages[index].Role == "user")
            return null;

        for (var position = Math.Min(index, messages.Count) - 1; position >= 0; position--)
        {
            if (messages[position].Role == "user")
                return messages[position].Run;
        }

        return null;
    }

    private static readonly Guid AgentSelectionEpoch = Guid.NewGuid();
    private static long _agentSelectionSequence;

    internal static RemoteAgentSelection BuildAgentSelection(DataStore dataStore, ChatViewModel chatVm, Chat chat)
    {
        var agent = chat.AgentId is { } agentId
            ? dataStore.Data.Agents.FirstOrDefault(candidate => candidate.Id == agentId)
            : null;
        var showsChatAgent = chatVm.CurrentChat?.Id == chat.Id && !chatVm.IsEditingMessage;
        return new RemoteAgentSelection(
            chat.AgentId,
            BoundOptional(showsChatAgent ? chatVm.SelectedAgentName : agent?.Name ?? chat.SdkAgentName,
                RemoteProtocol.MobileMetadataTextLimit),
            BoundOptional(showsChatAgent ? chatVm.SelectedAgentGlyph : agent?.IconGlyph ?? (chat.SdkAgentName is null ? null : ExternalAgentGlyph),
                RemoteProtocol.MobileStatusValueLimit),
            new RemoteAgentSelectionVersion(AgentSelectionEpoch, Interlocked.Increment(ref _agentSelectionSequence)));
    }

    internal static RemoteCopilotUsage? BuildCopilotUsage(DataStore dataStore, Chat chat, string? model = null)
    {
        var effectiveModel = string.IsNullOrWhiteSpace(model) ? chat.LastModelUsed : model;
        var isCopilotEligible = !dataStore.Data.Settings.UseBYOKOnly
            && !ByokConfigHelper.IsByokModel(effectiveModel);
        if (!CopilotChatUsage.IsVisibleFor(chat, isCopilotEligible))
            return null;

        var usage = chat.CopilotCreditUsage;
        return usage?.ReportedNanoAiu is { } amount
            ? new RemoteCopilotUsage(amount / 1e9, usage.IsPartial)
            : new RemoteCopilotUsage();
    }

    public static RemoteChatStatus BuildStatus(DataStore dataStore, ChatViewModel chatVm, Chat chat, bool workCards = true)
    {
        var chatId = chat.Id;
        var isActive = chatVm.CurrentChat?.Id == chatId;
        var model = isActive ? chatVm.SelectedModel ?? chat.LastModelUsed : chat.LastModelUsed;
        var agent = BuildAgentSelection(dataStore, chatVm, chat);
        var project = chat.ProjectId is { } projectId
            ? dataStore.Data.Projects.FirstOrDefault(candidate => candidate.Id == projectId)
            : null;

        var isBusy = isActive ? chatVm.IsBusy : chat.IsRunning || chatVm.IsAssistantBusy(chatId);
        var isStreaming = isActive && chatVm.IsStreaming;
        var (continuation, continuationDetail) = chatVm.DescribeContinuation(chat);
        return BoundStatus(new RemoteChatStatus
        {
            ChatId = chatId,
            HasBrowser = OffersLiveBrowser(dataStore) && chatVm.HasBrowserService(chatId),
            IsBusy = isBusy,
            IsPaused = chat.IsPaused,
            PauseId = workCards ? chat.PauseId : null,
            IsStreaming = isStreaming,
            // Only while the run works: a run decided quiet stays current until the next message, and an idle
            // frame that still said so would hide Lumi typing the reply to that message.
            IsQuietJobRun = (isBusy || isStreaming) && chatVm.IsJobRunQuiet(chat),
            IsAwaitingInput = chat.IsAwaitingInput || chat.IsAwaitingApproval,
            ReplyAwaitsInput = chat.ReplyAwaitsInput,
            IsSessionActive = chat.IsSessionActive || chat.IsRunning
                              || isActive && (chatVm.IsSessionActive || chatVm.IsBusy || chatVm.IsStreaming),
            RuntimeCanPause = isBusy || chat.IsSessionActive ? chat.RuntimeCanPause : null,
            SupportsQueuedSends = true,
            QueuedMessages = BuildQueuedMessages(chatVm.GetWaitingSends(chatId), canSteer: isActive && chatVm.SelectedCapabilities.CanSteer),
            Approvals = RemoteApprovals.Project(chatVm.GetPermissionRequests(chatId)),
            HasUnreadMessages = chat.HasUnreadMessages,
            StatusText = isActive ? chatVm.StatusText : null,
            MobileUnreadMark = chat.MobileUnreadMark,
            Model = model,
            ModelSwitch = chatVm.GetModelSwitchState(chat),
            Continuation = workCards || !chat.IsPaused ? continuation : RemoteContinuation.None,
            ContinuationDetail = continuationDetail,
            Running = isActive ? RemoteHeaderProjector.Summarize(chatVm) : null,
            Strategy = RemoteWorkspaceProjector.PageFor(chatVm, chat)?.Header(),
            AvailableStrategies = chatVm.AvailableStrategies(chat),
            ContextCurrentTokens = isActive ? chatVm.ContextCurrentTokens : RemoteHeaderProjector.StoredTokens(chat),
            ContextTokenLimit = isActive ? chatVm.ContextTokenLimit : chat.ContextTokenLimit,
            CopilotUsage = BuildCopilotUsage(dataStore, chat, model),
            PlanContent = RemoteProtocol.TruncateForMobile(
                isActive ? chatVm.PlanContent : chat.PlanContent,
                RemoteProtocol.MobilePlanTextLimit),
            Quality = isActive ? chatVm.SelectedQuality
                : chatVm.GetAutoTierQualityFor(model) ?? chat.LastReasoningEffortUsed,
            QualityLevels = BoundStrings(
                chatVm.GetQualityLevelsFor(model) ?? [],
                RemoteProtocol.MobileStatusValueLimit),
            ContextWindowTier = isActive ? chatVm.SelectedContextWindowTier : chat.LastContextWindowTierUsed,
            ContextWindowTiers = isActive
                ? BoundStrings(
                    chatVm.ContextWindowTiers ?? [],
                    RemoteProtocol.MobileStatusValueLimit)
                : [],
            AgentName = agent.Name,
            AgentId = agent.Id,
            AgentGlyph = agent.Glyph,
            AgentSelectionVersion = agent.Version,
            ProjectName = project?.Name,
            ProjectId = chat.ProjectId,
            UsesWorktree = chat.WorktreePath is { Length: > 0 } worktreePath
                           && Directory.Exists(worktreePath),
            SkillNames = isActive
                ? ChipNames(chatVm.ActiveSkillChips)
                :
                [
                    .. chat.ActiveSkillIds
                        .Select(skillId => dataStore.Data.Skills.FirstOrDefault(skill => skill.Id == skillId)?.Name)
                        .Where(static name => !string.IsNullOrWhiteSpace(name))
                        .Select(static name => name!),
                    .. chat.ActiveExternalSkillNames
                ],
            McpNames = isActive ? ChipNames(chatVm.ActiveMcpChips) : [.. chat.ActiveMcpServerNames],
            RunOptions = FormatRunOptions(isActive && !chatVm.IsEditingMessage ? chatVm.DraftRunOptions : chat.DraftRunOptions),
            AvailableAgents = isActive ? BuildChips(chatVm.AvailableAgentChips) : [],
            AvailableSkills = isActive ? BuildChips(chatVm.AvailableSkillChips) : [],
            AvailableMcps = isActive ? BuildChips(chatVm.AvailableMcpChips) : [],
            AvailableProjects = isActive ? BuildChips(chatVm.AvailableProjectChips) : [],
            HasComposerCatalogs = isActive,
            IsWritingSuggestions = chatVm.IsWritingSuggestions(chatId),
            Suggestions = !dataStore.Data.Settings.SuggestFollowUps ? [] : isActive
                ? new[] { chatVm.SuggestionA, chatVm.SuggestionB, chatVm.SuggestionC }
                    .Where(suggestion => !string.IsNullOrWhiteSpace(suggestion))
                    .ToList()
                : chat.FollowUpSuggestionAssistantMessageId is { } assistantId
                  && (chat.Messages.Count == 0
                      || ChatViewModel.GetLatestSuggestionEligibleAssistantMessageId(chat) == assistantId)
                    ? [.. chat.FollowUpSuggestions]
                    : []
        });
    }

    /// <summary>
    /// The active skill/MCP collections are <c>ObservableCollection&lt;object&gt;</c> on the desktop
    /// (the composer accepts loose items), so read the name defensively rather than casting.
    /// </summary>
    private static List<string> ChipNames(IEnumerable<object> chips)
    {
        var names = new List<string>(RemoteProtocol.MobileStatusCollectionCountLimit);
        foreach (var chip in chips)
        {
            var name = chip switch
            {
                StrataComposerChip typed => typed.Name,
                string text => text,
                _ => chip?.ToString()
            };
            if (string.IsNullOrWhiteSpace(name))
                continue;

            names.Add(BoundRequired(name, RemoteProtocol.MobileMetadataTextLimit));
            if (names.Count == RemoteProtocol.MobileStatusCollectionCountLimit)
                break;
        }

        return names;
    }

    private static List<RemoteChip> BuildChips(IEnumerable<StrataComposerChip> chips) =>
        chips.Select(chip => new RemoteChip
             {
                 Name = BoundRequired(chip.Name, RemoteProtocol.MobileMetadataTextLimit),
                 Glyph = BoundOptional(chip.Glyph, RemoteProtocol.MobileMetadataTextLimit),
                 Description = BoundOptional(chip.SecondaryText, RemoteProtocol.MobileMetadataTextLimit),
                 Value = BoundOptional(chip.Value, RemoteProtocol.MobileIdentifierLimit),
                 Source = chip.SourceLabel == CapabilityOrigin.Lumi.Label
                     ? null
                     : BoundOptional(chip.SourceLabel, RemoteProtocol.MobileMetadataTextLimit)
             })
             .ToList();

    /// <summary>
    /// The chat's queued messages as the phone lists them, oldest first. A message sent from a phone
    /// carries its files in its text, so they are counted from there and left out of the line shown.
    /// <paramref name="canSteer"/> says the owning surface shows this chat and its agent can take a steer.
    /// </summary>
    internal static List<RemoteQueuedMessage>? BuildQueuedMessages(IReadOnlyList<ChatMessage>? queued, bool canSteer)
    {
        if (queued is not { Count: > 0 })
            return null;

        var messages = new List<RemoteQueuedMessage>(
            Math.Min(queued.Count, RemoteProtocol.MobileStatusCollectionCountLimit));
        foreach (var message in queued.Take(RemoteProtocol.MobileStatusCollectionCountLimit))
        {
            var (text, files) = RemoteUserMessageContent.Parse(message.Content, message.Author);
            // A message sent with comments alone shows what it carries, as the desktop's queue does.
            if (string.IsNullOrWhiteSpace(text) && message.Comments is { Count: > 0 } comments)
                text = MessageCommentFormatter.DescribeCount(comments.Count);
            messages.Add(new RemoteQueuedMessage
            {
                Id = message.Id,
                Text = BoundRequired(
                    string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)),
                    RemoteProtocol.MobileStatusValueLimit),
                AttachmentCount = message.Attachments.Count
                                  + files.Count(file => !message.Attachments.Contains(file.Path, StringComparer.OrdinalIgnoreCase)),
                CanEdit = CanEditQueuedMessage(message),
                CanSteerNow = canSteer && message.RunOptions == ChatRunOptions.None
            });
        }

        return messages;
    }

    internal static bool CanEditQueuedMessage(ChatMessage message)
        => message.Attachments.Count == 0
           && message.ReplyTo is null
           && message.Comments is not { Count: > 0 }
           && message.ReferencedChats is not { Count: > 0 }
           && message.RunOptions == ChatRunOptions.None
           && message.Content.Length <= RemoteProtocol.MobileUserTextLimit;

    public static RemoteLibrary BuildLibrary(DataStore dataStore, bool catalogOnly = false)
    {
        var data = dataStore.Data;
        var sources = new SourceCatalog(dataStore);
        return new RemoteLibrary
        {
            Projects = data.Projects.Select(project => new RemoteProject
            {
                Id = project.Id,
                Name = BoundRequired(project.Name, RemoteProtocol.MobileMetadataTextLimit),
                Instructions = BoundOptional(project.Instructions, RemoteProtocol.MobileLibraryPreviewLimit),
                ChatCount = data.Chats.Count(chat => chat.ProjectId == project.Id),
                IsCodingProject = GitService.IsGitRepo(project.WorkingDirectory ?? ""),
                DefaultNewChatsUseWorktree = project.DefaultNewChatsUseWorktree
            }).ToList(),
            Skills = data.Skills.Select(skill => new RemoteSkill
            {
                Id = skill.Id,
                Name = BoundRequired(skill.Name, RemoteProtocol.MobileMetadataTextLimit),
                Description = BoundOptional(skill.DisplayDescription, RemoteProtocol.MobileLibraryPreviewLimit),
                IconGlyph = BoundRequired(skill.IconGlyph, RemoteProtocol.MobileMetadataTextLimit),
                IsBuiltIn = skill.IsBuiltIn
            }).ToList(),
            Lumis = data.Agents.Select(agent => new RemoteLumi
            {
                Id = agent.Id,
                Name = BoundRequired(agent.Name, RemoteProtocol.MobileMetadataTextLimit),
                Description = BoundOptional(agent.DisplayDescription, RemoteProtocol.MobileLibraryPreviewLimit),
                IconGlyph = BoundRequired(agent.IconGlyph, RemoteProtocol.MobileMetadataTextLimit),
                IsBuiltIn = agent.IsBuiltIn,
                SkillCount = agent.SkillIds.Count,
                ToolCount = agent.ToolNames.Count
            }).ToList(),
            CatalogMemoryCount = catalogOnly ? data.Memories.Count : null,
            Memories = catalogOnly ? [] : data.Memories.Select(memory => new RemoteMemory
            {
                Id = memory.Id,
                Key = BoundRequired(memory.Key, RemoteProtocol.MobileMetadataTextLimit),
                Content = BoundRequired(memory.Content, RemoteProtocol.MobileLibraryPreviewLimit),
                Category = BoundRequired(memory.Category, RemoteProtocol.MobileMetadataTextLimit),
                Scope = BoundRequired(memory.Scope, RemoteProtocol.MobileMetadataTextLimit),
                UpdatedAt = memory.UpdatedAt
            }).ToList(),
            McpServers = data.McpServers.Select(server => new RemoteMcpServer
            {
                Id = server.Id,
                Name = BoundRequired(server.Name, RemoteProtocol.MobileMetadataTextLimit),
                Description = BoundOptional(server.Description, RemoteProtocol.MobileMetadataTextLimit),
                ServerType = BoundRequired(server.ServerType, RemoteProtocol.MobileMetadataTextLimit),
                IsEnabled = server.IsEnabled,
                ToolCount = server.Tools.Count
            }).ToList(),
            Jobs = catalogOnly ? [] : dataStore.SnapshotBackgroundJobs().Select(job => new RemoteJob
            {
                Id = job.Id,
                Name = BoundRequired(job.Name, RemoteProtocol.MobileMetadataTextLimit),
                Description = BoundOptional(job.Description, RemoteProtocol.MobileMetadataTextLimit),
                ChatId = job.ChatId,
                SourceChatId = job.SourceChatId,
                SourceChatTitle = job.SourceChatId is { } sourceChatId
                    ? BoundOptional(
                        data.Chats.FirstOrDefault(chat => chat.Id == sourceChatId)?.Title,
                        RemoteProtocol.MobileMetadataTextLimit)
                    : null,
                WatchedSources = job.Watch is { } watch ? BoundOptional(sources.Names(watch), RemoteProtocol.MobileMetadataTextLimit) : null,
                TriggerType = BoundRequired(job.TriggerType, RemoteProtocol.MobileMetadataTextLimit),
                ChatEventTypes = [.. job.ChatEventTypes],
                ScheduleSummary = BoundOptional(job.UpcomingRunDisplay, RemoteProtocol.MobileMetadataTextLimit),
                IsEnabled = job.IsEnabled,
                LastRunStatus = BoundRequired(job.LifecycleDisplay, RemoteProtocol.MobileMetadataTextLimit),
                NextRunAt = job.NextRunAt
            }).ToList(),
            Sources = catalogOnly || !NativeBrowserLogic.IsBrowserScriptAvailable ? [] : sources.Sources.Select(source =>
            {
                var accounts = sources.Connections.Where(connection => connection.Source == source.Id).ToArray();
                return new RemoteSourceSummary(source.Id, source.Name, source.Host, source.HasAccounts ? accounts.Length : null,
                    accounts.Any(account => account.NeedsSignIn));
            }).ToList()
        };
    }

    /// <summary>
    /// The new chat's launchpad, as the desktop's shows it: its greeting, its tabs, For you and the line under the greeting
    /// for no project and the projects most recently used, the setups row with Just chat, and the new starter's places,
    /// each bounded so a profile with many projects stays small.
    /// </summary>
    internal static RemoteNewChatExperience BuildNewChatExperience(DataStore dataStore, ChatViewModel owner)
    {
        var now = DateTimeOffset.Now;
        var data = dataStore.Data;
        var chats = data.Chats;
        var hasHistory = chats.Any(LaunchpadPlanner.HasContent);
        var greeting = LaunchpadPlanner.BuildGreeting(data.Settings.UserName, now.Hour);
        var projects = data.Projects.ToArray().ToDictionary(static project => project.Id);
        var agents = data.Agents.ToArray().ToDictionary(static agent => agent.Id);
        var row = LaunchpadViewModel.BuildSetupChoices(dataStore, owner, now);
        var places = LaunchpadViewModel.BuildPlaces(dataStore, MaxLaunchpadPlaceProjects, MaxLaunchpadPlaceAgents);
        var needsYou = LaunchpadPlanner.SelectNeedsYou(chats, MaxLaunchpadNeedsYouChats, out var waiting);
        var plain = LaunchpadViewModel.PlainSetupFor(dataStore, owner);

        return new RemoteNewChatExperience
        {
            Greeting = greeting.Lead + greeting.Name + greeting.Trail,
            Brief = LaunchpadPlanner.BuildBrief(
                chats.Count(chat => LaunchpadPlanner.ClassifyActive(chat) == LaunchpadChatState.Waiting),
                chats.Count(chat => LaunchpadPlanner.ClassifyActive(chat) == LaunchpadChatState.Reply),
                chats.Count(chat => LaunchpadPlanner.ClassifyActive(chat) is LaunchpadChatState.Working or LaunchpadChatState.Background),
                hasHistory),
            SetupsTitle = Loc.Launchpad_SetupsTitle,
            Setups = row.Select(choice =>
            {
                var setup = ProjectSetup(choice, plain, projects, agents);
                var (tellsWorktree, tell) = LaunchpadViewModel.DescribeTell(choice, row, agents);
                setup.TellsWorktree = tellsWorktree;
                setup.Detail = BoundOptional(tell, RemoteProtocol.MobileMetadataTextLimit);
                return setup;
            }).ToList(),
            Starters = LaunchpadPlanner.SelectStarters(now.Hour, hasHistory).Select(starter => new RemoteChatStarter
            {
                Glyph = starter.Glyph,
                Label = starter.Label,
                Prompt = starter.Prompt
            }).ToList(),
            DefaultModel = ChatViewModel.FormatModelDisplay(plain.ModelId),
            StarterIcons = [.. LaunchpadPlanner.StarterIcons],
            Tabs = LaunchpadStarterCatalog.Order.Select(id => new RemoteLaunchpadTab
            {
                Id = id,
                Title = LaunchpadStarterCatalog.Title(id),
                Starters = LaunchpadStarterCatalog.In(id).Select(ProjectStarter).ToList()
            }).ToList(),
            Scopes =
            [
                ProjectScope(null),
                .. places
                    .Where(static place => place.IsProject)
                    .Take(MaxLaunchpadScopes)
                    .Select(place => ProjectScope(projects.GetValueOrDefault(place.Id)))
                    .Where(static scope => scope.ProjectId is not null)
            ],
            Places = places.Select(place => new RemoteLaunchpadPlace
            {
                Id = place.Id,
                IsProject = place.IsProject,
                Title = BoundRequired(place.Title, RemoteProtocol.MobileMetadataTextLimit),
                Hint = BoundOptional(place.Hint, RemoteProtocol.MobileMetadataTextLimit),
                Setup = ProjectSetup(LaunchpadViewModel.DescribeSetup(place.StarterSetup, projects, agents), plain, projects, agents)
            }).ToList(),
            Labels = new RemoteLaunchpadLabels
            {
                ForYou = Loc.Launchpad_CategoryForYou,
                NewStarter = Loc.Launchpad_NewStarter,
                AddStarter = Loc.Launchpad_NewStarterAdd,
                Search = Loc.Launchpad_OtherSearch,
                Projects = Loc.Launchpad_OtherProjects,
                Agents = Loc.Launchpad_OtherAgents,
                NoMatch = Loc.Launchpad_OtherEmpty,
                DraftSetup = Loc.Launchpad_DraftSetup,
                Keep = Loc.Launchpad_KeepSetup,
                Rename = Loc.Launchpad_StarterRename,
                DontSuggest = Loc.Launchpad_SetupHide,
                Remove = Loc.Launchpad_StarterRemove,
                StartInWorktree = Loc.Launchpad_SetupWorktree,
                StartsIn = Loc.Launchpad_StarterStartsIn,
                Name = Loc.Launchpad_StarterName,
                Icon = Loc.Launchpad_StarterIcon,
                Model = Loc.Launchpad_StarterModel,
                DefaultModel = Loc.Launchpad_StarterDefaultModel,
                DefaultModelNote = Loc.Launchpad_StarterDefaultNote,
                Customize = Loc.Launchpad_StarterMore,
                MoreStarters = Loc.Launchpad_StarterStack,
                MoreStarter = Loc.Launchpad_StarterStackOne
            },
            NeedsYouCount = waiting,
            NeedsYou = waiting switch
            {
                0 => null,
                1 => Loc.Launchpad_NeedsYouOne,
                _ => string.Format(Loc.Culture, Loc.Launchpad_NeedsYouMany, waiting)
            },
            NeedsYouChats = needsYou.Select(entry =>
            {
                var (chat, state) = entry;
                var projectName = chat.ProjectId is { } projectId ? projects.GetValueOrDefault(projectId)?.Name ?? "" : "";
                var preview = state == LaunchpadChatState.Waiting && LaunchpadViewModel.FindPendingQuestion(chat) is { } question
                    ? LaunchpadPlanner.CleanPreview(question)
                    : LaunchpadPlanner.CleanPreview(chat.Preview);
                return new RemoteLaunchpadChat
                {
                    ChatId = chat.Id,
                    Title = BoundRequired(string.IsNullOrWhiteSpace(chat.Title) ? Loc.Library_UntitledChat : chat.Title,
                        RemoteProtocol.MobileMetadataTextLimit),
                    IsWaiting = state == LaunchpadChatState.Waiting,
                    StateLabel = state == LaunchpadChatState.Waiting ? Loc.Launchpad_StateWaiting : Loc.Launchpad_StateReply,
                    Meta = BoundRequired(projectName.Length > 0 && preview.Length > 0 ? projectName + " · " + preview : projectName + preview,
                        RemoteProtocol.MobileMetadataTextLimit),
                    TimeLabel = LibraryViewModel.FormatRelativeTime(chat.UpdatedAt),
                    At = ToTheMinute(chat.UpdatedAt)
                };
            }).ToList()
        };

        RemoteLaunchpadScope ProjectScope(Project? project) => new()
        {
            ProjectId = project?.Id,
            Subtitle = BoundRequired(LaunchpadViewModel.SubtitleFor(data, project), RemoteProtocol.MobileMetadataTextLimit),
            ForYou = LaunchpadViewModel.SelectForYou(data, project, LaunchpadViewModel.CanUseWorktree(project), hasHistory, now)
                .Select(ProjectStarter).ToList()
        };
    }

    /// <summary>The most projects whose For you and subtitle the phone gets; another project's new chat uses no project's.</summary>
    internal const int MaxLaunchpadScopes = 24;

    /// <summary>The most projects and agents the new starter's places hold on the phone, most recently used first.</summary>
    internal const int MaxLaunchpadPlaceProjects = 60;
    internal const int MaxLaunchpadPlaceAgents = 30;

    /// <summary>The most waiting chats the phone lists; the count says how many there are.</summary>
    internal const int MaxLaunchpadNeedsYouChats = 8;

    private static RemoteLaunchpadStarter ProjectStarter(LaunchpadStarterSpec starter) => new()
    {
        Id = starter.Id,
        Icon = LaunchpadStarterCatalog.IconKeyOf(starter.Id),
        Label = BoundRequired(starter.Label, RemoteProtocol.MobileMetadataTextLimit),
        Prompt = BoundRequired(starter.Prompt, RemoteProtocol.MobileMetadataTextLimit),
        Reason = BoundOptional(starter.Reason, RemoteProtocol.MobileMetadataTextLimit)
    };

    /// <summary>
    /// A starter as the phone shows it and names it back: its place, checkout, and its model and effort unless it starts
    /// with the default model (<see cref="RemoteChatSetup.Model"/> then says what that is now), with its words.
    /// </summary>
    private static RemoteChatSetup ProjectSetup(
        LaunchpadSetupChoice choice,
        LaunchpadSetupSpec plain,
        IReadOnlyDictionary<Guid, Project> projects,
        IReadOnlyDictionary<Guid, LumiAgent> agents)
    {
        var spec = choice.Spec;
        var project = spec.ProjectId is { } projectId ? projects.GetValueOrDefault(projectId) : null;
        var agent = spec.AgentId is { } agentId ? agents.GetValueOrDefault(agentId) : null;
        var start = LaunchpadViewModel.Resolve(spec, plain);
        var note = LaunchpadStarterEditor.UsesTextOf(choice);
        return new RemoteChatSetup
        {
            // A kept starter is named by its own id, which outlives changes to what it starts with.
            Id = choice.Pin is { } pin ? pin.Id.ToString("N") : $"{spec.ProjectId:N}:{spec.AgentId:N}:{spec.UseWorktree}:{spec.ModelId}:{spec.Effort}",
            Title = BoundRequired(choice.Title, RemoteProtocol.MobileMetadataTextLimit),
            Description = BoundRequired(choice.Meta, RemoteProtocol.MobileMetadataTextLimit),
            Glyph = project is not null ? ChatMark.InitialOf(project.Name) : agent?.IconGlyph ?? "✦",
            ProjectId = spec.ProjectId,
            ProjectName = project?.Name,
            AgentId = spec.AgentId,
            AgentName = agent?.Name,
            AgentGlyph = agent?.IconGlyph,
            UseWorktree = spec.UseWorktree,
            Model = start.ModelId,
            Quality = start.Effort is null ? null : ModelSelectionHelper.EffortToDisplay(start.Effort),
            Effort = start.Effort,
            IsDefaultModel = spec.ModelId is null,
            PlaceTitle = BoundOptional(choice.PlaceTitle, RemoteProtocol.MobileMetadataTextLimit),
            Icon = choice.Icon,
            IsKept = choice.IsPinned,
            CanHide = !choice.IsPinned && !spec.IsJustChat,
            Note = BoundOptional(note.Length > 0 ? note : LaunchpadStarterEditor.RetiredNoteOf(choice), RemoteProtocol.MobileMetadataTextLimit),
            CanUseWorktree = LaunchpadViewModel.CanUseWorktree(project)
        };
    }

    public static RemoteSettings BuildSettings(
        DataStore dataStore,
        IReadOnlyList<string> models,
        ChatViewModel? chatVm = null,
        bool includeNewChat = true)
    {
        var settings = dataStore.Data.Settings;
        return new RemoteSettings
        {
            UserName = settings.UserName ?? "",
            NewChat = includeNewChat && chatVm is not null ? BuildNewChatExperience(dataStore, chatVm) : null,
            IsDarkTheme = settings.IsDarkTheme,
            PreferredModel = settings.NewChatModel,
            ReasoningEffort = settings.ReasoningEffort,
            SendWithEnter = settings.SendWithEnter,
            ShowToolCalls = settings.ShowToolCalls,
            ShowReasoning = settings.ShowReasoning,
            ShowTimestamps = settings.ShowTimestamps,
            ResponseDetail = settings.ResponseDetail.ToString(),
            SuggestFollowUps = settings.SuggestFollowUps,
            UseByokOnly = settings.UseBYOKOnly,
            AvailableModels = models.ToList(),
            // An agent lists its models only once asked, so what was picked before that is named here too: its chats' own
            // models, and the agent itself.
            ModelDisplayNames = models
                .Union(models.Where(AgentRuntimeRegistry.IsAgentModel).Select(static model => AgentRuntimeRegistry.Prefix + AgentRuntimeRegistry.RuntimeId(model)))
                .Union(dataStore.Data.Chats.Select(chat => chat.LastModelUsed).OfType<string>().Where(AgentRuntimeRegistry.IsAgentModel))
                .Select(model => $"{model}={ChatViewModel.FormatModelDisplay(model) ?? model}")
                .ToList(),
            ModelReasoningEfforts = BuildReasoningEffortMap(models, chatVm),
            ModelContextWindowTiers = BuildContextWindowTierMap(models, chatVm),
            ModelOptions = BuildModelOptions(models, chatVm),
            PhoneNotificationsEnabled = settings.PhoneNotificationsEnabled,
            PhoneNotificationAwayMinutes = settings.PhoneNotificationAwayMinutes,
            WebPushKey = WebPush.PublicKeyOf(settings.RemoteWebPushKey),
            MyLumi = BuildMyLumiSettings(dataStore),
            ModelDefaults = chatVm is null
                ? []
                : models.Select(model =>
                {
                    var effort = chatVm.DefaultReasoningEffortFor(model);
                    var tier = chatVm.NormalizeContextWindowTierFor(model, settings.ContextWindowTier);
                    return new RemoteModelDefaults
                    {
                        Model = model,
                        Quality = chatVm.GetAutoTierQualityFor(model)
                            ?? (effort is null ? null : ModelSelectionHelper.EffortToDisplay(effort)),
                        ContextWindowTier = tier is null ? null : ModelSelectionHelper.ContextWindowTierToDisplay(tier)
                    };
                }).ToList()
        };
    }

    /// <summary>
    /// The picker's rows as the desktop's own picker builds them — the same names, account groups,
    /// facts and pins — so the phone lists the models exactly as the PC does.
    /// </summary>
    private static List<RemoteModelOption> BuildModelOptions(IReadOnlyList<string> models, ChatViewModel? chatVm)
    {
        if (chatVm is null)
            return [];

        return chatVm.CreateModelOptions(models).Select(option => new RemoteModelOption
        {
            Model = option.Id,
            SelectionAliases = option.SelectionAliases.ToList(),
            DisplayName = BoundOptional(option.DisplayName, RemoteProtocol.MobileMetadataTextLimit),
            ProviderName = BoundOptional(option.ProviderName, RemoteProtocol.MobileMetadataTextLimit),
            Account = ByokConfigHelper.IsByokModel(option.Id) || AgentRuntimeRegistry.IsAgentModel(option.Id)
                || (CopilotAccountSelection.IsQualified(option.Id)
                    && !string.Equals(option.ProviderName, Loc.Get("EasyConnect_GitHubName"), StringComparison.Ordinal))
                ? BoundOptional(option.ProviderName, RemoteProtocol.MobileMetadataTextLimit)
                : null,
            IsPinned = option.IsPinned,
            IsFusion = option.IsFusion,
            Cost = option.CostBadge,
            ContextSize = option.ContextShort,
            Status = option.RequiresOptIn ? Loc.ModelPicker_NeedsEnabling : null
        }).ToList();
    }

    /// <summary>
    /// Each model's effort-control labels, including native Fusion tiers, as <c>model=Low,High</c> lines.
    ///
    /// <para>The phone needs this to offer an effort control on a chat that does not exist yet — it
    /// defers creation until the first message, so there is no chat status to read levels from.
    /// Models that support no effort are omitted rather than listed empty, so the phone can treat
    /// "absent" and "none" identically.</para>
    /// </summary>
    private static List<string> BuildReasoningEffortMap(IReadOnlyList<string> models, ChatViewModel? chatVm)
    {
        if (chatVm is null)
            return [];

        var map = new List<string>();
        foreach (var model in models)
        {
            if (chatVm.GetQualityLevelsFor(model) is not { Length: > 0 } levels)
                continue;

            map.Add($"{model}={string.Join(',', levels)}");
        }

        return map;
    }

    private static List<string> BuildContextWindowTierMap(
        IReadOnlyList<string> models,
        ChatViewModel? chatVm)
    {
        if (chatVm is null)
            return [];

        var map = new List<string>();
        foreach (var model in models)
        {
            if (chatVm.GetContextWindowTiersFor(model) is not { Length: > 1 } tiers)
                continue;

            map.Add($"{model}={string.Join(',', tiers)}");
        }

        return map;
    }

    /// <summary>
    /// Projects a flat message list into the turn/item shape the phone renders. Grouping is done
    /// here rather than on the device so the client stays thin and a protocol bump can change the
    /// presentation without shipping a new app.
    /// </summary>
    public static RemoteTranscript BuildTranscript(
        Chat chat,
        IReadOnlyList<ChatMessage> messages,
        RemoteChatStatus status,
        bool showReasoning,
        bool showToolCalls,
        long revision,
        string? revisionEpoch = null,
        bool compact = false,
        string? workingDirectory = null,
        IReadOnlyList<ChatMessage>? activitySourceMessages = null,
        IReadOnlySet<string>? runningBackgroundToolCallIds = null,
        RemoteWorkCards? workCards = null,
        bool canTakeBackSteers = false)
        => BuildTranscript(
            chat,
            new TranscriptMessageWindow(messages, 0, messages.Count, messages.Count),
            status,
            showReasoning,
            showToolCalls,
            revision,
            revisionEpoch,
            compact,
            workingDirectory,
            activitySourceMessages ?? messages,
            runningBackgroundToolCallIds,
            jobRunRows: ChatRunVisibility.Rows(ChatRunVisibility.Entries(messages), chat.IsCompanion),
            workCards: workCards,
            canTakeBackSteers: canTakeBackSteers);

    // canTakeBackSteers: a window on the PC can take back the messages still on their way into the reply
    // (ResolveSteerOwner), so the phone offers Edit, Move to queue and Cancel beside them.
    public static RemoteTranscript BuildTranscript(
        Chat chat,
        TranscriptMessageWindow window,
        RemoteChatStatus status,
        bool showReasoning,
        bool showToolCalls,
        long revision,
        string? revisionEpoch = null,
        bool compact = false,
        string? workingDirectory = null,
        IReadOnlyList<ChatMessage>? activitySourceMessages = null,
        IReadOnlySet<string>? runningBackgroundToolCallIds = null,
        IReadOnlySet<string>? authorizedImagePaths = null,
        IReadOnlyDictionary<Guid, ChatRunRow>? jobRunRows = null,
        ChatRunRecord? startingRun = null,
        RemoteWorkCards? workCards = null,
        RemoteFinishedTurns.Reading? finished = null,
        AgentRuntime? runtime = null,
        bool canTakeBackSteers = false)
    {
        var transcript = new RemoteTranscript
        {
            ChatId = chat.Id,
            Title = chat.Title,
            RevisionEpoch = revisionEpoch,
            Revision = revision,
            WindowStartMessageIndex = window.StartMessageIndex,
            WindowEndMessageIndex = window.EndMessageIndex,
            TotalRawMessageCount = window.TotalMessageCount,
            HasEarlierMessages = window.HasEarlierMessages,
            HasLaterMessages = window.HasLaterMessages,
            IsLatestWindow = window.IsLatestWindow,
            Status = status
        };

        RemoteTranscriptTurn? turn = null;
        RemoteTranscriptItem? toolGroup = null;
        RemoteTranscriptItem? compactActivity = null;
        var compactSource = activitySourceMessages ?? window.Messages;
        // Paths the whole chat made showable, when the source is only the window's part of it.
        var windowImagePaths = RemoteMarkdownImageFiles.BuildAuthorizedPaths(compactSource);
        if (authorizedImagePaths is { Count: > 0 })
            windowImagePaths = new HashSet<string>(windowImagePaths.Concat(authorizedImagePaths),
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var imagePaths = windowImagePaths;

        if (chat.IsCompanion)
            return BuildCompanionTranscript(transcript, window, imagePaths, runningBackgroundToolCallIds,
                startingRun, jobRunRows, workCards is not null);

        RemoteTranscriptTurn EnsureTurn()
        {
            if (turn is not null)
                return turn;

            turn = new RemoteTranscriptTurn { Id = $"turn-{transcript.Turns.Count}" };
            transcript.Turns.Add(turn);
            return turn;
        }

        void EnsureCompactActivity(ChatMessage message)
        {
            if (!compact || compactActivity is not null)
                return;

            compactActivity = workCards is not null
                ? RemoteWorkCards.PlaceFor(message)
                : BuildCompactActivityForMessage(
                    compactSource,
                    message.Id,
                    workingDirectory,
                    runningBackgroundToolCallIds);
            if (compactActivity is null)
                return;

            EnsureTurn().Items.Add(compactActivity);
        }

        var shownSkills = new ShownSkills();
        var backgroundTurn = startingRun;
        foreach (var message in window.Messages)
        {
            if (message.Role == "user")
                backgroundTurn = message.Run;
            if (ChatRunVisibility.IsHidden(backgroundTurn, message))
            {
                if (message.Role == "user" && jobRunRows?.TryGetValue(message.Id, out var jobRow) == true)
                {
                    var kind = message.Activity is { } activity ? ChatStrategies.Activity(activity.Kind) : null;
                    if (message.Activity is not null && kind is null)
                        continue;
                    turn = new RemoteTranscriptTurn { Id = $"turn-{transcript.Turns.Count}" };
                    transcript.Turns.Add(turn);
                    toolGroup = null;
                    compactActivity = null;
                    turn.Items.Add(kind is not null
                        ? BuildActivityItem(message, jobRow, kind, workCards is not null, revision)
                        : BuildJobRunItem(message, jobRow));
                    // What Lumi says next is an answer, not the end of the work in this row.
                    if (kind is not null)
                        turn = null;
                }

                continue;
            }

            if (!IsCompactTechnicalMessage(message))
                compactActivity = null;

            var skills = shownSkills.Take(message);
            switch (message.Role)
            {
                case "user":
                    // A user message always opens a new turn.
                    turn = new RemoteTranscriptTurn { Id = $"turn-{transcript.Turns.Count}" };
                    transcript.Turns.Add(turn);
                    toolGroup = null;
                    compactActivity = null;
                    var said = BuildUserItem(message, canTakeBackSteers);
                    said.Skills = skills;
                    turn.Items.Add(said);
                    break;

                case "assistant" when !string.IsNullOrWhiteSpace(message.Content):
                    toolGroup = null;
                    var answered = BuildAssistantItem(
                        message,
                        imagePaths);
                    answered.Skills = skills;
                    EnsureTurn().Items.Add(answered);
                    break;

                case "reasoning":
                    toolGroup = null;
                    if (compact)
                        EnsureCompactActivity(message);
                    else if (showReasoning)
                        EnsureTurn().Items.Add(BuildReasoningItem(message));
                    break;

                case "error":
                    toolGroup = null;
                    EnsureTurn().Items.Add(new RemoteTranscriptItem
                    {
                        Id = message.Id.ToString("N"),
                        Kind = RemoteProtocol.ItemKinds.Error,
                        Text = RemoteProtocol.TruncateForMobile(
                            message.Content,
                            RemoteProtocol.MobileAssistantTextLimit),
                        Timestamp = message.Timestamp,
                        CanRetry = window.IsLatestWindow && ReferenceEquals(message, window.Messages[^1])
                                   && window.HiddenExchanges.LastOrDefault()?.End != window.EndMessageIndex
                                   && chat.LastRetriedErrorId != message.Id
                                   && !status.IsBusy && !status.IsStreaming && !status.IsPaused && !status.IsAwaitingInput
                                   && ChatViewModel.TryGetRetryPrompt(window.Messages,
                                       runtime is null
                                           ? CopilotService.ClassifyPersistedSendFailure(message.FailureDisposition, message.Content)
                                           : runtime.Service?.ClassifyPersistedSendFailure(message.FailureDisposition, message.Content),
                                       out _)
                    });
                    break;

                case "tool":
                    if (IsUnboundInput(message)
                        || !compact && !showToolCalls && !IsInputCard(message) && !IsAnnouncedFile(message))
                    {
                        toolGroup = null;
                        break;
                    }

                    if (compact && !IsInputCard(message) && !IsAnnouncedFile(message))
                    {
                        EnsureCompactActivity(message);
                        toolGroup = null;
                    }
                    else
                    {
                        AppendToolLike(
                            EnsureTurn(),
                            message,
                            ref toolGroup,
                            runningBackgroundToolCallIds);
                    }
                    break;

                default:
                    toolGroup = null;
                    if (!string.IsNullOrWhiteSpace(message.Content))
                    {
                        EnsureTurn().Items.Add(new RemoteTranscriptItem
                        {
                            Id = message.Id.ToString("N"),
                            Kind = RemoteProtocol.ItemKinds.Assistant,
                            Text = RemoteProtocol.TruncateForMobile(
                                message.Content,
                                RemoteProtocol.MobileAssistantTextLimit),
                            Author = message.Author,
                            Timestamp = message.Timestamp,
                            InlineImages = null
                        });
                    }

                    break;
            }
        }

        if (compact)
            ProjectCompletedWork(transcript, compactSource, runningBackgroundToolCallIds);
        if (compact && workCards is not null)
            workCards.Apply(transcript, compactSource, workingDirectory, runningBackgroundToolCallIds);
        foreach (var exchange in window.HiddenExchanges)
        {
            var wakeId = exchange.Wake.Id.ToString("N");
            if (exchange.Turn is { } known && transcript.Turns.FindIndex(shown => shown.Items is [var first, ..] && first.Id == wakeId) is >= 0 and var place)
            {
                var worked = known.ToTurn();
                worked.Id = transcript.Turns[place].Id;
                transcript.Turns[place] = worked;
            }
        }

        // The plan is chat-level state, not a transcript row. Appending it to the last turn pinned a
        // full-size card to the bottom of every refresh, which pushed the actual conversation up and
        // re-rendered the whole plan on every token. It travels on RemoteChatStatus.PlanContent
        // instead, where the phone can show it on demand.

        BoundTranscript(transcript);
        finished?.Keep(window, transcript);
        return EnforceTranscriptWireLimit(transcript, compact ? compactSource : null);
    }

    private static RemoteTranscriptItem BuildJobRunItem(ChatMessage wake, ChatRunRow row)
    {
        var item = BuildUserItem(wake);
        item.Timestamp = row.At;
        item.JobRunStatus = row.Status ?? "";
        item.JobRunChecking = row.IsPending ? true : null;
        item.JobRunCount = row.RunCount > 1 ? row.RunCount : null;
        return item;
    }

    // Any phone shows it as a line of finished or ongoing work, which opens to the updates between the two messages.
    private static RemoteTranscriptItem BuildActivityItem(ChatMessage wake, ChatRunRow row, ChatActivityKind kind, bool cards, long revision)
    {
        var id = $"{row.FirstWakeId:N}-{wake.Id:N}";
        var label = kind.Describe(wake, row);
        // The steps under an open row can change without another report arriving.
        var version = row.IsPending ? ~revision : row.At.UtcTicks;
        return new RemoteTranscriptItem
        {
            Id = $"{kind.RowKey}-{row.FirstWakeId:N}",
            Kind = RemoteProtocol.ItemKinds.Activity,
            ActivityId = id,
            Label = label,
            Icon = kind.IconKey,
            Status = row.IsPending ? "InProgress" : "Completed",
            DetailVersion = version,
            Timestamp = row.At,
            Cards = cards ? [new RemoteWorkCard
            {
                Id = id, Label = label, Icon = kind.IconKey, IsActive = row.IsPending, DetailVersion = version
            }] : null
        };
    }

    /// <summary>Details for a grouped activity. Its stored wake identifies the renderer, not the caller.</summary>
    internal static async Task<RemoteActivityDetails?> BuildGroupedActivityAsync(
        DataStore store, Guid chatId, string activityId, bool cards = false)
    {
        if (activityId.Split('-') is not [var first, var last]
            || !Guid.TryParseExact(first, "N", out var firstWakeId) || !Guid.TryParseExact(last, "N", out var lastWakeId)
            || store.FindChat(chatId) is not { } chat
            || await store.FindChatMessageAsync(chat, firstWakeId) is not { Activity: { } activity }
            || ChatStrategies.Activity(activity.Kind) is not { } kind)
            return null;

        var lines = await kind.ReadAsync(store, chat, firstWakeId, lastWakeId).ConfigureAwait(true);
        if (cards)
            return new RemoteActivityDetails
            {
                ChatId = chatId,
                ActivityId = activityId,
                Steps = lines.TakeLast(RemoteProtocol.WorkStepCountLimit).Select((line, index) => new RemoteWorkStep
                {
                    Id = $"{kind.LineKey}-{index}", Name = line.NamedText, Icon = line.IconKey ?? TranscriptIcons.Chat,
                    // A phone fits only the start of a long report in a step's one-line heading.
                    Result = line.Text
                }).ToList()
            };
        return new RemoteActivityDetails
        {
            ChatId = chatId,
            ActivityId = activityId,
            Tools = lines.TakeLast(RemoteProtocol.MobileActivityToolCountLimit).Select((line, index) => new RemoteToolCall
            {
                Id = $"{kind.LineKey}-{index}",
                Name = kind.Id,
                DisplayName = line.NamedText,
                Icon = line.IconKey ?? TranscriptIcons.Chat,
                Output = line.Text
            }).ToList()
        };
    }

    /// <summary>
    /// The exchange that ends at <paramref name="end"/>: where it starts and its wake. Once
    /// <paramref name="useIndex"/>, a paged source finds it from its exchange index, so a long streak of
    /// exchanges the page steps over is never read; otherwise the messages are searched back.
    /// </summary>
    private static (int Start, ChatMessage Wake) PreviousExchange(IReadOnlyList<ChatMessage> messages, int end, bool useIndex)
    {
        if (useIndex && messages is RemoteMessageSource paged && paged.TryFindExchangeStart(end, out var found))
            return (found.Position, new ChatMessage
            {
                Id = found.Id, Role = "user", JobRun = found.Run as JobRunRecord, Activity = found.Run as ChatActivity
            });

        var start = FindCompactTurnStart(messages, end);
        return (start, messages[start]);
    }

    // The window's messages: [start, end) less the hidden exchanges, which are given newest first. One that shows is there with its wake.
    private static TranscriptMessageWindow WindowExcept(
        IReadOnlyList<ChatMessage> messages,
        int start,
        int end,
        List<HiddenExchange> hidden,
        Func<ChatMessage, bool>? include = null)
    {
        hidden.Reverse();
        var selected = new List<ChatMessage>();
        var next = 0;
        for (var index = start; index < end; index++)
        {
            if (next < hidden.Count && hidden[next].Start == index)
            {
                if (hidden[next].Turn is not null || hidden[next].ShowWake)
                    selected.Add(hidden[next].Wake);
                index = hidden[next++].End - 1;
                continue;
            }

            var message = messages[index];
            if (include is null || include(message))
                selected.Add(message);
        }

        return new TranscriptMessageWindow(selected, start, end, messages.Count) { HiddenExchanges = hidden };
    }

    /// <summary>
    /// My Lumi's page of the transcript: up to <paramref name="maxRows"/> of the rows <see cref="BuildCompanionTranscript"/>
    /// shows, charged for their text as the compact window charges visible items. Its hidden work (reasoning, tool
    /// steps) rides along uncounted, so a long run of steps can never push the bubbles around it off the page, and the
    /// raw indexes stay the paging cursor.
    /// </summary>
    internal static TranscriptMessageWindow SelectCompanionTranscriptWindow(
        IReadOnlyList<ChatMessage> messages,
        int? beforeMessageIndex,
        int maxRows,
        int textBudgetCharacters = RemoteProtocol.CompactTranscriptWindowTextBudgetCharacters,
        IReadOnlyDictionary<Guid, ChatRunRow>? jobRunRows = null)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRows, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(textBudgetCharacters, 1);

        var total = messages.Count;
        if (total == 0)
            return new TranscriptMessageWindow([], 0, 0, 0);

        var end = Math.Clamp(beforeMessageIndex ?? total, 1, total);
        var start = end;
        var rows = 0;
        long textCharacters = 0;
        var full = false;
        var hidden = new List<HiddenExchange>();
        while (start > 0 && rows < maxRows && !full)
        {
            // A quiet job run does not show in My Lumi at all, so it takes no room on the page. The page steps
            // over it unread (after the first, through the source's exchange index): a long silent watch
            // costs no more to read back through than the exchange before it.
            var (exchangeStart, wake) = PreviousExchange(messages, start, hidden.Count > 0);
            if (ChatRunVisibility.IsQuietWake(wake) && !(start == total && messages[start - 1].Role == "error"))
            {
                var show = wake.Activity is not null && jobRunRows?.ContainsKey(wake.Id) != false;
                if (show)
                    rows++;
                hidden.Add(new HiddenExchange(exchangeStart, start, wake, ShowWake: show));
                start = exchangeStart;
                continue;
            }

            while (start > exchangeStart && rows < maxRows)
            {
                var candidate = messages[start - 1];
                if (IsCompanionRow(candidate))
                {
                    var cost = EstimateTranscriptTextCharacters(candidate, Math.Max(0, textBudgetCharacters - textCharacters));
                    // The first row always fits, so paging moves on even past one longer than a page.
                    if (rows > 0 && textCharacters + cost > textBudgetCharacters)
                    {
                        full = true;
                        break;
                    }

                    rows++;
                    textCharacters += cost;
                }

                start--;
            }
        }

        return WindowExcept(messages, start, end, hidden);
    }

    // The messages BuildCompanionTranscript shows as rows (keep the two in step).
    private static bool IsCompanionRow(ChatMessage message) => message.Role switch
    {
        "user" => !string.Equals(message.Author, Services.MyLumi.CompanionText.EventAuthor, StringComparison.Ordinal),
        "assistant" => Services.MyLumi.CompanionText.ShownText(message) is not null,
        "tool" when message.ToolName == Services.MyLumi.CompanionText.SendMessageTool
            => Services.MyLumi.CompanionText.ShownText(message) is not null,
        "tool" => message.ToolName == "manage_chats" && message.LinkedChatId is not null
                  || IsAnnouncedFile(message) && message.ToolStatus == "Completed"
                  || IsInputCard(message),
        "error" => true,
        _ => false,
    };

    /// <summary>
    /// Where a message of My Lumi's shows (<see cref="RemoteProtocol.PlaceOfMessage"/>), given the exchange it is in. Its work
    /// shows nowhere, so a step leads to what came next, or else to what came before.
    /// </summary>
    internal static RemoteActivityDetails? PlaceInCompanion(Guid chatId, string messageId, IReadOnlyList<ChatMessage> exchange) =>
        (exchange.SkipWhile(message => message.Id.ToString("N") != messageId).FirstOrDefault(IsCompanionRow)
            ?? exchange.LastOrDefault(IsCompanionRow)) is { } shown
            ? new RemoteActivityDetails { ChatId = chatId, ActivityId = messageId, Rows = [new() { Id = shown.Id.ToString("N") }] }
            : null;

    /// <summary>The cards in My Lumi's transcript that open a chat it started or handed work to.</summary>
    internal static List<RemoteTranscriptItem> LinkedChatCards(RemoteTranscript transcript) =>
        transcript.Turns.SelectMany(static turn => turn.Items)
            .Where(static item => item is { Kind: RemoteProtocol.ItemKinds.Chat, LinkedChatId: not null })
            .ToList();

    /// <summary>A card shows its chat as it stands now, not as it was when the card was made.</summary>
    internal static void ShowLinkedChat(RemoteTranscriptItem card, Chat chat)
    {
        card.Label = chat.Title;
        card.LinkedChatState = chat.ListState.ToString();
    }

    /// <summary>
    /// My Lumi as the phone shows it, a chat of bubbles: the user's messages (not the cues Lumi gets in their
    /// place), each of Lumi's messages split as the desktop splits it, the wakes between them and anything it
    /// asks. Its work — reasoning, tools, words written alongside them — stays on the PC.
    /// </summary>
    private static RemoteTranscript BuildCompanionTranscript(
        RemoteTranscript transcript,
        TranscriptMessageWindow window,
        IReadOnlySet<string> imagePaths,
        IReadOnlySet<string>? runningBackgroundToolCallIds,
        ChatRunRecord? backgroundTurn,
        IReadOnlyDictionary<Guid, ChatRunRow>? jobRunRows,
        bool cards)
    {
        transcript.IsCompanion = true;
        transcript.Companion = BuildCompanionProfile();
        RemoteTranscriptTurn? turn = null;
        RemoteTranscriptTurn EnsureTurn()
        {
            if (turn is not null)
                return turn;

            turn = new RemoteTranscriptTurn { Id = $"turn-{transcript.Turns.Count}" };
            transcript.Turns.Add(turn);
            return turn;
        }

        // The user's messages Lumi hasn't taken yet: anything it does after them (a step, a reply, a reaction) means
        // it has; an error doesn't.
        var unseen = new List<RemoteTranscriptItem>();
        foreach (var message in window.Messages)
        {
            if (message.Role == "user")
                backgroundTurn = message.Run;
            if (ChatRunVisibility.IsHidden(backgroundTurn, message))
            {
                if (message.Activity is { } activity && jobRunRows?.TryGetValue(message.Id, out var row) == true
                    && ChatStrategies.Activity(activity.Kind) is { } kind)
                {
                    turn = new RemoteTranscriptTurn { Id = $"turn-{transcript.Turns.Count}", HasWorkCards = cards };
                    turn.Items.Add(BuildActivityItem(message, row, kind, cards, transcript.Revision));
                    transcript.Turns.Add(turn);
                    turn = null;
                }
                continue;
            }

            if (message.Role is not ("user" or "error"))
            {
                foreach (var waiting in unseen)
                    waiting.IsSeen = true;
                unseen.Clear();
            }

            switch (message.Role)
            {
                case "user" when !string.Equals(message.Author, Services.MyLumi.CompanionText.EventAuthor, StringComparison.Ordinal):
                {
                    turn = new RemoteTranscriptTurn { Id = $"turn-{transcript.Turns.Count}" };
                    transcript.Turns.Add(turn);
                    var item = BuildUserItem(message);
                    item.MessageId = item.Id;
                    item.Reaction = message.Reaction;
                    item.IsEdited = message.EditedAt is not null;
                    turn.Items.Add(item);
                    unseen.Add(item);
                    break;
                }

                case "assistant":
                case "tool" when message.ToolName == Services.MyLumi.CompanionText.SendMessageTool:
                    if (Services.MyLumi.CompanionText.ShownText(message) is { } shown)
                        AddCompanionBubbles(EnsureTurn(), message, shown, imagePaths);
                    break;

                // A chat Lumi started or handed work to: a card that opens it. Its text is for phones from before
                // My Lumi, which show it as words.
                case "tool" when message.ToolName == "manage_chats" && message.LinkedChatId is { } linkedChat:
                    EnsureTurn().Items.Add(new RemoteTranscriptItem
                    {
                        Id = message.Id.ToString("N"),
                        Kind = RemoteProtocol.ItemKinds.Chat,
                        LinkedChatId = linkedChat,
                        Label = message.LinkedChatTitle,
                        Text = message.LinkedChatTitle,
                        Timestamp = message.Timestamp
                    });
                    break;

                // A file Lumi shared: a message of its own with the file. A question or a form it asks shows as itself.
                case "tool" when IsAnnouncedFile(message) && message.ToolStatus == "Completed":
                case "tool" when IsInputCard(message):
                {
                    RemoteTranscriptItem? group = null;
                    AppendToolLike(EnsureTurn(), message, ref group, runningBackgroundToolCallIds);
                    break;
                }

                case "error":
                    EnsureTurn().Items.Add(new RemoteTranscriptItem
                    {
                        Id = message.Id.ToString("N"),
                        Kind = RemoteProtocol.ItemKinds.Error,
                        Text = RemoteProtocol.TruncateForMobile(message.Content, RemoteProtocol.MobileAssistantTextLimit),
                        Timestamp = message.Timestamp
                    });
                    break;
            }
        }

        return EnforceTranscriptWireLimit(BoundTranscript(transcript), null);
    }

    private static void AddCompanionBubbles(
        RemoteTranscriptTurn turn,
        ChatMessage message,
        string text,
        IReadOnlySet<string> imagePaths)
    {
        var id = message.Id.ToString("N");
        var parts = Services.MyLumi.CompanionText.SplitIntoBubbles(text);
        for (var part = 0; part < parts.Count; part++)
        {
            var isLast = part == parts.Count - 1;
            turn.Items.Add(new RemoteTranscriptItem
            {
                Id = part == 0 ? id : $"{id}-{part}",
                MessageId = id,
                Kind = RemoteProtocol.ItemKinds.Assistant,
                Text = RemoteProtocol.TruncateForMobile(parts[part], RemoteProtocol.MobileAssistantTextLimit),
                Author = message.Author,
                Timestamp = message.Timestamp,
                IsProgress = false,
                Model = message.Model,
                Reaction = isLast ? message.Reaction : null,
                Sources = isLast ? BuildSources(message.Sources) : null,
                InteractionLanguage = Loc.Culture.Name,
                InlineImages = RemoteMarkdownImageFiles.BuildDescriptors(parts[part], imagePaths)
            });
        }
    }

    public static RemoteActivityDetails? BuildActivityDetails(
        Chat chat,
        IReadOnlyList<ChatMessage> messages,
        string activityId,
        string? workingDirectory = null,
        IReadOnlySet<string>? runningBackgroundToolCallIds = null,
        bool includeTechnicalDetails = true)
    {
        if (string.IsNullOrWhiteSpace(activityId))
            return null;

        if (!Guid.TryParseExact(activityId, "N", out var activityMessageId)
            || !TryFindActivitySegment(messages, activityMessageId, out var start, out var end))
        {
            return null;
        }

        if (messages[start].Id != activityMessageId)
            return null;

        var technicalMessages = new List<ChatMessage>();
        for (var index = start; index < end; index++)
        {
            var message = messages[index];
            if (message.Role == "tool" && IsCompactTechnicalMessage(message))
                technicalMessages.Add(message);
        }

        var toolMessages = technicalMessages
            .Where(static message =>
                !string.Equals(
                    message.ToolName,
                    ToolDisplayHelper.WorkspaceFileChangedToolName,
                    StringComparison.Ordinal))
            .ToList();
        var retainedMessages = SelectActivityToolMessages(
            toolMessages,
            runningBackgroundToolCallIds,
            out var omittedToolCount,
            out var omittedToolStatus);
        var tools = retainedMessages
            .Select(message => BuildActivityToolCall(message, runningBackgroundToolCallIds))
            .Select(BoundActivityTool)
            .ToList();
        if (omittedToolCount > 0)
        {
            tools.Add(new RemoteToolCall
            {
                Id = "omitted-activity-tools",
                Name = "omitted",
                DisplayName = Loc.Get("Remote_ActionsOmitted", omittedToolCount),
                Category = "other",
                Status = omittedToolStatus
            });
        }

        var deferred = !includeTechnicalDetails
            && tools.Any(tool => !string.IsNullOrWhiteSpace(tool.Input) || !string.IsNullOrWhiteSpace(tool.Output));
        if (deferred)
        {
            foreach (var tool in tools)
                tool.Input = tool.Output = null;
        }

        var fileChanges = BuildFileChanges(technicalMessages, workingDirectory);
        return EnforceActivityWireLimit(new RemoteActivityDetails
        {
            ChatId = chat.Id,
            ActivityId = BoundRequired(activityId, RemoteProtocol.MobileIdentifierLimit),
            Tools = tools,
            TechnicalDetailsDeferred = deferred,
            TotalFileChangeCount = fileChanges.Count,
            FileChanges = BoundFileChanges(fileChanges)
        });
    }

    private static List<ChatMessage> SelectActivityToolMessages(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlySet<string>? runningBackgroundToolCallIds,
        out int omittedCount,
        out string omittedStatus)
    {
        var retainedLimit = RemoteProtocol.MobileActivityToolCountLimit - 1;
        if (messages.Count <= RemoteProtocol.MobileActivityToolCountLimit)
        {
            omittedCount = 0;
            omittedStatus = "Completed";
            return [.. messages];
        }

        var selectedIndexes = new HashSet<int>();
        for (var index = messages.Count - 1;
             index >= 0 && selectedIndexes.Count < retainedLimit;
             index--)
        {
            if (!string.Equals(
                    ProjectedToolStatus(messages[index], runningBackgroundToolCallIds),
                    "Completed",
                    StringComparison.Ordinal))
            {
                selectedIndexes.Add(index);
            }
        }

        for (var index = messages.Count - 1;
             index >= 0 && selectedIndexes.Count < retainedLimit;
             index--)
        {
            selectedIndexes.Add(index);
        }

        var retained = selectedIndexes
            .Order()
            .Select(index => messages[index])
            .ToList();
        var omittedStatuses = messages
            .Select((message, index) => (message, index))
            .Where(item => !selectedIndexes.Contains(item.index))
            .Select(item => ProjectedToolStatus(item.message, runningBackgroundToolCallIds));
        omittedCount = messages.Count - retained.Count;
        omittedStatus = AggregateActivityStatus(omittedStatuses);
        return retained;
    }

    private static string ProjectedToolStatus(
        ChatMessage message,
        IReadOnlySet<string>? runningBackgroundToolCallIds) =>
        message.ToolCallId is { Length: > 0 } toolCallId
        && runningBackgroundToolCallIds?.Contains(toolCallId) == true
            ? "InProgress"
            : message.ToolStatus switch
            {
                "Interrupted" or "Idle" or "Unknown" => "Stopped",
                { } status => status,
                _ => "Completed",
            };

    private static string AggregateActivityStatus(IEnumerable<string> statuses)
    {
        var result = "Completed";
        foreach (var status in statuses)
            result = MergeActivityStatus(result, status);
        return result;
    }

    /// <summary>Where the work and answer around a message (its id in "N" form) start and end. Null when it isn't there.</summary>
    internal static (int Start, int End)? FindTurn(IReadOnlyList<ChatMessage> messages, string messageId) =>
        Guid.TryParseExact(messageId, "N", out var id) && TryFindLogicalTurn(messages, id, out var start, out var end)
            ? (start, end)
            : null;

    private static bool TryFindLogicalTurn(
        IReadOnlyList<ChatMessage> messages,
        Guid messageId,
        out int start,
        out int end)
    {
        var messageIndex = -1;
        for (var index = 0; index < messages.Count; index++)
        {
            if (messages[index].Id == messageId)
            {
                messageIndex = index;
                break;
            }
        }

        if (messageIndex < 0)
        {
            start = 0;
            end = 0;
            return false;
        }

        start = messageIndex;
        while (start > 0 && messages[start - 1].Role != "user")
            start--;
        end = messageIndex + 1;
        while (end < messages.Count && messages[end].Role != "user")
            end++;
        return true;
    }

    private static bool TryFindActivitySegment(
        IReadOnlyList<ChatMessage> messages,
        Guid messageId,
        out int start,
        out int end)
    {
        start = 0;
        end = 0;
        for (var index = 0; index < messages.Count; index++)
        {
            if (messages[index].Id != messageId)
                continue;
            if (!IsCompactTechnicalMessage(messages[index]))
                return false;

            start = index;
            while (start > 0 && IsCompactTechnicalMessage(messages[start - 1]))
                start--;
            end = index + 1;
            while (end < messages.Count && IsCompactTechnicalMessage(messages[end]))
                end++;
            return true;
        }

        return false;
    }

    private static void ProjectCompletedWork(
        RemoteTranscript transcript,
        IReadOnlyList<ChatMessage> messages,
        IReadOnlySet<string>? runningBackgroundToolCallIds)
    {
        foreach (var turn in transcript.Turns)
        {
            var answer = turn.Items.LastOrDefault(item =>
                item.Kind == RemoteProtocol.ItemKinds.Assistant
                && !string.IsNullOrWhiteSpace(item.Text));
            if (answer is null
                || !Guid.TryParseExact(answer.Id, "N", out var answerId)
                || !TryFindLogicalTurn(messages, answerId, out var start, out var end))
            {
                continue;
            }

            // Idle alone is not proof of a final answer: stop/error may leave only a preamble.
            // Likewise an old page must not inherit the currently running tail's status.
            if (end == messages.Count
                && transcript.IsLatestWindow
                && (transcript.Status.IsBusy || transcript.Status.IsStreaming))
            {
                continue;
            }

            // Lumi has stopped working on this turn: a later message moved on, or the chat went idle. As on
            // the desktop, its finished work folds up to its last word even when that word is no answer
            // (a steered, stopped or cut-off turn); what still runs in the background stays in view.
            if (!HasStreamingMessage(messages, start, end))
                turn.IsSettled = true;

            var answerIndex = FindCompletedTurnAnswerIndex(
                messages, start, end, runningBackgroundToolCallIds);
            if (answerIndex < 0 || messages[answerIndex].Id != answerId)
                continue;

            turn.FinalAnswerId = answer.Id;
            if (answerIndex <= start)
                continue;

            var startedAt = messages[start].ToolStartedAt ?? messages[start].Timestamp;
            var finishedAt = messages[answerIndex].Timestamp;
            for (var index = start; index < answerIndex; index++)
            {
                var message = messages[index];
                if (message.ToolDurationMs is { } duration && duration > 0 && double.IsFinite(duration))
                {
                    var toolEnd = (message.ToolStartedAt ?? message.Timestamp)
                        .AddMilliseconds(duration);
                    if (toolEnd > finishedAt)
                        finishedAt = toolEnd;
                }
            }

            turn.WorkDurationMs = Math.Max(0, (finishedAt - startedAt).TotalMilliseconds);
        }
    }

    private static bool HasStreamingMessage(IReadOnlyList<ChatMessage> messages, int start, int end)
    {
        for (var index = start; index < end; index++)
        {
            if (messages[index].IsStreaming)
                return true;
        }

        return false;
    }

    private static int FindCompletedTurnAnswerIndex(
        IReadOnlyList<ChatMessage> messages,
        int start,
        int end,
        IReadOnlySet<string>? runningBackgroundToolCallIds)
    {
        var answerIndex = -1;
        for (var index = end - 1; index >= start; index--)
        {
            if (messages[index].Role == "assistant"
                && !string.IsNullOrWhiteSpace(messages[index].Content))
            {
                answerIndex = index;
                break;
            }
        }
        // A message the SDK recorded as an update written while working is not an answer, as on the desktop.
        if (answerIndex < 0 || messages[answerIndex].IsProgress == true)
            return -1;

        for (var index = start; index < end; index++)
        {
            var message = messages[index];
            if (IsUnboundInput(message))
                continue;
            if (message.IsStreaming
                || message.Role == "tool"
                && ProjectedToolStatus(message, runningBackgroundToolCallIds) is "InProgress" or "Stopped")
            {
                return -1;
            }
            // Completed file notifications may arrive after idle; they are bookkeeping, not new work. The
            // thinking behind the answer can be recorded just after it, too; it is the answer's, not new work.
            var completedFileNotification = message is
            {
                Role: "tool",
                ToolName: ToolDisplayHelper.WorkspaceFileChangedToolName,
                ToolStatus: "Completed"
            };
            if (index > answerIndex && !completedFileNotification && message.Role != "reasoning"
                && (IsCompactTechnicalMessage(message) || message.Role == "error"
                    || message.Role == "tool" && IsInputCard(message)
                    || message.Role == "assistant" && !string.IsNullOrWhiteSpace(message.Content)))
            {
                return -1;
            }
        }

        return answerIndex;
    }

    /// <summary>
    /// Selects a contiguous raw-message page before any turn/tool projection occurs. The cursor is an
    /// exclusive end index: requesting <c>beforeMessageIndex=N</c> returns messages strictly before
    /// N. Passing the returned start index to the next request reaches every earlier message without
    /// overlap or gaps.
    /// </summary>
    internal static TranscriptMessageWindow SelectTranscriptWindow(
        IReadOnlyList<ChatMessage> messages,
        int? beforeMessageIndex,
        int maxMessages = RemoteProtocol.TranscriptWindowRawMessageLimit,
        int textBudgetCharacters = RemoteProtocol.TranscriptWindowTextBudgetCharacters)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxMessages, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(textBudgetCharacters, 1);

        var total = messages.Count;
        if (total == 0)
            return new TranscriptMessageWindow([], 0, 0, 0);

        // The HTTP boundary rejects zero/negative cursors. Clamping here keeps this pure helper
        // progress-safe for internal callers and focused tests as well.
        var end = Math.Clamp(beforeMessageIndex ?? total, 1, total);
        var start = end;
        long textCharacters = 0;

        while (start > 0 && end - start < maxMessages)
        {
            var candidateIndex = start - 1;
            var remainingBudget = Math.Max(0, textBudgetCharacters - textCharacters);
            var candidateCost = EstimateTranscriptTextCharacters(
                messages[candidateIndex],
                remainingBudget);

            // Always include the first message, even when it alone exceeds the page budget. The
            // projection truncates it, and the cursor still moves instead of getting stuck forever.
            if (start < end && textCharacters + candidateCost > textBudgetCharacters)
                break;

            start = candidateIndex;
            textCharacters += candidateCost;
        }

        var selected = new List<ChatMessage>(end - start);
        for (var index = start; index < end; index++)
            selected.Add(messages[index]);

        return new TranscriptMessageWindow(selected, start, end, total);
    }

    private static int NormalizeCompactWindowEnd(
        IReadOnlyList<ChatMessage> messages,
        int end)
    {
        while (end < messages.Count && messages[end].Role != "user")
            end++;
        return end;
    }

    /// <summary>
    /// Selects whole logical turns by the number of rows compact mode will actually project. Raw
    /// reasoning/tool messages are inspected locally to find turn boundaries and build activity
    /// summary, but they neither consume the visible-item/text allowance nor enter the transcript
    /// DTO individually. The returned raw indexes remain the stable paging cursor.
    /// </summary>
    internal static TranscriptMessageWindow SelectCompactTranscriptWindow(
        IReadOnlyList<ChatMessage> messages,
        int? beforeMessageIndex,
        int maxVisibleItems,
        int textBudgetCharacters = RemoteProtocol.CompactTranscriptWindowTextBudgetCharacters,
        RemoteChatStatus? latestStatus = null,
        IReadOnlySet<string>? runningBackgroundToolCallIds = null,
        IReadOnlyDictionary<Guid, ChatRunRow>? jobRunRows = null,
        RemoteFinishedTurns.Reading? finished = null)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxVisibleItems, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(textBudgetCharacters, 1);

        var total = messages.Count;
        if (total == 0)
            return new TranscriptMessageWindow([], 0, 0, 0);

        var end = Math.Clamp(beforeMessageIndex ?? total, 1, total);
        if (beforeMessageIndex is not null)
            end = NormalizeCompactWindowEnd(messages, end);
        var start = end;
        var visibleItemCount = 0;
        long visibleTextCharacters = 0;
        var hidden = new List<HiddenExchange>();
        var exchanges = new List<WindowExchange>();
        var knowsAny = finished?.HasAny == true;
        var admitted = false;

        while (start > 0)
        {
            // A long silent watch is stepped over unread, through the source's exchange index once one shows up. So is an
            // exchange an earlier read worked out.
            var (turnStart, wake) = PreviousExchange(messages, start, hidden.Count > 0 || knowsAny);
            FinishedTurn? known = null;
            var remainingTextBudget = Math.Max(
                0,
                textBudgetCharacters - visibleTextCharacters);
            (int VisibleItems, long TextCharacters) turnCost;
            var quiet = ChatRunVisibility.IsQuietWake(wake) && !(start == total && messages[start - 1].Role == "error");
            if (quiet)
            {
                // A quiet run shows at most as its status row (ChatRunVisibility), as BuildTranscript
                // draws it; the rest of it takes no room on the page.
                turnCost = jobRunRows is null || jobRunRows.ContainsKey(wake.Id)
                    ? (1, wake.JobRun?.Status?.Length ?? 0)
                    : (0, 0);
            }
            else if (knowsAny && start < total && finished!.Find(wake.Id, start - turnStart) is { } found)
            {
                known = found;
                turnCost = (found.VisibleItems, found.TextCharacters);
            }
            else
            {
                var finalAnswerIndex = start == total
                                       && (latestStatus?.IsBusy == true || latestStatus?.IsStreaming == true)
                    ? -1
                    : FindCompletedTurnAnswerIndex(
                        messages, turnStart, start, runningBackgroundToolCallIds);
                turnCost = EstimateCompactTurn(
                    messages,
                    turnStart,
                    start,
                    remainingTextBudget,
                    finalAnswerIndex);
            }

            // Always include the newest represented turn so paging advances even when one answer is
            // individually oversized; hidden runs after it don't count, or the page could hold only them.
            // Older turns are admitted by what the phone will actually draw: completed work is one
            // disclosure, while live work keeps its chronological rows.
            if (admitted
                && (visibleItemCount + turnCost.VisibleItems > maxVisibleItems
                    || visibleTextCharacters + turnCost.TextCharacters
                    > textBudgetCharacters))
            {
                break;
            }

            if (quiet && turnCost.VisibleItems == 0)
                hidden.Add(new HiddenExchange(turnStart, start, wake));
            else
                admitted = true;
            if (known is not null)
                hidden.Add(new HiddenExchange(turnStart, start, known.ToWake(wake.Id), known));
            // Text past the budget wasn't counted to its end.
            else if (!quiet && start < total && turnCost.TextCharacters <= remainingTextBudget)
                exchanges.Add(new WindowExchange(turnStart, start, turnCost.VisibleItems, turnCost.TextCharacters));
            start = turnStart;
            visibleItemCount += turnCost.VisibleItems;
            visibleTextCharacters += turnCost.TextCharacters;
        }

        var hasActivityAnchor = false;
        return WindowExcept(messages, start, end, hidden, message =>
        {
            if (message.Role == "user")
            {
                hasActivityAnchor = false;
                return true;
            }

            if (IsCompactTechnicalMessage(message))
            {
                if (hasActivityAnchor)
                    return false;
                hasActivityAnchor = true;
                return true;
            }

            hasActivityAnchor = false;
            return true;
        }) with { Exchanges = exchanges };
    }

    private static int FindCompactTurnStart(
        IReadOnlyList<ChatMessage> messages,
        int endExclusive)
    {
        var start = endExclusive - 1;
        while (start > 0 && messages[start].Role != "user")
            start--;
        return start;
    }

    private static (int VisibleItems, long TextCharacters) EstimateCompactTurn(
        IReadOnlyList<ChatMessage> messages,
        int start,
        int end,
        long stopAfterTextCharacters,
        int finalAnswerIndex)
    {
        var visibleItems = 0;
        long textCharacters = 0;
        var hasActivity = false;
        var hasWorkSummary = false;

        for (var index = start; index < end; index++)
        {
            var message = messages[index];
            if (IsCompactTechnicalMessage(message))
            {
                if (index < finalAnswerIndex)
                {
                    AddWorkSummary();
                }
                else if (!hasActivity)
                {
                    visibleItems++;
                }
                hasActivity = true;
                continue;
            }

            hasActivity = false;
            if (!ProducesCompactTranscriptItem(message))
                continue;

            if (index < finalAnswerIndex && message.Role == "assistant" && message.IsProgress != false)
                AddWorkSummary();
            else
                visibleItems++;
            textCharacters += EstimateCompactMessageTextCharacters(
                message,
                Math.Max(0, stopAfterTextCharacters - textCharacters));
        }

        return (visibleItems, textCharacters);

        void AddWorkSummary()
        {
            if (hasWorkSummary)
                return;
            visibleItems++;
            hasWorkSummary = true;
        }
    }

    private static bool ProducesCompactTranscriptItem(ChatMessage message) =>
        message.Role switch
        {
            "user" or "error" => true,
            "assistant" => !string.IsNullOrWhiteSpace(message.Content),
            "tool" => IsInputCard(message) || IsAnnouncedFile(message),
            "reasoning" => false,
            _ => !string.IsNullOrWhiteSpace(message.Content)
        };

    private static long EstimateCompactMessageTextCharacters(
        ChatMessage message,
        long stopAfter)
    {
        long total = 0;

        switch (message.Role)
        {
            case "user":
                if (Add(message.Content))
                    return stopAfter + 1;
                foreach (var attachment in message.Attachments)
                {
                    if (Add(attachment))
                        return stopAfter + 1;
                }
                break;

            case "assistant":
                if (Add(message.Content) || Add(message.LinkedChatTitle))
                    return stopAfter + 1;
                foreach (var source in message.Sources)
                {
                    if (Add(source.Title) || Add(source.Snippet) || Add(source.Url))
                        return stopAfter + 1;
                }
                break;

            case "error":
                Add(message.Content);
                break;

            case "tool" when IsInputCard(message):
                Add(message.QuestionText ?? message.Content);
                Add(message.QuestionOptions);
                Add(message.ToolOutput);
                break;

            case "tool" when IsAnnouncedFile(message):
                Add(SafeFileName(
                    ExtractJsonField(message.Content, "filePath") ?? ""));
                break;

            default:
                Add(message.Content);
                Add(message.LinkedChatTitle);
                break;
        }

        return total;

        bool Add(string? value)
        {
            total += TextLength(value);
            return total > stopAfter;
        }
    }

    private static bool IsCompactTechnicalMessage(ChatMessage message) =>
        message.Role == "reasoning"
        || message.Role == "tool"
           && message.ToolName is not ("ask_question" or "ask_input")
           && !IsAnnouncedFile(message);

    private static long EstimateTranscriptTextCharacters(ChatMessage message, long stopAfter)
    {
        if (IsUnboundInput(message))
            return 0;

        long total = 0;
        if (Add(message.Content)
            || Add(message.ToolOutput)
            || Add(message.QuestionText)
            || Add(message.QuestionOptions)
            || Add(message.LinkedChatTitle))
        {
            return stopAfter + 1;
        }

        foreach (var attachment in message.Attachments)
        {
            if (Add(attachment))
                return stopAfter + 1;
        }

        foreach (var source in message.Sources)
        {
            if (Add(source.Title) || Add(source.Snippet) || Add(source.Url))
                return stopAfter + 1;
        }

        return total;

        bool Add(string? value)
        {
            total += TextLength(value);
            return total > stopAfter;
        }
    }

    private static int TextLength(string? value) => value?.Length ?? 0;

    private static bool IsInputCard(ChatMessage message) =>
        TranscriptBuilder.IsQuestionCard(message)
        || message is { ToolName: "ask_input", InputKind: not null, InputDefinition: not null };

    // The SDK start can arrive before the native card. Its raw arguments are not an activity step.
    private static bool IsUnboundInput(ChatMessage message) =>
        message is { Role: "tool", ToolName: "ask_question" or "ask_input" } && !IsInputCard(message);

    private static bool IsAnnouncedFile(ChatMessage message) =>
        string.Equals(message.ToolName, "announce_file", StringComparison.OrdinalIgnoreCase);

    internal static RemoteAttachment? AnnouncedFile(ChatMessage message, bool previewOnly = false)
    {
        if (!IsAnnouncedFile(message))
            return null;

        try
        {
            using var arguments = JsonDocument.Parse(message.Content);
            var root = arguments.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || previewOnly && (!root.TryGetProperty("preview", out var preview) || preview.ValueKind != JsonValueKind.True)
                || !root.TryGetProperty("filePath", out var file) || file.ValueKind != JsonValueKind.String
                || file.GetString() is not { } path || string.IsNullOrWhiteSpace(path))
                return null;

            return DeliveredFile(path, message.Id, SizeOf(path));
        }
        catch (JsonException)
        {
            // In-progress tools can still have incomplete arguments.
            return null;
        }
    }

    // A download is authorized by chat/message, never by a client-supplied path.
    internal static RemoteAttachment DeliveredFile(string path, Guid messageId, string? size) => new()
    {
        FileName = SafeFileName(path),
        Extension = SafeExtension(path),
        MessageId = messageId,
        SizeText = size
    };

    private static void AppendToolLike(
        RemoteTranscriptTurn turn,
        ChatMessage message,
        ref RemoteTranscriptItem? toolGroup,
        IReadOnlySet<string>? runningBackgroundToolCallIds)
    {
        // A job run's report of its outcome is how the run shows, not a step of it (as on the desktop).
        if (message.ToolName == "manage_jobs" && ViewModels.ChatViewModel.IsJobOutcomeReport(message.Content))
            return;

        if (message.ToolName == "ask_input" && message.InputKind is { } kind && message.InputDefinition is { } definition)
        {
            toolGroup = null;
            turn.Items.Add(new RemoteTranscriptItem
            {
                Id = message.Id.ToString("N"), Kind = RemoteProtocol.ItemKinds.Input,
                Timestamp = message.Timestamp, Text = message.QuestionText,
                InteractionLanguage = Loc.Culture.Name,
                InputRequest = new RemoteInputRequest
                {
                    Kind = kind, Definition = definition,
                    StateJson = message.InputAnswer ?? message.InteractionStates?.Values.FirstOrDefault(),
                    Status = InputRequestItem.StatusOf(message)
                }
            });
            return;
        }
        if (TranscriptBuilder.IsQuestionCard(message))
        {
            toolGroup = null;
            var stored = TranscriptBuilder.ReadStoredQuestion(message);
            var text = stored.Question;
            if (text.Length == 0 && !message.Content.AsSpan().TrimStart().StartsWith("{"))
                text = message.Content;
            var question = new RemoteQuestion
            {
                QuestionId = stored.Id,
                Text = RemoteProtocol.TruncateForMobile(text, RemoteProtocol.MobileQuestionTextLimit) ?? "",
                Options = ParseOptions(message.QuestionOptions),
                AllowFreeText = message.QuestionAllowFreeText ?? true,
                AllowMultiSelect = message.QuestionAllowMultiSelect ?? false,
                IsAnswered = stored.IsAnswered,
                Answer = stored.IsAnswered
                    ? RemoteProtocol.TruncateForMobile(message.ToolOutput, RemoteProtocol.MobileQuestionAnswerLimit)
                    : null
            };
            if (string.IsNullOrWhiteSpace(message.QuestionId))
                ReadLegacyQuestionOptions(message.Content, question);
            turn.Items.Add(new RemoteTranscriptItem
            {
                Id = message.Id.ToString("N"),
                Kind = RemoteProtocol.ItemKinds.Question,
                Timestamp = message.Timestamp,
                Status = stored.IsExpired ? "Expired" : null,
                Question = question
            });
            return;
        }

        var call = BuildToolCall(message, runningBackgroundToolCallIds);

        // announce_file is how Lumi hands the user a produced file. The desktop turns it into an
        // attachment chip; rendering it as a raw tool card (which is what falling through to the
        // group below did) buries the deliverable inside collapsed JSON.
        if (AnnouncedFile(message) is { } announced)
        {
            toolGroup = null;
            turn.Items.Add(new RemoteTranscriptItem
            {
                Id = message.Id.ToString("N"),
                Kind = RemoteProtocol.ItemKinds.File,
                Timestamp = message.Timestamp,
                Attachments = [announced]
            });
            return;
        }

        if (message.ToolName is { Length: > 0 } toolName && TerminalTools.Contains(toolName))
        {
            toolGroup = null;
            turn.Items.Add(new RemoteTranscriptItem
            {
                Id = message.Id.ToString("N"),
                Kind = RemoteProtocol.ItemKinds.Terminal,
                Label = call.DisplayName,
                Text = RemoteProtocol.TruncateForMobile(
                    message.Content,
                    RemoteProtocol.MobileTerminalTextLimit),
                Status = call.Status,
                DurationMs = call.DurationMs,
                Timestamp = message.Timestamp,
                Tools = [call]
            });
            return;
        }

        // Consecutive tool calls collapse into one expandable group, matching the desktop transcript.
        if (toolGroup is null)
        {
            toolGroup = new RemoteTranscriptItem
            {
                Id = message.Id.ToString("N"),
                Kind = RemoteProtocol.ItemKinds.ToolGroup,
                Timestamp = message.Timestamp,
                Tools = []
            };
            turn.Items.Add(toolGroup);
        }

        toolGroup.Tools!.Add(call);
        toolGroup.Label = toolGroup.Tools.Count == 1
            ? call.DisplayName
            : Loc.Get("Subagent_Steps", toolGroup.Tools.Count);
        toolGroup.Status = toolGroup.Tools.Any(tool => tool.Status == "InProgress")
            ? "InProgress"
            : toolGroup.Tools.Any(tool => tool.Status == "Failed") ? "Failed" : "Completed";
        toolGroup.DurationMs = toolGroup.Tools.Sum(tool => tool.DurationMs ?? 0);
    }

    private static RemoteTranscriptItem? BuildCompactActivityForMessage(
        IReadOnlyList<ChatMessage> messages,
        Guid messageId,
        string? workingDirectory,
        IReadOnlySet<string>? runningBackgroundToolCallIds)
    {
        if (!TryFindActivitySegment(messages, messageId, out var start, out var end))
            return null;

        var technicalMessages = new List<ChatMessage>();
        for (var index = start; index < end; index++)
        {
            var candidate = messages[index];
            if (IsCompactTechnicalMessage(candidate))
                technicalMessages.Add(candidate);
        }

        if (technicalMessages.Count == 0)
            return null;

        var anchor = technicalMessages[0];
        var fileChanges = BuildFileChanges(technicalMessages, workingDirectory);
        var activity = new RemoteTranscriptItem
        {
            Id = $"activity-{anchor.Id:N}",
            Kind = RemoteProtocol.ItemKinds.Activity,
            ActivityId = anchor.Id.ToString("N"),
            Status = "Completed",
            ActionCount = 0,
            DetailVersion = ComputeActivityDetailVersion(technicalMessages),
            FileChangeCount = fileChanges.Count,
            FileChanges = fileChanges
        };

        RemoteToolCall? latestRunningTool = null;
        string? sharedIcon = null;
        var hasReasoning = false;
        foreach (var message in technicalMessages)
        {
            if (message.Role == "reasoning")
            {
                hasReasoning = true;
                if (message.IsStreaming)
                    activity.Status = MergeActivityStatus(activity.Status, "InProgress");
                continue;
            }

            if (string.Equals(
                    message.ToolName,
                    ToolDisplayHelper.WorkspaceFileChangedToolName,
                    StringComparison.Ordinal))
            {
                continue;
            }

            var call = BuildToolCall(message, runningBackgroundToolCallIds);
            activity.ActionCount = (activity.ActionCount ?? 0) + 1;
            activity.DurationMs = (activity.DurationMs ?? 0) + (call.DurationMs ?? 0);
            activity.Status = MergeActivityStatus(activity.Status, call.Status);
            sharedIcon = sharedIcon is null || sharedIcon == call.Icon ? call.Icon : TranscriptIcons.Mixed;
            if (string.Equals(call.Status, "InProgress", StringComparison.Ordinal))
                latestRunningTool = call;
        }

        activity.Icon = latestRunningTool?.Icon ?? sharedIcon;

        if (string.Equals(activity.Status, "InProgress", StringComparison.Ordinal)
            && latestRunningTool is null
            && hasReasoning)
        {
            activity.Label = Loc.Remote_ThinkingProgress;
        }
        else if ((activity.ActionCount ?? 0) == 0
                 && activity.FileChanges.Count == 0
                 && hasReasoning)
        {
            activity.Label = Loc.Remote_ThoughtThroughResponse;
        }
        else
        {
            RefreshActivityLabel(activity, latestRunningTool);
        }

        return activity;
    }

    private static long ComputeActivityDetailVersion(IReadOnlyList<ChatMessage> messages)
    {
        const ulong offset = 14695981039346656037;
        const ulong prime = 1099511628211;
        var hash = offset;

        foreach (var message in messages)
        {
            Add(message.Id.ToString("N"));
            Add(message.Role);
            Add(message.ToolName);
            Add(message.ToolStatus);
            Add(message.Content);
            Add(message.ToolOutput);
            Add(message.ToolDurationMs?.ToString(CultureInfo.InvariantCulture));
            Add(message.IsStreaming ? "1" : "0");
        }

        return unchecked((long)hash);

        void Add(string? value)
        {
            foreach (var character in value ?? "")
            {
                hash ^= character;
                hash *= prime;
            }
            hash ^= 0xff;
            hash *= prime;
        }
    }

    private static void RefreshActivityLabel(
        RemoteTranscriptItem activity,
        RemoteToolCall? latestRunningTool)
    {
        if (string.Equals(activity.Status, "InProgress", StringComparison.Ordinal))
        {
            activity.Label = latestRunningTool?.Category switch
            {
                "research" => Loc.Remote_Researching,
                "verify" => Loc.Remote_Verifying,
                "work" => Loc.Remote_MakingChanges,
                _ => latestRunningTool?.DisplayName is { Length: > 0 } label
                    ? $"{label}..."
                    : Loc.Remote_Working
            };
            return;
        }

        activity.Label = activity.FileChanges is { Count: > 0 }
            ? activity.FileChanges.Count == 1
                ? Loc.FileChanges_One
                : Loc.Get("FileChanges_N", activity.FileChanges.Count)
            : Loc.Workspace_Activity;
    }

    private static string MergeActivityStatus(string? current, string incoming)
    {
        if (string.Equals(current, "InProgress", StringComparison.Ordinal)
            || string.Equals(incoming, "InProgress", StringComparison.Ordinal))
        {
            return "InProgress";
        }

        if (string.Equals(current, "Failed", StringComparison.Ordinal)
            || string.Equals(incoming, "Failed", StringComparison.Ordinal))
        {
            return "Failed";
        }

        if (string.Equals(current, "Stopped", StringComparison.Ordinal)
            || string.Equals(incoming, "Stopped", StringComparison.Ordinal))
        {
            return "Stopped";
        }

        return "Completed";
    }

    private static RemoteToolCall BuildToolCall(
        ChatMessage message,
        IReadOnlySet<string>? runningBackgroundToolCallIds = null)
    {
        var toolName = message.ToolName ?? "tool";
        var (friendly, info) = ToolDisplayHelper.GetFriendlyToolDisplay(
            toolName, message.Author, message.Content, message.ToolSkillName);
        return new RemoteToolCall
        {
            Id = message.ToolCallId ?? message.Id.ToString("N"),
            Name = toolName,
            DisplayName = friendly,
            Icon = ToolDisplayHelper.GetToolIconKey(toolName),
            Input = RemoteProtocol.TruncateForMobile(
                message.ToolSkillName ?? info ?? message.Content,
                RemoteProtocol.MobileToolInputLimit),
            Output = RemoteProtocol.TruncateForMobile(
                message.ToolOutput,
                RemoteProtocol.MobileToolOutputLimit),
            Category = ClassifyActivityCategory(toolName, message.Content),
            Status = ProjectedToolStatus(message, runningBackgroundToolCallIds),
            DurationMs = message.ToolDurationMs
        };
    }

    private static RemoteToolCall BuildActivityToolCall(
        ChatMessage message,
        IReadOnlySet<string>? runningBackgroundToolCallIds)
    {
        var call = BuildToolCall(message, runningBackgroundToolCallIds);
        call.Input = RemoteProtocol.TruncateForMobile(
            SanitizeActivityToolInput(message),
            RemoteProtocol.MobileActivityToolInputLimit);
        call.Output = RemoteProtocol.TruncateForMobile(
            message.ToolOutput,
            RemoteProtocol.MobileActivityToolOutputLimit);
        return call;
    }

    private static string? SanitizeActivityToolInput(ChatMessage message)
    {
        if (message.ToolName == "skill" && message.ToolSkillName is { Length: > 0 } skillName)
            return skillName;
        if (!ToolDisplayHelper.IsSubagentTool(message.ToolName)
            || string.IsNullOrWhiteSpace(message.Content))
        {
            return message.Content;
        }

        try
        {
            using var document = JsonDocument.Parse(message.Content);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return BuildSafeSubagentActivityInput(message.Content);

            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    // The verbose parts of a sub-agent payload — its live reasoning and its full
                    // ordered run log — are desktop-only detail; mobile shows a compact activity
                    // entry, so they are dropped instead of inflating every projection.
                    if (string.Equals(property.Name, "reasoning", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(property.Name, "entries", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    property.WriteTo(writer);
                }
                writer.WriteEndObject();
            }

            return Encoding.UTF8.GetString(stream.ToArray());
        }
        catch (JsonException)
        {
            return BuildSafeSubagentActivityInput(message.Content);
        }
    }

    private static string BuildSafeSubagentActivityInput(string content)
    {
        var description = ToolDisplayHelper.GetSubagentDescription(content)
                          ?? ToolDisplayHelper.ExtractJsonField(content, "description")
                          ?? Loc.Remote_SubagentActivity;
        var name = ToolDisplayHelper.ExtractJsonField(content, "agentDisplayName")
                   ?? ToolDisplayHelper.ExtractJsonField(content, "agentName");
        return string.IsNullOrWhiteSpace(name)
            ? description
            : $"{name}: {description}";
    }

    private static string ClassifyActivityCategory(string toolName, string? input)
    {
        var normalized = toolName.Trim().ToLowerInvariant();
        if (normalized.Contains("search", StringComparison.Ordinal)
            || normalized.Contains("fetch", StringComparison.Ordinal)
            || normalized.Contains("find", StringComparison.Ordinal)
            || normalized.Contains("read", StringComparison.Ordinal)
            || normalized is "view" or "glob" or "rg" or "grep"
            || normalized.StartsWith("browser_", StringComparison.Ordinal)
            || normalized.StartsWith("lumi_browser_", StringComparison.Ordinal))
        {
            return "research";
        }

        if (normalized.Contains("test", StringComparison.Ordinal)
            || normalized.Contains("review", StringComparison.Ordinal)
            || normalized.Contains("lint", StringComparison.Ordinal)
            || ((normalized is "powershell" or "bash" or "shell" or "run_in_terminal")
                && LooksLikeVerificationCommand(input)))
        {
            return "verify";
        }

        if (ToolDisplayHelper.IsFileEditTool(normalized)
            || normalized.Contains("create", StringComparison.Ordinal)
            || normalized.Contains("edit", StringComparison.Ordinal)
            || normalized.Contains("write", StringComparison.Ordinal)
            || normalized.Contains("apply", StringComparison.Ordinal)
            || normalized.Contains("upload", StringComparison.Ordinal)
            || normalized.StartsWith("manage_", StringComparison.Ordinal)
            || normalized.StartsWith("configure_", StringComparison.Ordinal))
        {
            return "work";
        }

        return "other";
    }

    private static bool LooksLikeVerificationCommand(string? input)
    {
        var command = ToolDisplayHelper.ExtractJsonField(input, "command") ?? input ?? "";
        return command.Contains(" test", StringComparison.OrdinalIgnoreCase)
               || command.StartsWith("test", StringComparison.OrdinalIgnoreCase)
               || command.Contains(" build", StringComparison.OrdinalIgnoreCase)
               || command.StartsWith("build", StringComparison.OrdinalIgnoreCase)
               || command.Contains(" lint", StringComparison.OrdinalIgnoreCase)
               || command.Contains(" check", StringComparison.OrdinalIgnoreCase)
               || command.Contains(" verify", StringComparison.OrdinalIgnoreCase);
    }

    internal static List<RemoteFileChange> BuildFileChanges(
        IReadOnlyList<ChatMessage> messages,
        string? workingDirectory) =>
        CollectFileChanges(messages, workingDirectory).Select(static file => file.Change).ToList();

    /// <param name="IsCreated">Its diff is that of a new file.</param>
    /// <param name="Edits">What each edit took out and put in. None for a file that changed without Lumi's editing tools.</param>
    internal sealed record ChangedFile(
        RemoteFileChange Change,
        string FullPath,
        bool IsCreated,
        List<(string? OldText, string? NewText)> Edits);

    /// <summary>The files of <see cref="BuildFileChanges"/>, in its order, with what was done to each.</summary>
    internal static List<ChangedFile> CollectFileChanges(
        IReadOnlyList<ChatMessage> messages,
        string? workingDirectory)
    {
        var changes = new List<ChangedFile>();
        var indexes = new Dictionary<string, int>(
            OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal);

        foreach (var message in messages)
        {
            if (string.Equals(message.ToolStatus, "Failed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(message.ToolStatus, "Stopped", StringComparison.OrdinalIgnoreCase))
                continue;

            var toolName = message.ToolName ?? "";
            if (string.Equals(
                    toolName,
                    ToolDisplayHelper.WorkspaceFileChangedToolName,
                    StringComparison.Ordinal))
            {
                var path = ToolDisplayHelper.ExtractJsonField(message.Content, "filePath")
                           ?? ToolDisplayHelper.ExtractJsonField(message.Content, "path");
                var operation = NormalizeFileOperation(
                    ToolDisplayHelper.ExtractJsonField(message.Content, "operation"));
                AddFileChange(path, operation, isCreated: operation == "Created", authoritative: true);
                continue;
            }

            if (toolName is "delete_file" or "delete" or "rm")
            {
                AddFileChange(
                    ToolDisplayHelper.ExtractJsonField(message.Content, "filePath")
                    ?? ToolDisplayHelper.ExtractJsonField(message.Content, "path"),
                    "Deleted");
                continue;
            }

            if (!ToolDisplayHelper.IsFileEditTool(toolName))
                continue;

            foreach (var diff in ToolDisplayHelper.ExtractAllDiffs(toolName, message.Content))
            {
                var operation = toolName == "apply_patch" && diff.NewText is null
                    ? "Deleted"
                    : ToolDisplayHelper.IsFileCreateTool(toolName)
                      || toolName == "apply_patch" && diff.OldText is null
                        ? "Created"
                        : "Modified";
                AddFileChange(
                    diff.FilePath,
                    operation,
                    (diff.OldText, diff.NewText),
                    TranscriptBuilder.IsCreateDiff(toolName, diff.OldText));
            }
        }

        return changes;

        void AddFileChange(
            string? rawPath,
            string operation,
            (string? OldText, string? NewText)? edit = null,
            bool isCreated = false,
            bool authoritative = false)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                return;

            var canonicalPath = BuildCanonicalFileChangePath(rawPath, workingDirectory);
            var displayPath = BuildDisplayFileChangePath(rawPath, workingDirectory);
            if (canonicalPath.Length == 0 || displayPath.Length == 0)
                return;

            if (indexes.TryGetValue(canonicalPath, out var existingIndex))
            {
                var existing = changes[existingIndex].Change;
                existing.Operation = authoritative ? operation : MergeFileOperation(existing.Operation, operation);
            }
            else
            {
                existingIndex = indexes[canonicalPath] = changes.Count;
                changes.Add(new ChangedFile(
                    new RemoteFileChange
                    {
                        Path = displayPath,
                        FileName = SafeFileName(displayPath),
                        Operation = operation,
                    },
                    canonicalPath,
                    isCreated,
                    []));
            }

            if (edit is not { } made)
                return;
            // As on the desktop, its first edit says whether it is a new file.
            var file = changes[existingIndex];
            if (file.Edits.Count == 0)
                changes[existingIndex] = file = file with { IsCreated = isCreated };
            file.Edits.Add(made);
            file.Change.LinesAdded += CountLines(made.NewText);
            file.Change.LinesRemoved += CountLines(made.OldText);
        }
    }

    private static string MergeFileOperation(string current, string incoming)
    {
        if (string.Equals(incoming, "Deleted", StringComparison.Ordinal))
            return "Deleted";
        if (string.Equals(current, "Created", StringComparison.Ordinal)
            || string.Equals(incoming, "Created", StringComparison.Ordinal))
        {
            return "Created";
        }

        return "Modified";
    }

    private static string NormalizeFileOperation(string? operation) =>
        operation?.Trim().ToLowerInvariant() switch
        {
            "create" or "created" => "Created",
            "delete" or "deleted" or "remove" or "removed" => "Deleted",
            _ => "Modified"
        };

    internal static string BuildDisplayFileChangePath(string rawPath, string? workingDirectory)
    {
        var path = rawPath.Trim();
        try
        {
            if (!string.IsNullOrWhiteSpace(workingDirectory)
                && Path.IsPathFullyQualified(path))
            {
                var relative = Path.GetRelativePath(workingDirectory, path);
                if (!relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                    && !string.Equals(relative, "..", StringComparison.Ordinal)
                    && !Path.IsPathFullyQualified(relative))
                {
                    return relative.Replace('\\', '/');
                }
            }
        }
        catch
        {
            // A display path must never make transcript projection fail.
        }

        if (!Path.IsPathFullyQualified(path))
            return path.Replace('\\', '/');
        return SafeFileName(path);
    }

    private static string BuildCanonicalFileChangePath(
        string rawPath,
        string? workingDirectory)
    {
        try
        {
            var path = rawPath.Trim();
            var fullPath = Path.IsPathFullyQualified(path)
                ? Path.GetFullPath(path)
                : !string.IsNullOrWhiteSpace(workingDirectory)
                    ? Path.GetFullPath(Path.Combine(workingDirectory, path))
                    : Path.GetFullPath(path);
            return fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return rawPath.Trim().Replace('\\', '/');
        }
    }

    private static int CountLines(string? value) =>
        string.IsNullOrEmpty(value) ? 0 : value.Count(static character => character == '\n') + 1;

    private static RemoteTranscriptItem BuildUserItem(ChatMessage message, bool canTakeBack = false)
    {
        var content = RemoteUserMessageContent.Parse(message.Content, message.Author);
        var attachments = BuildAttachments(message, content.Attachments);
        var comments = message.Comments?
            .Where(static comment => !string.IsNullOrWhiteSpace(comment.Quote))
            .Take(RemoteProtocol.MobileCommentCountLimit)
            .Select(static comment => new RemoteMessageComment
            {
                MessageId = comment.MessageId,
                Quote = MessageCommentFormatter.BuildQuotePreview(comment),
                Text = RemoteProtocol.TruncateForMobile(comment.Text, MessageCommentFormatter.MaxCommentLength) ?? "",
                Author = comment.Author
            })
            .ToList();
        // A message sent with comments alone shows them, rather than an empty bubble, on phones that don't list them.
        var hasOnlyComments = string.IsNullOrWhiteSpace(content.Text) && comments is { Count: > 0 };
        var text = hasOnlyComments
            ? MessageCommentFormatter.DescribeForDisplay(message.Comments)
            : content.Text;
        var canSendNow = message.SteerDelivery == MessageSteerState.Steering
                         || message.SteerDelivery == MessageSteerState.Queued && message.CanSendNowWhenQueued;
        // What can be sent now can also be taken back, as beside it on the PC, by the window showing it there, unless
        // the agent it was steered into keeps it.
        var canWithdraw = canSendNow && canTakeBack
                          && !(message.SteerDelivery == MessageSteerState.Steering && message.IsSteerKeptByAgent);
        return new RemoteTranscriptItem
        {
            Id = message.Id.ToString("N"),
            Kind = RemoteProtocol.ItemKinds.User,
            Text = RemoteProtocol.TruncateForMobile(text, RemoteProtocol.MobileUserTextLimit),
            Author = message.Author,
            LinkedChatId = message.SenderChatId,
            RequestId = message.RemoteRequestId,
            Timestamp = message.Timestamp,
            QuoteAuthor = message.ReplyTo is { } reply ? reply.Author ?? Loc.Author_Lumi : null,
            QuoteText = message.ReplyTo is { } quoted ? MessageReplyFormatter.BuildPreview(quoted) : null,
            QuoteMessageId = message.ReplyTo?.MessageId,
            Comments = comments is { Count: > 0 } ? comments : null,
            HasOnlyComments = hasOnlyComments,
            InteractionReceipt = message.InteractionReceipt is { } receipt ? new RemoteInteractionReceipt
            {
                SourceMessageId = receipt.SourceMessageId, BlockId = receipt.BlockId,
                Title = receipt.Title, Summary = receipt.Summary, Detail = receipt.Detail, Status = receipt.Status, Error = receipt.Error,
                Action = receipt.Action
            } : null,
            InteractionLanguage = Loc.Culture.Name,
            SteerState = message.SteerDelivery == MessageSteerState.None
                ? null
                : message.SteerDelivery.ToString(),
            CanSendNow = canSendNow,
            CanWithdraw = canWithdraw,
            CanEditSteer = canWithdraw && CanEditQueuedMessage(message),
            Attachments = attachments,
            ReferencedChats = message.ReferencedChats is { Count: > 0 } chats
                ? chats.Where(chat => chat.ChatId != message.SenderChatId).Select(static chat => new RemoteChatLink(
                    chat.ChatId, BoundRequired(chat.Title, RemoteProtocol.MobileTranscriptTitleLimit))).ToList()
                : null,
            RunOptions = FormatRunOptionsOrNull(message.RunOptions)
        };
    }

    private static List<string> FormatRunOptions(ChatRunOptions options)
    {
        if (options == ChatRunOptions.None)
            return [];

        if (ChatStrategies.FromOption(options) is { } strategy)
            return [strategy.Id];

        if (options.HasFlag(ChatRunOptions.Research))
            return [RemoteProtocol.RunOptions.Research];

        var result = new List<string>(2);
        if (options.HasFlag(ChatRunOptions.Autopilot))
            result.Add(RemoteProtocol.RunOptions.Autopilot);
        if (options.HasFlag(ChatRunOptions.Parallel))
            result.Add(RemoteProtocol.RunOptions.Parallel);
        return result;
    }

    private static List<string>? FormatRunOptionsOrNull(ChatRunOptions options)
    {
        var formatted = FormatRunOptions(options);
        return formatted.Count == 0 ? null : formatted;
    }

    private static RemoteTranscriptItem BuildAssistantItem(
        ChatMessage message,
        IReadOnlySet<string> authorizedImagePaths) => new()
    {
        Id = message.Id.ToString("N"),
        Kind = RemoteProtocol.ItemKinds.Assistant,
        Text = RemoteProtocol.TruncateForMobile(
            message.Content,
            RemoteProtocol.MobileAssistantTextLimit),
        Author = message.Author,
        Timestamp = message.Timestamp,
        IsStreaming = message.IsStreaming,
        IsProgress = message.IsProgress,
        Model = message.Model,
        InteractionStates = message.InteractionStates is null ? null : new Dictionary<string, string>(message.InteractionStates),
        InteractionLanguage = Loc.Culture.Name,
        LinkedChatId = message.LinkedChatId,
        Label = message.LinkedChatTitle,
        Sources = BuildSources(message.Sources),
        InlineImages = RemoteMarkdownImageFiles.BuildDescriptors(
            message.Content,
            authorizedImagePaths)
    };

    private static RemoteTranscriptItem BuildReasoningItem(ChatMessage message) => new()
    {
        Id = message.Id.ToString("N"),
        Kind = RemoteProtocol.ItemKinds.Reasoning,
        Label = Loc.Author_Thinking,
        Text = RemoteProtocol.TruncateForMobile(
            message.Content,
            RemoteProtocol.MobileReasoningTextLimit),
        Timestamp = message.Timestamp,
        IsStreaming = message.IsStreaming
    };

    private static RemoteTranscript BoundTranscript(RemoteTranscript transcript)
    {
        transcript.Title = BoundRequired(
            transcript.Title,
            RemoteProtocol.MobileTranscriptTitleLimit);
        transcript.RevisionEpoch = BoundOptional(
            transcript.RevisionEpoch,
            RemoteProtocol.MobileIdentifierLimit);
        transcript.Status = BoundStatus(transcript.Status);

        foreach (var turn in transcript.Turns)
        {
            turn.Id = BoundRequired(turn.Id, RemoteProtocol.MobileIdentifierLimit);
            turn.FinalAnswerId = BoundOptional(turn.FinalAnswerId, RemoteProtocol.MobileIdentifierLimit);
            if (turn.FileChanges is not null)
                turn.FileChanges = BoundFileChanges(turn.FileChanges);
            foreach (var item in turn.Items)
            {
                item.Id = BoundRequired(item.Id, RemoteProtocol.MobileIdentifierLimit);
                item.Kind = BoundRequired(item.Kind, RemoteProtocol.MobileIdentifierLimit);
                item.Text = BoundOptional(item.Text, ItemTextLimit(item.Kind));
                item.Author = BoundOptional(item.Author, RemoteProtocol.MobileMetadataTextLimit);
                item.SteerState = BoundOptional(
                    item.SteerState,
                    RemoteProtocol.MobileStatusValueLimit);
                item.Label = BoundOptional(item.Label, RemoteProtocol.MobileMetadataTextLimit);
                item.Status = BoundOptional(item.Status, RemoteProtocol.MobileStatusValueLimit);
                item.Model = BoundOptional(item.Model, RemoteProtocol.MobileStatusValueLimit);
                item.Icon = BoundOptional(item.Icon, RemoteProtocol.MobileStatusValueLimit);
                item.ActivityId = BoundOptional(
                    item.ActivityId,
                    RemoteProtocol.MobileIdentifierLimit);
                item.Tools = BoundTools(item.Id, item.Tools);
                item.FileChanges = BoundFileChanges(item.FileChanges);
                item.Attachments = BoundAttachments(item.Attachments);
                item.Sources = BoundSources(item.Sources);
                item.InlineImages = BoundInlineImages(item.InlineImages);

                if (item.Question is { } question)
                {
                    question.QuestionId = BoundRequired(
                        question.QuestionId,
                        RemoteProtocol.MobileIdentifierLimit);
                    question.Text = BoundRequired(
                        question.Text,
                        RemoteProtocol.MobileQuestionTextLimit);
                    question.Options = BoundOptions(question.Options);
                    question.Answer = BoundOptional(
                        question.Answer,
                        RemoteProtocol.MobileQuestionAnswerLimit);
                }
            }
        }

        return transcript;
    }

    private static RemoteTranscript EnforceTranscriptWireLimit(
        RemoteTranscript transcript,
        IReadOnlyList<ChatMessage>? compactSourceMessages)
    {
        if (SerializedTranscriptFits(transcript))
            return transcript;

        // Collapsed work still retains its detail rows. Page whole older turns out before
        // truncating text, keeping their raw cursor so the next request can reach them.
        if (compactSourceMessages?.Count == transcript.TotalRawMessageCount)
        {
            while (transcript.Turns.Count > 1)
            {
                var removeCount = transcript.Turns.Count / 2;
                var firstItem = transcript.Turns[removeCount].Items.FirstOrDefault();
                if (firstItem is not { Kind: RemoteProtocol.ItemKinds.User }
                    || !Guid.TryParseExact(firstItem.Id, "N", out var firstMessageId))
                {
                    break;
                }

                var newStart = transcript.WindowStartMessageIndex;
                while (newStart < transcript.WindowEndMessageIndex
                       && compactSourceMessages[newStart].Id != firstMessageId)
                {
                    newStart++;
                }
                if (newStart == transcript.WindowEndMessageIndex)
                    break;

                transcript.Turns.RemoveRange(0, removeCount);
                transcript.WindowStartMessageIndex = newStart;
                transcript.HasEarlierMessages = newStart > 0;
                if (SerializedTranscriptFits(transcript))
                    return transcript;
            }
        }

        var minimumLength = RemoteProtocol.MobileTruncationMarker.Length + 1;
        for (var pass = 0; pass < 12; pass++)
        {
            var changed = CompactTranscriptStrings(transcript, minimumLength);
            if (SerializedTranscriptFits(transcript))
                return transcript;
            if (!changed)
                break;
        }

        // This is only reachable for an adversarial wire shape whose bounded collections and
        // strings still overflow the hard response ceiling. Keep the cursor/status envelope and make
        // the omitted activity explicit rather than sending an oversized response or failing the GET.
        var omittedItems = transcript.Turns.Sum(turn => turn.Items.Count);
        transcript.Status = new RemoteChatStatus
        {
            ChatId = transcript.Status.ChatId,
            HasBrowser = transcript.Status.HasBrowser,
            IsBusy = transcript.Status.IsBusy,
            IsPaused = transcript.Status.IsPaused,
            PauseId = transcript.Status.PauseId,
            IsStreaming = transcript.Status.IsStreaming,
            IsQuietJobRun = transcript.Status.IsQuietJobRun,
            IsAwaitingInput = transcript.Status.IsAwaitingInput,
            ReplyAwaitsInput = transcript.Status.ReplyAwaitsInput,
            IsSessionActive = transcript.Status.IsSessionActive,
            RuntimeCanPause = transcript.Status.RuntimeCanPause,
            Continuation = transcript.Status.Continuation,
            Running = transcript.Status.Running,
            Strategy = transcript.Status.Strategy,
            AvailableStrategies = transcript.Status.AvailableStrategies,
            SupportsQueuedSends = transcript.Status.SupportsQueuedSends,
            QueuedMessages = transcript.Status.QueuedMessages,
            Approvals = transcript.Status.Approvals,
            HasUnreadMessages = transcript.Status.HasUnreadMessages,
            MobileUnreadMark = transcript.Status.MobileUnreadMark,
            ContextCurrentTokens = transcript.Status.ContextCurrentTokens,
            ContextTokenLimit = transcript.Status.ContextTokenLimit,
            CopilotUsage = transcript.Status.CopilotUsage,
            UsesWorktree = transcript.Status.UsesWorktree
        };
        transcript.Turns =
        [
            new RemoteTranscriptTurn
            {
                Id = "mobile-wire-limit",
                Items =
                [
                    new RemoteTranscriptItem
                    {
                        Id = "mobile-wire-limit",
                        Kind = RemoteProtocol.ItemKinds.Error,
                        Text = Loc.Get("Remote_ActivityItemsOmitted", omittedItems)
                    }
                ]
            }
        ];

        return transcript;
    }

    private static bool SerializedTranscriptFits(RemoteTranscript transcript)
    {
        using var stream = new CountingWriteStream();
        JsonSerializer.Serialize(
            stream,
            transcript,
            RemoteJsonContext.Default.RemoteTranscript);
        return stream.Length <= RemoteProtocol.MobileTranscriptJsonByteLimit;
    }

    private static RemoteActivityDetails EnforceActivityWireLimit(RemoteActivityDetails details)
    {
        if (SerializedActivityFits(details))
            return details;

        var minimumLength = RemoteProtocol.MobileTruncationMarker.Length + 1;
        for (var pass = 0; pass < 12; pass++)
        {
            var changed = false;
            foreach (var tool in details.Tools)
            {
                tool.Input = CompactOptional(tool.Input, minimumLength, ref changed);
                tool.Output = CompactOptional(tool.Output, minimumLength, ref changed);
            }
            foreach (var fileChange in details.FileChanges)
            {
                fileChange.Path = CompactRequired(fileChange.Path, minimumLength, ref changed);
                fileChange.FileName = CompactRequired(
                    fileChange.FileName,
                    minimumLength,
                    ref changed);
            }

            if (SerializedActivityFits(details))
                return details;
            if (!changed)
                break;
        }

        var omittedTools = 0;
        var omittedToolStatuses = new List<string>();
        while (details.Tools.Count > 1 && !SerializedActivityFits(details))
        {
            var removeIndex = details.Tools.FindLastIndex(tool =>
                string.Equals(tool.Status, "Completed", StringComparison.Ordinal));
            if (removeIndex < 0)
                removeIndex = details.Tools.Count - 1;
            omittedToolStatuses.Add(details.Tools[removeIndex].Status);
            details.Tools.RemoveAt(removeIndex);
            omittedTools++;
        }

        var omittedFiles = 0;
        while (details.FileChanges.Count > 1 && !SerializedActivityFits(details))
        {
            details.FileChanges.RemoveAt(details.FileChanges.Count - 1);
            omittedFiles++;
        }

        if (omittedTools > 0)
        {
            details.Tools.Add(new RemoteToolCall
            {
                Id = "omitted-activity-tools-wire-limit",
                Name = "omitted",
                DisplayName = Loc.Get("Remote_ActionsOmittedResponseLimit", omittedTools),
                Category = "other",
                Status = AggregateActivityStatus(omittedToolStatuses)
            });
        }
        if (omittedFiles > 0)
        {
            details.FileChanges.Add(new RemoteFileChange
            {
                Path = Loc.Get("Remote_MoreFilesOmitted", omittedFiles),
                FileName = Loc.Remote_MoreFiles,
                Operation = "Omitted"
            });
        }

        if (!SerializedActivityFits(details))
        {
            var totalOmitted = details.Tools.Count + details.FileChanges.Count;
            details.Tools =
            [
                new RemoteToolCall
                {
                    Id = "activity-details-wire-limit",
                    Name = "omitted",
                    DisplayName = Loc.Get("Remote_ActivityDetailsOmitted", totalOmitted),
                    Category = "other",
                    Status = "Completed"
                }
            ];
            details.FileChanges = [];
        }

        return details;
    }

    private static bool SerializedActivityFits(RemoteActivityDetails details)
    {
        using var stream = new CountingWriteStream();
        JsonSerializer.Serialize(
            stream,
            details,
            RemoteJsonContext.Default.RemoteActivityDetails);
        return stream.Length <= RemoteProtocol.MaxActivityJsonBytes;
    }

    private static bool CompactTranscriptStrings(RemoteTranscript transcript, int minimumLength)
    {
        var changed = false;
        transcript.Title = CompactRequired(transcript.Title, minimumLength, ref changed);
        transcript.Status = CompactStatus(transcript.Status, minimumLength, ref changed);

        foreach (var turn in transcript.Turns)
        {
            turn.Id = CompactRequired(turn.Id, minimumLength, ref changed);
            foreach (var item in turn.Items)
            {
                item.Id = CompactRequired(item.Id, minimumLength, ref changed);
                item.Text = CompactOptional(item.Text, minimumLength, ref changed);
                item.Author = CompactOptional(item.Author, minimumLength, ref changed);
                item.SteerState = CompactOptional(item.SteerState, minimumLength, ref changed);
                item.Label = CompactOptional(item.Label, minimumLength, ref changed);
                item.Status = CompactOptional(item.Status, minimumLength, ref changed);
                item.Model = CompactOptional(item.Model, minimumLength, ref changed);
                item.ActivityId = CompactOptional(item.ActivityId, minimumLength, ref changed);

                if (item.Tools is { } tools)
                {
                    foreach (var tool in tools)
                    {
                        tool.Id = CompactRequired(tool.Id, minimumLength, ref changed);
                        tool.Name = CompactRequired(tool.Name, minimumLength, ref changed);
                        tool.DisplayName = CompactOptional(
                            tool.DisplayName,
                            minimumLength,
                            ref changed);
                        tool.Input = CompactOptional(tool.Input, minimumLength, ref changed);
                        tool.Output = CompactOptional(tool.Output, minimumLength, ref changed);
                        tool.Category = CompactRequired(tool.Category, minimumLength, ref changed);
                        tool.Status = CompactRequired(tool.Status, minimumLength, ref changed);
                    }
                }

                foreach (var card in item.Cards ?? [])
                    CompactWorkCard(card, minimumLength, ref changed);

                if (item.FileChanges is { } fileChanges)
                {
                    foreach (var fileChange in fileChanges)
                    {
                        fileChange.Path = CompactRequired(
                            fileChange.Path,
                            minimumLength,
                            ref changed);
                        fileChange.FileName = CompactRequired(
                            fileChange.FileName,
                            minimumLength,
                            ref changed);
                        fileChange.Operation = CompactRequired(
                            fileChange.Operation,
                            minimumLength,
                            ref changed);
                    }
                }

                if (item.Attachments is { } attachments)
                {
                    foreach (var attachment in attachments)
                    {
                        attachment.Path = CompactRequired(
                            attachment.Path,
                            minimumLength,
                            ref changed);
                        attachment.FileName = CompactRequired(
                            attachment.FileName,
                            minimumLength,
                            ref changed);
                        attachment.Extension = CompactOptional(
                            attachment.Extension,
                            minimumLength,
                            ref changed);
                    }
                }

                if (item.Sources is { } sources)
                    CompactSources(sources, minimumLength, ref changed);

                if (item.Question is { } question)
                {
                    question.QuestionId = CompactRequired(
                        question.QuestionId,
                        minimumLength,
                        ref changed);
                    question.Text = CompactRequired(question.Text, minimumLength, ref changed);
                    for (var index = 0; index < question.Options.Count; index++)
                    {
                        question.Options[index] = CompactRequired(
                            question.Options[index],
                            minimumLength,
                            ref changed);
                    }

                    question.Answer = CompactOptional(
                        question.Answer,
                        minimumLength,
                        ref changed);
                }
            }
        }

        return changed;
    }

    private static void CompactWorkCard(RemoteWorkCard card, int minimumLength, ref bool changed)
    {
        card.Label = CompactOptional(card.Label, minimumLength, ref changed);
        card.Meta = CompactOptional(card.Meta, minimumLength, ref changed);
        foreach (var step in card.Steps ?? [])
        {
            step.Name = CompactOptional(step.Name, minimumLength, ref changed);
            step.Detail = CompactOptional(step.Detail, minimumLength, ref changed);
            step.Parameters = CompactOptional(step.Parameters, minimumLength, ref changed);
            step.Result = CompactOptional(step.Result, minimumLength, ref changed);
            step.Command = CompactOptional(step.Command, minimumLength, ref changed);
        }

        foreach (var planned in card.Plan ?? [])
            planned.Title = CompactRequired(planned.Title, minimumLength, ref changed);
        foreach (var agent in card.Agents ?? [])
            agent.Title = CompactRequired(agent.Title, minimumLength, ref changed);
    }

    private static RemoteChatStatus CompactStatus(
        RemoteChatStatus status,
        int minimumLength,
        ref bool changed)
    {
        status.StatusText = CompactOptional(status.StatusText, minimumLength, ref changed);
        status.Model = CompactOptional(status.Model, minimumLength, ref changed);
        status.PlanContent = CompactOptional(status.PlanContent, minimumLength, ref changed);
        CompactStrings(status.Suggestions, minimumLength, ref changed);
        status.Quality = CompactOptional(status.Quality, minimumLength, ref changed);
        CompactStrings(status.QualityLevels, minimumLength, ref changed);
        status.ContextWindowTier = CompactOptional(
            status.ContextWindowTier,
            minimumLength,
            ref changed);
        CompactStrings(status.ContextWindowTiers, minimumLength, ref changed);
        status.AgentName = CompactOptional(status.AgentName, minimumLength, ref changed);
        status.AgentGlyph = CompactOptional(status.AgentGlyph, minimumLength, ref changed);
        status.ProjectName = CompactOptional(status.ProjectName, minimumLength, ref changed);
        CompactStrings(status.SkillNames, minimumLength, ref changed);
        CompactStrings(status.McpNames, minimumLength, ref changed);
        foreach (var queued in status.QueuedMessages ?? [])
            queued.Text = CompactRequired(queued.Text, minimumLength, ref changed);
        return status;
    }

    private static void CompactStrings(
        IList<string> values,
        int minimumLength,
        ref bool changed)
    {
        for (var index = 0; index < values.Count; index++)
            values[index] = CompactRequired(values[index], minimumLength, ref changed);
    }

    private static string CompactRequired(
        string value,
        int minimumLength,
        ref bool changed) =>
        CompactOptional(value, minimumLength, ref changed) ?? "";

    private static string? CompactOptional(
        string? value,
        int minimumLength,
        ref bool changed)
    {
        if (value is null || value.Length <= minimumLength)
            return value;

        changed = true;
        var compactedLength = Math.Max(minimumLength, value.Length / 2);
        return RemoteProtocol.TruncateForMobile(value, compactedLength);
    }

    private static RemoteChatStatus BoundStatus(RemoteChatStatus status) =>
        new()
        {
            ChatId = status.ChatId,
            HasBrowser = status.HasBrowser,
            IsBusy = status.IsBusy,
            IsPaused = status.IsPaused,
            PauseId = status.PauseId,
            IsStreaming = status.IsStreaming,
            IsQuietJobRun = status.IsQuietJobRun,
            IsAwaitingInput = status.IsAwaitingInput,
            ReplyAwaitsInput = status.ReplyAwaitsInput,
            IsSessionActive = status.IsSessionActive,
            RuntimeCanPause = status.RuntimeCanPause,
            Continuation = status.Continuation,
            ContinuationDetail = BoundOptional(status.ContinuationDetail, RemoteProtocol.MobileStatusTextLimit),
            Running = status.Running,
            Strategy = status.Strategy,
            AvailableStrategies = status.AvailableStrategies,
            SupportsQueuedSends = status.SupportsQueuedSends,
            QueuedMessages = BoundQueuedMessages(status.QueuedMessages),
            Approvals = status.Approvals,
            HasUnreadMessages = status.HasUnreadMessages,
            MobileUnreadMark = status.MobileUnreadMark,
            StatusText = BoundOptional(status.StatusText, RemoteProtocol.MobileStatusTextLimit),
            Model = BoundOptional(status.Model, RemoteProtocol.MobileStatusValueLimit),
            ModelSwitch = status.ModelSwitch,
            ContextCurrentTokens = status.ContextCurrentTokens,
            ContextTokenLimit = status.ContextTokenLimit,
            CopilotUsage = status.CopilotUsage,
            PlanContent = BoundOptional(status.PlanContent, RemoteProtocol.MobilePlanTextLimit),
            IsPlanOmitted = status.IsPlanOmitted,
            DetailsVersion = status.DetailsVersion,
            IsWritingSuggestions = status.IsWritingSuggestions,
            Suggestions = BoundStrings(
                status.Suggestions,
                RemoteProtocol.MobileMetadataTextLimit),
            Quality = BoundOptional(status.Quality, RemoteProtocol.MobileStatusValueLimit),
            QualityLevels = BoundStrings(
                status.QualityLevels,
                RemoteProtocol.MobileStatusValueLimit),
            ContextWindowTier = BoundOptional(
                status.ContextWindowTier,
                RemoteProtocol.MobileStatusValueLimit),
            ContextWindowTiers = BoundStrings(
                status.ContextWindowTiers,
                RemoteProtocol.MobileStatusValueLimit),
            AgentName = BoundOptional(status.AgentName, RemoteProtocol.MobileMetadataTextLimit),
            AgentId = status.AgentId,
            AgentGlyph = BoundOptional(status.AgentGlyph, RemoteProtocol.MobileStatusValueLimit),
            AgentSelectionVersion = status.AgentSelectionVersion,
            ProjectName = BoundOptional(status.ProjectName, RemoteProtocol.MobileMetadataTextLimit),
            ProjectId = status.ProjectId,
            UsesWorktree = status.UsesWorktree,
            SkillNames = BoundStrings(
                status.SkillNames,
                RemoteProtocol.MobileMetadataTextLimit),
            McpNames = BoundStrings(
                status.McpNames,
                RemoteProtocol.MobileMetadataTextLimit),
            RunOptions = RemoteProtocol.RunOptions.Normalize(status.RunOptions),
            AvailableAgents = BoundChips(status.AvailableAgents),
            AvailableSkills = BoundChips(status.AvailableSkills),
            AvailableMcps = BoundChips(status.AvailableMcps),
            AvailableProjects = BoundChips(status.AvailableProjects),
            HasComposerCatalogs = status.HasComposerCatalogs
        };

    private static List<RemoteQueuedMessage>? BoundQueuedMessages(List<RemoteQueuedMessage>? source) =>
        source is not { Count: > 0 }
            ? null
            : source.Take(RemoteProtocol.MobileStatusCollectionCountLimit)
                .Select(message => new RemoteQueuedMessage
                {
                    Id = message.Id,
                    Text = BoundRequired(message.Text, RemoteProtocol.MobileStatusValueLimit),
                    AttachmentCount = Math.Max(0, message.AttachmentCount),
                    CanEdit = message.CanEdit,
                    CanSteerNow = message.CanSteerNow
                })
                .ToList();

    private static List<RemoteChip> BoundChips(IEnumerable<RemoteChip> source) =>
        source.Take(RemoteProtocol.MobileStatusCollectionCountLimit)
            .Select(chip => new RemoteChip
            {
                Name = BoundRequired(chip.Name, RemoteProtocol.MobileMetadataTextLimit),
                Glyph = BoundOptional(chip.Glyph, RemoteProtocol.MobileStatusValueLimit),
                Description = BoundOptional(chip.Description, RemoteProtocol.MobileMetadataTextLimit),
                Value = BoundOptional(chip.Value, RemoteProtocol.MobileIdentifierLimit),
                Source = BoundOptional(chip.Source, RemoteProtocol.MobileMetadataTextLimit)
            })
            .ToList();

    private static List<string> BoundStrings(
        IEnumerable<string?> source,
        int stringLimit)
    {
        var bounded = new List<string>(RemoteProtocol.MobileStatusCollectionCountLimit);
        foreach (var value in source)
        {
            if (string.IsNullOrWhiteSpace(value))
                continue;

            bounded.Add(BoundRequired(value, stringLimit));
            if (bounded.Count == RemoteProtocol.MobileStatusCollectionCountLimit)
                break;
        }

        return bounded;
    }

    private static List<RemoteToolCall>? BoundTools(
        string itemId,
        IReadOnlyList<RemoteToolCall>? tools)
    {
        if (tools is not { Count: > 0 })
            return null;

        var hasOmitted = tools.Count > RemoteProtocol.MobileToolCallCountLimit;
        var retainedCount = hasOmitted
            ? RemoteProtocol.MobileToolCallCountLimit - 1
            : tools.Count;
        var bounded = new List<RemoteToolCall>(
            retainedCount + (hasOmitted ? 1 : 0));

        for (var index = 0; index < retainedCount; index++)
            bounded.Add(BoundTool(tools[index]));

        if (hasOmitted)
        {
            var omitted = tools.Count - retainedCount;
            bounded.Add(new RemoteToolCall
            {
                Id = BoundRequired(
                    $"{itemId}-omitted-tools",
                    RemoteProtocol.MobileIdentifierLimit),
                Name = "omitted",
                DisplayName = Loc.Get("Remote_ToolCallsOmitted", omitted),
                Status = "Completed"
            });
        }

        return bounded;
    }

    private static RemoteToolCall BoundTool(RemoteToolCall tool) =>
        new()
        {
            Id = BoundRequired(tool.Id, RemoteProtocol.MobileIdentifierLimit),
            Name = BoundRequired(tool.Name, RemoteProtocol.MobileMetadataTextLimit),
            DisplayName = BoundOptional(
                tool.DisplayName,
                RemoteProtocol.MobileMetadataTextLimit),
            Icon = BoundOptional(tool.Icon, RemoteProtocol.MobileStatusValueLimit),
            Input = BoundOptional(tool.Input, RemoteProtocol.MobileToolInputLimit),
            Output = BoundOptional(tool.Output, RemoteProtocol.MobileToolOutputLimit),
            Category = BoundRequired(tool.Category, RemoteProtocol.MobileStatusValueLimit),
            Status = BoundRequired(tool.Status, RemoteProtocol.MobileStatusValueLimit),
            DurationMs = tool.DurationMs
        };

    private static RemoteToolCall BoundActivityTool(RemoteToolCall tool) =>
        new()
        {
            Id = BoundRequired(tool.Id, RemoteProtocol.MobileIdentifierLimit),
            Name = BoundRequired(tool.Name, RemoteProtocol.MobileMetadataTextLimit),
            DisplayName = BoundOptional(
                tool.DisplayName,
                RemoteProtocol.MobileMetadataTextLimit),
            Icon = BoundOptional(tool.Icon, RemoteProtocol.MobileStatusValueLimit),
            Input = BoundOptional(tool.Input, RemoteProtocol.MobileActivityToolInputLimit),
            Output = BoundOptional(tool.Output, RemoteProtocol.MobileActivityToolOutputLimit),
            Category = BoundRequired(tool.Category, RemoteProtocol.MobileStatusValueLimit),
            Status = BoundRequired(tool.Status, RemoteProtocol.MobileStatusValueLimit),
            DurationMs = tool.DurationMs
        };

    private static List<RemoteFileChange> BoundFileChanges(
        IReadOnlyList<RemoteFileChange>? fileChanges)
    {
        if (fileChanges is not { Count: > 0 })
            return [];

        var hasOmitted = fileChanges.Count > RemoteProtocol.MobileFileChangeCountLimit;
        var retainedCount = hasOmitted
            ? RemoteProtocol.MobileFileChangeCountLimit - 1
            : fileChanges.Count;
        var bounded = fileChanges
            .Take(retainedCount)
            .Select(static change => new RemoteFileChange
            {
                Path = BoundRequired(change.Path, RemoteProtocol.MobilePathLimit),
                FileName = BoundRequired(change.FileName, RemoteProtocol.MobileFileNameLimit),
                Operation = BoundRequired(
                    change.Operation,
                    RemoteProtocol.MobileStatusValueLimit),
                LinesAdded = Math.Max(0, change.LinesAdded),
                LinesRemoved = Math.Max(0, change.LinesRemoved)
            })
            .ToList();
        if (hasOmitted)
        {
            var omitted = fileChanges.Count - retainedCount;
            bounded.Add(new RemoteFileChange
            {
                Path = Loc.Get("Remote_MoreFilesCount", omitted),
                FileName = Loc.Get("Remote_MoreFilesCountBadge", omitted),
                Operation = "Omitted"
            });
        }

        return bounded;
    }

    private static List<RemoteAttachment>? BuildAttachments(ChatMessage message, IReadOnlyList<RemoteAttachment> mobileFiles)
    {
        var entries = RemoteAttachmentFiles.Enumerate(message, mobileFiles).ToList();
        if (entries.Count == 0)
            return null;

        var hasOmitted = entries.Count > RemoteProtocol.MobileAttachmentCountLimit;
        var retainedCount = hasOmitted
            ? RemoteProtocol.MobileAttachmentCountLimit - 1
            : entries.Count;
        var bounded = new List<RemoteAttachment>(
            retainedCount + (hasOmitted ? 1 : 0));

        for (var index = 0; index < retainedCount; index++)
        {
            var entry = entries[index];
            var path = entry.Path;
            var canPreview = entry.TryResolve(out _);
            bounded.Add(new RemoteAttachment
            {
                Path = BoundRequired(path, RemoteProtocol.MobilePathLimit),
                FileName = entry.DisplayName ?? SafeFileName(path),
                Extension = SafeExtension(path),
                MessageId = canPreview ? message.Id : null,
                AttachmentIndex = canPreview ? index : null,
                SizeText = SizeOf(path)
            });
        }

        if (hasOmitted)
            bounded.Add(OmittedAttachment(entries.Count - retainedCount));

        return bounded;
    }

    private static List<RemoteAttachment>? BoundAttachments(
        IReadOnlyList<RemoteAttachment>? attachments)
    {
        if (attachments is not { Count: > 0 })
            return null;

        var hasOmitted = attachments.Count > RemoteProtocol.MobileAttachmentCountLimit;
        var retainedCount = hasOmitted
            ? RemoteProtocol.MobileAttachmentCountLimit - 1
            : attachments.Count;
        var bounded = new List<RemoteAttachment>(
            retainedCount + (hasOmitted ? 1 : 0));

        for (var index = 0; index < retainedCount; index++)
        {
            var attachment = attachments[index];
            bounded.Add(new RemoteAttachment
            {
                Path = BoundRequired(attachment.Path, RemoteProtocol.MobilePathLimit),
                FileName = BoundRequired(
                    attachment.FileName,
                    RemoteProtocol.MobileFileNameLimit),
                Extension = BoundOptional(
                    attachment.Extension,
                    RemoteProtocol.MobileFileExtensionLimit),
                MessageId = attachment.MessageId,
                AttachmentIndex = attachment.AttachmentIndex,
                SizeText = attachment.SizeText
            });
        }

        if (hasOmitted)
            bounded.Add(OmittedAttachment(attachments.Count - retainedCount));

        return bounded;
    }

    /// <summary>
    /// A local file's size, for its chip; empty for one that is gone, as on the desktop. Not asked of a network path,
    /// which could keep the phone waiting.
    /// </summary>
    private static string? SizeOf(string path)
    {
        if (!RemoteAttachmentFiles.TryResolveLocalPath(path, out var local))
            return null;
        try
        {
            var file = new FileInfo(local);
            return file.Exists ? ToolDisplayHelper.FormatFileSize(file.Length) : "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static RemoteAttachment OmittedAttachment(int omitted) =>
        new()
        {
            Path = "",
            FileName = Loc.Get("Remote_AttachmentsOmitted", omitted)
        };

    internal static List<RemoteSource>? BuildSources(IReadOnlyList<SearchSource> sources)
    {
        if (sources.Count == 0)
            return null;

        var hasOmitted = sources.Count > RemoteProtocol.MobileSourceCountLimit;
        var retainedCount = hasOmitted
            ? RemoteProtocol.MobileSourceCountLimit - 1
            : sources.Count;
        var bounded = new List<RemoteSource>(
            retainedCount + (hasOmitted ? 1 : 0));

        for (var index = 0; index < retainedCount; index++)
        {
            var source = sources[index];
            bounded.Add(new RemoteSource
            {
                Title = BoundRequired(
                    source.Title,
                    RemoteProtocol.MobileSourceTitleLimit),
                Snippet = BoundOptional(
                    source.Snippet,
                    RemoteProtocol.MobileSourceSnippetLimit),
                Url = BoundOptional(source.Url, RemoteProtocol.MobileUrlLimit)
            });
        }

        if (hasOmitted)
            bounded.Add(OmittedSource(sources.Count - retainedCount));

        return bounded;
    }

    /// <summary>An opened list gets the same byte budget as a transcript, including JSON escaping.</summary>
    internal static string SerializeSourceDetails(List<RemoteSource> sources)
    {
        var json = JsonSerializer.Serialize(sources, RemoteJsonContext.Default.ListRemoteSource);
        while (Encoding.UTF8.GetByteCount(json) > RemoteProtocol.MobileTranscriptJsonByteLimit)
        {
            var changed = false;
            CompactSources(sources, RemoteProtocol.MobileTruncationMarker.Length + 1, ref changed);
            if (!changed)
                throw new InvalidDataException("Source details exceeded the transcript byte limit.");
            json = JsonSerializer.Serialize(sources, RemoteJsonContext.Default.ListRemoteSource);
        }
        return json;
    }

    private static void CompactSources(List<RemoteSource> sources, int minimumLength, ref bool changed)
    {
        // Shortening a link breaks its destination. Spend the space on links before excerpts.
        var shortened = false;
        foreach (var source in sources)
        {
            source.Title = CompactRequired(source.Title, minimumLength, ref shortened);
            source.Snippet = CompactOptional(source.Snippet, minimumLength, ref shortened);
        }
        if (!shortened)
            foreach (var source in sources)
                source.Url = CompactOptional(source.Url, minimumLength, ref shortened);
        changed |= shortened;
    }

    private static List<RemoteSource>? BoundSources(IReadOnlyList<RemoteSource>? sources)
    {
        if (sources is not { Count: > 0 })
            return null;

        var hasOmitted = sources.Count > RemoteProtocol.MobileSourceCountLimit;
        var retainedCount = hasOmitted
            ? RemoteProtocol.MobileSourceCountLimit - 1
            : sources.Count;
        var bounded = new List<RemoteSource>(
            retainedCount + (hasOmitted ? 1 : 0));

        for (var index = 0; index < retainedCount; index++)
        {
            var source = sources[index];
            bounded.Add(new RemoteSource
            {
                Title = BoundRequired(
                    source.Title,
                    RemoteProtocol.MobileSourceTitleLimit),
                Snippet = BoundOptional(
                    source.Snippet,
                    RemoteProtocol.MobileSourceSnippetLimit),
                Url = BoundOptional(source.Url, RemoteProtocol.MobileUrlLimit)
            });
        }

        if (hasOmitted)
            bounded.Add(OmittedSource(sources.Count - retainedCount));

        return bounded;
    }

    private static List<RemoteInlineImage>? BoundInlineImages(
        IReadOnlyList<RemoteInlineImage>? images)
    {
        if (images is not { Count: > 0 })
            return null;

        return images
            .Take(RemoteProtocol.MobileInlineImageCountLimit)
            .Select(image => new RemoteInlineImage
            {
                Index = Math.Max(0, image.Index),
                FileName = BoundRequired(
                    image.FileName,
                    RemoteProtocol.MobileFileNameLimit)
            })
            .ToList();
    }

    private static RemoteSource OmittedSource(int omitted) =>
        new()
        {
            Title = Loc.Get("Remote_SourcesOmitted", omitted)
        };

    private static void ReadLegacyQuestionOptions(string content, RemoteQuestion question)
    {
        try
        {
            using var document = JsonDocument.Parse(content);
            var args = document.RootElement;
            if (args.ValueKind != JsonValueKind.Object)
                return;

            if (args.TryGetProperty("options", out var options))
            {
                if (options.ValueKind == JsonValueKind.Array)
                    question.Options = ParseOptions(options.GetRawText());
                else if (options.ValueKind == JsonValueKind.String)
                    question.Options = ParseOptions(options.GetString());
            }
            if (args.TryGetProperty("allowFreeText", out var free) && bool.TryParse(free.ToString(), out var freeText))
                question.AllowFreeText = freeText;
            if (args.TryGetProperty("allowMultiSelect", out var multi) && bool.TryParse(multi.ToString(), out var multiSelect))
                question.AllowMultiSelect = multiSelect;
        }
        catch (JsonException)
        {
            // The saved answer is still useful even if its original arguments are missing.
        }
    }

    private static List<string> ParseOptions(string? optionsJson)
    {
        if (string.IsNullOrWhiteSpace(optionsJson))
            return [];

        var source = optionsJson.AsSpan();
        var index = 0;
        SkipWhitespace(source, ref index);
        if (index >= source.Length || source[index++] != '[')
            return BoundOptions(TranscriptBuilder.ParseOptionsList(optionsJson));

        SkipWhitespace(source, ref index);
        if (index < source.Length && source[index] == ']')
        {
            index++;
            SkipWhitespace(source, ref index);
            return [];
        }

        var retainedLimit = RemoteProtocol.MobileQuestionOptionCountLimit - 1;
        var options = new List<string>(RemoteProtocol.MobileQuestionOptionCountLimit);
        var meaningfulCount = 0;

        while (index < source.Length)
        {
            var capture = options.Count < retainedLimit;
            string? value;
            bool meaningful;

            if (source[index] == '"')
            {
                if (!TryReadJsonString(
                        source,
                        ref index,
                        capture,
                        RemoteProtocol.MobileQuestionOptionLimit,
                        out value,
                        out meaningful))
                {
                    return [];
                }
            }
            else
            {
                var valueStart = index;
                if (!TrySkipJsonValue(source, ref index))
                    return [];

                var raw = source[valueStart..index].Trim();
                meaningful = !raw.IsEmpty
                             && !raw.Equals("null".AsSpan(), StringComparison.Ordinal);
                value = capture && meaningful
                    ? BoundRequired(raw, RemoteProtocol.MobileQuestionOptionLimit)
                    : null;
            }

            if (meaningful)
            {
                meaningfulCount++;
                if (capture && value is not null)
                    options.Add(value);
            }

            SkipWhitespace(source, ref index);
            if (index >= source.Length)
                return [];

            if (source[index] == ']')
            {
                index++;
                break;
            }

            if (source[index++] != ',')
                return [];

            SkipWhitespace(source, ref index);
            if (index >= source.Length || source[index] == ']')
                return [];
        }

        SkipWhitespace(source, ref index);
        if (index != source.Length)
            return [];

        var omitted = meaningfulCount - options.Count;
        if (omitted > 0)
        {
            options.Add(Loc.Get("Remote_OptionsOmitted", omitted));
        }

        return options;
    }

    private static List<string> BoundOptions(IList<string> options)
    {
        var hasOmitted = options.Count > RemoteProtocol.MobileQuestionOptionCountLimit;
        var retainedCount = hasOmitted
            ? RemoteProtocol.MobileQuestionOptionCountLimit - 1
            : options.Count;
        var bounded = new List<string>(retainedCount + (hasOmitted ? 1 : 0));

        for (var index = 0; index < retainedCount; index++)
        {
            bounded.Add(BoundRequired(
                options[index],
                RemoteProtocol.MobileQuestionOptionLimit));
        }

        if (hasOmitted)
        {
            bounded.Add(Loc.Get("Remote_OptionsOmitted", options.Count - retainedCount));
        }

        return bounded;
    }

    private static bool TryReadJsonString(
        ReadOnlySpan<char> source,
        ref int index,
        bool capture,
        int maxCharacters,
        out string? value,
        out bool meaningful)
    {
        value = null;
        meaningful = false;
        if (index >= source.Length || source[index++] != '"')
            return false;

        StringBuilder? builder = capture ? new StringBuilder(Math.Min(maxCharacters, 256)) : null;
        var decodedLength = 0;
        var hasMeaningfulCharacter = false;

        while (index < source.Length)
        {
            var character = source[index++];
            if (character == '"')
            {
                if (capture)
                    value = FinishBoundedString(builder!, decodedLength, maxCharacters);
                meaningful = hasMeaningfulCharacter;
                return true;
            }

            if (character == '\\')
            {
                if (index >= source.Length)
                    return false;

                var escape = source[index++];
                switch (escape)
                {
                    case '"':
                    case '\\':
                    case '/':
                        Append(escape);
                        break;
                    case 'b':
                        Append('\b');
                        break;
                    case 'f':
                        Append('\f');
                        break;
                    case 'n':
                        Append('\n');
                        break;
                    case 'r':
                        Append('\r');
                        break;
                    case 't':
                        Append('\t');
                        break;
                    case 'u':
                        if (!TryReadHexCharacter(source, ref index, out var decoded))
                            return false;
                        Append(decoded);
                        break;
                    default:
                        return false;
                }

                continue;
            }

            if (character < ' ')
                return false;

            Append(character);
        }

        return false;

        void Append(char character)
        {
            decodedLength++;
            hasMeaningfulCharacter |= !char.IsWhiteSpace(character);
            if (capture && builder!.Length < maxCharacters)
                builder.Append(character);
        }
    }

    private static bool TryReadHexCharacter(
        ReadOnlySpan<char> source,
        ref int index,
        out char value)
    {
        value = default;
        if (index + 4 > source.Length)
            return false;

        var code = 0;
        for (var offset = 0; offset < 4; offset++)
        {
            var digit = source[index + offset];
            var valueOfDigit = digit switch
            {
                >= '0' and <= '9' => digit - '0',
                >= 'a' and <= 'f' => digit - 'a' + 10,
                >= 'A' and <= 'F' => digit - 'A' + 10,
                _ => -1
            };
            if (valueOfDigit < 0)
                return false;

            code = (code << 4) + valueOfDigit;
        }

        index += 4;
        value = (char)code;
        return true;
    }

    private static bool TrySkipJsonValue(ReadOnlySpan<char> source, ref int index)
    {
        var start = index;
        var depth = 0;
        var inString = false;
        var escaped = false;

        while (index < source.Length)
        {
            var character = source[index];
            if (inString)
            {
                index++;
                if (escaped)
                {
                    escaped = false;
                    continue;
                }

                if (character == '\\')
                    escaped = true;
                else if (character == '"')
                    inString = false;
                continue;
            }

            switch (character)
            {
                case '"':
                    inString = true;
                    index++;
                    break;
                case '{':
                case '[':
                    depth++;
                    index++;
                    break;
                case '}':
                    if (depth == 0)
                        return false;
                    depth--;
                    index++;
                    break;
                case ']':
                    if (depth == 0)
                        return index > start;
                    depth--;
                    index++;
                    break;
                case ',':
                    if (depth == 0)
                        return index > start;
                    index++;
                    break;
                default:
                    index++;
                    break;
            }
        }

        return index > start && depth == 0 && !inString;
    }

    private static void SkipWhitespace(ReadOnlySpan<char> source, ref int index)
    {
        while (index < source.Length && char.IsWhiteSpace(source[index]))
            index++;
    }

    private static string FinishBoundedString(
        StringBuilder builder,
        int decodedLength,
        int maxCharacters)
    {
        if (decodedLength <= maxCharacters)
            return builder.ToString();

        var prefixLength = maxCharacters - RemoteProtocol.MobileTruncationMarker.Length;
        if (prefixLength > 0 && char.IsHighSurrogate(builder[prefixLength - 1]))
            prefixLength--;

        return string.Concat(
            builder.ToString(0, prefixLength),
            RemoteProtocol.MobileTruncationMarker);
    }

    private static int ItemTextLimit(string kind) => kind switch
    {
        RemoteProtocol.ItemKinds.User => RemoteProtocol.MobileUserTextLimit,
        RemoteProtocol.ItemKinds.Reasoning => RemoteProtocol.MobileReasoningTextLimit,
        RemoteProtocol.ItemKinds.Terminal => RemoteProtocol.MobileTerminalTextLimit,
        RemoteProtocol.ItemKinds.Question => RemoteProtocol.MobileQuestionTextLimit,
        _ => RemoteProtocol.MobileAssistantTextLimit
    };

    private static string BoundRequired(string? value, int maxCharacters) =>
        RemoteProtocol.TruncateForMobile(value ?? "", maxCharacters) ?? "";

    private static string BoundRequired(ReadOnlySpan<char> value, int maxCharacters)
    {
        if (value.Length <= maxCharacters)
            return value.ToString();

        var prefixLength = maxCharacters - RemoteProtocol.MobileTruncationMarker.Length;
        if (prefixLength > 0 && char.IsHighSurrogate(value[prefixLength - 1]))
            prefixLength--;

        return string.Concat(
            value[..prefixLength],
            RemoteProtocol.MobileTruncationMarker.AsSpan());
    }

    private static string? BoundOptional(string? value, int maxCharacters) =>
        RemoteProtocol.TruncateForMobile(value, maxCharacters);

    private static string SafeFileName(string path)
    {
        try
        {
            return BoundRequired(
                Path.GetFileName(path.AsSpan()),
                RemoteProtocol.MobileFileNameLimit);
        }
        catch (ArgumentException)
        {
            return BoundRequired(path, RemoteProtocol.MobileFileNameLimit);
        }
    }

    /// <summary>
    /// Pulls one string field out of a tool's JSON arguments. Tool payloads are whatever the model
    /// emitted, so anything unparseable simply yields null rather than failing the projection.
    /// </summary>
    internal static string? ExtractJsonField(string? json, string field)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                   && document.RootElement.TryGetProperty(field, out var value)
                   && value.ValueKind == System.Text.Json.JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static string? SafeExtension(string path)
    {
        try
        {
            var extension = Path.GetExtension(path.AsSpan());
            if (!extension.IsEmpty && extension[0] == '.')
                extension = extension[1..];

            return extension.IsEmpty
                ? null
                : BoundRequired(extension, RemoteProtocol.MobileFileExtensionLimit);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private sealed class CountingWriteStream : Stream
    {
        private long _length;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _length;
        public override long Position
        {
            get => _length;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) =>
            throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            _length += count;

        public override void Write(ReadOnlySpan<byte> buffer) =>
            _length += buffer.Length;

        public override void WriteByte(byte value) =>
            _length++;
    }
}
