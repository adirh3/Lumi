using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.ViewModels;
using Lumi.Views.Controls;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class TranscriptSelectionAndLifetimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClickAtTheViewportEdge_DoesNotAutoScroll(bool shift)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var root = new StackPanel();
            for (var index = 0; index < 30; index++)
                root.Children.Add(new SelectableTextBlock { Text = $"Line {index} to select.", Height = 32 });
            StrataTextSelection.SetIsSelectionScope(root, true);
            var scroll = new ScrollViewer { Height = 120, Content = root, BringIntoViewOnFocusChange = false };
            var window = new Window { Width = 640, Height = 300, Content = scroll };
            window.Show();
            try
            {
                await PumpAsync(window);
                Assert.True(scroll.Extent.Height > scroll.Viewport.Height && scroll.Viewport.Height > 0);
                if (shift)
                    StrataTextSelection.SelectAll(root.Children[0]);
                var text = (SelectableTextBlock)root.Children[3];
                var pointer = new Avalonia.Input.Pointer(
                    Avalonia.Input.Pointer.GetNextFreeId(), PointerType.Mouse, true);
                var caret = text.TextLayout.HitTestTextPosition(2);
                var point = text.TranslatePoint(new Point(caret.X + 0.1, caret.Center.Y), window)!.Value;
                text.RaiseEvent(new PointerPressedEventArgs(text, pointer, window, point, 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                    shift ? KeyModifiers.Shift : KeyModifiers.None));
                var selected = StrataTextSelection.GetSelectedText(root);
                await Task.Delay(160);
                await PumpAsync(window);
                Assert.Equal(0, scroll.Offset.Y);
                Assert.Equal(selected, StrataTextSelection.GetSelectedText(root));
                (pointer.Captured as Control ?? text).RaiseEvent(new PointerReleasedEventArgs(
                    pointer.Captured as Control ?? text, pointer, window, point, 1,
                    new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                    KeyModifiers.None, MouseButton.Left));
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectionAtTheViewportEdge_AutoScrollsAndStopsOnRelease(bool singleBlock)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var root = new StackPanel();
            if (singleBlock)
                root.Children.Add(new SelectableTextBlock
                {
                    Text = string.Join("\n", Enumerable.Range(0, 30).Select(index => $"Line {index} to select.")),
                    LineHeight = 32
                });
            else
                for (var index = 0; index < 30; index++)
                    root.Children.Add(new SelectableTextBlock { Text = $"Line {index} to select.", Height = 32 });
            StrataTextSelection.SetIsSelectionScope(root, true);
            var scroll = new ScrollViewer { Height = 120, Content = root, BringIntoViewOnFocusChange = false };
            var window = new Window { Width = 640, Height = 300, Content = scroll };
            window.Show();
            try
            {
                await PumpAsync(window);
                Assert.True(scroll.Extent.Height > scroll.Viewport.Height && scroll.Viewport.Height > 0);
                var first = (SelectableTextBlock)root.Children[0];
                first.Focus();
                var pointer = new Avalonia.Input.Pointer(
                    Avalonia.Input.Pointer.GetNextFreeId(), PointerType.Mouse, true);
                var caret = first.TextLayout.HitTestTextPosition(0);
                var start = first.TranslatePoint(new Point(caret.X + 0.1, caret.Center.Y), window)!.Value;
                var edge = scroll.TranslatePoint(new Point(20, 115), window)!.Value;
                first.RaiseEvent(new PointerPressedEventArgs(first, pointer, window, start, 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                    KeyModifiers.None));
                first.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, first, pointer, window, edge, 1,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), KeyModifiers.None));
                await Task.Delay(160);
                await PumpAsync(window);
                Assert.True(scroll.Offset.Y > 0,
                    $"Offset: {scroll.Offset}; viewport: {scroll.Viewport}; extent: {scroll.Extent}; capture: {pointer.Captured}");
                Assert.False(string.IsNullOrEmpty(StrataTextSelection.GetSelectedText(root)));
                if (singleBlock)
                    Assert.Single(StrataTextSelection.GetSelection(root));
                else
                    Assert.True(StrataTextSelection.GetSelection(root).Count > 1);
                (pointer.Captured as Control ?? first).RaiseEvent(new PointerReleasedEventArgs(
                    pointer.Captured as Control ?? first, pointer, window, edge, 2,
                    new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                    KeyModifiers.None, MouseButton.Left));
                var stopped = scroll.Offset.Y;
                await Task.Delay(60);
                Assert.Equal(stopped, scroll.Offset.Y);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SelectionAtAnInnerViewportEdge_ScrollsTheInnerContentOnly()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var rows = new StackPanel();
            for (var index = 0; index < 30; index++)
                rows.Children.Add(new SelectableTextBlock { Text = $"Row {index} to select.", Height = 32 });
            var inner = new ScrollViewer { Height = 120, Content = rows };
            var root = new StackPanel
            {
                Children = { new Border { Height = 60 }, inner, new Border { Height = 900 } }
            };
            StrataTextSelection.SetIsSelectionScope(root, true);
            var outer = new ScrollViewer { Height = 260, Content = root };
            var window = new Window { Width = 640, Height = 320, Content = outer };
            window.Show();
            try
            {
                await PumpAsync(window);
                Assert.True(inner.Extent.Height > inner.Viewport.Height && inner.Viewport.Height > 0);
                Assert.True(outer.Extent.Height > outer.Viewport.Height);
                var first = (SelectableTextBlock)rows.Children[0];
                first.Focus();
                var pointer = new Avalonia.Input.Pointer(
                    Avalonia.Input.Pointer.GetNextFreeId(), PointerType.Mouse, true);
                var caret = first.TextLayout.HitTestTextPosition(0);
                var start = first.TranslatePoint(new Point(caret.X + 0.1, caret.Center.Y), window)!.Value;
                var edge = inner.TranslatePoint(new Point(20, 115), window)!.Value;
                first.RaiseEvent(new PointerPressedEventArgs(first, pointer, window, start, 0,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
                    KeyModifiers.None));
                first.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, first, pointer, window, edge, 1,
                    new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), KeyModifiers.None));
                await Task.Delay(160);
                await PumpAsync(window);
                Assert.True(inner.Offset.Y > 0);
                Assert.Equal(0, outer.Offset.Y);
                (pointer.Captured as Control ?? first).RaiseEvent(new PointerReleasedEventArgs(
                    pointer.Captured as Control ?? first, pointer, window, edge, 2,
                    new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
                    KeyModifiers.None, MouseButton.Left));
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    private sealed class TextItem(string text) : TranscriptItem(text);

    [Fact]
    public async Task ReattachingToAnotherWindow_RebuildsOnlyCurrentItemsInTheNewRoot()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var turn = new TranscriptTurn("turn") { Items = { new TextItem("first") } };
            var row = new TranscriptTurnControl { Turn = turn };
            var first = new Window { Width = 480, Height = 320, Content = row };
            var second = new Window { Width = 560, Height = 320 };
            foreach (var window in new[] { first, second })
                window.DataTemplates.Add(new FuncDataTemplate<TextItem>((item, _) => new TextBlock { Text = item.StableId }));
            first.Show();
            try
            {
                await PumpAsync(first);
                var original = Assert.Single(row.Children);
                Assert.Same(first, TopLevel.GetTopLevel(original));
                first.Content = null;
                await PumpAsync(first);
                Assert.False(turn.IsViewportActive);
                Assert.Null(TopLevel.GetTopLevel(original));
                Assert.Null(original.DataContext);
                turn.Items.Add(new TextItem("second"));
                Assert.Empty(row.Children);

                second.Content = row;
                second.Show();
                await PumpAsync(second);
                Assert.NotSame(original, row.Children[0]);
                Assert.All(row.Children, child => Assert.Same(second, TopLevel.GetTopLevel(child)));
                var firstItem = row.Children[0];
                turn.Items.Move(0, 1);
                Assert.Same(firstItem, row.Children[1]);
                turn.Items.Add(new TextItem("third"));
                Assert.Equal(["second", "first", "third"], row.Children.Cast<TextBlock>().Select(text => text.Text));
                row.Turn = new TranscriptTurn("next") { Items = { new TextItem("replacement") } };
                turn.Items.Clear();
                Assert.False(turn.IsViewportActive);
                Assert.Equal("replacement", Assert.IsType<TextBlock>(Assert.Single(row.Children)).Text);
            }
            finally
            {
                second.Close();
                first.Close();
            }
            Assert.Empty(row.Children);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task ActiveMarkdownRemovalAndDetach_ReleaseOnlyTheDepartingRenderer()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(async () =>
        {
            var turn = new TranscriptTurn("markdown") { Items = { new TextItem("**first**"), new TextItem("**second**") } };
            var row = new TranscriptTurnControl { Turn = turn };
            var window = new Window { Width = 480, Height = 320, Content = row };
            window.DataTemplates.Add(new FuncDataTemplate<TextItem>((item, _) =>
                new TranscriptTextContent { Text = item.StableId }));
            window.Show();
            try
            {
                await PumpAsync(window);
                var renderers = row.GetVisualDescendants().OfType<StrataMarkdown>().ToArray();
                Assert.Equal(2, renderers.Length);
                Assert.All(renderers, body => Assert.NotEmpty(body.GetVisualDescendants().OfType<SelectableTextBlock>()));
                turn.Items.RemoveAt(0);
                await PumpAsync(window);
                Assert.Same(renderers[1], Assert.Single(row.GetVisualDescendants().OfType<StrataMarkdown>()));
                Assert.Empty(renderers[0].GetVisualDescendants().OfType<SelectableTextBlock>());
                Assert.NotEmpty(renderers[1].GetVisualDescendants().OfType<SelectableTextBlock>());
                window.Content = null;
                await PumpAsync(window);
                Assert.Empty(row.Children);
                Assert.Empty(renderers[1].GetVisualDescendants().OfType<SelectableTextBlock>());
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    private static async Task PumpAsync(Window window)
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        window.UpdateLayout();
    }
}
