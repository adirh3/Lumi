using System.Runtime.CompilerServices;
using Lumi.Models;
using Lumi.Services.LocalApi;
using Lumi.Services.Permissions;
using Lumi.ViewModels;

namespace Lumi.Services;

public sealed partial class ChatOrchestrationService
{
    internal Func<Chat, Task<bool>>? DeleteLocalChat { get; set; }

    // These operations run on the UI thread like manage_chats, but return typed results and
    // never resolve an arbitrary desktop chat by title or fall back to the displayed chat.
    private Chat ResolveLocalSession(LocalApiKey key, LocalChatRequest request)
    {
        var project = CheckWorkspace(key, request);
        if (request.SessionId is { } id)
        {
            var existing = RequireLocalSession(key, id);
            if (request.Cwd is not null && !SandboxPolicy.SamePath(request.Cwd, existing.LocalApiWorkingDirectory ?? LocalDirectory(key)))
                throw new LocalApiException(403, "workspace_changed", "Resume the session in its original folder.");
            if (request.Agent is not null)
                throw new LocalApiException(400, "invalid_agent", "Choose an agent when creating the session.");
            LocalConnector.Validate(request, ResolveAgent(existing.AgentId?.ToString()));
            return existing;
        }

        var agent = ResolveAgent(request.Agent);
        if (request.Agent is not null && agent is null)
            throw new LocalApiException(400, "invalid_agent", "Unknown Lumi agent.");
        LocalConnector.Validate(request, agent);
        var settings = _dataStore.Data.Settings;
        var startsOnAgent = settings.DefaultAgentModel is { } picked
            && ChatViewModel.CanServePrograms(_sessionStore.AgentRuntimes.ForModel(picked).Capabilities, project?.Id);
        return new Chat
        {
            LocalApiKeyId = key.Id,
            LocalApiWorkingDirectory = project is null && request.Cwd is { } cwd ? Path.GetFullPath(cwd) : null,
            ProjectId = project?.Id,
            AgentId = agent?.Id,
            ApprovalMode = ApprovalMode.AskFirst,
            HasExplicitMcpServerSelection = true,
            LastModelUsed = startsOnAgent ? settings.DefaultAgentModel : settings.PreferredModel,
            LastReasoningEffortUsed = startsOnAgent ? null : settings.ReasoningEffort,
            LastContextWindowTierUsed = startsOnAgent ? null : settings.ContextWindowTier
        };
    }

    internal async Task<Chat> OpenLocalSessionAsync(
        LocalApiKey key, LocalChatRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var chat = ResolveLocalSession(key, request);
        if (request.ConfigOptions is { Length: > 0 } changes)
            await ApplyLocalOptionsAsync(chat, changes, initial: true, cancellationToken);
        if (request.SessionId is null)
        {
            _dataStore.Data.Chats.Add(chat);
            _dataStore.MarkChatChanged(chat);
            // Only an explicit session setup needs a durable empty row when auto-save is off.
            if (request.Message is null || _dataStore.Data.Settings.AutoSaveChats)
                await _dataStore.SaveChatAsync(chat, cancellationToken);
            RaiseChatsChanged();
        }
        return chat;
    }

    private string LocalDirectory(LocalApiKey key) =>
        ChatViewModel.ResolveEffectiveWorkingDirectory(_dataStore, key.ProjectId, null);

    private static bool OwnsSession(LocalApiKey key, Chat chat) =>
        chat.LocalApiKeyId == key.Id && chat.ProjectId == key.ProjectId && chat.WorktreePath is null
        && !chat.IsCompanion && !chat.IsSubChat;

    private Chat RequireLocalSession(LocalApiKey key, Guid id) =>
        _dataStore.FindChat(id) is { } chat && OwnsSession(key, chat) ? chat
            : throw new LocalApiException(404, "session_not_found", "No such session for this key.");

    internal LocalSessionResult ListLocalSessions(LocalApiKey key, string? cwd, string? cursor)
    {
        CheckWorkspace(key, new());
        if (cwd is not null && (!Path.IsPathFullyQualified(cwd) || cwd.Contains('\0')))
            throw new LocalApiException(400, "invalid_cwd", "Use an absolute working directory.");

        var defaultDirectory = LocalDirectory(key);
        string DirectoryOf(Chat chat) => chat.LocalApiWorkingDirectory ?? defaultDirectory;
        bool Matches(Chat chat) => OwnsSession(key, chat) && (cwd is null || SandboxPolicy.SamePath(cwd, DirectoryOf(chat)));
        var sessions = _dataStore.Data.Chats.Where(Matches);
        if (cursor is not null)
        {
            if (!Guid.TryParseExact(cursor, "N", out var id) || _dataStore.FindChat(id) is not { } anchor || !Matches(anchor))
                throw new LocalApiException(400, "invalid_cursor", "Start listing sessions again.");
            sessions = sessions.Where(chat => chat.UpdatedAt < anchor.UpdatedAt
                || chat.UpdatedAt == anchor.UpdatedAt && chat.Id.CompareTo(id) < 0);
        }

        const int pageSize = 50;
        var page = sessions.OrderByDescending(chat => chat.UpdatedAt).ThenByDescending(chat => chat.Id)
            .Take(pageSize + 1).ToList();
        return new(Sessions: [.. page.Take(pageSize).Select(chat =>
                new LocalSessionInfo(chat.Id, DirectoryOf(chat), chat.Title, chat.UpdatedAt.ToUniversalTime()))],
            NextCursor: page.Count > pageSize ? page[pageSize - 1].Id.ToString("N") : null);
    }

    internal async Task<LocalSessionResult> SetLocalTitleAsync(LocalApiKey key, Guid id, string? title, CancellationToken ct)
    {
        CheckWorkspace(key, new());
        var chat = RequireLocalSession(key, id);
        if (string.IsNullOrWhiteSpace(title))
            throw new LocalApiException(400, "invalid_title", "Enter a non-empty title.");
        chat.Title = title.Trim();
        _dataStore.MarkChatChanged(chat);
        await _dataStore.SaveAsync(ct);
        RaiseChatsChanged();
        return new(Title: chat.Title);
    }

    private LocalSessionOptions OptionsFor(Chat chat) =>
        new(chat, FindOwner(chat.Id) ?? _sessionStore.SnapshotSurfaces().FirstOrDefault(), _sessionStore.AgentRuntimes);

    internal LocalConfigOption[] GetLocalOptions(LocalApiKey key, Guid? id, string? cwd)
    {
        if (cwd is null)
            throw new LocalApiException(400, "invalid_cwd", "Supply the session's working directory.");
        // Resolving a new chat's defaults does not register, start or save the chat.
        return OptionsFor(ResolveLocalSession(key, new(SessionId: id, Cwd: cwd))).Describe();
    }

    internal async Task<LocalConfigOption[]> ConfigureLocalSessionAsync(
        LocalApiKey key, Guid id, LocalConfigChange change, CancellationToken ct)
    {
        CheckWorkspace(key, new());
        var chat = RequireLocalSession(key, id);
        await ApplyLocalOptionsAsync(chat, [change], initial: false, ct);
        return OptionsFor(chat).Describe();
    }

    private async Task ApplyLocalOptionsAsync(Chat chat, LocalConfigChange[] changes, bool initial, CancellationToken ct)
    {
        var options = OptionsFor(chat);
        options.Select(changes, initial);
        if (!options.Apply(out var modelChanged) || _dataStore.FindChat(chat.Id) is null)
            return;
        _dataStore.MarkChatChanged(chat);
        if (modelChanged && FindOwner(chat.Id) is { } owner)
            await owner.ApplyLocalModelAsync(chat);
        await _dataStore.SaveAsync(ct);
        RaiseChatsChanged();
    }

    internal async IAsyncEnumerable<LocalChatUpdate> ReplayLocalSessionAsync(LocalApiKey key, Chat chat,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var pages = await InvokeUiAsync(() => _dataStore.ReadConversationPages(chat, ct));
        ChatRunRecord? run = null;
        await foreach (var page in pages.ConfigureAwait(false))
        {
            // The grant can be revoked or the chat moved while storage or a slow reader has us waiting.
            await InvokeUiAsync(() =>
            {
                CheckWorkspace(key, new());
                return RequireLocalSession(key, chat.Id);
            });
            foreach (var message in page)
            {
                ct.ThrowIfCancellationRequested();
                if (message.ParentToolCallId is not null)
                    continue;
                if (message.Role == "user")
                    run = message.Run;
                if (message.IsPendingPausedSend || ChatRunVisibility.IsHidden(run, message))
                    continue;
                if (message.Role is "user" or "assistant" && message.Content.Length > 0)
                    yield return new(message.Role == "user" ? "user" : "text", chat.Id, Text: message.Content, MessageId: message.Id);
                else if (message is { Role: "tool", ToolCallId.Length: > 0, ToolName.Length: > 0 })
                    yield return new("tool", chat.Id, ToolCallId: message.ToolCallId, Name: message.ToolName,
                        Status: message.ToolStatus switch { "Completed" => "completed", "InProgress" => "in_progress", _ => "failed" });
            }
        }
    }

    internal Task CloseLocalSessionAsync(LocalApiKey key, Guid id, CancellationToken ct)
    {
        CheckWorkspace(key, new());
        if (_dataStore.FindChat(id) is not { } chat || !OwnsSession(key, chat))
            return Task.CompletedTask;
        return FindOwner(id)?.CloseLocalSessionAsync(chat, ct) ?? Task.CompletedTask;
    }

    internal async Task DeleteLocalSessionAsync(LocalApiKey key, Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CheckWorkspace(key, new());
        // ACP deletion is idempotent. A chat outside this grant is indistinguishable from a missing one.
        if (_dataStore.FindChat(id) is not { } chat || !OwnsSession(key, chat))
            return;

        if (chat.IsPaused || chat.IsRunning || chat.IsSessionActive || _sessionStore.IsStarting(chat)
            || IsBusy(id) || _registry.TryGetLiveOwner(id, out _))
            throw LocalChatTurn.Busy();

        // The desktop delete also removes sub-chats and jobs. A grant only covers the named chat.
        if (_dataStore.GetSubChats(id).Count > 0
            || _dataStore.SnapshotBackgroundJobs().Any(job => job.ChatId == id || job.SourceChatId == id))
            throw new LocalApiException(409, "session_linked", "This chat has sub-chats or linked jobs. Delete it in Lumi.");

        if (DeleteLocalChat is not { } delete)
            throw new LocalApiException(503, "unavailable", "Lumi Desktop isn't ready to delete chats.");
        if (!await delete(chat))
            throw LocalChatTurn.Busy();
        RaiseChatsChanged();
    }

    private Project? CheckWorkspace(LocalApiKey key, LocalChatRequest request)
    {
        if (!_sessionStore.ProgrammaticAccess.IsActive(key))
            throw new LocalApiException(401, "unauthorized", "This key is no longer active.");

        var project = _dataStore.Data.Projects.Find(p => p.Id == key.ProjectId);
        if (key.ProjectId is not null && (project is null || !Directory.Exists(project.WorkingDirectory)
            || !SandboxPolicy.SamePath(project.WorkingDirectory, key.WorkingDirectory)))
            throw new LocalApiException(403, "workspace_changed", "The authorized project folder changed. Create a new key in Lumi.");

        if (request.Project is not null && (project is null || ResolveProject(request.Project) != project))
            throw new LocalApiException(403, "project_not_allowed", "This key does not grant access to that project.");
        if (request.Cwd is { } cwd && (!Path.IsPathFullyQualified(cwd)
            || project is not null && !SandboxPolicy.SamePath(cwd, project.WorkingDirectory)
            || OperatingSystem.IsWindows() && cwd[0] is '\\' or '/'
            || !Directory.Exists(cwd)))
            throw new LocalApiException(403, "workspace_not_allowed", "Use a key for the exact project folder opened by the client.");
        return project;
    }

    internal async Task<LocalChatReply> RunLocalTurnAsync(LocalApiKey key, LocalChatRequest request, LocalChatTurn turn)
    {
        var chat = turn.Chat;
        void Validate()
        {
            turn.Token.ThrowIfCancellationRequested();
            CheckWorkspace(key, request);
            if (!OwnsSession(key, chat) || _dataStore.FindChat(chat.Id) != chat)
                throw new LocalApiException(404, "session_not_found", "This session is no longer available.");
        }

        Validate();
        if (IsBusy(chat.Id) || !_starting.Add(chat.Id))
            throw LocalChatTurn.Busy();
        ChatViewModel owner;
        try
        {
            owner = await ResolveExecutorAsync(chat);
        }
        finally
        {
            _starting.Remove(chat.Id);
        }

        try
        {
            return await owner.SendLocalTurnAsync(turn, request.Message!, Validate);
        }
        finally
        {
            _sessionStore.Release(owner);
            RaiseChatsChanged();
        }
    }
}
