using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using Lumi.Views;
using Xunit;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class ChatSidebarHoverTests
{
    [Theory]
    [InlineData("en", "Latest reply", "No assistant reply yet.", "Asking you a question", "New reply", "Up to date")]
    [InlineData("he", "התשובה האחרונה", "עדיין אין תשובה מהעוזר.", "שואל אותך שאלה", "תשובה חדשה", "מעודכן")]
    public async Task HoverPreviewsOnlyThePointedChatWithoutOpeningIt(
        string language, string latestReply, string noReply, string asking, string newReply, string upToDate)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load(language);
            var project = new Project { Name = "Blog" };
            var tag = new ChatTag { Name = "Review" };
            var answered = new Chat
            {
                Title = "Deploy the blog",
                ProjectId = project.Id,
                TagId = tag.Id,
                HasUnreadMessages = true,
                Messages =
                [
                    new() { Role = "user", Content = "Can you check this?" },
                    new() { Role = "assistant", Content = "**DNS switched.** Waiting for the certificate." },
                ],
            };
            var unanswered = new Chat
            {
                Title = "Investigate the warning",
                Messages = [new() { Role = "user", Content = "Is this warning new?" }],
            };
            var data = new AppData
            {
                Settings = new UserSettings { IsOnboarded = true, AutoSaveChats = false, ShowAnimations = false },
                Projects = [project],
                ChatTags = [tag],
                Chats = [answered, unanswered],
            };
            using var vm = new MainViewModel(new DataStore(data), TestCopilot.Shared, new UpdateService(),
                startBackgroundJobs: false, initializeCopilotOnStartup: false);
            var window = new MainWindow
            {
                DataContext = vm,
                Width = 1100,
                Height = 820,
                FlowDirection = Loc.IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
            };

            window.Show();
            try
            {
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                window.UpdateLayout();
                var activeChat = vm.ChatVM.CurrentChat;
                var preview = window.FindControl<Popup>("ChatHoverPreview")!;
                var card = window.FindControl<Border>("ChatHoverCard")!;
                var excerpt = window.FindControl<TextBlock>("ChatHoverReplyText")!;
                var status = window.FindControl<TextBlock>("ChatHoverStatus")!;

                ListBoxItem RowFor(Chat chat) => window.GetVisualDescendants().OfType<ListBoxItem>()
                    .Single(item => ReferenceEquals(item.DataContext, chat));

                Point RowPoint(Chat chat)
                {
                    var row = RowFor(chat);
                    return row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window)!.Value;
                }

                async Task WaitFor(Func<bool> condition)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                    while (!condition())
                        await Task.Delay(20, timeout.Token);
                }

                async Task RenderCardAsync()
                {
                    for (var frame = 0; frame < 2; frame++)
                    {
                        using var bitmap = window.CaptureRenderedFrame();
                        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    }
                }

                window.MouseMove(RowPoint(answered));
                Assert.False(preview.IsOpen);
                window.MouseMove(RowPoint(unanswered));
                await WaitFor(() => preview.IsOpen);
                Assert.Same(unanswered, preview.PlacementTarget!.DataContext);
                Assert.Equal(noReply, excerpt.Text);
                await RenderCardAsync();

                window.MouseMove(RowPoint(answered));
                // Passing over a row doesn't move an open card; resting on it does.
                Assert.True(preview.IsOpen);
                Assert.Same(unanswered, preview.PlacementTarget!.DataContext);
                await WaitFor(() => preview.IsOpen && preview.PlacementTarget?.DataContext == answered);
                Assert.Same(answered, preview.PlacementTarget!.DataContext);
                Assert.Equal("DNS switched. Waiting for the certificate.", excerpt.Text);
                Assert.Contains(card.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == latestReply);
                Assert.Equal(newReply, status.Text);
                Assert.Same(activeChat, vm.ChatVM.CurrentChat);
                Assert.True(answered.HasUnreadMessages);

                answered.IsAwaitingInput = true;
                await WaitFor(() => status.Text == asking);
                Assert.Equal(ChatListState.NeedsYouNow, answered.ListState);
                answered.IsAwaitingInput = false;
                answered.IsRunning = true;
                // While it works, the card says what on.
                await WaitFor(() => excerpt.Text == "Can you check this?");
                answered.Messages.Add(new ChatMessage { Role = "assistant", Content = "The certificate is ready." });
                answered.IsRunning = false;
                await WaitFor(() => excerpt.Text == "The certificate is ready.");
                Assert.True(preview.IsOpen);
                Assert.Equal(newReply, status.Text);

                // The pointer can travel into the card and act there without the card closing.
                await RenderCardAsync();
                var badge = RowFor(answered).GetVisualDescendants().OfType<Border>().Single(b => b.Name == "ProjectBadge");
                window.MouseMove(badge.TranslatePoint(new Point(badge.Bounds.Width / 2, badge.Bounds.Height / 2), window)!.Value);
                Assert.True(preview.IsOpen);
                var pin = RowFor(answered).GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ChatPinButton");
                Assert.True(pin.IsEffectivelyVisible);
                window.MouseMove(pin.TranslatePoint(new Point(pin.Bounds.Width / 2, pin.Bounds.Height / 2), window)!.Value);
                Assert.True(preview.IsOpen, "The pin is on the way to the card.");
                window.MouseMove(card.TranslatePoint(new Point(card.Bounds.Width / 2, 8), window)!.Value);
                await Task.Delay(450);
                Assert.True(preview.IsOpen);
                var markRead = window.FindControl<Button>("ChatHoverMarkReadAction")!;
                Assert.True(markRead.IsEffectivelyVisible);
                markRead.Command!.Execute(markRead.CommandParameter);
                Assert.False(answered.HasUnreadMessages);
                await WaitFor(() => status.Text == upToDate);
                Assert.True(preview.IsOpen);
                Assert.Same(activeChat, vm.ChatVM.CurrentChat);

                var anchor = Assert.IsAssignableFrom<Control>(preview.PlacementTarget);
                await RenderCardAsync();
                var position = card.PointToScreen(default);

                window.MouseMove(new Point(window.Bounds.Width / 2, 60));
                await WaitFor(() => !preview.IsOpen);
                Assert.Same(anchor, preview.PlacementTarget);
                Assert.Equal("The certificate is ready.", excerpt.Text);
                using (window.CaptureRenderedFrame())
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Assert.True(card.IsAttachedToVisualTree(), "The position is checked during the exit animation.");
                Assert.Equal(position, card.PointToScreen(default));

                // Reproduce a new hover being displayed before the previous host has finished fading.
                var replacement = RowFor(unanswered);
                preview.PlacementTarget = replacement;
                Assert.False(card.IsAttachedToVisualTree());
                preview.IsOpen = true;
                await RenderCardAsync();
                Assert.Same(replacement, preview.PlacementTarget);

                preview.IsOpen = false;
                await WaitFor(() => !card.IsAttachedToVisualTree() && preview.PlacementTarget is null);
                Assert.Null(card.DataContext);

                // In Compact the card is also where keyboard users find the project and tag.
                vm.SettingsVM.IsCompactDensity = true;
                window.UpdateLayout();
                Assert.True(RowFor(answered).Focus(NavigationMethod.Tab));
                await WaitFor(() => preview.IsOpen);
                await RenderCardAsync();
                var context = window.FindControl<TextBlock>("ChatHoverContext")!;
                Assert.True(context.IsEffectivelyVisible);
                Assert.Contains("Blog · Review", context.Text);
                Assert.Same(activeChat, vm.ChatVM.CurrentChat);
                Assert.True(window.FindControl<Button>("SidebarNewChatButton")!.Focus(NavigationMethod.Tab));
                await WaitFor(() => !preview.IsOpen);

                vm.SelectChat(unanswered, false, true);
                Assert.True(RowFor(answered).Focus(NavigationMethod.Tab));
                await Task.Delay(650);
                Assert.False(preview.IsOpen);
                Assert.Same(activeChat, vm.ChatVM.CurrentChat);
                vm.CancelChatSelectionCommand.Execute(null);
            }
            finally
            {
                window.Close();
                Loc.Load("en");
            }
        }, CancellationToken.None);
    }
}
