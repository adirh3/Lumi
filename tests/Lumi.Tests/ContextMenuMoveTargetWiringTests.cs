using System;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using Lumi.Views;
using Xunit;

namespace Lumi.Tests;

/// <summary>
/// Reproduces the per-row context-menu wiring and verifies that dynamic submenus remain cheap
/// placeholders until the menu opens, when the row's <see cref="Chat"/> is resolved from Tag.
/// </summary>
[Collection("Headless UI")]
public sealed class ContextMenuMoveTargetWiringTests
{
    [Fact]
    public async Task Opening_ResolvesRowChatFromTag_AndLazilyPopulatesSubmenus()
    {
        using var session = HeadlessTestSession.Start();

        bool openingFired = false;
        string dcTypeAtOpening = "(handler never ran)";
        int tagItemsBeforeOpen = -1;
        int moveItemsBeforeOpen = -1;
        int tagItemsAfterOpen = -1;
        int moveItemsAfterOpen = -1;

        await session.Dispatch(() =>
        {
            var chat = new Chat { Title = "Row chat", ProjectId = null };

            var placeholder = new MenuItem { IsVisible = false, IsEnabled = false };
            var tagMenu = new MenuItem { Name = "ChatTagMenu", Header = "Tag" };
            tagMenu.Items.Add(placeholder);
            var moveMenu = new MenuItem { Name = "MoveToProjectMenu", Header = "Move to Project" };
            moveMenu.Items.Add(new MenuItem { IsVisible = false, IsEnabled = false });
            var menu = new ContextMenu();
            menu.Items.Add(new MenuItem { Header = "Rename" });
            menu.Items.Add(tagMenu);
            menu.Items.Add(moveMenu);

            var panel = new Panel { Background = Avalonia.Media.Brushes.Transparent, ContextMenu = menu };

            // Production fix: stash the row's Chat on the menu's Tag when the row's DataContext is set,
            // because a ContextMenu does not inherit its owner's DataContext until it opens.
            panel.DataContextChanged += (_, _) => menu.Tag = panel.DataContext as Chat;
            panel.DataContext = chat;

            tagItemsBeforeOpen = tagMenu.Items.Count;
            moveItemsBeforeOpen = moveMenu.Items.Count;

            menu.Opening += (_, _) =>
            {
                openingFired = true;
                var resolved = menu.Tag as Chat ?? menu.DataContext as Chat;
                dcTypeAtOpening = resolved?.GetType().Name ?? "null";

                if (resolved is not null)
                {
                    tagMenu.Items.Clear();
                    tagMenu.Items.Add(new MenuItem { Header = "Work" });
                    moveMenu.Items.Clear();
                    moveMenu.Items.Add(new MenuItem { Header = "All projects" });
                }
            };

            var window = new Window { Width = 300, Height = 200, Content = panel };
            window.Show();

            Dispatcher.UIThread.RunJobs();

            // Drive the same path a real right-click takes: ContextRequested -> framework opens the menu.
            panel.RaiseEvent(new ContextRequestedEventArgs());
            Dispatcher.UIThread.RunJobs();

            tagItemsAfterOpen = tagMenu.Items.Count;
            moveItemsAfterOpen = moveMenu.Items.Count;

            window.Close();
        }, CancellationToken.None);

        Assert.True(openingFired, "ContextMenu.Opening should fire when the menu is requested.");
        Assert.Equal("Chat", dcTypeAtOpening); // Tag carries the row's Chat even though DataContext is null
        Assert.Equal(1, tagItemsBeforeOpen);
        Assert.Equal(1, moveItemsBeforeOpen);
        Assert.True(tagItemsAfterOpen > 0, $"Tag submenu should be populated on open (was {tagItemsAfterOpen}).");
        Assert.True(moveItemsAfterOpen > 0, $"Move submenu should be populated on open (was {moveItemsAfterOpen}).");
    }

    [Fact]
    public async Task ChatMenuJobItemsReflectAttachedJobStatesAndToggleJobs()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(() =>
        {
            Loc.Load("en");
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false,
                },
            };

            var emptyChat = new Chat { Title = "No jobs" };
            var targetChat = new Chat { Title = "With jobs" };
            var otherChat = new Chat { Title = "Other chat" };
            data.Chats.AddRange([emptyChat, targetChat, otherChat]);

            var enabledJob = new BackgroundJob
            {
                ChatId = targetChat.Id,
                Name = "Daily digest",
                TriggerType = BackgroundJobTriggerTypes.Time,
                ScheduleType = BackgroundJobScheduleTypes.Daily,
                DailyTime = "08:00",
                IsEnabled = true,
                NextRunAt = DateTimeOffset.Now.AddHours(3),
            };
            var pausedJob = new BackgroundJob
            {
                ChatId = targetChat.Id,
                Name = "Weekly recap",
                TriggerType = BackgroundJobTriggerTypes.Time,
                ScheduleType = BackgroundJobScheduleTypes.Weekly,
                DaysOfWeek = "Mon",
                DailyTime = "09:00",
                IsEnabled = false,
                NextRunAt = null,
            };
            var brokenChatEventJob = new BackgroundJob
            {
                ChatId = targetChat.Id,
                Name = "Orphan event watcher",
                TriggerType = BackgroundJobTriggerTypes.ChatEvent,
                SourceChatId = Guid.NewGuid(), // source chat no longer exists
                IsEnabled = false,
            };
            var completedScriptJob = new BackgroundJob
            {
                ChatId = targetChat.Id,
                Name = "Finished wake script",
                TriggerType = BackgroundJobTriggerTypes.Script,
                ScriptContent = "Write-Output 'done'",
                IsEnabled = false,
                IsTemporary = true,
                RunCount = 1,
                LastRunStatus = BackgroundJobRunStatuses.Completed,
            };
            var completedTemporaryJob = new BackgroundJob
            {
                ChatId = targetChat.Id,
                Name = "Finished one-shot watcher",
                TriggerType = BackgroundJobTriggerTypes.Time,
                ScheduleType = BackgroundJobScheduleTypes.Interval,
                IntervalMinutes = 15,
                IsEnabled = false,
                IsTemporary = true,
                RunCount = 1,
                LastRunStatus = BackgroundJobRunStatuses.Completed,
            };
            var scriptOnlyChat = new Chat { Title = "Completed script only" };
            data.Chats.Add(scriptOnlyChat);
            var completedOnlyScript = new BackgroundJob
            {
                ChatId = scriptOnlyChat.Id,
                Name = "Already ran script",
                TriggerType = BackgroundJobTriggerTypes.Script,
                ScriptContent = "Write-Output 'once'",
                IsEnabled = false,
                IsTemporary = true,
                RunCount = 1,
                LastRunStatus = BackgroundJobRunStatuses.Completed,
            };
            var otherChatJob = new BackgroundJob
            {
                ChatId = otherChat.Id,
                Name = "Other chat job",
                TriggerType = BackgroundJobTriggerTypes.Time,
                ScheduleType = BackgroundJobScheduleTypes.Daily,
                DailyTime = "10:00",
                IsEnabled = true,
            };
            data.BackgroundJobs.AddRange([enabledJob, pausedJob, brokenChatEventJob, completedScriptJob, completedTemporaryJob, completedOnlyScript, otherChatJob]);

            var store = new DataStore(data);
            using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService());
            main.ChatVM.CurrentChat = targetChat;

            var pauseItem = new MenuItem { Name = "PauseChatJobsMenuItem" };
            var resumeItem = new MenuItem { Name = "ResumeChatJobsMenuItem" };

            // A chat with no attached jobs, or only completed one-shot scripts, hides both items.
            ChatMenuBuilder.UpdateJobItems(pauseItem, resumeItem, main, emptyChat);
            Assert.False(pauseItem.IsVisible);
            Assert.False(resumeItem.IsVisible);

            ChatMenuBuilder.UpdateJobItems(pauseItem, resumeItem, main, scriptOnlyChat);
            Assert.False(pauseItem.IsVisible);
            Assert.False(resumeItem.IsVisible);

            // A chat with both enabled and resumable paused jobs shows both items.
            ChatMenuBuilder.UpdateJobItems(pauseItem, resumeItem, main, targetChat);
            Assert.True(pauseItem.IsVisible);
            Assert.True(resumeItem.IsVisible);
            Assert.Same(targetChat, pauseItem.CommandParameter);
            Assert.Same(targetChat, resumeItem.CommandParameter);

            var workspaceEnabledRow = main.ChatVM.Workspace.Jobs.Items.Cast<WorkspaceJobItem>().Single(item => item.JobId == enabledJob.Id);
            Assert.True(workspaceEnabledRow.IsEnabled);

            // Pausing disables only this chat's enabled jobs and refreshes Workspace in place.
            pauseItem.Command!.Execute(pauseItem.CommandParameter);
            Assert.False(enabledJob.IsEnabled);
            Assert.Null(enabledJob.NextRunAt);
            Assert.False(pausedJob.IsEnabled);
            Assert.True(otherChatJob.IsEnabled);
            Assert.True(workspaceEnabledRow.IsPaused);

            ChatMenuBuilder.UpdateJobItems(pauseItem, resumeItem, main, targetChat);
            Assert.False(pauseItem.IsVisible);
            Assert.True(resumeItem.IsVisible);

            // Resuming enables valid paused recurring jobs, skips broken and completed one-shot jobs, and updates Workspace.
            resumeItem.Command!.Execute(resumeItem.CommandParameter);
            Assert.True(enabledJob.IsEnabled);
            Assert.NotNull(enabledJob.NextRunAt);
            Assert.True(pausedJob.IsEnabled);
            Assert.NotNull(pausedJob.NextRunAt);
            Assert.False(brokenChatEventJob.IsEnabled);
            Assert.False(completedScriptJob.IsEnabled);
            Assert.Null(completedScriptJob.NextRunAt);
            Assert.False(completedTemporaryJob.IsEnabled);
            Assert.Null(completedTemporaryJob.NextRunAt);
            Assert.True(workspaceEnabledRow.IsEnabled);

            // With only invalid/completed one-shot jobs left disabled, only "Pause jobs" is offered.
            ChatMenuBuilder.UpdateJobItems(pauseItem, resumeItem, main, targetChat);
            Assert.True(pauseItem.IsVisible);
            Assert.False(resumeItem.IsVisible);

            // Hebrew localization updates labels without changing stored canonical job fields.
            Loc.Load("he");
            try
            {
                Assert.Equal("השהה משימות", Loc.Menu_PauseJobs);
                Assert.Equal("המשך משימות", Loc.Menu_ResumeJobs);
                Assert.Equal("משימות", Loc.Workspace_Jobs);
                Assert.Equal("Daily digest", enabledJob.Name);
                Assert.Equal(BackgroundJobTriggerTypes.Time, enabledJob.TriggerType);
            }
            finally
            {
                Loc.Load("en");
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task BulkPauseBroadcastsToSecondaryWindowJobsEditorWithoutClobberingOtherEdits()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var data = new AppData
            {
                Settings = new UserSettings
                {
                    AutoSaveChats = false,
                    EnableMemoryAutoSave = false,
                },
            };

            var chat = new Chat { Title = "Watched chat" };
            data.Chats.Add(chat);
            var job = new BackgroundJob
            {
                ChatId = chat.Id,
                Name = "Daily check",
                Prompt = "Check updates",
                TriggerType = BackgroundJobTriggerTypes.Time,
                ScheduleType = BackgroundJobScheduleTypes.Daily,
                DailyTime = "08:00",
                IsEnabled = true,
            };
            data.BackgroundJobs.Add(job);

            var store = new DataStore(data);
            var registry = new ChatSurfaceRegistry();
            using var sessionStore = new ChatSessionStore(store, TestCopilot.Shared, registry, new GlobalSearchService(() => store.Data, store));
            using var scheduler = new BackgroundJobService(store, registry, sessionStore);

            using var window1 = new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
                backgroundJobService: scheduler, startBackgroundJobs: false,
                chatSurfaceRegistry: registry, chatSessionStore: sessionStore);
            using var window2 = new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
                backgroundJobService: scheduler, startBackgroundJobs: false,
                chatSurfaceRegistry: registry, chatSessionStore: sessionStore);

            // Open the job in window 2's editor and make an unrelated description edit.
            window2.JobsVM.SelectedJob = job;
            window2.JobsVM.EditDescription = "Updated notes";
            Assert.True(window2.JobsVM.EditIsEnabled);

            // Pause from window 1's chat menu; window 2's editor follows the stored pause state.
            window1.PauseChatJobsCommand.Execute(chat);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

            Assert.False(job.IsEnabled);
            Assert.False(window2.JobsVM.EditIsEnabled);
            Assert.Equal("Updated notes", window2.JobsVM.EditDescription);

            // Saving the unrelated edit in window 2 keeps the job paused.
            window2.JobsVM.SaveJobCommand.Execute(null);
            Assert.False(job.IsEnabled);
            Assert.Equal("Updated notes", job.Description);
        }, CancellationToken.None);
    }
}
