using Lumi.Models;
using Lumi.Services.LocalApi;
using Lumi.Services.Permissions;
using Lumi.ViewModels;

namespace Lumi.Services;

public sealed partial class ChatOrchestrationService
{
    // These operations run on the UI thread like manage_chats, but return typed results and
    // never resolve an arbitrary desktop chat by title or fall back to the displayed chat.
    internal async Task<Chat> OpenLocalSessionAsync(
        LocalApiKey key, LocalChatRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var project = CheckWorkspace(key, request);
        if (request.SessionId is { } id)
        {
            var existing = _dataStore.FindChat(id);
            if (existing is null || !OwnsSession(key, existing))
                throw new LocalApiException(404, "session_not_found", "No such session for this key.");
            if (request.Cwd is not null && !SandboxPolicy.SamePath(request.Cwd, existing.LocalApiWorkingDirectory
                ?? ChatViewModel.ResolveEffectiveWorkingDirectory(_dataStore, key.ProjectId, null)))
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
        var chat = new Chat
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
        _dataStore.Data.Chats.Add(chat);
        _dataStore.MarkChatChanged(chat);
        await _dataStore.SaveChatAsync(chat, cancellationToken);
        RaiseChatsChanged();
        return chat;
    }

    private static bool OwnsSession(LocalApiKey key, Chat chat) =>
        chat.LocalApiKeyId == key.Id && chat.ProjectId == key.ProjectId && chat.WorktreePath is null
        && !chat.IsCompanion && !chat.IsSubChat;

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
