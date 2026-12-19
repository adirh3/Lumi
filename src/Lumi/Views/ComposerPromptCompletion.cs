using System;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Remote.Protocol;
using StrataTheme.Controls;

namespace Lumi.Views;

internal sealed class ComposerPromptCompletion : IDisposable
{
    private readonly StrataChatComposer _composer;
    private readonly Button? _touchAccept;
    private readonly Canvas _ghostLayer;
    private readonly TextBlock _suffix;
    private readonly Border? _tab;
    private readonly Func<string, CancellationToken, Task<string?>> _find;
    private readonly Func<bool>? _nativeCaretAtEnd;
    private readonly Func<TextBox, string, bool>? _overlayCaretAtEnd;
    private readonly Action<string?>? _showNativeSuffix;
    private readonly Func<bool>? _nativeSuffixFits;
    private readonly Func<bool>? _canShow;
    private TextBox? _input;
    private Control? _insetEditor;
    private Thickness _originalMargin;
    private CancellationTokenSource? _request;
    private string? _prefix;
    private string? _completion;
    private bool _refreshQueued;
    private bool _disposed;

    internal ComposerPromptCompletion(
        StrataChatComposer composer,
        Func<string, CancellationToken, Task<string?>> find,
        Button? touchAccept = null, Func<bool>? nativeCaretAtEnd = null,
        Func<TextBox, string, bool>? overlayCaretAtEnd = null,
        Action<string?>? showNativeSuffix = null, Func<bool>? nativeSuffixFits = null, Func<bool>? canShow = null)
    {
        (_composer, _find, _touchAccept, _nativeCaretAtEnd, _showNativeSuffix, _canShow) =
            (composer, find, touchAccept, nativeCaretAtEnd, showNativeSuffix, canShow);
        _overlayCaretAtEnd = overlayCaretAtEnd;
        _nativeSuffixFits = nativeSuffixFits;
        _ghostLayer = new Canvas
        {
            IsVisible = false,
            IsHitTestVisible = false,
            ClipToBounds = true,
            FlowDirection = FlowDirection.LeftToRight
        };
        _suffix = new TextBlock
        {
            Name = "PromptCompletionGhost",
            TextTrimming = TextTrimming.CharacterEllipsis,
            [!TextBlock.ForegroundProperty] = _ghostLayer.GetResourceObservable("Brush.TextTertiary").ToBinding(),
        };
        _ghostLayer.Children.Add(_suffix);
        if (touchAccept is null)
        {
            var foreground = _ghostLayer.GetResourceObservable("Brush.TextSecondary");
            _tab = new Border
            {
                Name = "PromptCompletionTab",
                MinHeight = 20,
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(5, 1, 6, 1),
                BorderThickness = new Thickness(1),
                [!Border.BackgroundProperty] = _ghostLayer.GetResourceObservable("Brush.PickerTile").ToBinding(),
                [!Border.BorderBrushProperty] = _ghostLayer.GetResourceObservable("Brush.PickerTileBorder").ToBinding(),
                Child = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 3,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new StrataLineIcon
                        {
                            Data = StreamGeometry.Parse("M3 12h13 M10 6l6 6-6 6 M21 5v14"),
                            Width = 13, Height = 13, StrokeThickness = 2,
                            [!StrataLineIcon.ForegroundProperty] = foreground.ToBinding(),
                        },
                        new TextBlock
                        {
                            Text = "Tab",
                            FontSize = 11,
                            FontWeight = FontWeight.SemiBold,
                            VerticalAlignment = VerticalAlignment.Center,
                            [!TextBlock.ForegroundProperty] = foreground.ToBinding(),
                        }
                    },
                },
            };
            _ghostLayer.Children.Add(_tab);
        }
        _composer.TemplateApplied += OnTemplateApplied;
        _composer.PropertyChanged += OnComposerChanged;
        _composer.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        if (_touchAccept is not null)
            _touchAccept.Click += OnClick;
        _composer.ApplyTemplate();
        AttachEditor(
            composer.GetVisualDescendants().OfType<Panel>().FirstOrDefault(panel => panel.Name == "PART_InputPanel"),
            composer.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(input => input.Name == "PART_Input"));
    }

    private void OnTemplateApplied(object? sender, TemplateAppliedEventArgs e)
    {
        AttachEditor(e.NameScope.Find<Panel>("PART_InputPanel"), e.NameScope.Find<TextBox>("PART_Input"));
        Reset();
    }

    private void AttachEditor(Panel? panel, TextBox? input)
    {
        if (!ReferenceEquals(_ghostLayer.Parent, panel))
        {
            if (_ghostLayer.Parent is Panel previous)
            {
                previous.Children.Remove(_ghostLayer);
                if (_touchAccept is not null)
                    previous.Children.Remove(_touchAccept);
            }
            if (panel is not null)
            {
                panel.Children.Add(_ghostLayer);
                if (_touchAccept is not null)
                    panel.Children.Add(_touchAccept);
            }
        }
        ObserveInput(input);
        UpdateEditorInset();
    }

    private void ObserveInput(TextBox? input)
    {
        if (ReferenceEquals(input, _input))
            return;
        if (_input is not null)
        {
            _input.PropertyChanged -= OnInputChanged;
            _input.Classes.CollectionChanged -= OnInputClassesChanged;
        }
        _input = input;
        if (_input is not null)
        {
            _input.PropertyChanged += OnInputChanged;
            _input.Classes.CollectionChanged += OnInputClassesChanged;
        }
    }

    private void OnInputChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == InputElement.IsFocusedProperty || e.Property == TextBox.TextProperty
            || e.Property == TextBox.CaretIndexProperty
            || e.Property == TextBox.SelectionStartProperty || e.Property == TextBox.SelectionEndProperty)
            Refresh();
    }

    private void OnInputClassesChanged(object? sender, NotifyCollectionChangedEventArgs e) => Refresh();

    private void OnComposerChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == StrataChatComposer.ProjectValueProperty)
            Reset();
        else if (e.Property == StrataChatComposer.PromptTextProperty || e.Property == StrataChatComposer.IsEditingProperty
            || e.Property == StrataChatComposer.IsRecordingProperty || e.Property == Visual.IsVisibleProperty)
            Refresh();
        else if (e.Property == StrataChatComposer.EditorContentProperty)
            Reset();
    }

    internal void Reset()
    {
        _request?.Cancel();
        _prefix = null;
        Show(null);
        Refresh();
    }

    internal void Refresh()
    {
        if (_disposed || _refreshQueued)
            return;
        _refreshQueued = true;
        // Text, selection and native-editor bindings settle separately on the same keystroke.
        Dispatcher.UIThread.Post(() =>
        {
            _refreshQueued = false;
            var prefix = ReadPrefix();
            if (string.Equals(_prefix, prefix, StringComparison.Ordinal))
            {
                if (_completion is not null && _composer.EditorContent is IStrataComposerEditor
                    && _nativeSuffixFits is not null)
                    SetTouchAcceptVisible(_nativeSuffixFits());
                return;
            }
            _request?.Cancel();
            // A winning match still wins as the prefix narrows into it.
            var continuesMatch = prefix is not null && _prefix is { } previous
                && prefix.StartsWith(previous, StringComparison.Ordinal) && _completion is { } current
                && RemotePromptCompletion.Extends(current, prefix);
            _prefix = prefix;
            if (continuesMatch)
            {
                UpdatePresentation();
                return;
            }

            Show(null);
            if (prefix is not null)
                _ = FindAsync(prefix);
        }, DispatcherPriority.Input);
    }

    private string? ReadPrefix()
    {
        if (_disposed || !_composer.IsEffectivelyVisible || _composer.IsEditing || _composer.IsRecording
            || _composer.Classes.Contains(":fill-in-next") || _canShow?.Invoke() == false
            || _composer.PromptText is not { } text || !RemotePromptCompletion.CanComplete(text))
            return null;

        if (_composer.EditorContent is IStrataComposerEditor)
            return _nativeCaretAtEnd?.Invoke() == true ? text : null;

        if (_input is not { } input || !string.Equals(input.Text, text, StringComparison.Ordinal))
            return null;

        if (input.Classes.Contains("native-input-overlay"))
            return input.Classes.Contains("native-completion-ready")
                && _overlayCaretAtEnd?.Invoke(input, text) == true ? text : null;

        return input.IsFocused
            && input.SelectionStart == input.SelectionEnd && input.CaretIndex == text.Length ? text : null;
    }

    private async Task FindAsync(string prefix)
    {
        using var request = new CancellationTokenSource();
        _request = request;
        try
        {
            await Task.Delay(250, request.Token);
            if (!string.Equals(ReadPrefix(), prefix, StringComparison.Ordinal))
                return;

            var match = await _find(prefix, request.Token);
            if (!request.IsCancellationRequested && match is not null
                && string.Equals(ReadPrefix(), prefix, StringComparison.Ordinal)
                && RemotePromptCompletion.Extends(match, prefix))
                Show(prefix + match[prefix.Length..]);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("[Composer] Prompt completion failed: {0}", ex.GetType().Name);
        }
        finally
        {
            if (ReferenceEquals(_request, request))
                _request = null;
        }
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.KeyModifiers != KeyModifiers.None || !ReferenceEquals(e.Source, _input)
            || !CanAccept())
            return;

        if (e.Key == Key.Tab)
            Accept();
        else if (e.Key == Key.Escape)
            Show(null);
        else
            return;
        e.Handled = true;
    }

    private void OnClick(object? sender, RoutedEventArgs e)
    {
        if (CanAccept())
            Accept();
    }

    private bool CanAccept() => _completion is not null && (_touchAccept?.IsHitTestVisible ?? _ghostLayer.IsVisible)
        && string.Equals(ReadPrefix(), _prefix, StringComparison.Ordinal);

    private void Accept()
    {
        if (_completion is not { } completion || _prefix is not { } prefix)
            return;

        Show(null);
        _prefix = string.Concat(prefix, completion.AsSpan(prefix.Length));
        _composer.SetCurrentValue(StrataChatComposer.PromptTextProperty, _prefix);
        _composer.FocusInputAtEnd();
    }

    private void Show(string? completion)
    {
        _completion = completion;
        if (_touchAccept is { } button)
        {
            AutomationProperties.SetName(button, completion);
            button.IsVisible = completion is not null;
            SetTouchAcceptVisible(false);
            UpdateEditorInset();
        }
        UpdatePresentation();
    }

    private void UpdateEditorInset()
    {
        var editor = _touchAccept is { IsVisible: true, Parent: not null }
            ? _composer.EditorContent as Control ?? _input
            : null;
        if (ReferenceEquals(_insetEditor, editor))
            return;

        _insetEditor?.SetCurrentValue(Layoutable.MarginProperty, _originalMargin);
        _insetEditor = editor;
        if (editor is null || _touchAccept is null)
            return;

        // Keep the button clear of the actual editor, including Android's native surface.
        _touchAccept.Measure(Size.Infinity);
        _originalMargin = editor.Margin;
        editor.SetCurrentValue(Layoutable.MarginProperty, new Thickness(_originalMargin.Left,
            _originalMargin.Top, _originalMargin.Right + _touchAccept.DesiredSize.Width, _originalMargin.Bottom));
    }

    private void UpdatePresentation()
    {
        var suffix = _prefix is { } prefix && _completion is { } completion
            ? completion[prefix.Length..]
            : null;
        _ghostLayer.LayoutUpdated -= OnGhostLayoutUpdated;
        if (suffix is not null)
            _ghostLayer.LayoutUpdated += OnGhostLayoutUpdated;

        if (_showNativeSuffix is not null && _composer.EditorContent is IStrataComposerEditor)
        {
            _showNativeSuffix(suffix);
            SetTouchAcceptVisible(suffix is not null && _nativeSuffixFits?.Invoke() == true);
            return;
        }
        _suffix.Text = suffix;
        PositionGhost();
    }

    private void OnGhostLayoutUpdated(object? sender, EventArgs e)
    {
        if (_composer.EditorContent is IStrataComposerEditor && _nativeSuffixFits is not null)
            SetTouchAcceptVisible(_nativeSuffixFits());
        else if (_suffix.Text is not null)
            PositionGhost();
    }

    private void PositionGhost()
    {
        if (_suffix.Text is null || _input is not { } input
            || input.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault() is not { } presenter
            || _prefix is not { } prefix || !string.Equals(presenter.Text, prefix, StringComparison.Ordinal)
            || input.TranslatePoint(default, _ghostLayer) is not { } inputOrigin
            || input.TranslatePoint(new Point(input.Bounds.Width, 0), _ghostLayer) is not { } inputEnd)
        {
            SetGhostVisible(false);
            return;
        }

        var caret = presenter.TextLayout.HitTestTextPosition(prefix.Length);
        if (presenter.TranslatePoint(caret.TopLeft, _ghostLayer) is not { } position)
        {
            SetGhostVisible(false);
            return;
        }

        // The text presenter can be translated by scrolling or mirrored by the input's flow.
        var rtl = input.FlowDirection == FlowDirection.RightToLeft;
        var edge = rtl ? Math.Min(inputOrigin.X, inputEnd.X) + input.Padding.Left
            : Math.Max(inputOrigin.X, inputEnd.X) - input.Padding.Right;
        const double caretGap = 1;
        const double tabGap = 8;
        var available = (rtl ? position.X - edge : edge - position.X) - caretGap;
        _tab?.Measure(Size.Infinity);
        var tabSpace = _tab is null ? 0 : _tab.DesiredSize.Width + tabGap;
        if (position.Y < inputOrigin.Y || position.Y + caret.Height > inputOrigin.Y + input.Bounds.Height
            || available - tabSpace < 24)
        {
            SetGhostVisible(false);
            return;
        }

        _suffix.FontFamily = input.FontFamily;
        _suffix.FontSize = input.FontSize;
        _suffix.FontWeight = input.FontWeight;
        _suffix.FontStyle = input.FontStyle;
        _suffix.FlowDirection = input.FlowDirection;
        SetGhostVisible(true);
        _suffix.MaxWidth = available - tabSpace;
        _suffix.Measure(Size.Infinity);
        var left = rtl ? position.X - caretGap - _suffix.DesiredSize.Width : position.X + caretGap;
        Canvas.SetLeft(_suffix, left);
        Canvas.SetTop(_suffix, position.Y + (caret.Height - _suffix.DesiredSize.Height) / 2);
        if (_tab is { } tab)
        {
            Canvas.SetLeft(tab, rtl ? left - tabSpace : left + _suffix.DesiredSize.Width + tabGap);
            Canvas.SetTop(tab, position.Y + (caret.Height - tab.DesiredSize.Height) / 2);
        }
    }

    private void SetGhostVisible(bool visible)
    {
        // Hide the layer, not the keycap: it must still measure at its natural width before showing.
        _ghostLayer.IsVisible = visible;
        SetTouchAcceptVisible(visible);
    }

    private void SetTouchAcceptVisible(bool visible)
    {
        if (_touchAccept is not { } button)
            return;

        // Keep the reserved inset until this match changes, so hiding the pill cannot
        // widen the editor and make it appear again on the very next layout pass.
        button.Opacity = visible ? 1 : 0;
        button.IsHitTestVisible = visible;
        button.IsEnabled = visible;
    }

    public void Dispose()
    {
        _disposed = true;
        _request?.Cancel();
        Show(null);
        AttachEditor(null, null);
        _composer.TemplateApplied -= OnTemplateApplied;
        _composer.PropertyChanged -= OnComposerChanged;
        _composer.RemoveHandler(InputElement.KeyDownEvent, OnKeyDown);
        if (_touchAccept is not null)
            _touchAccept.Click -= OnClick;
        _ghostLayer.LayoutUpdated -= OnGhostLayoutUpdated;
    }
}
