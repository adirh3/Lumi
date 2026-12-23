#if WINDOWS
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.Sources;
using Lumi.ViewModels;
using Lumi.Views;
using Xunit;
using static Lumi.Tests.SourceTests;

namespace Lumi.Tests;

/// <summary>The Sources page and the job editor as the user meets them, in the app's own window.</summary>
[Collection("Headless UI")]
public sealed class SourcePageTests
{
    [Theory]
    [InlineData("en")]
    [InlineData("he")]
    public async Task TheSourcesPageHandsAnAccountToANewJobAndOnlyPreviewReadsTheSite(string language)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load(language);
            SourceConnection home = new(Guid.NewGuid(), "gmail", "home@example.com", "/mail/u/0/"), work = new(Guid.NewGuid(), "gmail", "work@example.com", "/mail/u/1/");
            var receipts = new BackgroundJob { Name = "Receipts", TriggerType = "source", IsEnabled = false, Watch = new(Guid.NewGuid(), [new(home.Id, "search")]) };
            var store = new DataStore(new AppData
            {
                Settings = new() { IsOnboarded = true, AutoSaveChats = false, EnableMemoryAutoSave = false },
                Chats = [new() { Title = "Feedback" }], Sources = [Tickets], SourceConnections = [home, work], BackgroundJobs = [receipts]
            }, Path.Combine(TestProfile.Root, Guid.NewGuid().ToString("N")));
            var browser = new FakeSourceBrowser(call =>
            {
                Assert.Equal((work.Id, """{"query":"subject:Lumi"}"""), (call.ConnectionId, call.Args));
                return System.Text.Json.JsonElement.Parse("""{"items": [{"key": "t1", "fields": {"subject": "Lumi feedback"}}], "complete": false}""");
            });
            using var jobs = new BackgroundJobService(store, new ChatEventHub(), (_, _, _) => throw new InvalidOperationException("Nothing here may wake a chat."))
                { Sources = new(new(store), browser) };
            using var main = new MainViewModel(store, TestCopilot.Shared, new UpdateService(), backgroundJobService: jobs,
                startBackgroundJobs: false, initializeCopilotOnStartup: false);
            var window = new MainWindow { DataContext = main, Width = 1120, Height = 820 };
            try
            {
                window.Show();
                main.SelectedNavIndex = MainViewModel.SourcesNavIndex;
                await Settle();
                Press(All<Button>("SourceCard").Single(card => card.CommandParameter is "gmail"));
                await Settle();
                Assert.Equal("gmail", main.SourcesVM.OpenId);
                Assert.True(await main.TryNavigateHistoryAsync(-1));
                Assert.True(main.SourcesVM.ShowOverview);
                Assert.True(await main.TryNavigateHistoryAsync(1));
                await Settle();
                var search = Loc.Get("Sources_Can_search");
                Assert.Equal(language == "en", search == Loc.GetEnglish("Sources_Can_search"));
                Assert.Contains(All<ItemsControl>("SourceAbilities").Single().GetVisualDescendants().OfType<TextBlock>(), text => text.Text == search);
                // Gmail is built in, so there is nothing to edit or delete.
                Assert.False(One<Button>("SourceEdit").IsEffectivelyVisible || One<Button>("SourceDelete").IsEffectivelyVisible);
                Assert.Same(receipts, One<Button>("SourceJob").CommandParameter);
                // Choosing another account asks about that one, and a refresh keeps it.
                One<ComboBox>("SourceAccounts").SelectedIndex = 1;
                main.SourcesVM.RequestDisconnectCommand.Execute(null);
                await Settle();
                Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == Loc.Get("Sources_Disconnect", work.Account));
                main.SourcesVM.CancelDisconnectCommand.Execute(null);
                main.SourcesVM.Refresh();
                await Settle();
                Assert.Equal(work, main.SourcesVM.Account);

                Press(One<Button>("SourceCreateJob"));
                await Settle();
                Assert.True(One<RadioButton>("JobsSourceTrigger").IsChecked);
                Assert.Equal((work.Id, "search", 5), (main.JobsVM.SourceFeeds.Single().List!.ConnectionId, main.JobsVM.SourceFeeds.Single().List!.Operation, main.JobsVM.EditIntervalMinutes));
                One<TextBox>("SourceInput").Text = "subject:Lumi";
                Press(One<Button>("SourceAddCondition"));
                await Settle();
                One<ComboBox>("SourceConditionField").SelectedIndex = 5;
                await Settle();
                Assert.Equal((0, Loc.Get("Sources_Equals")), (One<ComboBox>("SourceConditionOperator").SelectedIndex, One<ComboBox>("SourceConditionOperator").SelectedItem));
                Assert.Equal(("Attachment", $"Attachment {Loc.Get("Sources_Equals")}"),
                    (AutomationProperties.GetName(One<ComboBox>("SourceConditionOperator")), AutomationProperties.GetName(One<TextBox>("SourceConditionValue"))));
                Press(One<Button>("SourceConditionRemove"));
                await Settle();
                Assert.Empty(All<ComboBox>("SourceConditionField"));
                Assert.Equal(0, browser.Reads);
                await Assert.IsAssignableFrom<IAsyncRelayCommand>(One<Button>("JobsPreviewSources").Command).ExecuteAsync(null);
                Assert.Equal(1, browser.Reads);
                Assert.Equal($"{Loc.Get("Sources_PartialMatches", 1, 1)}\nLumi feedback", One<SelectableTextBlock>("JobsSourcePreview").Text);

                // A source of the user's own can be removed. Its page asks first.
                main.SelectedNavIndex = MainViewModel.SourcesNavIndex;
                main.SourcesVM.ShowCommand.Execute("tickets");
                await Settle();
                Press(One<Button>("SourceDelete"));
                await Settle();
                Assert.Contains("Support tickets", main.SourcesVM.DeleteQuestion);
                Press(One<Button>("SourceConfirmDelete"));
                await Settle();
                Assert.Empty(store.Data.Sources);
                Assert.True(main.SourcesVM.ShowOverview);
            }
            finally
            {
                window.Close();
                Loc.Load("en");
            }

            async Task Settle()
            {
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
                window.UpdateLayout();
            }

            T[] All<T>(string name) where T : Control => [.. window.GetVisualDescendants().OfType<T>().Where(control => control.Name == name)];
            T One<T>(string name) where T : Control => Assert.Single(All<T>(name));
            static void Press(Button button) => button.Command!.Execute(button.CommandParameter);
        }, CancellationToken.None);
    }
}
#endif
