using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Lumi.ViewModels;
using StrataTheme.Controls;

namespace Lumi.Views;

/// <summary>
/// Ctrl+↑/↓ (⌥⌘↑/↓ on macOS) jumps the transcript to the previous/next user message, landing it on the
/// shell's reading line (below the header and clear of its frost) and briefly glowing it; an older
/// exchange that is only in storage is built first. The transcript rail lands the messages it maps the
/// same way.
/// It applies when nothing is focused, from the transcript,
/// or from an empty composer, where plain ↑ recalls earlier prompts first (see ComposerPromptHistory)
/// and plain ↑/↓ otherwise scroll the transcript; other focused controls and typing keep the keys.
/// </summary>
public partial class ChatView
{
    private const double UserMessageLandingSlack = 12;

    private TopLevel? _chatNavigationKeySource;
    private TranscriptTarget? _userNavTarget;
    private long _userNavGeneration;
    private bool _userNavInFlight;
    private Button? _backToMessageButton;
    private TranscriptTarget? _backToMessage;

    /// <summary>Returns -1/+1 for the previous/next user message shortcut, or 0 when the key is not one.</summary>
    internal static int GetUserMessageNavigationDirection(Key key, KeyModifiers modifiers, bool isMac)
    {
        var expected = isMac ? KeyModifiers.Meta | KeyModifiers.Alt : KeyModifiers.Control;
        if (modifiers != expected)
            return 0;

        return key switch
        {
            Key.Up => -1,
            Key.Down => 1,
            _ => 0,
        };
    }

    /// <summary>
    /// Picks the user turn to land on. <paramref name="anchorIndex"/> is the turn at the landing line;
    /// when its top is already above that line the reader is partway through it, so "previous" first
    /// returns to that turn's own start before stepping further back. Returns null when there is none.
    /// </summary>
    internal static TranscriptDocument.Row? FindUserMessageTarget(TranscriptDocument document,
        int anchorIndex, bool anchorStartsAboveLandingLine, int direction)
    {
        var first = direction < 0 && anchorStartsAboveLandingLine ? anchorIndex : anchorIndex + direction;
        return document.FindLandmark(first, direction, TranscriptLandmark.User);
    }

    private static bool IsUserTurn(TranscriptTurn turn)
        => turn.Items.Any(TranscriptRailMarks.IsUserMessage);

    private void ResetUserMessageNavigation()
    {
        SetBackToMessage(null);
        _userNavTarget = null;
        _userNavGeneration = -1;
        _userNavInFlight = false;
    }

    private void UpdateBackToMessage()
    {
        if (_transcript is { ReadingUp: true, Surface: { } surface } viewport
            && _chatShell is { IsFollowingTail: false } shell && !IsChatSurfaceLoading
            && _searchBar?.Classes.Contains("open") != true)
        {
            // Use the exchange occupying the middle of the reading area. A sliver of a
            // previous answer above a visible prompt shouldn't offer the wrong message.
            var top = viewport.Offset.Y - viewport.ContentTop;
            var height = viewport.Viewport.Height - shell.ReadingLineInset - viewport.ChromeInsets.Bottom;
            if (height > 0 && surface.Document.AtOffset(top + shell.ReadingLineInset + height / 2) is { } middle
                && surface.Document.FindLandmark(middle.Index, -1, TranscriptLandmark.User) is { } row
                && row.Top < top)
            {
                if (_backToMessage is { } current && surface.IndexOf(current) == row.Index) return;
                SetBackToMessage(row.Slot is { } slot ? TranscriptTarget.Mark(surface[slot]) : surface.Address(row));
                return;
            }
        }
        SetBackToMessage(null);
    }

    private void SetBackToMessage(TranscriptTarget? target)
    {
        if (_backToMessageButton is not { } button || _backToMessage == target) return;
        _backToMessage = target;
        ToolTip.SetTip(button, target switch
        {
            { Segment: { } segment } => TranscriptRailMarks.Preview(segment.FirstMessageStart),
            { Turn: { } turn } => TranscriptRailMarks.Describe(turn)?.Text,
            _ => null
        });
        button.IsVisible = target is not null;
    }

    private void OnBackToMessageClick(object? sender, RoutedEventArgs e)
    {
        if (_backToMessage is not { } target) return;
        var keyboard = _backToMessageButton?.Classes.Contains(":focus-visible") == true;
        _transcriptScrollViewer?.Focus(keyboard ? NavigationMethod.Tab : NavigationMethod.Unspecified);
        _ = JumpToTargetAsync(target);
    }

    private void OnBackToMessageWheel(object? sender, PointerWheelEventArgs e)
        => e.Handled = _chatShell?.ForwardWheelToTranscript(e) == true;

    private void AttachChatNavigation(TopLevel? topLevel)
    {
        if (ReferenceEquals(_chatNavigationKeySource, topLevel))
            return;

        _chatNavigationKeySource?.RemoveHandler(KeyDownEvent, OnChatNavigationKeyDown);
        _chatNavigationKeySource = topLevel;
        // On the window, not this view: when nothing is focused the key is raised on the window
        // itself and would never reach the chat view.
        _chatNavigationKeySource?.AddHandler(KeyDownEvent, OnChatNavigationKeyDown, RoutingStrategies.Tunnel);
    }

    private void OnChatNavigationKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || !IsEffectivelyVisible || _chatNavigationKeySource is MainWindow { CanNavigateChatsWithKeyboard: false }
            || _subscribedVm is not { IsChatVisible: true, IsLoadingChat: false })
            return;

        if (e.KeyModifiers == KeyModifiers.None && IsWindowWithoutFocusedControl(e.Source))
        {
            OnChatReadingKeyDown(sender, e);
            if (e.Handled)
                TryFocusTranscript();
            return;
        }

        var direction = GetUserMessageNavigationDirection(e.Key, e.KeyModifiers, OperatingSystem.IsMacOS());
        if (direction == 0 || !CanNavigateUserMessagesFrom(e.Source))
            return;

        e.Handled = true;
        _ = NavigateUserMessageAsync(direction);
    }

    /// <summary>
    /// The shortcut only applies where the reader is plainly in this chat: a window with nothing
    /// focused, a non-text control inside this transcript, or this view's empty composer. Any other
    /// focused control (sidebar, header, workspace panel, typing in a text box) keeps its own
    /// Ctrl+↑/↓ handling, since this handler tunnels from the window and would otherwise run first.
    /// </summary>
    private bool CanNavigateUserMessagesFrom(object? source)
    {
        if (IsWindowWithoutFocusedControl(source))
            return true;

        if (source is not Visual visual)
            return false;

        var textBox = visual as TextBox ?? visual.FindAncestorOfType<TextBox>();
        if (textBox is not null)
        {
            return textBox.Name == "PART_Input"
                && ReferenceEquals(textBox.FindAncestorOfType<StrataChatComposer>(), _composer)
                && string.IsNullOrEmpty(textBox.Text);
        }

        return _transcriptScrollViewer is { } transcript
            && (ReferenceEquals(transcript, visual) || transcript.IsVisualAncestorOf(visual));
    }

    private bool IsWindowWithoutFocusedControl(object? source)
        => source is null || ReferenceEquals(source, _chatNavigationKeySource);

    private async Task NavigateUserMessageAsync(int direction)
    {
        if (_subscribedVm is null || _chatShell is null || _transcriptScrollViewer is null)
            return;

        if (_transcript?.Surface is not { } surface || !TryResolveUserNavigationAnchor(surface, out var anchorIndex, out var anchorStartsAbove))
            return;

        if (FindUserMessageTarget(surface.Document, anchorIndex, anchorStartsAbove, direction) is not { } target)
        {
            if (direction > 0 && !_chatShell.IsFollowingTail)
                JumpToLatest(focusComposer: false);
            else if (!_userNavInFlight)
                ResetUserMessageNavigation();
            return;
        }

        if (surface.Address(target) is { } address)
            await JumpToTargetAsync(address);
    }

    private Task JumpToTargetAsync(TranscriptTarget target) => BeginJump() is { } jump
        ? LandOnTargetAsync(jump, target) : Task.CompletedTask;

    private async Task LandOnTargetAsync(TranscriptJump jump, TranscriptTarget target)
    {
        _userNavTarget = target;
        _userNavGeneration = jump.Generation;
        _userNavInFlight = true;
        try
        {
            IReadOnlyList<TranscriptTurn> turns;
            if (target.Segment is { } segment)
            {
                var built = target.ItemId is null
                    ? await jump.Model.TranscriptHistory.EnsureHydratedAsync(segment, () => jump.Current)
                    : await jump.Model.BuildExchangeWithFoldedStepsAsync(segment, () => jump.Current);
                if (built is null || !jump.Current) return;
                turns = built;
            }
            else turns = [target.Turn!];

            if (target.ItemId is { } itemId)
            {
                if (FindRailInput(turns, itemId) is not { } found) return;
                _userNavTarget = new(found.Turn);
                if (await jump.RealizeAsync(found.Turn, found.Item) is { } view && await jump.LandAsync(view))
                    FlashMessage(FlashTargetOf(view));
                return;
            }
            if (turns.FirstOrDefault(IsUserTurn) is not { } turn) return;
            _userNavTarget = new(turn);
            if (await jump.RealizeAsync(turn) is not { } control) return;
            var message = MessageIn(control) ?? control;
            if (await jump.LandAsync(message)) FlashMessage(message);
        }
        finally
        {
            if (_userNavGeneration == jump.Generation) _userNavInFlight = false;
        }
    }

    /// <summary>
    /// Finds where the reader is. Repeated presses continue from the last target while the viewport
    /// is still where that jump left it (or the jump is still realizing), so landings clamped at the
    /// top or bottom of the transcript never trap the reader on the same message.
    /// </summary>
    private bool TryResolveUserNavigationAnchor(TranscriptSurface turns, out int anchorIndex, out bool anchorStartsAbove)
    {
        anchorIndex = -1;
        anchorStartsAbove = false;
        if (_chatShell is null || _transcript is null || turns.Document.Count == 0)
            return false;

        if (_userNavTarget is { } last && _chatShell.ScrollGeneration == _userNavGeneration
            && turns.IndexOf(last) is { } lastIndex)
        {
            anchorIndex = lastIndex;
            return true;
        }

        // Offset already reflects the latest input even if the last frame's controls are
        // still attached. Read only the bubble's inset within the indexed turn.
        var line = _transcript.Offset.Y + _chatShell.ReadingLineInset - _transcript.ContentTop;
        if (turns.Document.AtOffset(line) is not { } row) return false;
        anchorIndex = row.Index;
        var top = row.Top;
        if (row.Slot is { } slot && _transcript.Find(turns[slot]) is { } control
            && MessageIn(control)?.TranslatePoint(default, control) is { } point)
            top += point.Y;
        anchorStartsAbove = top < line - UserMessageLandingSlack;
        return true;
    }
}
