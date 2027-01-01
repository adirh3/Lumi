using System;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using Lumi.Views;
using Lumi.Views.Controls;
using Xunit;

namespace Lumi.Tests;

/// <summary>
/// The right-click menus of the sidebar's rows: made when asked for, about the row that asked, with the chat's own
/// actions, tags and projects.
/// </summary>
[Collection("Headless UI")]
public sealed class ContextMenuMoveTargetWiringTests
{
    [Fact]
    public async Task ARowsMenu_IsMadeWhenAskedFor_AndIsAboutThatRow()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var work = new Project { Name = "Work" };
            var plain = new Chat { Title = "Plain" };
            var pinned = new Chat { Title = "Pinned", IsPinned = true, ProjectId = work.Id };
            var skill = new Skill { Name = "Notes" };
            var job = new BackgroundJob { Name = "Digest", ChatId = plain.Id };
            var lumi = new LumiAgent { Name = "Planner" };
            var connector = new McpServer { Name = "Files" };
            var data = new AppData
            {
                Settings = new UserSettings { IsOnboarded = true, AutoSaveChats = false, EnableMemoryAutoSave = false },
                Chats = [plain, pinned],
                Projects = [work],
                Skills = [skill],
                BackgroundJobs = [job],
                Agents = [lumi],
                McpServers = [connector],
            };
            using var main = new MainViewModel(new DataStore(data), TestCopilot.Shared, new UpdateService(),
                startBackgroundJobs: false, initializeCopilotOnStartup: false);
            var window = new MainWindow { DataContext = main, Width = 1100, Height = 800 };
            window.Show();
            try
            {
                Pump();
                // A menu in every row took ten times as long to make as the row itself.
                Assert.DoesNotContain(window.GetVisualDescendants().OfType<ListBoxItem>()
                    .SelectMany(static row => row.GetVisualDescendants().OfType<Control>().Prepend(row)),
                    static part => part.ContextMenu is not null);

                RightClick(Row(plain));
                AssertIsAbout(plain, Loc.Menu_Pin, Loc.ProjectSwitcher_AllProjects);

                // The next row's menu opens even while the first one is still fading, and so does a second one on the same row.
                RightClick(Row(pinned));
                AssertIsAbout(pinned, Loc.Menu_Unpin, "Work");
                var first = Shown();
                RightClick(Row(pinned));
                Assert.NotSame(first, Shown());
                AssertIsAbout(pinned, Loc.Menu_Unpin, "Work");
                await CloseAsync();

                // Beside the rows there is nothing to offer.
                RightClick(window.FindControl<ChatGroups>("ChatGroupsHost")!.GetVisualDescendants().OfType<TextBlock>()
                    .First(static text => text.Classes.Contains("chat-group") && text.IsEffectivelyVisible));
                Assert.Null(Shown());

                // A click leaves the keyboard with whoever is writing. The menu key takes it into the menu, and back to the row.
                var composer = window.GetVisualDescendants().OfType<TextBox>().First(static box => box.Name == "PART_Input");
                composer.Focus();
                RightClick(Row(pinned));
                Assert.NotNull(Shown());
                Assert.Same(composer, window.FocusManager!.GetFocusedElement());
                await CloseAsync();
                Row(pinned).Focus(NavigationMethod.Tab);
                window.KeyPressQwerty(PhysicalKey.ContextMenu, RawInputModifiers.None);
                window.KeyReleaseQwerty(PhysicalKey.ContextMenu, RawInputModifiers.None);
                Pump();
                AssertIsAbout(pinned, Loc.Menu_Unpin, "Work");
                window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);
                Assert.Same(Entry("TogglePinChatMenuItem"), window.FocusManager!.GetFocusedElement());
                window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
                await CloseAsync();
                Assert.Same(Row(pinned), window.FocusManager!.GetFocusedElement());

                // The management lists work the same way, each with a menu of its own.
                foreach (var (page, item) in new (int, object)[] { (1, job), (2, work), (3, skill), (4, lumi), (6, connector) })
                {
                    main.SelectedNavIndex = page;
                    Pump();
                    RightClick(Row(item));
                    Assert.True(Shown() is not null, $"{item.GetType().Name} rows have no menu.");
                    Assert.NotEmpty(Shown()!.Items);
                    Assert.All(Shown()!.Items.OfType<MenuItem>(), entry =>
                    {
                        Assert.NotNull(entry.Command);
                        Assert.Same(item, entry.CommandParameter);
                    });
                    await CloseAsync();
                }
            }
            finally
            {
                window.Close();
            }

            // The newest one: a menu that closes stays in place while it fades.
            ContextMenu? Shown() => window.GetVisualDescendants().OfType<ContextMenu>().LastOrDefault(static menu => menu.IsOpen);

            MenuItem Entry(string name) => Shown()!.Items.OfType<MenuItem>().Single(item => item.Name == name);

            ListBoxItem Row(object item) => window.GetVisualDescendants().OfType<ListBoxItem>()
                .Single(row => ReferenceEquals(row.DataContext, item) && row.IsEffectivelyVisible);

            void AssertIsAbout(Chat chat, string pin, string home)
            {
                Assert.NotNull(Shown());
                Assert.All(Shown()!.Items.OfType<MenuItem>().Where(static item => item.Command is not null),
                    item => Assert.Same(chat, item.CommandParameter));
                Assert.Equal(pin, Entry("TogglePinChatMenuItem").Header);
                Assert.Contains(Entry("ChatTagMenu").Items.OfType<MenuItem>(), static item => Equals(item.Header, Loc.ChatTags_NoTag));
                Assert.Equal(home, Entry("MoveToProjectMenu").Items.OfType<MenuItem>().Single(static item => item.IsChecked).Header);
            }

            void RightClick(Control target)
            {
                // Near its left edge, a row isn't under the menu of the one above it.
                var point = target.TranslatePoint(new Point(8, target.Bounds.Height / 2), window)!.Value;
                window.MouseDown(point, MouseButton.Right);
                window.MouseUp(point, MouseButton.Right);
                Pump();
            }

            async Task CloseAsync()
            {
                Shown()?.Close();
                for (var wait = 0; Shown() is not null && wait < 200; wait++)
                {
                    await Task.Delay(10);
                    Pump();
                }
                Assert.Null(Shown());
            }

            void Pump()
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
            }
        }, CancellationToken.None);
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
    public async Task ChatMenuCanResumeAOneShotWatchAfterAQuestionButNotAfterCompletion()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var source = new Chat { Title = "Worker" };
            var target = new Chat { Title = "Lead" };
            var watch = new BackgroundJob
            {
                ChatId = target.Id, SourceChatId = source.Id, IsEnabled = true, IsTemporary = true,
                TriggerType = BackgroundJobTriggerTypes.ChatEvent, ChatEventTypes = [ChatLifecycleEventTypes.Idle]
            };
            var store = new DataStore(new AppData { Chats = [source, target], BackgroundJobs = [watch] });
            using var jobs = new BackgroundJobService(store, new ChatEventHub(), (_, _, _) => Task.CompletedTask);
            using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(),
                backgroundJobService: jobs, startBackgroundJobs: false);

            await jobs.DispatchChatEventAsync(new(source.Id, source.Title, "question", DateTimeOffset.Now, "Which build?"));
            Assert.Equal(1, watch.RunCount);
            main.PauseChatJobsCommand.Execute(target);
            Assert.True(main.CanResumeChatJobs(target));
            main.ResumeChatJobsCommand.Execute(target);
            Assert.True(watch.IsEnabled);

            await jobs.DispatchChatEventAsync(new(source.Id, source.Title, ChatLifecycleEventTypes.Idle, DateTimeOffset.Now));
            Assert.Equal(2, watch.RunCount);
            Assert.False(watch.IsEnabled);
            Assert.False(main.CanResumeChatJobs(target));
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
