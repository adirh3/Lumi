using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using StrataTheme.Controls;
using Xunit;
using ICommand = System.Windows.Input.ICommand;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class StrataChatComposerSendTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopButton_UsesThemeColorsAndUpdatesWhenThemeChanges(bool initiallyDark)
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            var composer = new StrataChatComposer { IsBusy = true };
            var window = new Window
            {
                Width = 360,
                Height = 180,
                Content = composer,
                RequestedThemeVariant = initiallyDark ? ThemeVariant.Dark : ThemeVariant.Light,
            };
            window.Show();
            await PumpAsync();

            var button = composer.GetVisualDescendants()
                .OfType<Button>().Single(control => control.Name == "PART_SendButton");
            var surface = button.GetVisualDescendants()
                .OfType<Border>().Single(control => control.Name == "PART_Surface");
            var icon = button.GetVisualDescendants()
                .OfType<Border>().Single(control => control.Name == "PART_OrbStopIcon");
            var stop = new CaptureCommand();
            composer.StopCommand = stop;
            var stopRaised = 0;
            composer.StopRequested += (_, _) => stopRaised++;

            foreach (var dark in new[] { initiallyDark, !initiallyDark })
            {
                window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
                window.MouseMove(new Point(0, 0));
                await PumpAsync();

                Assert.True(icon.IsVisible);
                Assert.Equal(Color.Parse(dark ? "#1C1C24" : "#F0F0F0"),
                    Assert.IsAssignableFrom<ISolidColorBrush>(surface.Background).Color);
                Assert.Equal(Color.Parse(dark ? "#FFFFFF" : "#1B1B1F"),
                    Assert.IsAssignableFrom<ISolidColorBrush>(icon.Background).Color);

                var topLeft = button.TranslatePoint(new Point(), window)!.Value;
                window.MouseMove(topLeft + new Point(button.Bounds.Width / 2, button.Bounds.Height / 2));
                await PumpAsync();
                Assert.Equal(Color.Parse(dark ? "#2A2A34" : "#EBEBEB"),
                    Assert.IsAssignableFrom<ISolidColorBrush>(surface.Background).Color);
            }

            Click(window, button);
            Assert.Equal(1, stopRaised);
            window.Close();
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TextInput_ReplacesSelectionAndAcceptsTheNextCharacter(bool reverseSelection)
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            var composer = new StrataChatComposer { PromptText = "selected draft" };
            var window = new Window { Width = 360, Height = 180, Content = composer };
            window.Show();
            await PumpAsync();

            var input = composer.GetVisualDescendants()
                .OfType<TextBox>()
                .Single(control => control.Name == "PART_Input");
            input.Focus();
            input.CaretIndex = input.Text!.Length;
            input.SelectionStart = reverseSelection ? input.Text!.Length : 0;
            input.SelectionEnd = reverseSelection ? 0 : input.Text!.Length;

            window.KeyTextInput("x");
            window.KeyTextInput("y");

            Assert.Equal("xy", input.Text);
            Assert.Equal("xy", composer.PromptText);
            Assert.Equal(2, input.CaretIndex);
            Assert.Equal(2, input.SelectionStart);
            Assert.Equal(2, input.SelectionEnd);
            window.Close();
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    public async Task TextInput_AfterBoundDraftShrinks_KeepsSelectionWithinText(string replacement)
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            var composer = new StrataChatComposer { PromptText = "selected long draft" };
            var window = new Window { Width = 360, Height = 180, Content = composer };
            window.Show();
            await PumpAsync();

            var input = composer.GetVisualDescendants()
                .OfType<TextBox>()
                .Single(control => control.Name == "PART_Input");
            input.Focus();
            input.CaretIndex = input.Text!.Length;
            input.SelectAll();
            composer.PromptText = replacement;

            Assert.InRange(input.SelectionStart, 0, input.Text!.Length);
            Assert.InRange(input.SelectionEnd, 0, input.Text.Length);
            window.KeyTextInput("x");

            Assert.Equal(replacement + "x", input.Text);
            Assert.Equal(replacement + "x", composer.PromptText);
            window.Close();
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SendButton_SendsOnFirstPhysicalMouseClick()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            var command = new CaptureCommand();
            var sendRaised = 0;
            var composer = new StrataChatComposer
            {
                SendCommand = command,
            };
            composer.SendRequested += (_, _) => sendRaised++;

            var window = new Window
            {
                Width = 360,
                Height = 180,
                Content = composer,
            };

            window.Show();
            await PumpAsync();

            var input = composer.GetVisualDescendants()
                .OfType<TextBox>()
                .Single(control => control.Name == "PART_Input");
            var sendButton = composer.GetVisualDescendants()
                .OfType<Button>()
                .Single(control => control.Name == "PART_SendButton");

            input.Text = "send from mounted input";
            Assert.Equal("send from mounted input", composer.PromptText);

            Click(window, sendButton);
            await PumpAsync();

            Assert.Equal(1, sendRaised);
            Assert.Equal("send from mounted input", command.Parameter);

            window.Close();
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SendButton_SendsOnFirstPhysicalMouseClick_WhenAutocompleteIsOpen()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            var command = new CaptureCommand();
            var sendRaised = 0;
            var composer = new StrataChatComposer
            {
                AvailableAgents = new[]
                {
                    new StrataComposerChip("Agent One"),
                },
                SendCommand = command,
            };
            composer.SendRequested += (_, _) => sendRaised++;

            var window = new Window
            {
                Width = 520,
                Height = 260,
                Content = composer,
            };

            window.Show();
            await PumpAsync();

            var input = composer.GetVisualDescendants()
                .OfType<TextBox>()
                .Single(control => control.Name == "PART_Input");
            var sendButton = composer.GetVisualDescendants()
                .OfType<Button>()
                .Single(control => control.Name == "PART_SendButton");

            input.Text = "hello @agent";
            input.CaretIndex = input.Text.Length;
            await PumpAsync();

            var autocompletePopup = composer.GetVisualDescendants()
                .OfType<Popup>()
                .Single(control => control.Name == "PART_AutoCompletePopup");
            Assert.True(autocompletePopup.IsOpen);

            Click(window, sendButton);
            await PumpAsync();

            Assert.False(autocompletePopup.IsOpen);
            Assert.Equal(1, sendRaised);
            Assert.Equal("hello @agent", command.Parameter);

            window.Close();
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ComposerStrategy_OpensInsideAddMenu_AndOnlySelectionTouchesTheDraft()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            var toggle = new CaptureCommand();
            var send = new CaptureCommand();
            var composer = new StrataChatComposer
            {
                PromptText = "Existing draft",
                SendCommand = send,
                DraftOptionsLabel = "Strategy",
                DraftOptions = [new("parallel", "Parallel", "Delegate independent steps", static () => StrataIcons.Branch, false)],
                ToggleDraftOptionCommand = toggle,
            };
            var window = new Window { Width = 480, Height = 360, Content = composer };
            window.Show();
            try
            {
                await PumpAsync();
                var add = composer.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "PART_AddButton");
                var popup = composer.GetVisualDescendants().OfType<Popup>().Single(control => control.Name == "PART_AddPopup");
                Button? Row(string name) => popup.Child!.GetVisualDescendants().OfType<Button>().SingleOrDefault(button => button.Name == name);

                new ButtonAutomationPeer(add).Invoke();
                await PumpAsync();
                Assert.Null(Row("ComposerOptionparallel"));

                new ButtonAutomationPeer(Row("PART_DraftOptionsButton")!).Invoke();
                await PumpAsync();
                Assert.True(popup.IsOpen);
                Assert.NotNull(Row("ComposerOptionparallel"));
                Assert.Null(toggle.Parameter);

                var escape = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape };
                Row("PART_DraftOptionsBackButton")!.RaiseEvent(escape);
                await PumpAsync();
                Assert.True(escape.Handled);
                Assert.True(popup.IsOpen);
                Assert.Null(Row("ComposerOptionparallel"));

                new ButtonAutomationPeer(Row("PART_DraftOptionsButton")!).Invoke();
                await PumpAsync();
                new ButtonAutomationPeer(Row("ComposerOptionparallel")!).Invoke();
                await PumpAsync();
                Assert.False(popup.IsOpen);
                Assert.Equal("parallel", toggle.Parameter);
                Assert.Equal("Existing draft", composer.PromptText);
                Assert.Null(send.Parameter);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SlashPicker_OffersStrategiesAndSkills_AndSelectionOnlyConsumesTheToken()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            var toggle = new CaptureCommand();
            var send = new CaptureCommand();
            var skills = new System.Collections.ObjectModel.ObservableCollection<StrataComposerChip>();
            var composer = new StrataChatComposer
            {
                AvailableSkills = new[] { new StrataComposerChip("Auto"), new StrataComposerChip("Code review"),
                    new StrataComposerChip("Parallel Build") },
                SkillItems = skills,
                DraftOptionsLabel = "Strategy",
                DraftOptions =
                [
                    new("Autopilot", "Autopilot", "Keep working", static () => StrataIcons.Bolt, false),
                    new("Parallel", "Parallel", "Delegate steps", static () => StrataIcons.Branch, false),
                    new("Research", "Research", "Requires Copilot", static () => StrataIcons.Search, false, IsEnabled: false),
                ],
                ToggleDraftOptionCommand = toggle,
                SendCommand = send,
                SendWithEnter = true,
            };
            var window = new Window { Width = 600, Height = 500, Content = composer };
            window.Show();
            try
            {
                await PumpAsync();
                var input = composer.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "PART_Input");
                var popup = composer.GetVisualDescendants().OfType<Popup>().Single(p => p.Name == "PART_AutoCompletePopup");
                Border? Option(string name) => popup.Child!.GetVisualDescendants().OfType<Border>()
                    .SingleOrDefault(row => row.Name == "SlashOption" + name);
                async Task Type(string text, int caret)
                {
                    input.Text = text;
                    input.CaretIndex = caret;
                    await PumpAsync();
                    Assert.True(popup.IsOpen);
                }

                await Type("/", 1);
                Assert.NotNull(Option("Autopilot"));
                Assert.NotNull(Option("Parallel"));
                Assert.False(Option("Research")!.IsEnabled);
                Assert.Contains(popup.Child!.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "Code review");

                await Type("/res", 4);
                var enter = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter };
                input.RaiseEvent(enter);
                Assert.True(enter.Handled);
                Assert.False(popup.IsOpen);
                Assert.Null(toggle.Parameter);
                Assert.Null(send.Parameter);
                Assert.Equal("/res", composer.PromptText);

                input.Focus();
                await Type("/rese", 5);
                Assert.Same(input, window.FocusManager!.GetFocusedElement());
                window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.None, null);
                Assert.NotSame(input, window.FocusManager.GetFocusedElement());
                Assert.False(popup.IsOpen);
                Assert.Equal("/rese", composer.PromptText);

                foreach (var query in new[] { "/aut", "/auto" })
                {
                    await Type(query, query.Length);
                    Assert.NotNull(Option("Autopilot"));
                    input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
                    await PumpAsync();
                    Assert.Equal("Auto", Assert.Single(skills).Name);
                    Assert.Null(toggle.Parameter);
                    Assert.Empty(composer.PromptText!);
                    skills.Clear();
                }

                input.Focus();
                await Type("Calculate 6 /", 13);
                window.KeyPress(Key.Enter, RawInputModifiers.Shift, PhysicalKey.None, null);
                await PumpAsync();
                Assert.StartsWith("Calculate 6 /", composer.PromptText);
                Assert.EndsWith("\n", composer.PromptText);
                Assert.False(popup.IsOpen);
                Assert.Null(toggle.Parameter);
                Assert.Null(send.Parameter);

                await Type("/Original text", 1);
                input.CaretIndex = 3;
                input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
                Assert.Equal("/Original text", composer.PromptText);
                Assert.Null(toggle.Parameter);

                await Type("please /parallel keep this", 16);
                Assert.Null(Option("Autopilot"));
                Assert.NotNull(Option("Parallel"));
                input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
                await PumpAsync();
                Assert.False(popup.IsOpen);
                Assert.Equal("Parallel", toggle.Parameter);
                Assert.Equal("please  keep this", composer.PromptText);
                Assert.Equal(7, input.CaretIndex);
                Assert.Null(send.Parameter);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AltEnter_WhileBusy_ExecutesStopAndSendCommand()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            var stopAndSend = new CaptureCommand();
            var stopAndSendRaised = 0;
            var composer = new StrataChatComposer
            {
                IsBusy = true,
                SteerWhileBusy = true,
                StopAndSendCommand = stopAndSend,
            };
            composer.StopAndSendRequested += (_, _) => stopAndSendRaised++;

            var window = new Window { Width = 360, Height = 180, Content = composer };
            window.Show();
            await PumpAsync();

            var input = composer.GetVisualDescendants()
                .OfType<TextBox>()
                .Single(control => control.Name == "PART_Input");
            input.Text = "steer or abort?";
            input.Focus();
            await PumpAsync();

            var keyArgs = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Enter,
                KeyModifiers = KeyModifiers.Alt,
            };
            input.RaiseEvent(keyArgs);
            await PumpAsync();

            Assert.True(keyArgs.Handled);
            Assert.Equal(1, stopAndSendRaised);
            Assert.Equal("steer or abort?", stopAndSend.Parameter);

            window.Close();
        }, CancellationToken.None);
    }

    private static void Click(Window window, Visual target)
    {
        var topLeft = target.TranslatePoint(new Point(0, 0), window)
            ?? throw new InvalidOperationException("Target is not attached to the test window.");
        var point = topLeft + new Point(target.Bounds.Width / 2, target.Bounds.Height / 2);

        window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
    }

    private static async Task PumpAsync()
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Input);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }

    private sealed class CaptureCommand : ICommand
    {
        public object? Parameter { get; private set; }

        public event EventHandler? CanExecuteChanged
        {
            add { }
            remove { }
        }

        public bool CanExecute(object? parameter) => true;

        public void Execute(object? parameter)
        {
            Parameter = parameter;
        }
    }
}
