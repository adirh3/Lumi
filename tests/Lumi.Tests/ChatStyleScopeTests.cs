using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.UI;
using Lumi.ViewModels;
using Lumi.Views;
using Lumi.Views.Controls;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class ChatStyleScopeTests
{
    [Fact]
    public Task OnlyTranscriptSearchButtonsSuppressTheirAurora() => WithWindow((window, chat) =>
    {
        var foreign = new Button { Content = "Other action", Classes = { "search-nav" } };
        chat.FindControl<Panel>("ChatPanel")!.Children.Add(foreign);
        var shortcut = new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.F,
            KeyModifiers = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control
        };
        chat.RaiseEvent(shortcut);
        Pump(window);

        Assert.True(shortcut.Handled);
        foreach (var name in new[] { "SearchPrevBtn", "SearchNextBtn", "SearchCloseBtn" })
        {
            var button = chat.FindControl<Button>(name)!;
            Assert.True(button.IsEffectivelyVisible);
            Assert.False(Aurora(button).IsVisible);
        }
        Assert.True(Aurora(foreign).IsVisible);

        chat.FindControl<Button>("SearchCloseBtn")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Pump(window);
        Assert.False(chat.FindControl<Border>("SearchBar")!.IsEffectivelyVisible);

        static Border Aurora(Button button) => button.GetVisualDescendants().OfType<Border>()
            .Single(border => border.Name == "PART_Aurora");
    });

    [Fact]
    public Task SenderHover_FitsInsideTheBubbleWithoutClippingItsCorners() => WithWindowAsync(async (window, chat) =>
    {
        window.FindControl<Border>("AgentDebugMap")!.IsVisible = false;
        var model = Assert.IsType<ChatViewModel>(chat.DataContext);
        var conversation = new Chat { Title = "Worker" };
        conversation.Messages.Add(new ChatMessage
        {
            Role = "user", Author = Remote.Protocol.RemoteChatSender.AuthorFor("Manager"), Content = "Check the notes."
        });
        await model.LoadChatAsync(conversation);
        var panel = chat.FindControl<TranscriptViewport>("Transcript")!;
        await RenderUntilAsync(window, () => !chat.IsChatSurfaceLoading && !panel.HasPendingWork);
        var sender = panel.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "MessageSender");
        var wash = sender.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_Wash");
        window.MouseMove(wash.TranslatePoint(new Point(2, wash.Bounds.Height / 2), window)!.Value);
        Pump(window);
        Assert.True(sender.IsPointerOver);
        Assert.True(wash.CornerRadius.TopLeft > 0);
        foreach (var parent in wash.GetVisualAncestors().TakeWhile(v => v is not StrataChatMessage))
        {
            if (!parent.ClipToBounds && parent is not Border { Name: "PART_Bubble" })
                continue;
            var bounds = new Rect(wash.TranslatePoint(default, parent)!.Value, wash.Bounds.Size);
            Assert.True(new Rect(parent.Bounds.Size).Contains(bounds), $"{parent} clips {bounds} to {parent.Bounds.Size}");
        }
        var main = Assert.IsType<MainViewModel>(window.DataContext);
        var manager = main.ChatGroups.SelectMany(group => group.Chats).Single(row => row.Title == "Manager");
        Assert.True(await main.DeleteChatKeepingWorktreeAsync(manager));
        Pump(window);
        var deleted = panel.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "MessageSender");
        Assert.False(deleted.IsEffectivelyEnabled);
        Assert.Equal("From a deleted chat", Assert.IsType<MessageSenderItem>(deleted.DataContext).Caption);
    }, data => data.Chats.Add(new Chat { Title = "Manager" }));

    [Fact]
    public Task OrdinaryPrompt_BuildsEditAndSteerDetailsOnlyWhenRequested() => WithWindowAsync(async (window, chat) =>
    {
        var model = Assert.IsType<ChatViewModel>(chat.DataContext);
        var conversation = new Chat { Title = "Message details" };
        conversation.Messages.AddRange([
            new ChatMessage { Role = "user", Content = "Show the daily totals" },
            new ChatMessage { Role = "reasoning", Content = "Read both columns." },
            new ChatMessage { Role = "assistant", Content = "**Totals**\n\n| Day | Count |\n|---|---|\n| Mon | 20 |\n\n```csharp\nreturn 20;\n```" }
        ]);
        await model.LoadChatAsync(conversation);
        var panel = chat.FindControl<TranscriptViewport>("Transcript")!;
        await RenderUntilAsync(window, () => !chat.IsChatSurfaceLoading && !panel.HasPendingWork);
        var prompt = panel.GetVisualDescendants().OfType<StrataChatMessage>().Single(m => m.Role == StrataChatRole.User);
        var user = Assert.IsType<UserMessageItem>(prompt.DataContext);
        var parts = panel.GetVisualDescendants().OfType<Control>();
        Assert.DoesNotContain(parts, c => c.Name is "EditSourceMarker" or "SteerBadge" or "SteerSendNow" or "SteerActions" or "PART_EditBox");
        var foreignAction = new Button { Classes = { "steer-icon" } };
        chat.FindControl<Panel>("ChatPanel")!.Children.Add(foreignAction);

        user.UpdateEditState(user.Message.Id, isBusy: false);
        Pump(window);
        Assert.True(parts.Single(c => c.Name == "EditSourceMarker").IsEffectivelyVisible);
        user.UpdateEditState(null, isBusy: false);
        user.Source.SteerState = MessageSteerState.Steering;
        Pump(window);
        Assert.DoesNotContain(parts, c => c.Name == "EditSourceMarker" && c.IsEffectivelyVisible);
        var send = Assert.IsType<Button>(parts.Single(c => c.Name == "SteerSendNow"));
        Assert.True(send.IsEffectivelyVisible);
        Assert.Same(user.SendNowCommand, send.Command);
        var badge = Assert.IsType<Border>(parts.Single(c => c.Name == "SteerBadge"));
        Assert.Contains("steering", badge.Classes);
        var actions = parts.OfType<Button>().Where(c => c.Name is "SteerEdit" or "SteerMoveToQueue" or "SteerCancel").ToArray();
        Assert.Equal(3, actions.Length);
        Assert.Same(user.EditSteerCommand, actions[0].Command);
        Assert.Same(user.QueueSteerCommand, actions[1].Command);
        Assert.Same(user.CancelSteerCommand, actions[2].Command);
        Assert.All(actions, action =>
        {
            Assert.True(action.IsEffectivelyVisible);
            Assert.Equal((double)window.FindResource("Size.BarIconAction")!, action.Width);
        });
        Assert.True(double.IsNaN(foreignAction.Width));
        user.Source.SteerState = MessageSteerState.Steered;
        Pump(window);
        Assert.False(send.IsEffectivelyVisible);
        Assert.All(actions, action => Assert.False(action.IsEffectivelyVisible));
        Assert.Contains("delivered", badge.Classes);
        Assert.Same(user, prompt.DataContext);
    });

    [Fact]
    public Task TranscriptDetailsStayWithTheirPartsAndKeepTheirPresentation() => WithWindow((window, chat) =>
    {
        var foreignText = new TextBlock { Text = "Unrelated output", Classes = { "console-text" } };
        var foreign = new Border
        {
            Classes = { "transcript-well", "transcript-error", "source-initial", "single-step-line", "agent-cluster-avatar" },
            Child = foreignText,
        };
        var scope = new StackPanel { Name = "Transcript", Children = { foreign } };
        var terminal = new SingleToolItem(new TerminalPreviewItem("Command", "echo fixture", StrataAiToolCallStatus.Completed)
        {
            Output = "Fixture output"
        }) { IsExpanded = true };
        var details = new SingleToolItem(new ToolCallItem("Read", StrataAiToolCallStatus.Completed)
        {
            InputParameters = "**Path:** fixture.cs"
        }) { IsExpanded = true };
        foreach (var item in new TranscriptItem[] { terminal, details, new ErrorMessageItem("Fixture error") })
        {
            var view = chat.DataTemplates.Single(template => template.Match(item)).Build(item)!;
            view.DataContext = item;
            scope.Children.Add(view);
        }
        var panel = chat.FindControl<Panel>("ChatPanel")!;
        panel.IsVisible = true;
        panel.Children.Add(scope);
        Pump(window);

        Assert.Null(foreign.Background);
        Assert.Null(foreign.BorderBrush);
        Assert.Equal(default, foreign.Padding);
        var wells = scope.GetVisualDescendants().OfType<Border>()
            .Where(control => control.Name is "SingleToolConsole" or "SingleToolDetails").ToArray();
        Assert.Equal(4, wells.Length);
        Assert.All(wells, well =>
        {
            Assert.Equal(new Thickness(12, 10, 12, 11), well.Padding);
            AssertBrush(well, "Brush.GlassWell", well.Background);
        });
        var console = wells.Single(control => control.Name == "SingleToolConsole" && control.IsVisible);
        var output = console.GetVisualDescendants().OfType<TextBlock>().Last();
        Assert.Equal(TextWrapping.Wrap, output.TextWrapping);
        Assert.NotEqual(output.FontFamily, foreignText.FontFamily);
        var error = scope.GetVisualDescendants().OfType<Border>().Single(control => control.Name == "TranscriptError");
        AssertBrush(error, "Brush.GlassFill", error.Background);
    });

    [Fact]
    public Task RunInspectorChromeDoesNotStyleUnrelatedRunContent() => WithWindow((_, chat) =>
    {
        var model = Assert.IsType<ChatViewModel>(chat.DataContext);
        model.SelectedSubagentRun = new SubagentToolCallItem("Reviewer", StrataAiToolCallStatus.Completed)
        {
            Prompt = new string('x', 400),
            StartedAt = DateTimeOffset.Now.AddMinutes(-2),
        };
        var view = new SubagentRunView { DataContext = model };
        var foreign = new Border { Classes = { "run-well", "run-task", "run-error" } };
        ((Panel)view.Content!).Children.Add(foreign);
        var window = new Window { Width = 700, Height = 600, Content = view };
        window.Show();
        try
        {
            Pump(window);
            Assert.Null(foreign.Background);
            Assert.Equal(default, foreign.Padding);
            var task = view.GetVisualDescendants().OfType<Border>().Single(control => control.Name == "RunTaskCard");
            Assert.Equal(new Thickness(13, 10, 13, 12), task.Padding);
            var heading = view.GetVisualDescendants().OfType<Grid>().Single(control => control.Name == "RunTaskHeading")
                .GetVisualDescendants().OfType<TextBlock>().Single(control => control.Classes.Contains("run-kicker"));
            Assert.Equal(11.5, heading.FontSize);
            AssertBrush(heading, "Brush.TextSecondary", heading.Foreground);
        }
        finally
        {
            window.Close();
            model.SelectedSubagentRun = null;
        }
    });

    [Fact]
    public Task HeaderAndVoiceHelpersStayWithTheirNamedOwners() => WithWindow((window, chat) =>
    {
        var foreignText = new TextBlock { Text = "Unrelated content", Classes = { "header-pill-text", "voice-title" } };
        var foreignBorder = new Border { Classes = { "header-tools", "voice-tile" }, Child = foreignText };
        chat.FindControl<Panel>("ChatPanel")!.Children.Add(foreignBorder);
        var header = chat.FindControl<Panel>("ChatHeaderLayer")!;
        header.IsVisible = true;
        var headerText = new TextBlock { Text = "Header", Classes = { "header-pill-text" } };
        header.Children.Add(headerText);
        var voice = chat.Named<Border>("VoiceSetupCard");
        voice.IsVisible = true;
        Pump(window);

        Assert.Null(foreignBorder.Background);
        Assert.Equal(FontWeight.Normal, foreignText.FontWeight);
        Assert.Equal(12.5, headerText.FontSize);
        AssertBrush(headerText, "Brush.TextSecondary", headerText.Foreground);
        var voiceTitle = voice.GetVisualDescendants().OfType<TextBlock>()
            .Single(control => control.Classes.Contains("voice-title"));
        Assert.Equal(13, voiceTitle.FontSize);
        Assert.Equal(FontWeight.SemiBold, voiceTitle.FontWeight);
        AssertBrush(voiceTitle, "Brush.TextPrimary", voiceTitle.Foreground);
    });

    [Fact]
    public Task ContextPopupKeepsItsCardAndGaugeStyles() => WithWindow((window, chat) =>
    {
        var button = chat.FindControl<Button>("ContextWindowButton")!;
        button.IsVisible = true;
        Pump(window);
        var flyout = Assert.IsType<Flyout>(button.Flyout);
        flyout.ShowAt(button);
        try
        {
            Pump(window);
            var content = Assert.IsAssignableFrom<Control>(flyout.Content);
            var gauge = Assert.Single(content.GetVisualDescendants().OfType<ContextGauge>());
            Assert.Equal(16, gauge.Width);
            Assert.Equal(16, gauge.Height);
            var title = content.GetVisualDescendants().OfType<TextBlock>()
                .Single(control => control.Classes.Contains("header-card-title"));
            Assert.Equal(14.5, title.FontSize);
            AssertBrush(title, "Brush.TextPrimary", title.Foreground);
        }
        finally
        {
            flyout.Hide();
            Pump(window);
        }
    });

    /// <summary>The chip is shared with the phone; what a file on this computer can do is added here.</summary>
    [Fact]
    public Task AFileInAMessageDragsOutAndHasItsMenu() => WithWindowAsync(async (window, chat) =>
    {
        var path = Path.Combine(TestProfile.Root, "Budget.md");
        await File.WriteAllTextAsync(path, "# Budget");
        var conversation = new Chat { Title = "A file" };
        conversation.Messages.Add(new ChatMessage { Role = "user", Content = "Check this", Attachments = [path] });
        await Assert.IsType<ChatViewModel>(chat.DataContext).LoadChatAsync(conversation);
        var panel = chat.FindControl<TranscriptViewport>("Transcript")!;
        await RenderUntilAsync(window, () => !chat.IsChatSurfaceLoading && !panel.HasPendingWork);

        var chip = Assert.Single(panel.GetVisualDescendants().OfType<StrataFileAttachment>());
        Assert.Equal("Budget.md", chip.FileName);
        Assert.Equal(path, FileDrag.GetFilePath(chip));
        var menu = chip.ContextMenu!;
        menu.Open(chip);
        Pump(window);
        var file = Assert.IsType<FileAttachmentItem>(chip.DataContext);
        Assert.Equal([file.OpenCommand, file.ShowInFolderCommand, file.CopyCommand, file.CopyPathCommand, file.CopyNameCommand],
            menu.Items.OfType<MenuItem>().Select(item => item.Command));
        menu.Close();
    });

    [Fact]
    public Task SurfaceStylesStayWithTheirOwnersIncludingTheDerivedTranscriptControl() => WithWindow((window, chat) =>
    {
        var unrelated = new Border { Classes = { "project-switcher-surface", "launchpad-card" } };
        var header = chat.FindControl<Panel>("ChatHeaderLayer")!;
        header.IsVisible = true;
        header.Children.Add(unrelated);
        Pump(window);
        Assert.Null(unrelated.Background);
        Assert.Null(unrelated.BorderBrush);

        var turn = new TranscriptTurn("style-ownership");
        turn.Items.Add(new JobWakeItem(new ChatMessageViewModel(new ChatMessage
        {
            Role = "user", Author = "Lumi Job - Style check", Content = "A scheduled wake.",
        }), showTimestamps: false));
        var transcript = chat.FindControl<TranscriptViewport>("Transcript")!;
        Assert.IsType<ChatViewModel>(chat.DataContext).TranscriptTurns.Add(turn);
        Pump(window);
        var card = transcript.GetVisualDescendants().OfType<Border>()
            .Single(control => control.Classes.Contains("job-wake"));
        Assert.NotNull(card.Background);
        Assert.NotNull(card.BorderBrush);
        Assert.Equal(new CornerRadius(16), card.CornerRadius);
    });

    [Fact]
    public Task TheStartersRowKeepsItsStyles_NeverOutgrowsTheComposer_AndGathersTheRestIntoItsShelf() => WithWindowAsync(async (window, chat) =>
    {
        var model = Assert.IsType<ChatViewModel>(chat.DataContext);
        var launchpad = model.Launchpad;
        var setups = chat.FindControl<StackPanel>("LaunchpadSetups")!;
        var row = chat.Named<StackPanel>("LaunchpadSetupRow");
        var tiles = chat.Named<ItemsControl>("LaunchpadSetupTiles");
        // Kept starters first, in the user's order, then the places Lumi learned, Just chat among them.
        Assert.Equal(["UI dev", "Lumi"], launchpad.Setups.Where(setup => setup.IsKept).Select(setup => setup.Title));
        Assert.Contains(launchpad.Setups, setup => setup.IsJustChat);

        var uiDev = Capsule(tiles, launchpad.Setups[0]);
        Assert.Equal(new CornerRadius(19), uiDev.CornerRadius);
        Assert.Equal(38, uiDev.Height);
        var title = uiDev.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Classes.Contains("launchpad-setup-title"));
        Assert.Equal("UI dev", title.Text);
        Assert.Equal(13, title.FontSize);
        Assert.Equal(FontWeight.SemiBold, title.FontWeight);
        // The icon its user gave it is drawn as Strata's line icons are.
        Assert.True(uiDev.GetVisualDescendants().OfType<StrataLineIcon>()
            .Single(icon => icon.Classes.Contains("launchpad-badge-line")).IsEffectivelyVisible);

        // The kept Lumi starts in a worktree and the Lumi Lumi learned doesn't: a branch on its badge, and ⑂ after its name.
        var keptLumi = Capsule(tiles, launchpad.Setups[1]);
        Assert.True(keptLumi.GetVisualDescendants().OfType<Border>()
            .Single(branch => branch.Classes.Contains("launchpad-setup-branch")).IsEffectivelyVisible);
        Assert.True(keptLumi.GetVisualDescendants().OfType<StrataLineIcon>()
            .Single(icon => icon.Classes.Contains("launchpad-setup-tell-branch")).IsEffectivelyVisible);
        // The draft starts in Lumi's folder: the place Lumi learned there is lit, on the row beside the kept starters.
        var learnedLumi = launchpad.Setups.Single(setup => setup is { IsKept: false, Title: "Lumi" });
        model.SetProjectId(learnedLumi.Spec.ProjectId!.Value);
        Pump(window);
        Assert.Same(learnedLumi, launchpad.ActiveSetup);
        Assert.True(learnedLumi.IsInRow);
        Assert.True(learnedLumi.HasDividerBefore, "A hairline sets the learned starters apart from the kept ones");
        Assert.Single(launchpad.Setups, setup => setup.HasDividerBefore);
        Assert.False(Capsule(tiles, learnedLumi).GetVisualDescendants().OfType<StrataLineIcon>()
            .Single(icon => icon.Classes.Contains("launchpad-setup-tell-branch")).IsVisible);

        // A starter's ⋯ shows on hover above its corner, whole: the row's clip leaves it room, and nothing between it and
        // that clip cuts it (an items control clips by default).
        window.MouseMove(Center(window, uiDev));
        Pump(window);
        var more = MoreOf(uiDev);
        Assert.True(more.IsEffectivelyVisible);
        Assert.True(more.TranslatePoint(default, setups)!.Value.Y >= 0, "The ⋯ rises above the row's clip");
        Assert.Empty(ClippingBetween(more, setups));
        window.MouseMove(new Point(0, 0));
        Pump(window);
        Assert.False(more.IsVisible);

        // However many starters there are, the row is never wider than the composer: the rest gather into the stack,
        // which takes the place of the row's +.
        Assert.True(launchpad.HasOverflow);
        Assert.True(row.Bounds.Width <= setups.Bounds.Width + 0.5, $"{row.Bounds.Width} > {setups.Bounds.Width}");
        var overflowed = launchpad.Setups.Where(setup => !setup.IsInRow).ToList();
        Assert.Equal(launchpad.OverflowCount, overflowed.Count);
        Assert.Equal("+" + overflowed.Count, launchpad.OverflowLabel);
        var stack = chat.Named<Button>("LaunchpadStackButton");
        Assert.True(stack.IsEffectivelyVisible);
        Assert.False(chat.Named<Button>("LaunchpadNewStarterButton").IsVisible);
        // Its badges overlap, the last one past the end of their panel, and show whole.
        var lastBadge = stack.GetVisualDescendants().OfType<Border>().Last(badge => badge.Classes.Contains("launchpad-stack-badge"));
        Assert.Empty(ClippingBetween(lastBadge, stack));

        // The stack's shelf unfolds them in order, then +, no wider than the row.
        var shelf = chat.Named<Popup>("LaunchpadShelf");
        var shelfClosed = 0;
        shelf.Closed += (_, _) => shelfClosed++;
        stack.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Pump(window);
        try
        {
            Assert.True(shelf.IsOpen);
            Assert.Contains("open", stack.Classes);
            Assert.Equal(overflowed.Cast<object>().Append(LaunchpadNewStarterTile.Instance), launchpad.ShelfItems);
            Assert.Equal(setups.Bounds.Width, setups.FindControl<Border>("LaunchpadShelfRoot")!.MaxWidth);
            Assert.Equal(overflowed.Count + 1, setups.FindControl<ItemsControl>("LaunchpadShelfTiles")!
                .GetVisualDescendants().OfType<Button>().Count(button => button.Classes.Contains("launchpad-setup")));
        }
        finally
        {
            // The shelf fades out before it closes.
            shelf.IsOpen = false;
            await RenderUntilAsync(window, () => shelfClosed > 0);
        }

        Assert.Equal(1, shelfClosed);
        Assert.DoesNotContain("open", stack.Classes);

        // A learned starter lit from the stack comes onto the row only in a learned one's place: the kept starters never
        // leave the row for it, and while it has no room there the stack wears its light.
        var far = launchpad.Setups.Last(setup => setup is { IsKept: false, IsInRow: false, IsJustChat: false });
        model.SetProjectId(far.Spec.ProjectId!.Value);
        Pump(window);
        Assert.Same(far, launchpad.ActiveSetup);
        Assert.All(launchpad.Setups.Where(static setup => setup.IsKept), setup => Assert.True(setup.IsInRow));
        Assert.Equal(!far.IsInRow, stack.Classes.Contains("active"));
    }, SeedStarters);

    [Fact]
    public Task AStartersCard_OpensOnARightClickOrItsMore_ForALearnedOrAKeptStarter() => WithWindowAsync(async (window, chat) =>
    {
        var model = Assert.IsType<ChatViewModel>(chat.DataContext);
        var launchpad = model.Launchpad;
        var tiles = chat.Named<ItemsControl>("LaunchpadSetupTiles");
        var card = Assert.IsAssignableFrom<PopupFlyoutBase>(FlyoutBase.GetAttachedFlyout(chat.Named<Control>("LaunchpadSetupRow")));
        try
        {
            // A learned starter's card offers to keep, rename or stop suggesting it. (Lumi, the first place learned, is on the row.)
            var learned = launchpad.Setups.Single(setup => setup is { IsKept: false, Title: "Lumi" });
            model.SetProjectId(learned.Spec.ProjectId!.Value);
            Pump(window);
            Assert.True(learned.IsInRow);
            var point = Center(window, Capsule(tiles, learned));
            window.MouseDown(point, MouseButton.Right);
            window.MouseUp(point, MouseButton.Right);
            Pump(window);
            Assert.True(card.IsOpen);
            Assert.Same(learned, launchpad.Editor.Target);
            Assert.True(CardOf(chat).FindControl<Button>("LaunchpadStarterKeepButton")!.IsEffectivelyVisible);
            Assert.True(CardOf(chat).FindControl<Button>("LaunchpadStarterRenameButton")!.IsEffectivelyVisible);
            Assert.True(CardOf(chat).FindControl<Button>("LaunchpadStarterHideButton")!.IsEffectivelyVisible);
            Assert.False(CardOf(chat).FindControl<TextBox>("LaunchpadStarterName")!.IsEffectivelyVisible);
            var cardContent = CardOf(chat);
            card.Hide();
            await RenderUntilAsync(window, () => !cardContent.IsAttachedToVisualTree());
            Assert.False(cardContent.IsAttachedToVisualTree());
            Assert.Null(launchpad.Editor.Target);

            // A kept one's ⋯ opens its card: its name, then what it starts with, the default model first.
            var uiDev = Capsule(tiles, launchpad.Setups[0]);
            window.MouseMove(Center(window, uiDev));
            Pump(window);
            var moreButton = MoreOf(uiDev);
            var more = Center(window, moreButton);
            window.MouseDown(more, MouseButton.Left);
            window.MouseUp(more, MouseButton.Left);
            Pump(window);
            Assert.True(card.IsOpen, $"⋯ visible: {moreButton.IsEffectivelyVisible}, at {more}, bounds {moreButton.Bounds}; "
                + $"card target: {launchpad.Editor.Target?.Title ?? "none"}; old card attached: {TopLevel.GetTopLevel(cardContent) is not null}");
            Assert.Same(launchpad.Setups[0], launchpad.Editor.Target);
            var name = CardOf(chat).FindControl<TextBox>("LaunchpadStarterName")!;
            Assert.True(name.IsEffectivelyVisible);
            Assert.Equal("UI dev", name.Text);
            Assert.False(CardOf(chat).FindControl<Button>("LaunchpadStarterKeepButton")!.IsEffectivelyVisible);
            var models = CardOf(chat).FindControl<ItemsControl>("LaunchpadStarterModels")!;
            var defaultModel = Assert.IsType<LaunchpadModelChoice>(models.Items[0]);
            Assert.Null(defaultModel.ModelId);
            Assert.Equal(Loc.Launchpad_StarterDefaultModel, defaultModel.Title);
        }
        finally
        {
            card.Hide();
            Pump(window);
        }

        Assert.Null(launchpad.Editor.Target);
    }, SeedStarters);

    [Fact]
    public Task TheNewStarterCard_IsTheStartersCard_OpenedFromThePlusAboveTheRowsEnd() => WithWindowAsync(async (window, chat) =>
    {
        var launchpad = Assert.IsType<ChatViewModel>(chat.DataContext).Launchpad;
        var row = chat.Named<StackPanel>("LaunchpadSetupRow");
        var card = Assert.IsAssignableFrom<PopupFlyoutBase>(FlyoutBase.GetAttachedFlyout(row));
        var plus = chat.Named<Button>("LaunchpadNewStarterButton");
        Assert.True(plus.IsEffectivelyVisible);
        // The window focuses the composer a moment after it opens; that settles before the + is used, as it would for a user.
        var input = chat.GetVisualDescendants().OfType<TextBox>().First(static box => box.Name == "PART_Input");
        await RenderUntilAsync(window, () => input.IsFocused);
        try
        {
            var point = Center(window, plus);
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Pump(window);
            Assert.True(card.IsOpen);
            Assert.True(launchpad.Editor.IsNew);

            // A kept starter's form, its name first, with its place to choose and Add where Remove would be.
            var name = CardOf(chat).FindControl<TextBox>("LaunchpadStarterName")!;
            Assert.True(name.IsEffectivelyVisible);
            await RenderUntilAsync(window, () => name.IsFocused);
            Assert.True(name.IsFocused);
            Assert.Equal("", name.Text);
            Assert.Equal("Just chat", name.PlaceholderText);
            var place = CardOf(chat).FindControl<Button>("LaunchpadStarterPlaceButton")!;
            Assert.True(place.IsEffectivelyVisible);
            Assert.True(CardOf(chat).FindControl<Button>("LaunchpadAddStarterButton")!.IsEffectivelyVisible);
            Assert.True(CardOf(chat).FindControl<ItemsControl>("LaunchpadStarterModels")!.IsEffectivelyVisible);
            Assert.False(CardOf(chat).FindControl<Button>("LaunchpadStarterRemoveButton")!.IsEffectivelyVisible);
            Assert.False(CardOf(chat).FindControl<Button>("LaunchpadStarterKeepButton")!.IsEffectivelyVisible);

            // It hangs above the row's end, its rim in line with the +.
            var content = CardOf(chat);
            var cardRight = content.PointToScreen(new Point(content.Bounds.Width, 0)).X;
            var plusRight = plus.PointToScreen(new Point(plus.Bounds.Width, 0)).X;
            Assert.InRange(cardRight - plusRight, -8, 8);

            // Starts in opens its places in place of the form, the search first; Escape there goes back to the form.
            place.Command!.Execute(null);
            Pump(window);
            var search = CardOf(chat).FindControl<TextBox>("LaunchpadPlaceSearch")!;
            Assert.True(search.IsEffectivelyVisible);
            await RenderUntilAsync(window, () => search.IsFocused);
            Assert.True(search.IsFocused);
            Assert.False(name.IsEffectivelyVisible);
            Assert.Equal(["Lumi"], launchpad.Editor.PlaceProjects.Select(static item => item.Title));
            search.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape, Source = search });
            Pump(window);
            Assert.True(card.IsOpen);
            Assert.False(launchpad.Editor.IsChoosingPlace);
            Assert.True(name.IsEffectivelyVisible);
        }
        finally
        {
            card.Hide();
            Pump(window);
        }

        Assert.False(launchpad.Editor.IsNew);
    }, data =>
    {
        var lumi = new Project { Name = "Lumi" };
        data.Projects.Add(lumi);
        for (var use = 0; use < 3; use++)
        {
            data.Chats.Add(new Chat
            {
                Title = $"Lumi {use}", ProjectId = lumi.Id, MessageCount = 6,
                CreatedAt = DateTimeOffset.Now.AddDays(-1 - use), UpdatedAt = DateTimeOffset.Now.AddDays(-1 - use),
            });
        }
    });

    /// <summary>
    /// A profile with more starters than the composer holds: two kept ones (UI dev, on Opus with an icon of its own, and
    /// Lumi in a worktree), then the places the user started chats in this week.
    /// </summary>
    private static void SeedStarters(AppData data)
    {
        string[] names = ["Lumi", "Fluent Search", "Research notes", "Trips and travel", "Home automation", "Reading list"];
        var projects = names.Select(name => new Project { Name = name }).ToList();
        data.Projects.AddRange(projects);
        for (var index = 0; index < projects.Count; index++)
        {
            for (var use = 0; use < 7 - index; use++)
            {
                data.Chats.Add(new Chat
                {
                    Title = $"{projects[index].Name} {use}",
                    ProjectId = projects[index].Id,
                    MessageCount = 6,
                    CreatedAt = DateTimeOffset.Now.AddDays(-1 - use),
                    UpdatedAt = DateTimeOffset.Now.AddDays(-1 - use),
                });
            }
        }

        data.PinnedSetups.Add(new LaunchpadSetupPin
        {
            ProjectId = projects[0].Id, UseWorktree = true, ModelId = "claude-opus-5.5", Name = "UI dev", Icon = "layers",
        });
        data.PinnedSetups.Add(new LaunchpadSetupPin { ProjectId = projects[0].Id, UseWorktree = true });
    }

    private static LaunchpadStarterCard CardOf(ChatView chat) => chat.FindControl<LaunchpadSetups>("LaunchpadSetups")!
        .FindControl<LaunchpadStarterCard>("LaunchpadStarterCard")!;

    private static Button Capsule(ItemsControl tiles, LaunchpadSetupItem setup) => tiles.GetVisualDescendants().OfType<Button>()
        .Single(button => button.Classes.Contains("launchpad-setup") && ReferenceEquals(button.DataContext, setup));

    private static Button MoreOf(Button capsule) => capsule.GetVisualParent()!.GetVisualChildren().OfType<Button>()
        .Single(button => button.Classes.Contains("launchpad-setup-more"));

    /// <summary>The visuals between <paramref name="control"/> and <paramref name="owner"/> that would cut it at their bounds.</summary>
    private static List<string> ClippingBetween(Visual control, Visual owner) => control.GetVisualAncestors()
        .TakeWhile(ancestor => !ReferenceEquals(ancestor, owner))
        .Where(static ancestor => ancestor.ClipToBounds)
        .Select(static ancestor => ancestor.GetType().Name + (ancestor is Control { Name: { } name } ? "#" + name : ""))
        .ToList();

    private static Point Center(Window window, Control control) => control.TranslatePoint(
        new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;

    [Fact]
    public Task TheOpenTabsPillPassesBeneathTheOtherTabs_AndSwitchingTabsMovesNothing() => WithWindow((window, chat) =>
    {
        var model = Assert.IsType<ChatViewModel>(chat.DataContext);
        var tabs = chat.Named<ListBox>("LaunchpadCategories");
        Assert.True(StrataTheme.SelectionIndicatorAnimationHelper.GetMatchSize(tabs));
        var launchpad = model.Launchpad;
        launchpad.SelectedCategory = launchpad.Categories[1];
        Pump(window);

        // The open tab draws first, so the pill sliding in passes beneath the other tabs' words, and it has no hover
        // wash of its own: the pill is the only shape that moves.
        var items = tabs.GetVisualDescendants().OfType<ListBoxItem>().ToList();
        Assert.Equal(-1, items[1].ZIndex);
        Assert.All(items.Where(item => item != items[1]), item => Assert.Equal(0, item.ZIndex));
        Assert.False(Hover(items[1]).IsVisible);
        Assert.True(Hover(items[0]).IsVisible);

        // The starters keep room for three lines and the line under them, so a tab with fewer leaves the tabs in place.
        launchpad.Deactivate();
        var suggestions = launchpad.Suggestions;
        suggestions.Clear();
        suggestions.Add(new LaunchpadStarterItem(LaunchpadStarterCatalog.Find("plan.trip")!, _ => { }));
        Pump(window);
        var body = chat.Named<StackPanel>("LaunchpadIdeasBody");
        var tabsAt = tabs.TranslatePoint(default, window)!.Value;
        Assert.Equal(144, body.Bounds.Height, 0.5);
        foreach (var id in (string[])["plan.week", "plan.event"])
            suggestions.Add(new LaunchpadStarterItem(LaunchpadStarterCatalog.Find(id)!, _ => { }));
        Pump(window);
        Assert.Equal(tabsAt, tabs.TranslatePoint(default, window)!.Value);
        Assert.Equal(144, body.Bounds.Height, 0.5);

        static Border Hover(ListBoxItem item) => item.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "PART_Hover");
    });

    [Fact]
    public Task StarterCapsulesTakeTheAccentOnlyForTheBrief_AndAShortWindowKeepsFour() => WithWindow((window, chat) =>
    {
        var model = Assert.IsType<ChatViewModel>(chat.DataContext);
        // Hold the launchpad still, so these capsules stay the ones on screen.
        model.Launchpad.Deactivate();
        var suggestions = model.Launchpad.Suggestions;
        suggestions.Clear();
        suggestions.Add(new LaunchpadStarterItem(LaunchpadStarterCatalog.Find("plan.trip")!, _ => { }));
        suggestions.Add(new LaunchpadStarterItem(
            new LaunchpadStarterSpec("🧭", "Publish 1.0.2", "Publish 1.0.2") { Reason = "From Lumi's brief" }, _ => { }));
        foreach (var id in (string[])["shop.choose", "learn.explain", "write.email", "docs.summarize"])
            suggestions.Add(new LaunchpadStarterItem(LaunchpadStarterCatalog.Find(id)!, _ => { }));
        Pump(window);

        var capsules = chat.Named<ItemsControl>("WelcomeSuggestions").GetVisualDescendants().OfType<Button>()
            .Where(button => button.Classes.Contains("launchpad-idea")).ToList();
        Assert.Equal(6, capsules.Count);
        Assert.All(capsules, capsule => Assert.Equal(new CornerRadius(17), capsule.CornerRadius));

        // The ideas sit with the greeting, where Lumi's presence pools, not on the composer.
        Assert.Contains(chat.Named<StackPanel>("WelcomeGreeting"),
            chat.Named<ItemsControl>("WelcomeSuggestions").GetVisualAncestors());

        // A plan from the brief wears the accent; any other starter's icon stays quiet until hovered.
        Assert.DoesNotContain("brief", capsules[0].Classes);
        AssertBrush(capsules[0], "Brush.TextTertiary", Icon(capsules[0]).Foreground);
        Assert.Contains("brief", capsules[1].Classes);
        AssertBrush(capsules[1], "Brush.AccentDefault", Icon(capsules[1]).Foreground);

        // A blank reads in the accent, and a capsule's words keep to one line.
        var trip = Label(capsules[0]);
        Assert.Equal("Plan a trip to where?", string.Concat(trip.Inlines!.OfType<Run>().Select(run => run.Text)));
        var blank = Assert.Single(trip.Inlines!.OfType<Run>(), run => run.Text == "where?");
        AssertBrush(capsules[0], "Brush.AccentDefault", blank.Foreground);
        Assert.Equal(TextWrapping.NoWrap, trip.TextWrapping);

        // A short window keeps four starters.
        chat.Named<Control>("LaunchpadIdeas").Classes.Add("compact");
        Pump(window);
        Assert.Equal(4, capsules.Count(capsule => capsule.IsEffectivelyVisible));
        chat.Named<Control>("LaunchpadIdeas").Classes.Remove("compact");
        Pump(window);

        // Resting on a starter says why For you offers it, on one quiet line under the starters; leaving clears it.
        var reason = chat.Named<TextBlock>("LaunchpadIdeaReason");
        window.MouseMove(Center(capsules[1]));
        Pump(window);
        Assert.Equal("From Lumi's brief", reason.Text);
        Assert.Contains("shown", reason.Classes);
        window.MouseMove(Center(capsules[0]));
        Pump(window);
        Assert.DoesNotContain("shown", reason.Classes);
        window.MouseMove(new Point(0, 0));
        Pump(window);
        Assert.DoesNotContain("shown", reason.Classes);

        Point Center(Control capsule) => capsule.TranslatePoint(
            new Point(capsule.Bounds.Width / 2, capsule.Bounds.Height / 2), window)!.Value;
        static StrataLineIcon Icon(Control capsule) => capsule.GetVisualDescendants().OfType<StrataLineIcon>().Single();
        static LaunchpadStarterLabel Label(Control capsule) => capsule.GetVisualDescendants().OfType<LaunchpadStarterLabel>().Single();
    });

    [Theory]
    [InlineData("HeaderGitChangesButton")]
    [InlineData("ComposerGitChangesButton")]
    [InlineData("GitMenu")]
    public Task GitStatsKeepTheirColorsOutsideTheTranscript(string surface) => WithWindowAsync(async (window, chat) =>
    {
        if (surface != "GitMenu")
        {
            if (surface == "ComposerGitChangesButton")
            {
                var vm = Assert.IsType<ChatViewModel>(chat.DataContext);
                vm.SelectedProjectName = "Project";
                vm.IsCodingProject = true;
                vm.GitChangedFileCount = 1;
                vm.GitChangedFiles.Add(new(new GitFileChange
                {
                    RelativePath = "fixture.cs",
                    FullPath = Path.Combine(Path.GetTempPath(), "fixture.cs"),
                    Kind = GitChangeKind.Modified,
                    StatusCode = "M",
                    RepoRoot = Path.GetTempPath(),
                    RepoRelativePath = "fixture.cs",
                    LinesAdded = 3,
                    LinesRemoved = 1,
                    HasLineStatistics = true,
                }));
                Pump(window);
            }
            var button = chat.Named<Button>(surface);
            button.ApplyTemplate();
            Pump(window);
            var isComposer = surface == "ComposerGitChangesButton";
            if (isComposer)
            {
                await RenderUntilAsync(window, () => TopLevel.GetTopLevel(button) == window);
                Assert.Same(window, TopLevel.GetTopLevel(button));
            }
            AssertStats(Assert.IsAssignableFrom<Panel>(button.Content), expectVisible: isComposer);
            return;
        }

        var header = chat.FindControl<Panel>("ChatHeaderLayer")!;
        header.IsVisible = true;
        var menu = new MenuFlyoutPresenter
        {
            Theme = Assert.IsType<ControlTheme>(chat.FindResource("ChatGitCardPresenter")),
            DataContext = chat.DataContext,
        };
        header.Children.Add(menu);
        menu.ApplyTemplate();
        Pump(window);
        AssertStats(menu);

        void AssertStats(Control root, bool expectVisible = false)
        {
            var added = root.GetVisualDescendants().OfType<TextBlock>()
                .Single(control => control.Classes.Contains("diff-added"));
            var removed = root.GetVisualDescendants().OfType<TextBlock>()
                .Single(control => control.Classes.Contains("diff-removed"));
            if (expectVisible)
            {
                Assert.True(added.IsEffectivelyVisible);
                Assert.True(removed.IsEffectivelyVisible);
            }
            AssertBrush(chat, "Brush.SuccessDefault", added.Foreground);
            AssertBrush(chat, "Brush.DangerDefault", removed.Foreground);
        }
    }, data => data.Projects.Add(new Project { Name = "Project" }));

    [Fact]
    public Task WorkspaceHeaderAndSidebarStyles_StayWithTheirNamedOwners() => WithWindow((window, chat) =>
    {
        // Sidebar ListBox styling stays inside Border#SidebarBorder and does not style unrelated ListBoxes in ChatView.
        var foreignList = new ListBox { Classes = { "sidebar-list" } };
        var foreignWsButton = new Button { Content = "Other", Classes = { "ws-header-button" } };
        chat.FindControl<Panel>("ChatPanel")!.Children.Add(foreignList);
        chat.FindControl<Panel>("ChatPanel")!.Children.Add(foreignWsButton);
        Pump(window);

        var sidebarList = window.FindControl<Border>("SidebarBorder")!
            .GetVisualDescendants().OfType<ListBox>().First(lb => lb.Classes.Contains("sidebar-list"));
        Assert.Equal(new Thickness(0), sidebarList.BorderThickness);
        Assert.NotEqual(new Thickness(0), foreignList.BorderThickness);

        // ChatTagsList in the separate Chat Tags dialog also keeps its compact sidebar-list padding/item spacing.
        var tagsList = window.FindControl<ListBox>("ChatTagsList")!;
        var main = Assert.IsType<MainViewModel>(window.DataContext);
        main.ChatTagsVM.IsDialogOpen = true;
        Pump(window);
        Assert.Equal(new Thickness(0), tagsList.Padding);
        var tagRow = tagsList.GetVisualDescendants().OfType<ListBoxItem>().First();
        Assert.Equal(new Thickness(12, 7), tagRow.Padding);
        Assert.Equal(new Thickness(1, 0), tagRow.Margin);

        var workspace = window.GetVisualDescendants().OfType<ChatWorkspaceView>().Single();
        var closeBtn = workspace.FindControl<Button>("WorkspaceCloseButton")!;
        Assert.Equal(28, closeBtn.Width);
        Assert.Equal(28, closeBtn.Height);
        Assert.True(double.IsNaN(foreignWsButton.Width));
    }, data => data.ChatTags.Add(new ChatTag { Name = "Work" }));

    private static Task WithWindow(Action<MainWindow, ChatView> check, Action<AppData>? seed = null) =>
        WithWindowAsync((window, chat) =>
        {
            check(window, chat);
            return Task.CompletedTask;
        }, seed);

    private static async Task WithWindowAsync(Func<MainWindow, ChatView, Task> check, Action<AppData>? seed = null)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            Loc.Load("en");
            var settings = new UserSettings
            {
                IsOnboarded = true, AutoSaveChats = false, EnableMemoryAutoSave = false,
                EnableDailyBriefs = false, AllowAppSetupSuggestions = false, ShowAnimations = false,
            };
            var data = new AppData { Settings = settings };
            seed?.Invoke(data);
            using var main = new MainViewModel(new DataStore(data),
                TestCopilot.Shared, new UpdateService(), startBackgroundJobs: false, initializeCopilotOnStartup: false);
            var window = new MainWindow { DataContext = main, Width = 1100, Height = 820 };
            window.Show();
            try
            {
                Pump(window);
                await check(window, window.GetVisualDescendants().OfType<ChatView>().Single());
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    private static void AssertBrush(Control control, string key, IBrush? actual)
    {
        Assert.True(control.TryFindResource(key, control.ActualThemeVariant, out var expected));
        Assert.Equal(Assert.IsAssignableFrom<ISolidColorBrush>(expected).Color,
            Assert.IsAssignableFrom<ISolidColorBrush>(actual).Color);
    }

    private static async Task RenderUntilAsync(Window window, Func<bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!done() && DateTime.UtcNow < deadline)
        {
            Pump(window);
            using (window.CaptureRenderedFrame()) { }
            // Yield to the dispatcher so the popup's close timer can run.
            await Task.Delay(16);
        }
    }

    private static void Pump(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }
}
