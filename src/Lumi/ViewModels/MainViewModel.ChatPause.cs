using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;

namespace Lumi.ViewModels;

public partial class MainViewModel
{
    public int RunningChatCount { get; private set; }
    public int PausedChatCount { get; private set; }
    public bool CanPauseAllChats => RunningChatCount > 0;
    public bool CanResumeAllChats => PausedChatCount > 0;
    public bool HasChatActivity => CanPauseAllChats || CanResumeAllChats;
    public int ChatActivityCount => CanPauseAllChats ? RunningChatCount : PausedChatCount;
    public string ChatActivitySummary => Loc.Get("Chat_ActivitySummary", RunningChatCount, PausedChatCount);

    [ObservableProperty] private string? _bulkChatPauseError;

    /// <summary>True when <paramref name="chat"/> has at least one enabled background job attached to it.</summary>
    public bool CanPauseChatJobs(Chat? chat)
        => chat is not null
           && _dataStore.SnapshotBackgroundJobs().Any(job => job.ChatId == chat.Id && job.IsEnabled);

    /// <summary>True when <paramref name="chat"/> has at least one paused background job that can be resumed.</summary>
    public bool CanResumeChatJobs(Chat? chat)
    {
        if (chat is null || _dataStore.Data.Settings.MyLumi.IsAsleep(chat))
            return false;

        var allJobs = _dataStore.SnapshotBackgroundJobs();
        return allJobs.Any(job => job.ChatId == chat.Id && CanResumeJob(job, allJobs));
    }

    [RelayCommand]
    private void PauseChatJobs(Chat? chat) => SetChatJobsEnabled(chat, enabled: false);

    [RelayCommand]
    private void ResumeChatJobs(Chat? chat) => SetChatJobsEnabled(chat, enabled: true);

    private void SetChatJobsEnabled(Chat? chat, bool enabled)
    {
        var target = chat ?? ChatVM.CurrentChat;
        if (target is null)
            return;
        if (enabled && _dataStore.Data.Settings.MyLumi.IsAsleep(target))
            return;

        var allJobs = _dataStore.SnapshotBackgroundJobs();
        var now = DateTimeOffset.Now;
        var changed = false;
        var shouldRunImmediately = false;

        foreach (var job in allJobs)
        {
            lock (job.SyncRoot)
            {
                if (job.ChatId != target.Id)
                    continue;

                if (enabled)
                {
                    if (!CanResumeJob(job, allJobs))
                        continue;
                }
                else if (!job.IsEnabled)
                {
                    continue;
                }

                job.IsEnabled = enabled;
                job.NextRunAt = enabled ? BackgroundJobSchedule.ComputeNextRun(job, now, afterRun: false) : null;
                job.UpdatedAt = now;
                if (enabled && job.NextRunAt is not null && job.NextRunAt <= now)
                    shouldRunImmediately = true;
                job.MarkConfigurationChanged();
            }

            changed = true;
        }

        if (!changed)
            return;

        _dataStore.MarkBackgroundJobsChanged();
        _ = _dataStore.SaveAsync();
        _backgroundJobService.Reschedule();
        RefreshFeatureManagementUi(preserveJobsEditor: true);
        _backgroundJobService.NotifyJobsChanged();
        if (shouldRunImmediately)
            _ = _backgroundJobService.RunDueJobsNowAsync();
    }

    private bool CanResumeJob(BackgroundJob job, IReadOnlyList<BackgroundJob> allJobs)
    {
        if (job.IsEnabled)
            return false;

        // Completed one-shot scripts and completed temporary jobs finished on their own;
        // leave deliberate reruns to the per-job "Run now" action.
        if (job.IsScriptTriggered && job.RunCount > 0)
            return false;
        if (job.IsTemporary && job.LastRunStatus == BackgroundJobRunStatuses.Completed)
            return false;

        if (job.TriggerType == BackgroundJobTriggerTypes.ChatEvent)
        {
            if (job.SourceChatId is not { } sourceChatId
                || sourceChatId == job.ChatId
                || !_dataStore.Data.Chats.Any(candidate => candidate.Id == sourceChatId))
            {
                return false;
            }

            if (BackgroundJobSchedule.WouldCreateChatEventCycle(allJobs, sourceChatId, job.ChatId, excludedJobId: job.Id))
                return false;
        }

        if (job.IsBrowserScriptTriggered
            && (!NativeBrowserLogic.IsBrowserScriptAvailable
                || BrowserScriptProbe.ValidationKey(job.BrowserUrl, job.ScriptContent) is not null))
        {
            return false;
        }

        if (job.IsSourceTriggered && !_backgroundJobService.Sources.Catalog.Covers(job.Watch))
            return false;

        return true;
    }

    internal bool CanToggleChatPause(Chat? chat) =>
        (chat ?? ChatVM.CurrentChat) is { } target && (!target.IsPaused || ChatVM.CanResumeIndividually(target));

    [RelayCommand(CanExecute = nameof(CanToggleChatPause))]
    private async Task ToggleChatPause(Chat? chat)
    {
        if ((chat ?? ChatVM.CurrentChat) is { } target)
            await SetChatPausedAsync(target, !target.IsPaused);
    }

    internal Task<string?> SetChatPausedAsync(Chat chat, bool paused) => _chatSessionStore.SetChatPausedAsync(chat, paused);

    [RelayCommand(CanExecute = nameof(CanPauseAllChats))]
    private async Task PauseAllChats() => BulkChatPauseError = await SetAllChatsPausedAsync(paused: true);

    [RelayCommand(CanExecute = nameof(CanResumeAllChats))]
    private async Task ResumeAllChats() => BulkChatPauseError = await SetAllChatsPausedAsync(paused: false);

    internal async Task<string?> SetAllChatsPausedAsync(bool paused)
    {
        var targets = _dataStore.Data.Chats.Where(chat => paused ? chat.CanPause : chat.IsPaused && CanToggleChatPause(chat)).ToArray();
        var results = await Task.WhenAll(targets.Select(chat => _chatSessionStore.SetChatPausedAsync(chat, paused)));
        for (var i = 0; i < results.Length; i++)
            if (results[i] is { } error)
                return $"{targets[i].Title}: {error}";
        return null;
    }

    private void RefreshChatPauseCommands()
    {
        // Count the same chats the actions target, including background work outside the current filter.
        var running = 0;
        var paused = 0;
        foreach (var chat in _dataStore.Data.Chats)
        {
            if (chat.CanPause)
                running++;
            else if (chat.IsPaused)
                paused++;
        }
        if (RunningChatCount == running && PausedChatCount == paused)
            return;

        RunningChatCount = running;
        PausedChatCount = paused;
        OnPropertyChanged(nameof(RunningChatCount));
        OnPropertyChanged(nameof(PausedChatCount));
        OnPropertyChanged(nameof(CanPauseAllChats));
        OnPropertyChanged(nameof(CanResumeAllChats));
        OnPropertyChanged(nameof(HasChatActivity));
        OnPropertyChanged(nameof(ChatActivityCount));
        OnPropertyChanged(nameof(ChatActivitySummary));
        OnPropertyChanged(nameof(NotificationTooltipText));
        OnPropertyChanged(nameof(IsNotificationInboxEmpty));
        ToggleChatPauseCommand.NotifyCanExecuteChanged();
        PauseAllChatsCommand.NotifyCanExecuteChanged();
        ResumeAllChatsCommand.NotifyCanExecuteChanged();
    }
}
