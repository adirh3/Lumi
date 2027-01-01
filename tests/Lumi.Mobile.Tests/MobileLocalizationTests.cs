using System.Collections;
using System.Globalization;
using System.Resources;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Mobile.Features;
using Lumi.Mobile.Localization;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Views;
using Lumi.Remote.Protocol;
using Lumi.Views.Controls;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Mobile.Tests;

public sealed class MobileLocalizationTests
{
    [Theory]
    [InlineData("en", "Paused", "2 working")]
    [InlineData("he", "מושהית", "2 עובדים")]
    public async Task FactoryUsesTheReadersLanguageForStatesButNotTheGoalOrWorkers(string language, string paused, string working)
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(() =>
        {
            using var cultures = new CultureScope();
            ChatSessionStrings.Load(language);
            var page = new MobileFactoryPage(Guid.NewGuid(), (_, _) => Task.FromResult<string?>(null));
            var face = new ChatBadge("A", 120);
            var header = new RemoteStrategyHeader(RemoteProtocol.RunOptions.Factory, page.Key, 0, false, [], IsPaused: true);
            page.Show(header, new(header, "1.2",
                new(true, true, null, [new(Guid.NewGuid(), face, "Albums", "Paused", null)]),
                new("Find family photos", true, [], [], []), false));
            Assert.Equal(paused, page.Summary);
            Assert.Equal(paused, page.Status);
            Assert.Equal(paused, Assert.Single(page.Workers).Activity);
            page.Show(header with { IsPaused = false, WorkingCount = 2, WorkingFaces = [face, new("B", 210)] }, null);
            Assert.Equal(working, page.Summary);
            Assert.Equal("Find family photos", page.Goal);
            Assert.Equal("Albums", page.Workers[0].Title);
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("en", "Devices", "Can’t find a computer?", FlowDirection.LeftToRight)]
    [InlineData("he", "מכשירים", "המחשב לא מופיע?", FlowDirection.RightToLeft)]
    public async Task HubLocalizesThePickerWithoutChangingComputerNamesOrAddresses(
        string language, string title, string missing, FlowDirection direction)
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            using var cultures = new CultureScope();
            var store = session.NewStore();
            var settings = store.Load();
            settings.Language = language;
            settings.HostName = "My PC";
            settings.BaseUrl = "http://127.0.0.1:54371";
            settings.Token = "fixture";
            store.Save(settings);
            await using var hub = new HubViewModel(new PhoneHubDeviceStore(store));
            var shell = hub.StartPhone(settings);
            var view = new MobileShellView { DataContext = shell };
            var window = new Window { Width = 412, Height = 800, Content = view };
            try
            {
                window.Show();
                hub.Open();
                Dispatcher.UIThread.RunJobs();
                var sheet = view.GetVisualDescendants().OfType<StrataBottomSheet>().Single(s => s.Name == "HubSheet");
                Assert.Equal(title, sheet.Title);
                Assert.Contains(title, ChatSessionStrings.Get("HubPair"));
                Assert.Contains(title, ChatSessionStrings.Get("LiveBrowserPermission"));
                using var browser = new LiveBrowserViewModel(Guid.NewGuid(), shell, static () => { }, null);
                Assert.Equal(language == "he" ? "בשידור חי מ־My PC" : "Live from My PC", browser.Status);
                Assert.Equal(direction, sheet.FlowDirection);
                Assert.Equal(direction, sheet.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_Sheet").FlowDirection);
                Assert.Equal(missing, sheet.GetVisualDescendants().OfType<Expander>().Single().Header);
                Assert.Contains(sheet.GetVisualDescendants().OfType<TextBlock>(), label => label.Text == "My PC");
                Assert.Equal(settings.BaseUrl, Assert.Single(hub.Rows).Computer.BaseUrl);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task HebrewChatFiltersStayInTheConversationPaneWhenThePhoneUnfolds()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            using var cultures = new CultureScope();
            var store = new MemorySettingsStore();
            store.Settings.Language = "he";
            await using var shell = new MobileShellViewModel(store: store, post: action => action());
            shell.IsPaired = true;
            var view = new MobileShellView { DataContext = shell };
            var window = new Window { Width = 412, Height = 800, Content = view };
            try
            {
                window.Show();
                shell.IsNavigationOpen = true;
                shell.OpenProjectPickerCommand.Execute(null);
                var search = view.FindControl<ChatFilterPanel>("ChatFilterPanel")!.FindControl<TextBox>("ProjectFilterSearchBox")!;
                search.Text = "Lumi";
                Dispatcher.UIThread.RunJobs();
                window.Width = 984;
                view.ApplyPlatformInsets(new Thickness(0, 24, 0, 16), keyboardInset: 300);
                Dispatcher.UIThread.RunJobs();

                var sheet = view.FindControl<StrataBottomSheet>("ProjectPickerSheet")!;
                var surface = sheet.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_Sheet");
                var bounds = new Rect(surface.Bounds.Size).TransformToAABB(surface.TransformToVisual(view)!.Value);
                Assert.Equal(FlowDirection.RightToLeft, surface.FlowDirection);
                Assert.Equal("Lumi", search.Text);
                Assert.True(bounds.Left >= shell.DrawerWidth, $"Filters at {bounds} overlap the list.");
                Assert.True(bounds.Bottom <= 500);

                shell.GoBackCommand.Execute(null);
                shell.ChatList.ApplyLive(new RemoteChatPage { IsPatch = true, Inbox = new(0, 0, []) });
                shell.OpenDrawerInboxCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                var notifications = view.FindControl<StrataBottomSheet>("LaunchpadNeedsYouSheet")!;
                var inbox = view.FindControl<InboxPanel>("InboxPanel")!;
                Assert.Equal("התראות", inbox.Title);
                Assert.Equal("אין התראות חדשות.", inbox.FindControl<TextBlock>("NotificationEmpty")!.Text);
                var card = notifications.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_Sheet");
                var cardBounds = new Rect(card.Bounds.Size).TransformToAABB(card.TransformToVisual(view)!.Value);
                Assert.True(cardBounds.Left >= shell.DrawerWidth);
                Assert.True(cardBounds.Bottom <= 500);

                shell.ChatList.ApplyLive(new RemoteChatPage
                {
                    IsPatch = true, Inbox = new(0, 0, []) { RunningCount = 2, PausedCount = 1 }
                });
                Assert.Contains("2 פעילים · 1 מושהים", shell.DrawerInboxName);
                Assert.Equal("השהה את כל הצ׳אטים", AutomationProperties.GetName(inbox.FindControl<Button>("InboxPauseAllButton")!));
                Assert.Equal("המשך את כל הצ׳אטים", AutomationProperties.GetName(inbox.FindControl<Button>("InboxResumeAllButton")!));
                Assert.False(shell.ShowPauseAllChats || shell.ShowResumeAllChats); // No bulk command advertised.
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("en", "Say hello", "How Nova talks", FlowDirection.LeftToRight)]
    [InlineData("he", "תגידו שלום", "איך Nova מדבר", FlowDirection.RightToLeft)]
    public async Task MyLumiSetupTranslatesTheChromeButKeepsTheSavedName(
        string language, string hello, string manners, FlowDirection direction)
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            using var cultures = new CultureScope();
            var store = new MemorySettingsStore();
            store.Settings.Language = language;
            await using var shell = new MobileShellViewModel(store: store, post: action =>
            {
                if (Dispatcher.UIThread.CheckAccess())
                    action();
                else
                    Dispatcher.UIThread.Post(action);
            });
            var settings = new RemoteSettings { MyLumi = new RemoteMyLumiSettings { Profile = new RemoteCompanionProfile { Name = "Nova" } } };
            shell.ApplyMyLumiCatalog(settings);
            Assert.False(shell.ShowMyLumiInvite); // An old host keeps the existing read-only contact.
            await using var desktop = new FakeLumiDesktop { Snapshot = new RemoteSnapshot { IsConnected = true, Settings = settings } };
            desktop.Capabilities.Add(RemoteProtocol.Capabilities.CompanionSetupV1);
            desktop.Start();
            shell.Connect.ManualAddress = desktop.BaseUrl;
            await shell.Connect.ConnectManuallyCommand.ExecuteAsync(null);
            shell.Connect.PairingCode = "123456";
            await shell.Connect.SubmitCodeCommand.ExecuteAsync(null);
            for (var i = 0; i < 250 && !shell.CanEditMyLumi; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }
            Assert.True(shell.CanEditMyLumi);
            var view = new MobileShellView { DataContext = shell };
            var window = new Window { Width = 360, Height = 780, Content = view };
            try
            {
                window.Show();
                shell.OpenMyLumiSetupCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                var setup = view.GetVisualDescendants().OfType<MobileMyLumiSetupView>().Single();
                Assert.Equal(hello, AutomationProperties.GetName(setup.GetVisualDescendants().OfType<Button>().Single(item => item.Name == "MyLumiSetupSave")));
                Assert.Contains(setup.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == manners);
                Assert.Equal(direction, setup.FlowDirection);
                Assert.Equal("Nova", setup.GetVisualDescendants().OfType<TextBox>().Single(item => item.Name == "MyLumiNameBox").Text);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("en", "Choose a conversation", FlowDirection.LeftToRight)]
    [InlineData("he", "בחירת שיחה", FlowDirection.RightToLeft)]
    public async Task IncomingShareShowsALocalizedChooserAndStagesTheOriginalTextOnlyAfterPicking(
        string language, string title, FlowDirection direction)
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            using var cultures = new CultureScope();
            var store = new MemorySettingsStore();
            store.Settings.Language = language;
            await using var shell = new MobileShellViewModel(store: store, post: action => action());
            shell.IsPaired = true;
            shell.ReceiveShare(new MobileShareRequest("Original shared text", []));
            var view = new MobileShellView { DataContext = shell };
            var window = new Window { Width = 360, Height = 780, Content = view };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var drawer = view.FindControl<MobileDrawerView>("DrawerContent")!;
                var banner = drawer.FindControl<Border>("IncomingShareBanner")!;
                Assert.True(banner.IsEffectivelyVisible);
                Assert.Equal(direction, drawer.FlowDirection);
                var project = drawer.FindControl<Button>("DrawerProjectButton")!;
                Assert.True(banner.TranslatePoint(default, window)!.Value.Y >=
                    project.TranslatePoint(new Point(0, project.Bounds.Height), window)!.Value.Y);
                Assert.Contains(banner.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == title);
                Assert.Empty(shell.Chat.PromptText);
                shell.Page = MobilePage.Search;
                Dispatcher.UIThread.RunJobs();
                var search = view.FindControl<MobileSearchView>("SearchPage")!;
                var searchBanner = search.FindControl<Border>("SearchIncomingShareBanner")!;
                Assert.True(searchBanner.IsEffectivelyVisible);
                Assert.Contains(searchBanner.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == title);
                Assert.Empty(shell.Chat.PromptText);
                shell.ShowHome();
                Dispatcher.UIThread.RunJobs();
                drawer.FindControl<Button>("DrawerNewChatButton")!.Command!.Execute(null);
                Dispatcher.UIThread.RunJobs();
                Assert.False(banner.IsVisible);
                Assert.Equal("Original shared text", shell.Chat.PromptText);
                Assert.False(shell.Chat.SendCommand.IsRunning);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("en", "Send with Enter", FlowDirection.LeftToRight)]
    [InlineData("he", "שליחה באמצעות Enter", FlowDirection.RightToLeft)]
    [InlineData("ru", "Отправлять по Enter", FlowDirection.LeftToRight)]
    public async Task SendKeySettingUsesTheUiLanguage(string language, string label, FlowDirection direction)
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            using var cultures = new CultureScope();
            var store = new MemorySettingsStore();
            store.Settings.Language = language;
            await using var shell = new MobileShellViewModel(store: store, post: action => action());
            var view = new MobileSettingsView { DataContext = shell };
            view.EnsureInitialized();
            var window = new Window { Width = 412, Height = 892, Content = view };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var toggle = view.FindControl<ToggleSwitch>("SendWithEnterSwitch")!;
                Assert.Equal(direction, view.FlowDirection);
                Assert.Equal(label, Avalonia.Automation.AutomationProperties.GetName(toggle));
                Assert.False(toggle.IsChecked);
                toggle.IsChecked = true;
                Assert.True(store.Settings.SendWithEnter);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("en", "Suggested replies", "Tap to send. Long-press to edit first.", FlowDirection.LeftToRight)]
    [InlineData("he", "תשובות מוצעות", "הקישו לשליחה. לחיצה ארוכה לעריכה לפני השליחה.", FlowDirection.RightToLeft)]
    [InlineData("ru", "Предложенные ответы", "Нажмите, чтобы отправить. Удерживайте, чтобы сначала отредактировать ответ.", FlowDirection.LeftToRight)]
    public async Task FollowUpsTranslateOnlyTheirChromeNotTheSuggestedMessage(
        string language, string title, string help, FlowDirection direction)
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            using var cultures = new CultureScope();
            var store = new MemorySettingsStore();
            store.Settings.Language = language;
            await using var shell = new MobileShellViewModel(store: store, post: action => action());
            const string suggestion = "Show the original diff";
            shell.Chat.Reset(Guid.NewGuid(), "Original chat");
            shell.Chat.ApplyStatus(new RemoteChatStatus
            {
                ChatId = shell.Chat.ChatId, Suggestions = [suggestion]
            });
            var view = new ChatDetailView { DataContext = shell };
            var window = new Window { Width = 360, Height = 780, Content = view };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var row = view.FindControl<ScrollViewer>("FollowUpSuggestions")!;
                Assert.Equal(direction, row.FlowDirection);
                Assert.Equal(title, Avalonia.Automation.AutomationProperties.GetName(row));
                var pill = Assert.Single(row.GetVisualDescendants().OfType<Button>());
                Assert.Equal(suggestion, Avalonia.Automation.AutomationProperties.GetName(pill));
                Assert.Equal(help, Avalonia.Automation.AutomationProperties.GetHelpText(pill));
                Assert.Equal([suggestion], row.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text));
                shell.Chat.SelectFollowUpCommand.Execute(suggestion);
                Assert.Equal(suggestion, shell.Chat.PromptText);
                Assert.Equal([suggestion], shell.Chat.Suggestions);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("en", "While Lumi is working, long press for send options",
        new[] { "Send to steer", "Add to queue", "Stop & send", "Stop session" }, FlowDirection.LeftToRight)]
    [InlineData("he", "בזמן ש-Lumi עובד, לחיצה ארוכה לאפשרויות שליחה",
        new[] { "שליחה להכוונה", "הוספה לתור", "עצירה ושליחה", "עצירת ההפעלה" }, FlowDirection.RightToLeft)]
    public async Task SendMenuFollowsTheInterfaceLanguage(
        string language, string help, string[] rows, FlowDirection direction)
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            using var cultures = new CultureScope();
            var store = new MemorySettingsStore();
            store.Settings.Language = language;
            await using var shell = new MobileShellViewModel(store: store, post: action => action());
            shell.Chat.Reset(Guid.NewGuid(), "Original chat");
            shell.Chat.ApplyStatus(new RemoteChatStatus
            {
                ChatId = shell.Chat.ChatId, IsBusy = true, SupportsQueuedSends = true
            });
            shell.Chat.PromptText = "Draft";
            var view = new ChatDetailView { DataContext = shell };
            var window = new Window { Width = 360, Height = 780, Content = view };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var button = view.GetVisualDescendants().OfType<Button>()
                    .Single(control => control.Name == "PART_SendButton");
                Assert.Equal(help, Avalonia.Automation.AutomationProperties.GetHelpText(button));
                var menu = Assert.IsType<ContextMenu>(button.ContextMenu);
                button.RaiseEvent(new Avalonia.Input.ContextRequestedEventArgs());
                Dispatcher.UIThread.RunJobs();
                Assert.True(menu.IsOpen);
                // It opens from Send in either direction, since only the menu's own rows mirror.
                Assert.Same(button, Assert.IsType<Popup>(menu.Parent).PlacementTarget);
                // The rows are Strata's shared labels, and the menu reads in the interface's direction.
                Assert.Equal(direction, menu.FlowDirection);
                Assert.Equal(rows, menu.Items.OfType<MenuItem>().Select(item => item.Header as string ?? "").ToArray());
                Assert.Equal("Draft", shell.Chat.PromptText);
                menu.Close();
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("en", "Queued", "Steer now", "Edit", "Remove", FlowDirection.LeftToRight)]
    [InlineData("he", "בתור", "הכוונה עכשיו", "עריכה", "הסרה", FlowDirection.RightToLeft)]
    public async Task QueuedRowsTranslateTheirActionsButKeepTheMessage(
        string language, string title, string steer, string edit, string remove, FlowDirection direction)
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            using var cultures = new CultureScope();
            var store = new MemorySettingsStore();
            store.Settings.Language = language;
            await using var shell = new MobileShellViewModel(store: store, post: action => action());
            const string text = "Keep the original message";
            shell.Chat.Reset(Guid.NewGuid(), "Queue");
            shell.Chat.ApplyStatus(new RemoteChatStatus
            {
                ChatId = shell.Chat.ChatId,
                IsBusy = true,
                SupportsQueuedSends = true,
                QueuedMessages = [new RemoteQueuedMessage { Id = Guid.NewGuid(), Text = text, CanEdit = true, CanSteerNow = true }]
            });
            var view = new ChatDetailView { DataContext = shell };
            var window = new Window { Width = 360, Height = 780, Content = view };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var rows = view.GetVisualDescendants().OfType<ListBox>().Single(list => list.Name == "QueuedSendsList");
                Assert.True(rows.IsEffectivelyVisible);
                Assert.Equal(direction, rows.FlowDirection);
                Assert.Equal(title, Avalonia.Automation.AutomationProperties.GetName(rows));
                var buttons = rows.GetVisualDescendants().OfType<Button>().ToList();
                Assert.Equal([steer, edit, remove],
                    buttons.Select(Avalonia.Automation.AutomationProperties.GetName));
                Assert.All(buttons, button =>
                {
                    Assert.True(button.IsEffectivelyVisible);
                    Assert.True(button.IsEnabled);
                    Assert.True(button.Bounds.Width >= 44);
                    Assert.True(button.Bounds.Height >= 44);
                });
                Assert.Contains(rows.GetVisualDescendants().OfType<TextBlock>(), label => label.Text == text);
                Assert.Equal(text, Assert.Single(shell.Chat.QueuedMessages).Text);
                Assert.Empty(shell.Chat.PromptText);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("en", "Copy")]
    [InlineData("he", "העתקה")]
    [InlineData("es", "Copiar")]
    [InlineData("pt-BR", "Copiar")]
    [InlineData("zh-Hans", "复制")]
    [InlineData("de", "Kopieren")]
    [InlineData("fr", "Copier")]
    [InlineData("ja", "コピー")]
    [InlineData("ko", "복사")]
    [InlineData("ar", "نسخ")]
    [InlineData("ru", "Копировать")]
    public async Task PlanMarkdownUsesTheUiLanguageWithoutChangingItsContent(string language, string copy)
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            using var cultures = new CultureScope();
            var store = new MemorySettingsStore();
            store.Settings.Language = language;
            await using var shell = new MobileShellViewModel(store: store, post: action => action());
            const string content = "# Original plan\n\n```text\nKeep this code unchanged.\n```";
            var chatId = Guid.NewGuid();
            shell.IsPaired = true;
            shell.Chat.Reset(chatId, "Original chat");
            shell.Chat.ApplyTranscript(new RemoteTranscript { ChatId = chatId });
            shell.Chat.ApplyStatus(new RemoteChatStatus { ChatId = chatId, PlanContent = content });
            shell.Chat.IsPlanOpen = true;
            var view = new ChatDetailView { DataContext = shell };
            var window = new Window { Width = 412, Height = 892, Content = view };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var markdown = Assert.IsType<StrataMarkdown>(view.FindControl<StrataMarkdown>("PlanMarkdown"));
                Assert.Equal(language, markdown.InteractionLanguage);
                Assert.Equal(content, markdown.Markdown);
                Assert.Equal(content, shell.Chat.PlanContent);
                Assert.Contains(markdown.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == copy);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("en", "en", "Settings", FlowDirection.LeftToRight)]
    [InlineData("he", "he", "הגדרות", FlowDirection.RightToLeft)]
    [InlineData("he-IL", "he", "הגדרות", FlowDirection.RightToLeft)]
    [InlineData("es-MX", "es", "Configuración", FlowDirection.LeftToRight)]
    [InlineData("pt-BR", "pt-BR", "Configurações", FlowDirection.LeftToRight)]
    [InlineData("zh-CN", "zh-Hans", "设置", FlowDirection.LeftToRight)]
    [InlineData("zh-Hans", "zh-Hans", "设置", FlowDirection.LeftToRight)]
    [InlineData("de-DE", "de", "Einstellungen", FlowDirection.LeftToRight)]
    [InlineData("fr-CA", "fr", "Paramètres", FlowDirection.LeftToRight)]
    [InlineData("ja-JP", "ja", "設定", FlowDirection.LeftToRight)]
    [InlineData("ko-KR", "ko", "설정", FlowDirection.LeftToRight)]
    [InlineData("ar-SA", "ar", "الإعدادات", FlowDirection.RightToLeft)]
    [InlineData("ru-RU", "ru", "Настройки", FlowDirection.LeftToRight)]
    [InlineData("zh-TW", "en", "Settings", FlowDirection.LeftToRight)]
    [InlineData("unsupported", "en", "Settings", FlowDirection.LeftToRight)]
    public void StartupCultureSelectsResourcesAndBackgroundThreadDefaults(
        string requested, string expectedLanguage, string settings, FlowDirection direction)
    {
        using var cultures = new CultureScope();
        ChatSessionStrings.Load(requested);

        Assert.Equal(expectedLanguage, ChatSessionStrings.Language);
        Assert.Equal(expectedLanguage, CultureInfo.CurrentCulture.Name);
        Assert.Equal(expectedLanguage, CultureInfo.CurrentUICulture.Name);
        Assert.Equal(expectedLanguage, CultureInfo.DefaultThreadCurrentCulture?.Name);
        Assert.Equal(expectedLanguage, CultureInfo.DefaultThreadCurrentUICulture?.Name);
        Assert.Equal(direction, ChatSessionStrings.UiFlowDirection);
        Assert.Equal(settings, ChatSessionStrings.Get("Settings"));
        Assert.Equal(settings, new StrExtension("Settings").ProvideValue(null!));
        Assert.Equal("missing-mobile-key", ChatSessionStrings.Get("missing-mobile-key"));
    }

    [Theory]
    [InlineData("he")]
    [InlineData("es")]
    [InlineData("pt-BR")]
    [InlineData("zh-Hans")]
    [InlineData("de")]
    [InlineData("fr")]
    [InlineData("ja")]
    [InlineData("ko")]
    [InlineData("ar")]
    [InlineData("ru")]
    public void EmbeddedCatalogsHaveMatchingKeysAndValidFormatArguments(string language)
    {
        var manager = new ResourceManager(
            "Lumi.Mobile.Localization.ChatSessionStrings", typeof(ChatSessionStrings).Assembly);
        var english = ReadCatalog(manager, CultureInfo.InvariantCulture);
        var translated = ReadCatalog(manager, CultureInfo.GetCultureInfo(language));

        Assert.Contains("Settings", english.Keys);
        Assert.Contains("MobileTruncationNotice", english.Keys);
        Assert.Equal(english.Keys.Order(StringComparer.Ordinal), translated.Keys.Order(StringComparer.Ordinal));
        foreach (var (key, value) in english)
        {
            Assert.False(string.IsNullOrWhiteSpace(value), key);
            Assert.False(string.IsNullOrWhiteSpace(translated[key]), key);
            Assert.Equal(FormatArguments(value), FormatArguments(translated[key]));
            foreach (var localized in new[] { value, translated[key] })
            {
                var format = CompositeFormat.Parse(localized);
                var arguments = Enumerable.Repeat<object>(42, format.MinimumArgumentCount).ToArray();
                _ = string.Format(CultureInfo.InvariantCulture, localized, arguments);
            }
        }
    }

    [Theory]
    [InlineData("es")]
    [InlineData("pt-BR")]
    [InlineData("zh-Hans")]
    [InlineData("de")]
    [InlineData("fr")]
    [InlineData("ja")]
    [InlineData("ko")]
    [InlineData("ar")]
    [InlineData("ru")]
    public async Task AddedLanguagesPersistWithoutChangingDraftsAndApplyOnRestart(string language)
    {
        using var cultures = new CultureScope();
        var store = new MemorySettingsStore();
        await using (var shell = new MobileShellViewModel(store: store, post: action => action()))
        {
            shell.Chat.PromptText = "Keep this authored draft";
            shell.SelectLanguageCommand.Execute(language);
            Assert.Equal(language, store.Settings.Language);
            Assert.True(shell.LanguageRestartRequired);
            Assert.Equal("en", ChatSessionStrings.Language);
            Assert.Equal("Keep this authored draft", shell.Chat.PromptText);
        }

        await using var reopened = new MobileShellViewModel(store: store, post: action => action());
        Assert.Equal(language, ChatSessionStrings.Language);
        Assert.False(reopened.LanguageRestartRequired);
        Assert.NotEqual("Connect phone", reopened.Connect.PairActionText);
        Assert.NotEqual("High", MobileChatViewModel.EffortDisplay("high"));
        Assert.Equal("provider-defined", MobileChatViewModel.ContextDisplay("provider-defined"));
    }

    [Theory]
    [InlineData("es")]
    [InlineData("pt-BR")]
    [InlineData("zh-Hans")]
    [InlineData("de")]
    [InlineData("fr")]
    [InlineData("ja")]
    [InlineData("ko")]
    [InlineData("ar")]
    [InlineData("ru")]
    public async Task LanguageChoicesRenderAndWorkInSetupAndSettings(string language)
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            using var cultures = new CultureScope();
            var store = new MemorySettingsStore();
            store.Settings.Language = language;
            await using var shell = new MobileShellViewModel(store: store, post: action => action());
            var view = new MobileShellView { DataContext = shell };
            var window = new Window { Width = 360, Height = 780, Content = view };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var setup = view.FindControl<ConnectView>("ConnectPage")!;
                foreach (var caption in setup.FindControl<Grid>("SetupProgress")!.GetVisualDescendants().OfType<TextBlock>())
                {
                    Assert.Equal(TextWrapping.Wrap, caption.TextWrapping);
                    Assert.All(caption.TextLayout.TextLines,
                        line => Assert.True(line.WidthIncludingTrailingWhitespace <= caption.Bounds.Width + 1,
                            $"Setup step overflows in {language}: {caption.Text}"));
                }
                var picker = setup.FindControl<StrataComboBox>("SetupLanguagePicker")!;
                Assert.True(picker.IsEffectivelyVisible);
                Assert.InRange(picker.Bounds.Height, 48, 60);
                Assert.InRange(picker.TranslatePoint(new Avalonia.Point(picker.Bounds.Width, 0), view)!.Value.X,
                    0, view.Bounds.Width);
                Assert.Equal(ChatSessionStrings.AvailableLanguages.Select(option => option.DisplayName),
                    picker.ItemsSource!.Cast<string>());
                var nativeName = ChatSessionStrings.AvailableLanguages.Single(option => option.Code == language).DisplayName;
                Assert.Equal(nativeName, picker.SelectedItem);
                picker.IsDropDownOpen = true;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var popup = picker.GetVisualDescendants().OfType<Popup>().Single();
                Assert.True(popup.ShouldUseOverlayLayer);
                var options = popup.Child!.GetVisualDescendants().OfType<StrataComboBoxItem>()
                    .Where(option => option.IsEffectivelyVisible).ToArray();
                Assert.Equal(ChatSessionStrings.AvailableLanguages.Length, options.Length);
                Assert.All(options, option => Assert.True(option.Bounds.Height >= 48, option.Text));
                picker.IsDropDownOpen = false;

                shell.IsPaired = true;
                shell.Page = MobilePage.Settings;
                shell.OpenSettingsSectionCommand.Execute("Appearance");
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var settings = view.FindControl<MobileSettingsView>("SettingsPage")!;
                var choice = settings.GetVisualDescendants().OfType<StrataComboBox>().Single(box => box.Name == "SettingsLanguagePicker");
                Assert.True(choice.IsEffectivelyVisible);
                Assert.Equal(nativeName, choice.SelectedItem);
                shell.Chat.PromptText = "Unsent original content";
                choice.SelectedItem = "English";
                Assert.Equal("en", store.Settings.Language);
                Assert.True(shell.LanguageRestartRequired);
                Assert.Equal("Unsent original content", shell.Chat.PromptText);
                Assert.Equal(language, ChatSessionStrings.Language);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task RussianSetupAndAppearanceShowTranslatedInstructions()
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            using var cultures = new CultureScope();
            var store = new MemorySettingsStore();
            store.Settings.Language = "ru";
            await using var shell = new MobileShellViewModel(store: store, post: action => action());
            var view = new MobileShellView { DataContext = shell };
            var window = new Window { Width = 360, Height = 780, Content = view };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var setup = view.FindControl<ConnectView>("ConnectPage")!;
                Assert.Equal("Ваш Lumi всегда с вами.", setup.FindControl<TextBlock>("FindStepTitle")!.Text);
                var steps = setup.FindControl<Grid>("SetupProgress")!.GetVisualDescendants().OfType<TextBlock>()
                    .Select(text => text.Text).ToArray();
                Assert.Contains("1  Найдите компьютер", steps);
                Assert.Contains("2  Подключите телефон", steps);

                shell.IsPaired = true;
                shell.Page = MobilePage.Settings;
                shell.OpenSettingsSectionCommand.Execute("Appearance");
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var settings = view.FindControl<MobileSettingsView>("SettingsPage")!;
                Assert.Contains(settings.GetVisualDescendants().OfType<TextBlock>(), text =>
                    text.Text == "Сияние движется и дышит, пока Lumi думает или пишет. Расходует больше заряда батареи.");
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("en", "Update and discard", FlowDirection.LeftToRight)]
    [InlineData("he", "עדכון וויתור על שינויים", FlowDirection.RightToLeft)]
    public async Task WebAppUpdateConfirmationUsesTheUiLanguageAndKeepsTheDraft(
        string language, string expectedAction, FlowDirection direction)
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(async () =>
        {
            using var cultures = new CultureScope();
            var previousHost = MobilePlatformServices.HostEnvironment;
            MobilePlatformServices.HostEnvironment = new UpdateableWebHost();
            var store = new MemorySettingsStore();
            store.Settings.Language = language;
            await using var shell = new MobileShellViewModel(store: store, post: action => action());
            shell.IsPaired = true;
            shell.Chat.PromptText = "Keep this original draft";
            shell.WebAppUpdateState = WebAppUpdateState.Ready;
            shell.ApplyWebAppUpdateCommand.Execute(null);
            var view = new WebAppUpdateBannerView
            {
                DataContext = shell, FlowDirection = ChatSessionStrings.UiFlowDirection
            };
            var window = new Window { Width = 320, Height = 600, Content = view };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var confirm = view.FindControl<Button>("ConfirmWebAppUpdateButton")!;
                Assert.True(confirm.IsEffectivelyVisible);
                Assert.True(confirm.IsEffectivelyEnabled);
                Assert.Equal(expectedAction, Assert.IsType<TextBlock>(confirm.Content).Text);
                Assert.Equal(direction, confirm.FlowDirection);
                Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(),
                    text => text.Text == ChatSessionStrings.Get("UpdateDiscardHelp"));
                Assert.True(confirm.Bounds.Width >= 48 && confirm.Bounds.Height >= 48);
                Assert.True(confirm.TranslatePoint(new Avalonia.Point(confirm.Bounds.Width, 0), view)!.Value.X
                            <= view.Bounds.Width);
                shell.CancelWebAppUpdateCommand.Execute(null);
                Assert.False(shell.IsWebAppUpdateConfirmationOpen);
                Assert.Equal("Keep this original draft", shell.Chat.PromptText);
                Assert.False(shell.CanApplyWebAppUpdate);
            }
            finally
            {
                window.Close();
                MobilePlatformServices.HostEnvironment = previousHost;
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task LanguageChoiceIsSavedWithoutChangingTheLiveDraftAndAppliesOnRestart()
    {
        using var cultures = new CultureScope();
        var store = new MemorySettingsStore();
        await using (var shell = new MobileShellViewModel(store: store, post: action => action()))
        {
            shell.Chat.PromptText = "An unsent draft — טיוטה";
            shell.SelectLanguageCommand.Execute("he");

            Assert.Equal("he", store.Settings.Language);
            Assert.True(shell.IsHebrewLanguage);
            Assert.True(shell.LanguageRestartRequired);
            Assert.Equal("en", ChatSessionStrings.Language);
            Assert.Equal("An unsent draft — טיוטה", shell.Chat.PromptText);
            Assert.Equal("System", store.Settings.Theme);
        }

        await using var reopened = new MobileShellViewModel(store: store, post: action => action());
        Assert.Equal("he", ChatSessionStrings.Language);
        Assert.False(reopened.LanguageRestartRequired);
        Assert.Equal("חיבור הטלפון", reopened.Connect.PairActionText);
        Assert.Equal("כל השיחות", reopened.ProjectSwitcherTitle);
        Assert.Equal("לא נקראו", ChatSessionStrings.FilterStatus(ChatFilterStatus.Unread));
        Assert.Contains("כישורים", reopened.Library.SectionNames);
        Assert.Equal("גבוה", MobileChatViewModel.EffortDisplay("high"));
        Assert.Equal("ברירת מחדל", MobileChatViewModel.ContextDisplay("Default"));
        Assert.Equal("provider-defined", MobileChatViewModel.ContextDisplay("provider-defined"));
    }

    [Fact]
    public void GeneratedTruncationSuffixIsTranslatedOnlyAtThePresentationBoundary()
    {
        using var cultures = new CultureScope();
        var source = "User/model content stays exact." + RemoteProtocol.MobileTruncationMarker;
        ChatSessionStrings.Load("en");
        Assert.Equal(source, ChatSessionStrings.LocalizeMobileTruncation(source));

        ChatSessionStrings.Load("he");
        var expected = "User/model content stays exact.\n\n" + ChatSessionStrings.Get("MobileTruncationNotice");
        Assert.Equal(expected, ChatSessionStrings.LocalizeMobileTruncation(source));
        Assert.Null(ChatSessionStrings.LocalizeMobileTruncation(null));
        Assert.Equal(source + " not a generated suffix",
            ChatSessionStrings.LocalizeMobileTruncation(source + " not a generated suffix"));

        var item = new RemoteTranscriptItem
        {
            Id = "localized-display", Kind = RemoteProtocol.ItemKinds.Assistant,
            Text = source, InteractionLanguage = "en"
        };
        using var answer = new AssistantItemViewModel(item);
        Assert.Equal(source, item.Text);
        Assert.Equal(source, answer.SourceText);
        Assert.Equal(source, answer.Text);
        Assert.Equal("en", answer.InteractionLanguage);
        Assert.Contains(ChatSessionStrings.Get("MobileTruncationNotice"), answer.SelectionText);
    }

    [Fact]
    public void JobWakeFallbacksAreLocalizedButActualJobNamesAreNot()
    {
        using var cultures = new CultureScope();
        ChatSessionStrings.Load("he");
        using var fallback = new JobWakeItemViewModel(new RemoteTranscriptItem
        {
            Id = "wake-fallback", Kind = RemoteProtocol.ItemKinds.User, Text = ""
        });
        Assert.Equal("משימת רקע", fallback.JobName);
        Assert.Equal("התקבל אות השכמה.", fallback.BodyText);

        using var named = new JobWakeItemViewModel(new RemoteTranscriptItem
        {
            Id = "wake-named", Kind = RemoteProtocol.ItemKinds.User,
            Author = "Lumi Job - Keep my English job name", Text = ""
        });
        Assert.Equal("Keep my English job name", named.JobName);
    }


    [Theory]
    [InlineData("en", "The request was declined", "This invitation has expired")]
    [InlineData("he", "הבקשה נדחתה", "תוקף ההזמנה פג")]
    public async Task PairingFailuresUseTheRequestingDevicesLanguage(string language, string declined, string expired)
    {
        using var cultures = new CultureScope();
        ChatSessionStrings.Load(language);
        await using var desktop = new FakeLumiDesktop { PairingCode = null };
        desktop.Start();
        await using var client = new LumiRemoteClient("phone", "Test phone");
        var response = await client.ExchangePairingAsync(desktop.BaseUrl, RemotePairMethod.Wait, new string('A', 64), default);
        Assert.StartsWith(declined, response.Error);
        response = await client.ExchangePairingAsync(desktop.BaseUrl, RemotePairMethod.Invitation, new string('B', 64), default);
        Assert.StartsWith(expired, response.Error);
        Assert.Null(client.Token);
    }

    [Theory]
    [InlineData("en", "Enter a valid computer address.")]
    [InlineData("he", "יש להזין כתובת מחשב תקינה.")]
    public async Task MalformedManualAddressUsesLocalizedErrorWithoutContactingOrPairing(
        string language, string expectedError)
    {
        using var cultures = new CultureScope();
        var store = new MemorySettingsStore();
        store.Settings.Language = language;
        var handler = new UnexpectedRequestHandler();
        var client = new LumiRemoteClient("localization-test", "Test phone", handler);
        await using var shell = new MobileShellViewModel(client: client, store: store, post: action => action());
        var originalBaseUrl = client.BaseUrl;
        var originalToken = client.Token;
        shell.Connect.ManualAddress = "not a valid address";

        await shell.Connect.ConnectManuallyCommand.ExecuteAsync(null);

        Assert.Equal(expectedError, shell.Connect.ErrorText);
        Assert.Equal(0, handler.RequestCount);
        Assert.True(shell.Connect.IsFindStep);
        Assert.Null(shell.Connect.StatusText);
        Assert.False(shell.IsPaired);
        Assert.Equal(originalBaseUrl, client.BaseUrl);
        Assert.Equal(originalToken, client.Token);
        Assert.Empty(store.Settings.BaseUrl);
        Assert.Empty(store.Settings.Token);
    }

    private static Dictionary<string, string> ReadCatalog(ResourceManager manager, CultureInfo culture)
    {
        var set = manager.GetResourceSet(culture, createIfNotExists: true, tryParents: false);
        Assert.NotNull(set);
        return set!.Cast<DictionaryEntry>().ToDictionary(
            entry => (string)entry.Key, entry => Assert.IsType<string>(entry.Value), StringComparer.Ordinal);
    }

    private static string[] FormatArguments(string value) =>
        Regex.Matches(value, @"(?<!\{)\{(\d+)(?:[^{}]*)\}(?!\})")
            .Select(match => match.Value).Order(StringComparer.Ordinal).ToArray();

    private sealed class MemorySettingsStore : IMobileSettingsStore
    {
        public MobileConnectionSettings Settings { get; private set; } = new()
        {
            DeviceId = "localization-test", DeviceName = "Test phone", Language = "en"
        };
        public MobileConnectionSettings Load() => Settings;
        public void Save(MobileConnectionSettings settings) => Settings = settings;
    }

    private sealed class UnexpectedRequestHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            throw new InvalidOperationException("Malformed addresses must not issue requests.");
        }
    }

    private sealed class UpdateableWebHost : IMobileHostEnvironment
    {
        public bool HasFixedEndpoint => true;
        public string? FixedBaseUrl => "https://lumi.test";
        public string FixedEndpointName => "Test PC";
        public Action? ApplyWebAppUpdate => () => { };
    }

    private sealed class CultureScope : IDisposable
    {
        private readonly CultureInfo _culture = CultureInfo.CurrentCulture;
        private readonly CultureInfo _uiCulture = CultureInfo.CurrentUICulture;
        private readonly CultureInfo? _defaultCulture = CultureInfo.DefaultThreadCurrentCulture;
        private readonly CultureInfo? _defaultUiCulture = CultureInfo.DefaultThreadCurrentUICulture;

        public void Dispose()
        {
            CultureInfo.CurrentCulture = _culture;
            CultureInfo.CurrentUICulture = _uiCulture;
            CultureInfo.DefaultThreadCurrentCulture = _defaultCulture;
            CultureInfo.DefaultThreadCurrentUICulture = _defaultUiCulture;
        }
    }
}
