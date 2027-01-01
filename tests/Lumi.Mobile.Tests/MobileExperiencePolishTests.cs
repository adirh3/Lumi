using System.Runtime.ExceptionServices;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Media.Transformation;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Behaviors;
using Lumi.Mobile.Layout;
using Lumi.Mobile.Localization;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Views;
using Lumi.Remote.Protocol;
using Lumi.UI;
using StrataTheme;
using StrataTheme.Controls;
using StrataTheme.Animation;
using Xunit;

namespace Lumi.Mobile.Tests;

[Collection("Headless mobile UI")]
public sealed class MobileExperiencePolishTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Theory]
    [InlineData(360, false)]
    [InlineData(360, true)]
    [InlineData(884, false)]
    [InlineData(1100, false)]
    public Task FollowUpsArePillsATapSendsAndAHoldOpensForEditing(double width, bool native) =>
        RunUiAsync(width, async (shell, view, window) =>
        {
            if (width == 884)
            {
                view.Posture = Lumi.Mobile.Layout.FoldPosture.BookVerticalHinge;
                view.HingeSize = 24;
                view.HingePosition = 430;
            }
            const string suggestion = "Explain how the keyboard insets work when I switch between apps";
            void ApplySuggestions() => shell.Chat.ApplyStatus(new RemoteChatStatus
            {
                ChatId = shell.Chat.ChatId,
                Suggestions = [suggestion, "Show me what changed", "Check the unfolded layout"]
            });
            shell.Chat.ApplyTranscript(new RemoteTranscript
            {
                ChatId = shell.Chat.ChatId,
                Turns = [new RemoteTranscriptTurn
                {
                    Id = "suggestion-turn",
                    Items = [new RemoteTranscriptItem
                    {
                        Id = "suggestion-answer", Kind = RemoteProtocol.ItemKinds.Assistant, Text = "The change is ready."
                    }]
                }]
            });
            ApplySuggestions();
            await Task.Delay(320);
            Pump(window);

            // One row of compact pills on the composer: no heading or hint competing with the chat.
            var row = Required<ScrollViewer>(view, "FollowUpSuggestions");
            var composer = Required<StrataChatComposer>(view, "Composer");
            Assert.True(row.IsEffectivelyVisible);
            Assert.DoesNotContain(row.GetVisualDescendants().OfType<TextBlock>(),
                text => text.IsEffectivelyVisible && !text.Classes.Contains("follow-up-text"));
            Assert.InRange(composer.TranslatePoint(default, view)!.Value.Y
                           - row.TranslatePoint(new Point(0, row.Bounds.Height), view)!.Value.Y, 0, 8);
            var buttons = Required<ItemsControl>(view, "FollowUpSuggestionItems")
                .GetVisualDescendants().OfType<Button>().ToArray();
            Assert.Equal(3, buttons.Length);
            foreach (var button in buttons)
            {
                Assert.Equal(48, button.Bounds.Height, precision: 1);
                var pill = button.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("follow-up-pill"));
                Assert.Equal(36, pill.Bounds.Height, precision: 1);
                // Content scrolls beneath the pills, so each frosts it as the other floating glass does.
                var frost = Assert.Single(button.GetVisualDescendants().OfType<StrataBackdropBlur>());
                Assert.Contains("floating-frost", frost.Classes);
                Assert.Equal(pill.Bounds.Size, frost.Bounds.Size);
                // A phone up to 390 dp keeps the pills it always had.
                if (row.Bounds.Width <= 390)
                    Assert.True(button.Bounds.Width <= 288);
                var label = button.GetVisualDescendants().OfType<TextBlock>().Single();
                Assert.Equal(Avalonia.Media.TextWrapping.NoWrap, label.TextWrapping);
                Assert.Equal(Avalonia.Media.TextTrimming.CharacterEllipsis, label.TextTrimming);
                Assert.Equal("Tap to send. Long-press to edit first.", AutomationProperties.GetHelpText(button));
            }
            // The first pill lines up with the composer, and on a phone the row runs to the screen's edge
            // so the next pill peeks in.
            Assert.Equal(composer.TranslatePoint(default, view)!.Value.X,
                buttons[0].TranslatePoint(default, view)!.Value.X, precision: 1);
            if (width < 600)
            {
                Assert.True(row.Extent.Width > row.Viewport.Width);
                Assert.Equal(view.Bounds.Width, row.TranslatePoint(new Point(row.Bounds.Width, 0), view)!.Value.X, precision: 1);
            }
            // A wider row grows the pills, never so far that the next one's arrow leaves the row: the long suggestion
            // is trimmed on a phone and on half an unfolded Fold, and reads whole on a tablet.
            var nextArrow = buttons[1].GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>()
                .Single(path => path.Classes.Contains("follow-up-glyph"));
            Assert.True(nextArrow.TranslatePoint(new Point(nextArrow.Bounds.Width, 0), row)!.Value.X <= row.Bounds.Width);
            var firstLabel = buttons[0].GetVisualDescendants().OfType<TextBlock>().Single();
            Assert.Equal(width < 1100, firstLabel.TextLayout.TextLines.Any(line => line.HasCollapsed));

            // Holding one puts its words in the composer to finish first; nothing is sent.
            Assert.Null(shell.Chat.ErrorText);
            Assert.True(InputElement.GetIsHoldingEnabled(buttons[0]));
            var center = buttons[0].TranslatePoint(
                new Point(buttons[0].Bounds.Width / 2, buttons[0].Bounds.Height / 2), window)!.Value;
            window.MouseDown(center, MouseButton.Left);
            var held = (HoldingRoutedEventArgs)Activator.CreateInstance(
                typeof(HoldingRoutedEventArgs),
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
                binder: null, [HoldingState.Started, new Point(20, 18), PointerType.Touch, null], culture: null)!;
            buttons[0].RaiseEvent(held);
            window.MouseUp(center, MouseButton.Left);
            await Task.Delay(120);
            Pump(window);
            Assert.Null(shell.Chat.ErrorText);
            Assert.Equal(suggestion, shell.Chat.PromptText);
            Assert.False(row.IsEffectivelyVisible);
            Assert.False(composer.IsCompact);
            if (native)
                Assert.True(Assert.IsType<NativeComposerEditorHost>(composer.EditorContent).IsInputFocused);
            else
                Assert.True(composer.IsKeyboardFocusWithin);

            // Emptying the draft brings the row back from its start, and a tap sends the pill as it reads.
            shell.Chat.PromptText = "";
            await Task.Delay(320);
            Pump(window);
            Assert.True(row.IsEffectivelyVisible);
            Assert.Equal(0, row.Offset.X);
            buttons = Required<ItemsControl>(view, "FollowUpSuggestionItems")
                .GetVisualDescendants().OfType<Button>().ToArray();
            var send = buttons[1];
            Assert.Same(shell.Chat.SendFollowUpCommand, send.Command);
            send.BringIntoView();
            await Task.Delay(60);
            Pump(window);
            Tap(window, send);
            // The test shell has no PC, so the send fails at once and keeps the words for a retry; the
            // attempt itself is what a tap must make.
            Assert.False(string.IsNullOrEmpty(shell.Chat.ErrorText));
            Assert.Equal("Show me what changed", shell.Chat.PromptText);
            Assert.False(row.IsEffectivelyVisible);
        }, nativeFactory: native ? new FocusEditorFactory() : null);

    // The row hides its scrollbar, so the next pill peeking in is the only sign that it goes on. Wide pills give way
    // for it, never below a phone's 288 dp, whatever the order of short and long suggestions: in a 714 dp chat pane
    // beside the list (1074) and on the Tablet landscape and Large tablet landscape presets (1112, 1280). A pill cut
    // only by its rounded end still reads whole, so the one after it peeks in (1104). A row that fits, or already
    // shows enough of the next pill, keeps every pill as wide as its words.
    [Theory]
    [InlineData(1074, "Show me what changed", "Compare the tablet layout with the phone layout side by side",
                "Explain how the keyboard insets work when I switch between apps", true)]
    [InlineData(1074, "Run the tests", "Explain how the keyboard insets work when I switch between apps",
                "Compare the tablet layout with the phone layout side by side", true)]
    [InlineData(1104, "Explain how the keyboard insets work when I switch between apps", "Show me what changed",
                "Check the unfolded layout", true)]
    [InlineData(1112, "Explain how the keyboard insets work when I switch between apps", "Show me what changed",
                "Check the unfolded layout", true)]
    [InlineData(1280, "Show me what changed", "Compare the tablet layout with the phone layout side by side",
                "Explain how the keyboard insets work when I switch between apps", true)]
    [InlineData(1280, "Run the tests", "Explain how the keyboard insets work when I switch between apps",
                "Compare the tablet layout with the phone layout side by side", false)]
    [InlineData(1074, "Show me what changed", "Run the tests", "Open the PR", false)]
    public Task TheNextFollowUpPeeksInHoweverLongTheOnesBeforeIt(
        double width, string first, string second, string third, bool givesWay) =>
        RunUiAsync(width, async (shell, view, window) =>
        {
            shell.Chat.ApplyTranscript(new RemoteTranscript
            {
                ChatId = shell.Chat.ChatId,
                Turns = [new RemoteTranscriptTurn
                {
                    Id = "suggestion-turn",
                    Items = [new RemoteTranscriptItem
                    {
                        Id = "suggestion-answer", Kind = RemoteProtocol.ItemKinds.Assistant, Text = "The change is ready."
                    }]
                }]
            });
            shell.Chat.ApplyStatus(new RemoteChatStatus
            {
                ChatId = shell.Chat.ChatId,
                Suggestions = [first, second, third]
            });
            await Task.Delay(320);
            Pump(window);

            // What a pill at its cap leaves of the next one: the arrow, which ends 27 dp in, and the start of its words.
            const double peek = 82;
            // Words cut by no more than 3 dp, the space after the last letter and a sliver of it, still read whole.
            const double sliver = 3;
            // Past a pill's words, its rounded end: 15 dp of padding and its 1 dp rim. Past the last pill, the items'
            // 12 dp margin. A row whose pills all read whole can still scroll by these and the sliver.
            const double roundedEnd = 16, margin = 12;
            var row = Required<ScrollViewer>(view, "FollowUpSuggestions");
            Assert.True(row.IsEffectivelyVisible);
            var buttons = Required<ItemsControl>(view, "FollowUpSuggestionItems")
                .GetVisualDescendants().OfType<Button>().ToArray();
            Assert.Equal(3, buttons.Length);
            var labels = buttons.Select(button => button.GetVisualDescendants().OfType<TextBlock>().Single()).ToArray();
            double Start(Control control) => control.TranslatePoint(default, row)!.Value.X;
            double End(Control control) => control.TranslatePoint(new Point(control.Bounds.Width, 0), row)!.Value.X;

            // The first suggestion whose words read cut at the row's end shows its arrow and the start of its words.
            var next = Array.FindIndex(labels, label => End(label) > row.Bounds.Width + sliver);
            if (next < 0)
            {
                var scroll = row.Extent.Width - row.Viewport.Width;
                Assert.True(scroll <= sliver + roundedEnd + margin,
                    $"The row scrolls {scroll} dp though every pill reads whole.");
            }
            else
            {
                Assert.True(row.Extent.Width > row.Viewport.Width);
                var shown = row.Bounds.Width - Start(buttons[next]);
                Assert.True(shown >= peek, $"Only {shown} dp of suggestion {next + 1} is in the row; it needs {peek}.");
                var arrow = buttons[next].GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>()
                    .Single(path => path.Classes.Contains("follow-up-glyph"));
                Assert.True(End(arrow) <= row.Bounds.Width);
            }

            // Only a pill wider than a phone's gives way, and never below one: a short suggestion still reads whole.
            var trimmed = labels.Select(label => label.TextLayout.TextLines.Any(line => line.HasCollapsed)).ToArray();
            for (var i = 0; i < buttons.Length; i++)
            {
                if (trimmed[i])
                    Assert.True(buttons[i].Bounds.Width >= 288, $"Suggestion {i + 1} is {buttons[i].Bounds.Width} dp.");
            }
            Assert.Equal(givesWay, trimmed.Any(isTrimmed => isTrimmed));
        });

    [Fact]
    public Task NavigationIsAQuietListWithTwoLineRowsAndPlacesInTheThumbZone() =>
        RunUiAsync(320, async (shell, view, window) =>
        {
            shell.ChatList.Apply([new RemoteChatGroup
            {
                Label = "Today",
                Chats = [new RemoteChat
                {
                    Id = shell.Chat.ChatId, Title = "A useful conversation",
                    Preview = "A readable preview of the latest thought", UpdatedAt = DateTimeOffset.Now
                }]
            }]);
            shell.ChatList.SelectedChatId = shell.Chat.ChatId;
            shell.IsDrawerOpen = true;
            await Task.Delay(320);
            Pump(window);
            var drawer = Required<MobileDrawerView>(view, "DrawerContent");

            // No brand bar: search and the project lens head the list, as on the desktop's sidebar.
            Assert.DoesNotContain(drawer.GetVisualDescendants().OfType<TextBlock>(), text => text.Name == "DrawerBrandTitle");
            Assert.DoesNotContain(drawer.GetVisualDescendants().OfType<Image>(), image => image.Name == "DrawerBrandImage");
            Assert.DoesNotContain(drawer.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "Your workspace");
            Assert.Equal("All chats", Required<TextBlock>(drawer, "DrawerProjectLabel").Text);
            Assert.DoesNotContain(drawer.GetVisualDescendants().OfType<ItemsControl>(),
                control => control.Name == "DrawerProjects");

            // On a phone the list is a screen of its own, so New chat sits beside search at its top right,
            // as it does in the chat's bar. The places pill holds only the places, centred.
            Assert.Same(shell.ChatList.NewChatCommand, Required<Button>(view, "NewChatButton").Command);
            Assert.Same(shell.NewListedChatCommand, Required<Button>(drawer, "DrawerNewChatButton").Command);
            Assert.True(Required<Button>(drawer, "DrawerNewChatButton").IsEffectivelyVisible);
            Assert.DoesNotContain(drawer.GetVisualDescendants().OfType<Button>(), button => button.Name == "PlacesNewChatButton");
            foreach (var name in new[]
                     {
                         "DrawerSearchButton", "DrawerNewChatButton", "DrawerProjectButton", "PlacesChatsButton",
                         "PlacesJobsButton", "PlacesCustomizeButton", "PlacesSettingsButton"
                     })
            {
                var action = Required<Button>(drawer, name);
                Assert.True(action.Bounds.Width >= 48 && action.Bounds.Height >= 48, $"{name} is {action.Bounds}");
                Assert.True(action.TranslatePoint(new Point(action.Bounds.Width, 0), drawer)!.Value.X <= drawer.Bounds.Width);
            }
            Assert.Contains("active", Required<Button>(drawer, "PlacesChatsButton").Classes);
            var places = Required<PlacesBarView>(drawer, "DrawerPlaces");
            Assert.True(places.TranslatePoint(default, drawer)!.Value.Y > drawer.Bounds.Height - 120,
                "the places belong in the thumb zone");

            // One line, as the desktop's rows: the title alone at a thumb's height. The date groups say
            // when a chat last moved, so the row carries no time.
            var row = Assert.Single(Required<ItemsControl>(drawer, "DrawerChatGroups").GetVisualDescendants().OfType<ListBoxItem>());
            Assert.True(row.IsSelected);
            Assert.InRange(row.Bounds.Height, 48, 52);
            var title = Required<TextBlock>(row, "ChatTitleText");
            Assert.Equal("A useful conversation", title.Text);
            Assert.Equal(Avalonia.Media.TextTrimming.CharacterEllipsis, title.TextTrimming);
            Assert.Equal(new[] { title }, row.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible));
            Assert.InRange(title.TranslatePoint(new Point(0, title.Bounds.Height / 2), row)!.Value.Y
                           - row.Bounds.Height / 2, -1, 1);
            // The open chat wears the desktop's neutral wash and its short accent pipe, not an accent fill.
            var pipe = Required<Border>(row, "PART_SelectedPipe");
            Assert.True(pipe.IsEffectivelyVisible);
            Assert.Equal(16, pipe.Bounds.Height, precision: 1);
            Assert.Equal(3, pipe.Bounds.Width, precision: 1);
            var wash = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(Required<Border>(row, "LayoutRoot").Background).Color;
            Assert.True(Math.Abs(wash.R - wash.G) <= 2 && Math.Abs(wash.G - wash.B) <= 2,
                $"the selected row is a neutral wash, not tinted: {wash}");

            // Picking the chat shows it; on a phone the list steps aside.
            TouchTap(window, Middle(window, row));
            Assert.False(shell.IsDrawerOpen);
        }, setup: shell => shell.Projects.Add(
            new ProjectPickViewModel { Id = Guid.NewGuid(), Name = "Lumi" }));

    // The list is the desktop's, where a press opens a chat. A finger's press may be the start of a scroll or a hold.
    [Theory]
    [InlineData(360)]
    [InlineData(984)]
    public Task AFingerOpensAChatByTappingIt(double width) => RunUiAsync(width, async (shell, view, window) =>
    {
        var open = shell.Chat.ChatId;
        var idea = new RemoteChat { Id = Guid.NewGuid(), Title = "An idea", ParentChatId = open };
        shell.ChatList.Apply([new RemoteChatGroup { Label = "Today", Chats =
        [
            new RemoteChat { Id = open, Title = "First", SubChatCount = 1 }, idea,
            .. Enumerable.Range(0, 30).Select(index => new RemoteChat { Id = Guid.NewGuid(), Title = $"Chat {index}" })
        ] }]);
        shell.ChatList.SelectedChatId = open;
        shell.IsNavigationOpen = true;
        await Task.Delay(320);
        PumpFrame(window);
        var list = Required<ItemsControl>(view, "DrawerChatGroups");
        ListBoxItem Row(string title) => list.GetVisualDescendants().OfType<ListBoxItem>()
            .Single(row => row.IsEffectivelyVisible && row.DataContext is ChatListItemViewModel chat && chat.Title == title);
        var isDocked = shell.IsDrawerDocked;

        var at = Middle(window, Row("Chat 3"));
        Touch(window, [at, at - new Point(0, 8), at - new Point(0, 30), at - new Point(0, 60)]);
        PumpFrame(window);
        var scroll = Required<ScrollViewer>(view, "DrawerScroll");
        Assert.True(scroll.Offset.Y > 0);
        Assert.Equal(open, shell.Chat.ChatId);

        // The list glides on after the swipe. The next finger aims at a row, so it waits for the list to rest.
        for (var last = -1d; last != scroll.Offset.Y;)
        {
            last = scroll.Offset.Y;
            await Task.Delay(100);
            PumpFrame(window);
        }

        var held = list.GetVisualDescendants().OfType<ListBoxItem>()
            .Where(row => row.IsEffectivelyVisible && row.DataContext is ChatListItemViewModel)
            .MinBy(row => Math.Abs(Middle(window, row).Y - window.Height / 2))!;
        var finger = window.TouchBegin(Middle(window, held));
        await Task.Delay(700);
        PumpFrame(window);
        Assert.Equal(((ChatListItemViewModel)held.DataContext!).Title, shell.ActionChat?.Title);
        window.TouchEnd(finger, Middle(window, held));
        PumpFrame(window);
        Assert.Equal(open, shell.Chat.ChatId);
        shell.IsChatActionsOpen = false;
        scroll.Offset = default;
        await Task.Delay(320);
        PumpFrame(window);

        // On the open chat: beside it, as on the desktop, a tap folds its sub-chats; over it, the list steps aside.
        TouchTap(window, Middle(window, Row("First")), at: 5000);
        PumpFrame(window);
        Assert.Equal(isDocked, !shell.ChatList.Groups[0].Chats[0].IsSubChatsExpanded);
        Assert.Equal(isDocked, shell.IsNavigationOpen);
        Assert.Equal(open, shell.Chat.ChatId);

        shell.IsNavigationOpen = true;
        await Task.Delay(320);
        PumpFrame(window);
        TouchTap(window, Middle(window, Row("Chat 0")), at: 9000);
        PumpFrame(window);
        Assert.Equal("Chat 0", shell.Chat.Title);
        Assert.Equal(isDocked, shell.IsNavigationOpen);
    });

    private static Point Middle(Window window, Control control) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;

    [Fact]
    public Task MyLumiStaysAboveTheChatHeadingAndOpensOnTap()
    {
        var companion = new RemoteChat
        {
            Id = Guid.NewGuid(), Title = "Mika", IsCompanion = true,
            Preview = "I found a new anime for your list."
        };
        return RunUiAsync(360, async (shell, view, window) =>
        {
            shell.IsNavigationOpen = true;
            await Task.Delay(260);
            Pump(window);

            var shortcut = Required<Button>(view, "DrawerMyLumi");
            var picker = Required<Button>(view, "DrawerProjectButton");
            Assert.True(shortcut.Bounds.Height >= 48);
            Assert.True(shortcut.TranslatePoint(new Point(0, shortcut.Bounds.Height), picker)!.Value.Y < 0);
            Assert.Equal(companion.Preview, Required<TextBlock>(shortcut, "MyLumiRowPreview").Text);
            Tap(window, picker);
            await Task.Delay(260);
            Pump(window);
            var project = Required<ItemsControl>(view, "ProjectFilterResults").GetVisualDescendants().OfType<Button>()
                .Single(button => button.Tag is ChatFilterOption project && project.Id == shell.Projects[0].Id);
            Tap(window, project);
            await Task.Delay(StrataBottomSheet.CloseDuration + TimeSpan.FromMilliseconds(60));
            Pump(window);

            Assert.Equal(shell.Projects[0].Id, shell.ChatList.ProjectFilterId);
            Assert.True(shortcut.IsEffectivelyVisible);
            Hold(window, shortcut);
            Pump(window);
            Assert.True(shell.IsChatActionsOpen);
            Assert.False(Required<Button>(view, "SheetRenameButton").IsEffectivelyVisible);
            shell.CloseChatActionsCommand.Execute(null);
            await Task.Delay(StrataBottomSheet.CloseDuration + TimeSpan.FromMilliseconds(60));
            Pump(window);
            Tap(window, shortcut);
            Assert.Equal(companion.Id, shell.Chat.ChatId);
            // It is My Lumi from the first frame, before any transcript: its face heads the chat, and its header
            // opens My Lumi's card (no PC here can change it), never another chat's details.
            Assert.True(shell.Chat.IsCompanion);
            Assert.Equal("Mika", shell.Chat.CompanionFace?.Name);
            shell.OpenHeaderDetailsCommand.Execute(null);
            Assert.True(shell.Chat.IsCompanionCardOpen);
            Assert.False(shell.Chat.IsRunSettingsSheetOpen);
        }, setup: shell =>
        {
            shell.Projects.Add(new ProjectPickViewModel { Id = Guid.NewGuid(), Name = "Travel" });
            shell.ChatList.Apply([new RemoteChatGroup { Label = "Pinned", Chats = [companion] }]);
        });
    }

    [Fact]
    public Task AMyLumiChatRestoredAtLaunchBecomesMyLumiOnceItsRowOrThePcSaysSo()
    {
        var companion = new RemoteChat { Id = Guid.NewGuid(), Title = "Mika", IsCompanion = true };
        return RunUiAsync(360, async (shell, view, window) =>
        {
            // As at launch: the last chat is back before anything has said it is My Lumi.
            shell.Chat.Reset(companion.Id, "Chat", isLoading: true);
            Assert.False(shell.Chat.IsCompanion);
            shell.IsNavigationOpen = true;
            await Task.Delay(260);
            Pump(window);
            Tap(window, Required<Button>(view, "DrawerMyLumi"));
            Assert.True(shell.Chat.IsCompanion);
            Assert.Equal("Mika", shell.Chat.Title);

            shell.Chat.Reset(companion.Id, "Chat", isLoading: true);
            shell.ApplyMyLumiSettings(new RemoteMyLumiSettings
            {
                IsEnabled = true, ChatId = companion.Id, Profile = new RemoteCompanionProfile { Name = "Nova" }
            });
            Assert.True(shell.Chat.IsCompanion);
            Assert.Equal("Nova", shell.Chat.Title);
        }, setup: shell => shell.ChatList.Apply([new RemoteChatGroup { Label = "Pinned", Chats = [companion] }]));
    }

    [Fact]
    public Task ThePhoneMeetsMyLumiThenItsHeaderOpensItsSheetWhereTheModelChanges() =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            var id = Guid.NewGuid();
            var saved = new RemoteMyLumiSettings { Profile = new RemoteCompanionProfile { Name = "Lumi" } };
            await using var desktop = new FakeLumiDesktop
            {
                Snapshot = new RemoteSnapshot
                {
                    IsConnected = true,
                    Settings = new RemoteSettings
                    {
                        MyLumi = saved,
                        PreferredModel = "gpt-6-luna",
                        DefaultModelChoices = ["gpt-6-luna", "claude-opus-5.5"],
                        AvailableModels = ["gpt-6-luna", "claude-opus-5.5", "agent:claude:opus"]
                    }
                },
                Transcript = new RemoteTranscript
                {
                    ChatId = id, Title = "Nova", IsCompanion = true,
                    Companion = new RemoteCompanionProfile { Name = "Nova" },
                    Status = new RemoteChatStatus { ChatId = id }
                },
                CommandResultFactory = command =>
                {
                    if (command?.Action != RemoteProtocol.Actions.ConfigureMyLumi)
                        return new RemoteCommandResult { Ok = true, ChatId = id };
                    saved = new RemoteMyLumiSettings
                    {
                        ChatId = id, IsEnabled = command.Get("operation") != RemoteProtocol.MyLumiOperations.TurnOff,
                        Model = command.Arguments.ContainsKey("model") ? command.Get("model") is { Length: > 0 } model ? model : null : saved.Model,
                        Profile = new RemoteCompanionProfile { Name = command.Get("name") ?? saved.Profile.Name },
                        Photo = command.Get("photo") is { } photo ? Convert.FromBase64String(photo) : saved.Photo
                    };
                    return new RemoteCommandResult { Ok = true, ChatId = id, MyLumi = saved };
                }
            };
            desktop.Capabilities.Add(RemoteProtocol.Capabilities.CompanionSetupV1);
            desktop.Start();
            await PairAsync(shell, desktop);
            await Settle(() => shell.IsLive && shell.ShowMyLumiInvite && shell.CanEditMyLumi);
            await Task.Delay(260);
            Pump(window);

            // Meeting it: the sheet rises over the list, says what it is for, and ends in hello.
            var invite = Required<Button>(view, "MyLumiInviteButton");
            Assert.True(Required<Button>(view, "DrawerProjectButton")
                .TranslatePoint(default, invite)!.Value.Y >= invite.Bounds.Height);
            Tap(window, invite);
            await SheetShown();
            Assert.Equal(ChatSessionStrings.Get("MyLumi_SetupStart"), AutomationProperties.GetName(Required<Button>(view, "MyLumiSetupSave")));
            Assert.False(Required<Button>(view, "MyLumiModelButton").IsEffectivelyVisible);
            Assert.True(FaceButton(face => face.IsPhoto).Bounds.Height >= 48);
            var name = Required<TextBox>(view, "MyLumiNameBox");
            name.Text = "Nova";
            Pump(window);
            Assert.Contains("Nova", Required<TextBlock>(view, "MyLumiSetupSample").Text);
            AssertLightAroundTheFace();
            Required<ScrollViewer>(view, "MyLumiSetupScroll").Offset = new Vector(0, 30);
            Pump(window);
            AssertLightAroundTheFace();
            using var picture = new SkiaSharp.SKBitmap(320, 240);
            picture.Erase(SkiaSharp.SKColors.CornflowerBlue);
            using var png = picture.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            await shell.PickMyLumiPhotoAsync(() => Task.FromResult<Stream?>(png.AsStream()));
            Assert.True(shell.MyLumiDraft?.HasImage);
            Pump(window);
            Assert.Contains("selected", FaceButton(face => face.IsPhoto).Classes);
            PumpFrame(window);
            Tap(window, Required<Button>(view, "MyLumiSetupSave"));
            await Settle(() => !shell.IsMyLumiSetupOpen && shell.Chat.ChatId == id && shell.Chat.IsCompanion);
            Assert.False(shell.ShowMyLumiInvite);
            Assert.Equal("Nova", shell.ChatList.CompanionChat?.Title);
            var meet = Assert.Single(SetupCommands());
            Assert.Equal("meet", meet.Get("operation"));
            Assert.Equal("Nova", meet.Get("name"));
            Assert.InRange(Convert.FromBase64String(meet.Get("photo")!).Length, 1, RemoteMyLumiSettings.PhotoBytesLimit);
            Assert.IsType<Avalonia.Media.Imaging.Bitmap>(shell.MyLumiMarkOrPhoto);

            // Just met, its chat waits for its hello rather than offering a new chat's ideas.
            Assert.False(shell.IsWelcomeVisible);
            shell.Chat.ApplyStatus(new RemoteChatStatus { ChatId = id, IsBusy = true });
            Pump(window);
            Assert.True(shell.Chat.IsCompanionTyping);
            Assert.True(shell.Chat.ShowsWorkingIndicator);
            // At work its face wears a ring, which nothing around it cuts.
            var ring = Required<ContentControl>(view, "HeaderCompanionFace").GetVisualDescendants().OfType<Control>()
                .Single(part => part is { Name: "PART_Ring", IsEffectivelyVisible: true });
            Assert.All(ring.GetVisualAncestors().OfType<Control>().Where(static around => around.ClipToBounds), around =>
                Assert.True(new Rect(around.Bounds.Size).Contains(new Rect(ring.TranslatePoint(default, around)!.Value, ring.Bounds.Size)),
                    $"{around.GetType().Name} {around.Name} cuts it"));
            shell.Chat.ApplyStatus(new RemoteChatStatus { ChatId = id });

            // Its header opens its sheet over the chat, with the model it talks on right under its name.
            shell.Chat.PromptText = "Keep my draft";
            await Settle(() => !shell.IsDrawerPresented && !shell.IsModalSheetPresented);
            PumpFrame(window);
            Tap(window, Required<Button>(view, "HeaderDetailsButton"));
            await SheetShown();
            Assert.True(shell.MyLumiDraft?.IsEditing);
            Assert.False(shell.Chat.IsCompanionCardOpen);
            Assert.False(shell.Chat.IsRunSettingsSheetOpen);
            var cost = Required<Border>(view, "MyLumiSessionCost");
            Assert.False(cost.IsVisible);
            shell.Chat.ApplyStatus(new RemoteChatStatus { ChatId = id, SessionCost = new(17, "credits") });
            Pump(window);
            Assert.True(cost.IsEffectivelyVisible);
            Assert.Equal("17 credits", cost.FindControl<TextBlock>("SessionCostValue")!.Text);
            shell.Chat.ApplyStatus(new RemoteChatStatus { ChatId = id });
            Pump(window);
            Assert.False(cost.IsVisible);
            Assert.True(Required<ChatDetailView>(view, "ChatSurface").IsEffectivelyVisible);
            Assert.False(Required<Button>(view, "MyLumiSetupSave").IsEffectivelyVisible);
            var modelPill = Required<Button>(view, "MyLumiModelButton");
            Assert.True(modelPill.IsEffectivelyVisible);
            Assert.True(modelPill.Bounds.Height >= 48);
            Assert.StartsWith(ChatSessionStrings.Get("ChatDefaultsModel") + " · ", Required<TextBlock>(view, "MyLumiModelSummary").Text);

            Tap(window, modelPill);
            PumpFrame(window);
            Assert.True(shell.MyLumiDraft?.ShowsModels);
            Assert.Contains(shell.MyLumiDraft!.Models, choice => choice.Id == "agent:claude:opus");
            var opus = Required<ItemsControl>(view, "MyLumiModels").GetVisualDescendants().OfType<Button>()
                .Single(button => button.DataContext is MyLumiChoice { Id: "claude-opus-5.5" });
            Tap(window, opus);
            PumpFrame(window);
            Assert.False(shell.MyLumiDraft?.ShowsModels);
            Assert.Equal(shell.Chat.PickerModelName("claude-opus-5.5"), Required<TextBlock>(view, "MyLumiModelSummary").Text);
            Tap(window, Required<Button>(view, "MyLumiSetupSave"));
            await Settle(() => !shell.IsMyLumiSetupOpen && !shell.IsSavingMyLumi);
            var edit = SetupCommands()[^1];
            Assert.Equal("edit", edit.Get("operation"));
            Assert.Equal("claude-opus-5.5", edit.Get("model"));
            Assert.False(edit.Arguments.ContainsKey("name"));
            Assert.False(edit.Arguments.ContainsKey("photo"));
            Assert.Equal(id, shell.Chat.ChatId);
            Assert.Equal("Keep my draft", shell.Chat.PromptText);

            // Back closes it, leaving the chat as it was.
            await Settle(() => !shell.IsModalSheetPresented);
            PumpFrame(window);
            Tap(window, Required<Button>(view, "HeaderDetailsButton"));
            await Settle(() => shell.IsMyLumiSetupOpen);
            // What changed in it goes with it, and holds nobody on this computer.
            shell.MyLumiDraft!.Name = "Someone else";
            Assert.False(shell.CanSwitchComputer);
            shell.GoBackCommand.Execute(null);
            Assert.False(shell.IsMyLumiSetupOpen);
            Assert.True(shell.CanSwitchComputer);
            Assert.Equal(id, shell.Chat.ChatId);
            Assert.Equal("Keep my draft", shell.Chat.PromptText);

            // Settings opens the same sheet over Settings, with what was saved.
            shell.SelectPlace(MobilePlace.Settings);
            await Task.Delay(260);
            PumpFrame(window);
            Tap(window, Required<Button>(view, "SettingsMyLumiRow"));
            await SheetShown();
            Assert.True(shell.MyLumiDraft?.IsEditing);
            Assert.True(shell.MyLumiDraft?.HasImage);
            Assert.Equal("Nova", Required<TextBox>(view, "MyLumiNameBox").Text);
            Assert.Equal(shell.Chat.PickerModelName("claude-opus-5.5"), Required<TextBlock>(view, "MyLumiModelSummary").Text);
            window.Width = 380;
            Pump(window);
            var drawer = Required<StrataNavigationDrawer>(view, "NavDrawer");
            Assert.False(drawer.IsDragEnabled);
            shell.GoBackCommand.Execute(null);
            Pump(window);
            Assert.False(shell.IsMyLumiSetupOpen);
            Assert.True(drawer.IsDragEnabled);
            Assert.True(Required<MobileSettingsView>(view, "SettingsPage").IsEffectivelyVisible);
            Assert.Equal(2, SetupCommands().Length);

            // Turning it off from Settings leaves the user in Settings, where it can be met again.
            await Settle(() => !shell.IsModalSheetPresented);
            PumpFrame(window);
            Tap(window, Required<Button>(view, "SettingsMyLumiRow"));
            await SheetShown();
            var turnOff = Required<Button>(view, "MyLumiTurnOff");
            turnOff.BringIntoView();
            PumpFrame(window);
            Tap(window, turnOff);
            await Settle(() => !shell.IsMyLumiSetupOpen && !shell.IsSavingMyLumi);
            Assert.Equal(RemoteProtocol.MyLumiOperations.TurnOff, SetupCommands()[^1].Get("operation"));
            Assert.Equal(MobilePage.Settings, shell.Page);
            Assert.True(Required<MobileSettingsView>(view, "SettingsPage").IsEffectivelyVisible);
            Assert.True(shell.ShowMyLumiInvite);

            RemoteCommand[] SetupCommands()
            {
                lock (desktop.ReceivedCommands)
                    return [.. desktop.ReceivedCommands.Where(command => command.Action == RemoteProtocol.Actions.ConfigureMyLumi)];
            }

            Button FaceButton(Func<MyLumiChoice, bool> match) =>
                Required<ItemsControl>(view, "MyLumiFaces").GetVisualDescendants().OfType<Button>()
                    .Single(button => button.DataContext is MyLumiChoice face && match(face));

            // Its light falls from the sheet's very top, inside its edge, and stands around the face wherever that scrolls.
            void AssertLightAroundTheFace()
            {
                var sheet = Required<StrataBottomSheet>(view, "MyLumiSheet").GetVisualDescendants().OfType<Border>()
                    .Single(static part => part.Name == "PART_Sheet");
                var light = Required<Border>(view, "MyLumiSetupLightArea");
                Assert.Equal(default, light.TranslatePoint(default, sheet)!.Value);
                Assert.Equal(sheet.Bounds.Width, light.Bounds.Width, 1);
                var face = Required<StrataAvatar>(view, "MyLumiSetupAvatar");
                var halo = Required<Avalonia.Controls.Shapes.Ellipse>(view, "MyLumiSetupHalo");
                var (at, from) = (face.TranslatePoint(face.Bounds.Center, sheet)!.Value, halo.TranslatePoint(new Rect(halo.Bounds.Size).Center, sheet)!.Value);
                Assert.True(Point.Distance(at, from) < 1, $"its face is at {at}, its light at {from}");
            }

            // The sheet has risen and a frame shows it, so a finger lands where it is drawn.
            async Task SheetShown()
            {
                await Settle(() => Required<StrataBottomSheet>(view, "MyLumiSheet").IsPresented);
                await Task.Delay(260);
                PumpFrame(window);
            }

            async Task Settle(Func<bool> ready)
            {
                for (var i = 0; i < 250 && !ready(); i++)
                {
                    Pump(window);
                    await Task.Delay(10);
                }
                Pump(window);
                Assert.True(ready());
            }
        });

    /// <summary>The PC says how long ago a chat was only when something about it changes, which can be hours before the bell opens.</summary>
    [Fact]
    public Task AWaitingChatsTimeGoesOnWithoutThePc() => RunUiAsync(320, (shell, _, _) =>
    {
        shell.ChatList.Apply(new RemoteChatPage
        {
            Inbox = new(0, 2,
            [
                new RemoteLaunchpadChat { ChatId = Guid.NewGuid(), TimeLabel = "just now", At = DateTimeOffset.Now.AddHours(-2) },
                new RemoteLaunchpadChat { ChatId = Guid.NewGuid(), TimeLabel = "from an older PC" }
            ])
        });
        var refreshed = 0;
        shell.DrawerInbox!.Chats[0].PropertyChanged += (_, e) => refreshed += e.PropertyName == nameof(LaunchpadChatItem.TimeLabel) ? 1 : 0;
        shell.OpenDrawerInboxCommand.Execute(null);
        Assert.Equal(["2h ago", "from an older PC"], shell.DrawerInbox.Chats.Select(chat => chat.TimeLabel));
        Assert.Equal(1, refreshed);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(320)]
    [InlineData(984)]
    public Task DrawerBellOpensTheAllProjectInboxAndFollowsItWithoutMovingTheList(double width) =>
        RunUiAsync(width, async (shell, view, window) =>
        {
            shell.IsNavigationOpen = true;
            var waiting = new RemoteLaunchpadChat { ChatId = Guid.NewGuid(), Title = "Review", IsWaiting = true, Meta = "Which build?" };
            var reply = new RemoteLaunchpadChat { ChatId = Guid.NewGuid(), Title = "Travel", Meta = "Trip" };
            var original = shell.Chat.ChatId;
            var bell = Required<Button>(view, "DrawerInboxButton");
            Assert.False(bell.IsVisible);
            shell.ChatList.Apply(new RemoteChatPage
            {
                Inbox = new(1, 2, [waiting, reply]),
                Groups = [new RemoteChatGroup { Label = "Pinned", Chats = [new RemoteChat { Id = original, Title = "First", IsPinned = true }] }]
            });
            await Task.Delay(280);
            PumpFrame(window);
            var list = Required<ItemsControl>(view, "DrawerChatGroups");
            var origin = list.TranslatePoint(default, window);
            Assert.DoesNotContain(list.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == "Pinned");
            Assert.True(Required<Button>(list, "ChatPinButton").IsEffectivelyVisible);
            Assert.True(bell.Bounds.Height >= 48 && bell.Bounds.Width >= 48);
            Assert.False(Required<StackPanel>(bell, "NotificationActivity").IsEffectivelyVisible);
            Assert.Equal("1 needs you", Required<TextBlock>(bell, "UnreadSummaryLabel").Text);
            Assert.Contains("pending", Required<Border>(bell, "NotificationStatusDot").Classes);
            TouchTap(window, HitPoint(window, bell, null));
            await Task.Delay(280);
            PumpFrame(window);
            var sheet = Required<StrataBottomSheet>(view, "LaunchpadNeedsYouSheet");
            Assert.True(sheet.IsPresented);
            Assert.False(Required<Button>(sheet, "InboxPauseAllButton").IsEffectivelyVisible);
            Assert.False(Required<Button>(sheet, "InboxResumeAllButton").IsEffectivelyVisible);
            Assert.False(shell.CanDragDrawer);
            Assert.Equal(origin, list.TranslatePoint(default, window));
            var surface = Required<Border>(sheet, "PART_Sheet");
            var bounds = new Rect(surface.Bounds.Size).TransformToAABB(surface.TransformToVisual(view)!.Value);
            if (shell.CanDockDrawer)
                Assert.True(bounds.Left >= shell.DrawerWidth);
            else
                Assert.Equal(window.Height - shell.SafeAreaSheetMargin.Bottom, bounds.Bottom, 1);
            var rows = Required<ItemsControl>(sheet, "NotificationList");
            Assert.Equal([waiting.ChatId, reply.ChatId], rows.Items.Cast<LaunchpadChatItem>().Select(c => c.ChatId));
            shell.GoBackCommand.Execute(null);
            Assert.False(shell.IsNeedsYouSheetOpen);
            Assert.True(shell.IsNavigationOpen);
            Assert.Equal(original, shell.Chat.ChatId);
            await Task.Delay(StrataBottomSheet.CloseDuration + TimeSpan.FromMilliseconds(40));

            shell.ChatList.ApplyLive(new RemoteChatPage { IsPatch = true, Inbox = new(0, 1, [reply]) });
            shell.ChatList.ApplyLive(new RemoteChatPage { IsPatch = true });
            PumpFrame(window);
            Assert.Equal("1 unread", Required<TextBlock>(bell, "UnreadSummaryLabel").Text);
            TouchTap(window, HitPoint(window, bell, null));
            await Task.Delay(280);
            PumpFrame(window);
            var choice = Assert.Single(rows.GetVisualDescendants().OfType<Button>());
            Assert.True(choice.Bounds.Height >= 48);
            TouchTap(window, HitPoint(window, choice, null));
            Assert.False(shell.IsNeedsYouSheetOpen);
            Assert.Equal(reply.ChatId, shell.Chat.ChatId);
        });

    [Fact]
    public Task DrawerActivityActionsAreTouchReachableAndSendExplicitPauseIntent() =>
        RunUiAsync(320, async (shell, view, window) =>
        {
            await using var desktop = new FakeLumiDesktop
            {
                CommandResultFactory = _ => new RemoteCommandResult { Error = "Could not change chat state." }
            };
            desktop.Capabilities.Add(RemoteProtocol.Capabilities.BulkChatPauseV1);
            desktop.Start();
            await PairAsync(shell, desktop);
            shell.IsNavigationOpen = true;
            shell.ChatList.ApplyLive(new RemoteChatPage
            {
                IsPatch = true, Inbox = new(0, 0, []) { RunningCount = 2, PausedCount = 1 }
            });
            await Task.Delay(280);
            PumpFrame(window);
            var bell = Required<Button>(view, "DrawerInboxButton");
            Assert.True(Required<StackPanel>(bell, "NotificationActivity").IsEffectivelyVisible);
            Assert.Equal("2", Required<TextBlock>(bell, "NotificationActivityCount").Text);
            Assert.Contains("2 active · 1 paused", AutomationProperties.GetName(bell));
            TouchTap(window, HitPoint(window, bell, null));
            // The first rendered frame starts the slide. Hit-test once the handle has reached its resting place.
            PumpFrame(window);
            await Task.Delay(StrataBottomSheet.OpenDuration + TimeSpan.FromMilliseconds(40));
            PumpFrame(window);
            var sheet = Required<StrataBottomSheet>(view, "LaunchpadNeedsYouSheet");
            Assert.False(Required<TextBlock>(sheet, "NotificationEmpty").IsEffectivelyVisible);
            Assert.Equal("2", Required<TextBlock>(sheet, "InboxPauseAllCount").Text);
            Assert.Equal("1", Required<TextBlock>(sheet, "InboxResumeAllCount").Text);
            foreach (var name in new[] { "InboxPauseAllButton", "InboxResumeAllButton" })
            {
                var button = Required<Button>(sheet, name);
                Assert.True(button.Bounds.Width >= 48 && button.Bounds.Height >= 48);
                TouchTap(window, HitPoint(window, button, null));
                await (name == "InboxPauseAllButton" ? shell.PauseAllChatsCommand : shell.ResumeAllChatsCommand).ExecutionTask!
                    .WaitAsync(TimeSpan.FromSeconds(5));
                PumpFrame(window);
                Assert.Contains(sheet.GetVisualDescendants().OfType<TextBlock>(),
                    text => text.IsEffectivelyVisible && text.Text == "Could not change chat state.");
            }
            Assert.Equal([true, false], desktop.ReceivedCommands
                .Where(command => command.Action == RemoteProtocol.Actions.SetAllChatsPaused)
                .Select(command => command.GetBool("paused")));

            var resume = Required<Button>(view, "InboxResumeAllButton");
            var splitWidth = resume.Bounds.Width;
            shell.ChatList.ApplyLive(new RemoteChatPage { IsPatch = true, Inbox = new(0, 0, []) { PausedCount = 3 } });
            PumpFrame(window);
            Assert.Equal("3", Required<TextBlock>(bell, "NotificationActivityCount").Text);
            Assert.Equal("3", Required<TextBlock>(resume, "InboxResumeAllCount").Text);
            Assert.False(Required<Button>(view, "InboxPauseAllButton").IsEffectivelyVisible);
            Assert.True(resume.Bounds.Width > splitWidth);
        });

#if DEBUG
    [Theory]
    [InlineData(360)]
    [InlineData(984)]
    public Task ChatFiltersAreTouchReachableAndCombineWithoutChangingTheOpenChat(double width) =>
        RunUiAsync(width, async (shell, view, window) =>
        {
            shell.IsNavigationOpen = true;
            var current = shell.Chat.ChatId;
            await Task.Delay(260);
            PumpFrame(window);
            Tap(window, Required<Button>(view, "DrawerProjectButton"));
            await Task.Delay(290);
            PumpFrame(window);
            var sheet = Required<StrataBottomSheet>(view, "ProjectPickerSheet");
            var surface = Required<Border>(sheet, "PART_Sheet");
            var bounds = new Rect(surface.Bounds.Size).TransformToAABB(surface.TransformToVisual(view)!.Value);
            if (width == 984)
            {
                Assert.True(bounds.Left >= shell.DrawerWidth);
                Assert.InRange(bounds.Width, 500, 560);
                Assert.True(bounds.Top >= shell.SafeAreaSheetMargin.Top - 1);
            }
            else
            {
                Assert.Equal(shell.SafeAreaSheetMargin.Left, bounds.Left, 1);
                Assert.Equal(window.Height - shell.SafeAreaSheetMargin.Bottom, bounds.Bottom, 1);
            }
            var tags = Required<WrapPanel>(view, "ShelfTagFilters");
            var states = Required<Avalonia.Controls.Primitives.UniformGrid>(view, "ShelfStatusFilters");
            Avalonia.Controls.Primitives.ToggleButton Choice(Panel host, string label) =>
                host.Children.OfType<Avalonia.Controls.Primitives.ToggleButton>()
                    .Single(b => b.Tag is ChatFilterOption choice && choice.Name == label);
            void Pick(Button button)
            {
                Assert.True(button.Bounds.Height >= 48 && button.Bounds.Width >= 48, $"{button} {button.Bounds}");
                button.BringIntoView();
                PumpFrame(window);
                TouchTap(window, HitPoint(window, button, null));
                PumpFrame(window);
            }

            var search = Required<TextBox>(view, "ProjectFilterSearchBox");
            // A phone's keyboard covers half the choices, so it waits until the search is tapped.
            Assert.False(search.IsFocused);
            Assert.Equal(width == 984 ? "Search projects and tags…" : "Search…", search.PlaceholderText);
            search.Text = "rev";
            PumpFrame(window);
            Assert.Empty(Required<ItemsControl>(view, "ProjectFilterResults").Items);
            Assert.True(Required<Button>(view, "ShelfClearSearchButton").IsEffectivelyVisible);
            Pick(Choice(tags, "Review"));
            Assert.Equal("", search.Text);
            Assert.False(search.IsFocused);
            Pick(Choice(tags, "Bug"));
            Assert.Equal(2, tags.Children.OfType<Avalonia.Controls.Primitives.ToggleButton>().Count(tag => tag.IsChecked == true));
            var working = Choice(states, "Working");
            Assert.Contains("· 1", AutomationProperties.GetName(working));
            Pick(working);
            Assert.False(shell.DraftGroupByStatus);
            Pick(Required<ToggleSwitch>(view, "GroupByStatusToggleButton"));
            Assert.True(shell.IsProjectPickerOpen);
            Assert.False(shell.ChatList.HasChatFilters);
            Assert.Equal("Show 1 chat", shell.ShowFilteredChatsLabel);
            Pick(Required<Button>(view, "ShowFilteredChatsButton"));
            Assert.False(shell.IsProjectPickerOpen);
            Assert.Equal(current, shell.Chat.ChatId);
            var group = Assert.Single(shell.ChatList.Groups);
            Assert.Equal("Working", group.Label);
            Assert.Equal("Mobile glass redesign", Assert.Single(group.Chats).Title);
            Assert.Equal("Review · Bug · Working", shell.ChatScopeDescription);
            Assert.NotNull(shell.ChatList.CompanionChat);
            await Task.Delay(StrataBottomSheet.CloseDuration + TimeSpan.FromMilliseconds(60));
            PumpFrame(window);
            Assert.Equal("+2", Required<TextBlock>(view, "DrawerProjectMeta").Text);
            var clear = Required<Button>(view, "DrawerClearScopeButton");
            Assert.True(clear.Bounds.Width >= 48 && clear.Bounds.Height >= 48);
            TouchTap(window, HitPoint(window, clear, null));
            Assert.Equal("All chats", shell.ProjectSwitcherTitle);
            Assert.Equal(current, shell.Chat.ChatId);
        }, setup: DesignPreview.Apply);

    [Fact]
    public Task ShortDrawerShowsSearchMatchesAndNewResultsEvenAfterScrollingToTheEnd() =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            window.Height = 374;
            shell.IsNavigationOpen = true;
            await Task.Delay(260);
            PumpFrame(window);
            var history = Required<ScrollViewer>(view, "DrawerScroll");
            history.ScrollToEnd();
            PumpFrame(window);
            Assert.True(history.Offset.Y > 0);

            Tap(window, Required<Button>(view, "DrawerProjectButton"));
            await Task.Delay(290);
            PumpFrame(window);
            var choices = Required<ScrollViewer>(view, "ShelfFiltersScroller");
            choices.ScrollToEnd();
            PumpFrame(window);
            Assert.True(choices.Offset.Y > 0);
            Required<TextBox>(view, "ProjectFilterSearchBox").Text = "fluent";
            PumpFrame(window);

            var project = Assert.Single(Required<ItemsControl>(view, "ProjectFilterResults")
                .GetVisualDescendants().OfType<Button>());
            Tap(window, project);
            await Task.Delay(StrataBottomSheet.CloseDuration + TimeSpan.FromMilliseconds(60));
            PumpFrame(window);
            Assert.Equal("Fluent Search", shell.ActiveProject);
            Assert.Equal(0, history.Offset.Y);
            Assert.NotEmpty(shell.ChatList.Groups);
        }, setup: DesignPreview.Apply);
#endif

    [Fact]
    public Task NeedsYouStaysOnTheConversationSideOfTheHingeWhenTheListIsCollapsed() =>
        RunUiAsync(884, async (shell, view, window) =>
        {
            view.Posture = FoldPosture.BookVerticalHinge;
            view.HingeSize = 24;
            view.HingePosition = 430;
            shell.IsSidebarCollapsed = true;
            shell.Chat.Reset(Guid.Empty, "New chat");
            shell.ApplyNewChatExperience(new RemoteNewChatExperience
            {
                NeedsYou = "1 chat needs you",
                NeedsYouChats = [new() { ChatId = Guid.NewGuid(), Title = "Review" }]
            });
            await Task.Delay(280);
            PumpFrame(window);
            Assert.False(shell.IsDrawerDocked);
            Tap(window, Required<Button>(view, "WelcomeNeedsYou"));
            await Task.Delay(280);
            PumpFrame(window);
            var sheet = Required<StrataBottomSheet>(view, "LaunchpadNeedsYouSheet");
            Assert.True(sheet.IsPresented);
            var surface = Required<Border>(sheet, "PART_Sheet");
            var bounds = new Rect(surface.Bounds.Size).TransformToAABB(surface.TransformToVisual(view)!.Value);
            Assert.InRange(bounds.Left, 454, view.Bounds.Width - surface.Bounds.Width);
        });

    [Fact]
    public Task ProjectPickerKeepsLargeCatalogsVirtualizedAndAvoidsTheBookHinge() =>
        RunUiAsync(884, async (shell, view, window) =>
        {
            view.Posture = Lumi.Mobile.Layout.FoldPosture.BookVerticalHinge;
            view.HingeSize = 24;
            view.HingePosition = 430;
            Pump(window);
            await Task.Delay(260);
            Tap(window, Required<Button>(view, "DrawerProjectButton"));
            await Task.Delay(280);
            Pump(window);
            var sheet = Required<StrataBottomSheet>(view, "ProjectPickerSheet");
            var surface = Required<Border>(sheet, "PART_Sheet");
            Assert.True(surface.TranslatePoint(default, view)!.Value.X >= 430 + 24);
            Assert.True(surface.TranslatePoint(new Point(surface.Bounds.Width, 0), view)!.Value.X <= view.Bounds.Width);
            var list = Required<ItemsControl>(sheet, "ProjectFilterResults");
            var realized = list.GetVisualDescendants().OfType<Button>().Count();
            Assert.InRange(realized, 1, 40);
            Assert.False(Required<Button>(sheet, "ShowFilteredChatsButton").IsEffectivelyVisible);
            Required<TextBox>(sheet, "ProjectFilterSearchBox").Text = "399";
            Pump(window);
            var result = Assert.Single(list.GetVisualDescendants().OfType<Button>());
            Assert.Equal("Project 399", Assert.IsType<ChatFilterOption>(result.Tag).Name);
            Assert.True(shell.IsModalSheetPresented);
            shell.GoBackCommand.Execute(null);
            await Task.Delay(StrataBottomSheet.CloseDuration + TimeSpan.FromMilliseconds(60));
            Pump(window);
            Assert.False(shell.IsModalSheetPresented);
        }, setup: shell =>
        {
            foreach (var index in Enumerable.Range(0, 400))
                shell.Projects.Add(new ProjectPickViewModel
                {
                    Id = Guid.NewGuid(), Name = $"Project {index:000}"
                });
        });

    [Theory]
    [InlineData(360)]
    [InlineData(1100)]
    public Task FooterProjectPickerSelectsExplicitScopesAndBackPreservesTheDrawer(double width) =>
        RunUiAsync(width, async (shell, view, window) =>
        {
            shell.IsNavigationOpen = true;
            await Task.Delay(260);
            Pump(window);
            var pickerButton = Required<Button>(view, "DrawerProjectButton");
            var label = Required<TextBlock>(view, "DrawerProjectLabel");
            var currentChatId = shell.Chat.ChatId;
            Assert.Equal("All chats", label.Text);
            Assert.Null(shell.ChatList.ProjectFilterId);
            Tap(window, pickerButton);
            await Task.Delay(260);
            Pump(window);
            Assert.True(shell.IsProjectPickerOpen);
            Assert.True(shell.CanGoBack);
            Assert.False(shell.CanDragDrawer);
            var list = Required<ItemsControl>(view, "ProjectFilterResults");
            Button ProjectRow() => list.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Tag is ChatFilterOption project && project.Id == shell.Projects[0].Id);
            Tap(window, ProjectRow());
            Assert.False(shell.IsProjectPickerOpen);
            Assert.True(shell.IsNavigationOpen);
            Assert.Equal(shell.Projects[0].Id, shell.ChatList.ProjectFilterId);
            Assert.Equal(currentChatId, shell.Chat.ChatId);
            Assert.Equal("Lumi", label.Text);

            await Task.Delay(240);
            Tap(window, pickerButton);
            await Task.Delay(260);
            Pump(window);
            // As on the desktop, the chosen project again takes it back.
            Tap(window, ProjectRow());
            Assert.Null(shell.ActiveProjectId);
            Assert.False(shell.IsProjectPickerOpen);
            await Task.Delay(240);
            Tap(window, pickerButton);
            await Task.Delay(260);
            Pump(window);
            Tap(window, ProjectRow());

            await Task.Delay(240);
            Tap(window, pickerButton);
            await Task.Delay(260);
            Pump(window);
            shell.GoBackCommand.Execute(null);
            Assert.False(shell.IsProjectPickerOpen);
            Assert.True(shell.IsNavigationOpen);
            Assert.Equal("Lumi", label.Text);

            await Task.Delay(240);
            // New chat sits at the top right: beside search in the list on a phone, and in the chat's bar
            // beside a docked list. Either starts the chat in the project the list shows.
            Tap(window, Required<Button>(view, shell.CanDockDrawer ? "NewChatButton" : "DrawerNewChatButton"));
            Assert.Equal(shell.Projects[0].Id.ToString(), shell.Chat.ProjectValue);
            Assert.Equal("Lumi", shell.Chat.ProjectName);

            shell.IsNavigationOpen = true;
            await Task.Delay(260);
            Pump(window);
            Tap(window, pickerButton);
            await Task.Delay(260);
            Pump(window);
            Tap(window, Required<Button>(view, "ShelfClearAllButton"));
            Assert.Null(shell.ActiveProjectId);
            Assert.Null(shell.ChatList.ProjectFilterId);
            Assert.Null(shell.Chat.ProjectValue);
            Assert.Equal("All chats", label.Text);
            Assert.False(shell.IsProjectPickerOpen);
        }, setup: shell =>
        {
            shell.Projects.Add(new ProjectPickViewModel { Id = Guid.NewGuid(), Name = "Lumi" });
            shell.Projects.Add(new ProjectPickViewModel { Id = Guid.NewGuid(), Name = "Everyday life" });
        });

    [Fact]
    public Task EmptyProjectPickerCanDismissWithoutChangingItsDefaultScope() =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            shell.IsNavigationOpen = true;
            await Task.Delay(260);
            Pump(window);
            Tap(window, Required<Button>(view, "DrawerProjectButton"));
            await Task.Delay(260);
            Pump(window);
            Assert.Empty(Required<ItemsControl>(view, "ProjectFilterResults")
                .GetVisualDescendants().OfType<Button>());
            Assert.False(Required<Button>(view, "ShelfClearAllButton").IsEffectivelyVisible);
            shell.GoBackCommand.Execute(null);
            Assert.False(shell.IsProjectPickerOpen);
            Assert.Equal("All chats", shell.ProjectSwitcherTitle);
            shell.OpenProjectPickerCommand.Execute(null);
            shell.IsPaired = false;
            Assert.False(shell.IsProjectPickerOpen);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TabletDrawerMotionDoesNotRemeasureTheTranscriptAtEveryStep(bool readingHistory) =>
        RunUiAsync(900, async (shell, view, window) =>
        {
            var drawer = Required<StrataNavigationDrawer>(view, "NavDrawer");
            var body = Required<Border>(view, "ChatTranscriptSideInset");
            var payload = Assert.IsType<StackPanel>(body.Child);
            var probe = new WidthMeasureProbe();
            payload.Children.Add(probe);
            await Task.Delay(260);
            Pump(window);
            var chatShell = Required<StrataChatShell>(view, "ChatShell");
            if (readingHistory)
            {
                chatShell.PreserveViewport();
                chatShell.ScrollToVerticalOffset(120);
            }
            else
                chatShell.JumpToLatest();
            Pump(window);

            foreach (var direction in new[] { -1, 1 })
            {
                var widthBefore = body.Bounds.Width;
                var measuresBefore = probe.Measures;
                var offsetBefore = chatShell.VerticalOffset;
                for (var step = 0; step < 8; step++)
                {
                    drawer.RaiseEvent(new EdgeDragEventArgs(
                        EdgeDragGestureRecognizer.EdgeDragEvent, direction * 28, 600 + direction * (step + 1) * 28));
                    Pump(window);
                    Assert.Equal(widthBefore, body.Bounds.Width, precision: 1);
                    Assert.Equal(measuresBefore, probe.Measures);
                    if (step == 3)
                    {
                        drawer.RaiseEvent(new EdgeDragEventArgs(
                            EdgeDragGestureRecognizer.EdgeDragEvent, -direction * 16, 600));
                        Pump(window);
                        Assert.Equal(widthBefore, body.Bounds.Width, precision: 1);
                        Assert.Equal(measuresBefore, probe.Measures);
                    }
                }
                drawer.RaiseEvent(new EdgeDragEndedEventArgs(EdgeDragGestureRecognizer.EdgeDragEndedEvent, 0));
                await Task.Delay(300);
                Pump(window);
                Assert.True(double.IsNaN(body.Width));
                Assert.True(Math.Abs(body.Bounds.Width - widthBefore) > 20);
                Assert.InRange(probe.Measures - measuresBefore, 1, 2);
                Assert.Equal(!readingHistory, chatShell.IsFollowingTail);
                if (readingHistory)
                    Assert.Equal(offsetBefore, chatShell.VerticalOffset, precision: 1);
                else
                    Assert.InRange(chatShell.CurrentDistanceFromBottom, 0, 1);
                output.WriteLine($"{(direction < 0 ? "Close" : "Open")}: payload measures during drag 0; "
                                 + $"settle measures {probe.Measures - measuresBefore}.");
            }

            drawer.RaiseEvent(new EdgeDragEventArgs(EdgeDragGestureRecognizer.EdgeDragEvent, -28, 500));
            Pump(window);
            Assert.False(double.IsNaN(body.Width));
            window.Width = 412;
            Pump(window);
            Assert.False(shell.CanDockDrawer);
            Assert.True(double.IsNaN(body.Width));
        }, setup: shell => shell.Chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = shell.Chat.ChatId, Revision = 1, TotalRawMessageCount = 8, WindowEndMessageIndex = 8,
            Turns = Enumerable.Range(0, 8).Select(index => new RemoteTranscriptTurn
            {
                Id = $"width-turn-{index}",
                Items = [new RemoteTranscriptItem
                {
                    Id = $"width-answer-{index}", Kind = RemoteProtocol.ItemKinds.Assistant,
                    Text = string.Join(" ", Enumerable.Repeat(
                        "The conversation should stay readable while navigation moves beside it.", 30))
                }]
            }).ToList()
        }));

    [Fact]
    public Task DockedSidebarButtonMovesBothCanvasEdgesContinuouslyAndReversesWithoutJumping() =>
        RunUiAsync(1100, async (shell, view, window) =>
        {
            var drawer = Required<StrataNavigationDrawer>(view, "NavDrawer");
            var panel = Required<Avalonia.Controls.Presenters.ContentPresenter>(drawer, "PART_Panel");
            var chat = Required<ChatDetailView>(view, "ChatSurface");
            var menu = Required<Button>(view, "MenuButton");
            await Task.Delay(220);
            Pump(window);
            Assert.True(shell.IsDrawerDocked);
            Assert.False(drawer.IsModal);
            Assert.True(drawer.IsOpen);
            Assert.True(menu.IsEffectivelyVisible);
            Assert.Equal("Hide chats", AutomationProperties.GetName(menu));
            Assert.Single(view.GetVisualDescendants().OfType<MobileDrawerView>());
            // The desktop's sidebar toggle: a frame whose list column is filled while the chats show.
            var glyph = Required<Panel>(menu, "MenuSidebarIcon");
            Assert.True(glyph.IsEffectivelyVisible);
            Assert.False(Required<PathIcon>(menu, "MenuBackIcon").IsEffectivelyVisible);
            Assert.DoesNotContain("collapsed", glyph.Classes);
            var column = glyph.GetVisualChildren().OfType<Border>().Single(border => border.Classes.Contains("sidebar-glyph-column"));
            Assert.Equal(1, column.Opacity, 2);
            var chatWidth = chat.Bounds.Width;
            var chatResizes = 0;
            chat.SizeChanged += (_, _) => chatResizes++;
            var transform = panel.RenderTransform;
            var motionLayoutChanges = 0;
            drawer.PropertyChanged += (_, change) =>
            {
                if (change.Property == StrataNavigationDrawer.PanelWidthProperty
                    || change.Property == StrataNavigationDrawer.IsModalProperty
                    || change.Property == Visual.FlowDirectionProperty)
                    motionLayoutChanges++;
            };
            await AssertDockedCanvasGeometry(view, drawer, "open");

            Tap(window, menu);
            Assert.True(shell.IsSidebarCollapsed);
            Assert.Contains("collapsed", glyph.Classes);
            Assert.True(drawer.Progress > 0, "The button must not snap to the closed endpoint.");
            await AssertDockedCanvasGeometry(view, drawer, "button release");
            await Task.Delay(55);
            Pump(window);
            Assert.InRange(drawer.Progress, 0.001, 0.999);
            Assert.InRange(chat.Bounds.Width, chatWidth + 1, drawer.Bounds.Width - 1);
            await AssertDockedCanvasGeometry(view, drawer, "button intermediate");
            await Task.Delay(200);
            Pump(window);
            Assert.Equal(0, drawer.Progress);
            // A closed list rests hidden in place, keeping what it built for the next open.
            Assert.False(panel.IsEffectivelyVisible);
            Assert.True(menu.IsEffectivelyVisible);
            // With the chats hidden the glyph's list column has emptied out.
            Assert.InRange(column.Opacity, 0, 0.1);

            shell.ToggleDrawerCommand.Execute(null);
            Pump(window);
            await AssertDockedCanvasGeometry(view, drawer, "opening start");
            await Task.Delay(220);
            shell.ToggleDrawerCommand.Execute(null);
            await Task.Delay(45);
            Pump(window);
            window.Width = 1080;
            Pump(window);
            Assert.InRange(drawer.Progress, 0.001, 0.999);
            await AssertDockedCanvasGeometry(view, drawer, "resize while settling");
            window.Width = 1100;
            Pump(window);
            var beforeReversal = drawer.Progress;
            var beforeReversalLeft = chat.TranslatePoint(default, drawer)!.Value.X;
            shell.ToggleDrawerCommand.Execute(null);
            Assert.Equal(beforeReversal, drawer.Progress);
            Assert.Equal(beforeReversalLeft, chat.TranslatePoint(default, drawer)!.Value.X);
            Pump(window);
            await AssertDockedCanvasGeometry(view, drawer, "reversal");
            await Task.Delay(220);
            Pump(window);
            Assert.True(panel.IsEffectivelyVisible);
            Assert.True(panel.IsEffectivelyEnabled);
            Assert.Equal(1, drawer.Progress, precision: 2);
            Assert.Same(transform, panel.RenderTransform);
            Assert.Equal(chatWidth, chat.Bounds.Width);
            Assert.True(chatResizes > 2, "The real conversation must resize during motion, not just on commit.");
            // DrawerWidth is re-notified by sidebar toggles, but equivalent binding values must not
            // reach ResetMotionForLayout and cancel a running settle.
            Assert.Equal(0, motionLayoutChanges);
            await AssertDockedCanvasGeometry(view, drawer, "reopened");
        });

    [Fact]
    public Task TabletChatAreaGesturesOpenAndCloseTheDockedPaneWithoutAModalOverlay() =>
        RunUiAsync(1100, async (shell, view, window) =>
        {
            var drawer = Required<StrataNavigationDrawer>(view, "NavDrawer");
            var editor = Assert.IsType<NativeComposerEditorHost>(
                Required<StrataChatComposer>(view, "Composer").EditorContent);
            await Task.Delay(220);
            Assert.True(drawer.IsDragEnabled);
            Assert.True(editor.IsVisible);
            drawer.RaiseEvent(new EdgeDragEventArgs(
                EdgeDragGestureRecognizer.EdgeDragEvent, -64, 500));
            Pump(window);
            Assert.InRange(drawer.Progress, 0, 1);
            Assert.True(shell.IsDrawerDocked);
            await AssertDockedCanvasGeometry(view, drawer, "close drag", verifyHits: true);
            drawer.RaiseEvent(new EdgeDragEndedEventArgs(
                EdgeDragGestureRecognizer.EdgeDragEndedEvent, 0));
            Assert.False(editor.IsVisible);
            await Task.Delay(45);
            Pump(window);
            await AssertDockedCanvasGeometry(view, drawer, "close settle");
            await Task.Delay(220);
            Pump(window);
            Assert.True(shell.IsSidebarCollapsed);
            Assert.False(shell.IsDrawerOverlay);
            Assert.Equal(0, shell.NavigationLeadingWidth);
            Assert.True(editor.IsVisible);

            drawer.RaiseEvent(new EdgeDragEventArgs(
                EdgeDragGestureRecognizer.EdgeDragEvent, 64, 560));
            Pump(window);
            Assert.False(editor.IsVisible);
            await AssertDockedCanvasGeometry(view, drawer, "open drag", verifyHits: true);
            drawer.RaiseEvent(new EdgeDragEndedEventArgs(
                EdgeDragGestureRecognizer.EdgeDragEndedEvent, 0));
            await Task.Delay(220);
            Pump(window);
            Assert.True(shell.IsDrawerDocked);
            Assert.False(shell.IsDrawerOverlay);
            // The docked list is the desktop sidebar's width: about a third of the window, 300 to 360 dp.
            Assert.Equal(360, shell.NavigationLeadingWidth);
            Assert.True(editor.IsVisible);
            Assert.False(drawer.GetVisualDescendants().OfType<Border>()
                .Single(border => border.Name == "PART_Scrim" && ReferenceEquals(border.TemplatedParent, drawer)).IsVisible);

            Tap(window, Required<Button>(view, "MenuButton"));
            Assert.True(shell.IsSidebarCollapsed);
            await Task.Delay(220);
            Pump(window);
            Assert.Equal(0, drawer.Progress);
            Assert.True(Required<Button>(view, "MenuButton").IsEffectivelyVisible);
        }, new FocusEditorFactory());

    private async Task AssertDockedCanvasGeometry(
        MobileShellView view, StrataNavigationDrawer drawer, string stage, bool verifyHits = false)
    {
        // A captured drag can hold an exact frame for hit testing. A live settle keeps advancing
        // while a composition commit is awaited, so check its current layout geometry synchronously.
        if (verifyHits)
        {
            await Avalonia.Rendering.Composition.ElementComposition.GetElementVisual(drawer)!
                .Compositor.RequestCommitAsync();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        var panel = Required<Avalonia.Controls.Presenters.ContentPresenter>(drawer, "PART_Panel");
        var canvas = Required<Border>(view, "ConversationFrame");
        var chat = Required<ChatDetailView>(view, "ChatSurface");
        // A closed panel rests hidden where it opens and takes no room.
        var panelRight = panel.IsVisible
            ? panel.TranslatePoint(new Point(panel.Bounds.Width, 0), drawer)!.Value.X
            : 0;
        var left = canvas.TranslatePoint(default, drawer)!.Value.X;
        var right = canvas.TranslatePoint(new Point(canvas.Bounds.Width, 0), drawer)!.Value.X;
        output.WriteLine($"{stage}: progress={drawer.Progress:F4}, sidebarRight={panelRight:F2}, "
            + $"canvas=[{left:F2},{right:F2}], chatWidth={chat.Bounds.Width:F2}");
        Assert.InRange(Math.Abs(left - panelRight), 0, 1);
        Assert.Equal(drawer.Bounds.Width, right, precision: 1);
        Assert.Equal(canvas.Bounds.Width, chat.Bounds.Width, precision: 1);
        if (!verifyHits)
            return;
        foreach (var x in new[] { left + 2, right - 2 })
        {
            var hit = Assert.IsAssignableFrom<Visual>(drawer.InputHitTest(new Point(x, 360)));
            Assert.True(ReferenceEquals(hit, canvas) || hit.GetVisualAncestors().Contains(canvas),
                $"{stage}: exposed canvas at x={x:F1} is instead covered by {hit.GetType().Name} "
                + string.Join("/", hit.GetVisualAncestors().OfType<Control>().Select(control => control.Name ?? control.GetType().Name)));
        }
    }

    [Fact]
    public Task TabletTouchMotionKeepsBoundedTranscriptAndNativeDraftThroughResizeAndReversal() =>
        RunUiAsync(1100, async (shell, view, window) =>
        {
            var drawer = Required<StrataNavigationDrawer>(view, "NavDrawer");
            var chat = Required<ChatDetailView>(view, "ChatSurface");
            var chatShell = Required<StrataChatShell>(view, "ChatShell");
            var transcript = Required<ItemsControl>(view, "Transcript");
            var composer = Required<StrataChatComposer>(view, "Composer");
            var editor = Assert.IsType<NativeComposerEditorHost>(composer.EditorContent);
            shell.Chat.ApplyTranscript(new RemoteTranscript
            {
                ChatId = shell.Chat.ChatId, Revision = 1, IsLatestWindow = true,
                TotalRawMessageCount = 20000, WindowStartMessageIndex = 19952,
                WindowEndMessageIndex = 20000, HasEarlierMessages = true,
                Status = new RemoteChatStatus { ChatId = shell.Chat.ChatId },
                Turns = Enumerable.Range(0, 24).Select(index => new RemoteTranscriptTurn
                {
                    Id = $"motion-turn-{index}",
                    Items =
                    [
                        new RemoteTranscriptItem
                        {
                            Id = $"motion-user-{index}", Kind = RemoteProtocol.ItemKinds.User,
                            Text = $"Explain step {index} and its trade-offs."
                        },
                        new RemoteTranscriptItem
                        {
                            Id = $"motion-answer-{index}", Kind = RemoteProtocol.ItemKinds.Assistant,
                            Text = $"### Step {index}\n\n"
                                + string.Concat(Enumerable.Repeat(
                                    "A **bounded transcript** keeps real markdown wrapping, `inline code`, "
                                    + "and a readable conversation mounted while navigation moves. ", 4))
                                + "\n\n- First detail\n- Second detail\n\n```csharp\nreturn result;\n```"
                        }
                    ]
                }).ToList()
            });
            shell.Chat.PromptText = "Keep the native draft through every frame.";
            await Task.Delay(280);
            Pump(window);
            var turns = shell.Chat.Turns.ToArray();
            var messages = transcript.GetVisualDescendants().OfType<StrataChatMessage>().ToArray();
            var markdown = transcript.GetVisualDescendants().OfType<StrataMarkdown>().ToArray();
            Assert.NotEmpty(messages);
            Assert.NotEmpty(markdown);
            Assert.True(chatShell.ExtentHeight > chatShell.ViewportHeight);
            Assert.True(chatShell.IsFollowingTail);

            var touch = new Avalonia.Input.Pointer(Avalonia.Input.Pointer.GetNextFreeId(), PointerType.Touch, true);
            var recognizer = drawer.GestureRecognizers.OfType<EdgeDragGestureRecognizer>().Single();
            var moveTouch = typeof(EdgeDragGestureRecognizer).GetMethod("PointerMoved",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var releaseTouch = typeof(EdgeDragGestureRecognizer).GetMethod("PointerReleased",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            chat.RaiseEvent(new PointerPressedEventArgs(chat, touch, drawer, new Point(650, 360), 1000,
                new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonPressed),
                KeyModifiers.None, 1));
            var frameTimes = new List<double>();
            var frameAllocations = new List<long>();
            var allocatedBytes = 0L;
            async Task Move(double x, ulong timestamp)
            {
                var args = new PointerEventArgs(InputElement.PointerMovedEvent, chat, touch, drawer,
                    new Point(x, 360), timestamp,
                    new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other), KeyModifiers.None);
                var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                // Headless has no raw touch injector. Deliver the captured touch directly to the
                // production recognizer, as EdgeDragGestureRecognizerTests do.
                moveTouch.Invoke(recognizer, [args]);
                window.UpdateLayout();
                frameTimes.Add(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                var frameBytes = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
                frameAllocations.Add(frameBytes);
                allocatedBytes += frameBytes;
                Dispatcher.UIThread.RunJobs();
                await AssertDockedCanvasGeometry(view, drawer, $"touch x={x}", verifyHits: true);
                output.WriteLine($"  input/layout: {frameTimes[^1]:F2}ms, {frameBytes} bytes");
                Assert.Same(editor, composer.EditorContent);
                var settled = drawer.Progress is <= 0.001 or >= 0.999;
                Assert.Equal(settled, editor.IsEffectivelyVisible);
                Assert.Equal(!settled, shell.IsNavigationCoveringContent);
                Assert.Equal(shell.Chat.PromptText, editor.Text);
                if (settled)
                {
                    var editorLeft = editor.TranslatePoint(default, drawer)!.Value.X;
                    var editorRight = editor.TranslatePoint(new Point(editor.Bounds.Width, 0), drawer)!.Value.X;
                    Assert.True(editorLeft >= chat.TranslatePoint(default, drawer)!.Value.X);
                    Assert.True(editorRight <= drawer.Bounds.Width);
                }
            }

            try
            {
                // Progress follows the finger across the docked list's own width.
                var paneWidth = drawer.PanelWidth;
                await Move(586, 1400);
                Assert.Equal(1 - 64 / paneWidth, drawer.Progress, precision: 3);
                window.Width = 1000;
                Pump(window);
                Assert.Equal(1 - 64 / paneWidth, drawer.Progress, precision: 3);
                await AssertDockedCanvasGeometry(view, drawer, "resize while captured", verifyHits: true);
                await Move(618, 1800);
                Assert.Equal(1 - 32 / paneWidth, drawer.Progress, precision: 3);
                for (var i = 1; i <= 8; i++)
                    await Move(618 - i * 32, (ulong)(1800 + i * 200));
                Assert.Equal(1 - 288 / paneWidth, drawer.Progress, precision: 3);
                releaseTouch.Invoke(recognizer, [new PointerReleasedEventArgs(chat, touch, drawer, new Point(362, 360), 3800,
                    new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                    KeyModifiers.None, MouseButton.Left)]);
            }
            finally
            {
                touch.Capture(null);
            }
            await Task.Delay(220);
            Pump(window);
            Assert.Equal(0, drawer.Progress);
            await AssertDockedCanvasGeometry(view, drawer, "touch closed");
            Assert.True(chatShell.IsFollowingTail);
            Assert.InRange(chatShell.CurrentDistanceFromBottom, 0, 1);

            // Real upward input must keep owning scroll intent during the next width changes.
            var scrollPoint = chat.TranslatePoint(new Point(500, 360), window)!.Value;
            window.MouseWheel(scrollPoint, new Vector(0, 3), RawInputModifiers.None);
            Pump(window);
            Assert.False(chatShell.IsFollowingTail);
            var openingProgress = new List<double>();
            void ObserveOpening(object? sender, AvaloniaPropertyChangedEventArgs change)
            {
                if (change.Property == StrataNavigationDrawer.ProgressProperty)
                    openingProgress.Add(drawer.Progress);
            }
            drawer.PropertyChanged += ObserveOpening;
            Tap(window, Required<Button>(view, "MenuButton"));
            await Task.Delay(280);
            Pump(window);
            drawer.PropertyChanged -= ObserveOpening;
            Assert.Contains(openingProgress, progress => progress > 0.001 && progress < 0.999);
            await AssertDockedCanvasGeometry(view, drawer, "heavy button reopened");
            Assert.False(chatShell.IsFollowingTail);
            Assert.Equal(turns, shell.Chat.Turns);
            // Reflow may reveal another turn; already-visible content must still be reused.
            var visibleMessages = transcript.GetVisualDescendants().OfType<StrataChatMessage>().ToArray();
            var visibleMarkdown = transcript.GetVisualDescendants().OfType<StrataMarkdown>().ToArray();
            Assert.All(messages, message => Assert.Contains(message, visibleMessages));
            Assert.All(markdown, item => Assert.Contains(item, visibleMarkdown));
            Assert.InRange(visibleMarkdown.Length, 1, 8);
            Assert.Equal("Keep the native draft through every frame.", editor.Text);
            output.WriteLine($"Bounded history: total=20000, turns={turns.Length}, messageControls={messages.Length}, "
                + $"markdownControls={markdown.Length}; {frameTimes.Count} touch+layout frames "
                + $"median={frameTimes.Order().ElementAt(frameTimes.Count / 2):F2}ms, max={frameTimes.Max():F2}ms, "
                + $"allocated median={frameAllocations.Order().ElementAt(frameAllocations.Count / 2)}, "
                + $"mean={allocatedBytes / frameTimes.Count} bytes/frame (headless, not device GPU timing).");
            output.WriteLine($"Heavy opening progress: {string.Join(", ", openingProgress.Select(value => value.ToString("F3")))}");

            // A real breakpoint changes mode; it must not leave the tablet's inset behind.
            window.Width = 412;
            Pump(window);
            Assert.True(drawer.IsModal);
            Assert.Equal(0, Required<Border>(view, "NavigationSpacer").Bounds.Width);
            Assert.Equal(412, chat.Bounds.Width);
            Assert.Equal("Keep the native draft through every frame.", editor.Text);
        }, new FocusEditorFactory());

    [Theory]
    [InlineData(320)]
    [InlineData(412)]
    public Task PhoneDrawerFillsTheScreenAndKeepsNativeInputBehindTheEntireTransition(double width) =>
        RunUiAsync(width, async (shell, view, window) =>
        {
            view.ApplyPlatformInsets(new Thickness(12, 28, 8, 20));
            Pump(window);
            var drawer = Required<StrataNavigationDrawer>(view, "NavDrawer");
            var composer = Required<StrataChatComposer>(view, "Composer");
            var editor = Assert.IsType<NativeComposerEditorHost>(composer.EditorContent);
            Assert.Equal(width, drawer.PanelWidth, precision: 1);
            Assert.True(editor.IsVisible);

            drawer.RaiseEvent(new EdgeDragEventArgs(
                EdgeDragGestureRecognizer.EdgeDragEvent, 24, 80));
            Assert.False(shell.IsDrawerOpen);
            Assert.False(shell.IsDrawerOverlay);
            Assert.True(shell.IsNavigationCoveringContent);
            Assert.False(editor.IsVisible);
            drawer.RaiseEvent(new EdgeDragEndedEventArgs(
                EdgeDragGestureRecognizer.EdgeDragEndedEvent, 0));
            await Task.Delay(220);
            Assert.True(editor.IsVisible);

            shell.IsDrawerOpen = true;
            await Task.Delay(220);
            Pump(window);
            var panel = Required<Avalonia.Controls.Presenters.ContentPresenter>(drawer, "PART_Panel");
            Assert.Equal(width, panel.Bounds.Width, precision: 1);
            Assert.False(editor.IsVisible);
            shell.IsDrawerOpen = false;
            Assert.False(editor.IsVisible);
            await Task.Delay(220);
            Pump(window);
            Assert.True(editor.IsVisible);
            Assert.False(shell.IsDrawerOverlay);
        }, new FocusEditorFactory());

    [Fact]
    public Task ChatSettingsSheetsAreOutsideTheChatViewport() =>
        RunUiAsync(1112, (shell, view, window) =>
        {
            PumpFrame(window);
            var project = Required<StrataBottomSheet>(view, "ProjectPickerSheet");
            var model = Required<StrataBottomSheet>(view, "ModelSheet");
            var details = Required<StrataBottomSheet>(view, "RunSettingsSheet");
            var overlay = Assert.IsType<Panel>(model.Parent);
            Assert.Same(project.Parent, overlay.Parent);
            Assert.Same(overlay, details.Parent);
            foreach (var sheet in new[] { model, details })
            {
                Assert.Same(shell, sheet.DataContext);
                Assert.DoesNotContain(sheet.GetVisualAncestors(),
                    ancestor => ancestor is ChatDetailView or StrataNavigationDrawer);
            }
            var conversation = Required<Border>(view, "ConversationFrame");
            var expected = conversation.TranslatePoint(default, view)!.Value;
            var actual = overlay.TranslatePoint(default, view)!.Value;
            Assert.Equal(expected.X, actual.X, precision: 1);
            Assert.Equal(expected.Y, actual.Y, precision: 1);
            Assert.Equal(conversation.Bounds.Size, overlay.Bounds.Size);
            return Task.CompletedTask;
        });

    [Fact]
    public Task ChoiceSheetsShareSelectionIndicatorsAndPreserveTheNewChatDraft() =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            shell.Chat.Reset(Guid.Empty, "New chat");
            shell.Chat.ApplyCatalogs(new RemoteSettings
            {
                PreferredModel = "gpt-6.1-sol",
                AvailableModels = ["gpt-6.1-sol", "gpt-6-sol"],
                ModelContextWindowTiers =
                [
                    "gpt-6.1-sol=Default,Long context", "gpt-6-sol=Default,Long context"
                ],
                ModelDefaults =
                [
                    new() { Model = "gpt-6.1-sol", ContextWindowTier = "Default" },
                    new() { Model = "gpt-6-sol", ContextWindowTier = "Default" }
                ]
            });
            shell.Chat.PromptText = "Keep this unsent thought.";
            shell.OpenProjectPickerCommand.Execute(null);
            PumpFrame(window);
            await Task.Delay(260);
            PumpFrame(window);
            var project = Required<ItemsControl>(view, "ProjectFilterResults").GetVisualDescendants()
                .OfType<Button>().Single(button => button.Tag is ChatFilterOption project && project.Id == shell.Projects[0].Id);
            Tap(window, project);
            Assert.Equal(shell.Projects[0].Id, shell.ActiveProjectId);
            Assert.False(shell.IsProjectPickerOpen);

            shell.Chat.OpenModelSheetCommand.Execute(null);
            PumpFrame(window);
            await Task.Delay(260);
            PumpFrame(window);
            var modelSheet = Required<StrataBottomSheet>(view, "ModelSheet");
            AssertSelection(modelSheet, "gpt-6.1-sol");
            // As in the desktop's picker, the model's context tiers sit beneath it as segments.
            var segments = Required<StackPanel>(modelSheet, "ModelSheetContext").GetVisualDescendants().OfType<Button>()
                .Where(button => button.Classes.Contains("segment")).ToArray();
            Assert.Equal(["Default", "Long context"], segments.Select(segment => ((PickerOption)segment.DataContext!).Name));
            Assert.Equal("Default", ((PickerOption)Assert.Single(segments, segment => segment.Classes.Contains("selected")).DataContext!).Name);
            Assert.All(segments, segment => Assert.True(segment.Bounds.Height >= 48));
            var model = modelSheet.GetVisualDescendants().OfType<Button>()
                .Single(button => button.DataContext is ModelPickerOption { Name: "gpt-6-sol" }
                                  && button.Classes.Contains("model-option"));
            Tap(window, model);
            Assert.Equal("gpt-6-sol", shell.Chat.Model);
            Assert.False(shell.Chat.IsModelSheetOpen);

            shell.Chat.OpenContextFromRunSettingsCommand.Execute(null);
            PumpFrame(window);
            await Task.Delay(260);
            PumpFrame(window);
            var contextSheet = Required<StrataBottomSheet>(view, "ContextSheet");
            AssertSelection(contextSheet, "Default");
            var context = contextSheet.GetVisualDescendants().OfType<Button>()
                .Single(button => button.DataContext is PickerOption { Name: "Long context" });
            Tap(window, context);
            Assert.Equal("Long context", shell.Chat.ContextWindowTier);
            Assert.False(shell.Chat.IsContextSheetOpen);
            Assert.Equal("Keep this unsent thought.", shell.Chat.PromptText);
            Assert.Equal(Guid.Empty, shell.Chat.ChatId);
            Assert.Equal(shell.Projects[0].Id, shell.ActiveProjectId);

            static string? OptionName(object? option) => option switch
            {
                PickerOption picked => picked.Name,
                ModelPickerOption model => model.Name,
                _ => null
            };

            static void AssertSelection(StrataBottomSheet sheet, string expected)
            {
                var rows = sheet.GetVisualDescendants().OfType<Button>()
                    .Where(button => OptionName(button.DataContext) is not null && button.Classes.Contains("sheet-item")).ToArray();
                Assert.All(rows, row => Assert.True(row.Bounds.Height >= 48));
                var selected = Assert.Single(rows, row => row.Classes.Contains("selected"));
                Assert.Equal(expected, OptionName(selected.DataContext));
                Assert.All(rows, row =>
                {
                    var check = row.GetVisualDescendants().OfType<PathIcon>()
                        .Single(icon => icon.Classes.Contains("sheet-check"));
                    Assert.Equal(ReferenceEquals(row, selected), check.IsEffectivelyVisible);
                });
            }
        }, setup: shell =>
            shell.Projects.Add(new ProjectPickViewModel { Id = Guid.NewGuid(), Name = "Lumi" }));

    [Fact]
    public Task ChatDetailsIsTitledByItsChatAndClosesFromItsHeader() =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            var sheet = Required<StrataBottomSheet>(view, "RunSettingsSheet");
            Assert.Equal("A long conversation title that deserves room to breathe", sheet.Title);
            shell.Chat.Reset(Guid.NewGuid(), string.Join(' ', Enumerable.Repeat("A remarkably detailed conversation title", 4)));
            shell.Chat.OpenRunSettingsSheetCommand.Execute(null);
            PumpFrame(window);
            await Task.Delay(260);
            PumpFrame(window);
            var title = Required<TextBlock>(sheet, "PART_Title");
            var close = Required<Button>(sheet, "PART_CloseButton");
            Assert.True(title.TranslatePoint(new Point(title.Bounds.Width, 0), window)!.Value.X
                        <= close.TranslatePoint(default, window)!.Value.X);
            // A long title takes two lines at most, at the font's own spacing, then an ellipsis.
            Assert.Equal(2, title.TextLayout.TextLines.Count);
            Assert.DoesNotContain(sheet.GetVisualDescendants().OfType<Button>(),
                button => button.IsEffectivelyVisible && button.Content as string == "Done");
            Tap(window, close);
            Assert.False(shell.Chat.IsRunSettingsSheetOpen);
            shell.Chat.Reset(Guid.Empty, "New chat");
            Assert.Equal("New chat", sheet.Title);
        });

    [Fact]
    public Task InteractiveChoicePickerUsesTheSameChromeAndFinishesItsExit() =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            var chat = Required<Panel>(view, "ChatRoot");
            var sheets = view.GetVisualDescendants().OfType<ChatDetailView>().Single().InteractivePickerHost!;
            var form = new StrataInteractiveBlock
            {
                TouchMode = true, PickerHost = sheets,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                Margin = new Thickness(20),
                Definition = InteractiveDefinition.Parse("form",
                    """{"id":"preview","title":"Preferences","fields":[{"id":"pace","label":"Response style","type":"select","value":"Balanced","help":"Choose your preferred style.","options":["Concise","Balanced","Detailed","Step-by-step","Technical","Conversational"]}]}""")
            };
            chat.Children.Insert(chat.Children.IndexOf(sheets), form);
            PumpFrame(window);
            Tap(window, Required<Button>(form, "Field_pace"));
            await Task.Delay(260);
            Pump(window);
            var picker = sheets.Children.OfType<StrataBottomSheet>()
                .Single(sheet => sheet.Name == "InteractionPicker");
            var surface = Required<Border>(picker, "PART_Sheet");
            Assert.Equal(new CornerRadius(28), surface.CornerRadius);
            Assert.Equal("Choose your preferred style.", picker.Description);
            Assert.True(Required<Button>(picker, "PART_CloseButton").Bounds.Width >= 48);
            var frost = Required<StrataBackdropBlur>(picker, "PART_Backdrop");
            Assert.True(frost.IsEffectivelyVisible);
            Assert.Equal(28, frost.BlurRadius, precision: 1);
            Assert.Equal(surface.Bounds, frost.Bounds);
            Assert.True(shell.IsModalSheetPresented);
            var options = picker.GetVisualDescendants().OfType<Button>()
                .Where(button => button.Name?.StartsWith("PickerOption_", StringComparison.Ordinal) == true)
                .ToArray();
            Assert.All(options, option => Assert.True(option.Bounds.Height >= 48));
            // They are the app's sheet rows, not Strata's plain buttons.
            Assert.All(options, option => Assert.Equal((Thickness)view.FindResource("Mobile.Sheet.ItemPadding")!, option.Padding));
            var current = Assert.Single(options, option => option.Classes.Contains("selected"));
            Assert.Equal("Balanced", AutomationProperties.GetName(current));
            Assert.True(current.GetVisualDescendants().OfType<PathIcon>()
                .Single(icon => icon.Classes.Contains("sheet-check")).IsEffectivelyVisible);
            Tap(window, options.Single(option => AutomationProperties.GetName(option) == "Concise"));
            Assert.Equal("Concise", InteractiveState.Parse(form.StateJson!).Values["pace"]);
            Assert.False(picker.IsOpen);
            Assert.True(picker.IsPresented);
            await Task.Delay(StrataBottomSheet.CloseDuration + TimeSpan.FromMilliseconds(60));
            Assert.DoesNotContain(picker, sheets.Children);
            Assert.False(shell.IsModalSheetPresented);
        });

    [Theory]
    [InlineData(320)]
    [InlineData(412)]
    public Task DatePickerHasReadableTouchRowsAndKeepsAllSevenColumnsReachable(double width) =>
        RunUiAsync(width, async (shell, view, window) =>
        {
            var chat = Required<Panel>(view, "ChatRoot");
            var sheets = view.GetVisualDescendants().OfType<ChatDetailView>().Single().InteractivePickerHost!;
            var form = new StrataInteractiveBlock
            {
                TouchMode = true, PickerHost = sheets,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                Margin = new Thickness(20),
                Definition = InteractiveDefinition.Parse("form",
                    """{"id":"trip","title":"Trip","fields":[{"id":"date","label":"Start date","type":"date","value":"2026-10-13"}]}""")
            };
            chat.Children.Insert(chat.Children.IndexOf(sheets), form);
            PumpFrame(window);
            Tap(window, Required<Button>(form, "Field_date"));
            await Task.Delay(260);
            PumpFrame(window);
            var picker = sheets.Children.OfType<StrataBottomSheet>()
                .Single(sheet => sheet.Name == "InteractionPicker");
            var surface = Required<Border>(picker, "PART_Sheet");
            var days = picker.GetVisualDescendants()
                .OfType<Avalonia.Controls.Primitives.CalendarDayButton>().ToArray();
            Assert.Equal(42, days.Length);
            Assert.All(days, day =>
            {
                Assert.True(day.Bounds.Height >= 48);
                Assert.True(day.Bounds.Width >= 40);
                var left = day.TranslatePoint(default, surface)!.Value.X;
                Assert.True(left >= 0 && left + day.Bounds.Width <= surface.Bounds.Width);
            });
            foreach (var name in new[] { "PART_PreviousButton", "PART_NextButton" })
                Assert.True(Required<Button>(picker, name).Bounds.Width >= 48);
            Tap(window, days.Single(day => (string?)day.Content == "14"));
            Assert.Equal("2026-10-14", InteractiveState.Parse(form.StateJson!).Values["date"]);
            await Task.Delay(StrataBottomSheet.CloseDuration + TimeSpan.FromMilliseconds(60));
            Assert.DoesNotContain(picker, sheets.Children);
            Assert.False(shell.IsModalSheetPresented);
        });

    [Theory]
    [InlineData(320)]
    [InlineData(1112)]
    public Task EveryPopupFloatsInsideSafeBoundsWithAFullScreenScrim(double width) =>
        RunUiAsync(width, async (shell, view, window) =>
        {
            view.ApplyPlatformInsets(new Thickness(12, 28, 8, 24));
            Pump(window);
            foreach (var page in new[] { MobilePage.Library, MobilePage.Settings, MobilePage.Chat })
            {
                shell.Page = page;
                Pump(window);
            }
            var sheets = view.GetVisualDescendants().OfType<StrataBottomSheet>().ToArray();
            Assert.Equal(26, sheets.Length);
            Assert.Contains(sheets, sheet => sheet.Name == "RunningSheet");
            Assert.DoesNotContain(sheets, sheet => sheet.Name == "SendOptionsSheet");
            Assert.Contains(sheets, sheet => sheet.Name == "VoiceSheet");
            Assert.Contains(sheets, sheet => sheet.Name == "MessageEditSheet");
            Assert.Contains(sheets, sheet => sheet.Name == "CommentSheet");
            Assert.Contains(sheets, sheet => sheet.Name == "CommentsSheet");
            Assert.Contains(sheets, sheet => sheet.Name == "ChatDefaultSheet");
            Assert.Contains(sheets, sheet => sheet.Name == "NotificationsPromptSheet");
            Assert.Contains(sheets, sheet => sheet.Name == "WebAppInstallSheet");
            Assert.Contains(sheets, sheet => sheet.Name == "KeepChatsSheet");
            Assert.Contains(sheets, sheet => sheet.Name == "LaunchpadSetupSheet");
            Assert.Contains(sheets, sheet => sheet.Name == "LaunchpadNeedsYouSheet");
            Assert.Contains(sheets, sheet => sheet.Name == "CompanionCardSheet");
            Assert.Contains(sheets, sheet => sheet.Name == "MyLumiSheet");
            foreach (var sheet in sheets)
            {
                shell.Page = sheet.GetVisualAncestors().OfType<LibraryView>().Any() ? MobilePage.Library
                    : sheet.GetVisualAncestors().OfType<MobileSettingsView>().Any() ? MobilePage.Settings
                    : MobilePage.Chat;
                sheet.SetCurrentValue(StrataBottomSheet.IsOpenProperty, true);
                PumpFrame(window);
                await Task.Delay(260);
                PumpFrame(window);
                // Beside a two-pane chat the plan and sources are a side panel with margins of their own.
                Assert.Equal(sheet.Name is "ProjectPickerSheet" or "LaunchpadNeedsYouSheet" ? shell.ProjectPickerSheetMargin
                    : sheet.Classes.Contains("side-panel") ? shell.SidePanelSheetMargin
                    : shell.SafeAreaSheetMargin, sheet.SheetMargin);
                var surface = Required<Border>(sheet, "PART_Sheet");
                var scrim = Required<Border>(sheet, "PART_Scrim");
                var bounds = new Rect(surface.Bounds.Size).TransformToAABB(surface.TransformToVisual(sheet)!.Value);
                Assert.True(bounds.Left >= sheet.SheetMargin.Left - 0.1, sheet.Name);
                Assert.True(bounds.Right <= sheet.Bounds.Width - sheet.SheetMargin.Right + 0.1, sheet.Name);
                Assert.True(bounds.Top >= sheet.SheetMargin.Top - 0.1, sheet.Name);
                Assert.True(bounds.Bottom <= sheet.Bounds.Height - sheet.SheetMargin.Bottom + 0.1, sheet.Name);
                if (sheet.Name is "ProjectPickerSheet" or "LaunchpadNeedsYouSheet" && shell.IsDrawerDocked)
                    Assert.Equal(sheet.SheetMargin.Top, bounds.Top, precision: 1);
                else
                    Assert.Equal(sheet.Bounds.Height - sheet.SheetMargin.Bottom, bounds.Bottom, precision: 1);
                Assert.InRange(surface.Bounds.Width, 1, 560);
                // A panel beside the chat shares its islands' curve; a sheet keeps its own.
                Assert.Equal(new CornerRadius(sheet.Classes.Contains("side-panel") ? 24 : 28), surface.CornerRadius);
                Assert.Equal(new Thickness(1), surface.BorderThickness);
                var handle = Required<Border>(sheet, "PART_Handle");
                Assert.True(handle.Bounds.Height >= 48, $"{sheet.Name} handle: {handle.Bounds}, sheet open: {sheet.IsOpen}");
                Assert.Equal(sheet.Bounds.Size, scrim.Bounds.Size);
                var close = Required<Button>(sheet, "PART_CloseButton");
                Assert.True(close.IsEffectivelyVisible, $"{sheet.Name} close button is hidden, sheet open: {sheet.IsOpen}");
                Assert.True(close.Bounds.Width >= 48 && close.Bounds.Height >= 48, $"{sheet.Name} close: {close.Bounds}");
                Assert.Equal("Close", AutomationProperties.GetName(close));
                // Glass belongs to the popup only: the frost matches the sheet, not the screen.
                var backdrop = Required<StrataBackdropBlur>(sheet, "PART_Backdrop");
                Assert.True(backdrop.IsEffectivelyVisible);
                Assert.Equal(28, backdrop.BlurRadius, precision: 1);
                Assert.Equal(surface.Bounds, backdrop.Bounds);
                Assert.Equal(surface.CornerRadius, backdrop.CornerRadius);
                Assert.Contains(Required<Border>(sheet, "PART_SheetMotion"), backdrop.GetVisualAncestors());
                // And it is glass, as the desktop's menus are: the page shows through the sheet, frosted,
                // behind a light dim rather than a dark one.
                var tint = Assert.IsAssignableFrom<Avalonia.Media.IGradientBrush>(surface.Background);
                Assert.All(tint.GradientStops, stop => Assert.InRange(stop.Color.A, (byte)0x90, (byte)0xC0));
                Assert.InRange(Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(scrim.Background).Color.A,
                    (byte)0, (byte)0x40);

                // Tap drains the UI and can finish a short exit; observe its start in Closed.
                var retainedAtClose = false;
                EventHandler<Avalonia.Interactivity.RoutedEventArgs> onClosed =
                    (_, _) => retainedAtClose = sheet.IsPresented;
                sheet.Closed += onClosed;
                Tap(window, close);
                sheet.Closed -= onClosed;
                Assert.False(sheet.IsOpen);
                Assert.True(retainedAtClose);
                PumpFrame(window);
                await Task.Delay(StrataBottomSheet.CloseDuration + TimeSpan.FromMilliseconds(60));
                PumpFrame(window);
                Assert.False(sheet.IsPresented);
                Assert.False(backdrop.IsEffectivelyVisible);
            }

            shell.Page = MobilePage.Chat;
            shell.OpenChatActionsCommand.Execute(new ChatListItemViewModel(new RemoteChat
            {
                Id = shell.Chat.ChatId, Title = "Rename this chat"
            }));
            shell.RenameActionChatCommand.Execute(null);
            view.ApplyInputPaneGeometry(InputPaneState.Open, new Rect(0, 500, width, 300));
            await Task.Delay(260);
            Pump(window);
            var actions = Required<StrataBottomSheet>(view, "ChatActionsSheet");
            var actionSurface = Required<Border>(actions, "PART_Sheet");
            var actionBottom = actionSurface.TranslatePoint(new Point(0, actionSurface.Bounds.Height), view)!.Value.Y;
            Assert.InRange(actionBottom, 460, 489);
            var save = Required<Button>(actions, "SaveChatNameButton");
            var saveBottom = save.TranslatePoint(new Point(0, save.Bounds.Height), view)!.Value.Y;
            Assert.True(saveBottom <= actionBottom);
        });

    [Fact]
    public Task LoadedChatWaitsForRealizationBeforeSpendingItsEntrance() =>
        RunUiAsync(360, (shell, view, window) =>
        {
            shell.Chat.Reset(Guid.NewGuid(), "A fresh conversation");
            shell.Chat.ApplyTranscript(new RemoteTranscript
            {
                ChatId = shell.Chat.ChatId, Revision = 1,
                Turns = [new RemoteTranscriptTurn
                {
                    Id = "ready-turn",
                    Items = [new RemoteTranscriptItem
                    {
                        Id = "ready-answer", Kind = RemoteProtocol.ItemKinds.Assistant, Text = "Ready to read."
                    }]
                }]
            });
            Dispatcher.UIThread.RunJobs(DispatcherPriority.Loaded);
            var body = Required<Border>(view, "ChatTranscriptSideInset");
            Assert.False(body.IsHitTestVisible);
            Assert.Equal(0, body.Opacity);
            Assert.False(SlideFadeEntrance.IsCompositedRunning(body));
            PumpFrame(window);
            Assert.True(body.IsHitTestVisible);
            Assert.Equal(1, body.Opacity);
            Assert.True(SlideFadeEntrance.IsCompositedRunning(body));
            Assert.False(Required<Border>(view, "ChatLoadingOverlay").IsVisible);
            return Task.CompletedTask;
        });

    /// <summary>
    /// A chat that takes a moment to load shows its outline breathing over the canvas, where Lumi's
    /// presence keeps glowing: the overlay paints no backdrop of its own, which on a dark or light canvas
    /// read as a black or white box over the glow. The chat it replaces has already faded out.
    /// </summary>
    [Fact]
    public Task ASlowLoadShowsItsOutlineOverThePresenceRatherThanABox() =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            // As the shell opens a chat it has to fetch from the PC.
            shell.Chat.Reset(Guid.NewGuid(), "A slow conversation", isLoading: true);
            Assert.True(shell.Chat.IsInitialLoading);
            PumpFrame(window);
            await Task.Delay(180);
            Dispatcher.UIThread.RunJobs();
            var overlay = Required<Border>(view, "ChatLoadingOverlay");
            Assert.True(overlay.IsVisible);
            Assert.True(overlay.Background is null
                        || overlay.Background is Avalonia.Media.ISolidColorBrush { Color.A: 0 },
                $"the loading overlay paints {overlay.Background} over the canvas.");
            Assert.Equal(0, Required<Border>(view, "ChatTranscriptSideInset").Opacity);
        });

    /// <summary>
    /// The wait before that outline counts from when the empty page is on screen. Drawing the page for the first time can
    /// take longer than the wait, and the outline then flashed right before a chat that had already come in.
    /// </summary>
    [Fact]
    public Task ASlowFirstDrawingDoesNotFlashTheOutline() =>
        RunUiAsync(360, (shell, view, window) =>
        {
            shell.Chat.Reset(Guid.NewGuid(), "A conversation that is almost here", isLoading: true);
            Thread.Sleep(150);
            Dispatcher.UIThread.RunJobs();
            Assert.True(shell.Chat.IsInitialLoading);
            Assert.False(Required<Border>(view, "ChatLoadingOverlay").IsVisible);
            return Task.CompletedTask;
        });

    /// <summary>
    /// A chat without messages can show before its page is first drawn, and is then read once more. It is no longer
    /// opening, so the outline must not come up over it: nothing would take it away again.
    /// </summary>
    [Fact]
    public Task AnEmptyChatThatIsShownNeverGetsTheOutline() =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            shell.Chat.Reset(Guid.NewGuid(), "Nothing said yet", isLoading: true);
            shell.Chat.IsLoading = false;
            Dispatcher.UIThread.RunJobs();
            Assert.True(Required<Border>(view, "ChatTranscriptSideInset").IsHitTestVisible);
            shell.Chat.IsLoading = true;
            Assert.True(shell.Chat.IsInitialLoading);
            PumpFrame(window);
            await Task.Delay(180);
            Dispatcher.UIThread.RunJobs();
            Assert.False(Required<Border>(view, "ChatLoadingOverlay").IsVisible);
        });

    [Fact]
    public Task NativeComposerTextUsesTheSharedBodySizeAndWindowScale() =>
        RunUiAsync(1100, (shell, view, window) =>
        {
            var application = Application.Current!;
            var composer = Required<StrataChatComposer>(view, "Composer");
            var editor = Assert.IsType<NativeComposerEditorHost>(composer.EditorContent);
            var fallback = Required<TextBox>(composer, "PART_Input");

            try
            {
                Assert.Equal(fallback.PlaceholderText, editor.Placeholder);
                Assert.Equal(16f, editor.FontSizeInPixels);

                const string draft = "A draft that stays in the composer";
                editor.SetTextFromNative(draft);
                window.SetRenderScaling(1.25);
                Pump(window);
                Assert.Equal(draft, shell.Chat.PromptText);
                Assert.Equal(draft, editor.Text);
                Assert.Equal(20f, editor.FontSizeInPixels);

                MobileTypeScale.Apply(application, size => size * 1.3);
                MobileTypeScale.ApplyTextScale(application, 1.15);
                Pump(window);
                Assert.Equal(fallback.FontSize, editor.FontSize);
                Assert.Equal(29.9f, editor.FontSizeInPixels, precision: 2);
            }
            finally
            {
                MobileTypeScale.ApplyTextScale(application, 1);
                MobileTypeScale.Apply(application, size => size);
            }

            return Task.CompletedTask;
        }, nativeFactory: new FocusEditorFactory());

    [Fact]
    public Task NativeComposerImagePasteWaitsForTheImageAndKeepsDraftText() =>
        RunUiAsync(412, async (shell, view, window) =>
        {
            var composer = Required<StrataChatComposer>(view, "Composer");
            var editor = Assert.IsType<NativeComposerEditorHost>(composer.EditorContent);
            editor.SetTextFromNative("Keep this draft");
            Pump(window);
            var target = Assert.IsType<MobileChatViewModel.AttachmentTarget>(editor.ImagePasteTarget?.Invoke());
            var opening = new TaskCompletionSource<Stream>();
            var paste = target.AddAsync([new AttachmentSource(
                AttachmentSource.PastedImageName("screenshot", "image/png"), () => Task.FromResult(0L), () => opening.Task)]);
            Assert.True(shell.Chat.IsUploading);
            Assert.False(shell.Chat.SendCommand.CanExecute(null));
            opening.SetException(new IOException("Read permission expired"));
            await paste;
            Assert.Equal(ChatSessionStrings.Get("AttachFileFailed"), shell.Chat.ErrorText);
            Assert.False(shell.Chat.IsUploading);
            Assert.Equal("Keep this draft", shell.Chat.PromptText);
            shell.Chat.IsLoading = true;
            Assert.Null(editor.ImagePasteTarget?.Invoke());
        }, nativeFactory: new FocusEditorFactory());

    [Fact]
    public Task NativeComposerEnterUsesTheSharedSendActionOnlyWhenEnabled() =>
        RunUiAsync(412, (shell, view, window) =>
        {
            var composer = Required<StrataChatComposer>(view, "Composer");
            var editor = Assert.IsType<NativeComposerEditorHost>(composer.EditorContent);
            var sends = 0;
            composer.SetCurrentValue(StrataChatComposer.SendCommandProperty,
                new RelayCommand(() => sends++));
            editor.SetTextFromNative("Plan [where?] for [when?]");
            Pump(window);

            Assert.False(editor.RequestEnterFromNative());
            Assert.Equal(0, sends);
            shell.SendWithEnter = true;
            Pump(window);
            Assert.True(editor.SendWithEnter);
            composer.BeginFillIn(["[where?]", "[when?]"]);
            Pump(window);
            Assert.True(editor.RequestEnterFromNative());
            Assert.Equal(0, sends);
            Assert.True(editor.RequestEnterFromNative());
            Assert.Equal(1, sends);

            shell.SendWithEnter = false;
            Pump(window);
            Assert.False(editor.RequestEnterFromNative());
            Assert.Equal(1, sends);

            var stops = 0;
            composer.SetCurrentValue(StrataChatComposer.StopCommandProperty,
                new RelayCommand(() => stops++));
            editor.SetTextFromNative("");
            shell.Chat.IsBusy = true;
            shell.SendWithEnter = true;
            Pump(window);
            Assert.True(editor.RequestEnterFromNative());
            Assert.Equal(0, stops);
            Assert.Equal(1, sends);
            return Task.CompletedTask;
        }, nativeFactory: new FocusEditorFactory());

    [Fact]
    public Task NativeComposerEnterSendsAnAttachmentWhileBusy() =>
        RunUiAsync(412, (shell, view, window) =>
        {
            var composer = Required<StrataChatComposer>(view, "Composer");
            var editor = Assert.IsType<NativeComposerEditorHost>(composer.EditorContent);
            var sends = 0;
            var stops = 0;
            composer.SetCurrentValue(StrataChatComposer.SendCommandProperty,
                new RelayCommand(() => sends++));
            composer.SetCurrentValue(StrataChatComposer.StopCommandProperty,
                new RelayCommand(() => stops++));
            shell.SendWithEnter = true;
            Pump(window);

            Assert.True(composer.CanSendWithoutPrompt);
            Assert.True(editor.RequestEnterFromNative());
            Assert.Equal(1, sends);
            Assert.Equal(0, stops);
            return Task.CompletedTask;
        }, nativeFactory: new FocusEditorFactory(), setup: shell =>
        {
            shell.Chat.IsBusy = true;
            shell.Chat.Attachments.Add(new PendingAttachment("notes.txt", "notes.txt"));
        });

    [Fact]
    public Task HoldingSendOpensStrataMenuFromSendAboveTheDraftWithTouchRows() =>
        RunUiAsync(412, async (shell, view, window) =>
        {
            var composer = Required<StrataChatComposer>(view, "Composer");
            var editor = Assert.IsType<NativeComposerEditorHost>(composer.EditorContent);
            // The send button itself opens the options: nothing sits beside it.
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<Control>(),
                control => control.Name == "SendOptionsButton");
            var button = Required<Button>(composer, "PART_SendButton");
            Assert.Equal(ChatSessionStrings.Get("HoldForSendOptions"), AutomationProperties.GetHelpText(button));
            var menu = Assert.IsType<ContextMenu>(button.ContextMenu);
            Assert.Contains("mobile-send-menu", menu.Classes);
            var sends = 0;
            var stops = 0;
            var queues = 0;
            composer.SetCurrentValue(StrataChatComposer.SendCommandProperty, new RelayCommand(() => sends++));
            composer.SetCurrentValue(StrataChatComposer.StopCommandProperty, new RelayCommand(() => stops++));
            composer.SetCurrentValue(StrataChatComposer.QueueCommandProperty, new RelayCommand(() => queues++));

            editor.SetTextFromNative("keep this draft");
            PumpFrame(window);
            await Task.Delay(320);
            PumpFrame(window);
            Hold(window, button);
            Assert.True(menu.IsOpen);
            // A hold leaves focus out of the menu: moving it there would close the soft keyboard under the draft.
            Assert.False(menu.IsKeyboardFocusWithin);
            // The release that ends the hold neither steers the draft nor stops Lumi.
            Assert.Equal((0, 0, 0), (sends, stops, queues));
            // The menu opens from Send and rises clear of the draft's editor, so the draft stays in view.
            Assert.True(editor.IsVisible);
            var popup = Assert.IsType<Avalonia.Controls.Primitives.Popup>(menu.Parent);
            AssertSendMenuOpensFromSendAboveTheEditor(window, menu, button, editor);
            var labels = InteractiveLabels.Current;
            var items = menu.Items.OfType<MenuItem>().ToList();
            Assert.Equal(
                new string?[] { labels["sendToSteer"], labels["addToQueue"], labels["stopAndSend"], labels["stopSession"] },
                items.Select(item => item.Header as string).ToArray());
            PumpFrame(window);
            Assert.All(items, item =>
            {
                Assert.True(item.IsVisible);
                Assert.True((item.Bounds.Height > 0 ? item.Bounds.Height : item.MinHeight) >= 44,
                    $"{item.Header} is {item.Bounds.Height} high (minimum {item.MinHeight}).");
            });

            // Choosing a row runs Strata's own action for it and closes the menu.
            Assert.IsAssignableFrom<Avalonia.Automation.Provider.IInvokeProvider>(
                Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(items[1])).Invoke();
            Assert.False(popup.IsOpen);
            await WaitForMenuToCloseAsync(window, menu);
            Assert.False(menu.IsOpen);
            Assert.Equal((0, 0, 1), (sends, stops, queues));

            // Back closes the menu and nothing else: the chat, its draft and the drawer stay as they were.
            Hold(window, button);
            Assert.True(menu.IsOpen);
            PressAndroidBack(window, shell);
            Assert.False(popup.IsOpen);
            Assert.True(shell.IsChatPage);
            Assert.False(shell.IsDrawerOpen);
            Assert.True(editor.IsVisible);
            Assert.Equal("keep this draft", editor.Text);
            Assert.Equal((0, 0, 1), (sends, stops, queues));

            // While its exit plays the menu is already gone for the user, so the next Back is the page's.
            PressAndroidBack(window, shell);
            Assert.True(shell.IsDrawerOpen);
            await WaitForMenuToCloseAsync(window, menu);
            Assert.False(menu.IsOpen);
            Assert.Equal((0, 0, 1), (sends, stops, queues));
        }, nativeFactory: new FocusEditorFactory(), setup: shell =>
        {
            shell.Chat.ApplyStatus(new RemoteChatStatus
            {
                ChatId = shell.Chat.ChatId, IsBusy = true, SupportsQueuedSends = true
            });
        });

    [Fact]
    public Task HoldingSendOnlyOpensForABusyDraftAndATapStillSteers() =>
        RunUiAsync(412, async (shell, view, window) =>
        {
            var composer = Required<StrataChatComposer>(view, "Composer");
            var editor = Assert.IsType<NativeComposerEditorHost>(composer.EditorContent);
            var button = Required<Button>(composer, "PART_SendButton");
            var menu = Assert.IsType<ContextMenu>(button.ContextMenu);
            var sends = 0;
            var stops = 0;
            composer.SetCurrentValue(StrataChatComposer.SendCommandProperty, new RelayCommand(() => sends++));
            composer.SetCurrentValue(StrataChatComposer.StopCommandProperty, new RelayCommand(() => stops++));
            PumpFrame(window);

            // With nothing to send there is nothing to choose: a hold stays a press, and lifting stops Lumi.
            Hold(window, button);
            Assert.False(menu.IsOpen);
            Assert.Equal((0, 1), (sends, stops));

            // A tap on a draft still steers it into the running reply.
            editor.SetTextFromNative("steer this");
            PumpFrame(window);
            await Task.Delay(320);
            PumpFrame(window);
            Tap(window, button);
            Assert.False(menu.IsOpen);
            Assert.Equal((1, 1), (sends, stops));

            // A secondary click asks for the same menu, and it opens from Send as a hold's does.
            editor.SetTextFromNative("then this");
            PumpFrame(window);
            var point = HitPoint(window, button, null);
            window.MouseDown(point, MouseButton.Right);
            window.MouseUp(point, MouseButton.Right);
            Pump(window);
            Assert.True(menu.IsOpen);
            Assert.False(menu.IsKeyboardFocusWithin);
            AssertSendMenuOpensFromSendAboveTheEditor(window, menu, button, editor);
            Assert.Equal((1, 1), (sends, stops));
            Assert.Equal("then this", shell.Chat.PromptText);

            // A finger that moves on once the menu is open cancels the hold, and the menu stays to be chosen from.
            button.RaiseEvent(new RoutedEventArgs(InputElement.ContextCanceledEvent));
            Pump(window);
            Assert.True(menu.IsOpen);
            menu.Close();
            Pump(window);
        }, nativeFactory: new FocusEditorFactory(), setup: shell =>
        {
            shell.Chat.ApplyStatus(new RemoteChatStatus
            {
                ChatId = shell.Chat.ChatId, IsBusy = true, SupportsQueuedSends = true
            });
        });

    [Fact]
    public Task HoldingSendWhileBlanksRemainWalksToTheNextBlank() =>
        RunUiAsync(412, async (shell, view, window) =>
        {
            var composer = Required<StrataChatComposer>(view, "Composer");
            var editor = Assert.IsType<NativeComposerEditorHost>(composer.EditorContent);
            var button = Required<Button>(composer, "PART_SendButton");
            var menu = Assert.IsType<ContextMenu>(button.ContextMenu);
            var sends = 0;
            var stops = 0;
            var queues = 0;
            composer.SetCurrentValue(StrataChatComposer.SendCommandProperty, new RelayCommand(() => sends++));
            composer.SetCurrentValue(StrataChatComposer.StopCommandProperty, new RelayCommand(() => stops++));
            composer.SetCurrentValue(StrataChatComposer.QueueCommandProperty, new RelayCommand(() => queues++));
            editor.SetTextFromNative("Plan [where?] for [when?]");
            PumpFrame(window);
            await Task.Delay(320);
            PumpFrame(window);
            composer.BeginFillIn(["[where?]", "[when?]"]);
            Pump(window);
            Assert.Contains(":fill-in-next", composer.Classes);

            // While blanks are left Send walks to the next one, so a hold does too rather than offering the menu.
            Hold(window, button);
            Assert.False(menu.IsOpen);
            Assert.DoesNotContain(":fill-in-next", composer.Classes);
            Assert.Equal((0, 0, 0), (sends, stops, queues));

            // Once every blank has had its turn, a hold offers the send options as usual.
            Hold(window, button);
            Assert.True(menu.IsOpen);
            Assert.Equal((0, 0, 0), (sends, stops, queues));
            menu.Close();
            Pump(window);
        }, nativeFactory: new FocusEditorFactory(), setup: shell =>
        {
            shell.Chat.ApplyStatus(new RemoteChatStatus
            {
                ChatId = shell.Chat.ChatId, IsBusy = true, SupportsQueuedSends = true
            });
        });

    [Fact]
    public Task KeyboardOpensSendOptionsFromTheFocusedSendButton() =>
        RunUiAsync(412, async (shell, view, window) =>
        {
            var composer = Required<StrataChatComposer>(view, "Composer");
            var editor = Assert.IsType<NativeComposerEditorHost>(composer.EditorContent);
            var button = Required<Button>(composer, "PART_SendButton");
            var menu = Assert.IsType<ContextMenu>(button.ContextMenu);
            var sends = 0;
            var stops = 0;
            var queues = 0;
            composer.SetCurrentValue(StrataChatComposer.SendCommandProperty, new RelayCommand(() => sends++));
            composer.SetCurrentValue(StrataChatComposer.StopCommandProperty, new RelayCommand(() => stops++));
            composer.SetCurrentValue(StrataChatComposer.QueueCommandProperty, new RelayCommand(() => queues++));
            editor.SetTextFromNative("keep this draft");
            PumpFrame(window);
            await Task.Delay(320);
            PumpFrame(window);

            // Send is a tab stop, so a keyboard reaches it.
            Assert.True(button.Focusable);
            Assert.True(KeyboardNavigation.GetIsTabStop(button));
            Assert.True(button.Focus(NavigationMethod.Tab));

            // Shift+F10 opens the send options from Send as a hold does, not below it where Avalonia puts a
            // keyboard's menu, though phones and browsers map only the menu key to a context menu.
            PressKey(window, Key.F10, RawInputModifiers.Shift, PhysicalKey.F10);
            Assert.True(menu.IsOpen);
            AssertSendMenuOpensFromSendAboveTheEditor(window, menu, button, editor);
            var labels = InteractiveLabels.Current;
            Assert.Equal(
                new string?[] { labels["sendToSteer"], labels["addToQueue"], labels["stopAndSend"], labels["stopSession"] },
                menu.Items.OfType<MenuItem>().Select(item => item.Header as string).ToArray());
            Assert.Equal((0, 0, 0), (sends, stops, queues));

            // A keyboard opens the menu on its first row, so the arrows and Enter choose there rather than on Send.
            Assert.Equal(labels["sendToSteer"],
                Assert.IsType<MenuItem>(window.FocusManager?.GetFocusedElement()).Header);
            Assert.True(menu.IsKeyboardFocusWithin);

            // Escape closes the menu and nothing else, and gives the keyboard back to Send.
            PressKey(window, Key.Escape, RawInputModifiers.None, PhysicalKey.Escape);
            await WaitForMenuToCloseAsync(window, menu);
            Assert.False(menu.IsOpen);
            Assert.True(shell.IsChatPage);
            Assert.False(shell.IsDrawerOpen);
            Assert.Equal("keep this draft", editor.Text);
            Assert.Same(button, window.FocusManager?.GetFocusedElement());
            Assert.Equal((0, 0, 0), (sends, stops, queues));

            // The menu key opens them too; Down then Enter chooses the next row without steering through Send.
            PressKey(window, Key.Apps, RawInputModifiers.None, PhysicalKey.ContextMenu);
            Assert.True(menu.IsOpen);
            Assert.Equal(labels["sendToSteer"],
                Assert.IsType<MenuItem>(window.FocusManager?.GetFocusedElement()).Header);
            PressKey(window, Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown);
            Assert.Equal(labels["addToQueue"],
                Assert.IsType<MenuItem>(window.FocusManager?.GetFocusedElement()).Header);
            PressKey(window, Key.Enter, RawInputModifiers.None, PhysicalKey.Enter);
            Assert.Equal((0, 0, 1), (sends, stops, queues));
            await WaitForMenuToCloseAsync(window, menu);
            Assert.False(menu.IsOpen);
            Assert.Same(button, window.FocusManager?.GetFocusedElement());

            // While blanks are left the keyboard is no way around them either.
            editor.SetTextFromNative("Plan [where?] for [when?]");
            PumpFrame(window);
            composer.BeginFillIn(["[where?]", "[when?]"]);
            Pump(window);
            Assert.Contains(":fill-in-next", composer.Classes);
            Assert.True(button.Focus(NavigationMethod.Tab));
            PressKey(window, Key.F10, RawInputModifiers.Shift, PhysicalKey.F10);
            Assert.False(menu.IsOpen);
            Assert.Equal("Plan [where?] for [when?]", shell.Chat.PromptText);
            Assert.Equal((0, 0, 1), (sends, stops, queues));
        }, nativeFactory: new FocusEditorFactory(), setup: shell =>
        {
            shell.Chat.ApplyStatus(new RemoteChatStatus
            {
                ChatId = shell.Chat.ChatId, IsBusy = true, SupportsQueuedSends = true
            });
        });

    [Fact]
    public Task HoldingSendOnAnOlderPcStillOffersStopAndSendWithoutQueueing() =>
        RunUiAsync(412, async (shell, view, window) =>
        {
            // A PC from before queueing reports no queue, so the phone has nothing to queue with.
            Assert.Null(shell.Chat.ComposerQueueCommand);
            var composer = Required<StrataChatComposer>(view, "Composer");
            var editor = Assert.IsType<NativeComposerEditorHost>(composer.EditorContent);
            var button = Required<Button>(composer, "PART_SendButton");
            var menu = Assert.IsType<ContextMenu>(button.ContextMenu);
            var sends = 0;
            var stops = 0;
            var stopAndSends = 0;
            composer.SetCurrentValue(StrataChatComposer.SendCommandProperty, new RelayCommand(() => sends++));
            composer.SetCurrentValue(StrataChatComposer.StopCommandProperty, new RelayCommand(() => stops++));
            composer.SetCurrentValue(StrataChatComposer.StopAndSendCommandProperty,
                new RelayCommand<string?>(_ => stopAndSends++));
            editor.SetTextFromNative("stop and send this");
            PumpFrame(window);
            await Task.Delay(320);
            PumpFrame(window);

            // Every released PC takes Stop & send and Stop, so a hold still opens the menu, only without queueing.
            Hold(window, button);
            Assert.True(menu.IsOpen);
            AssertSendMenuOpensFromSendAboveTheEditor(window, menu, button, editor);
            var labels = InteractiveLabels.Current;
            var items = menu.Items.OfType<MenuItem>().ToList();
            Assert.Equal(
                new string?[] { labels["sendToSteer"], labels["stopAndSend"], labels["stopSession"] },
                items.Where(item => item.IsVisible).Select(item => item.Header as string).ToArray());
            Assert.Equal(labels["addToQueue"], items[1].Header);
            Assert.False(items[1].IsVisible);
            Assert.Equal((0, 0, 0), (sends, stops, stopAndSends));

            Assert.IsAssignableFrom<Avalonia.Automation.Provider.IInvokeProvider>(
                Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(items[2])).Invoke();
            await WaitForMenuToCloseAsync(window, menu);
            Assert.False(menu.IsOpen);
            Assert.Equal((0, 0, 1), (sends, stops, stopAndSends));
        }, nativeFactory: new FocusEditorFactory(), setup: shell =>
        {
            shell.Chat.ApplyStatus(new RemoteChatStatus { ChatId = shell.Chat.ChatId, IsBusy = true });
        });

    [Fact]
    public Task StopSessionFromTheSendMenuKeepsTheDraft() =>
        RunUiAsync(412, async (shell, view, window) =>
        {
            var composer = Required<StrataChatComposer>(view, "Composer");
            var editor = Assert.IsType<NativeComposerEditorHost>(composer.EditorContent);
            var button = Required<Button>(composer, "PART_SendButton");
            var menu = Assert.IsType<ContextMenu>(button.ContextMenu);
            var sends = 0;
            var stops = 0;
            composer.SetCurrentValue(StrataChatComposer.SendCommandProperty, new RelayCommand(() => sends++));
            composer.SetCurrentValue(StrataChatComposer.StopCommandProperty, new RelayCommand(() => stops++));
            editor.SetTextFromNative("keep this draft");
            PumpFrame(window);
            await Task.Delay(320);
            PumpFrame(window);

            // With a draft, Send steers, so stopping without sending is a row of its own.
            Hold(window, button);
            Assert.True(menu.IsOpen);
            var stop = menu.Items.OfType<MenuItem>().ToList()[3];
            Assert.Equal(InteractiveLabels.Current["stopSession"], stop.Header);
            Assert.True(stop.IsVisible);
            Assert.IsAssignableFrom<Avalonia.Automation.Provider.IInvokeProvider>(
                Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(stop)).Invoke();
            await WaitForMenuToCloseAsync(window, menu);
            Assert.False(menu.IsOpen);

            // It stops Lumi and leaves the draft to send later.
            Assert.Equal((0, 1), (sends, stops));
            Assert.Equal("keep this draft", editor.Text);
            Assert.Equal("keep this draft", shell.Chat.PromptText);
        }, nativeFactory: new FocusEditorFactory(), setup: shell =>
        {
            shell.Chat.ApplyStatus(new RemoteChatStatus
            {
                ChatId = shell.Chat.ChatId, IsBusy = true, SupportsQueuedSends = true
            });
        });

    [Fact]
    public Task TabletProjectPickerKeepsTheDraftVisibleWithoutRaisingNativeTextOverThePopup() =>
        RunUiAsync(1100, async (shell, view, window) =>
        {
            const string draft = "Keep this draft visible.\nIt should not disappear behind project selection.";
            var composer = Required<StrataChatComposer>(view, "Composer");
            var editor = Assert.IsType<NativeComposerEditorHost>(composer.EditorContent);
            shell.Chat.PromptText = draft;
            editor.SetContentHeightFromNative(96);
            await Task.Delay(300);
            Pump(window);
            var height = composer.Bounds.Height;
            Tap(window, Required<Button>(view, "DrawerProjectButton"));
            await Task.Delay(280);
            Pump(window);

            var fallback = Required<TextBox>(composer, "PART_Input");
            Assert.False(editor.IsVisible);
            Assert.True(fallback.IsEffectivelyVisible);
            Assert.Equal(draft, fallback.Text);
            Assert.True(fallback.IsReadOnly);
            Assert.False(fallback.IsHitTestVisible);
            Assert.False(NativeTextInputOverlay.GetIsEnabled(fallback));
            Assert.Same(editor, composer.EditorContent);
            Assert.Equal(height, composer.Bounds.Height, precision: 1);

            shell.GoBackCommand.Execute(null);
            await Task.Delay(StrataBottomSheet.CloseDuration + TimeSpan.FromMilliseconds(60));
            Pump(window);
            Assert.True(editor.IsVisible);
            Assert.False(fallback.IsVisible);
            Assert.Equal(draft, editor.Text);
            Assert.Same(editor, composer.EditorContent);

            var projectButton = Required<Button>(view, "DrawerProjectButton");
            Assert.True(projectButton.Focus());
            editor.FocusAtEnd();
            Assert.True(editor.IsInputFocused);
            Assert.False(projectButton.IsFocused);
            Assert.False(shell.IsProjectPickerOpen);
        }, nativeFactory: new FocusEditorFactory());

    [Fact]
    public Task NativeComposerWaitsForClosingPopupsAndIgnoresHiddenPageSheets() =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            var editor = Assert.IsType<NativeComposerEditorHost>(
                Required<StrataChatComposer>(view, "Composer").EditorContent);
            shell.Chat.IsModelSheetOpen = true;
            await Task.Delay(260);
            Assert.True(shell.IsModalSheetPresented);
            Assert.False(editor.IsVisible);
            shell.Chat.IsModelSheetOpen = false;
            Assert.True(shell.IsModalSheetPresented);
            Assert.False(editor.IsVisible);
            await Task.Delay(StrataBottomSheet.CloseDuration + TimeSpan.FromMilliseconds(60));
            Assert.False(shell.IsModalSheetPresented);
            Assert.True(editor.IsVisible);

            shell.OpenChatActionsCommand.Execute(new ChatListItemViewModel(new RemoteChat
            {
                Id = shell.Chat.ChatId, Title = "Chat actions"
            }));
            await Task.Delay(260);
            shell.CloseChatActionsCommand.Execute(null);
            Assert.False(editor.IsVisible);
            await Task.Delay(StrataBottomSheet.CloseDuration + TimeSpan.FromMilliseconds(60));
            Assert.True(editor.IsVisible);

            shell.Page = MobilePage.Library;
            shell.Library.IsRowActionsOpen = true;
            Pump(window);
            await Task.Delay(260);
            Assert.True(shell.IsModalSheetPresented);
            shell.Page = MobilePage.Chat;
            Pump(window);
            Assert.True(Required<StrataBottomSheet>(view, "LibraryActionsSheet").IsPresented);
            Assert.False(shell.IsModalSheetPresented);
            Assert.True(editor.IsVisible);
        }, new FocusEditorFactory());

    [Fact]
    public Task NativeComposerReturnsWhenAPresentedSheetIsRemoved() =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            var editor = Assert.IsType<NativeComposerEditorHost>(
                Required<StrataChatComposer>(view, "Composer").EditorContent);
            var root = Required<Panel>(view, "ChatRoot");
            var sheet = new StrataBottomSheet { Title = "Departure", Content = new Border { Height = 200 } };
            root.Children.Add(sheet);
            sheet.IsOpen = true;
            Pump(window);
            await Task.Delay(260);
            Assert.True(shell.IsModalSheetPresented);
            Assert.False(editor.IsVisible);

            // An interactive answer's picker leaves the tree when it closes.
            root.Children.Remove(sheet);
            Pump(window);
            Assert.False(shell.IsModalSheetPresented);
            Assert.True(editor.IsVisible);
        }, new FocusEditorFactory());

    [Fact]
    public Task FoldSidebarExitRemainsVisibleAboveTheReservedHingePane() =>
        RunUiAsync(884, async (shell, view, window) =>
        {
            view.Posture = Lumi.Mobile.Layout.FoldPosture.BookVerticalHinge;
            view.HingeSize = 24;
            view.HingePosition = 430;
            Pump(window);
            var drawer = Required<StrataNavigationDrawer>(view, "NavDrawer");
            var lead = Required<Border>(view, "NavigationSpacer");
            var chat = Required<ChatDetailView>(view, "ChatSurface");
            var hinge = Required<Border>(view, "HingeGap");
            void AssertHingeGeometry()
            {
                Assert.Equal(430, lead.Bounds.Width);
                Assert.Equal(430, hinge.TranslatePoint(default, drawer)!.Value.X);
                Assert.Equal(24, hinge.Bounds.Width);
                Assert.Equal(454, chat.TranslatePoint(default, drawer)!.Value.X);
                Assert.Equal(884, chat.TranslatePoint(new Point(chat.Bounds.Width, 0), drawer)!.Value.X);
            }
            await Task.Delay(220);
            var width = chat.Bounds.Width;
            drawer.RaiseEvent(new EdgeDragEventArgs(EdgeDragGestureRecognizer.EdgeDragEvent, -64, 600));
            Pump(window);
            AssertHingeGeometry();
            Assert.InRange(drawer.Progress, 0.001, 0.999);
            drawer.RaiseEvent(new EdgeDragEventArgs(EdgeDragGestureRecognizer.EdgeDragEvent, 64, 664));
            drawer.RaiseEvent(new EdgeDragEndedEventArgs(EdgeDragGestureRecognizer.EdgeDragEndedEvent, 0));
            shell.ToggleDrawerCommand.Execute(null);
            Pump(window);
            Assert.True(lead.IsVisible);
            Assert.Equal(430, lead.Bounds.Width);
            await Task.Delay(55);
            Assert.InRange(drawer.Progress, 0.001, 0.999);
            Assert.Equal(width, chat.Bounds.Width);
            AssertHingeGeometry();
            await Task.Delay(200);
            Pump(window);
            Assert.Equal(0, drawer.Progress);
            Assert.Equal(width, chat.Bounds.Width);
            AssertHingeGeometry();
        });

    [Fact]
    public Task ChatTitlePillCarriesTheChatsIdentityAndProjectOnOneLine() =>
        RunUiAsync(360, (shell, view, window) =>
        {
            var controls = Required<Button>(view, "HeaderDetailsButton");
            var title = Required<TextBlock>(view, "HeaderTitleText");
            var project = Required<TextBlock>(view, "HeaderProjectText");
            var mark = Required<Border>(view, "HeaderMark");
            Assert.Equal("HeaderControlsIcon", Assert.Single(
                controls.GetVisualDescendants().OfType<PathIcon>(), icon => icon.IsEffectivelyVisible).Name);
            Assert.Equal(shell.Chat.Title, title.Text);
            Assert.Equal(Avalonia.Media.TextTrimming.CharacterEllipsis, title.TextTrimming);
            Assert.False(project.IsVisible, "a chat outside a project names none");
            Assert.False(mark.IsVisible, "a chat with neither project nor agent has no mark");

            shell.Chat.ApplyStatus(new RemoteChatStatus
            {
                ChatId = shell.Chat.ChatId, Model = "gpt-4.1",
                ProjectId = Guid.NewGuid(), ProjectName = "Lumi"
            });
            Pump(window);
            // As on the desktop, the project follows the title on its line, quieter, and gives way first:
            // the two share a baseline. Its initial marks the chat on its hue.
            Assert.True(project.IsVisible);
            Assert.Equal("Lumi", project.Text);
            Assert.Equal(Avalonia.Media.TextTrimming.CharacterEllipsis, project.TextTrimming);
            static double Baseline(TextBlock text, Visual root) =>
                text.TranslatePoint(new Point(0, text.TextLayout.TextLines[0].Baseline), root)!.Value.Y;
            Assert.InRange(Math.Abs(Baseline(title, view) - Baseline(project, view)), 0, 0.75);
            Assert.True(mark.IsVisible);
            Assert.Equal("L", mark.GetVisualDescendants().OfType<TextBlock>().Single().Text);
            Assert.Equal($"Chat details: {shell.Chat.Title}", AutomationProperties.GetName(controls));
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData(320, false)]
    [InlineData(884, true)]
    [InlineData(1100, false)]
    public Task NavigationAndChatControlsShareOneVerticalAlignment(double width, bool hinge) =>
        RunUiAsync(width, async (shell, view, window) =>
        {
            if (hinge)
            {
                view.Posture = Lumi.Mobile.Layout.FoldPosture.BookVerticalHinge;
                view.HingePosition = 430;
                view.HingeSize = 24;
            }
            view.ApplyPlatformInsets(new Thickness(0, 28, 0, 24));
            Pump(window);
            shell.IsNavigationOpen = true;
            await Task.Delay(280);
            Pump(window);

            var controls = new List<Control>
            {
                Required<TextBlock>(view, "DrawerTitle"),
                Required<Button>(view, "MenuButton"),
                Required<Button>(view, "HeaderDetailsButton"),
                // New chat is the top right of the chat's bar in every layout.
                Required<Button>(view, "NewChatButton")
            };
            var centers = controls.Select(control =>
                control.TranslatePoint(new Point(0, control.Bounds.Height / 2), view)!.Value.Y).ToArray();
            Assert.InRange(centers.Max() - centers.Min(), 0, 1);
            // A header sits as far below its surface's top as it sits in from the side, on the canvas or
            // in an island. Where islands rest beside lists, the list's header starts one island gap lower,
            // level with the island's; on a phone neither does.
            Assert.Equal(new Thickness(16, 16, 16, 8), Required<Grid>(view, "DrawerBrandHeader").Margin);
            Assert.Equal(Required<Grid>(view, "TopBar").Margin, Required<Grid>(view, "DrawerBrandHeader").Margin);
            Assert.Equal(new Thickness(0, 28 + (shell.Layout.CanShowTwoPanes ? MobileShellViewModel.IslandGap : 0), 0, 0),
                Required<Border>(view, "DrawerTopInset").Padding);
            Assert.Equal(48, Required<Button>(view, "HeaderDetailsButton").Bounds.Height);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CompactComposerCentersItsContentAndKeepsSmallerActionsTouchReachable(bool dark) =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            window.RequestedThemeVariant = dark
                ? Avalonia.Styling.ThemeVariant.Dark : Avalonia.Styling.ThemeVariant.Light;
            shell.Chat.IsBusy = true;
            await Task.Delay(300);
            Pump(window);
            var composer = Required<StrataChatComposer>(view, "Composer");
            var input = Required<TextBox>(composer, "PART_Input");
            var attach = Required<Button>(composer, "ComposerAttachButton");
            var send = Required<Button>(composer, "PART_SendButton");
            Point Center(Control control) =>
                control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), composer)!.Value;

            Assert.True(composer.IsCompact);
            Assert.InRange(composer.Bounds.Height, 50, 56);
            Assert.Equal(composer.Bounds.Height / 2, Center(input).Y, precision: 1);
            Assert.Equal(Center(input).Y, Center(attach).Y, precision: 1);
            Assert.Equal(Center(attach).Y, Center(send).Y, precision: 1);
            Assert.Equal(Center(attach).X, composer.Bounds.Width - Center(send).X, precision: 1);
            Assert.Equal(input.Padding.Top, input.Padding.Bottom);
            Assert.Equal(Avalonia.Layout.VerticalAlignment.Center, input.VerticalContentAlignment);

            var sendSurface = Required<Border>(send, "PART_Surface");
            Assert.Equal(38, sendSurface.Bounds.Width, precision: 1);
            Assert.Equal(48, send.Bounds.Width, precision: 1);
            // While Lumi works, a quiet disc with a stop square, ringed by a breath that hugs the disc rather than the
            // whole target.
            Assert.True(Required<Border>(send, "PART_OrbStopIcon").IsEffectivelyVisible);
            var halo = Required<Border>(composer, "PART_SendHalo");
            Assert.True(halo.IsEffectivelyVisible);
            Assert.InRange(halo.Bounds.Width, sendSurface.Bounds.Width, sendSurface.Bounds.Width + 6);
            // The + answers the orb across the composer: a disc of the same size, its whole target tappable.
            Assert.Equal(sendSurface.Bounds.Width, Required<Border>(attach, "PART_Surface").Bounds.Width, precision: 1);
            Assert.Equal(48, attach.Bounds.Width, precision: 1);

            var edge = send.TranslatePoint(new Point(1, send.Bounds.Height / 2), window)!.Value;
            var hit = Assert.IsAssignableFrom<Visual>(window.InputHitTest(edge));
            Assert.True(ReferenceEquals(hit, send) || hit.GetVisualAncestors().Contains(send));

            shell.Chat.IsBusy = false;
            Tap(window, Required<Button>(view, "NewChatButton"), new Point(1, 24));
            Assert.False(shell.Chat.HasChat);
        });

    [Fact]
    public Task ComposerStartsAsOneRowAndAnimatesFocusWithoutReplacingItsEditor() =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            var composer = Required<StrataChatComposer>(view, "Composer");
            var input = Required<TextBox>(composer, "PART_Input");
            var toolbar = Required<Grid>(composer, "PART_Toolbar");
            var layout = Required<Panel>(composer, "PART_ComposerLayout");
            var actions = Required<WrapPanel>(composer, "PART_SecondaryActions");
            var send = Required<Button>(composer, "PART_SendButton");
            var attach = Required<Button>(composer, "ComposerAttachButton");
            Pump(window);
            await Task.Delay(280);
            Pump(window);
            var compactHeight = composer.Bounds.Height;
            var transitions = layout.Transitions;
            Assert.True(composer.IsCompact);
            Assert.InRange(compactHeight, 48, 76);
            Assert.Equal(0, actions.Opacity);
            Assert.False(actions.IsEffectivelyEnabled);
            Assert.True(send.IsEffectivelyVisible);
            Assert.True(attach.IsEffectivelyVisible);
            Assert.True(send.Bounds.Height >= 48);
            var inputRight = input.TranslatePoint(new Point(input.Bounds.Width, 0), composer)!.Value.X;
            Assert.True(inputRight <= send.TranslatePoint(default, composer)!.Value.X);
            Assert.True(input.TranslatePoint(default, composer)!.Value.X
                        >= attach.TranslatePoint(new Point(attach.Bounds.Width, 0), composer)!.Value.X);

            // Every frame the composer lays out while it grows, so the test sees the animation itself
            // rather than one moment of it, which a delay that overruns on a busy runner misses.
            var heights = new List<double>();
            void RecordHeight(object? sender, EventArgs e) => heights.Add(composer.Bounds.Height);
            composer.LayoutUpdated += RecordHeight;
            Assert.True(input.Focus());
            Pump(window);
            Assert.False(composer.IsCompact);
            // The secondary tools are fully revealed only once the expansion has finished.
            await Eventually(() => actions.Opacity == 1);
            Pump(window);
            composer.LayoutUpdated -= RecordHeight;
            var expandedHeight = composer.Bounds.Height;
            Assert.Contains(heights, height => height > compactHeight + 1 && height < expandedHeight - 1);
            Assert.True(expandedHeight >= compactHeight + 40);
            Assert.True(actions.IsEffectivelyEnabled);
            var editorBottom = input.TranslatePoint(new Point(0, input.Bounds.Height), composer)!.Value.Y;
            Assert.InRange(toolbar.TranslatePoint(default, composer)!.Value.Y - editorBottom, 0, 6);
            Assert.Same(input, Required<TextBox>(composer, "PART_Input"));
            Assert.Same(transitions, layout.Transitions);

            var settings = Required<Button>(view, "ComposerModelButton");
            settings.Focus();
            Pump(window);
            Assert.False(composer.IsCompact);
            Required<Button>(view, "MenuButton").Focus();
            Pump(window);
            await Eventually(() => Math.Abs(composer.Bounds.Height - compactHeight) < 0.05);
            Assert.True(composer.IsCompact);
            Assert.Empty(shell.Chat.PromptText);
        });

    [Fact]
    public Task TappingAwayReleasesFocusAndKeepsAMultilineDraftExpanded() =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            var composer = Required<StrataChatComposer>(view, "Composer");
            var input = Required<TextBox>(composer, "PART_Input");
            const string draft = "A first thought\nA second thought\nRoom to finish";
            shell.Chat.PromptText = draft;
            input.Focus();
            await Task.Delay(340);
            Pump(window);
            var expandedHeight = composer.Bounds.Height;

            Tap(window, Required<Button>(view, "HeaderDetailsButton"));
            Assert.False(input.IsFocused);
            Assert.False(composer.IsCompact);
            Assert.Equal(draft, input.Text);
            shell.Chat.ClosePickerSheetCommand.Execute(null);
            await Task.Delay(340);
            Pump(window);
            Assert.False(input.IsFocused);
            Assert.False(composer.IsCompact);
            Assert.Equal(expandedHeight, composer.Bounds.Height, precision: 1);
        });

    [Fact]
    public Task EmptyComposerReturnsToIdleAfterATapAwayAndSendReleasesFocus() =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            var composer = Required<StrataChatComposer>(view, "Composer");
            var input = Required<TextBox>(composer, "PART_Input");
            input.Focus();
            await Task.Delay(340);
            Tap(window, Required<Button>(view, "HeaderDetailsButton"));
            Assert.False(input.IsFocused);
            Assert.True(composer.IsCompact);
            shell.Chat.ClosePickerSheetCommand.Execute(null);
            await Task.Delay(340);
            Pump(window);
            Assert.False(input.IsFocused);

            shell.Chat.PromptText = "Send this thought";
            input.Focus();
            await Task.Delay(340);
            Pump(window);
            Tap(window, Required<Button>(composer, "PART_SendButton"));
            Assert.False(input.IsFocused);
        });

    [Fact]
    public Task SendStaysQuietUntilThePcConfirmsTheChatAndLeavesTheKeyboardOpen() =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            var composer = Required<StrataChatComposer>(view, "Composer");
            var editor = Assert.IsType<NativeComposerEditorHost>(composer.EditorContent);
            shell.Chat.IsConfirmingTranscript = true;
            shell.Chat.PromptText = "Book the tram";
            editor.FocusAtEnd();
            await Task.Delay(340);
            PumpFrame(window);
            var send = Required<Button>(composer, "PART_SendButton");
            var disc = Required<Border>(send, "PART_Surface");
            Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(disc.Background);

            Tap(window, send);
            Assert.True(editor.IsInputFocused);
            Assert.Equal("Book the tram", shell.Chat.PromptText);
            Assert.Null(shell.Chat.SendCommand.ExecutionTask);

            shell.Chat.IsConfirmingTranscript = false;
            await Task.Delay(340);
            PumpFrame(window);
            Assert.IsAssignableFrom<Avalonia.Media.IGradientBrush>(disc.Background);
        }, nativeFactory: new FocusEditorFactory());

    [Fact]
    public Task FirstSendFromBlankChatBlursNativeEditorBeforeCreatedChatArrives() =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            var chatId = Guid.NewGuid();
            var received = new TaskCompletionSource<RemoteCommand>(TaskCreationOptions.RunContinuationsAsynchronously);
            var response = new TaskCompletionSource<RemoteCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var desktop = new FakeLumiDesktop
            {
                CommandResultFactory = command =>
                {
                    if (command?.Action != RemoteProtocol.Actions.SendMessage)
                        return new RemoteCommandResult { Ok = true };
                    received.TrySetResult(command);
                    return response.Task.GetAwaiter().GetResult();
                }
            };
            desktop.Start();
            await PairAsync(shell, desktop);
            shell.ChatList.NewChatCommand.Execute(null);
            var composer = Required<StrataChatComposer>(view, "Composer");
            var editor = Assert.IsType<NativeComposerEditorHost>(composer.EditorContent);
            shell.Chat.PromptText = "Start a new conversation";
            editor.FocusAtEnd();
            editor.SetContentHeightFromNative(108);
            await Task.Delay(340);
            Pump(window);
            Assert.Equal(Guid.Empty, shell.Chat.ChatId);
            Assert.True(editor.IsInputFocused);
            Assert.Equal(108, editor.Height);

            try
            {
                Tap(window, Required<Button>(composer, "PART_SendButton"));
                Assert.False(editor.IsInputFocused);
                Assert.True(composer.IsCompact);
                Assert.Equal(NativeComposerEditorHost.MinimumEditorHeight, editor.Height);
                var command = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(command.GetBool("newChat"));
                Assert.Null(command.Get("chatId"));
                Assert.Equal(Guid.Empty, shell.Chat.ChatId);
                var send = Assert.IsAssignableFrom<Task>(shell.Chat.SendCommand.ExecutionTask);
                Assert.False(send.IsCompleted);
                Assert.True(shell.Chat.ShowThinking);
                Assert.True(Required<StrataTypingIndicator>(view, "ChatTyping").IsEffectivelyVisible);
                var echo = Required<ItemsControl>(view, "Transcript").GetVisualDescendants()
                    .OfType<ItemsControl>().Single(control => control.DataContext == shell.Chat.Turns[^1]);
                Assert.True(SlideFadeEntrance.IsCompositedRunning(echo.ContainerFromIndex(0)!));

                response.SetResult(new RemoteCommandResult { Ok = true, ChatId = chatId });
                await send.WaitAsync(TimeSpan.FromSeconds(5));
                Pump(window);
                Assert.Equal(chatId, shell.Chat.ChatId);
                Assert.False(editor.IsInputFocused);
                Assert.True(composer.IsCompact);
            }
            finally
            {
                response.TrySetResult(new RemoteCommandResult { Ok = true, ChatId = chatId });
                if (shell.Chat.SendCommand.ExecutionTask is { } send)
                    await send.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }, new FocusEditorFactory());

    [Fact]
    public Task ReversingComposerFocusRetainsItsTransitionAndDoesNotJumpToTheOldTarget() =>
        RunUiAsync(360, async (_, view, window) =>
        {
            var composer = Required<StrataChatComposer>(view, "Composer");
            var input = Required<TextBox>(composer, "PART_Input");
            var layout = Required<Panel>(composer, "PART_ComposerLayout");
            await Task.Delay(340);
            var transitions = layout.Transitions;
            var compactHeight = composer.Bounds.Height;
            input.Focus();
            Pump(window);
            await Task.Delay(65);
            Pump(window);
            Assert.InRange(composer.Bounds.Height, compactHeight + 1, compactHeight + 47);
            Required<Button>(view, "MenuButton").Focus();
            Pump(window);
            Assert.Same(transitions, layout.Transitions);
            Assert.True(composer.Bounds.Height > compactHeight);
            await Task.Delay(35);
            input.Focus();
            Pump(window);
            await Task.Delay(340);
            Pump(window);
            Assert.False(composer.IsCompact);
            Assert.True(composer.Bounds.Height >= compactHeight + 40);
            Assert.Same(transitions, layout.Transitions);
        });

    [Fact]
    public Task ComposerKeepsStopAndSelectedContextTouchReachableWithoutFocus() =>
        RunUiAsync(320, async (shell, view, window) =>
        {
            var composer = Required<StrataChatComposer>(view, "Composer");
            var projectId = Guid.NewGuid();
            shell.Chat.ApplyLibraryCatalogs(new RemoteLibrary
            {
                Projects = [new RemoteProject { Id = projectId, Name = "Lumi" }]
            });
            shell.Chat.SelectFileCommand.Execute(@"C:\fixture\notes.txt");
            shell.Chat.ApplyStatus(new RemoteChatStatus
            {
                ChatId = shell.Chat.ChatId, IsBusy = true, ProjectId = projectId, ProjectName = "Lumi"
            });
            var sends = 0;
            var stops = 0;
            composer.SetCurrentValue(StrataChatComposer.SendCommandProperty, new RelayCommand(() => sends++));
            composer.SetCurrentValue(StrataChatComposer.StopCommandProperty, new RelayCommand(() => stops++));
            Pump(window);
            await Task.Delay(280);
            Pump(window);
            Assert.False(composer.IsCompact);
            Assert.Equal("Lumi", shell.Chat.ProjectName);
            // The chat's project shows in the composer, as on the desktop, beside its staged file.
            Assert.Equal("Lumi", composer.ProjectName);
            Assert.True(Required<Button>(composer, "ComposerProjectChip").IsEffectivelyVisible);
            Assert.False(Required<ScrollViewer>(composer, "PART_ContextScroll").IsVisible);
            Assert.Equal("Lumi", Required<TextBlock>(view, "HeaderProjectText").Text);
            Assert.True(Required<ItemsControl>(composer, "PendingAttachments").IsEffectivelyVisible);
            Assert.True(Required<StrataTypingIndicator>(view, "ChatTyping").IsEffectivelyVisible);
            var button = Required<Button>(composer, "PART_SendButton");
            Tap(window, button);
            Assert.Equal((1, 0), (sends, stops));

            Hold(window, button);
            var menu = Assert.IsType<ContextMenu>(button.ContextMenu);
            Assert.True(menu.IsOpen);
            var stop = Assert.Single(menu.Items.OfType<MenuItem>(), item =>
                item.IsVisible && Equals(item.Header, InteractiveLabels.Current["stopSession"]));
            Assert.IsAssignableFrom<Avalonia.Automation.Provider.IInvokeProvider>(
                Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(stop)).Invoke();
            await WaitForMenuToCloseAsync(window, menu);
            Assert.False(menu.IsOpen);
            Assert.Equal((1, 1), (sends, stops));
            Assert.False(composer.IsCompact);
            Assert.Single(shell.Chat.Attachments);
        });

    [Fact]
    public Task NativeFocusKeyboardDismissalAndResumePreserveTheEditorAndDraft() =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            var composer = Required<StrataChatComposer>(view, "Composer");
            var editor = Assert.IsType<NativeComposerEditorHost>(composer.EditorContent);
            Assert.True(composer.IsCompact);
            Assert.Equal(48, editor.Height);
            var draft = "First line\nSecond line\nThird line\nFourth line";
            shell.Chat.PromptText = draft;
            Pump(window);
            Assert.False(composer.IsCompact);

            editor.FocusAt(7);
            view.ApplyInputPaneGeometry(InputPaneState.Open, new Rect(0, 500, 360, 300));
            editor.SetContentHeightFromNative(120);
            await Task.Delay(280);
            Pump(window);
            Assert.False(composer.IsCompact);
            Assert.Equal(120, editor.Height, precision: 1);
            Assert.Equal(7, editor.CaretIndex);

            view.ApplyInputPaneGeometry(InputPaneState.Closed, default);
            await Task.Delay(340);
            Pump(window);
            Assert.False(editor.IsInputFocused);
            Assert.False(composer.IsCompact);
            Assert.Equal(120, editor.Height, precision: 1);
            Assert.Equal(draft, editor.Text);
            editor.FocusAt(7);
            view.ApplyInputPaneGeometry(InputPaneState.Open, new Rect(0, 500, 360, 300));
            await Task.Delay(280);
            Pump(window);
            Assert.False(composer.IsCompact);
            Assert.Equal(120, editor.Height, precision: 1);

            view.NotifyApplicationDeactivated();
            Assert.False(editor.IsInputFocused);
            view.ApplyInputPaneGeometry(InputPaneState.Open, new Rect(0, 500, 360, 300));
            Pump(window);
            Assert.False(composer.IsCompact);
            Assert.Same(editor, composer.EditorContent);
            Assert.Equal(draft, shell.Chat.PromptText);
            Assert.Equal(7, editor.CaretIndex);
            editor.SetInputFocusFromNative(false);
            Pump(window);
            Assert.False(composer.IsCompact);
            shell.Chat.IsRunSettingsSheetOpen = true;
            await Task.Delay(280);
            Pump(window);
            Assert.False(editor.IsVisible);
            Assert.True(composer.Bounds.Height >= 120);
            shell.Chat.IsRunSettingsSheetOpen = false;
            Pump(window);
            Assert.False(editor.IsVisible);
            await Task.Delay(StrataBottomSheet.CloseDuration + TimeSpan.FromMilliseconds(60));
            Pump(window);
            Assert.True(editor.IsVisible);
            Assert.Same(editor, composer.EditorContent);
            Assert.Equal(draft, editor.Text);
            shell.Chat.PromptText = "";
            editor.SetContentHeightFromNative(40);
            await Task.Delay(340);
            Pump(window);
            Assert.True(composer.IsCompact);
            Assert.Equal(48, editor.Height);
        }, new FocusEditorFactory());

    private static void ApplyComposerContext(MobileShellViewModel shell, string projectName = "Lumi")
    {
        var projectId = Guid.NewGuid();
        shell.Chat.ApplyLibraryCatalogs(new RemoteLibrary
        {
            Projects = [new RemoteProject { Id = projectId, Name = projectName }],
            Lumis = [new RemoteLumi { Id = Guid.NewGuid(), Name = "Coding Lumi", IconGlyph = "\u26A1" }],
            Skills =
            [
                new RemoteSkill { Id = Guid.NewGuid(), Name = "A detailed research skill with a long descriptive name", IconGlyph = "\U0001F50E" },
                new RemoteSkill { Id = Guid.NewGuid(), Name = "Debug Expert", IconGlyph = "\U0001F41E" }
            ],
            McpServers = [new RemoteMcpServer { Id = Guid.NewGuid(), Name = "GitHub", IsEnabled = true }]
        });
        shell.Chat.ApplyStatus(new RemoteChatStatus
        {
            ChatId = shell.Chat.ChatId,
            ProjectId = projectId,
            ProjectName = projectName,
            AgentName = "Coding Lumi",
            AgentGlyph = "\u26A1",
            SkillNames = ["A detailed research skill with a long descriptive name"],
            McpNames = ["GitHub"]
        });
    }

    [Fact]
    public Task TheComposersChipsShowWhatTheChatCarriesAndOpenTheirPickers() =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            var composer = Required<StrataChatComposer>(view, "Composer");
            var strip = Required<ScrollViewer>(composer, "ComposerContextScroll");
            await Task.Delay(280);
            Pump(window);
            // A chat that carries nothing keeps the one-row composer.
            Assert.False(strip.IsEffectivelyVisible);
            var compactHeight = composer.Bounds.Height;

            ApplyComposerContext(shell, "A very long project name that should not make the composer wider");
            await Task.Delay(280);
            Pump(window);
            Assert.True(strip.IsEffectivelyVisible);
            // The desktop composer's own chip row has no place for connectors and only a hover-size
            // remove button, so on a phone the host's chips stand in for it.
            Assert.False(Required<ScrollViewer>(composer, "PART_ContextScroll").IsVisible);
            var chips = composer.GetVisualDescendants().OfType<Button>()
                .Where(button => button.Classes.Contains("context-chip")).ToList();
            // The project, agent and skills; the chat's connectors stay behind +, as the desktop keeps
            // them behind its Connectors button.
            Assert.Equal(["project", "agent", "skill"],
                chips.Select(chip => chip.Classes.First(name => name is "project" or "agent" or "skill" or "connector")));
            Assert.NotEmpty(shell.Chat.McpChips);

            foreach (var theme in new[] { Avalonia.Styling.ThemeVariant.Light, Avalonia.Styling.ThemeVariant.Dark })
            {
                window.RequestedThemeVariant = theme;
                await Task.Delay(200);
                Pump(window);
                var surfaces = chips.Select(chip => chip.GetVisualDescendants().OfType<Border>()
                    .Single(border => border.Classes.Contains("context-chip-surface"))).ToList();
                foreach (var chip in chips)
                    Assert.Equal(48, chip.Bounds.Height, precision: 1);
                foreach (var surface in surfaces)
                {
                    // One quiet, translucent pill in the desktop's proportions; only its small tile wears a hue.
                    Assert.Equal(32, surface.Bounds.Height, precision: 1);
                    Assert.True(surface.Bounds.Width <= 210, $"a chip is {surface.Bounds.Width:0.#} dp wide");
                    Assert.Equal(surfaces[0].CornerRadius, surface.CornerRadius);
                    var fill = Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(surface.Background).Color;
                    Assert.Equal(Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(surfaces[0].Background).Color, fill);
                    Assert.InRange(fill.A, 1, 60);
                }
                var hues = chips.Where(chip => !chip.Classes.Contains("agent"))
                    .Select(chip => Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(
                        chip.GetVisualDescendants().OfType<StrataLineIcon>().Single().Foreground).Color)
                    .ToList();
                Assert.Equal(hues.Count, hues.Distinct().Count());
            }
            Assert.All(chips.SelectMany(chip => chip.GetVisualDescendants().OfType<TextBlock>()
                    .Where(text => text.Classes.Contains("context-chip-name"))),
                name => Assert.Equal(Avalonia.Media.TextTrimming.CharacterEllipsis, name.TextTrimming));
            // The chips add one row; a long one scrolls sideways instead of taking another.
            Assert.InRange(composer.Bounds.Height - compactHeight, 46, 54);

            // A chip opens its own picker, with what the chat has already checked.
            Tap(window, chips[0]);
            Assert.True(shell.Chat.IsContextPickerOpen);
            Assert.Equal(ContextPickerKind.Project, shell.Chat.ContextPickerKind);
            shell.Chat.IsContextPickerOpen = false;
            await Task.Delay(320);
            Pump(window);
            chips[2].BringIntoView();
            await Task.Delay(100);
            Pump(window);
            Tap(window, chips[2]);
            Assert.Equal(ContextPickerKind.Skills, shell.Chat.ContextPickerKind);
            Assert.Contains(shell.Chat.ContextOptions, option => option.IsSelected);
            Assert.Equal("Skill: A detailed research skill with a long descriptive name", AutomationProperties.GetName(chips[2]));
        });

    [Fact]
    public Task PlusOpensTheAddSheetWhoseRowsReachEveryKindOfContext() =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            ApplyComposerContext(shell);
            var picks = 0;
            shell.Chat.AttachmentPickRequested += () => picks++;
            await Task.Delay(280);
            Pump(window);

            Tap(window, Required<Button>(view, "ComposerAttachButton"));
            await Task.Delay(320);
            Pump(window);
            Assert.True(shell.Chat.IsAddSheetOpen);
            string Value(string row) => Required<Button>(view, row).GetVisualDescendants().OfType<TextBlock>()
                .Single(text => text.Classes.Contains("sheet-value")).Text!;
            foreach (var name in new[] { "AddFilesButton", "AddAgentButton", "AddProjectButton", "AddSkillsButton", "AddConnectorsButton" })
            {
                var row = Required<Button>(view, name);
                Assert.True(row.IsEffectivelyVisible && row.IsEffectivelyEnabled, name);
                Assert.True(row.Bounds.Height >= 48, $"{name} is {row.Bounds.Height:0.#} dp");
            }
            // Without a camera (the simulator, the web app) there is no photo to take.
            Assert.False(Required<Button>(view, "AddCameraButton").IsEffectivelyVisible);
            Assert.Equal("Coding Lumi", Value("AddAgentButton"));
            Assert.Equal("Lumi", Value("AddProjectButton"));
            Assert.Equal("A detailed research skill with a long descriptive name", Value("AddSkillsButton"));
            Assert.Equal("GitHub", Value("AddConnectorsButton"));

            Tap(window, Required<Button>(view, "AddSkillsButton"));
            await Task.Delay(320);
            Pump(window);
            Assert.False(shell.Chat.IsAddSheetOpen);
            Assert.True(shell.Chat.IsContextPickerOpen);
            var rows = Required<ItemsControl>(view, "ContextPickerList").GetVisualDescendants().OfType<Button>()
                .Where(button => button.Classes.Contains("context-option")).ToList();
            Assert.Equal(2, rows.Count);
            // Skills are a multi-select: a check, without the single choice's selection band.
            Assert.Contains("checked", rows[0].Classes);
            Assert.DoesNotContain("selected", rows[0].Classes);
            Assert.DoesNotContain("checked", rows[1].Classes);
            Tap(window, rows[1]);
            Assert.Contains("checked", rows[1].Classes);
            Assert.Equal("2 skills", shell.Chat.SkillsSummary);
            Assert.True(shell.Chat.IsContextPickerOpen);

            shell.Chat.IsContextPickerOpen = false;
            shell.Chat.OpenAddSheetCommand.Execute(null);
            await Task.Delay(320);
            Pump(window);
            Tap(window, Required<Button>(view, "AddFilesButton"));
            Assert.False(shell.Chat.IsAddSheetOpen);
            Assert.Equal(1, picks);
        });

    [Fact]
    public async Task TheCameraRowUploadsTheTakenPhotoAndKeepsNoCopyOnThePhone()
    {
        await using var desktop = new FakeLumiDesktop();
        desktop.Start();
        var camera = new ScriptedCamera();
        var previousCamera = MobilePlatformServices.PhotoCapture;
        MobilePlatformServices.PhotoCapture = camera;
        try
        {
            await RunUiAsync(360, async (shell, view, window) =>
            {
                await PairAsync(shell, desktop);
                shell.Chat.Reset(Guid.NewGuid(), "Camera");
                shell.IsDrawerOpen = false;
                Pump(window);
                for (var waited = 0; waited < 2000 && shell.IsDrawerMoving; waited += 20)
                {
                    await Task.Delay(20);
                    Pump(window);
                }

                // The camera hands back a full-size JPEG the platform holds until it is let go.
                byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0xFF, 0xD9];
                var shot = Path.Combine(Path.GetTempPath(), $"lumi-camera-{Guid.NewGuid():N}.jpg");
                await File.WriteAllBytesAsync(shot, jpeg);
                var shutter = new TaskCompletionSource<CapturedPhoto?>(TaskCreationOptions.RunContinuationsAsynchronously);
                camera.Next = () => shutter.Task;
                shell.Chat.IsLoading = false;
                shell.Chat.PromptText = "What is this?";
                Assert.True(shell.Chat.SendCommand.CanExecute(null));

                Tap(window, Required<Button>(view, "ComposerAttachButton"));
                await Task.Delay(320);
                Pump(window);
                var row = Required<Button>(view, "AddCameraButton");
                Assert.True(row.IsEffectivelyVisible && row.IsEffectivelyEnabled);
                Assert.True(row.Bounds.Height >= 48, $"The camera row is {row.Bounds.Height:0.#} dp");
                Tap(window, row);
                Assert.False(shell.Chat.IsAddSheetOpen);

                // While the camera is up, Send waits for the photo this draft is taking.
                Assert.False(shell.Chat.SendCommand.CanExecute(null));
                shutter.SetResult(new CapturedPhoto(
                    "IMG_20261207_175238.jpg",
                    jpeg.Length,
                    () => Task.FromResult<Stream>(File.OpenRead(shot)),
                    () => File.Delete(shot)));
                await Eventually(() => shell.Chat.HasAttachments && !shell.Chat.IsPickingAttachment);
                Assert.True(shell.Chat.SendCommand.CanExecute(null));

                // It reaches the PC under the camera's name, byte for byte, as a picked photo would.
                var staged = Assert.Single(shell.Chat.Attachments);
                Assert.Equal("IMG_20261207_175238.jpg", staged.FileName);
                Assert.Equal(desktop.UploadedPath, staged.Path);
                Assert.Equal("IMG_20261207_175238.jpg", desktop.UploadedFileName);
                Assert.Equal(jpeg, desktop.UploadedBytes);
                Assert.False(File.Exists(shot), "The phone keeps no copy once the PC has the photo.");
                Assert.True(string.IsNullOrEmpty(shell.Chat.ErrorText), shell.Chat.ErrorText);

                // Backing out of the camera attaches nothing and says nothing.
                camera.Next = () => Task.FromResult<CapturedPhoto?>(null);
                shell.Chat.TakePhotoCommand.Execute(null);
                await Eventually(() => !shell.Chat.IsPickingAttachment);
                Assert.Single(shell.Chat.Attachments);
                Assert.True(string.IsNullOrEmpty(shell.Chat.ErrorText), shell.Chat.ErrorText);

                // A camera that fails says so instead of taking the app down.
                camera.Next = () => Task.FromException<CapturedPhoto?>(new IOException("The camera closed without saving a photo."));
                shell.Chat.TakePhotoCommand.Execute(null);
                await Eventually(() => !shell.Chat.IsPickingAttachment);
                Assert.Equal(ChatSessionStrings.Get("TakePhotoFailed"), shell.Chat.ErrorText);
                Assert.Single(shell.Chat.Attachments);
                Assert.Equal(3, camera.Requests);

                // My Lumi's + offers the files and the camera, and none of the context its chat cannot carry.
                shell.Chat.ApplyTranscript(new RemoteTranscript
                {
                    ChatId = shell.Chat.ChatId, Revision = 1, IsCompanion = true,
                    Status = new RemoteChatStatus { ChatId = shell.Chat.ChatId }
                });
                shell.Chat.OpenAddSheetCommand.Execute(null);
                await Task.Delay(320);
                Pump(window);
                Assert.True(shell.Chat.IsAddSheetOpen);
                Assert.True(Required<Button>(view, "AddFilesButton").IsEffectivelyVisible);
                Assert.True(Required<Button>(view, "AddCameraButton").IsEffectivelyVisible);
                Assert.False(Required<StackPanel>(view, "AddSheetContextRows").IsEffectivelyVisible);
            });
        }
        finally
        {
            MobilePlatformServices.PhotoCapture = previousCamera;
        }
    }

    [Fact]
    public Task WorkingIndicatorRemainsVisibleAfterPreambleAndWhileReadingEarlierContent() =>
        RunUiAsync(360, (shell, view, window) =>
        {
            var chat = shell.Chat;
            chat.ApplyStatus(new RemoteChatStatus { ChatId = chat.ChatId, IsBusy = true });
            Assert.True(chat.ShowThinking);
            chat.ApplyTranscript(new RemoteTranscript
            {
                ChatId = chat.ChatId, Revision = 1,
                Status = new RemoteChatStatus { ChatId = chat.ChatId, IsBusy = true, StatusText = "Running tools" },
                Turns = [new RemoteTranscriptTurn
                {
                    Id = "running",
                    Items = [new RemoteTranscriptItem { Id = "preamble", Text = "I will check that for you." }]
                }]
            });
            Pump(window);
            Assert.False(chat.ShowThinking);
            Assert.True(chat.IsWorking);
            var indicator = Required<StrataTypingIndicator>(view, "ChatTyping");
            Assert.True(indicator.IsActive);
            Assert.True(indicator.IsEffectivelyVisible);
            Assert.Equal("Running tools", indicator.Label);
            Assert.Empty(Required<ItemsControl>(view, "Transcript").GetVisualDescendants().OfType<StrataTypingIndicator>());

            chat.IsLatestWindow = false;
            var scroller = Required<ScrollViewer>(view, "PART_TranscriptScroll");
            scroller.Offset = new Vector(0, 0);
            Pump(window);
            var bottom = indicator.TranslatePoint(new Point(0, indicator.Bounds.Height), window)!.Value.Y;
            Assert.InRange(bottom, 0, window.ClientSize.Height);
            chat.StatusText = new string('x', 200);
            Pump(window);
            var label = indicator.GetVisualDescendants().OfType<TextBlock>().Single();
            Assert.True(label.TranslatePoint(new Point(label.Bounds.Width, 0), window)!.Value.X <= window.ClientSize.Width);

            chat.ApplyStatus(new RemoteChatStatus { ChatId = chat.ChatId, IsBusy = true, IsStreaming = true });
            Pump(window);
            Assert.Equal("Writing…", indicator.Label);
            chat.ApplyStatus(new RemoteChatStatus { ChatId = chat.ChatId });
            Pump(window);
            Assert.False(indicator.IsEffectivelyVisible);
            return Task.CompletedTask;
        });

    [Fact]
    public Task NativeComposerHeightGrowsShrinksAndCapsWithoutChangingItsDraft() =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            var editor = new NativeComposerEditorHost { Text = "First\nSecond\nThird\nFourth" };
            var composer = Required<StrataChatComposer>(view, "Composer");
            composer.EditorContent = editor;
            Pump(window);
            var initial = composer.Bounds.Height;
            Assert.Equal(48, editor.Height);
            editor.SetContentHeightFromNative(122.5);
            await Task.Delay(280);
            Pump(window);
            Assert.Equal(123, editor.Height);
            Assert.True(composer.Bounds.Height > initial + 50);
            Assert.Equal("First\nSecond\nThird\nFourth", editor.Text);

            editor.SetContentHeightFromNative(1000);
            await Task.Delay(280);
            Pump(window);
            Assert.Equal(176, editor.Height);
            editor.SetContentHeightFromNative(40);
            await Task.Delay(280);
            Pump(window);
            Assert.Equal(48, editor.Height);
            Assert.Equal(initial, composer.Bounds.Height);
        });

    [Fact]
    public Task NativeEditorFitsLargeTextWithoutLosingTheDraftWhenFocusEnds() =>
        RunUiAsync(360, async (_, view, window) =>
        {
            var composer = Required<StrataChatComposer>(view, "Composer");
            var editor = new NativeComposerEditorHost { Text = "Keep\nEvery\nLine" };
            composer.EditorContent = editor;
            editor.SetContentHeightFromNative(120);
            await Task.Delay(280);
            Assert.Equal(120, editor.Height);

            editor.SetInputFocusFromNative(true);
            editor.SetContentHeightFromNative(68.2);
            await Task.Delay(280);
            Pump(window);
            Assert.Equal(69, editor.Height);
            Assert.Equal("Keep\nEvery\nLine", editor.Text);

            editor.Blur();
            Assert.False(editor.IsInputFocused);
            Assert.Equal(69, editor.Height);
            editor.SetContentHeightFromNative(47);
            await Task.Delay(280);
            Assert.Equal(48, editor.Height);
        });

    [Fact]
    public Task SharedComposerExpandsForMultilineTextAndRemainsBounded() =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            var composer = Required<StrataChatComposer>(view, "Composer");
            var input = Required<TextBox>(composer, "PART_Input");
            shell.Chat.PromptText = "One line";
            input.Focus();
            await Task.Delay(280);
            Pump(window);
            var initial = input.Bounds.Height;
            shell.Chat.PromptText = "One\nTwo\nThree\nFour\nFive";
            Pump(window);
            Assert.True(input.Bounds.Height > initial + 32);
            shell.Chat.PromptText = string.Join('\n', Enumerable.Repeat("Long draft", 40));
            Pump(window);
            Assert.InRange(input.Bounds.Height, initial + 32, 176);
            shell.Chat.PromptText = "";
            Pump(window);
            Assert.Equal(initial, input.Bounds.Height);
            var draft = $"Keep every word of a long line {new string('x', 100)}\nEvery\nLine";
            shell.Chat.PromptText = draft;
            Required<Button>(view, "MenuButton").Focus();
            await Task.Delay(280);
            Pump(window);
            Assert.False(composer.IsCompact);
            Assert.True(input.Bounds.Height > 48);
            Assert.Equal(draft, shell.Chat.PromptText);
        });

    [Fact]
    public async Task HeadlessDispatchWaitsForTheWholeAsyncInteraction()
    {
        using var session = HeadlessMobileSession.Start();
        var completed = false;
        await session.Dispatch(async () =>
        {
            await Task.Delay(25);
            completed = true;
        }, CancellationToken.None);
        Assert.True(completed, "The test must not finish before its post-await interaction assertions.");
    }

    [Fact]
    public async Task OnboardingBackReturnsToPcSelectionWithoutLeavingTheApp()
    {
        await using var shell = new MobileShellViewModel(store: new MemoryStore(), post: action => action());
        shell.Connect.Step = ConnectStep.EnterCode;
        Assert.True(shell.CanGoBack);
        shell.GoBackCommand.Execute(null);
        Assert.Equal(ConnectStep.FindPc, shell.Connect.Step);
        Assert.False(shell.CanGoBack);
        Assert.False(shell.IsPaired);
    }

    [Fact]
    public async Task FailedChatRefreshKeepsRowsAndOffersAnHonestRetryState()
    {
        var sink = new PageSink();
        using var list = new ChatListViewModel(sink);
        list.Apply([new RemoteChatGroup
        {
            Label = "Today",
            Chats = [new RemoteChat { Id = Guid.NewGuid(), Title = "Keep my place" }]
        }]);

        await list.RefreshFromServerAsync();

        Assert.NotNull(list.LoadErrorText);
        Assert.Single(list.Groups[0].Chats);
        Assert.False(list.ShowEmptyState);
        Assert.False(list.IsRefreshing);

        sink.Page = new RemoteChatPage();
        await list.RetryLoadCommand.ExecuteAsync(null);

        Assert.Null(list.LoadErrorText);
        Assert.True(list.ShowEmptyState);
        Assert.Equal("Your next idea starts here", list.EmptyTitle);
    }

    [Fact]
    public void ThereAreNoChatsOnlyOnceThePcHasSaidSo()
    {
        using var list = new ChatListViewModel(new PageSink());
        Assert.False(list.ShowEmptyState);
        list.Apply(new RemoteChatPage());
        Assert.True(list.ShowEmptyState);

        // Another PC's chats aren't known until it answers either, also for what follows the rows as they go.
        bool? knownAsTheyWent = null;
        list.Rebuilt += Note;
        list.Clear();
        list.Rebuilt -= Note;
        Assert.False(knownAsTheyWent);
        Assert.False(list.ShowEmptyState);
        list.Apply(new RemoteChatPage());
        Assert.True(list.ShowEmptyState);

        void Note() => knownAsTheyWent = list.HasFirstPage;
    }

    [Fact]
    public async Task SearchAcknowledgesTypingBeforeDebounceAndSeparatesNoResultsFromAnEmptyLibrary()
    {
        var sink = new PageSink
        {
            DeferredPage = new(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        using var list = new ChatListViewModel(sink);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        list.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ChatListViewModel.IsRefreshing) && !list.IsRefreshing)
                completed.TrySetResult();
        };

        list.SearchText = "weekend";
        Assert.True(list.IsRefreshing);
        Assert.Equal("Searching your chats...", list.ResultsLabel);
        Assert.False(list.ShowEmptyState);

        sink.DeferredPage.SetResult(new RemoteChatPage { Query = "weekend" });
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(list.ShowEmptyState);
        Assert.Equal("No chats found", list.EmptyTitle);
        Assert.Equal("0 results", list.ResultsLabel);
        sink.DeferredPage = null;
        sink.Page = new RemoteChatPage();
        list.ClearSearchCommand.Execute(null);
        Assert.False(list.HasSearchQuery);
    }

    [Fact]
    public void SwitchingChatsClearsTransientDetailsButKeepsTheSavedDraft()
    {
        var chat = new MobileChatViewModel(new PageSink(), action => action());
        var first = Guid.NewGuid();
        chat.Reset(first, "First chat");
        chat.PromptText = "My unfinished thought";
        chat.ContextCurrentTokens = 90000;
        chat.ContextTokenLimit = 100000;
        chat.StatusText = "Working on the previous chat";
        chat.IsRunSettingsSheetOpen = true;
        chat.IsPlanOpen = true;

        chat.Reset(Guid.Empty, "New chat");

        Assert.False(chat.HasContextUsage);
        Assert.False(chat.HasOpenSheet);
        Assert.Null(chat.StatusText);

        chat.Reset(first, "First chat");
        Assert.Equal("My unfinished thought", chat.PromptText);
    }

    [Fact]
    public async Task ChatDeletionRequiresConfirmationAndKeepsTheSheetOpenOnFailure()
    {
        await using var desktop = new FakeLumiDesktop
        {
            CommandResultFactory = _ => new RemoteCommandResult { Error = "The PC couldn't delete this chat." }
        };
        desktop.Start();
        await using var shell = new MobileShellViewModel(store: new MemoryStore(), post: action => action());
        await PairAsync(shell, desktop);
        var chat = new ChatListItemViewModel(new RemoteChat { Id = Guid.NewGuid(), Title = "Important chat" });

        shell.OpenChatActionsCommand.Execute(chat);
        shell.DeleteActionChatCommand.Execute(null);
        Assert.Empty(desktop.ReceivedCommands);
        Assert.True(shell.IsConfirmingChatDelete);

        shell.GoBackCommand.Execute(null);
        Assert.False(shell.IsConfirmingChatDelete);
        Assert.True(shell.IsChatActionsOpen);
        Assert.Empty(desktop.ReceivedCommands);

        shell.DeleteActionChatCommand.Execute(null);
        await shell.ConfirmDeleteActionChatCommand.ExecuteAsync(null);

        var command = Assert.Single(desktop.ReceivedCommands);
        Assert.Equal(RemoteProtocol.Actions.DeleteChat, command.Action);
        Assert.Equal(chat.Id, command.GetGuid("chatId"));
        Assert.True(shell.IsChatActionsOpen);
        Assert.True(shell.IsConfirmingChatDelete);
        Assert.Equal("The PC couldn't delete this chat.", shell.ChatActionError);
        Assert.False(shell.IsChatActionBusy);
    }

    [Fact]
    public async Task RenameUsesTheSelectedChatAndUpdatesItsVisibleTitleOnlyAfterSuccess()
    {
        await using var desktop = new FakeLumiDesktop();
        desktop.Start();
        await using var shell = new MobileShellViewModel(store: new MemoryStore(), post: action => action());
        await PairAsync(shell, desktop);
        var chat = new ChatListItemViewModel(new RemoteChat { Id = Guid.NewGuid(), Title = "Old name" });
        shell.Chat.Reset(chat.Id, chat.Title);
        shell.OpenChatActionsCommand.Execute(chat);
        shell.RenameActionChatCommand.Execute(null);

        Assert.Equal("Old name", shell.ChatNameDraft);
        shell.ChatNameDraft = "   ";
        Assert.False(shell.SaveChatNameCommand.CanExecute(null));
        shell.ChatNameDraft = "  Weekend plans  ";
        Assert.Equal("Old name", chat.Title);

        await shell.SaveChatNameCommand.ExecuteAsync(null);

        var command = Assert.Single(desktop.ReceivedCommands);
        Assert.Equal(RemoteProtocol.Actions.RenameChat, command.Action);
        Assert.Equal(chat.Id, command.GetGuid("chatId"));
        Assert.Equal("Weekend plans", command.Get("title"));
        Assert.Equal("Weekend plans", shell.Chat.Title);
        Assert.Equal("Weekend plans", chat.Title);
        Assert.False(shell.IsChatActionsOpen);
    }

    [Fact]
    public async Task DeletingTheOpenChatFromItsDetailsReturnsToTheList()
    {
        var id = Guid.NewGuid();
        await using var desktop = new FakeLumiDesktop();
        desktop.Snapshot.Chats.Groups = [new RemoteChatGroup
        {
            Label = "Today",
            Chats = [new RemoteChat { Id = id, Title = "Old plan" }]
        }];
        desktop.CommandResultFactory = command =>
        {
            if (command?.Action == RemoteProtocol.Actions.DeleteChat)
                desktop.ChatCatalog = [];
            return new RemoteCommandResult { Ok = true };
        };
        desktop.Start();
        await using var shell = new MobileShellViewModel(store: new MemoryStore(), post: action => action());
        await PairAsync(shell, desktop);
        shell.UpdateLayout(393, 852);
        await Eventually(() => shell.ChatList.FindLoadedChat(id) is not null);
        shell.Chat.Reset(id, "Old plan");
        shell.IsDrawerOpen = false;

        shell.DeleteOpenChatCommand.Execute(null);
        await shell.ConfirmDeleteActionChatCommand.ExecuteAsync(null);

        var delete = Assert.Single(desktop.ReceivedCommands, command => command.Action == RemoteProtocol.Actions.DeleteChat);
        Assert.Equal(id, delete.GetGuid("chatId"));
        // The hidden list hears of no deletion, so the chat leaves at once and the list comes back without it.
        Assert.Equal(Guid.Empty, shell.Chat.ChatId);
        Assert.False(shell.IsChatActionsOpen);
        Assert.True(shell.IsDrawerOpen);
        await Eventually(() => shell.ChatList.FindLoadedChat(id) is null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackDoesNotReopenADeletedChatFromSearchHistory(bool throughSettings)
    {
        var original = new RemoteChat { Id = Guid.NewGuid(), Title = "Original conversation" };
        var found = new RemoteChat { Id = Guid.NewGuid(), Title = "Found conversation" };
        await using var desktop = new FakeLumiDesktop
        {
            Transcript = new RemoteTranscript
            {
                ChatId = found.Id,
                Title = found.Title,
                Status = new RemoteChatStatus { ChatId = found.Id }
            }
        };
        desktop.Snapshot.Chats.Groups = [new RemoteChatGroup { Label = "Today", Chats = [original, found] }];
        desktop.CommandResultFactory = command =>
        {
            if (command?.Action == RemoteProtocol.Actions.DeleteChat)
            {
                desktop.Snapshot.Chats.Groups = [new RemoteChatGroup { Label = "Today", Chats = [found] }];
                desktop.ChatCatalog = desktop.Snapshot.Chats.Groups;
            }
            return new RemoteCommandResult { Ok = true };
        };
        desktop.Start();
        await using var shell = new MobileShellViewModel(store: new MemoryStore(), post: action => action());
        await PairAsync(shell, desktop);
        shell.UpdateLayout(393, 852);
        shell.Chat.Reset(original.Id, original.Title);
        shell.IsDrawerOpen = false;
        if (throughSettings)
            shell.SelectPlace(MobilePlace.Settings);
        shell.OpenSearchCommand.Execute(null);
        shell.SearchChatList.OpenChatCommand.Execute(new ChatListItemViewModel(found));
        await shell.RefreshTranscriptAsync();
        shell.GoBackCommand.Execute(null);
        Assert.Equal(MobilePage.Search, shell.Page);

        shell.OpenChatActionsCommand.Execute(new ChatListItemViewModel(original));
        shell.DeleteActionChatCommand.Execute(null);
        await shell.ConfirmDeleteActionChatCommand.ExecuteAsync(null);
        Assert.Equal(found.Id, shell.Chat.ChatId);
        Assert.Equal(MobilePage.Search, shell.Page);

        shell.GoBackCommand.Execute(null);
        if (throughSettings)
        {
            Assert.Equal(MobilePage.Settings, shell.Page);
            Assert.Equal(found.Id, shell.Chat.ChatId);
            shell.GoBackCommand.Execute(null);
        }
        Assert.True(shell.IsDrawerOpen, "Back skips the deleted conversation and returns to the chat list.");
        Assert.Equal(found.Id, shell.Chat.ChatId);
    }

    [Fact]
    public async Task PinningTheOpenChatFlipsItsLabelOnceThePcAgrees()
    {
        var id = Guid.NewGuid();
        var served = new RemoteChat { Id = id, Title = "Weekend plans" };
        await using var desktop = new FakeLumiDesktop();
        desktop.Snapshot.Chats.Groups = [new RemoteChatGroup { Label = "Today", Chats = [served] }];
        desktop.CommandResultFactory = command =>
        {
            if (command?.Action == RemoteProtocol.Actions.PinChat)
                served.IsPinned = command.Get("pinned") == bool.TrueString;
            return new RemoteCommandResult { Ok = true };
        };
        desktop.Start();
        await using var shell = new MobileShellViewModel(store: new MemoryStore(), post: action => action());
        await PairAsync(shell, desktop);
        await Eventually(() => shell.ChatList.FindLoadedChat(id) is not null);
        shell.Chat.Reset(id, "Weekend plans");
        Assert.True(shell.CanPinOpenChat);
        Assert.Equal("Pin chat", shell.OpenChatPinLabel);

        await shell.PinOpenChatCommand.ExecuteAsync(null);

        var pin = Assert.Single(desktop.ReceivedCommands, command => command.Action == RemoteProtocol.Actions.PinChat);
        Assert.Equal(id, pin.GetGuid("chatId"));
        Assert.Equal(bool.TrueString, pin.Get("pinned"));
        Assert.True(shell.ChatList.FindLoadedChat(id)!.IsPinned);
        Assert.Equal("Unpin chat", shell.OpenChatPinLabel);
    }

    private static async Task Eventually(Func<bool> condition)
    {
        for (var waited = 0; !condition(); waited += 10)
        {
            Assert.True(waited < 5000, "The expected state was not reached.");
            await Task.Delay(10);
        }
    }

    [Theory]
    [InlineData(320)]
    [InlineData(412)]
    public Task CompactChatControlsIsExplicitAndOpensTheCompleteDetailsSurface(double width) =>
        RunUiAsync(width, async (shell, view, window) =>
        {
            shell.Chat.ContextCurrentTokens = 90000;
            shell.Chat.ContextTokenLimit = 100000;
            shell.Chat.PlanContent = "# Plan\n\n- One useful next step";
            Pump(window);

            var topBar = Required<Grid>(view, "TopBar");
            Assert.Equal(["MenuButton", "HeaderDetailsButton", "NewChatButton"],
                topBar.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible)
                    .Select(button => button.Name));
            var details = Required<Button>(view, "HeaderDetailsButton");
            // The title pill takes the bar between back and New chat.
            Assert.InRange(details.Bounds.Width, 48, width - 140);
            Assert.True(details.Bounds.Height >= 48);
            Assert.Equal($"Chat details: {shell.Chat.Title}", AutomationProperties.GetName(details));
            Tap(window, details);
            await Task.Delay(320);
            Pump(window);

            Assert.True(shell.Chat.IsRunSettingsSheetOpen);
            Assert.False(shell.CanDragDrawer);
            Assert.True(Required<Button>(view, "PlanButton").IsEffectivelyVisible);
            Assert.True(Required<Button>(view, "GitChangesButton").IsEffectivelyVisible);
            Assert.True(Required<TextBlock>(view, "ContextText").IsEffectivelyVisible);

            shell.GoBackCommand.Execute(null);
            Assert.False(shell.Chat.HasOpenSheet);
        });

    [Fact]
    public Task SettingsActionsDoNotSqueezeTheirDescriptionsAndDisconnectIsReversible() =>
        RunUiAsync(320, async (shell, view, window) =>
        {
            shell.Page = MobilePage.Settings;
            Pump(window);
            var settings = Required<MobileSettingsView>(view, "SettingsPage");
            // A phone lists Settings' pages first; the connection is one of them.
            Assert.False(shell.ShowSettingsDetail);
            Assert.False(Required<ContentControl>(settings, "SettingsDetailIsland").IsVisible);
            await Task.Delay(320);
            Pump(window);
            Tap(window, Required<Button>(settings, "SettingsConnectionRow"));
            await Task.Delay(320);
            Pump(window);
            Assert.Equal(SettingsSection.Connection, shell.SettingsSection);
            var description = settings.GetVisualDescendants().OfType<TextBlock>()
                .Single(text => text.Text == "Bring your chats and library up to date.");
            Assert.True(description.Bounds.Width >= 200, $"Description width: {description.Bounds.Width}");
            var disconnect = Required<Button>(settings, "ForgetButton");
            disconnect.BringIntoView();
            await Task.Delay(320);
            Pump(window);
            Tap(window, disconnect);
            await Task.Delay(320);
            Pump(window);

            Assert.True(shell.IsDisconnectConfirmationOpen);
            Assert.True(shell.IsPaired);
            Assert.True(shell.CanGoBack);
            Assert.False(shell.CanDragDrawer);
            shell.GoBackCommand.Execute(null);
            Assert.False(shell.IsDisconnectConfirmationOpen);
            Assert.True(shell.IsPaired);
        });

    [Theory]
    [InlineData(false, 320)]
    [InlineData(true, 320)]
    [InlineData(true, 900)]
    public async Task BrowserSignInRecoveryIsAvailableOnlyInTheWebApp(bool webApp, double width)
    {
        var previousHost = MobilePlatformServices.HostEnvironment;
        var reloads = 0;
        var signIns = 0;
        MobilePlatformServices.HostEnvironment =
            new ReloadableWebHost(webApp ? () => reloads++ : null, signIn: webApp ? () => signIns++ : null);
        try
        {
            await RunUiAsync(width, async (shell, view, window) =>
            {
                shell.IsConnected = false;
                shell.IsHostReady = false;
                shell.IsGatewaySignInRequired = true;
                shell.ConnectionMessage = "Sign in again. Pairing is kept; copy your draft before reloading.";
                shell.Chat.PromptText = "An unsent draft";
                await Task.Delay(320);
                Pump(window);
                Assert.Equal("Sign-in required", shell.ConnectionStateLabel);
                Assert.False(Required<Control>(view, "ConnectionRetryPulse").IsEffectivelyVisible);
                var recovery = Required<Button>(view, "GatewaySignInButton");
                Assert.Equal(webApp, recovery.IsEffectivelyVisible);
                Assert.Equal(0, signIns);
                if (webApp)
                {
                    Assert.True(recovery.Bounds.Width >= 48 && recovery.Bounds.Height >= 48);
                    Assert.True(recovery.TranslatePoint(
                        new Point(recovery.Bounds.Width, 0), view)!.Value.X <= view.Bounds.Width);
                    Tap(window, recovery);
                    Assert.Equal(1, signIns);
                    Assert.Equal(0, reloads);
                    Assert.True(shell.IsPaired);
                    Assert.Equal("An unsent draft", shell.Chat.PromptText);
                }

                shell.IsGatewaySignInRequired = false;
                shell.IsConnected = true;
                shell.IsHostReady = true;
                Pump(window);
                Assert.False(Required<Control>(view, "ConnectionBanner").IsEffectivelyVisible);
                Assert.False(recovery.IsEffectivelyVisible);

                // Browser sign-in lives on Settings' Connection page.
                shell.Page = MobilePage.Settings;
                shell.OpenSettingsSectionCommand.Execute("Connection");
                Pump(window);
                Assert.Equal(webApp, shell.CanReloadWebApp);
                Assert.Equal(webApp, shell.ReloadWebAppCommand.CanExecute(null));
                Assert.Equal(webApp, Required<Control>(view, "ReloadWebAppSetting").IsEffectivelyVisible);
                if (webApp)
                {
                    var button = Required<Button>(view, "ReloadWebAppButton");
                    button.BringIntoView();
                    await Task.Delay(320);
                    Pump(window);
                    Tap(window, button);
                    Assert.Equal(1, reloads);
                    Assert.True(shell.IsPaired);
                }
            });
        }
        finally
        {
            MobilePlatformServices.HostEnvironment = previousHost;
        }
    }

    [Theory]
    [InlineData(false, 320)]
    [InlineData(true, 320)]
    [InlineData(true, 900)]
    public async Task BrowserUpdateBannerKeepsDraftsAndOffersSafeApplyAndRetryOnEveryPage(bool webApp, double width)
    {
        var previousHost = MobilePlatformServices.HostEnvironment;
        var applies = 0;
        var checks = 0;
        MobilePlatformServices.HostEnvironment = new ReloadableWebHost(
            reload: null,
            apply: webApp ? () => applies++ : null,
            check: webApp ? () => checks++ : null);
        try
        {
            await RunUiAsync(width, async (shell, view, window) =>
            {
                shell.WebAppUpdateState = WebAppUpdateState.Ready;
                shell.Chat.PromptText = "Keep this draft while updating";
                foreach (var (page, name) in new[]
                         {
                             (MobilePage.Chat, "ChatUpdateBanner"),
                             (MobilePage.Library, "LibraryUpdateBanner"),
                             (MobilePage.Settings, "SettingsUpdateBanner"),
                             (MobilePage.Search, "SearchUpdateBanner")
                         })
                {
                    shell.Page = page;
                    await Task.Delay(260);
                    // Hit testing reads the rendered scene, so the page is drawn before it is tapped.
                    PumpFrame(window);
                    var banner = Required<WebAppUpdateBannerView>(view, name);
                    Assert.Equal(webApp, banner.IsEffectivelyVisible);
                    if (!webApp)
                        continue;
                    var apply = Required<Button>(banner, "ApplyWebAppUpdateButton");
                    Assert.True(apply.IsEffectivelyEnabled);
                    Assert.Equal("Keep this draft while updating", shell.Chat.PromptText);

                    Assert.Contains(banner.GetVisualDescendants().OfType<TextBlock>(),
                        text => text.Text == "Update ready");
                    Assert.True(apply.Bounds.Width >= 48 && apply.Bounds.Height >= 48);
                    Assert.True(banner.TranslatePoint(
                        new Point(banner.Bounds.Width, 0), view)!.Value.X <= view.Bounds.Width);

                    Tap(window, apply);
                    Pump(window);
                    Assert.Equal(0, applies);
                    Assert.Equal("Keep this draft while updating", shell.Chat.PromptText);
                    var cancel = Required<Button>(banner, "CancelWebAppUpdateButton");
                    Assert.True(cancel.IsEffectivelyVisible);
                    Tap(window, cancel);
                    Pump(window);
                    Assert.True(apply.IsEffectivelyVisible);
                    Assert.Equal("Keep this draft while updating", shell.Chat.PromptText);

                    shell.WebAppUpdateState = WebAppUpdateState.Failed;
                    await Task.Delay(80);
                    Pump(window);
                    Tap(window, Required<Button>(banner, "CheckWebAppUpdateButton"));
                    shell.WebAppUpdateState = WebAppUpdateState.Ready;
                }
                Assert.Equal(webApp ? 4 : 0, checks);
                shell.Page = MobilePage.Chat;
                shell.Chat.PromptText = "";
                await Task.Delay(260);
                Pump(window);
                Assert.Equal(webApp, shell.CanApplyWebAppUpdate);
                Assert.Equal(webApp, shell.ApplyWebAppUpdateCommand.CanExecute(null));
                if (webApp)
                    Tap(window, Required<Button>(
                        Required<WebAppUpdateBannerView>(view, "ChatUpdateBanner"), "ApplyWebAppUpdateButton"));
                Assert.Equal(webApp ? 1 : 0, applies);
                Assert.True(shell.IsPaired);
                shell.WebAppUpdateState = WebAppUpdateState.Current;
                Pump(window);
                Assert.False(Required<WebAppUpdateBannerView>(view, "ChatUpdateBanner").IsEffectivelyVisible);
            });
        }
        finally
        {
            MobilePlatformServices.HostEnvironment = previousHost;
        }
    }

    [Fact]
    public async Task BrowserManualUpdateRequiresConfirmationAndKeepsWorkIfActivationFails()
    {
        var previousHost = MobilePlatformServices.HostEnvironment;
        var applies = 0;
        MobilePlatformServices.HostEnvironment = new ReloadableWebHost(null, () => applies++, () => { });
        try
        {
            await RunUiAsync(320, async (shell, view, window) =>
            {
                var originalChat = shell.Chat.ChatId;
                shell.Chat.PromptText = "Keep my other chat's draft";
                shell.Chat.Reset(Guid.NewGuid(), "Another chat");
                shell.WebAppUpdateState = WebAppUpdateState.Ready;
                await Task.Delay(260);
                Pump(window);
                var banner = Required<WebAppUpdateBannerView>(view, "ChatUpdateBanner");
                Tap(window, Required<Button>(banner, "ApplyWebAppUpdateButton"));
                Assert.True(shell.IsWebAppUpdateConfirmationOpen);
                Assert.False(shell.CanApplyWebAppUpdate);
                Assert.Equal(0, applies);

                var confirm = Required<Button>(banner, "ConfirmWebAppUpdateButton");
                shell.BeginPendingRemoteAction();
                Assert.False(confirm.IsEffectivelyEnabled);
                shell.EndPendingRemoteAction();
                Assert.True(confirm.IsEffectivelyEnabled);
                shell.Chat.IsUploading = true;
                Assert.False(confirm.IsEffectivelyEnabled);
                shell.Chat.IsUploading = false;
                shell.Chat.IsPickingAttachment = true;
                Assert.False(confirm.IsEffectivelyEnabled);
                shell.Chat.IsPickingAttachment = false;
                Tap(window, confirm);
                Assert.Equal(1, applies);
                Assert.True(shell.CanApplyWebAppUpdate);
                Assert.False(Required<Panel>(view, "Root").IsEffectivelyEnabled);

                shell.BeginPendingRemoteAction();
                Assert.False(shell.CanApplyWebAppUpdate);
                shell.EndPendingRemoteAction();
                Assert.True(shell.CanApplyWebAppUpdate);

                shell.WebAppUpdateState = WebAppUpdateState.Applying;
                shell.WebAppUpdateState = WebAppUpdateState.Failed;
                Assert.True(Required<Panel>(view, "Root").IsEffectivelyEnabled);
                Assert.False(shell.IsWebAppUpdateRequested);
                Assert.False(shell.IsWebAppUpdateConfirmationOpen);
                Assert.False(shell.CanApplyWebAppUpdate);
                shell.Chat.Reset(originalChat, "Original chat");
                Assert.Equal("Keep my other chat's draft", shell.Chat.PromptText);

                shell.WebAppUpdateState = WebAppUpdateState.Ready;
                PumpFrame(window);
                var retryApply = Required<Button>(banner, "ApplyWebAppUpdateButton");
                Assert.True(shell.ApplyWebAppUpdateCommand.CanExecute(null));
                Assert.True(retryApply.IsEffectivelyEnabled);
                Assert.True(retryApply.IsEffectivelyVisible);
                Tap(window, retryApply);
                shell.GoBackCommand.Execute(null);
                PumpFrame(window);
                Assert.False(shell.IsWebAppUpdateConfirmationOpen);
                Assert.False(shell.CanApplyWebAppUpdate);
                Assert.Equal("Keep my other chat's draft", shell.Chat.PromptText);
                Assert.Equal(1, applies);

                Tap(window, Required<Button>(banner, "ApplyWebAppUpdateButton"));
                shell.Page = MobilePage.Settings;
                Assert.False(shell.IsWebAppUpdateConfirmationOpen);
            });
        }
        finally
        {
            MobilePlatformServices.HostEnvironment = previousHost;
        }
    }

    [Fact]
    public async Task BrowserUpdateSafetyTracksInactiveDraftsAttachmentsPickersSheetsEditorsAndLifecycle()
    {
        var previousHost = MobilePlatformServices.HostEnvironment;
        MobilePlatformServices.HostEnvironment = new ReloadableWebHost(null, () => { }, () => { });
        try
        {
            await RunUiAsync(320, async (shell, _, _) =>
            {
                var safetySignals = 0;
                shell.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(shell.CanApplyWebAppUpdate))
                        safetySignals++;
                };
                Assert.True(shell.CanApplyWebAppUpdate);
                var original = shell.Chat.ChatId;
                shell.Chat.PromptText = "Keep my other chat's draft";
                Assert.False(shell.CanApplyWebAppUpdate);
                Assert.Equal(0, safetySignals); // No update is waiting for a safe moment yet.
                shell.WebAppUpdateState = WebAppUpdateState.Ready;
                Assert.NotEqual(0, safetySignals);
                Assert.True(shell.ApplyWebAppUpdateCommand.CanExecute(null));
                shell.Chat.Reset(Guid.NewGuid(), "Another chat");
                Assert.False(shell.CanApplyWebAppUpdate);
                shell.Chat.Reset(original, "Original");
                shell.Chat.PromptText = "";
                Assert.True(shell.CanApplyWebAppUpdate);

                shell.Chat.Attachments.Add(new PendingAttachment("notes.txt", @"C:\uploads\notes.txt"));
                Assert.False(shell.CanApplyWebAppUpdate);
                shell.Chat.Attachments.Clear();
                Assert.True(shell.CanApplyWebAppUpdate);
                shell.Chat.IsPickingAttachment = true;
                Assert.False(shell.CanApplyWebAppUpdate);
                Assert.False(shell.ApplyWebAppUpdateCommand.CanExecute(null));
                shell.Chat.IsPickingAttachment = false;
                shell.Chat.IsUploading = true;
                Assert.False(shell.CanApplyWebAppUpdate);
                Assert.False(shell.ApplyWebAppUpdateCommand.CanExecute(null));
                shell.Chat.IsUploading = false;
                shell.Chat.IsModelSheetOpen = true;
                Assert.False(shell.CanApplyWebAppUpdate);
                shell.Chat.IsModelSheetOpen = false;
                shell.IsProjectPickerOpen = true;
                Assert.False(shell.CanApplyWebAppUpdate);
                shell.IsProjectPickerOpen = false;
                shell.IsChatActionBusy = true;
                Assert.False(shell.CanApplyWebAppUpdate);
                Assert.False(shell.ApplyWebAppUpdateCommand.CanExecute(null));
                shell.IsChatActionBusy = false;

                shell.Library.BeginCreateCommand.Execute(null);
                Assert.True(shell.Library.IsEditing);
                Assert.False(shell.CanApplyWebAppUpdate);
                shell.Library.EditName = "Unsaved project";
                Assert.True(shell.ApplyWebAppUpdateCommand.CanExecute(null));
                shell.Library.CancelEditCommand.Execute(null);
                Assert.False(shell.CanApplyWebAppUpdate);
                shell.Library.DiscardChangesCommand.Execute(null);
                await Task.Delay(300);
                Assert.True(shell.CanApplyWebAppUpdate);

                shell.IsKeyboardOpen = true;
                Assert.False(shell.CanApplyWebAppUpdate);
                shell.IsKeyboardOpen = false;
                shell.Chat.IsBusy = true;
                shell.Chat.IsSessionActive = true;
                Assert.True(shell.CanApplyWebAppUpdate, "Desktop work continues independently of the phone runtime.");
                await shell.NotifyApplicationDeactivatedAsync();
                Assert.False(shell.CanApplyWebAppUpdate);
                Assert.False(shell.ApplyWebAppUpdateCommand.CanExecute(null));
                await shell.NotifyApplicationActivatedAsync();
                Assert.True(shell.CanApplyWebAppUpdate);
                Assert.True(safetySignals >= 12);
            });
        }
        finally
        {
            MobilePlatformServices.HostEnvironment = previousHost;
        }
    }

    [Fact]
    public async Task BrowserUpdatesKeepUnsubmittedQuestionInputAfterTheKeyboardCloses()
    {
        var previousHost = MobilePlatformServices.HostEnvironment;
        MobilePlatformServices.HostEnvironment = new ReloadableWebHost(null, () => { }, () => { });
        try
        {
            await RunUiAsync(360, async (shell, view, window) =>
            {
                var transcript = new RemoteTranscript
                {
                    ChatId = shell.Chat.ChatId, Revision = 1,
                    TotalRawMessageCount = 1, WindowEndMessageIndex = 1,
                    Turns = [new RemoteTranscriptTurn
                    {
                        Id = "question-turn",
                        Items = [new RemoteTranscriptItem
                        {
                            Id = "question-row", Kind = RemoteProtocol.ItemKinds.Question,
                            Question = new RemoteQuestion
                            {
                                QuestionId = "question-id", Text = "Which direction should we take?",
                                Options = ["First", "Second"], AllowFreeText = true, AllowMultiSelect = true
                            }
                        }]
                    }]
                };
                shell.Chat.ApplyTranscript(transcript);
                Pump(window);
                var card = view.GetVisualDescendants().OfType<StrataQuestionCard>().Single();
                var input = Required<TextBox>(card, "PART_FreeTextBox");
                shell.WebAppUpdateState = WebAppUpdateState.Ready;
                Assert.True(shell.CanApplyWebAppUpdate);
                bool? signaledSafety = null;
                shell.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(shell.CanApplyWebAppUpdate))
                        signaledSafety = shell.CanApplyWebAppUpdate;
                };
                input.Text = "Keep this unsent answer";
                shell.IsKeyboardOpen = false;
                Pump(window);
                Assert.False(shell.CanApplyWebAppUpdate);
                Assert.False(signaledSafety);
                signaledSafety = null;
                input.Text = "";
                Pump(window);
                Assert.True(shell.CanApplyWebAppUpdate);
                Assert.True(signaledSafety);
                await Task.Delay(80);
                Pump(window);
                var option = card.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.Classes.Contains("question-option") && (string?)button.Tag == "First");
                signaledSafety = null;
                Tap(window, option);
                Assert.False(shell.CanApplyWebAppUpdate);
                Assert.False(signaledSafety);
                signaledSafety = null;
                Tap(window, option);
                Assert.True(shell.CanApplyWebAppUpdate);
                Assert.True(signaledSafety);

                input.Text = "Unsubmitted when the desktop stopped the question";
                Pump(window);
                var presence = view.GetVisualDescendants().OfType<StrataPresence>().Single();
                Assert.Equal(PresenceState.Attention, presence.State);
                Assert.False(shell.CanApplyWebAppUpdate);
                signaledSafety = null;
                transcript.Turns[0].Items[0].Status = "Expired";
                transcript.Revision++;
                shell.Chat.ApplyTranscript(transcript);
                Pump(window);
                Assert.True(card.IsExpired);
                Assert.False(card.IsAnswered);
                Assert.False(input.IsEnabled);
                Assert.False(Required<Button>(card, "PART_FreeTextSubmit").IsEnabled);
                Assert.All(card.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("question-option")),
                    button => Assert.False(button.IsEnabled));
                Assert.NotEqual(PresenceState.Attention, presence.State);
                Assert.True(shell.CanApplyWebAppUpdate);
                Assert.True(signaledSafety);
            });
        }
        finally
        {
            MobilePlatformServices.HostEnvironment = previousHost;
        }
    }

    [Theory]
    [InlineData("desktop")]
    [InlineData("option")]
    [InlineData("multiple")]
    [InlineData("free-text")]
    public Task QuestionAnswerReceiptSurvivesRecreatingThePhoneView(string answerKind) =>
        RunUiAsync(390, async (shell, view, window) =>
        {
            var expected = answerKind switch
            {
                "multiple" => "First, Second",
                "free-text" => "My own answer",
                _ => "Second"
            };
            var question = new RemoteQuestion
            {
                QuestionId = "receipt-question", Text = "Which option?",
                Options = ["First", "Second"],
                AllowFreeText = answerKind == "free-text",
                AllowMultiSelect = answerKind == "multiple"
            };
            var transcript = new RemoteTranscript
            {
                ChatId = shell.Chat.ChatId, Revision = 1,
                TotalRawMessageCount = 1, WindowEndMessageIndex = 1,
                Turns = [new RemoteTranscriptTurn
                {
                    Id = "receipt-turn",
                    Items = [new RemoteTranscriptItem
                    {
                        Id = "receipt-row", Kind = RemoteProtocol.ItemKinds.Question,
                        Question = question
                    }]
                }]
            };
            shell.Chat.ApplyTranscript(transcript);
            Pump(window);
            var card = view.GetVisualDescendants().OfType<StrataQuestionCard>().Single();
            var item = Assert.IsType<QuestionItemViewModel>(card.DataContext);
            if (answerKind != "desktop")
            {
                await Task.Delay(80);
                Pump(window);
                Button Option(string label) => card.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.Classes.Contains("question-option") && (string?)button.Tag == label);
                if (answerKind == "free-text")
                {
                    var input = Required<TextBox>(card, "PART_FreeTextBox");
                    input.Focus();
                    window.KeyTextInput(expected);
                    Pump(window);
                    Assert.Equal(expected, input.Text);
                    Tap(window, Required<Button>(card, "PART_FreeTextSubmit"));
                }
                else
                {
                    if (answerKind == "multiple")
                        Tap(window, Option("First"));
                    Tap(window, Option("Second"));
                    if (answerKind == "multiple")
                        Tap(window, Required<Button>(card, "PART_MultiSubmit"));
                }
            }
            else
            {
                question.IsAnswered = true;
                question.Answer = $"User answered: {expected}";
                transcript.Revision = 2;
                shell.Chat.ApplyTranscript(transcript);
                Pump(window);
            }

            Assert.True(item.IsAnswered);
            if (answerKind == "desktop")
            {
                var rows = card.GetVisualDescendants().OfType<Button>()
                    .Where(b => b.Classes.Contains("question-option")).ToList();
                Assert.Equal(question.Options, rows.Select(b => (string)b.Tag!));
                Assert.Equal(expected, Assert.Single(rows, b => b.Classes.Contains("selected")).Tag);
            }
            Assert.Equal(expected, item.Answer);
            Assert.True(Required<DockPanel>(card, "PART_AnsweredRow").IsEffectivelyVisible);
            Assert.Equal(expected, Required<TextBlock>(card, "PART_AnswerText").Text);

            window.Content = null;
            Pump(window);
            var recreated = new MobileShellView { DataContext = shell };
            window.Content = recreated;
            Pump(window);
            var restored = recreated.GetVisualDescendants().OfType<StrataQuestionCard>().Single();
            Assert.True(restored.IsAnswered);
            Assert.Equal(expected, Required<TextBlock>(restored, "PART_AnswerText").Text);
            Assert.True(Required<DockPanel>(restored, "PART_AnsweredRow").IsEffectivelyVisible);
            Assert.False(Required<StackPanel>(restored, "PART_Body").IsEffectivelyVisible);
        });

    [Fact]
    public Task RequestsShownBeforeTheDesktopConfirmsTheChatAreAnsweredOnlyOnceItDoes() =>
        RunUiAsync(390, async (shell, view, window) =>
        {
            RemoteTranscriptItem Question(string id, bool answered) => new()
            {
                Id = $"{id}-row", Kind = RemoteProtocol.ItemKinds.Question,
                Question = new RemoteQuestion
                {
                    QuestionId = id, Text = "Which option?", Options = ["First", "Second"],
                    IsAnswered = answered, Answer = answered ? "First" : null
                }
            };
            shell.Chat.ApplyTranscript(new RemoteTranscript
            {
                ChatId = shell.Chat.ChatId, Revision = 1,
                TotalRawMessageCount = 1, WindowEndMessageIndex = 1,
                Turns = [new RemoteTranscriptTurn
                {
                    Id = "requests-turn",
                    Items =
                    [
                        Question("answered", answered: true),
                        Question("open", answered: false),
                        new RemoteTranscriptItem
                        {
                            Id = "input", Kind = RemoteProtocol.ItemKinds.Input,
                            InputRequest = new() { Kind = "form", Status = "Waiting",
                                Definition = """{"id":"form","title":"Form","fields":[{"id":"name","label":"Name"}]}""" }
                        }
                    ]
                }]
            });
            // As an open shows the read made while the chat's subscription is on its way.
            shell.Chat.IsConfirmingTranscript = true;
            Pump(window);
            await Task.Delay(80);
            Pump(window);
            var cards = view.GetVisualDescendants().OfType<StrataQuestionCard>().ToArray();
            var answered = cards.Single(card => card.DataContext is QuestionItemViewModel { QuestionId: "answered" });
            var open = cards.Single(card => card.DataContext is QuestionItemViewModel { QuestionId: "open" });
            var item = Assert.IsType<QuestionItemViewModel>(open.DataContext);
            var form = view.GetVisualDescendants().OfType<StrataInteractiveBlock>().Single();
            Button Option(string label) => open.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Classes.Contains("question-option") && (string?)button.Tag == label);

            Assert.True(answered.IsEnabled);
            Assert.False(open.IsEnabled);
            Assert.False(form.CanSubmit);
            var second = Option("Second");
            var point = second.TranslatePoint(new Point(second.Bounds.Width / 2, second.Bounds.Height / 2), window);
            Assert.NotNull(point);
            // The tap lands on the option itself, which is disabled rather than covered.
            var hit = Assert.IsAssignableFrom<Visual>(window.InputHitTest(point.Value, enabledElementsOnly: false));
            Assert.True(ReferenceEquals(hit, second) || hit.GetVisualAncestors().Contains(second));
            window.MouseDown(point.Value, MouseButton.Left);
            window.MouseUp(point.Value, MouseButton.Left);
            Pump(window);
            Assert.False(item.IsAnswered);

            shell.Chat.IsConfirmingTranscript = false;
            Pump(window);
            Assert.True(open.IsEnabled);
            Assert.True(form.CanSubmit);
            Tap(window, Option("Second"));
            Assert.True(item.IsAnswered);
            Assert.Equal("Second", item.Answer);
        });

    [Fact]
    public async Task BrowserUpdatesWaitForInFlightRemoteActions()
    {
        await using var desktop = new FakeLumiDesktop();
        desktop.Start();
        var previousHost = MobilePlatformServices.HostEnvironment;
        MobilePlatformServices.HostEnvironment =
            new ReloadableWebHost(null, () => { }, () => { }, desktop.BaseUrl);
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        desktop.CommandResultFactory = _ =>
        {
            started.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("The action test did not release its response.");
            return new RemoteCommandResult { Ok = true };
        };
        try
        {
            await RunUiAsync(360, async (shell, _, window) =>
            {
                await PairAsync(shell, desktop);
                Assert.True(shell.CanApplyWebAppUpdate);
                var action = shell.SendCommandAsync(new RemoteCommand(RemoteProtocol.Actions.AnswerQuestion)
                    .With("questionId", "fixture-question").With("answer", "First"));
                await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.False(shell.CanApplyWebAppUpdate);
                release.Set();
                Assert.True((await action).Ok);
                Pump(window);
                Assert.True(shell.CanApplyWebAppUpdate);
            });
        }
        finally
        {
            release.Set();
            MobilePlatformServices.HostEnvironment = previousHost;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BrowserNavigationWaitsForThePreviewDownloadAndItsOpener(bool openerFails)
    {
        var chatId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        await using var desktop = new FakeLumiDesktop
        {
            ProducedFileBytes = "A complete produced file."u8.ToArray(),
            FileBodyStarted = new(TaskCreationOptions.RunContinuationsAsynchronously),
            ReleaseFileBody = new(TaskCreationOptions.RunContinuationsAsynchronously),
            Snapshot = new RemoteSnapshot { ActiveChatId = chatId },
            Transcript = new RemoteTranscript
            {
                ChatId = chatId, Revision = 1, TotalRawMessageCount = 1, WindowEndMessageIndex = 1,
                Turns = [new RemoteTranscriptTurn
                {
                    Id = "file-turn",
                    Items = [new RemoteTranscriptItem
                    {
                        Id = "file-row", Kind = RemoteProtocol.ItemKinds.File,
                        Attachments = [new RemoteAttachment
                        {
                            MessageId = messageId, FileName = "review-file.txt", Extension = "txt"
                        }]
                    }]
                }]
            }
        };
        desktop.Start();
        var previousHost = MobilePlatformServices.HostEnvironment;
        var previousOpener = MobilePlatformServices.ProducedFileOpener;
        var opener = new DeferredProducedFileOpener();
        MobilePlatformServices.HostEnvironment = new ReloadableWebHost(
            () => { }, () => { }, () => { }, desktop.BaseUrl);
        MobilePlatformServices.ProducedFileOpener = opener;
        try
        {
            await RunUiAsync(360, async (shell, view, window) =>
            {
                await PairAsync(shell, desktop);
                await desktop.SubscriberConnected.WaitAsync(TimeSpan.FromSeconds(2));
                shell.Chat.Reset(chatId, "File fixture");
                shell.Chat.ApplyTranscript(desktop.Transcript);
                // A newly paired phone opens on its chat list; reading the chat steps the list aside, and
                // the transcript realizes once the list has finished sliding away.
                shell.IsDrawerOpen = false;
                Pump(window);
                for (var waited = 0; waited < 2000 && shell.IsDrawerMoving; waited += 20)
                {
                    await Task.Delay(20);
                    Pump(window);
                }
                Pump(window);
                var file = view.GetVisualDescendants().OfType<StrataFileAttachment>()
                    .Single(card => card.Classes.Contains("transcript-file"));
                try
                {
                    // An update also waits for the PC to answer which chat was opened.
                    for (var waited = 0; waited < 2000 && !shell.CanApplyWebAppUpdate; waited += 20)
                    {
                        await Task.Delay(20);
                        Pump(window);
                    }
                    Assert.True(shell.CanApplyWebAppUpdate);
                    // The chip opens the file's preview, which fetches the file at once.
                    file.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(
                        StrataFileAttachment.OpenRequestedEvent));
                    var preview = Assert.IsType<FilePreviewViewModel>(shell.Chat.FilePreview);
                    Assert.True(shell.IsFilePreviewCoveringChat);
                    await desktop.FileBodyStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
                    shell.WebAppUpdateState = WebAppUpdateState.Ready;
                    Assert.False(shell.CanApplyWebAppUpdate);
                    Assert.True(shell.ReloadWebAppCommand.CanExecute(null));
                    Assert.True(preview.ShowLoading);

                    desktop.ReleaseFileBody.TrySetResult();
                    for (var waited = 0; waited < 2000 && !preview.ShowText; waited += 20)
                    {
                        await Task.Delay(20);
                        Pump(window);
                    }
                    Assert.Equal("A complete produced file.", preview.Text);
                    Assert.False(shell.CanApplyWebAppUpdate, "an open preview holds the reload too");

                    // Open with hands the copy the preview already has to another app.
                    var open = Required<Button>(view, "PreviewOpenButton");
                    Pump(window);
                    open.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    await opener.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
                    Assert.Equal(preview.LocalPath, opener.Path);
                    Assert.Equal(desktop.ProducedFileBytes, await File.ReadAllBytesAsync(opener.Path!));
                    Assert.True(preview.IsActionRunning);

                    if (openerFails)
                        opener.Result.TrySetException(new IOException("The fixture opener failed."));
                    else
                        opener.Result.TrySetResult(true);
                    for (var waited = 0; waited < 2000 && preview.IsActionRunning; waited += 20)
                    {
                        await Task.Delay(20);
                        Pump(window);
                    }
                    Assert.False(preview.IsActionRunning);
                    Assert.Equal(openerFails ? "That file could not be opened." : null, preview.ActionMessage);
                    Assert.True(File.Exists(opener.Path), "the preview still shows its file");
                    Assert.False(shell.CanApplyWebAppUpdate);

                    // Closing the preview gives its copy back and lets the web app update.
                    var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    shell.PropertyChanged += (_, e) =>
                    {
                        if (e.PropertyName == nameof(shell.CanApplyWebAppUpdate) && shell.CanApplyWebAppUpdate)
                            finished.TrySetResult();
                    };
                    shell.GoBackCommand.Execute(null);
                    Assert.False(shell.Chat.IsFilePreviewOpen);
                    await finished.Task.WaitAsync(TimeSpan.FromSeconds(2));
                    Assert.True(shell.CanApplyWebAppUpdate);
                    for (var waited = 0; waited < 2000 && File.Exists(opener.Path); waited += 20)
                    {
                        await Task.Delay(20);
                        Pump(window);
                    }
                    Assert.False(File.Exists(opener.Path));
                    Assert.Null(shell.Chat.ErrorText);
                }
                finally
                {
                    desktop.ReleaseFileBody.TrySetResult();
                    opener.Result.TrySetResult(true);
                }
            });
        }
        finally
        {
            desktop.ReleaseFileBody.TrySetResult();
            opener.Result.TrySetResult(true);
            MobilePlatformServices.HostEnvironment = previousHost;
            MobilePlatformServices.ProducedFileOpener = previousOpener;
        }
    }

    [Fact]
    public Task PairingErrorsStayBesideTheCodeAndAboveTheKeyboard() =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            shell.IsPaired = false;
            shell.Connect.Step = ConnectStep.EnterCode;
            shell.Connect.TargetHostName = "Preview PC";
            view.ApplyPlatformInsets(new Thickness(0, 24, 0, 20), keyboardInset: 300);
            shell.Connect.StatusText = "Pairing...";
            shell.Connect.ErrorText = "That code isn't correct. Please try again.";
            Pump(window);
            await Task.Delay(320);
            Pump(window);

            var error = Required<Border>(view, "PairingError");
            var bottom = error.TranslatePoint(new Point(0, error.Bounds.Height), window)!.Value.Y;
            var viewport = error.GetVisualAncestors().OfType<ScrollViewer>().First();
            var viewportBottom = viewport.TranslatePoint(new Point(0, viewport.Bounds.Height), window)!.Value.Y;
            Assert.True(error.IsEffectivelyVisible);
            Assert.True(viewportBottom <= window.ClientSize.Height - shell.SafeAreaBottom.Bottom + 1);
            Assert.True(bottom <= viewportBottom + 1,
                $"Pairing error bottom {bottom}, viewport bottom {viewportBottom}; "
                + $"client {window.ClientSize}, view {view.Bounds}, inset {shell.SafeAreaBottom}.");
            var retry = Required<Button>(view, "PairButton");
            Assert.True(retry.TranslatePoint(new Point(0, retry.Bounds.Height), window)!.Value.Y <= viewportBottom + 1);
            Assert.Null(shell.Connect.StatusText);
            Assert.False(shell.Connect.IsBusy);
        });

    [Fact]
    public Task FreshInputPaneGeometryAfterActivationRestoresKeyboardLayout() =>
        RunUiAsync(360, (shell, view, window) =>
        {
            view.ApplyPlatformInsets(new Thickness(0, 24, 0, 20));
            view.ApplyInputPaneGeometry(InputPaneState.Open, new Rect(0, 500, 360, 280));
            Assert.True(shell.IsKeyboardOpen);
            view.NotifyApplicationDeactivated();
            Assert.False(shell.IsKeyboardOpen);
            Assert.Equal(20, shell.SafeAreaBottom.Bottom);

            view.ApplyInputPaneGeometry(InputPaneState.Open, new Rect(0, 500, 360, 280));
            Assert.False(shell.IsKeyboardOpen);
            view.NotifyApplicationActivated();
            Assert.False(shell.IsKeyboardOpen);
            view.ApplyInputPaneGeometry(InputPaneState.Open, new Rect(0, 500, 360, 280));
            Assert.True(shell.IsKeyboardOpen);
            Assert.False(shell.IsWelcomeVisible);
            Assert.Equal(window.ClientSize.Height - 500, shell.SafeAreaBottom.Bottom);

            view.ApplyInputPaneGeometry(InputPaneState.Closed, default);
            Assert.False(shell.IsKeyboardOpen);
            Assert.Equal(20, shell.SafeAreaBottom.Bottom);
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData(360, false)]
    [InlineData(884, true)]
    public Task BackToMessage_TouchLandsTheCurrentPromptWithoutRepinning(double width, bool companion) =>
        RunUiAsync(width, (shell, view, window) =>
        {
            shell.Chat.ApplyTranscript(new RemoteTranscript
            {
                ChatId = shell.Chat.ChatId, IsCompanion = companion, IsLatestWindow = true,
                Turns = [new RemoteTranscriptTurn
                {
                    Id = "earlier",
                    Items = [new() { Id = "previous", Kind = RemoteProtocol.ItemKinds.User, Text = "First question" },
                             new() { Id = "short", Kind = RemoteProtocol.ItemKinds.Assistant, Text = "Earlier answer" }]
                }, new RemoteTranscriptTurn
                {
                    Id = "current",
                    Items = [new() { Id = "prompt", Kind = RemoteProtocol.ItemKinds.User, Text = "Tell me more" },
                             new() { Id = "long", Kind = RemoteProtocol.ItemKinds.Assistant,
                                 Text = string.Join("\n\n", Enumerable.Repeat("A paragraph of the long reply.", 65)) }]
                }]
            });
            var chat = Required<StrataChatShell>(view, "ChatShell");
            var scroll = chat.TranscriptScrollViewer!;
            var button = Required<Button>(view, "BackToMessageButton");
            var frost = Required<Panel>(view, "TopEdgeMaterial");
            chat.JumpToLatest();
            PumpFrame(window);
            Assert.False(button.IsVisible);
            var restingFrost = frost.Bounds.Height;
            var readingLine = chat.ReadingLineInset;

            var center = scroll.TranslatePoint(new Rect(scroll.Bounds.Size).Center, window)!.Value;
            Touch(window, [center, center + new Vector(0, 40), center + new Vector(0, 110)]);
            PumpFrame(window);
            Assert.True(button.IsEffectivelyVisible);
            Assert.True(button.Bounds.Height >= 48);
            Assert.Equal(readingLine, chat.ReadingLineInset);
            Assert.True(frost.Bounds.Height >= button.Bounds.Bottom);
            var point = AssertReaches(window, button, new Rect(button.Bounds.Size).Center);
            // A drag isn't a tap. A tap while the transcript is still gliding ends that fling.
            Touch(window, [point, point + new Vector(1, 14)], at: 3000);
            Assert.True(button.IsVisible);
            TouchTap(window, point, at: 5000);
            PumpFrame(window);

            Assert.False(button.IsVisible);
            Assert.Equal(restingFrost, frost.Bounds.Height);
            Assert.False(chat.IsFollowingTail);
            var turn = Required<ItemsControl>(view, "Transcript").ContainerFromIndex(1)!;
            Assert.InRange(turn.TranslatePoint(default, scroll)!.Value.Y, chat.ReadingLineInset - 1, chat.ReadingLineInset + 1);
            Assert.Contains(turn.GetVisualDescendants(), child => child is Control c && c.Classes.Contains("reply-flash"));

            scroll.Offset = scroll.Offset.WithY(scroll.Offset.Y + 350);
            PumpFrame(window);
            Assert.False(button.IsVisible);
            scroll.Offset = scroll.Offset.WithY(scroll.Offset.Y - 50);
            PumpFrame(window);
            Assert.True(button.IsVisible);

            // A swipe beginning on the pill scrolls the reply, even when reversing hides the pill.
            var before = scroll.Offset.Y;
            point = AssertReaches(window, button, new Rect(button.Bounds.Size).Center);
            Touch(window, [point, point + new Vector(0, 40), point + new Vector(0, 150)], at: 7000);
            PumpFrame(window);
            Assert.InRange(before - scroll.Offset.Y, 100, 190);
            Assert.True(button.IsVisible);
            before = scroll.Offset.Y;
            Touch(window, [point, point - new Vector(0, 20), point - new Vector(0, 70)], at: 9000);
            PumpFrame(window);
            Assert.InRange(scroll.Offset.Y - before, 50, 90);
            Assert.False(button.IsVisible);

            scroll.Offset = scroll.Offset.WithY(scroll.Offset.Y - 30);
            PumpFrame(window);
            Assert.True(button.IsVisible);
            shell.Chat.Reset(Guid.NewGuid(), "Another chat");
            Assert.False(button.IsVisible);
            return Task.CompletedTask;
        });

    [Fact]
    public Task ReapplyingAnUnchangedTranscriptDoesNotInventUnreadContent() =>
        RunUiAsync(360, (shell, view, window) =>
        {
            var transcript = new RemoteTranscript
            {
                ChatId = shell.Chat.ChatId,
                Revision = 1,
                Status = new RemoteChatStatus { ChatId = shell.Chat.ChatId },
                Turns = [new RemoteTranscriptTurn
                {
                    Id = "read-turn",
                    Items = [new RemoteTranscriptItem
                    {
                        Id = "read-answer",
                        Kind = RemoteProtocol.ItemKinds.Assistant,
                        Text = string.Join("\n\n", Enumerable.Repeat("A paragraph already read.", 40))
                    }]
                }]
            };
            shell.Chat.ApplyTranscript(transcript);
            Pump(window);
            var chatShell = Required<StrataChatShell>(view, "ChatShell");
            var scroll = Required<ScrollViewer>(view, "PART_TranscriptScroll");
            chatShell.JumpToLatest();
            Pump(window);
            scroll.Offset = default;
            Pump(window);
            Assert.False(chatShell.IsFollowingTail);
            Assert.False(chatShell.HasNewContent);

            shell.Chat.ApplyTranscript(transcript);
            Pump(window);
            Assert.False(chatShell.HasNewContent);
            Assert.Equal(0, scroll.Offset.Y);

            transcript.Revision = 0;
            shell.Chat.ApplyTranscript(transcript);
            Pump(window);
            Assert.False(chatShell.HasNewContent);

            transcript.Revision = 2;
            transcript.Turns[0].Items.Add(new RemoteTranscriptItem
            {
                Id = "new-answer", Kind = RemoteProtocol.ItemKinds.Assistant, Text = "New information."
            });
            shell.Chat.ApplyTranscript(transcript);
            Pump(window);
            Assert.True(chatShell.HasNewContent);
            Assert.Equal(0, scroll.Offset.Y);
            return Task.CompletedTask;
        });

    [Fact]
    public Task PickingAnotherChatUsesTheConversationEntranceInsteadOfTwoTransitions() =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            shell.IsDrawerOpen = true;
            await Task.Delay(240);
            PumpFrame(window);
            var drawer = Required<StrataNavigationDrawer>(view, "NavDrawer");
            Assert.Equal(1, drawer.Progress);

            shell.OpenListedChatCommand.Execute(new ChatListItemViewModel(new RemoteChat
            {
                Id = Guid.NewGuid(), Title = "Another chat"
            }));
            Assert.Equal(0, drawer.Progress);
            var surface = Required<Border>(view, "ChatTranscriptSideInset");
            Assert.False(surface.IsHitTestVisible);
            Assert.Equal(0, surface.Opacity);
        });

    [Fact]
    public Task ChatSwitchDoesNotBuildMarkdownBehindTheClosingDrawer() =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            shell.IsDrawerOpen = true;
            await Task.Delay(240);
            PumpFrame(window);
            var drawer = Required<StrataNavigationDrawer>(view, "NavDrawer");
            Assert.Equal(1, drawer.Progress);
            var builtUnderDrawer = 0;
            using var subscription = StrataMarkdown.MarkdownProperty.Changed.AddClassHandler<StrataMarkdown>(
                (markdown, _) =>
                {
                    if (markdown.Markdown?.StartsWith("### Heavy chat") == true
                        && drawer.Progress > 0.001)
                        builtUnderDrawer++;
                });
            shell.Chat.Reset(Guid.NewGuid(), "Next chat", isLoading: true);
            shell.Chat.ApplyTranscript(new RemoteTranscript
            {
                ChatId = shell.Chat.ChatId, Revision = 1,
                Turns = [new RemoteTranscriptTurn
                {
                    Id = "heavy-turn",
                    Items = [new RemoteTranscriptItem
                    {
                        Id = "heavy-answer", Kind = RemoteProtocol.ItemKinds.Assistant,
                        Text = "### Heavy chat\n\n" + string.Join("\n\n",
                            Enumerable.Repeat("A **paragraph** with `inline code`.", 20))
                    }]
                }]
            });
            shell.Chat.IsLoading = false;
            PumpFrame(window);
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<StrataMarkdown>(),
                markdown => markdown.Markdown?.StartsWith("### Heavy chat") == true);
            var surface = Required<Border>(view, "ChatTranscriptSideInset");
            Assert.False(SlideFadeEntrance.IsCompositedRunning(surface));
            // Picking the chat in the list steps the list aside.
            shell.IsDrawerOpen = false;
            await Task.Delay(240);
            PumpFrame(window);
            Assert.Equal(0, drawer.Progress);
            Assert.Equal(0, builtUnderDrawer);
            Assert.Contains(view.GetVisualDescendants().OfType<StrataMarkdown>(),
                markdown => markdown.Markdown?.StartsWith("### Heavy chat") == true);
            Assert.True(surface.IsHitTestVisible);
            Assert.True(SlideFadeEntrance.IsCompositedRunning(surface));
        });

    [Fact]
    public Task ALoadedTranscriptStartsExactlyOneEntranceAndLiveRefreshDoesNotReplayIt() =>
        RunUiAsync(360, (shell, view, window) =>
        {
            var chatId = Guid.NewGuid();
            shell.Chat.Reset(chatId, "Next chat", isLoading: true);
            var surface = Required<Border>(view, "ChatTranscriptSideInset");
            var starts = 0;
            surface.PropertyChanged += (_, e) =>
            {
                if (e.Property == Visual.OpacityProperty && surface.Opacity == 1)
                    starts++;
            };
            var transcript = new RemoteTranscript
            {
                ChatId = chatId, Title = "Next chat", Revision = 1,
                Status = new RemoteChatStatus { ChatId = chatId },
                Turns = [new RemoteTranscriptTurn
                {
                    Id = "turn",
                    Items = [new RemoteTranscriptItem { Id = "answer", Text = "Ready to read." }]
                }]
            };
            shell.Chat.ApplyTranscript(transcript);
            shell.Chat.IsLoading = false;
            PumpFrame(window);
            Assert.Equal(1, starts);
            Assert.True(surface.IsHitTestVisible);

            shell.Chat.ApplyTranscript(transcript);
            Pump(window);
            Assert.Equal(1, starts);
            return Task.CompletedTask;
        });

    [Fact]
    public Task WorkingEntranceDoesNotReplayWhenBusyAndStreamingNotificationsOverlap() =>
        RunUiAsync(360, (shell, view, window) =>
        {
            var indicator = Required<StrataTypingIndicator>(view, "ChatTyping");
            var starts = 0;
            indicator.PropertyChanged += (_, e) =>
            {
                // The running-state style also restores opacity; only the entrance writes it locally.
                if (e.Property == Visual.OpacityProperty && e.Priority == Avalonia.Data.BindingPriority.LocalValue
                    && indicator.Opacity == 1)
                    starts++;
            };
            shell.Chat.IsBusy = true;
            PumpFrame(window);
            Assert.Equal(1, starts);
            Assert.True(indicator.IsEffectivelyVisible);
            shell.Chat.IsStreaming = true;
            shell.Chat.IsBusy = false;
            Pump(window);
            Assert.Equal(1, starts);
            Assert.True(indicator.IsEffectivelyVisible);
            shell.Chat.IsStreaming = false;
            Pump(window);
            Assert.False(indicator.IsEffectivelyVisible);
            shell.Chat.IsBusy = true;
            PumpFrame(window);
            Assert.Equal(2, starts);
            return Task.CompletedTask;
        });

    [Fact]
    public Task FreshReplyAnimatesWithoutReplacingExistingTurnControls() =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            var transcript = new RemoteTranscript
            {
                ChatId = shell.Chat.ChatId, Revision = 1,
                Status = new RemoteChatStatus { ChatId = shell.Chat.ChatId },
                Turns = [new RemoteTranscriptTurn
                {
                    Id = "motion-turn",
                    Items =
                    [
                        new RemoteTranscriptItem
                        {
                            Id = "user", Kind = RemoteProtocol.ItemKinds.User, Text = "A thought"
                        },
                        new RemoteTranscriptItem
                        {
                            Id = "answer", Kind = RemoteProtocol.ItemKinds.Assistant, Text = "Already visible."
                        }
                    ]
                }]
            };
            shell.Chat.ApplyTranscript(transcript);
            Pump(window);
            var turn = view.GetVisualDescendants().OfType<TranscriptTurnView>().Single();
            var items = Assert.IsType<ItemsControl>(turn.Child);
            var user = items.ContainerFromIndex(0);
            var answer = items.ContainerFromIndex(1);
            Assert.NotNull(user);
            Assert.NotNull(answer);
            Assert.Null(answer.Transitions);

            transcript.Revision = 2;
            transcript.Turns[0].Items.Add(new RemoteTranscriptItem
            {
                Id = "arrival", Kind = RemoteProtocol.ItemKinds.Assistant, Text = "A fresh reply."
            });
            shell.Chat.ApplyTranscript(transcript);
            Pump(window);
            Assert.Same(user, items.ContainerFromIndex(0));
            Assert.Same(answer, items.ContainerFromIndex(1));
            var arrival = items.ContainerFromIndex(2)!;
            Assert.True(SlideFadeEntrance.IsCompositedRunning(arrival));
            Assert.Null(arrival.Transitions);

            await Task.Delay(65);
            Pump(window);
            Assert.Equal(1, arrival.Opacity);
            Assert.True(SlideFadeEntrance.IsCompositedRunning(arrival));
            transcript.Revision = 3;
            transcript.Turns[0].Items[^1].Text += " More streamed text.";
            shell.Chat.ApplyTranscript(transcript);
            Pump(window);
            Assert.Same(arrival, items.ContainerFromIndex(2));
            Assert.True(SlideFadeEntrance.IsCompositedRunning(arrival));
            await Task.Delay(300);
            Pump(window);
            Assert.Equal(1, arrival.Opacity);
            Assert.Equal(0, arrival.RenderTransform!.Value.M32, precision: 3);
            Assert.False(SlideFadeEntrance.IsCompositedRunning(arrival));
        });

    [Fact]
    public Task PageReturnAnimatesWithoutResettingTheReadersViewport() =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            shell.Chat.ApplyTranscript(new RemoteTranscript
            {
                ChatId = shell.Chat.ChatId, Revision = 1,
                Status = new RemoteChatStatus { ChatId = shell.Chat.ChatId },
                Turns = [new RemoteTranscriptTurn
                {
                    Id = "reading-turn",
                    Items = [new RemoteTranscriptItem
                    {
                        Id = "reading-answer", Kind = RemoteProtocol.ItemKinds.Assistant,
                        Text = string.Join("\n\n", Enumerable.Repeat("A paragraph to keep reading.", 40))
                    }]
                }]
            });
            Pump(window);
            var scroll = Required<ScrollViewer>(view, "PART_TranscriptScroll");
            scroll.Offset = default;
            Pump(window);
            var offset = scroll.Offset;
            var answer = view.GetVisualDescendants().OfType<StrataMarkdown>()
                .Single(markdown => markdown.Markdown?.StartsWith("A paragraph") == true);
            shell.ShowPageCommand.Execute("Settings");
            Pump(window);
            Assert.True(SlideFadeEntrance.IsCompositedRunning(Required<StackPanel>(view, "SettingsContent")));
            await Task.Delay(65);
            Pump(window);
            Assert.True(SlideFadeEntrance.IsCompositedRunning(Required<StackPanel>(view, "SettingsContent")));

            // Returning to the conversation keeps its controls and reading position.
            shell.GoBackCommand.Execute(null);
            Pump(window);
            Assert.True(shell.IsChatPage);
            Assert.False(shell.IsDrawerOpen);
            await Task.Delay(240);
            Pump(window);
            Assert.Same(answer, view.GetVisualDescendants().OfType<StrataMarkdown>()
                .Single(markdown => markdown.Markdown?.StartsWith("A paragraph") == true));
            Assert.Equal(offset, scroll.Offset);
            var surface = Required<Border>(view, "ChatTranscriptSideInset");
            Assert.True(SlideFadeEntrance.IsCompositedRunning(surface));
            await Task.Delay(300);
            Pump(window);
            Assert.Equal(offset, scroll.Offset);
            Assert.Equal(1, surface.Opacity);
        });

    [Fact]
    public Task LibraryCategoryAndEditorHaveInterruptibleMotion() =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            shell.ShowPageCommand.Execute("Library");
            await Task.Delay(340);
            Pump(window);
            var library = Required<LibraryView>(view, "LibraryPage");
            var list = Required<StackPanel>(view, "LibraryListContent");
            shell.Library.SectionIndex = 1;
            Pump(window);
            Assert.True(SlideFadeEntrance.IsCompositedRunning(list));
            await Task.Delay(340);
            Tap(window, Required<Button>(library, "LibraryNewButton"));
            var editor = Required<StackPanel>(view, "LibraryEditor");
            Assert.True(shell.Library.IsEditing);
            Assert.True(SlideFadeEntrance.IsCompositedRunning(editor));
            Tap(window, Required<Button>(library, "EditCancelButton"));
            Assert.False(shell.Library.IsEditing);
            Assert.True(SlideFadeEntrance.IsCompositedRunning(list));
            Assert.Equal(1, editor.Opacity);
            await Task.Delay(340);
            Pump(window);
            Assert.Equal(1, list.Opacity);
        });

    [Fact]
    public Task TouchPressEasesTheSurfaceWithoutShrinkingItsHitTarget() =>
        RunUiAsync(360, async (_, view, window) =>
        {
            var button = Required<Button>(view, "NewChatButton");
            var surface = Required<Border>(button, "PART_Surface");
            var bounds = button.Bounds;
            Assert.True(bounds.Width >= 48 && bounds.Height >= 48);
            Assert.Equal(1, button.RenderTransform?.Value.M11 ?? 1);
            var center = button.TranslatePoint(new Point(bounds.Width / 2, bounds.Height / 2), window)!.Value;
            window.MouseDown(center, MouseButton.Left);
            Pump(window);
            await Task.Delay(65);
            Pump(window);
            Assert.InRange(surface.RenderTransform!.Value.M11, 0.961, 0.999);
            Assert.Equal(bounds, button.Bounds);
            Assert.Equal(1, button.RenderTransform?.Value.M11 ?? 1);
            window.MouseUp(center, MouseButton.Left);
            await Task.Delay(240);
            Pump(window);
            Assert.Equal(1, surface.RenderTransform!.Value.M11, precision: 3);
            Assert.Equal(bounds, button.Bounds);
        });

    [Fact]
    public Task DetachedOrDisposedEntranceCannotLeaveContentHidden() =>
        RunUiAsync(360, async (_, view, window) =>
        {
            var root = Required<Panel>(view, "Root");
            var target = new Border { Width = 100, Height = 40 };
            using var entrance = new MobileEntrance(target);
            entrance.Play();
            Pump(window);
            var starts = 0;
            target.PropertyChanged += (_, e) =>
            {
                if (e.Property == Visual.OpacityProperty && target.Opacity == 1)
                    starts++;
            };
            root.Children.Add(target);
            PumpFrame(window);
            Assert.Equal(1, starts);
            var bounds = target.Bounds;
            await Task.Delay(65);
            Pump(window);
            Assert.Equal(1, target.Opacity);
            Assert.True(SlideFadeEntrance.IsCompositedRunning(target));
            Assert.Equal(bounds, target.Bounds);
            root.Children.Remove(target);
            Assert.False(SlideFadeEntrance.IsCompositedRunning(target));
            Assert.Equal(1, target.Opacity);
            Assert.Equal(TransformOperations.Identity.Value, target.RenderTransform!.Value);
            entrance.Dispose();
            entrance.Play();
            entrance.Prepare();
            entrance.Reveal();
            root.Children.Add(target);
            Pump(window);
            Assert.Equal(1, target.Opacity);
            Assert.Equal(1, starts);
        });

    [Fact]
    public Task LibraryLongPressDoesNotEnterTheEditorWhenThePointerIsReleased() =>
        RunUiAsync(1100, async (shell, view, window) =>
        {
            shell.Library.Apply(new RemoteLibrary
            {
                Projects = [new RemoteProject { Id = Guid.NewGuid(), Name = "Project actions" }]
            });
            shell.ShowPageCommand.Execute("Library");
            await Task.Delay(280);
            Pump(window);

            var row = Required<Button>(view, "LibraryEntryButton");
            Assert.True(InputElement.GetIsHoldingEnabled(row));
            var center = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), window)!.Value;
            window.MouseDown(center, MouseButton.Left);
            var held = (HoldingRoutedEventArgs)Activator.CreateInstance(
                typeof(HoldingRoutedEventArgs),
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
                binder: null, [HoldingState.Started, new Point(20, 20), PointerType.Touch, null], culture: null)!;
            row.RaiseEvent(held);
            Assert.True(shell.Library.IsRowActionsOpen);
            window.MouseUp(center, MouseButton.Left);
            await Task.Delay(280);
            Pump(window);

            Assert.True(shell.Library.IsRowActionsOpen);
            Assert.False(shell.Library.IsEditing);
        });

    [Fact]
    public Task DrawerLongPressOpensActionsWithoutOpeningTheChatAndRenameFocusesTheName() =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            var chat = new RemoteChat
            {
                Id = shell.Chat.ChatId,
                Title = "Compare the outbound and return flights for our Lisbon weekend, including checked luggage, "
                    + "airport transfers and the price of changing the return date",
                ProjectName = "Travel", Tag = new RemoteChatTag(Guid.NewGuid(), "Review", "#A78BFA")
            };
            shell.ChatList.Apply([new RemoteChatGroup { Label = "Today", Chats = [chat] }]);
            shell.IsDrawerOpen = true;
            await Task.Delay(320);
            Pump(window);

            var drawer = Required<MobileDrawerView>(view, "DrawerContent");
            Assert.DoesNotContain(drawer.GetVisualDescendants().OfType<Button>(),
                button => AutomationProperties.GetName(button)?.StartsWith("Actions for ") == true);
            var row = Assert.Single(Required<ItemsControl>(drawer, "DrawerChatGroups").GetVisualDescendants().OfType<ListBoxItem>());
            Assert.True(row.Bounds.Width >= drawer.Bounds.Width - 26);
            var finger = window.TouchBegin(Middle(window, row));
            await Task.Delay(700);
            Pump(window);
            window.TouchEnd(finger, Middle(window, row));
            await Task.Delay(320);
            Pump(window);
            Assert.True(shell.IsChatActionsOpen);
            Assert.Equal(chat.Title, Required<TextBlock>(view, "ChatActionTitle").Text);
            var details = Required<TextBlock>(view, "ChatActionScope");
            Assert.True(details.IsEffectivelyVisible);
            Assert.Equal("Travel · Review", details.Text);
            Assert.DoesNotContain(details.TextLayout.TextLines, line => line.HasCollapsed);

            chat.Title = "Lisbon flights";
            chat.ProjectName = "Holiday";
            chat.Tag = new RemoteChatTag(Guid.NewGuid(), "Idea", "#35C2A8");
            shell.ChatList.ApplyLive(new RemoteChatPage
            {
                IsPatch = true, TotalCount = 1, Groups = [new RemoteChatGroup { Label = "Today", Chats = [chat] }]
            });
            Pump(window);
            Assert.Equal(chat.Title, Required<TextBlock>(view, "ChatActionTitle").Text);
            Assert.Equal("Holiday · Idea", details.Text);

            Tap(window, Required<Button>(view, "SheetRenameButton"));
            Pump(window);
            var name = Required<TextBox>(view, "RenameChatBox");
            Assert.True(shell.IsRenamingChat);
            Assert.False(shell.IsDrawerOpen);
            Assert.True(name.IsFocused);
            Assert.Equal(chat.Title, name.SelectedText);
            Assert.NotNull(NativeTextInputOverlay.GetVisiblePlacement(name, window));
        });

    [Fact]
    public Task AndroidBackStepsOutOfRenameAndDeleteBeforeClosingChatActions() =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            shell.OpenChatActionsCommand.Execute(new ChatListItemViewModel(new RemoteChat
            {
                Id = shell.Chat.ChatId,
                Title = "Designing a calmer mobile experience"
            }));
            PumpFrame(window);
            await Task.Delay(StrataBottomSheet.OpenDuration + TimeSpan.FromMilliseconds(60));
            PumpFrame(window);

            Tap(window, Required<Button>(view, "SheetRenameButton"));
            Pump(window);
            Assert.True(Required<TextBox>(view, "RenameChatBox").IsFocused);
            PressAndroidBack(window, shell);
            Assert.True(shell.IsChatActionsOpen);
            Assert.False(shell.IsRenamingChat);

            Tap(window, Required<Button>(view, "SheetDeleteButton"));
            Assert.True(shell.IsConfirmingChatDelete);
            PressAndroidBack(window, shell);
            Assert.True(shell.IsChatActionsOpen);
            Assert.False(shell.IsConfirmingChatDelete);

            PressAndroidBack(window, shell);
            Assert.False(shell.IsChatActionsOpen);
        });

    [Fact]
    public Task CardReadMoreIsAFingertipTargetAroundTheSamePill() =>
        RunUiAsync(360, (shell, view, window) =>
        {
            shell.IsDrawerOpen = false;
            var card = new StrataCard
            {
                Header = "Weather in Amsterdam",
                Summary = "Sunny, 22°C",
                Detail = new TextBlock { Text = "Humidity 45%" },
                VerticalAlignment = VerticalAlignment.Center
            };
            Required<Panel>(view, "Root").Children.Add(card);
            PumpFrame(window);
            var more = Required<Button>(card, "PART_MoreButton");
            Assert.True(more.Bounds.Height >= 48, $"Read more is a {more.Bounds.Height:0.#} dp target");
            Assert.Equal(30, Required<Panel>(card, "PART_MorePill").Bounds.Height, precision: 1);

            Tap(window, more);
            PumpFrame(window);
            Assert.True(card.IsExpanded);
            return Task.CompletedTask;
        });

    [Fact]
    public Task ChartToolbarIsFingertipSized_AndTheTableGivesTheValuesTouchCannotHover() =>
        RunUiAsync(360, (shell, view, window) =>
        {
            shell.IsDrawerOpen = false;
            var chart = new StrataChart
            {
                ChartType = StrataChartType.Bar,
                Labels = ["Q1", "Q2"],
                Series = [new StrataChartSeries { Name = "Revenue", Values = [12, 20] }],
                ShowToolbar = true,
                VerticalAlignment = VerticalAlignment.Center
            };
            Required<Panel>(view, "Root").Children.Add(chart);
            PumpFrame(window);
            foreach (var name in new[] { "PART_ChartView", "PART_TableView", "PART_CopyData", "PART_Expand" })
            {
                var button = Required<Button>(chart, name);
                Assert.True(button.Bounds.Width >= 48 && button.Bounds.Height >= 48,
                    $"{name} is a {button.Bounds.Width:0.#}x{button.Bounds.Height:0.#} dp target");
            }

            Tap(window, Required<Button>(chart, "PART_TableView"));
            PumpFrame(window);
            Assert.True(chart.IsTableView);
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData("diagram")]
    [InlineData("chart")]
    public Task ToolbarPillsStayCompactWhileEveryButtonIsAFingertipTarget(string block) =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            shell.IsDrawerOpen = false;
            var owner = ToolbarBlock(block);
            Required<Panel>(view, "Root").Children.Add(owner);
            PumpFrame(window);

            var buttons = owner.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible).ToList();
            Assert.NotEmpty(buttons);
            foreach (var button in buttons)
            {
                Assert.True(button.Bounds is { Width: >= 48, Height: >= 48 },
                    $"{button.Name} is a {button.Bounds.Width:0.#}x{button.Bounds.Height:0.#} dp target");
                var pill = button.GetVisualAncestors().OfType<Border>()
                    .First(border => border.Classes.Contains("mermaid-pill") || border.Classes.Contains("chart-pill"));
                Assert.True(pill.Bounds.Height <= 42, $"{button.Name}'s pill is {pill.Bounds.Height:0.#} dp tall");

                // The target reaches past the pill, and a touch there still lands on the button.
                AssertReaches(window, button, new Point(button.Bounds.Width / 2, 1));
                AssertReaches(window, button, new Point(button.Bounds.Width / 2, button.Bounds.Height - 1));
                var surface = Required<Border>(button, "PART_Surface");
                var top = surface.TranslatePoint(default, pill)!.Value.Y;
                Assert.True(top >= 0 && top + surface.Bounds.Height <= pill.Bounds.Height,
                    $"{button.Name}'s surface spans {top:0.#}–{top + surface.Bounds.Height:0.#} in a {pill.Bounds.Height:0.#} dp pill");
            }

            // Inline, a diagram leaves zoom to full screen, and a finger never raises the toolbar's glass.
            if (owner is StrataMermaid)
                Assert.False(Required<Border>(owner, "PART_ZoomGroup").IsEffectivelyVisible);
            TouchTap(window, owner.TranslatePoint(new Point(owner.Bounds.Width / 2, owner.Bounds.Height / 3), window)!.Value);
            await Task.Delay(300);
            PumpFrame(window);
            Assert.DoesNotContain(":engaged", owner.Classes);
            Assert.All(ToolbarGlass(owner), glass => Assert.Equal(0, glass.Opacity));
        });

    [Theory]
    [InlineData("diagram")]
    [InlineData("chart")]
    public Task FullScreenRaisesTheToolbarsGlass_AndGivesADiagramItsZoom(string block) =>
        RunUiAsync(360, async (shell, view, window) =>
        {
            shell.IsDrawerOpen = false;
            var owner = ToolbarBlock(block);
            Required<Panel>(view, "Root").Children.Add(owner);
            PumpFrame(window);

            Tap(window, Required<Button>(owner, "PART_Expand"));
            PumpFrame(window);
            var expanded = window.GetVisualDescendants().OfType<Control>()
                .Single(control => control.Name is "ExpandedMermaid" or "ExpandedChart");
            var glass = ToolbarGlass(expanded);
            Assert.NotEmpty(glass);
            for (var frame = 0; frame < 60 && glass.Any(pane => pane.Opacity < 1); frame++)
            {
                await Task.Delay(16);
                PumpFrame(window);
            }
            Assert.All(glass, pane => Assert.Equal(1, pane.Opacity));
            if (expanded is StrataMermaid)
                Assert.True(Required<Border>(expanded, "PART_ZoomGroup").IsEffectivelyVisible);
        });

    private static Control ToolbarBlock(string block) => block == "chart"
        ? new StrataChart
        {
            ChartType = StrataChartType.Bar,
            Labels = ["Q1", "Q2"],
            Series = [new StrataChartSeries { Name = "Revenue", Values = [12, 20] }],
            ShowToolbar = true,
            VerticalAlignment = VerticalAlignment.Center
        }
        : new StrataMermaid
        {
            Source = "flowchart LR\nA[Phone] --> B[Desktop]",
            Height = 250,
            VerticalAlignment = VerticalAlignment.Center
        };

    // The panes of glass behind a diagram's or a chart's toolbar pills that are on screen.
    private static List<Border> ToolbarGlass(Control owner) =>
        owner.GetVisualDescendants().OfType<Border>()
            .Where(border => (border.Classes.Contains("mermaid-glass") || border.Classes.Contains("chart-glass"))
                && border.IsEffectivelyVisible)
            .ToList();

    [Fact]
    public Task TableCopyChipKeepsItsSizeWhileItsTouchTargetReachesIntoTheTable() =>
        RunUiAsync(360, (shell, view, window) =>
        {
            shell.IsDrawerOpen = false;
            var markdown = new StrataMarkdown
            {
                Markdown = "| Run | Device |\n|---|---|\n| Mon | Pixel 8 Pro |\n| Wed | Galaxy Z Fold 7 |",
                IsInline = true,
                StreamingRebuildThrottleMs = 0,
                VerticalAlignment = VerticalAlignment.Center
            };
            Required<Panel>(view, "Root").Children.Add(markdown);
            PumpFrame(window);

            var copy = Required<Button>(markdown, "PART_CopyTableButton");
            var chip = Required<Panel>(copy, "PART_Chip");
            Assert.True(copy.Bounds is { Width: >= 48, Height: >= 48 },
                $"Copy table is a {copy.Bounds.Width:0.#}x{copy.Bounds.Height:0.#} dp target");
            Assert.Equal(26, chip.Bounds.Height, precision: 1);
            // The chip stays in the target's top corner, where the desktop shows it, at the header.
            var corner = chip.TranslatePoint(new Point(chip.Bounds.Width, 0), copy)!.Value;
            Assert.Equal(copy.Bounds.Width, corner.X, precision: 1);
            Assert.Equal(0, corner.Y, precision: 1);
            AssertReaches(window, copy, new Point(2, copy.Bounds.Height - 2));
            return Task.CompletedTask;
        });

    [Fact]
    public Task PhoneTableScrollsSidewaysUnderAFingerButNeverCatchesAScrollDown() =>
        RunUiAsync(412, (shell, view, window) =>
        {
            var table = ShowTableAnswer(shell, view, window, RunsTable(12,
                "| Run | Device | Build | Passed | Failed | Duration | Notes |",
                row => $"| {row} | Galaxy Z Fold 7 | 1.1.0-beta.{row} | 684 | 15 | 6m 12s | The cover screen kept a stale keyboard gap after resume. |"));
            var transcript = Required<ScrollViewer>(view, "PART_TranscriptScroll");

            // Its tools sit under it as full touch targets, edge to edge.
            foreach (var name in new[] { "PART_TableCopyTool", "PART_TableFullScreenTool" })
            {
                var tool = Required<Button>(view, name);
                tool.BringIntoView();
                PumpFrame(window);
                Assert.True(tool.Bounds is { Width: >= 48, Height: >= 48 },
                    $"{name} is a {tool.Bounds.Width:0.#}x{tool.Bounds.Height:0.#} dp target");
                foreach (var y in new[] { 1, tool.Bounds.Height / 2, tool.Bounds.Height - 1 })
                    AssertReaches(window, tool, new Point(tool.Bounds.Width / 2, y));
            }
            table.BringIntoView();
            PumpFrame(window);

            // Sideways, a finger scrolls the table and leaves the conversation where it was.
            var across = AssertReaches(window, table, new Point(table.Bounds.Width * 0.7, table.Bounds.Height / 2));
            var resting = transcript.Offset.Y;
            Touch(window, [across, across - new Vector(40, 2), across - new Vector(120, 4), across - new Vector(170, 4)]);
            PumpFrame(window);
            Assert.True(table.Offset.X > 100, $"The table scrolled {table.Offset.X:0.#} to the side.");
            Assert.Equal(resting, transcript.Offset.Y, 1);

            // Down, it scrolls the conversation: the table is as tall as its rows, with nothing to scroll down.
            var down = AssertReaches(window, table, new Point(table.Bounds.Width * 0.7, table.Bounds.Height / 2));
            Touch(window, [down, down - new Vector(2, 40), down - new Vector(4, 160), down - new Vector(4, 240)], at: 5000);
            PumpFrame(window);
            Assert.True(transcript.Offset.Y > resting + 150, $"The conversation scrolled {transcript.Offset.Y - resting:0.#}.");
            Assert.Equal(0, table.Offset.Y);

            // So does a quick flick down that leans sideways: it runs more down than across.
            table.BringIntoView();
            PumpFrame(window);
            var sideways = table.Offset.X;
            resting = transcript.Offset.Y;
            var flick = AssertReaches(window, table, new Point(table.Bounds.Width * 0.5, table.Bounds.Height / 2));
            Touch(window, [flick, flick - new Vector(9, 24), flick - new Vector(40, 140), flick - new Vector(60, 260)], at: 9000);
            PumpFrame(window);
            Assert.True(transcript.Offset.Y > resting + 150, $"The conversation scrolled {transcript.Offset.Y - resting:0.#}.");
            Assert.Equal(sideways, table.Offset.X, 1);
            return Task.CompletedTask;
        });

    [Fact]
    public Task RightToLeftTableScrollsSidewaysUnderAFingerInTheMessageAndFullScreen() =>
        RunUiAsync(412, (shell, view, window) =>
        {
            var table = ShowTableAnswer(shell, view, window, RunsTable(3,
                "| ריצה | מכשיר | גרסה | עברו | נכשלו | משך | הערות |",
                row => $"| {row} | גלקסי זי פולד 7 | 1.1.0-beta.{row} | 684 | 15 | 6 דקות | מסך הכיסוי השאיר רווח של מקלדת אחרי החזרה לאפליקציה. |"));
            Assert.Equal(Avalonia.Media.FlowDirection.RightToLeft, table.FlowDirection);

            // Its first columns rest at its right and the rest wait past its left: a finger pulls them in moving right,
            // and puts them back moving left.
            var across = AssertReaches(window, table, new Point(table.Bounds.Width / 2, table.Bounds.Height / 2));
            Touch(window, [across, across + new Vector(40, 2), across + new Vector(120, 4), across + new Vector(170, 4)]);
            PumpFrame(window);
            Assert.True(table.Offset.X > 100, $"The table scrolled {table.Offset.X:0.#} to the side.");
            Touch(window, [across, across - new Vector(40, 2), across - new Vector(120, 4), across - new Vector(220, 4)], at: 4000);
            PumpFrame(window);
            Assert.Equal(0, table.Offset.X, 1);

            // Full screen too, with the finger drifting down from the top.
            var full = OpenTableFullScreen(view, window);
            Assert.Equal(Avalonia.Media.FlowDirection.RightToLeft, full.FlowDirection);
            var start = AssertReaches(window, full, new Point(full.Bounds.Width / 2, full.Bounds.Height / 2));
            Touch(window, [start, start + new Vector(40, 3), start + new Vector(120, 6), start + new Vector(170, 8)], at: 30000);
            PumpFrame(window);
            Assert.True(full.Offset.X > 100, $"The full-screen table scrolled {full.Offset.X:0.#} to the side.");
            return Task.CompletedTask;
        });

    [Fact]
    public Task FullScreenTableScrollsBothWaysUnderADriftingFingerWithEveryColumnOnScreen() =>
        RunUiAsync(412, (shell, view, window) =>
        {
            ShowTableAnswer(shell, view, window, RunsTable(40,
                "| Run | Device | Build | Passed | Failed | Duration | Notes |",
                row => $"| {row} | Galaxy Z Fold 7 | 1.1.0-beta.{row} | 684 | 15 | 6m 12s | The cover screen kept a stale keyboard gap after resume. |"));
            var table = OpenTableFullScreen(view, window);
            Assert.True(table.Extent.Width > table.Viewport.Width + 1, "The seven columns are wider than the screen.");
            Assert.True(table.Extent.Height > table.Viewport.Height + 1, "Forty runs are taller than the screen.");
            // No scroll bar takes a strip from the width its columns were sized for.
            Assert.Equal(table.Bounds.Width, table.Viewport.Width, 1);

            // A finger never moves quite level: from the top, a swipe across that drifts down still scrolls sideways.
            var across = AssertReaches(window, table, new Point(table.Bounds.Width * 0.7, table.Bounds.Height / 3));
            Touch(window, [across, across - new Vector(40, -3), across - new Vector(120, -6), across - new Vector(170, -8)], at: 30000);
            PumpFrame(window);
            Assert.True(table.Offset.X > 100, $"The table scrolled {table.Offset.X:0.#} to the side.");

            // Up, it scrolls the rows; thrown straight up, they glide on frame after frame, though it scrolls sideways too.
            var down = AssertReaches(window, table, new Point(table.Bounds.Width * 0.5, table.Bounds.Height * 0.7));
            Touch(window, [down, down - new Vector(0, 40), down - new Vector(0, 160), down - new Vector(0, 240)], at: 33000);
            PumpFrame(window);
            Assert.True(table.Offset.Y > 100, $"The rows scrolled {table.Offset.Y:0.#}.");
            var glides = 0;
            for (var frame = 0; frame < 20; frame++)
            {
                var before = table.Offset.Y;
                PumpFrame(window);
                if (table.Offset.Y > before + 0.5)
                    glides++;
            }
            Assert.True(glides >= 3, $"The fling glided on for {glides} frames.");
            return Task.CompletedTask;
        });

    // An answer whose table sits between paragraphs, as the phone shows it, with the table's scroller in view.
    private static ScrollViewer ShowTableAnswer(MobileShellViewModel shell, MobileShellView view, Window window, string table)
    {
        shell.IsDrawerOpen = false;
        string Paragraphs(string text) => string.Join("\n\n", Enumerable.Repeat(text, 8));
        shell.Chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = shell.Chat.ChatId, Revision = 1,
            Status = new RemoteChatStatus { ChatId = shell.Chat.ChatId },
            Turns =
            [
                new RemoteTranscriptTurn
                {
                    Id = "table-turn", FinalAnswerId = "table-answer",
                    Items =
                    [
                        new RemoteTranscriptItem { Id = "table-question", Kind = RemoteProtocol.ItemKinds.User, Text = "How did the runs go?" },
                        new RemoteTranscriptItem
                        {
                            Id = "table-answer", Kind = RemoteProtocol.ItemKinds.Assistant,
                            Text = Paragraphs("Every run this month, before the table.") + "\n\n" + table + "\n\n"
                                + Paragraphs("What the runs show, after the table.")
                        }
                    ]
                }
            ]
        });
        PumpFrame(window);

        var scroll = view.GetVisualDescendants().OfType<ScrollViewer>()
            .Single(candidate => candidate.Classes.Contains("strata-md-table-scroll"));
        scroll.BringIntoView();
        PumpFrame(window);
        Assert.True(scroll.Extent.Width > scroll.Viewport.Width + 1, "The seven columns are wider than the phone.");
        return scroll;
    }

    private static string RunsTable(int rows, string header, Func<int, string> row) =>
        header + "\n|---|---|---|---:|---:|---:|---|\n" + string.Join('\n', Enumerable.Range(1, rows).Select(row));

    // Opens the table full screen with a finger on its tool, and gives its scroller there.
    private static ScrollViewer OpenTableFullScreen(MobileShellView view, Window window)
    {
        var open = Required<Button>(view, "PART_TableFullScreenTool");
        open.BringIntoView();
        PumpFrame(window);
        TouchTap(window, AssertReaches(window, open, new Point(open.Bounds.Width / 2, open.Bounds.Height / 2)), at: 20000);
        PumpFrame(window);
        var viewer = window.GetVisualDescendants().OfType<Grid>().Single(grid => grid.Name == "MarkdownTableViewer");
        return viewer.GetVisualDescendants().OfType<ScrollViewer>()
            .Single(candidate => candidate.Classes.Contains("strata-md-table-scroll"));
    }

    [Fact]
    public Task TappingABarInAnAnswerKeepsItsValuesAfterTheFingerLifts() =>
        RunUiAsync(360, (shell, view, window) =>
        {
            shell.IsDrawerOpen = false;
            shell.Chat.ApplyTranscript(new RemoteTranscript
            {
                ChatId = shell.Chat.ChatId, Revision = 1,
                Status = new RemoteChatStatus { ChatId = shell.Chat.ChatId },
                Turns =
                [
                    new RemoteTranscriptTurn
                    {
                        Id = "chart-turn", FinalAnswerId = "chart-answer",
                        Items =
                        [
                            new RemoteTranscriptItem { Id = "chart-question", Kind = RemoteProtocol.ItemKinds.User, Text = "How did the quarter go?" },
                            new RemoteTranscriptItem
                            {
                                Id = "chart-answer", Kind = RemoteProtocol.ItemKinds.Assistant,
                                Text = "Revenue by quarter:\n\n```chart\n{\"type\":\"bar\",\"labels\":[\"Q1\",\"Q2\",\"Q3\"],"
                                    + "\"series\":[{\"name\":\"Revenue\",\"values\":[12,20,16]}]}\n```"
                            }
                        ]
                    }
                ]
            });
            PumpFrame(window);

            var chart = view.GetVisualDescendants().OfType<StrataChart>().Single();
            var plot = Required<Panel>(chart, "PART_ChartHost");
            var tip = Required<Panel>(chart, "PART_Tip");
            Assert.False(tip.IsVisible);
            var middleBar = plot.TranslatePoint(new Point(plot.Bounds.Width / 2, plot.Bounds.Height / 2), window)!.Value;
            AssertReaches(window, plot, new Point(plot.Bounds.Width / 2, plot.Bounds.Height / 2));

            // A finger that lands on the chart to scroll the conversation shows nothing.
            Touch(window, [middleBar, middleBar - new Vector(0, 15), middleBar - new Vector(0, 30)]);
            PumpFrame(window);
            Assert.False(tip.IsVisible, "A swipe across the chart is a scroll, not a tap.");

            TouchTap(window, middleBar, at: 2000);
            PumpFrame(window);
            Assert.True(tip.IsVisible, "A finger never hovers: the values it tapped stay on screen once it lifts.");
            var tipText = Required<StackPanel>(chart, "PART_TipRows").GetVisualDescendants().OfType<TextBlock>().ToList();
            Assert.Contains("Q2", tipText.Select(text => text.Text));
            var caption = (double)window.FindResource("Font.SizeCaption")!;
            Assert.All(tipText, text => Assert.True(text.FontSize >= caption, $"\"{text.Text}\" is {text.FontSize}px"));

            TouchTap(window, middleBar, at: 4000);
            PumpFrame(window);
            Assert.False(tip.IsVisible, "A second tap on the same values puts them away.");

            // Tapping twice in quick succession reads as a double tap, yet each tap still counts.
            using var finger = (TouchDevice)Activator.CreateInstance(typeof(TouchDevice), nonPublic: true)!;
            TouchTap(window, middleBar, at: 6000, finger);
            PumpFrame(window);
            Assert.True(tip.IsVisible, "The first tap shows the values.");
            TouchTap(window, middleBar, at: 6150, finger);
            PumpFrame(window);
            Assert.False(tip.IsVisible, "A quick second tap puts them away too.");

            // ...and counts once, even when the finger drifts a little before it lifts. (Sideways, the drawer's
            // swipe would take the finger.)
            TouchTap(window, middleBar, at: 8000, finger);
            PumpFrame(window);
            Assert.True(tip.IsVisible, "A tap shows the values again.");
            Touch(window, [middleBar, middleBar + new Vector(0, 6)], at: 8150, finger);
            PumpFrame(window);
            Assert.False(tip.IsVisible, "A quick second tap that drifts puts them away, and only once.");
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AndroidBackClosesTheViewerBeforeTheChatAndNativeEditorStaysBehindIt(bool native) =>
        RunUiAsync(360, (shell, view, window) =>
        {
            shell.IsDrawerOpen = false;
            var diagram = new StrataMermaid
            {
                Source = "flowchart LR\nA[Phone] --> B[Desktop]",
                Height = 250,
                VerticalAlignment = VerticalAlignment.Center,
                Focusable = true
            };
            Required<Panel>(view, "Root").Children.Add(diagram);
            PumpFrame(window);
            var composer = Required<TextBox>(view, "PART_Input");
            var nativeEditor = view.GetVisualDescendants().OfType<NativeComposerEditorHost>().FirstOrDefault();
            if (native)
                Assert.True(nativeEditor?.IsVisible);
            else
                Assert.NotNull(NativeTextInputOverlay.GetVisiblePlacement(composer, window));
            var expand = Required<Button>(diagram, "PART_Expand");
            Assert.True(expand.Bounds.Width >= 48 && expand.Bounds.Height >= 48);
            Tap(window, expand);
            PumpFrame(window);
            Assert.True(StrataFullScreenOverlay.IsPresented(view));
            Assert.Null(NativeTextInputOverlay.GetVisiblePlacement(composer, window));
            if (native)
                Assert.False(nativeEditor!.IsVisible);

            // Android raises Back on the top level, not an Escape key on the focused viewer.
            diagram.Focus();
            var back = new RoutedEventArgs(TopLevel.BackRequestedEvent);
            window.RaiseEvent(back);
            PumpFrame(window);
            Assert.True(back.Handled);
            Assert.False(StrataFullScreenOverlay.IsPresented(view));
            Assert.Equal(MobilePage.Chat, shell.Page);
            Assert.False(shell.IsDrawerOpen);
            if (native)
                Assert.True(nativeEditor!.IsVisible);
            else
                Assert.NotNull(NativeTextInputOverlay.GetVisiblePlacement(composer, window));

            PressAndroidBack(window, shell);
            Assert.True(shell.IsDrawerOpen);
            back = new RoutedEventArgs(TopLevel.BackRequestedEvent);
            window.RaiseEvent(back);
            Assert.False(back.Handled, "Android can leave the app only after returning home.");
            return Task.CompletedTask;
        }, nativeFactory: native ? new FocusEditorFactory() : null);

    private static async Task PairAsync(MobileShellViewModel shell, FakeLumiDesktop desktop)
    {
        shell.Connect.ManualAddress = desktop.BaseUrl;
        await shell.Connect.ConnectManuallyCommand.ExecuteAsync(null);
        shell.Connect.PairingCode = "123456";
        await shell.Connect.SubmitCodeCommand.ExecuteAsync(null);
        Assert.True(shell.IsPaired);
    }

    private static async Task RunUiAsync(
        double width,
        Func<MobileShellViewModel, MobileShellView, Window, Task> test,
        INativeComposerEditorFactory? nativeFactory = null,
        Action<MobileShellViewModel>? setup = null)
    {
        using var session = HeadlessMobileSession.Start();
        ExceptionDispatchInfo? failure = null;
        await session.Dispatch(async () =>
        {
            var previousFactory = MobilePlatformServices.NativeComposerEditorFactory;
            if (nativeFactory is not null)
                MobilePlatformServices.NativeComposerEditorFactory = nativeFactory;
            await using var shell = new MobileShellViewModel(store: session.NewStore(), post: action =>
            {
                if (Dispatcher.UIThread.CheckAccess())
                    action();
                else
                    Dispatcher.UIThread.Post(action);
            });
            shell.IsPaired = true;
            shell.IsConnected = true;
            shell.IsHostReady = true;
            shell.HostName = "Preview PC";
            shell.Chat.Reset(Guid.NewGuid(), "A long conversation title that deserves room to breathe");
            setup?.Invoke(shell);
            var view = new MobileShellView { DataContext = shell };
            var window = new Window { Width = width, Height = 800, Content = view };
            try
            {
                window.Show();
                Pump(window);
                await test(shell, view, window);
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                window.Close();
                MobilePlatformServices.NativeComposerEditorFactory = previousFactory;
            }
        }, CancellationToken.None);
        failure?.Throw();
    }

    private static T Required<T>(Control root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);

    private static void Pump(Window window)
    {
        window.InvalidateMeasure();
        Dispatcher.UIThread.RunJobs();
    }

    private static void PumpFrame(Window window)
    {
        Pump(window);
        using var frame = window.CaptureRenderedFrame();
        Dispatcher.UIThread.RunJobs();
    }

    private static void Tap(Window window, Button button, Point? position = null)
    {
        var point = AssertReaches(window, button,
            position ?? new Point(button.Bounds.Width / 2, button.Bounds.Height / 2));
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Pump(window);
    }

    // A long press as Avalonia reports one: Holding starts while the finger is still down and carries its
    // press, and when nothing handles it Avalonia asks for a context menu at that press before the finger lifts.
    private static void Hold(Window window, Button button)
    {
        var point = HitPoint(window, button, null);
        PointerPressedEventArgs? pressed = null;
        EventHandler<PointerPressedEventArgs> capture = (_, e) => pressed ??= e;
        button.AddHandler(InputElement.PointerPressedEvent, capture,
            RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        window.MouseDown(point, MouseButton.Left);
        button.RemoveHandler(InputElement.PointerPressedEvent, capture);
        Assert.NotNull(pressed);
        const System.Reflection.BindingFlags anyInstance = System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        var held = (HoldingRoutedEventArgs)Activator.CreateInstance(
            typeof(HoldingRoutedEventArgs), anyInstance, binder: null,
            [HoldingState.Started, new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), PointerType.Touch, pressed],
            culture: null)!;
        button.RaiseEvent(held);
        if (!held.Handled)
            button.RaiseEvent((ContextRequestedEventArgs)Activator.CreateInstance(
                typeof(ContextRequestedEventArgs), anyInstance, binder: null, [held], culture: null)!);
        window.MouseUp(point, MouseButton.Left);
        Pump(window);
    }

    // A key as a keyboard sends it: pressed, then released, to whatever has focus.
    private static void PressKey(Window window, Key key, RawInputModifiers modifiers, PhysicalKey physicalKey)
    {
        window.KeyPress(key, modifiers, physicalKey, null);
        window.KeyRelease(key, modifiers, physicalKey, null);
        Pump(window);
    }

    private static Point HitPoint(Window window, Button button, Point? position) =>
        AssertReaches(window, button, position ?? new Point(button.Bounds.Width / 2, button.Bounds.Height / 2));

    // Hit testing at this point of the control reaches the control, as a finger landing there would.
    private static Point AssertReaches(Window window, Control control, Point position)
    {
        var point = control.TranslatePoint(position, window);
        Assert.NotNull(point);
        var hit = Assert.IsAssignableFrom<Visual>(window.InputHitTest(point.Value));
        Assert.True(ReferenceEquals(hit, control) || hit.GetVisualAncestors().Contains(control),
            $"{control.Name ?? "Action"} at {point} is covered by {hit.GetType().Name} "
            + $"{(hit as Control)?.Name}; bounds: {control.Bounds}; "
            + $"hit ancestry: {string.Join(" > ", hit.GetVisualAncestors().OfType<Control>().Select(ancestor => ancestor.Name ?? ancestor.GetType().Name))}.");
        return point.Value;
    }

    // A finger's touch, through the platform's raw input, so hit testing, gesture recognizers and every
    // tunnelling handler take part as on a phone: down at the first point, along the rest, up at the last.
    // The same finger tapping again soon is counted as a double tap, as a phone counts it.
    private static void Touch(Window window, IReadOnlyList<Point> path, ulong at = 1000, TouchDevice? finger = null)
    {
        using var newFinger = finger is null ? (TouchDevice)Activator.CreateInstance(typeof(TouchDevice), nonPublic: true)! : null;
        var touch = finger ?? newFinger!;
        var input = (Action<RawInputEventArgs>)typeof(ITopLevelImpl).GetProperty("Input")!.GetValue(window.PlatformImpl)!;
        var inputRoot = typeof(TopLevel).GetProperty("InputRoot",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(window)!;
        Send(RawPointerEventType.TouchBegin, path[0], at);
        for (var step = 1; step < path.Count; step++)
        {
            Send(RawPointerEventType.TouchUpdate, path[step], at + (ulong)(20 * step));
            Dispatcher.UIThread.RunJobs();
        }
        Send(RawPointerEventType.TouchEnd, path[^1], at + (ulong)(20 * path.Count + 60));
        Dispatcher.UIThread.RunJobs();

        void Send(RawPointerEventType type, Point point, ulong timestamp) =>
            input((RawInputEventArgs)Activator.CreateInstance(
                typeof(RawTouchEventArgs),
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
                binder: null, [touch, timestamp, inputRoot, type, point, RawInputModifiers.None, 1L], culture: null)!);
    }

    internal static void TouchTap(Window window, Point point, ulong at = 1000, TouchDevice? finger = null) =>
        Touch(window, [point], at, finger);

    // Strata plays a menu's exit before closing it for good: a rendered frame starts the motion, and
    // a timer closes the menu once it has played.
    // The send menu opens from Send, at Strata's own placement, and rises clear of the draft's editor above it.
    private static void AssertSendMenuOpensFromSendAboveTheEditor(
        Window window, ContextMenu menu, Button button, Control editor)
    {
        var popup = Assert.IsType<Avalonia.Controls.Primitives.Popup>(menu.Parent);
        Assert.Same(button, popup.PlacementTarget);
        Assert.Equal(PlacementMode.TopEdgeAlignedRight, popup.Placement);
        Assert.Equal(menu.HorizontalOffset, popup.HorizontalOffset);
        var editorTop = editor.TranslatePoint(default, window)!.Value;
        var sendTop = button.TranslatePoint(default, window)!.Value;
        Assert.True(editorTop.Y < sendTop.Y, $"The editor's top is at {editorTop.Y}, Send's at {sendTop.Y}.");
        Assert.Equal(menu.VerticalOffset + editorTop.Y - sendTop.Y, popup.VerticalOffset, tolerance: 0.5);
    }

    private static async Task WaitForMenuToCloseAsync(Window window, ContextMenu menu)
    {
        var deadline = DateTime.UtcNow + PopupAnimationHelper.CloseDuration + TimeSpan.FromSeconds(5);
        while (menu.IsOpen && DateTime.UtcNow < deadline)
        {
            PumpFrame(window);
            await Task.Delay(25);
        }
    }

    // The Android navigation manager raises this event directly on the top level.
    private static void PressAndroidBack(Window window, MobileShellViewModel shell)
    {
        window.RaiseEvent(new RoutedEventArgs(TopLevel.BackRequestedEvent));
        PumpFrame(window);
    }

    private sealed class WidthMeasureProbe : Control
    {
        public int Measures { get; private set; }

        protected override Size MeasureOverride(Size availableSize)
        {
            Measures++;
            return new Size(1, 0);
        }
    }

    private sealed class MemoryStore : IMobileSettingsStore
    {
        private MobileConnectionSettings _settings = new();
        public MobileConnectionSettings Load() => _settings;
        public void Save(MobileConnectionSettings settings) => _settings = settings;
    }

    private sealed class ReloadableWebHost(
        Action? reload, Action? apply = null, Action? check = null, string? baseUrl = "https://lumi.test",
        Action? signIn = null) : IMobileHostEnvironment
    {
        public bool HasFixedEndpoint => true;
        public string? FixedBaseUrl => baseUrl;
        public string FixedEndpointName => "Test PC";
        public Action? ReloadWebApp => reload;
        public Action? SignInToGateway => signIn;
        public Action? ApplyWebAppUpdate => apply;
        public Action? CheckWebAppUpdate => check;
    }

    private sealed class DeferredProducedFileOpener : IProducedFileOpener
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Result { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? Path { get; private set; }

        public Task<bool> TryOpenAsync(
            string downloadedPath, string displayName, CancellationToken cancellationToken)
        {
            Path = downloadedPath;
            Started.TrySetResult();
            return Result.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class FocusEditorFactory : INativeComposerEditorFactory
    {
        private int _caret;
        public bool IsAvailable => true;
        public IPlatformHandle Create(NativeComposerEditorHost host, IPlatformHandle parent) =>
            new PlatformHandle(IntPtr.Zero, "test");
        public void Destroy(NativeComposerEditorHost host, IPlatformHandle control) { }
        public void ApplyText(NativeComposerEditorHost host, string text) { }
        public void ApplyPlaceholder(NativeComposerEditorHost host, string placeholder) { }
        public int GetCaretIndex(NativeComposerEditorHost host) => _caret;
        public void Blur(NativeComposerEditorHost host) => host.SetInputFocusFromNative(false);
        public void FocusAt(NativeComposerEditorHost host, int caretIndex)
        {
            _caret = caretIndex;
            host.SetInputFocusFromNative(true);
        }
        public void FocusAtEnd(NativeComposerEditorHost host) => FocusAt(host, host.Text.Length);
    }

    private sealed class PageSink : IRemoteCommandSink, IRemoteChatPageSink
    {
        public RemoteChatPage? Page { get; set; }
        public TaskCompletionSource<RemoteChatPage?>? DeferredPage { get; set; }

        public Task<RemoteChatPage?> GetChatPageAsync(
            int offset, int limit, string? query, Guid? projectId, CancellationToken cancellationToken) =>
            DeferredPage?.Task.WaitAsync(cancellationToken) ?? Task.FromResult(Page);

        public Task<RemoteCommandResult> SendCommandAsync(RemoteCommand command) =>
            Task.FromResult(new RemoteCommandResult { Ok = true });

        public Task<RemoteUploadResponse> UploadAsync(string fileName, ReadOnlyMemory<byte> content) =>
            Task.FromResult(new RemoteUploadResponse { Ok = true });
    }

    /// <summary>A camera that answers each request as the test says: a photo, backing out, or a failure.</summary>
    private sealed class ScriptedCamera : IPhotoCapture
    {
        public Func<Task<CapturedPhoto?>> Next { get; set; } = () => Task.FromResult<CapturedPhoto?>(null);

        public int Requests { get; private set; }

        public bool IsAvailable => true;

        public Task<CapturedPhoto?> TakePhotoAsync()
        {
            Requests++;
            return Next();
        }
    }
}
