using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;

namespace Lumi.ViewModels;

public partial class MainViewModel
{
    public bool CanPauseAllChats => _dataStore.Data.Chats.Any(
        chat => (chat.IsSessionActive || chat.IsRunning) && !chat.IsPaused);

    public bool CanResumeAllChats => _dataStore.Data.Chats.Any(chat => chat.IsPaused);

    public bool HasChatActivity => CanPauseAllChats || CanResumeAllChats;

    public string ChatActivitySummary => Loc.Get(
        "Chat_ActivitySummary",
        _dataStore.Data.Chats.Count(chat => (chat.IsSessionActive || chat.IsRunning) && !chat.IsPaused),
        _dataStore.Data.Chats.Count(chat => chat.IsPaused));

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

        return true;
    }

    [RelayCommand]
    private async Task ToggleChatPause(Chat? chat)
    {
        if ((chat ?? ChatVM.CurrentChat) is { } target)
            await _chatSessionStore.SetChatPausedAsync(target, !target.IsPaused);
    }

    [RelayCommand(CanExecute = nameof(CanPauseAllChats))]
    private async Task PauseAllChats()
    {
        await Task.WhenAll(_dataStore.Data.Chats
                     .Where(chat => (chat.IsSessionActive || chat.IsRunning) && !chat.IsPaused)
                     .ToArray()
                     .Select(chat => _chatSessionStore.SetChatPausedAsync(chat, paused: true)));
    }

    [RelayCommand(CanExecute = nameof(CanResumeAllChats))]
    private async Task ResumeAllChats()
    {
        await Task.WhenAll(_dataStore.Data.Chats.Where(chat => chat.IsPaused).ToArray()
            .Select(chat => _chatSessionStore.SetChatPausedAsync(chat, paused: false)));
    }

    private void RefreshChatPauseCommands()
    {
        OnPropertyChanged(nameof(CanPauseAllChats));
        OnPropertyChanged(nameof(CanResumeAllChats));
        OnPropertyChanged(nameof(HasChatActivity));
        OnPropertyChanged(nameof(ChatActivitySummary));
        PauseAllChatsCommand.NotifyCanExecuteChanged();
        ResumeAllChatsCommand.NotifyCanExecuteChanged();
    }
}
