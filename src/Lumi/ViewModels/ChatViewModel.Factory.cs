using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Microsoft.Copilot;
using Microsoft.Extensions.AI;

using ChatMessage = Lumi.Models.ChatMessage;

namespace Lumi.ViewModels;

/// <summary>
/// A chat's part in a Factory. Its manager and its workers are ordinary chats; this adds what a team needs: their tools,
/// who a message is from, and the worker updates its manager settles without interrupting the user.
/// </summary>
public partial class ChatViewModel
{
    /// <summary>The Factories a chat can manage or work in; null on standalone surfaces, such as in unit tests.</summary>
    internal FactoryService? FactoryService { get; init; }

    /// <summary>The Factory the open chat takes part in, for its page and the header; null in any other chat.</summary>
    [ObservableProperty]
    private FactoryViewModel? _factory;

    // One for every builder of this chat's transcript, so an opened row stays open across them.
    private WorkerUpdatesReader? _workerUpdates;

    private bool CanStartFactory => FactoryService is not null && !IsEditingMessage
        && (CurrentChat is null || CurrentChat is { ParentChatId: null, IsCompanion: false, LocalApiKeyId: null } chat
            && !_dataStore.IsFactoryManager(chat));

    // Pause on a manager holds the whole team, including a worker whose first model the user picks.
    private bool RequiresTeamPause(Chat? chat, ChatRunOptions options) =>
        options == ChatRunOptions.Factory || chat is not null && _dataStore.IsFactoryWorker(chat);

    private void StartFactory(Chat chat, string goal)
    {
        _dataStore.SetFactory(chat, new FactoryState(goal));
        // A team is one row in the chat list until the user opens it.
        chat.IsSubChatsFolded = true;
        _dataStore.MarkChatChanged(chat);
        OnFactoryRoleChanged(chat);
    }

    /// <summary>A chat that starts managing a Factory, or leaves one, has other tools and instructions from its next turn on.</summary>
    internal void OnFactoryRoleChanged(Chat chat)
    {
        if (CurrentChat?.Id == chat.Id)
        {
            RefreshFactory();
            RefreshComposerRunOptions();
            OnPropertyChanged(nameof(AgentNotice));
        }
        else if (CachedSession(chat.Id) is null)
            return;

        InvalidateSessionConfiguration(chat);
    }

    private void RefreshFactory() => Factory = _isDisposed ? null : FactoryService?.PageFor(CurrentChat);

    partial void OnFactoryChanged(FactoryViewModel? oldValue, FactoryViewModel? newValue)
    {
        if (oldValue is not null)
            oldValue.PropertyChanged -= OnFactoryPropertyChanged;
        if (newValue is not null)
            newValue.PropertyChanged += OnFactoryPropertyChanged;
        NotifyContinuationStatusChanged();
    }

    private void OnFactoryPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(FactoryViewModel.NeedsResume) or nameof(FactoryViewModel.IsPaused))
            NotifyContinuationStatusChanged();
    }

    private void NotifyContinuationStatusChanged()
    {
        OnPropertyChanged(nameof(ShowContinuationStatus));
        OnPropertyChanged(nameof(PauseStatusTitle));
        OnPropertyChanged(nameof(PauseStatusDescription));
    }

    /// <summary>Opens the chat behind a row of the page. The one the page is beside is open already.</summary>
    [RelayCommand(CanExecute = nameof(CanOpenFactoryChat))]
    private void OpenFactoryChat(Guid id) => OpenChatRequested?.Invoke(id);

    private bool CanOpenFactoryChat(Guid id) => id != CurrentChat?.Id;

    // A worker that was idle when the team paused can acquire a draft later. Keep it in the durable
    // paused queue even if a local Resume or Cancel posted a drain before the manager resumed.
    private bool HoldForTeamPause(Chat chat)
    {
        if (FactoryService?.IsWorkerOnHold(chat) != true)
            return false;
        if (!chat.IsPaused)
            SetChatPaused(chat, true);
        return true;
    }

    // Preparing a new worker's checkout can outlast a Pause. Hold its assignment like any other paused send.
    private bool HoldPausedAssignment(Chat chat, ChatMessage message)
    {
        if (FactoryService?.ShouldHoldAssignment(chat, message) != true)
            return false;

        SetChatPaused(chat, true);
        EnterTranscript(chat, message);
        QueueBusySendPrompt(chat.Id, message.Content, message);
        return true;
    }

    /// <summary>
    /// What workers write to their manager waits for a fresh turn, which shows as a worker update
    /// (<see cref="JobRunVisibility"/>) rather than as a message.
    /// </summary>
    private void MarkWorkerUpdate(Chat chat, ChatMessage message)
    {
        if (!_dataStore.IsFactoryManager(chat) || FactoryService?.SenderOf(chat, message) is null)
            return;

        message.JobRun = NewWorkerUpdate(chat);
        message.RequiresFreshTurn = true;
    }

    private static JobRunRecord NewWorkerUpdate(Chat manager) =>
        new() { JobId = manager.Id, Delivery = JobRunRecord.WorkerUpdate, AwaitingSubmission = true };

    /// <summary>
    /// The batch a send couldn't submit goes back to the queue for an explicit Resume. Other messages may have
    /// entered the transcript since the batch was taken, so use the wake itself.
    /// </summary>
    private bool RequeueUnsentUpdate(Chat chat, ChatMessage? unsent)
    {
        if (unsent?.JobRun is not { IsWorkerUpdate: true, AwaitingSubmission: true } run
            || HasUnfinishedSession(chat) || !chat.Messages.Contains(unsent))
            return false;

        RemoveQueuedBusySend(chat.Id, unsent);
        if (run.AdditionalReports is { } reports)
            chat.WaitingSends.InsertRange(0, reports);
        unsent.JobRun = NewWorkerUpdate(chat);
        chat.WaitingSends.Insert(0, unsent);
        SaveWaitingSends(chat);
        Factory?.RefreshTeam();
        return true;
    }

    private const string FactoryCommand = "/factory";

    private static bool IsFactoryCommand(string? text)
    {
        var draft = text.AsSpan().TrimStart();
        return draft.StartsWith(FactoryCommand, StringComparison.OrdinalIgnoreCase)
            && (draft.Length == FactoryCommand.Length || char.IsWhiteSpace(draft[FactoryCommand.Length]));
    }

    partial void OnPromptTextChanged(string? oldValue, string? newValue)
    {
        if (IsFactoryCommand(oldValue) != IsFactoryCommand(newValue))
            OnPropertyChanged(nameof(AgentNotice));
    }

    private ChatRunOptions RequestedDraftOptions =>
        !IsEditingMessage && IsFactoryCommand(PromptText) ? ChatRunOptions.Factory : DraftRunOptions;

    private bool TryTakeFactoryCommand()
    {
        if (PromptText is not { } draft || !IsFactoryCommand(draft))
            return true;

        // A draft drops strategies its runtime can't use. Never turn an explicit command into a normal send.
        if (RuntimeBlockReason(CurrentChat, SelectedModel, ChatRunOptions.Factory) is { } reason)
        {
            StatusText = reason;
            return false;
        }
        SetDraftRunOptions(ChatRunOptions.Factory);
        PromptText = draft.TrimStart()[FactoryCommand.Length..].TrimStart();
        return true;
    }

    /// <summary>What the team queued for a chat whose work is cancelled no longer applies.</summary>
    private void DropTeamMessages(Chat chat)
    {
        chat.WaitingSends.RemoveAll(static message => message.JobRun is not null);
        if (!_queuedBusySendPrompts.TryGetValue(chat.Id, out var held))
            return;

        foreach (var message in held.Where(message => FactoryService?.SenderOf(chat, message) is not null).ToArray())
        {
            held.Remove(message);
            MarkQueuedBusySendFailed(message);
        }
        if (held.Count == 0)
            _queuedBusySendPrompts.Remove(chat.Id);
    }

    /// <summary>Whether another chat of its Factory, and not the user, asked for the chat's latest reply.</summary>
    private bool AnswersTeam(Chat chat)
        => _dataStore.FactoryManagerId(chat) is not null
           && chat.Messages.FindLast(static message => message.Role == "user") is { } request
           && (request.JobRun is { IsWorkerUpdate: true } || FactoryService?.SenderOf(chat, request) is not null);

    /// <summary>One model turn, with each worker's words attributed separately from the user's.</summary>
    private string ComposeChatPrompt(Chat chat, string prompt, ChatMessage? message)
    {
        var text = ComposeModelPrompt(prompt, message);
        if (message?.JobRun is not { IsWorkerUpdate: true } run)
            return NameTeamSender(chat, message) + text;

        var first = FactorySkills.WorkerUpdate + NameTeamSender(chat, message) + text;
        return run.AdditionalReports is not { } reports ? first
            : first + "\n\n" + string.Join("\n\n", reports.Select(report => NameTeamSender(chat, report) + report.Content));
    }

    private string NameTeamSender(Chat chat, ChatMessage? message)
    {
        if (_dataStore.FactoryManagerId(chat) is null || RemoteChatSender.TitleOf(message?.Author) is not { } title)
            return "";

        // The role of a queued report survives its worker being renamed or leaving the team.
        var isUpdate = message?.JobRun is { IsWorkerUpdate: true };
        var sender = FactoryService?.SenderOf(chat, message) is { } member
            ? $"{(_dataStore.IsFactoryManager(member) ? "manager" : "worker")} \"{member.Title}\" ({member.Id})"
            : $"{(isUpdate ? "worker" : "chat")} \"{title}\"";
        return $"[From the {sender}, not the user]\n";
    }

    // ── Tools ──

    internal void AddFactoryWorkerHook(Chat chat, SessionHooks hooks)
    {
        if (FactoryService is not { } factory || !_dataStore.IsFactoryWorker(chat))
            return;

        var id = chat.Id;
        var post = hooks.OnPostToolUse!;
        hooks.OnPostToolUse = async (input, invocation) =>
        {
            var output = await post(input, invocation).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(input.AgentId) || !string.IsNullOrEmpty(input.ParentAgentId)
                || factory.TakeAssignmentChanges(id) is not { } change)
                return output;

            output ??= new PostToolUseHookOutput();
            output.AdditionalContext = output.AdditionalContext is { Length: > 0 } existing
                ? existing + "\n\n" + change : change;
            return output;
        };
    }

    /// <summary>A Factory's team keeps its tools whatever its agents may use, and its manage_chats is about the team.</summary>
    private void AddFactoryTools(Guid chatId, List<AIFunction> tools)
    {
        if (_dataStore.FindChat(chatId) is not { } chat || _dataStore.FactoryManagerId(chat) is null || FactoryService is not { } factory)
            return;

        tools.RemoveAll(static tool => tool.Name == "manage_chats");
        var team = new FactoryTools(factory, chat);
        tools.AddRange(_dataStore.IsFactoryManager(chat) ? team.ForManager() : team.ForWorker());
    }
}
