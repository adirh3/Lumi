using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Lumi.Services;
using StrataTheme.Controls;

namespace Lumi.Views;

/// <summary>
/// Plain ↑ in an empty message box brings back earlier prompts, as in a terminal: this chat's, newest first,
/// then the rest of its project's. ↑ and ↓ step through them; ↓ past the newest or Esc empties the box again.
/// The caret stays at the start, so even a multi-line prompt flips with one key and Enter sends it as shown.
/// Typing or moving the caret keeps the prompt and returns the arrows to the editor. A draft is never replaced.
/// </summary>
internal sealed class ComposerPromptHistory : IDisposable
{
    private readonly StrataChatComposer _composer;
    private readonly Func<IReadOnlyList<string>> _loadedPrompts;
    private readonly Func<CancellationToken, Task<IReadOnlyList<string>>> _loadStored;
    private TextBox? _input;
    private Popup? _autoComplete;
    private IReadOnlyList<string>? _stored;
    private CancellationTokenSource? _load;
    private List<string>? _entries;
    private int _index;
    private string _shown = "";

    /// <param name="loadedPrompts">The current chat's prompts in memory, newest first, including any just sent.</param>
    /// <param name="loadStored">The stored prompts that follow them, read once on the first ↑ after each <see cref="Reset"/>.</param>
    internal ComposerPromptHistory(
        StrataChatComposer composer,
        Func<IReadOnlyList<string>> loadedPrompts,
        Func<CancellationToken, Task<IReadOnlyList<string>>> loadStored)
    {
        (_composer, _loadedPrompts, _loadStored) = (composer, loadedPrompts, loadStored);
        _composer.TemplateApplied += OnTemplateApplied;
        _composer.PropertyChanged += OnComposerChanged;
        _composer.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        _composer.ApplyTemplate();
        _input = composer.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(input => input.Name == "PART_Input");
        _autoComplete = composer.GetVisualDescendants().OfType<Popup>()
            .FirstOrDefault(popup => popup.Name == "PART_AutoCompletePopup");
    }

    private void OnTemplateApplied(object? sender, TemplateAppliedEventArgs e)
    {
        _input = e.NameScope.Find<TextBox>("PART_Input");
        _autoComplete = e.NameScope.Find<Popup>("PART_AutoCompletePopup");
        _entries = null;
    }

    private void OnComposerChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == StrataChatComposer.ProjectValueProperty)
            Reset();
    }

    /// <summary>Forgets the stored prompts when the chat or its project changes.</summary>
    internal void Reset()
    {
        _load?.Cancel();
        _load = null;
        _stored = null;
        _entries = null;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.KeyModifiers != KeyModifiers.None || e.Key is not (Key.Up or Key.Down or Key.Escape)
            || _input is not { } input || !ReferenceEquals(e.Source, input)
            || _composer.IsEditing || _composer.IsRecording || _autoComplete?.IsOpen == true)
            return;

        var load = false;
        if (_entries is not { } entries || !IsBrowsing(input))
        {
            _entries = null;
            if (e.Key != Key.Up || !string.IsNullOrEmpty(input.Text))
                return;

            entries = PromptRecall.Merge(_loadedPrompts(), _stored ?? []);
            // Nothing to bring back: ↑ keeps scrolling the conversation.
            if (entries.Count == 0 && _stored is not null)
                return;

            (_entries, _index, _shown) = (entries, -1, "");
            load = _stored is null && _load is null;
        }

        if (e.Key == Key.Up)
        {
            if (_index + 1 < entries.Count)
                Show(entries[++_index]);
        }
        else if (e.Key == Key.Down && _index > 0)
        {
            Show(entries[--_index]);
        }
        else
        {
            Show("");
            _entries = null;
        }

        e.Handled = true;
        if (load)
            _ = LoadAsync();
    }

    /// <summary>Whether the box still shows the recalled prompt, unchanged and with the caret at its start.</summary>
    private bool IsBrowsing(TextBox input) => _entries is not null
        && string.Equals(input.Text ?? "", _shown, StringComparison.Ordinal)
        && input.CaretIndex == 0 && input.SelectionStart == input.SelectionEnd;

    private void Show(string text)
    {
        _composer.SetCurrentValue(StrataChatComposer.PromptTextProperty, text);
        if (_input is not { } input)
            return;

        if (!string.Equals(input.Text, text, StringComparison.Ordinal))
            input.Text = text;
        input.CaretIndex = 0;
        input.SelectionStart = 0;
        input.SelectionEnd = 0;
        _shown = input.Text ?? "";
    }

    private async Task LoadAsync()
    {
        using var load = new CancellationTokenSource();
        _load = load;
        IReadOnlyList<string> prompts = [];
        try
        {
            prompts = await _loadStored(load.Token);
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("[Composer] Prompt history failed to load: {0}", ex.GetType().Name);
        }
        finally
        {
            if (ReferenceEquals(_load, load))
                _load = null;
        }

        if (load.IsCancellationRequested)
            return;

        _stored = prompts;
        if (_entries is not { } entries)
            return;

        entries.AddRange(PromptRecall.Merge(entries, prompts).Skip(entries.Count));
        if (_index >= 0 || _input is not { } input || !IsBrowsing(input))
            return;

        // The first ↑ found nothing in memory and has waited for the stored prompts. If dictation or an edit took
        // over the box meanwhile, it keeps it; ↑ afterwards starts over with the prompts now loaded.
        if (entries.Count > 0 && !_composer.IsRecording && !_composer.IsEditing)
            Show(entries[_index = 0]);
        else
            _entries = null;
    }

    public void Dispose()
    {
        Reset();
        _composer.TemplateApplied -= OnTemplateApplied;
        _composer.PropertyChanged -= OnComposerChanged;
        _composer.RemoveHandler(InputElement.KeyDownEvent, OnKeyDown);
    }
}
