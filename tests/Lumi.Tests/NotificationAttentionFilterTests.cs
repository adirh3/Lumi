using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.Remote;
using Lumi.ViewModels;
using Lumi.Views;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Tests;

public sealed class NotificationAttentionFilterTests
{
    private static SettingsViewModel CreateVm(DataStore store) => new(
        store, TestCopilot.Shared, new BrowserService(), new UpdateService());

    [Fact]
    public void Policy_DefaultsOff_AllowsAllAttentionKindsWhenChannelEnabled()
    {
        var settings = new UserSettings();
        Assert.False(settings.NotifyOnlyWhenAttentionNeeded);

        foreach (var kind in Enum.GetValues<ChatAttentionKind>())
        {
            Assert.True(NotificationPolicy.ShouldNotifyDesktop(settings, kind, replyAwaitsInput: false));
            Assert.True(NotificationPolicy.ShouldNotifyPhone(settings, kind, replyAwaitsInput: false));
        }

        settings.NotificationsEnabled = false;
        settings.PhoneNotificationsEnabled = false;
        foreach (var kind in Enum.GetValues<ChatAttentionKind>())
        {
            Assert.False(NotificationPolicy.ShouldNotifyDesktop(settings, kind, replyAwaitsInput: true));
            Assert.False(NotificationPolicy.ShouldNotifyPhone(settings, kind, replyAwaitsInput: true));
        }
    }

    [Fact]
    public void Policy_WhenFilterEnabled_SuppressesRoutineRepliesAndAllowsDirectAttention()
    {
        var settings = new UserSettings
        {
            NotificationsEnabled = true,
            PhoneNotificationsEnabled = true,
            NotifyOnlyWhenAttentionNeeded = true
        };

        Assert.False(NotificationPolicy.RequiresDirectAttention(ChatAttentionKind.Reply, replyAwaitsInput: false));
        Assert.False(NotificationPolicy.ShouldNotifyDesktop(settings, ChatAttentionKind.Reply, replyAwaitsInput: false));
        Assert.False(NotificationPolicy.ShouldNotifyPhone(settings, ChatAttentionKind.Reply, replyAwaitsInput: false));

        Assert.True(NotificationPolicy.RequiresDirectAttention(ChatAttentionKind.Reply, replyAwaitsInput: true));
        Assert.True(NotificationPolicy.ShouldNotifyDesktop(settings, ChatAttentionKind.Reply, replyAwaitsInput: true));
        Assert.True(NotificationPolicy.ShouldNotifyPhone(settings, ChatAttentionKind.Reply, replyAwaitsInput: true));

        // Background job alerts (reminders, watchers, notified runs) still alert when the filter is on,
        // while channel toggles remain authoritative.
        Assert.True(NotificationPolicy.ShouldNotifyDesktop(settings, ChatAttentionKind.Reply, replyAwaitsInput: false, isJobAlert: true));
        Assert.True(NotificationPolicy.ShouldNotifyPhone(settings, ChatAttentionKind.Reply, replyAwaitsInput: false, isJobAlert: true));

        foreach (var kind in new[] { ChatAttentionKind.Question, ChatAttentionKind.Input, ChatAttentionKind.Approval })
        {
            Assert.True(NotificationPolicy.RequiresDirectAttention(kind));
            Assert.True(NotificationPolicy.ShouldNotifyDesktop(settings, kind));
            Assert.True(NotificationPolicy.ShouldNotifyPhone(settings, kind));
        }

        settings.NotificationsEnabled = false;
        Assert.False(NotificationPolicy.ShouldNotifyDesktop(settings, ChatAttentionKind.Question));
        Assert.False(NotificationPolicy.ShouldNotifyDesktop(settings, ChatAttentionKind.Reply, replyAwaitsInput: false, isJobAlert: true));
        Assert.True(NotificationPolicy.ShouldNotifyPhone(settings, ChatAttentionKind.Question));
        Assert.True(NotificationPolicy.ShouldNotifyPhone(settings, ChatAttentionKind.Reply, replyAwaitsInput: false, isJobAlert: true));
    }

    [Fact]
    public void IsJobWakeReply_DistinguishesBackgroundJobWakesFromOrdinaryAndOrchestratedTurns()
    {
        var emptyChat = new Chat();
        Assert.False(ChatViewModel.IsJobWakeReply(emptyChat));

        var jobWakeChat = new Chat
        {
            Messages =
            [
                new ChatMessage
                {
                    Role = "user",
                    Author = "Lumi Job - Standup reminder",
                    Content = "Background job triggered: Standup reminder\n\nJob instructions:\nRemind Natalie about standup."
                },
                new ChatMessage { Role = "assistant", Content = "Reminder: standup starts in 5 minutes." }
            ]
        };
        Assert.True(ChatViewModel.IsJobWakeReply(jobWakeChat));

        // Once the user follows up in the same chat, the turn is no longer a job wake.
        jobWakeChat.Messages.Add(new ChatMessage { Role = "user", Content = "Thanks, summarize yesterday's notes." });
        jobWakeChat.Messages.Add(new ChatMessage { Role = "assistant", Content = "Here is the summary." });
        Assert.False(ChatViewModel.IsJobWakeReply(jobWakeChat));

        // Orchestrated worker chats (manage_chats) are not background job alerts.
        var workerChat = new Chat
        {
            Messages =
            [
                new ChatMessage { Role = "user", Author = "Lumi Chat - Manager", Content = "Run the audit and report back." },
                new ChatMessage { Role = "assistant", Content = "Audit complete." }
            ]
        };
        Assert.False(ChatViewModel.IsJobWakeReply(workerChat));
    }

    [Fact]
    public void Settings_ToggleSavesNotifiesAndSurvivesSnapshotRoundTrip()
    {
        var data = new AppData();
        var store = new DataStore(data);
        using var vm = CreateVm(store);
        var saved = new List<bool>();
        var changed = new List<string?>();
        store.IndexSaved += () => saved.Add(data.Settings.NotifyOnlyWhenAttentionNeeded);
        vm.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        Assert.False(vm.NotifyOnlyWhenAttentionNeeded);
        Assert.False(vm.IsNotifyOnlyWhenAttentionNeededModified);

        vm.NotifyOnlyWhenAttentionNeeded = true;

        Assert.True(data.Settings.NotifyOnlyWhenAttentionNeeded);
        Assert.True(vm.IsNotifyOnlyWhenAttentionNeededModified);
        Assert.Equal([true], saved);
        Assert.Contains(nameof(vm.NotifyOnlyWhenAttentionNeeded), changed);
        Assert.Contains(nameof(vm.IsNotifyOnlyWhenAttentionNeededModified), changed);

        var snapshot = AppDataSnapshotFactory.CreateIndexSnapshot(data);
        data.Settings.NotifyOnlyWhenAttentionNeeded = false;
        var restored = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(snapshot, AppDataJsonContext.Default.AppData),
            AppDataJsonContext.Default.AppData)!;

        Assert.True(snapshot.Settings.NotifyOnlyWhenAttentionNeeded);
        Assert.True(restored.Settings.NotifyOnlyWhenAttentionNeeded);
    }

    [Fact]
    public void LegacyProfileWithoutSetting_DefaultsOff()
    {
        const string legacyJson = """{"notificationsEnabled":true}""";
        var settings = JsonSerializer.Deserialize(legacyJson, AppDataJsonContext.Default.UserSettings)!;

        Assert.True(settings.NotificationsEnabled);
        Assert.False(settings.NotifyOnlyWhenAttentionNeeded);
    }

    [Fact]
    public void Settings_RevertAndResetRestoreDefaultWithoutDisturbingNotificationsToggle()
    {
        var data = new AppData
        {
            Settings = new UserSettings
            {
                NotificationsEnabled = false,
                NotifyOnlyWhenAttentionNeeded = true
            }
        };
        using var vm = CreateVm(new DataStore(data));

        vm.RevertNotifyOnlyWhenAttentionNeededCommand.Execute(null);

        Assert.False(vm.NotifyOnlyWhenAttentionNeeded);
        Assert.False(data.Settings.NotifyOnlyWhenAttentionNeeded);
        Assert.False(vm.IsNotifyOnlyWhenAttentionNeededModified);
        Assert.False(vm.NotificationsEnabled);

        vm.NotifyOnlyWhenAttentionNeeded = true;
        vm.ResetSettingsCommand.Execute(null);

        Assert.False(vm.NotifyOnlyWhenAttentionNeeded);
        Assert.False(data.Settings.NotifyOnlyWhenAttentionNeeded);
        Assert.False(vm.IsNotifyOnlyWhenAttentionNeededModified);
        Assert.True(vm.NotificationsEnabled);
    }

    [Fact]
    public void FilterRowEnabledState_TracksDesktopAndPhoneNotificationChannels()
    {
        var data = new AppData
        {
            Settings = new UserSettings
            {
                NotificationsEnabled = true,
                RemoteAccessEnabled = false,
                PhoneNotificationsEnabled = true
            }
        };
        using var vm = CreateVm(new DataStore(data));
        var changed = new List<string?>();
        vm.PropertyChanged += (_, args) => changed.Add(args.PropertyName);

        Assert.True(vm.IsNotificationAttentionFilterEnabled);

        vm.NotificationsEnabled = false;
        Assert.False(vm.IsNotificationAttentionFilterEnabled);
        Assert.Contains(nameof(vm.IsNotificationAttentionFilterEnabled), changed);

        changed.Clear();
        vm.RemoteAccessEnabled = true;
        Assert.True(vm.IsNotificationAttentionFilterEnabled);
        Assert.Contains(nameof(vm.IsNotificationAttentionFilterEnabled), changed);

        changed.Clear();
        vm.PhoneNotificationsEnabled = false;
        Assert.False(vm.IsNotificationAttentionFilterEnabled);
        Assert.Contains(nameof(vm.IsNotificationAttentionFilterEnabled), changed);
    }
    [Fact]
    public async Task GlobalSearch_FindsNotifyOnlyWhenAttentionNeededUnderGeneral()
    {
        Loc.Load("en");
        var search = new GlobalSearchService(() => new AppData(), chatContent: null);
        var results = await search.SearchAsync("only notify when you're needed");
        var match = Assert.Single(results, r => r.Category == GlobalSearchCategory.Settings
            && r.Title == Loc.Setting_NotifyOnlyWhenAttentionNeeded);
        Assert.Equal(1, match.SettingsPageIndex);
    }
}

[Collection("Headless UI")]
public sealed class NotificationAttentionFilterHeadlessTests
{
    private static readonly Guid RoutineChatId = Guid.Parse("7a6b5c4d-3e2f-4a1b-9c8d-7e6f5a4b3c2d");
    private static readonly Guid InputReplyChatId = Guid.Parse("8b7c6d5e-4f3a-4b2c-8d9e-6f5a4b3c2d1e");
    private static readonly Guid JobAlertChatId = Guid.Parse("9c8d7e6f-5a4b-4c3d-9e0f-7a6b5c4d3e2f");
    private static readonly DesktopPresenceState Away = new(TimeSpan.FromHours(1), false);

    [Fact]
    public Task PhoneNotifications_WhenFilterOn_SuppressesRoutineRepliesButDeliversAttentionEvents() =>
        RunPhoneRigAsync((center, events, data, _) =>
        {
            data.Settings.NotifyOnlyWhenAttentionNeeded = true;
            data.Settings.SuggestFollowUps = false;

            events.PublishAttention(new ChatAttention(RoutineChatId, ChatAttentionKind.Reply, "Finished background task."));
            Assert.Empty(center.Delivered);
            Assert.Equal(0, center.WaitingCount);

            var inputReplyChat = data.Chats.Single(c => c.Id == InputReplyChatId);
            inputReplyChat.ReplyAwaitsInput = true;
            events.PublishAttention(new ChatAttention(InputReplyChatId, ChatAttentionKind.Reply, "Pick an option."));
            events.PublishAttention(new ChatAttention(JobAlertChatId, ChatAttentionKind.Reply, "Standup starts in 5 min.", IsJobAlert: true));
            events.PublishAttention(new ChatAttention(RoutineChatId, ChatAttentionKind.Question, "Proceed?", "q-1"));
            events.PublishAttention(new ChatAttention(RoutineChatId, ChatAttentionKind.Input, "Fill details", "in-1"));
            events.PublishAttention(new ChatAttention(RoutineChatId, ChatAttentionKind.Approval, "Allow tool?", "ap-1"));

            Assert.Equal(
                ["Allow tool?", "Fill details", "Pick an option.", "Proceed?", "Standup starts in 5 min."],
                center.Delivered.Select(static item => item.Text).Order());

            var inputReplyNotification = Assert.Single(center.Delivered, item => item.ChatId == InputReplyChatId);
            Assert.Equal(RemoteProtocol.NotificationKinds.Input, inputReplyNotification.Kind);
            Assert.Equal(PhoneNotificationCenter.ReplyKey(InputReplyChatId), inputReplyNotification.Id);

            var jobAlertNotification = Assert.Single(center.Delivered, item => item.ChatId == JobAlertChatId);
            Assert.Equal(RemoteProtocol.NotificationKinds.Reply, jobAlertNotification.Kind);

            // A follow-up routine reply clears the stale reply notification for that chat.
            inputReplyChat.ReplyAwaitsInput = false;
            events.PublishAttention(new ChatAttention(InputReplyChatId, ChatAttentionKind.Reply, "All done."));
            Assert.DoesNotContain(center.Delivered, item => item.ChatId == InputReplyChatId);
        });

    [Fact]
    public Task PhoneNotifications_InputReply_ExtractsFenceTitleAndSkipsSuggestionWait() =>
        RunPhoneRigAsync((center, events, data, _) =>
        {
            data.Settings.NotifyOnlyWhenAttentionNeeded = true;
            data.Settings.SuggestFollowUps = true;

            var inputReplyChat = data.Chats.Single(c => c.Id == InputReplyChatId);
            inputReplyChat.ReplyAwaitsInput = true;

            const string formOnlyMarkdown = """
                ```form
                {"id":"trip","title":"Trip preferences","fields":[{"id":"dest","label":"Destination"}]}
                ```
                """;
            events.PublishAttention(new ChatAttention(InputReplyChatId, ChatAttentionKind.Reply, formOnlyMarkdown));

            Assert.Equal(0, center.WaitingCount);
            var delivered = Assert.Single(center.Delivered);
            Assert.Equal(RemoteProtocol.NotificationKinds.Input, delivered.Kind);
            Assert.Equal(PhoneNotificationCenter.ReplyKey(InputReplyChatId), delivered.Id);
            Assert.Equal("Trip preferences", delivered.Text);
        });

    [Fact]
    public Task PhoneNotifications_EnablingFilterDropsQueuedRoutineRepliesOnly() =>
        RunPhoneRigAsync((center, events, data, presence) =>
        {
            data.Settings.SuggestFollowUps = false;
            presence.State = new DesktopPresenceState(TimeSpan.Zero, false);

            var inputReplyChat = data.Chats.Single(c => c.Id == InputReplyChatId);
            inputReplyChat.ReplyAwaitsInput = true;

            events.PublishAttention(new ChatAttention(RoutineChatId, ChatAttentionKind.Reply, "Routine reply"));
            events.PublishAttention(new ChatAttention(InputReplyChatId, ChatAttentionKind.Reply, "Needs form input"));
            events.PublishAttention(new ChatAttention(JobAlertChatId, ChatAttentionKind.Reply, "Scheduled reminder", IsJobAlert: true));
            events.PublishAttention(new ChatAttention(RoutineChatId, ChatAttentionKind.Question, "Need answer", "q-2"));
            Assert.Equal(4, center.WaitingCount);

            data.Settings.NotifyOnlyWhenAttentionNeeded = true;
            center.OnSettingsChanged();

            Assert.Equal(3, center.WaitingCount);

            presence.State = Away;
            center.Evaluate();
            Assert.Equal(
                ["Need answer", "Needs form input", "Scheduled reminder"],
                center.Delivered.Select(static item => item.Text).Order());
        });

    [Fact]
    public Task PhoneNotifications_EnablingFilterDismissesDeliveredRoutineRepliesOnly() =>
        RunPhoneRigAsync((center, events, data, _) =>
        {
            data.Settings.SuggestFollowUps = false;

            var inputReplyChat = data.Chats.Single(c => c.Id == InputReplyChatId);
            inputReplyChat.ReplyAwaitsInput = true;

            events.PublishAttention(new ChatAttention(RoutineChatId, ChatAttentionKind.Reply, "Routine reply"));
            events.PublishAttention(new ChatAttention(InputReplyChatId, ChatAttentionKind.Reply, "Needs form input"));
            events.PublishAttention(new ChatAttention(JobAlertChatId, ChatAttentionKind.Reply, "Scheduled reminder", IsJobAlert: true));
            events.PublishAttention(new ChatAttention(RoutineChatId, ChatAttentionKind.Question, "Need answer", "q-3"));
            Assert.Equal(4, center.Delivered.Count);

            data.Settings.NotifyOnlyWhenAttentionNeeded = true;
            center.OnSettingsChanged();

            Assert.Equal(
                ["Need answer", "Needs form input", "Scheduled reminder"],
                center.Delivered.Select(static item => item.Text).Order());
        });

    [Theory]
    [InlineData("en")]
    [InlineData("he")]
    public async Task SettingsView_RendersTogglesRevertsAndDisablesCleanly(string language)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            try
            {
                Loc.Load(language);
                var data = new AppData
                {
                    Settings = new UserSettings
                    {
                        NotificationsEnabled = true,
                        RemoteAccessEnabled = false,
                        PhoneNotificationsEnabled = false
                    }
                };
                using var vm = new SettingsViewModel(
                    new DataStore(data), TestCopilot.Shared, new BrowserService(), new UpdateService());
                vm.SelectedPageIndex = 1; // General

                using var view = new SettingsView { DataContext = vm };
                var window = new Window { Content = view, Width = 1000, Height = 800 };
                window.Show();
                try
                {
                    Pump(window);

                    var setting = view.FindSettingsControl<StrataSetting>("NotifyOnlyWhenAttentionNeededSetting");
                    var toggle = view.FindSettingsControl<ToggleSwitch>("NotifyOnlyWhenAttentionNeededToggle");
                    Assert.NotNull(setting);
                    Assert.NotNull(toggle);
                    Assert.Equal(Loc.Setting_NotifyOnlyWhenAttentionNeeded, setting!.Header);
                    Assert.Equal(Loc.SettingDesc_NotifyOnlyWhenAttentionNeeded, setting.Description);
                    Assert.True(setting.IsEnabled);
                    Assert.False(setting.IsModified);
                    Assert.False(toggle!.IsChecked ?? false);

                    toggle.IsChecked = true;
                    Pump(window);
                    Assert.True(vm.NotifyOnlyWhenAttentionNeeded);
                    Assert.True(data.Settings.NotifyOnlyWhenAttentionNeeded);
                    Assert.True(setting.IsModified);
                    Assert.Equal(Loc.SettingDesc_PhoneNotificationsAttentionOnly, vm.PhoneNotificationsSettingDescription);

                    setting.RaiseEvent(new RoutedEventArgs(StrataSetting.RevertedEvent, setting));
                    Pump(window);
                    Assert.False(vm.NotifyOnlyWhenAttentionNeeded);
                    Assert.False(data.Settings.NotifyOnlyWhenAttentionNeeded);
                    Assert.False(setting.IsModified);
                    Assert.Equal(Loc.SettingDesc_PhoneNotifications, vm.PhoneNotificationsSettingDescription);

                    vm.SearchQuery = Loc.Setting_NotifyOnlyWhenAttentionNeeded;
                    Pump(window);
                    Assert.True(setting.IsVisible);
                    vm.SearchQuery = "";
                    Pump(window);

                    vm.NotificationsEnabled = false;
                    Pump(window);
                    Assert.False(setting.IsEnabled);

                    vm.NotificationsEnabled = true;
                    Pump(window);
                    Assert.True(setting.IsEnabled);

                    vm.RemoteAccessEnabled = true;
                    vm.SelectedPageIndex = 2; // Mobile
                    Pump(window);
                    var phoneSetting = view.FindSettingsControl<StrataSetting>("PhoneNotificationsSetting");
                    Assert.NotNull(phoneSetting);
                    Assert.Equal(Loc.SettingDesc_PhoneNotifications, phoneSetting!.Description);

                    vm.NotifyOnlyWhenAttentionNeeded = true;
                    Pump(window);
                    Assert.Equal(Loc.SettingDesc_PhoneNotificationsAttentionOnly, phoneSetting.Description);
                }
                finally
                {
                    window.Close();
                }
            }
            finally
            {
                Loc.Load("en");
            }
        }, CancellationToken.None);
    }

    private sealed class FakePresence : IDesktopPresenceProbe
    {
        public DesktopPresenceState State { get; set; } = Away;
        public DesktopPresenceState Read() => State;
    }

    private static async Task RunPhoneRigAsync(
        Action<PhoneNotificationCenter, ChatEventHub, AppData, FakePresence> body)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            var data = new AppData
            {
                Settings = new UserSettings { AutoSaveChats = false, EnableMemoryAutoSave = false },
                Chats =
                [
                    new Chat { Id = RoutineChatId, Title = "Worker 1", UpdatedAt = DateTimeOffset.Now },
                    new Chat { Id = InputReplyChatId, Title = "Worker 2", UpdatedAt = DateTimeOffset.Now },
                    new Chat { Id = JobAlertChatId, Title = "Reminder Chat", UpdatedAt = DateTimeOffset.Now }
                ]
            };
            var dataStore = new DataStore(data);
            using var main = new MainViewModel(dataStore, TestCopilot.Shared, new UpdateService(), initializeCopilotOnStartup: false);
            var time = new ManualTimeProvider();
            var presence = new FakePresence();
            using var center = new PhoneNotificationCenter(dataStore, main, () => null, presence, time, () => false);
            center.Attach("run-attention-filter");
            body(center, main.ChatEvents, data, presence);
        }, CancellationToken.None);
    }

    private static void Pump(Window window)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }
}
