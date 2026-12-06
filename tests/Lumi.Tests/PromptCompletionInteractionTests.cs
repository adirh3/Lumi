using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Views;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class PromptCompletionInteractionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Completion_FillsTheDraftWithoutSending(bool useKeyboard)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            var composer = new StrataChatComposer();
            var accept = useKeyboard ? null : new Button
            {
                IsVisible = false, Focusable = false, Width = 64, Height = 48,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top
            };
            var sends = 0;
            composer.SendRequested += (_, _) => sends++;
            var window = new Window
            {
                Width = 480,
                Height = 250,
                Content = composer
            };
            using var completion = new ComposerPromptCompletion(composer, (prefix, _) =>
                Task.FromResult<string?>(prefix == "review" ? "Review api changes" : null), touchAccept: accept);
            window.Show();
            try
            {
                composer.ApplyTemplate();
                var input = composer.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "PART_Input");
                var originalMargin = input.Margin;
                var ghost = composer.GetVisualDescendants().OfType<TextBlock>().Single(box => box.Name == "PromptCompletionGhost");
                input.Focus();
                window.KeyTextInput("review");
                Assert.True(WaitUntil(() => ghost.IsEffectivelyVisible), "The inline completion did not appear.");
                Assert.Equal(" api changes", ghost.Text);
                Assert.Same(input.GetVisualAncestors().First(v => v is Panel { Name: "PART_InputPanel" }),
                    ghost.GetVisualAncestors().First(v => v is Panel { Name: "PART_InputPanel" }));
                window.UpdateLayout();
                var editorText = input.GetVisualDescendants().OfType<TextPresenter>().Single();
                var caret = editorText.TextLayout.HitTestTextPosition("review".Length);
                var ghostStart = ghost.TranslatePoint(default, editorText)!.Value;
                Assert.InRange(ghostStart.X - caret.X, 0, 3);
                Assert.InRange(ghostStart.Y - caret.Y, -2, 2);
                Assert.Equal("review", composer.PromptText);

                if (useKeyboard)
                {
                    input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
                    Assert.False(ghost.IsEffectivelyVisible);
                    input.SelectAll();
                    window.KeyTextInput("review ");
                    Dispatcher.UIThread.RunJobs();
                    input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Back });
                    Assert.True(WaitUntil(() => ghost.IsEffectivelyVisible), "Editing should restore completion.");
                }

                window.KeyTextInput(" API");
                Dispatcher.UIThread.RunJobs();
                Assert.True(ghost.IsEffectivelyVisible, "A match should stay visible as the user types into it.");
                Assert.Equal(" changes", ghost.Text);

                if (useKeyboard)
                {
                    input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Tab });
                }
                else
                {
                    window.UpdateLayout();
                    Assert.True(accept!.IsVisible);
                    var panel = Assert.IsAssignableFrom<Panel>(accept.GetVisualParent());
                    Assert.Equal("PART_InputPanel", panel.Name);
                    var acceptStart = accept.TranslatePoint(default, panel)!.Value.X;
                    var editorEnd = input.TranslatePoint(new Point(input.Bounds.Width, 0), panel)!.Value.X;
                    Assert.True(editorEnd <= acceptStart + 0.1);
                    var target = accept.TranslatePoint(new Point(accept.Bounds.Width / 2, accept.Bounds.Height / 2), window)!.Value;
                    window.MouseDown(target, MouseButton.Left);
                    window.MouseUp(target, MouseButton.Left);
                }

                Assert.Equal("review API changes", composer.PromptText);
                Assert.False(ghost.IsEffectivelyVisible);
                Assert.True(input.IsFocused);
                Assert.Equal(originalMargin, input.Margin);
                Assert.Equal(0, sends);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task Completion_ReservesTheWholeTabKeyWhenTheSuggestionIsTrimmed()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            var composer = new StrataChatComposer();
            using var completion = new ComposerPromptCompletion(composer,
                (_, _) => Task.FromResult<string?>("Review the current changes and run the full test suite"));
            var window = new Window { Width = 480, Height = 250, Content = composer };
            window.Show();
            try
            {
                var input = composer.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "PART_Input");
                var tab = composer.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PromptCompletionTab");
                var label = tab.GetVisualDescendants().OfType<TextBlock>().Single();
                var ghost = composer.GetVisualDescendants().OfType<TextBlock>().Single(b => b.Name == "PromptCompletionGhost");
                input.Width = 280;
                label.FontSize = 16;
                input.Focus();
                window.KeyTextInput("Review");
                Assert.True(WaitUntil(() => tab.IsEffectivelyVisible));
                window.UpdateLayout();

                Assert.True(label.TextLayout.Width <= label.Bounds.Width + 0.5);
                Assert.Contains(ghost.TextLayout.TextLines, line => line.HasCollapsed);
                Assert.True(ghost.Bounds.Right < tab.Bounds.Left);
                var right = tab.TranslatePoint(new Point(tab.Bounds.Width, 0), input)!.Value.X;
                Assert.True(right <= input.Bounds.Width - input.Padding.Right + 0.5);

                input.Width -= ghost.Bounds.Width;
                window.UpdateLayout();
                Assert.False(tab.IsEffectivelyVisible);
                Assert.False(ghost.IsEffectivelyVisible);
                input.Width = 280;
                window.UpdateLayout();
                Assert.True(tab.IsEffectivelyVisible);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task MobileCompletion_LeavesItsTapTargetOutsideTheNativeEditorSurface()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            var originalMargin = new Thickness(2);
            var native = new NativeEditor { Margin = originalMargin, MinHeight = 48 };
            var composer = new StrataChatComposer { EditorContent = native };
            var accept = new Button
            {
                IsVisible = false, Focusable = false, Width = 64, Height = 48,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top
            };
            using var completion = new ComposerPromptCompletion(composer,
                (_, _) => Task.FromResult<string?>("Review the current changes"),
                touchAccept: accept, nativeCaretAtEnd: () => true,
                showNativeSuffix: _ => { }, nativeSuffixFits: () => false);
            var window = new Window { Width = 360, Height = 250, Content = composer };
            window.Show();
            try
            {
                composer.PromptText = "Review";
                Assert.True(WaitUntil(() => accept.IsVisible));
                window.UpdateLayout();
                var editorEnd = native.TranslatePoint(new Point(native.Bounds.Width, 0), window)!.Value.X;
                var acceptStart = accept.TranslatePoint(default, window)!.Value.X;
                Assert.True(editorEnd <= acceptStart + 0.1);
                Assert.False(accept.IsEnabled);
                Assert.False(accept.IsHitTestVisible);
                Assert.Equal(0, accept.Opacity);

                composer.PromptText = "";
                Assert.True(WaitUntil(() => !accept.IsVisible));
                Assert.Equal(originalMargin, native.Margin);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PromptHistory_UpBringsBackEarlierPromptsAndEnterSendsTheOneShown()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            const string multiLine = "Fix the build\nthen run the tests";
            var composer = new StrataChatComposer();
            string? sent = null;
            composer.SendRequested += (_, _) => sent = composer.PromptText;
            var window = new Window { Width = 480, Height = 250, Content = composer };
            using var history = new ComposerPromptHistory(composer,
                () => ["Continue", multiLine],
                _ => Task.FromResult<IReadOnlyList<string>>(["continue ", "Open the PR"]));
            window.Show();
            try
            {
                var input = composer.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "PART_Input");
                input.Focus();

                Press(window, Key.Up);
                Assert.Equal("Continue", composer.PromptText);
                Assert.Equal(0, input.CaretIndex);
                // A multi-line prompt flips with one key either way: the caret stays at its start.
                Press(window, Key.Up);
                Assert.Equal(multiLine, composer.PromptText);
                Press(window, Key.Up);
                Assert.Equal("Open the PR", composer.PromptText);
                Press(window, Key.Up);
                Assert.Equal("Open the PR", composer.PromptText);
                Press(window, Key.Down);
                Assert.Equal(multiLine, composer.PromptText);
                Press(window, Key.Down);
                Assert.Equal("Continue", composer.PromptText);
                Press(window, Key.Down);
                Assert.Equal("", composer.PromptText);

                Press(window, Key.Up);
                Press(window, Key.Up);
                Press(window, Key.Escape);
                Assert.Equal("", composer.PromptText);

                Press(window, Key.Up);
                Press(window, Key.Enter);
                Assert.Equal("Continue", sent);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PromptHistory_LeavesDraftsEditsAndEditModeToTheEditor()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            var composer = new StrataChatComposer();
            var window = new Window { Width = 480, Height = 250, Content = composer };
            using var history = new ComposerPromptHistory(composer,
                () => ["Continue"], _ => Task.FromResult<IReadOnlyList<string>>([]));
            window.Show();
            try
            {
                var input = composer.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "PART_Input");
                input.Focus();
                window.KeyTextInput("draft");
                Press(window, Key.Up);
                Assert.Equal("draft", composer.PromptText);

                input.Clear();
                Press(window, Key.Up);
                window.KeyTextInput("Please ");
                Press(window, Key.Down);
                Assert.Equal("Please Continue", composer.PromptText);

                input.Clear();
                Press(window, Key.Up);
                Press(window, Key.End);
                Press(window, Key.Up);
                Press(window, Key.Escape);
                Assert.Equal("Continue", composer.PromptText);

                input.Clear();
                composer.IsEditing = true;
                Press(window, Key.Up);
                Assert.Equal("", composer.PromptText);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task PromptHistory_WaitsForStoredPromptsAndLeavesTheArrowsAloneWithoutAny()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            var composer = new StrataChatComposer();
            var window = new Window { Width = 480, Height = 250, Content = composer };
            var stored = new TaskCompletionSource<IReadOnlyList<string>>();
            using var history = new ComposerPromptHistory(composer, () => [], _ => stored.Task);
            window.Show();
            try
            {
                var input = composer.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "PART_Input");
                input.Focus();

                Assert.True(RaiseKey(input, Key.Up).Handled);
                Assert.True(string.IsNullOrEmpty(composer.PromptText));
                stored.SetResult(["Open the PR"]);
                Assert.True(WaitUntil(() => composer.PromptText == "Open the PR"), "The stored prompt did not appear.");

                // ↓ while the first ↑ still waits leaves the box empty.
                history.Reset();
                input.Clear();
                stored = new TaskCompletionSource<IReadOnlyList<string>>();
                RaiseKey(input, Key.Up);
                RaiseKey(input, Key.Down);
                stored.SetResult(["Open the PR"]);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("", composer.PromptText);

                // With nothing to bring back, ↑ stays free for the chat to scroll.
                history.Reset();
                stored = new TaskCompletionSource<IReadOnlyList<string>>();
                stored.SetResult([]);
                RaiseKey(input, Key.Up);
                Assert.False(RaiseKey(input, Key.Up).Handled);
                Assert.False(RaiseKey(input, Key.Down).Handled);
                Assert.Equal("", composer.PromptText);

                // Dictation started while the first ↑ waits keeps the box for the spoken words.
                history.Reset();
                stored = new TaskCompletionSource<IReadOnlyList<string>>();
                RaiseKey(input, Key.Up);
                composer.IsRecording = true;
                stored.SetResult(["Open the PR"]);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal("", composer.PromptText);
                composer.IsRecording = false;
                RaiseKey(input, Key.Up);
                Assert.Equal("Open the PR", composer.PromptText);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    private static void Press(Window window, Key key)
    {
        window.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null);
        Dispatcher.UIThread.RunJobs();
    }

    private static KeyEventArgs RaiseKey(TextBox input, Key key)
    {
        var args = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key };
        input.RaiseEvent(args);
        Dispatcher.UIThread.RunJobs();
        return args;
    }

    private sealed class NativeEditor : Border, IStrataComposerEditor
    {
        public int CaretIndex => 6;
        public void FocusAt(int caretIndex) { }
        public void FocusAtEnd() { }
    }

    private static bool WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(1);
        }
        return condition();
    }
}
