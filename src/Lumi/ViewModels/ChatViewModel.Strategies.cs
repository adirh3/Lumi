using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Microsoft.Copilot;
using Microsoft.Extensions.AI;
using ChatMessage = Lumi.Models.ChatMessage;

namespace Lumi.ViewModels;

/// <summary>Where a person's Pause, Resume and Cancel commands go when they control more than a single session.</summary>
internal interface IChatPauseTarget : INotifyPropertyChanged
{
    bool NeedsResume { get; }
    string InterruptedTitle { get; }
    string InterruptedDescription { get; }
    Task<string?> SetPausedAsync(bool paused);
    Task<string?> CancelPausedAsync();
}

/// <summary>Applies an optional chat configuration to the existing session, composer and workspace.</summary>
public partial class ChatViewModel
{
    internal ChatStrategies? Strategies { get; init; }

    [ObservableProperty] private ChatWorkspacePage? _strategyPage;
    private IChatPauseTarget? _pauseTarget;

    partial void OnStrategyPageChanged(ChatWorkspacePage? value) => Workspace.StrategyPage = value;

    private ChatConfiguration? ConfigurationFor(Chat? chat) => Strategies?.Configuration(chat);

    private string? ActivationError(ChatStrategyDefinition strategy) => ActivationError(strategy, CurrentChat);

    private string? ActivationError(ChatStrategyDefinition strategy, Chat? chat) =>
        Strategies is null || IsEditingMessage && chat == CurrentChat || Strategies.For(chat) is { } active && active != strategy
            ? Loc.Get("AgentRuntime_Incompatible")
        : Strategies[strategy].StartError(chat);

    internal List<string>? AvailableStrategies(Chat chat)
    {
        List<string>? available = null;
        foreach (var strategy in ChatStrategies.Definitions)
            if (ActivationError(strategy, chat) is null)
                (available ??= []).Add(strategy.Id);
        return available;
    }

    internal string? StrategyStartError(Chat chat, ChatRunOptions options, string? model) =>
        ChatStrategies.FromOption(options) is { } strategy
            ? ActivationError(strategy, chat) ?? RuntimeBlockReason(chat, model ?? ResolveSelectedModelForChat(chat), options)
            : null;

    internal void OnChatConfigurationChanged(Chat chat)
    {
        if (CurrentChat?.Id == chat.Id)
        {
            RefreshChatConfiguration();
            RefreshComposerRunOptions();
            OnPropertyChanged(nameof(AgentNotice));
        }
        else if (CachedSession(chat.Id) is null)
            return;

        InvalidateSessionConfiguration(chat);
    }

    private void RefreshChatConfiguration()
    {
        var configuration = _isDisposed ? null : ConfigurationFor(CurrentChat);
        StrategyPage = configuration?.Workspace?.Invoke();
        if (_pauseTarget is not null)
            _pauseTarget.PropertyChanged -= OnPauseTargetChanged;
        _pauseTarget = configuration?.PauseTarget;
        if (_pauseTarget is not null)
            _pauseTarget.PropertyChanged += OnPauseTargetChanged;
        NotifyContinuationStatusChanged();
    }

    private void OnPauseTargetChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IChatPauseTarget.NeedsResume))
            NotifyContinuationStatusChanged();
    }

    private void NotifyContinuationStatusChanged()
    {
        OnPropertyChanged(nameof(ShowContinuationStatus));
        OnPropertyChanged(nameof(PauseStatusTitle));
        OnPropertyChanged(nameof(PauseStatusDescription));
    }

    [RelayCommand(CanExecute = nameof(CanOpenLinkedChat))]
    private void OpenLinkedChat(Guid id) => OpenChatRequested?.Invoke(id);

    private bool CanOpenLinkedChat(Guid id) => id != CurrentChat?.Id;

    private static ChatStrategyDefinition? StrategyCommand(string? text)
    {
        var draft = text.AsSpan().TrimStart();
        if (draft.IsEmpty || draft[0] != '/')
            return null;
        foreach (var strategy in ChatStrategies.Definitions)
        {
            var command = strategy.Command;
            if (draft.StartsWith(command, StringComparison.OrdinalIgnoreCase)
                && (draft.Length == command.Length || char.IsWhiteSpace(draft[command.Length])))
                return strategy;
        }
        return null;
    }

    partial void OnPromptTextChanged(string? oldValue, string? newValue)
    {
        if (StrategyCommand(oldValue) != StrategyCommand(newValue))
            OnPropertyChanged(nameof(AgentNotice));
    }

    private ChatRunOptions RequestedDraftOptions =>
        !IsEditingMessage && StrategyCommand(PromptText) is { } strategy ? strategy.Activation : DraftRunOptions;

    private bool TryTakeStrategyCommand()
    {
        if (PromptText is not { } draft || StrategyCommand(draft) is not { } strategy)
            return true;

        // Do not strip an explicit command until we know its strategy can take the draft.
        if ((RuntimeBlockReason(CurrentChat, SelectedModel, strategy.Activation) ?? ActivationError(strategy)) is { } reason)
        {
            StatusText = reason;
            return false;
        }
        SetDraftRunOptions(strategy.Activation);
        PromptText = draft.TrimStart()[strategy.Command.Length..].TrimStart();
        return true;
    }

    private string ComposeChatPrompt(Chat chat, string prompt, ChatMessage? message)
    {
        var text = ComposeModelPrompt(prompt, message);
        if (message?.Activity is { } activity)
        {
            var kind = ChatStrategies.Activity(activity.Kind)
                ?? throw new InvalidOperationException($"Unknown chat activity '{activity.Kind}'.");
            return kind.FormatPrompt(_dataStore, chat, message, text);
        }
        return message is null ? text : ConfigurationFor(chat)?.FormatPrompt?.Invoke(message, text) ?? text;
    }

    internal void AddTurnContextHook(Chat chat, SessionHooks hooks)
    {
        if (ConfigurationFor(chat)?.NextToolContext is not { } next)
            return;

        var post = hooks.OnPostToolUse!;
        hooks.OnPostToolUse = async (input, invocation) =>
        {
            var output = await post(input, invocation).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(input.AgentId) || !string.IsNullOrEmpty(input.ParentAgentId)
                || next() is not { Length: > 0 } change)
                return output;

            output ??= new PostToolUseHookOutput();
            output.AdditionalContext = output.AdditionalContext is { Length: > 0 } existing
                ? existing + "\n\n" + change : change;
            return output;
        };
    }

    private void AddConfiguredTools(Guid chatId, List<AIFunction> tools)
    {
        if (ConfigurationFor(_dataStore.FindChat(chatId))?.Tools is not { } create)
            return;

        foreach (var tool in create())
        {
            tools.RemoveAll(existing => existing.Name == tool.Name);
            tools.Add(tool);
        }
    }
}
