using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Lumi.Models;
using Lumi.Localization;
using Lumi.Remote.Protocol;
using Lumi.ViewModels;

namespace Lumi.Services;

/// <summary>
/// Backs the <c>manage_chats</c> tool, letting Lumi act as a "manager" that orchestrates other chats:
/// start, inspect and control work in other chats, and organize them without leaving the current conversation.
///
/// Messages are delivered through the same robust target-chat send path that background jobs use
/// (<see cref="ChatViewModel.SendExternalMessageAsync"/>). Executor resolution mirrors
/// <see cref="BackgroundJobService"/>: a live owner is reused, a visible owner is retained, otherwise a
/// fresh surface is acquired from the <see cref="ChatSessionStore"/>. Orchestrated runs execute under a
/// service-lifetime token so a worker chat keeps running after the manager's own turn ends — exactly like
/// a person kicking off work in several chats and checking back on them later.
/// </summary>
public sealed partial class ChatOrchestrationService : IDisposable
{
    private const int DefaultListLimit = 20;
    private const int MaxListLimit = 60;
    private const int DefaultStatusMessages = 8;
    private const int MaxStatusMessages = 40;
    private const int DefaultWaitSeconds = 240;
    private const int MaxWaitSeconds = 1800;
    private const int SnippetChars = 400;

    private readonly DataStore _dataStore;
    private readonly ChatSurfaceRegistry _registry;
    private readonly ChatSessionStore _sessionStore;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly ConcurrentDictionary<Guid, OrchestrationRun> _runs = new();
    // Chats whose run is being started but has not yet been recorded in _runs. Guards the await gap
    // between the busy-check and StartRun so two concurrent sends to the same chat can't both proceed.
    // Only ever touched on the UI thread (inside InvokeUiAsync bodies), so a plain set is safe.
    private readonly HashSet<Guid> _starting = [];
    // Chats whose orchestrated send is still preparing/submitting before the SDK dispatch returns.
    // Cleared as soon as submission finishes so project moves are allowed while waiting for the turn.
    private readonly ConcurrentDictionary<Guid, byte> _submitting = new();
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<ChatViewModel, Chat, string, string, string?, string?, ChatRunOptions, CancellationToken, Task>? _sendOverride;
    private bool _isDisposed;

    public ChatOrchestrationService(
        DataStore dataStore,
        ChatSurfaceRegistry registry,
        ChatSessionStore sessionStore,
        Func<DateTimeOffset>? nowProvider = null,
        Func<ChatViewModel, Chat, string, string, string?, string?, ChatRunOptions, CancellationToken, Task>? sendOverride = null)
    {
        _dataStore = dataStore ?? throw new ArgumentNullException(nameof(dataStore));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _sessionStore = sessionStore ?? throw new ArgumentNullException(nameof(sessionStore));
        _now = nowProvider ?? (() => DateTimeOffset.Now);
        _sendOverride = sendOverride;
    }

    /// <summary>Raised (on the UI thread) when a managed chat is created, started, or finishes a run,
    /// so the shell can refresh the chat list / running indicators.</summary>
    public event Action? ChatsChanged;

    /// <summary>
    /// Single entry point for the <c>manage_chats</c> tool. <paramref name="onTurnStarted"/> hears, on the UI thread, when a
    /// chat starts the turn for a message from create or send: past every check its send makes and before that turn can
    /// end, so a caller can follow it without missing its end. It is never raised for a message the chat turns away, or
    /// only queues behind work it is still finishing (whose end comes first). A call that doesn't wait still waits for the
    /// chat to take or refuse the message, so it reports a refusal rather than a delivery.
    /// </summary>
    public Task<string> ManageChatsAsync(
        string action,
        string? identifier = null,
        string? title = null,
        string? message = null,
        string? project = null,
        string? agent = null,
        string[]? skills = null,
        string? model = null,
        string? reasoningEffort = null,
        bool? worktree = null,
        bool? wait = null,
        int? timeoutSeconds = null,
        int? maxMessages = null,
        string? query = null,
        int? limit = null,
        string? tag = null,
        bool clearTag = false,
        string? color = null,
        Guid? sourceChatId = null,
        Action<Guid, string>? onChatLinked = null,
        CancellationToken cancellationToken = default,
        string[]? strategy = null,
        string? questionId = null,
        string? answer = null,
        string[]? choices = null,
        bool clearProject = false,
        Action<Guid, string>? onTurnStarted = null,
        bool subChat = false)
    {
        var normalized = NormalizeAction(action);
        var runOptions = ChatRunOptions.None;
        if (strategy is { Length: > 0 })
        {
            if (normalized is not ("send" or "message" or "reply" or "create" or "new"))
                return Task.FromResult("Strategy applies to send or create with a message, not to an active turn.");
            if (string.IsNullOrWhiteSpace(message))
                return Task.FromResult("Strategy requires a message.");
            if (!ChatRunOptionsParser.TryParse(strategy, out runOptions))
                return Task.FromResult("Use Autopilot, Parallel, or both together, or use Research on its own.");
        }

        return normalized switch
        {
            "list" or "show" or "search" => ListChatsAsync(query ?? identifier, project, limit),
            "create" or "new" => CreateChatAsync(title, message, project, agent, skills, model, reasoningEffort, runOptions, worktree, wait, timeoutSeconds, sourceChatId, onChatLinked, onTurnStarted, subChat, cancellationToken),
            "send" or "message" or "reply" => SendMessageAsync(identifier, message, model, reasoningEffort, runOptions, wait, timeoutSeconds, sourceChatId, onChatLinked, onTurnStarted, cancellationToken),
            "stop" => StopChatAsync(identifier, sourceChatId, cancellationToken),
            "steer" => SteerChatAsync(identifier, message, model, reasoningEffort, sourceChatId, cancellationToken),
            "answer" => AnswerQuestionAsync(identifier, questionId, answer, choices, sourceChatId, cancellationToken),
            "status" or "progress" or "read" => GetStatusAsync(identifier, maxMessages, cancellationToken),
            "edit" or "update" => EditChatAsync(identifier, title, tag, clearTag, project, clearProject, cancellationToken),
            "create_tag" => CreateTagAsync(tag, color, cancellationToken),
            "pin" => SetPinnedAsync(identifier, isPinned: true, cancellationToken),
            "unpin" => SetPinnedAsync(identifier, isPinned: false, cancellationToken),
            _ => Task.FromResult(
                $"Unknown manage_chats action \"{action}\". Use list, create, send, status, steer, stop, answer, edit, create_tag, pin, or unpin.")
        };
    }

    // ── list ────────────────────────────────────────────────────────────────

    private async Task<string> ListChatsAsync(string? query, string? project, int? limit)
    {
        var max = Math.Clamp(limit ?? DefaultListLimit, 1, MaxListLimit);
        var trimmedQuery = (query ?? "").Trim();

        return await InvokeUiAsync(() =>
        {
            var projectFilter = ResolveProject(project);
            if (project is { Length: > 0 } && !string.IsNullOrWhiteSpace(project) && projectFilter is null)
                return $"No project matches \"{project}\".";

            IEnumerable<Chat> chats = _dataStore.Data.Chats;
            if (projectFilter is not null)
                chats = chats.Where(c => c.ProjectId == projectFilter.Id);

            if (trimmedQuery.Length > 0)
            {
                chats = chats.Where(c =>
                    c.Title.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase)
                    || GetProjectName(c.ProjectId).Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase)
                    || GetTagName(c.TagId).Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase));
            }

            var ordered = chats
                .OrderByDescending(c => c.IsPinned)
                .ThenByDescending(c => c.UpdatedAt)
                .Take(max)
                .ToList();
            if (ordered.Count == 0)
            {
                var empty = new StringBuilder(trimmedQuery.Length > 0 || projectFilter is not null
                    ? "No chats matched that filter."
                    : "There are no chats yet. Use manage_chats action=create to start one.");
                AppendAvailableTags(empty);
                return empty.ToString();
            }

            var builder = new StringBuilder();
            builder.Append(projectFilter is not null
                ? $"Chats in project \"{projectFilter.Name}\""
                : "Chats");
            if (trimmedQuery.Length > 0)
                builder.Append($" matching \"{trimmedQuery}\"");
            builder.Append($" ({ordered.Count}, pinned first, then most recent):\n");

            var index = 1;
            foreach (var chat in ordered)
            {
                builder.Append('\n').Append(index++).Append(". ").Append(Quote(chat.Title)).Append('\n');
                builder.Append("   id: ").Append(chat.Id).Append('\n');
                builder.Append("   ").Append(DescribeMeta(chat)).Append('\n');
                builder.Append("   status: ").Append(DescribeLiveState(chat)).Append('\n');
            }

            AppendAvailableTags(builder);
            builder.Append("\nUse status to inspect a chat or find a pending question, send to start a turn, steer or stop for running work, and edit to move, rename, or tag a chat.");
            return builder.ToString();
        }).ConfigureAwait(false);
    }

    // ── edit ─────────────────────────────────────────────────────────────────

    private async Task<string> EditChatAsync(
        string? identifier,
        string? title,
        string? tag,
        bool clearTag,
        string? project,
        bool clearProject,
        CancellationToken cancellationToken)
    {
        var result = await InvokeUiAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (chat, error) = ResolveChat(identifier);
            if (chat is null)
                return (Changed: false, Message: error!);

            var hasTitle = title is not null;
            var newTitle = title?.Trim();
            if (hasTitle && string.IsNullOrEmpty(newTitle))
                return (Changed: false, Message: "A chat title cannot be empty.");

            var hasTag = !string.IsNullOrWhiteSpace(tag);
            if (hasTag && clearTag)
                return (Changed: false, Message: "Use either tag or clearTag=true, not both.");
            if (project is not null && clearProject)
                return (Changed: false, Message: "Use either project or clearProject=true, not both.");
            var changeProject = project is not null || clearProject;
            if (!hasTitle && !hasTag && !clearTag && !changeProject)
                return (Changed: false, Message: "No changes requested. Provide title, tag, clearTag, project, or clearProject.");

            var destination = ResolveProject(project);
            if (project is not null && destination is null)
                return (Changed: false, Message: $"No project matches {Quote(project.Trim())}. Use manage_projects action=list to find the project.");
            if (changeProject && chat.IsCompanion)
                return (Changed: false, Message: "My Lumi's own chat stays outside projects.");

            ChatTag? resolvedTag = null;
            if (hasTag)
            {
                resolvedTag = ResolveTag(tag);
                if (resolvedTag is null)
                {
                    var available = _dataStore.Data.ChatTags
                        .OrderBy(candidate => candidate.Name, StringComparer.CurrentCultureIgnoreCase)
                        .Select(candidate => $"{Quote(candidate.Name)} ({candidate.Id})")
                        .ToArray();
                    var guidance = available.Length == 0
                        ? "No chat tags exist yet."
                        : $"Available tags: {string.Join(", ", available)}.";
                    return (Changed: false, Message: $"No tag matches {Quote(tag!.Trim())}. {guidance} Use action=create_tag to create a new tag.");
                }
            }

            var changes = new List<string>();
            if (changeProject && chat.ProjectId != destination?.Id)
            {
                // A parent moves with its sub-chats. The external-send reservation ends before model/strategy
                // preparation, and the managed send still owns submission until its SDK call returns.
                var wasSubChat = chat.IsSubChat;
                List<Chat> moving = [chat, .. _dataStore.GetSubChats(chat.Id)];
                if (moving.Any(member => _starting.Contains(member.Id) || _submitting.ContainsKey(member.Id))
                    || !_sessionStore.TryMoveChatToProject(chat, destination?.Id))
                    return (Changed: false, Message: "The chat is preparing a message. Wait until it starts before moving the chat.");

                if (wasSubChat)
                    changes.Add("moved to top level");
                changes.Add(destination is null ? "removed from its project" : $"project: {Quote(destination.Name)}");
            }

            if (hasTitle && !string.Equals(chat.Title, newTitle, StringComparison.Ordinal))
            {
                chat.Title = newTitle!;
                changes.Add($"title: {Quote(chat.Title)}");
            }

            if (clearTag)
            {
                if (chat.TagId is not null || chat.Tag is not null)
                {
                    chat.TagId = null;
                    chat.Tag = null;
                        changes.Add("tag removed");
                }
            }
            else if (resolvedTag is not null
                     && (chat.TagId != resolvedTag.Id || !ReferenceEquals(chat.Tag, resolvedTag)))
            {
                chat.TagId = resolvedTag.Id;
                chat.Tag = resolvedTag;
                changes.Add($"tag: {Quote(resolvedTag.Name)}");
            }

            if (changes.Count == 0)
                return (Changed: false, Message: $"Chat {Quote(chat.Title)} already has the requested values.");

            _dataStore.MarkChatChanged(chat);
            return (Changed: true, Message: $"Updated chat {Quote(chat.Title)} (id: {chat.Id}). {string.Join("; ", changes)}.");
        }).ConfigureAwait(false);

        if (!result.Changed)
            return result.Message;

        await _dataStore.SaveAsync(cancellationToken).ConfigureAwait(false);
        RaiseChatsChanged();
        return result.Message;
    }

    private Task<string> CreateTagAsync(string? tag, string? color, CancellationToken cancellationToken)
    {
        var name = tag?.Trim();
        if (string.IsNullOrEmpty(name))
            return Task.FromResult("A chat tag name is required. Provide it in tag.");

        var requestedColor = color?.Trim();
        var paletteColor = requestedColor is null
            ? ChatTag.DefaultColor
            : ChatTag.Palette.FirstOrDefault(hex => string.Equals(hex, requestedColor, StringComparison.OrdinalIgnoreCase));
        if (paletteColor is null)
            return Task.FromResult($"Unsupported chat tag color \"{requestedColor}\". Choose one of: {string.Join(", ", ChatTag.Palette)}.");

        return InvokeUiAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_dataStore.Data.FindChatTagByName(name) is { } existing)
                return $"Chat tag {Quote(existing.Name)} already exists (id: {existing.Id}, color: {existing.Color}).";

            var created = new ChatTag { Name = name, Color = paletteColor };
            _dataStore.Data.ChatTags.Add(created);
            // Once the tag is visible in the catalog, persist it even if the turn is stopped.
            await _dataStore.SaveAsync();
            _dataStore.NotifyChatTagCatalogChanged(created.Id);
            return $"Created chat tag {Quote(created.Name)} (id: {created.Id}, color: {created.Color}). Use action=edit to assign it to a chat.";
        });
    }

    // ── pin / unpin ─────────────────────────────────────────────────────────

    private async Task<string> SetPinnedAsync(
        string? identifier,
        bool isPinned,
        CancellationToken cancellationToken)
    {
        var result = await InvokeUiAsync(() =>
        {
            var (chat, error) = ResolveChat(identifier);
            if (chat is null)
                return (Changed: false, Message: error!);

            if (isPinned && chat.IsSubChat)
                return (Changed: false, Message: "Sub-chats stay grouped under their parent chat. Pin the parent chat instead.");

            if (chat.IsPinned == isPinned)
            {
                var state = isPinned ? "pinned" : "not pinned";
                return (Changed: false, Message: $"Chat {Quote(chat.Title)} is already {state}.");
            }

            chat.IsPinned = isPinned;
            _dataStore.MarkChatChanged(chat);
            var verb = isPinned ? "Pinned" : "Unpinned";
            var note = isPinned ? " It will appear at the top of its project." : "";
            return (Changed: true, Message: $"{verb} chat {Quote(chat.Title)} (id: {chat.Id}).{note}");
        }).ConfigureAwait(false);

        if (!result.Changed)
            return result.Message;

        await _dataStore.SaveAsync(cancellationToken).ConfigureAwait(false);
        RaiseChatsChanged();
        return result.Message;
    }

    // ── create ──────────────────────────────────────────────────────────────

    private async Task<string> CreateChatAsync(
        string? title,
        string? message,
        string? project,
        string? agent,
        string[]? skills,
        string? model,
        string? reasoningEffort,
        ChatRunOptions runOptions,
        bool? worktree,
        bool? wait,
        int? timeoutSeconds,
        Guid? sourceChatId,
        Action<Guid, string>? onChatLinked,
        Action<Guid, string>? onTurnStarted,
        bool subChat,
        CancellationToken cancellationToken)
    {
        var trimmedMessage = string.IsNullOrWhiteSpace(message) ? null : message.Trim();

        var setup = await InvokeUiAsync(() =>
        {
            Chat? parentChat = null;
            if (subChat)
            {
                var sourceChat = _dataStore.FindChat(sourceChatId);
                if (sourceChat is null)
                    return CreateSetupError("subChat=true requires an active parent chat.");
                if (sourceChat.IsCompanion)
                    return CreateSetupError("Sub-chats are not supported under My Lumi. Omit subChat to create a normal chat.");
                parentChat = _dataStore.FindChat(sourceChat.ParentChatId) ?? sourceChat;
            }

            var proj = ResolveProject(project);
            if (!string.IsNullOrWhiteSpace(project) && proj is null)
                return CreateSetupError($"No project matches \"{project}\".");
            if (parentChat is not null)
            {
                if (!string.IsNullOrWhiteSpace(project) && proj?.Id != parentChat.ProjectId)
                    return CreateSetupError("A sub-chat stays in its parent chat's project. Omit project or omit subChat.");
                if (proj is null && parentChat.ProjectId is { } parentProjectId)
                    proj = _dataStore.Data.Projects.FirstOrDefault(candidate => candidate.Id == parentProjectId);
            }

            // A sub-chat continues with its parent's agent and model unless told otherwise, as one started from the
            // sidebar or a phone does.
            var lumi = ResolveAgent(string.IsNullOrWhiteSpace(agent) ? parentChat?.AgentId?.ToString() : agent);
            if (!string.IsNullOrWhiteSpace(agent) && lumi is null)
                return CreateSetupError($"No Lumi/agent matches \"{agent}\".");

            var skillIds = new List<Guid>();
            foreach (var s in skills ?? [])
            {
                var skill = ResolveSkill(s);
                if (skill is null)
                    return CreateSetupError($"No skill matches \"{s}\".");
                if (!skillIds.Contains(skill.Id))
                    skillIds.Add(skill.Id);
            }

            var now = _now();
            var resolvedTitle = !string.IsNullOrWhiteSpace(title)
                ? title.Trim()
                : trimmedMessage is not null
                    ? Truncate(Collapse(trimmedMessage), 60)
                    : "Managed chat";

            var settings = _dataStore.Data.Settings;
            string? FromParentOr(string? parentValue, string? setting)
                => string.IsNullOrWhiteSpace(parentValue) ? setting : parentValue;
            var chat = new Chat
            {
                Title = resolvedTitle,
                CreatedAt = now,
                UpdatedAt = now,
                ParentChatId = parentChat?.Id,
                IsArchived = parentChat?.IsArchived ?? false,
                ProjectId = proj?.Id,
                AgentId = lumi?.Id,
                SdkAgentName = string.IsNullOrWhiteSpace(agent) ? parentChat?.SdkAgentName : null,
                ActiveSkillIds = skillIds,
                LastModelUsed = string.IsNullOrWhiteSpace(model)
                    ? FromParentOr(parentChat?.LastModelUsed, settings.PreferredModel)
                    : model.Trim(),
                LastReasoningEffortUsed = string.IsNullOrWhiteSpace(reasoningEffort)
                    ? FromParentOr(parentChat?.LastReasoningEffortUsed, settings.ReasoningEffort)
                    : reasoningEffort.Trim(),
                LastContextWindowTierUsed = FromParentOr(parentChat?.LastContextWindowTierUsed, settings.ContextWindowTier)
            };

            var inheritedWorktree = false;
            if (parentChat is not null
                && worktree != true
                && parentChat.WorktreePath is { Length: > 0 } parentWorktree
                && Directory.Exists(parentWorktree)
                && _dataStore.TrySetChatWorktreePath(chat, parentWorktree))
            {
                inheritedWorktree = true;
            }

            _dataStore.Data.Chats.Add(chat);
            _dataStore.MarkChatChanged(chat);
            // Capture the display names + project working dir here (on the UI thread) so the header can be
            // built and the worktree created off-thread below without touching _dataStore.Data.Projects /
            // .Agents from a background SDK thread.
            return (
                Chat: (Chat?)chat,
                Error: (string?)null,
                ProjectName: proj?.Name ?? "",
                AgentName: lumi?.Name ?? "",
                ProjectDir: proj?.WorkingDirectory,
                DefaultWorktree: proj?.DefaultNewChatsUseWorktree == true,
                InheritedWorktree: inheritedWorktree,
                ParentReference: parentChat is not null
                    ? new ChatReference { ChatId = parentChat.Id, Title = parentChat.Title }
                    : null);
        }).ConfigureAwait(false);

        if (setup.Chat is null)
            return setup.Error!;

        var created = setup.Chat;

        // Optional git worktree — only for a coding project (git repo). Created before the first message
        // so the worker's session works inside the isolated worktree from its very first turn. Done off the
        // UI-thread mutation above (git is I/O); Chat.WorktreePath is a plain field with no observers yet.
        var worktreeNote = setup.InheritedWorktree
            ? null
            : await MaybeCreateWorktreeAsync(
                created,
                subChat ? worktree == true : (worktree ?? setup.DefaultWorktree),
                setup.ProjectDir).ConfigureAwait(false);

        onChatLinked?.Invoke(created.Id, created.Title);
        await _dataStore.SaveChatAsync(created, cancellationToken).ConfigureAwait(false);
        await _dataStore.SaveAsync(cancellationToken).ConfigureAwait(false);
        RaiseChatsChanged();

        var header = new StringBuilder();
        if (setup.ParentReference is { } parentRef)
            header.Append($"Created sub-chat {Quote(created.Title)} (id: {created.Id}) under {Quote(parentRef.Title)} (id: {parentRef.ChatId})");
        else
            header.Append($"Created chat {Quote(created.Title)} (id: {created.Id})");
        if (created.ProjectId is not null)
            header.Append($" in project \"{setup.ProjectName}\"");
        if (created.AgentId is not null)
            header.Append($" with Lumi \"{setup.AgentName}\"");
        header.Append('.');
        if (worktreeNote is not null)
            header.Append(' ').Append(worktreeNote);

        if (trimmedMessage is null)
        {
            header.Append(" No message was sent yet — use manage_chats action=send with this id to start it.");
            return header.ToString();
        }

        var send = await StartOrRunAsync(created, trimmedMessage, model, reasoningEffort, runOptions, wait, timeoutSeconds, sourceChatId, onTurnStarted, cancellationToken)
            .ConfigureAwait(false);
        return header.Append('\n').Append(send).ToString();

        static (Chat? Chat, string? Error, string ProjectName, string AgentName, string? ProjectDir, bool DefaultWorktree, bool InheritedWorktree, ChatReference? ParentReference)
            CreateSetupError(string message) => (null, message, "", "", null, false, false, null);
    }

    /// <summary>Creates a git worktree for a freshly-created managed chat when requested and the project is
    /// a git repository. Returns a short human note for the create result, or null when no worktree was
    /// requested. Mirrors the interactive worktree flow (branch <c>lumi/{8hex}</c>) and is best-effort:
    /// any failure falls back to the project folder with an explanatory note. Internal for direct testing —
    /// exercising it through the full headless UI dispatch is unreliable because the real git subprocess
    /// await hops off the dispatcher thread.</summary>
    internal static async Task<string?> MaybeCreateWorktreeAsync(Chat chat, bool requested, string? projectDir)
    {
        if (!requested)
            return null;

        if (string.IsNullOrWhiteSpace(projectDir) || !GitService.IsGitRepo(projectDir))
            return "A git worktree was requested but the project is not a git repository, so the chat uses the project folder directly.";

        try
        {
            var branchName = $"lumi/{Guid.NewGuid().ToString("N")[..8]}";
            var path = await GitService.CreateWorktreeAsync(projectDir, branchName).ConfigureAwait(false);
            if (path is null)
                return "A git worktree was requested but could not be created, so the chat uses the project folder directly.";

            chat.WorktreePath = path;
            return $"It runs in an isolated git worktree on branch \"{branchName}\".";
        }
        catch (Exception ex)
        {
            return $"A git worktree was requested but failed to create ({ex.Message}); the chat uses the project folder directly.";
        }
    }

    // ── send ────────────────────────────────────────────────────────────────

    private async Task<string> SendMessageAsync(
        string? identifier,
        string? message,
        string? model,
        string? reasoningEffort,
        ChatRunOptions runOptions,
        bool? wait,
        int? timeoutSeconds,
        Guid? sourceChatId,
        Action<Guid, string>? onChatLinked,
        Action<Guid, string>? onTurnStarted,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(message))
            return "A message is required to send to a chat.";

        var resolution = await InvokeUiAsync(() => ResolveChat(identifier)).ConfigureAwait(false);
        if (resolution.Chat is null)
            return resolution.Error!;

        if (resolution.Chat.Id != sourceChatId)
            onChatLinked?.Invoke(resolution.Chat.Id, resolution.Chat.Title);

        return await StartOrRunAsync(resolution.Chat, message.Trim(), model, reasoningEffort, runOptions, wait, timeoutSeconds, sourceChatId, onTurnStarted, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<string> StartOrRunAsync(
        Chat chat,
        string message,
        string? model,
        string? reasoningEffort,
        ChatRunOptions runOptions,
        bool? wait,
        int? timeoutSeconds,
        Guid? sourceChatId,
        Action<Guid, string>? onTurnStarted,
        CancellationToken cancellationToken)
    {
        if (sourceChatId is { } source && source == chat.Id)
            return "That id is the current chat — a manager can't send a message to its own chat. Target a different chat.";

        var modelOverride = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
        var effortOverride = string.IsNullOrWhiteSpace(reasoningEffort) ? null : reasoningEffort.Trim();

        Task<OrchestratedRunResult>? runTask = null;
        string? error = null;
        var shouldWait = wait == true;
        var turnStarted = false;
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await InvokeUiAsync(async () =>
        {
            if (chat.IsPaused)
            {
                error = Loc.Get("Chat_PausedSendBlocked");
                return true;
            }
            if (IsBusy(chat.Id))
            {
                error = $"Chat {Quote(chat.Title)} is already running — use status to inspect it or steer to guide its active reply.";
                return true;
            }

            // Build the author label and baseline message snapshot here, on the UI thread — both read live chat state.
            var author = BuildAuthor(sourceChatId);
            var priorMessageIds = chat.Messages.Select(m => m.Id).ToHashSet();

            // Reserve synchronously (before the await below) so a concurrent send to this same chat
            // sees it as busy. Released once StartRun has recorded the run in _runs (or on failure).
            _starting.Add(chat.Id);
            try
            {
                var executor = await ResolveExecutorAsync(chat).ConfigureAwait(true);
                try
                {
                    if (runOptions == ChatRunOptions.Research
                        && executor.ResearchUnavailableReason(modelOverride ?? executor.ResolveSelectedModelForChat(chat)) is not null)
                    {
                        error = "Research requires a Copilot model and is unavailable in own-accounts-only mode.";
                    }
                    else if (executor.TryReserveExternalSend(chat.Id) is not { } reservation)
                    {
                        error = $"Chat {Quote(chat.Title)} is no longer ready to start a message. Check its status.";
                    }
                    else
                    {
                        runTask = StartRun(executor, reservation, chat, message, author, modelOverride, effortOverride, runOptions,
                            shouldWait, priorMessageIds,
                            () =>
                            {
                                Volatile.Write(ref turnStarted, true);
                                if (onTurnStarted is null)
                                    return;

                                // Raised inside the chat's own turn start, which a follower that fails must never break.
                                try
                                {
                                    onTurnStarted(chat.Id, chat.Title);
                                }
                                catch (Exception ex)
                                {
                                    Trace.TraceWarning("[Chat orchestration] Following {0} failed: {1}", chat.Id, ex);
                                }
                            },
                            () => accepted.TrySetResult());
                    }
                }
                finally
                {
                    if (runTask is null)
                        _sessionStore.Release(executor);
                }
            }
            catch (Exception ex)
            {
                error = $"Failed to start chat {Quote(chat.Title)}: {ex.Message}";
            }
            finally
            {
                _starting.Remove(chat.Id);
            }

            return true;
        }).ConfigureAwait(false);

        if (error is not null)
            return error;
        if (runTask is null)
            return $"Could not start chat {Quote(chat.Title)}.";

        RaiseChatsChanged();

        if (!shouldWait)
        {
            // A caller that follows the turn has to be there when it starts, so only the others can stop waiting for it.
            var stopWaiting = onTurnStarted is null ? cancellationToken : CancellationToken.None;
            try
            {
                await Task.WhenAny(accepted.Task, runTask).WaitAsync(stopWaiting).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return DescribeStoppedWaiting(chat);
            }

            if (!accepted.Task.IsCompleted && (await runTask.ConfigureAwait(false)).DispatchError is { } refusal)
                return $"Chat {Quote(chat.Title)} did not take the message: {refusal}";

            if (!Volatile.Read(ref turnStarted)
                || (runTask.IsCompletedSuccessfully && runTask.Result.Outcome.Kind == ExternalTurnOutcomeKind.Queued))
            {
                return $"Queued delivery to chat {Quote(chat.Title)} (id: {chat.Id}) behind active session work. "
                     + "Use manage_chats action=status with this id to track its progress.";
            }

            return $"Started delivery to chat {Quote(chat.Title)} (id: {chat.Id}) in the background. "
                 + "Use manage_chats action=status with this id to track its progress.";
        }

        var timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds ?? DefaultWaitSeconds, 5, MaxWaitSeconds));
        OrchestratedRunResult result;
        try
        {
            result = await runTask.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return $"Chat {Quote(chat.Title)} is still working after {timeout.TotalSeconds:0}s. "
                 + "It keeps running in the background — use manage_chats action=status with its id to check back.";
        }
        catch (OperationCanceledException)
        {
            return DescribeStoppedWaiting(chat);
        }
        catch (Exception ex)
        {
            return $"Chat {Quote(chat.Title)} finished with an error: {ex.Message}";
        }

        if (result.DispatchError is { } failure)
            return $"Chat {Quote(chat.Title)} did not complete the message: {failure}";

        return await InvokeUiAsync(() => DescribeReply(chat, result)).ConfigureAwait(false);
    }

    private static string DescribeStoppedWaiting(Chat chat)
        => $"Stopped waiting on chat {Quote(chat.Title)}; it continues running in the background.";

    // ── active chat controls ────────────────────────────────────────────────

    private Task<string> StopChatAsync(string? identifier, Guid? sourceChatId, CancellationToken cancellationToken) =>
        InvokeUiAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (chat, error) = ResolveChat(identifier);
            if (chat is null)
                return error!;
            if (chat.Id == sourceChatId)
                return "This action stops another chat, not the chat making the tool call.";
            if (_starting.Contains(chat.Id))
                return $"Chat {Quote(chat.Title)} is still opening to start a message. Retry stop once delivery starts.";

            var owner = FindOwner(chat.Id);
            if (owner is null)
                return $"Chat {Quote(chat.Title)} has no running work to stop.";

            var canceledStart = owner.CancelExternalSendReservation(chat.Id);
            if (!canceledStart && owner.IsExternalSendReserved(chat.Id))
                return $"Chat {Quote(chat.Title)} is preparing an edited message and cannot be stopped yet.";
            if (!owner.OwnsLiveChat(chat.Id))
            {
                return canceledStart
                    ? $"Canceled the pending message start in chat {Quote(chat.Title)}."
                    : $"Chat {Quote(chat.Title)} has no running work to stop.";
            }

            _sessionStore.Retain(owner);
            try
            {
                error = await owner.StopExternalChatAsync(chat).ConfigureAwait(true);
                owner.ApplyStopError(chat.Id, error);
                return error is not null
                    ? $"Could not stop chat {Quote(chat.Title)}: {error}"
                    : owner.KeepsDetachedCommands(chat.Id)
                        ? $"Stopped the reply in chat {Quote(chat.Title)}. Its detached commands keep running because Copilot can't stop them."
                        : $"Stopped the running work in chat {Quote(chat.Title)}.";
            }
            finally
            {
                _sessionStore.Release(owner);
            }
        });

    private Task<string> SteerChatAsync(
        string? identifier, string? message, string? model, string? reasoningEffort, Guid? sourceChatId,
        CancellationToken cancellationToken) =>
        InvokeUiAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(message))
                return "A message is required to steer a chat.";
            if (model is not null || reasoningEffort is not null)
                return "Steer uses the running turn's model and effort. Use send for a new turn with a different model or effort.";

            var (chat, error) = ResolveChat(identifier);
            if (chat is null)
                return error!;
            if (chat.Id == sourceChatId)
                return "This action steers another chat, not the chat making the tool call.";
            if (chat.IsPaused)
                return $"Chat {Quote(chat.Title)} is paused and cannot be steered.";
            if (chat.IsAwaitingInput || chat.IsAwaitingApproval)
                return $"Chat {Quote(chat.Title)} is waiting for input. Use status to inspect what it needs; steering does not answer it.";
            if (FindOwner(chat.Id) is not { } owner || !owner.IsAssistantBusy(chat.Id))
                return $"Chat {Quote(chat.Title)} has no active reply to steer. Use send to start a new turn.";

            _sessionStore.Retain(owner);
            try
            {
                var result = await owner.SteerManagedMessageAsync(chat, message.Trim(), BuildAuthor(sourceChatId))
                    .ConfigureAwait(true);
                return result switch
                {
                    ChatViewModel.SteerResult.Submitted => $"Submitted steering to the active reply in chat {Quote(chat.Title)}. It has not been confirmed consumed yet.",
                    ChatViewModel.SteerResult.Queued => $"Chat {Quote(chat.Title)} could not accept an immediate steer. The message is queued for delivery; do not resend it.",
                    ChatViewModel.SteerResult.Failed => $"Steering failed in chat {Quote(chat.Title)}. The attempt is marked not delivered in its transcript.",
                    _ => $"Chat {Quote(chat.Title)} did not accept the steering message."
                };
            }
            finally
            {
                _sessionStore.Release(owner);
            }
        });

    private Task<string> AnswerQuestionAsync(
        string? identifier, string? questionId, string? answer, string[]? choices, Guid? sourceChatId,
        CancellationToken cancellationToken) =>
        InvokeUiAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (chat, error) = ResolveChat(identifier);
            if (chat is null)
                return error!;
            if (chat.Id == sourceChatId)
                return "This action only answers pending questions in another chat.";
            if (string.IsNullOrWhiteSpace(questionId))
                return "Provide questionId from status. This action only answers a live question, not a form or approval.";
            if (chat.IsPaused)
                return $"Chat {Quote(chat.Title)} is paused and cannot accept an answer.";

            var id = questionId.Trim();
            if (FindOwner(chat.Id) is not { } owner
                || owner.GetPendingBlockingQuestions(chat).FirstOrDefault(candidate => candidate.QuestionId == id) is not { } question)
                return $"No live question with that id is waiting in chat {Quote(chat.Title)}. Use status for its current requests.";

            var options = ReadQuestionOptions(question);
            var text = answer?.Trim();
            var selected = choices?.Distinct(StringComparer.Ordinal).ToArray() ?? [];
            if (string.IsNullOrEmpty(text) && selected.Length == 0)
                return "Provide an answer or choices.";
            if (selected.Any(choice => !options.Contains(choice, StringComparer.Ordinal)))
                return "Each choice must match an option shown by status.";
            if (!string.IsNullOrEmpty(text) && question.QuestionAllowFreeText == false)
            {
                if (!options.Contains(text, StringComparer.Ordinal))
                    return "This question requires an exact listed choice and does not allow free text.";
                selected = [.. selected.Append(text).Distinct(StringComparer.Ordinal)];
                text = null;
            }
            if (selected.Length + (string.IsNullOrEmpty(text) ? 0 : 1) > 1 && question.QuestionAllowMultiSelect != true)
                return "This question accepts only one answer.";

            var submitted = string.IsNullOrEmpty(text) ? selected : selected.Append(text);
            return owner.TrySubmitManagedAnswer(chat.Id, id, string.Join(", ", submitted), BuildAuthor(sourceChatId))
                ? $"Answered question {id} in chat {Quote(chat.Title)}."
                : $"That question is no longer waiting in chat {Quote(chat.Title)}. Use status to refresh.";
        });

    private static IReadOnlyList<string> ReadQuestionOptions(ChatMessage question) =>
        string.IsNullOrEmpty(question.QuestionOptions)
            ? []
            : JsonSerializer.Deserialize(question.QuestionOptions, AppDataJsonContext.Default.ListString) ?? [];

    private ChatViewModel? FindOwner(Guid chatId) =>
        _registry.TryGetLiveOwner(chatId, out var owner) ? owner
            : _runs.TryGetValue(chatId, out var run) ? run.Executor
            : _registry.TryGetOwner(chatId, out owner) ? owner : null;

    // ── status ──────────────────────────────────────────────────────────────

    private async Task<string> GetStatusAsync(string? identifier, int? maxMessages, CancellationToken cancellationToken)
    {
        var window = Math.Clamp(maxMessages ?? DefaultStatusMessages, 1, MaxStatusMessages);

        var snap = await InvokeUiAsync(() =>
        {
            var resolution = ResolveChat(identifier);
            if (resolution.Chat is null)
                return (Snapshot: (StatusSnapshot?)null, Error: resolution.Error);

            var chat = resolution.Chat;
            var questions = FindOwner(chat.Id)?.GetPendingBlockingQuestions(chat)
                .Select(question => new PendingQuestion(
                    question.QuestionId!, question.QuestionText ?? "", ReadQuestionOptions(question),
                    question.QuestionAllowFreeText != false, question.QuestionAllowMultiSelect == true))
                .ToArray() ?? [];
            return (Snapshot: new StatusSnapshot(
                    chat,
                    DescribeLiveState(chat),
                    DescribeMeta(chat),
                    questions),
                Error: (string?)null);
        }).ConfigureAwait(false);

        if (snap.Snapshot is null)
            return snap.Error!;

        var status = snap.Snapshot;
        // The newest messages and the chat's counts are enough; its history stays in storage.
        var recent = (await _dataStore.ReadRecentChatMessagesAsync(status.Chat, StatusRecentMessages, cancellationToken: cancellationToken)
            .ConfigureAwait(false)).ToList();
        var roles = await _dataStore.CountChatRolesAsync(status.Chat, cancellationToken).ConfigureAwait(false);
        var lastError = recent.LastOrDefault(m => m.Role == "error")
            ?? await _dataStore.ReadLastChatMessageAsync(status.Chat, "error", cancellationToken: cancellationToken).ConfigureAwait(false);
        var lastAssistant = recent.LastOrDefault(m => m.Role == "assistant" && !string.IsNullOrWhiteSpace(m.Content))
            ?? await _dataStore.ReadLastChatMessageAsync(status.Chat, "assistant", withText: true, cancellationToken).ConfigureAwait(false);

        return FormatStatus(status, recent, roles, lastError, lastAssistant, window);
    }

    private const int StatusRecentMessages = 400;

    private static string FormatStatus(
        StatusSnapshot status,
        List<ChatMessage> recent,
        IReadOnlyDictionary<string, (int Count, int WithText)> roles,
        ChatMessage? lastError,
        ChatMessage? lastAssistant,
        int window)
    {
        var chat = status.Chat;
        var builder = new StringBuilder();
        builder.Append("Chat ").Append(Quote(chat.Title)).Append(" (id: ").Append(chat.Id).Append(")\n");
        builder.Append(status.Meta).Append('\n');
        builder.Append("State: ").Append(status.LiveState).Append('\n');
        if (status.Questions.Count > 0)
        {
            builder.AppendLine("\nBlocking questions (use action=answer with identifier and questionId):");
            foreach (var question in status.Questions)
            {
                builder.Append("  • questionId: ").Append(question.Id).Append(" — ").AppendLine(question.Text);
                if (question.Options.Count > 0)
                    builder.Append("    Choices: ").AppendLine(string.Join(", ", question.Options.Select(Quote)));
                builder.Append("    ").Append(question.AllowMultiple ? "Multiple choices allowed. " : "")
                    .AppendLine(question.AllowFreeText ? "Free text allowed." : "Exact choices only.");
            }
        }

        var total = roles.Values.Sum(static value => value.Count);
        var userCount = roles.TryGetValue("user", out var users) ? users.Count : 0;
        var assistantCount = roles.TryGetValue("assistant", out var assistants) ? assistants.WithText : 0;
        var errorCount = roles.TryGetValue("error", out var errors) ? errors.Count : 0;
        builder.Append($"Messages: {total} ({userCount} from senders, {assistantCount} from Lumi");
        if (errorCount > 0)
            builder.Append($", {errorCount} error(s)");
        builder.Append(")\n");

        if (lastError is not null)
            builder.Append("Last error: ").Append(Truncate(Collapse(lastError.Content), SnippetChars)).Append('\n');

        if (lastAssistant is not null)
        {
            builder.Append("\nLatest Lumi reply:\n");
            builder.Append(Truncate(lastAssistant.Content.Trim(), SnippetChars * 2));
            builder.Append('\n');
        }
        else
        {
            builder.Append("\nLumi has not produced a text reply in this chat yet.\n");
        }

        var recentTools = recent
            .Where(m => m.Role == "tool" && !string.IsNullOrWhiteSpace(m.ToolName))
            .TakeLast(5)
            .Select(m => $"{ToolDisplayHelper.GetToolGlyph(m.ToolName!)} {m.ToolName}{(string.IsNullOrWhiteSpace(m.ToolStatus) ? "" : $" ({m.ToolStatus})")}")
            .ToList();
        if (recentTools.Count > 0)
        {
            builder.Append("\nRecent tool activity:\n");
            foreach (var tool in recentTools)
                builder.Append("  • ").Append(tool).Append('\n');
        }

        builder.Append("\nUse read_chat with this id for the transcript. Use send to start a new turn, not to answer a blocking question.");
        return builder.ToString();
    }

    // ── run plumbing ──────────────────────────────────────────────────────────

    private Task<OrchestratedRunResult> StartRun(ChatViewModel executor, ChatViewModel.ExternalSendReservation reservation, Chat chat,
        string message, string author, string? modelOverride, string? effortOverride, ChatRunOptions runOptions,
        bool waitForCompletion, IReadOnlySet<Guid> priorMessageIds, Action? onTurnStarted, Action? onAccepted)
    {
        // RunCoreAsync yields (await Task.Yield()) before running any of its body, guaranteeing this _runs
        // insertion happens-before the run's finally can remove it — even when the send fails synchronously.
        // Without that ordering a synchronously-completing run would remove-then-insert, leaking a permanent
        // _runs entry that wedges the chat into a false "busy" state until the app restarts.
        var projectId = chat.ProjectId;
        var projectDirectory = _dataStore.Data.Projects.FirstOrDefault(project => project.Id == projectId)?.WorkingDirectory;
        var task = RunCoreAsync(executor, reservation, chat, message, author, modelOverride, effortOverride,
            runOptions, waitForCompletion, projectId, projectDirectory, priorMessageIds, onTurnStarted, onAccepted, _lifetimeCts.Token);
        _submitting[chat.Id] = 0;
        _runs[chat.Id] = new OrchestrationRun(_now(), executor, task);
        return task;
    }

    private async Task<OrchestratedRunResult> RunCoreAsync(
        ChatViewModel executor,
        ChatViewModel.ExternalSendReservation reservation,
        Chat chat,
        string message,
        string author,
        string? modelOverride,
        string? effortOverride,
        ChatRunOptions runOptions,
        bool waitForCompletion,
        Guid? projectId,
        string? projectDirectory,
        IReadOnlySet<Guid> priorMessageIds,
        Action? onTurnStarted,
        Action? onAccepted,
        CancellationToken token)
    {
        // Yield before touching anything so StartRun records this run in _runs before the finally below can
        // run. This keeps _runs insertion strictly happen-before removal even when the send completes
        // synchronously (e.g. SendExternalMessageAsync throwing at its own busy-guard returns an already-
        // faulted task), which would otherwise remove-then-insert and leak a permanent _runs entry. The
        // continuation resumes on the captured UI SynchronizationContext.
        await Task.Yield();
        Guid? delegatedUserMessageId = null;
        IReadOnlyList<ChatMessage>? turnMessages = null;
        try
        {
            if (_sendOverride is { } send)
            {
                // The override stands in for the whole send, so the message has started its turn by the time it runs.
                onTurnStarted?.Invoke();
                onAccepted?.Invoke();
                await send(executor, chat, message, author, modelOverride, effortOverride, runOptions, token).ConfigureAwait(true);
                return new OrchestratedRunResult(
                    new ExternalTurnOutcome(ExternalTurnOutcomeKind.Completed),
                    PriorMessageIds: priorMessageIds);
            }

            if (!waitForCompletion)
            {
                var turnStarted = false;
                await executor.SendExternalMessageAsync(
                    chat,
                    message,
                    author,
                    token,
                    modelOverride,
                    effortOverride,
                    onAccepted: onAccepted,
                    reservationToken: reservation.Token,
                    reservedProjectId: projectId,
                    reservedProjectDirectory: projectDirectory,
                    runOptions: runOptions,
                    onTurnStarted: () =>
                    {
                        Volatile.Write(ref turnStarted, true);
                        onTurnStarted?.Invoke();
                    },
                    onMessageAppended: msg => delegatedUserMessageId = msg.Id).ConfigureAwait(true);
                return new OrchestratedRunResult(
                    new ExternalTurnOutcome(turnStarted
                        ? ExternalTurnOutcomeKind.Completed
                        : ExternalTurnOutcomeKind.Queued),
                    DelegatedUserMessageId: delegatedUserMessageId,
                    PriorMessageIds: priorMessageIds);
            }

            var outcome = await WaitForExternalTurnCompletionAsync(
                chat,
                executor.ChatEvents,
                isStillBusy: () => executor.IsAssistantBusy(chat.Id),
                dispatchAsync: markTurnStarted => executor.SendExternalMessageAsync(
                    chat,
                    message,
                    author,
                    token,
                    modelOverride,
                    effortOverride,
                    onAccepted: onAccepted,
                    reservationToken: reservation.Token,
                    reservedProjectId: projectId,
                    reservedProjectDirectory: projectDirectory,
                    runOptions: runOptions,
                    onTurnStarted: () =>
                    {
                        markTurnStarted();
                        onTurnStarted?.Invoke();
                    },
                    onMessageAppended: msg => delegatedUserMessageId = msg.Id),
                token,
                executorState: executor,
                isSwitchingModel: () => executor.IsSwitchingModelForChat(chat.Id),
                subscribeModelSwitchChanged: handler =>
                {
                    executor.ModelSwitchStateChanged += handler;
                    return () => executor.ModelSwitchStateChanged -= handler;
                },
                onDispatched: () => _submitting.TryRemove(chat.Id, out _),
                isStopping: () => executor.IsStoppingChat(chat.Id),
                wasStopRequested: () => executor.WasStopRequested(chat.Id),
                onReplyEnded: kind =>
                {
                    turnMessages = GetTurnMessages(chat, delegatedUserMessageId, priorMessageIds);
                    // A pause or a stop can end the wait before the text it cut short joins the chat's messages.
                    if (kind == ExternalTurnOutcomeKind.Interrupted
                        && executor.GetStreamingAssistantMessage(chat.Id) is { } partial
                        && !turnMessages.Contains(partial))
                    {
                        turnMessages = [.. turnMessages, partial];
                    }
                }).ConfigureAwait(true);
            return new OrchestratedRunResult(
                outcome,
                DelegatedUserMessageId: delegatedUserMessageId,
                PriorMessageIds: priorMessageIds,
                TurnMessages: turnMessages);
        }
        catch (OperationCanceledException)
        {
            return new OrchestratedRunResult(
                new ExternalTurnOutcome(ExternalTurnOutcomeKind.Interrupted, "The message was canceled."),
                DispatchError: "The message was canceled.",
                DelegatedUserMessageId: delegatedUserMessageId,
                PriorMessageIds: priorMessageIds);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("[Chat orchestration] Send failed for {0}: {1}", chat.Id, ex);
            return new OrchestratedRunResult(
                new ExternalTurnOutcome(ExternalTurnOutcomeKind.Failed, ex.Message),
                DispatchError: ex.Message,
                DelegatedUserMessageId: delegatedUserMessageId,
                PriorMessageIds: priorMessageIds);
        }
        finally
        {
            _submitting.TryRemove(chat.Id, out _);
            reservation.Dispose();
            _sessionStore.Release(executor);
            _runs.TryRemove(chat.Id, out _);
            RaiseChatsChanged();
        }
    }

    internal enum ExternalTurnOutcomeKind
    {
        Completed,
        Queued,
        Interrupted,
        Failed
    }

    internal readonly record struct ExternalTurnOutcome(
        ExternalTurnOutcomeKind Kind,
        string? Detail = null);

    internal static bool IsTerminalTurnLifecycleEvent(string eventType)
        => string.Equals(eventType, ChatLifecycleEventTypes.Idle, StringComparison.Ordinal)
           || string.Equals(eventType, ChatLifecycleEventTypes.Error, StringComparison.Ordinal)
           || string.Equals(eventType, ChatLifecycleEventTypes.Aborted, StringComparison.Ordinal);

    /// <summary>
    /// Dispatches an external turn and waits until its assistant reply finishes (e.g. <c>assistant.idle</c>),
    /// fails, is interrupted/aborted/paused, or queues behind active session work — without waiting for
    /// detached background shells or subagents to end the whole session. Keeps orchestration runs,
    /// <c>wait=true</c>, and follow-up <c>manage_chats</c> sends aligned with reply completion while leaving
    /// the job-facing session <c>idle</c> signal unchanged.
    /// </summary>
    internal static async Task<ExternalTurnOutcome> WaitForExternalTurnCompletionAsync(
        Chat chat,
        ChatEventHub chatEvents,
        Func<bool> isStillBusy,
        Func<Action, Task> dispatchAsync,
        CancellationToken token,
        INotifyPropertyChanged? executorState = null,
        Func<bool>? isSwitchingModel = null,
        Func<Action<Guid>, Action>? subscribeModelSwitchChanged = null,
        Action? onDispatched = null,
        Func<bool>? isStopping = null,
        Func<bool>? wasStopRequested = null,
        Action<ExternalTurnOutcomeKind>? onReplyEnded = null)
    {
        var turnStarted = false;
        var dispatchFinished = false;
        var waitEnded = false;
        var pendingFallbackCheck = 0;
        var turnCompleted = new TaskCompletionSource<ExternalTurnOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);

        void Complete(ExternalTurnOutcome outcome)
        {
            if (turnCompleted.Task.IsCompleted)
                return;

            // A message queued behind the reply starts the next turn right after this. A failed turn starts none, and
            // its error card is still to come.
            if (outcome.Kind != ExternalTurnOutcomeKind.Failed)
                onReplyEnded?.Invoke(outcome.Kind);
            turnCompleted.TrySetResult(outcome);
        }

        bool IsSettledWithoutLifecycleEvent()
            => !chat.IsRunning
               && !chat.IsPausePending
               && !isStillBusy()
               && !(isStopping?.Invoke() ?? false)
               && !(isSwitchingModel?.Invoke() ?? false);

        ExternalTurnOutcome ClassifySettledOutcome()
        {
            if (chat.IsPaused)
                return new ExternalTurnOutcome(ExternalTurnOutcomeKind.Interrupted, Loc.Get("Chat_Paused"));
            if (wasStopRequested?.Invoke() ?? false)
                return new ExternalTurnOutcome(ExternalTurnOutcomeKind.Interrupted, Loc.Status_RunStopped);

            // A reply that completes says so through ReplyFinished or idle. Without either, the turn was cut
            // short, for example by a reconnect, and what it wrote so far isn't the whole answer.
            return new ExternalTurnOutcome(ExternalTurnOutcomeKind.Interrupted);
        }

        void TryCompleteIfSettled()
        {
            if (!Volatile.Read(ref waitEnded)
                && Volatile.Read(ref dispatchFinished)
                && Volatile.Read(ref turnStarted)
                && !turnCompleted.Task.IsCompleted
                && IsSettledWithoutLifecycleEvent())
            {
                Complete(ClassifySettledOutcome());
            }
        }

        void ScheduleSettledFallbackCheck()
        {
            if (Volatile.Read(ref waitEnded)
                || !Volatile.Read(ref dispatchFinished)
                || !Volatile.Read(ref turnStarted)
                || turnCompleted.Task.IsCompleted
                || !IsSettledWithoutLifecycleEvent())
            {
                return;
            }

            if (SynchronizationContext.Current is AvaloniaSynchronizationContext
                || (Avalonia.Application.Current is not null && Dispatcher.UIThread.CheckAccess()))
            {
                // Defer past the current UI-thread callback so synchronous MarkRuntimeTerminal() calls
                // inside AbortEvent / SessionErrorEvent / CompleteAssistantResponse let the explicit
                // ReplyFinished or lifecycle event classify the outcome before fallback settlement runs.
                if (Interlocked.Exchange(ref pendingFallbackCheck, 1) == 0)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        Interlocked.Exchange(ref pendingFallbackCheck, 0);
                        TryCompleteIfSettled();
                    }, DispatcherPriority.Normal);
                }
            }
            else
            {
                TryCompleteIfSettled();
            }
        }

        void OnReplyFinished(Guid chatId, ChatReplyCompletionKind kind, string? detail)
        {
            if (chatId != chat.Id
                || !Volatile.Read(ref turnStarted)
                || (isSwitchingModel?.Invoke() ?? false)
                || chat.IsPausePending)
            {
                return;
            }

            Complete(new ExternalTurnOutcome(
                kind == ChatReplyCompletionKind.Interrupted
                    ? ExternalTurnOutcomeKind.Interrupted
                    : ExternalTurnOutcomeKind.Completed,
                detail));
        }

        void OnLifecycleEvent(ChatLifecycleEvent evt)
        {
            if (evt.ChatId != chat.Id || !Volatile.Read(ref turnStarted))
                return;

            if (string.Equals(evt.EventType, ChatLifecycleEventTypes.Aborted, StringComparison.Ordinal))
            {
                if (isSwitchingModel?.Invoke() ?? false)
                    return;

                Complete(new ExternalTurnOutcome(ExternalTurnOutcomeKind.Interrupted, evt.Detail));
            }
            else if (string.Equals(evt.EventType, ChatLifecycleEventTypes.Error, StringComparison.Ordinal))
            {
                Complete(new ExternalTurnOutcome(ExternalTurnOutcomeKind.Failed, evt.Detail));
            }
            else if (string.Equals(evt.EventType, ChatLifecycleEventTypes.Idle, StringComparison.Ordinal))
            {
                if ((isSwitchingModel?.Invoke() ?? false) || chat.IsPausePending)
                    return;

                var outcomeKind = chat.IsPaused || (wasStopRequested?.Invoke() ?? false)
                    ? ExternalTurnOutcomeKind.Interrupted
                    : ExternalTurnOutcomeKind.Completed;
                Complete(new ExternalTurnOutcome(outcomeKind, evt.Detail));
            }
        }

        void OnChatPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.PropertyName)
                || e.PropertyName is nameof(Chat.IsRunning)
                    or nameof(Chat.IsPaused)
                    or nameof(Chat.IsPausePending))
            {
                ScheduleSettledFallbackCheck();
            }
        }

        void OnExecutorPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.PropertyName)
                || e.PropertyName is nameof(ChatViewModel.IsBusy)
                    or nameof(ChatViewModel.IsStreaming)
                    // Raised when a pause or a stop has finished, after the chat's own state last changed.
                    or nameof(ChatViewModel.IsSessionActive))
            {
                ScheduleSettledFallbackCheck();
            }
        }

        void OnModelSwitchStateChanged(Guid changedChatId)
        {
            if (changedChatId == chat.Id)
                ScheduleSettledFallbackCheck();
        }

        chatEvents.ReplyFinished += OnReplyFinished;
        chatEvents.EventPublished += OnLifecycleEvent;
        chat.PropertyChanged += OnChatPropertyChanged;
        if (executorState is not null)
            executorState.PropertyChanged += OnExecutorPropertyChanged;
        var unsubscribeModelSwitch = subscribeModelSwitchChanged?.Invoke(OnModelSwitchStateChanged);
        try
        {
            await dispatchAsync(() => Volatile.Write(ref turnStarted, true)).ConfigureAwait(true);
            Volatile.Write(ref dispatchFinished, true);
            onDispatched?.Invoke();

            if (!Volatile.Read(ref turnStarted))
                return new ExternalTurnOutcome(ExternalTurnOutcomeKind.Queued);

            TryCompleteIfSettled();
            return await turnCompleted.Task.WaitAsync(token).ConfigureAwait(true);
        }
        finally
        {
            Volatile.Write(ref waitEnded, true);
            chatEvents.ReplyFinished -= OnReplyFinished;
            chatEvents.EventPublished -= OnLifecycleEvent;
            chat.PropertyChanged -= OnChatPropertyChanged;
            if (executorState is not null)
                executorState.PropertyChanged -= OnExecutorPropertyChanged;
            unsubscribeModelSwitch?.Invoke();
        }
    }

    private async Task<ChatViewModel> ResolveExecutorAsync(Chat chat)
    {
        if (_registry.TryGetLiveOwner(chat.Id, out var live))
        {
            _sessionStore.Retain(live);
            return live;
        }

        if (_registry.TryGetOwner(chat.Id, out var visible))
        {
            _sessionStore.Retain(visible);
            return visible;
        }

        return await _sessionStore.AcquireChatAsync(chat).ConfigureAwait(true);
    }

    private bool IsBusy(Guid chatId)
        => _starting.Contains(chatId) || _runs.ContainsKey(chatId)
           || ((_registry.TryGetLiveOwner(chatId, out var owner) || _registry.TryGetOwner(chatId, out owner))
               && owner.IsChatBusyForSend(chatId));

    /// <summary>Completes when no orchestrated run is in flight. Intended for graceful shutdown and for
    /// tests that need to drain background runs deterministically; await it on the UI thread.</summary>
    internal Task WaitForRunsAsync()
        => Task.WhenAll(_runs.Values.Select(r => r.Task).ToArray());

    private string BuildAuthor(Guid? sourceChatId)
    {
        var source = sourceChatId is { } id ? _dataStore.Data.Chats.FirstOrDefault(c => c.Id == id) : null;
        return RemoteChatSender.AuthorFor(source?.Title);
    }

    private static IReadOnlyList<ChatMessage> GetTurnMessages(
        Chat chat, Guid? delegatedUserMessageId, IReadOnlySet<Guid>? priorMessageIds)
    {
        if (delegatedUserMessageId is { } delegatedId)
        {
            for (var i = chat.Messages.Count - 1; i >= 0; i--)
            {
                if (chat.Messages[i].Id != delegatedId)
                    continue;

                var scoped = new List<ChatMessage>();
                for (var j = i + 1; j < chat.Messages.Count; j++)
                {
                    var candidate = chat.Messages[j];
                    if (candidate.Role == "user" && candidate.SteerDelivery == MessageSteerState.None)
                        break;
                    scoped.Add(candidate);
                }

                return scoped;
            }

            // Never fall back to earlier transcript history when the delegated message itself is absent.
            return [];
        }

        if (priorMessageIds is { } priorIds)
            return chat.Messages.Where(m => !priorIds.Contains(m.Id)).ToList();

        return [];
    }

    internal static string DescribeReply(
        Chat chat,
        ExternalTurnOutcome outcome,
        Guid? delegatedUserMessageId,
        IReadOnlySet<Guid>? priorMessageIds = null)
        => DescribeReply(chat, new OrchestratedRunResult(outcome, DelegatedUserMessageId: delegatedUserMessageId, PriorMessageIds: priorMessageIds));

    private static string DescribeReply(Chat chat, OrchestratedRunResult result)
    {
        var scoped = result.TurnMessages ?? GetTurnMessages(chat, result.DelegatedUserMessageId, result.PriorMessageIds);
        var replyIndex = -1;
        var errorIndex = -1;
        for (var i = scoped.Count - 1; i >= 0; i--)
        {
            var message = scoped[i];
            if (replyIndex < 0 && message.Role == "assistant" && !string.IsNullOrWhiteSpace(message.Content))
                replyIndex = i;
            if (errorIndex < 0 && message.Role == "error" && !string.IsNullOrWhiteSpace(message.Content))
                errorIndex = i;
            if (replyIndex >= 0 && errorIndex >= 0)
                break;
        }

        var reply = replyIndex >= 0 ? scoped[replyIndex] : null;
        var error = errorIndex >= 0 ? scoped[errorIndex] : null;
        var builder = new StringBuilder();

        switch (result.Outcome.Kind)
        {
            case ExternalTurnOutcomeKind.Queued:
                builder.Append("Chat ").Append(Quote(chat.Title)).Append(" (id: ").Append(chat.Id)
                    .Append(") queued this message behind active session work and did not start a turn for it yet. ")
                    .Append("Use manage_chats action=status with this id to track its progress.");
                return builder.ToString();

            case ExternalTurnOutcomeKind.Interrupted:
                builder.Append("Chat ").Append(Quote(chat.Title)).Append(" (id: ").Append(chat.Id).Append(") was interrupted before completing this turn");
                if (!string.IsNullOrWhiteSpace(result.Outcome.Detail))
                    builder.Append(" (").Append(Truncate(Collapse(result.Outcome.Detail), SnippetChars)).Append(')');
                builder.Append(".\n");
                if (error is not null && errorIndex > replyIndex)
                {
                    builder.Append("Error recorded:\n").Append(Truncate(Collapse(error.Content), SnippetChars));
                }
                else if (reply is not null)
                {
                    builder.Append("Partial reply before interruption:\n").Append(Truncate(reply.Content.Trim(), SnippetChars * 3));
                }
                else
                {
                    builder.Append("It produced no new reply before being interrupted — use manage_chats action=status for details.");
                }
                return builder.ToString();

            case ExternalTurnOutcomeKind.Failed:
                builder.Append("Chat ").Append(Quote(chat.Title)).Append(" (id: ").Append(chat.Id).Append(") ended this turn with an error.\n");
                if (error is not null)
                {
                    builder.Append("Error recorded:\n").Append(Truncate(Collapse(error.Content), SnippetChars));
                }
                else if (!string.IsNullOrWhiteSpace(result.Outcome.Detail))
                {
                    builder.Append("Error details:\n").Append(Truncate(Collapse(result.Outcome.Detail), SnippetChars));
                }
                else if (reply is not null)
                {
                    builder.Append("Partial reply before failure:\n").Append(Truncate(reply.Content.Trim(), SnippetChars * 3));
                }
                else
                {
                    builder.Append("No new reply was produced — use manage_chats action=status for details.");
                }
                return builder.ToString();

            default:
                builder.Append("Chat ").Append(Quote(chat.Title)).Append(" (id: ").Append(chat.Id).Append(") finished this turn.\n");
                if (error is not null && (reply is null || errorIndex > replyIndex))
                {
                    builder.Append("It ended with an error:\n").Append(Truncate(Collapse(error.Content), SnippetChars));
                    return builder.ToString();
                }

                if (reply is not null)
                    builder.Append("Lumi replied:\n").Append(Truncate(reply.Content.Trim(), SnippetChars * 3));
                else
                    builder.Append("It produced no text reply — use manage_chats action=status for details.");
                return builder.ToString();
        }
    }

    // ── resolution helpers (call on UI thread) ────────────────────────────────

    private (Chat? Chat, string? Error) ResolveChat(string? identifier)
    {
        var normalized = (identifier ?? "").Trim();
        if (normalized.Length == 0)
            return (null, "A chat id or exact title is required.");

        if (Guid.TryParse(normalized, out var id))
        {
            var byId = _dataStore.Data.Chats.FirstOrDefault(c => c.Id == id);
            return byId is null ? (null, $"No chat found with id {normalized}.") : (byId, null);
        }

        var matches = _dataStore.Data.Chats
            .Where(c => string.Equals(c.Title, normalized, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return matches.Count switch
        {
            0 => (null, $"No chat matches \"{normalized}\". Use manage_chats action=list to see chat ids."),
            1 => (matches[0], null),
            _ => (null, $"Multiple chats are titled \"{normalized}\". Use a chat id instead (manage_chats action=list).")
        };
    }

    private Project? ResolveProject(string? identifier)
        => ResolveByIdOrName(_dataStore.Data.Projects, identifier, p => p.Id, p => p.Name);

    private LumiAgent? ResolveAgent(string? identifier)
        => ResolveByIdOrName(_dataStore.Data.Agents, identifier, a => a.Id, a => a.Name);

    private ChatTag? ResolveTag(string? identifier)
        => ResolveByIdOrName(_dataStore.Data.ChatTags, identifier, tag => tag.Id, tag => tag.Name);

    private Skill? ResolveSkill(string? identifier)
        => ResolveByIdOrName(_dataStore.Data.Skills, identifier, s => s.Id, s => s.Name);

    private static T? ResolveByIdOrName<T>(
        IEnumerable<T> items,
        string? identifier,
        Func<T, Guid> getId,
        Func<T, string> getName) where T : class
    {
        var normalized = (identifier ?? "").Trim();
        if (normalized.Length == 0)
            return null;

        if (Guid.TryParse(normalized, out var id))
            return items.FirstOrDefault(item => getId(item) == id);

        return items.FirstOrDefault(item => string.Equals(getName(item), normalized, StringComparison.OrdinalIgnoreCase));
    }

    private string GetProjectName(Guid? projectId)
        => projectId is { } id
            ? _dataStore.Data.Projects.FirstOrDefault(p => p.Id == id)?.Name ?? "?"
            : "";

    private string GetAgentName(Guid? agentId)
        => agentId is { } id
            ? _dataStore.Data.Agents.FirstOrDefault(a => a.Id == id)?.Name ?? "?"
            : "";

    private string GetTagName(Guid? tagId)
        => tagId is { } id
            ? _dataStore.Data.ChatTags.FirstOrDefault(tag => tag.Id == id)?.Name ?? "?"
            : "";

    // ── formatting helpers (call on UI thread for chat access) ────────────────

    private string DescribeMeta(Chat chat)
    {
        var parts = new List<string>();
        if (chat.IsPinned)
            parts.Add("pinned");
        if (chat.ParentChatId is { } parentId)
        {
            parts.Add($"sub-chat of {Quote(_dataStore.FindChat(parentId)?.Title ?? "?")} (parent: {parentId})");
        }
        else
        {
            var subChatCount = _dataStore.GetSubChats(chat.Id).Count;
            if (subChatCount > 0)
                parts.Add(subChatCount == 1 ? "1 sub-chat" : $"{subChatCount} sub-chats");
        }
        if (chat.TagId is not null)
            parts.Add($"tag: {GetTagName(chat.TagId)}");
        if (chat.ProjectId is not null)
            parts.Add($"project: {GetProjectName(chat.ProjectId)}");
        if (chat.AgentId is not null)
            parts.Add($"Lumi: {GetAgentName(chat.AgentId)}");
        parts.Add($"updated {DescribeRelative(chat.UpdatedAt)}");
        return string.Join(" · ", parts);
    }

    private void AppendAvailableTags(StringBuilder builder)
    {
        var tags = _dataStore.Data.ChatTags
            .OrderBy(tag => tag.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        builder.Append("\n\nAvailable tags");
        if (tags.Length == 0)
        {
            builder.Append(": none. Use action=create_tag to create a tag.");
            return;
        }

        builder.Append(" (usable with action=edit):\n");
        foreach (var tag in tags)
            builder.Append("  • ").Append(Quote(tag.Name)).Append(" — id: ").Append(tag.Id).Append(", color: ").Append(tag.Color).Append('\n');
    }

    private string DescribeLiveState(Chat chat)
    {
        if (chat.IsAwaitingApproval)
            return "waiting for user approval";
        if (chat.IsAwaitingInput)
            return "waiting for input";
        if (chat.IsPaused)
            return "paused";
        var running = chat.IsRunning || IsBusy(chat.Id);
        if (running)
        {
            if (_runs.TryGetValue(chat.Id, out var run))
                return $"running (started by you {DescribeRelative(run.StartedAt)})";
            return "running";
        }

        if (chat.HasBackgroundActivity)
            return chat.HasUnreadMessages ? "ready · background activity · unread reply waiting" : "ready · background activity";
        return chat.HasUnreadMessages ? "idle · unread reply waiting" : "idle";
    }

    private string DescribeRelative(DateTimeOffset when)
    {
        var delta = _now() - when;
        if (delta < TimeSpan.Zero)
            delta = TimeSpan.Zero;
        if (delta.TotalSeconds < 45)
            return "just now";
        if (delta.TotalMinutes < 60)
            return $"{(int)Math.Round(delta.TotalMinutes)}m ago";
        if (delta.TotalHours < 24)
            return $"{(int)Math.Round(delta.TotalHours)}h ago";
        if (delta.TotalDays < 7)
            return $"{(int)Math.Round(delta.TotalDays)}d ago";
        return when.ToLocalTime().ToString("MMM d", CultureInfo.InvariantCulture);
    }

    private void RaiseChatsChanged()
    {
        var handler = ChatsChanged;
        if (handler is null)
            return;

        if (Dispatcher.UIThread.CheckAccess())
            handler();
        else
            Dispatcher.UIThread.Post(handler);
    }

    private static async Task<T> InvokeUiAsync<T>(Func<T> action)
    {
        if (Dispatcher.UIThread.CheckAccess())
            return action();
        return await Dispatcher.UIThread.InvokeAsync(action);
    }

    private static async Task<T> InvokeUiAsync<T>(Func<Task<T>> action)
    {
        if (Dispatcher.UIThread.CheckAccess())
            return await action().ConfigureAwait(true);
        return await Dispatcher.UIThread.InvokeAsync(action);
    }

    private static string NormalizeAction(string? action)
        => (action ?? "").Trim().ToLowerInvariant();

    private static string Quote(string text) => $"\"{text}\"";

    private static string Collapse(string text)
        => string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Truncate(string text, int max)
    {
        text ??= "";
        if (text.Length <= max)
            return text;
        return text[..Math.Max(0, max - 1)].TrimEnd() + "…";
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;
        _isDisposed = true;

        try { _lifetimeCts.Cancel(); }
        catch (ObjectDisposedException) { }
        _lifetimeCts.Dispose();
        _submitting.Clear();
        _runs.Clear();
    }

    private sealed record OrchestratedRunResult(
        ExternalTurnOutcome Outcome,
        string? DispatchError = null,
        Guid? DelegatedUserMessageId = null,
        IReadOnlySet<Guid>? PriorMessageIds = null,
        IReadOnlyList<ChatMessage>? TurnMessages = null);

    private sealed record OrchestrationRun(DateTimeOffset StartedAt, ChatViewModel Executor, Task<OrchestratedRunResult> Task);

    private sealed record PendingQuestion(string Id, string Text, IReadOnlyList<string> Options, bool AllowFreeText, bool AllowMultiple);

    private sealed record StatusSnapshot(
        Chat Chat,
        string LiveState,
        string Meta,
        IReadOnlyList<PendingQuestion> Questions);
}
