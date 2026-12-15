using System;
using System.Collections.Generic;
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
    private TranscriptTurn? _userNavTarget;
    private double _userNavLandingOffset = double.NaN;
    private bool _userNavInFlight;
    private int _userNavVersion;

    /// <summary>Where a jump lands a user message: the shell's reading line (see <see cref="StrataChatShell.ReadingLineGap"/>).</summary>
    private double UserMessageLandingInset => _chatShell?.ReadingLineInset ?? 64;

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
    /// returns to that turn's own start before stepping further back. Returns -1 when there is none.
    /// </summary>
    internal static int FindUserMessageTarget(
        IReadOnlyList<bool> isUserTurn,
        int anchorIndex,
        bool anchorStartsAboveLandingLine,
        int direction)
    {
        if (isUserTurn.Count == 0 || direction == 0)
            return -1;

        anchorIndex = Math.Clamp(anchorIndex, 0, isUserTurn.Count - 1);
        if (direction < 0)
        {
            for (var i = anchorStartsAboveLandingLine ? anchorIndex : anchorIndex - 1; i >= 0; i--)
            {
                if (isUserTurn[i])
                    return i;
            }

            return -1;
        }

        for (var i = anchorIndex + 1; i < isUserTurn.Count; i++)
        {
            if (isUserTurn[i])
                return i;
        }

        return -1;
    }

    // An older exchange that is only in storage stands in for the user message it starts with.
    private static bool IsUserTurn(TranscriptTurn turn)
        => turn.Items.Any(TranscriptRailMarks.IsUserMessage) || ChatViewModel.StandsInForUserMessage(turn);

    private void ResetUserMessageNavigation()
    {
        _userNavVersion++;
        _userNavTarget = null;
        _userNavLandingOffset = double.NaN;
        _userNavInFlight = false;
    }

    /// <summary>Where a realized turn's message (or the turn itself) is in the transcript's viewport: what a jump lands.</summary>
    private double? GetLandingY(TranscriptTurn turn)
    {
        var control = FindRealizedTurnControl(turn.StableId);
        var landing = (Control?)control?.GetVisualDescendants().OfType<StrataChatMessage>().FirstOrDefault() ?? control;
        return _transcriptScrollViewer is { } viewer && landing?.TranslatePoint(default, viewer) is { } point ? point.Y : null;
    }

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
        if (e.Handled || !IsEffectivelyVisible)
            return;

        if (e.KeyModifiers == KeyModifiers.None && e.Key is Key.PageUp or Key.PageDown
            && IsWindowWithoutFocusedControl(e.Source)
            && _chatNavigationKeySource is not MainWindow { CanNavigateChatsWithKeyboard: false }
            && _subscribedVm is { IsChatVisible: true, IsLoadingChat: false })
        {
            PageTranscriptByKeyboard(e);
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
        if (_subscribedVm is not { } vm || _chatShell is null || _transcriptScrollViewer is null)
            return;

        var turns = vm.TranscriptTurns;
        if (!TryResolveUserNavigationAnchor(turns, out var anchorIndex, out var anchorStartsAbove))
            return;

        var isUserTurn = turns.Select(IsUserTurn).ToArray();
        var targetIndex = FindUserMessageTarget(isUserTurn, anchorIndex, anchorStartsAbove, direction);
        var version = ++_userNavVersion;
        if (targetIndex < 0)
        {
            _userNavTarget = null;
            _userNavInFlight = false;
            if (direction > 0 && !_chatShell.IsFollowingTail)
                JumpToLatest(focusComposer: false);
            return;
        }

        var turn = turns[targetIndex];
        await LandOnUserTurnAsync(vm, turn, version);
    }

    /// <summary>
    /// Lands a user turn the reader picked on the transcript rail, exactly as Ctrl+↑/↓ lands one, so
    /// the keys then continue from it.
    /// </summary>
    private Task JumpToUserTurnAsync(TranscriptTurn turn)
    {
        if (_subscribedVm is not { } vm || _chatShell is null || _transcriptScrollViewer is null)
            return Task.CompletedTask;

        return LandOnUserTurnAsync(vm, turn, ++_userNavVersion);
    }

    /// <summary>
    /// Lands a user turn's message just below the header and glows it; an older exchange that is only in
    /// storage is built first.
    /// </summary>
    private async Task LandOnUserTurnAsync(ChatViewModel vm, TranscriptTurn turn, int version)
    {
        _userNavTarget = turn;
        _userNavInFlight = true;
        try
        {
            if (ChatViewModel.StandsInForUserMessage(turn))
            {
                // Build the exchange first, then land on its user message.
                var built = await vm.BuildHistoryExchangeAsync(turn);
                if (version != _userNavVersion || built?.FirstOrDefault(IsUserTurn) is not { } userTurn)
                    return;

                turn = userTurn;
                _userNavTarget = turn;
            }

            var control = await EnsureTurnRealizedAsync(turn, settleContent: false);
            if (version != _userNavVersion || control is null || _chatShell is null || _transcriptScrollViewer is null)
                return;

            var message = control.GetVisualDescendants().OfType<StrataChatMessage>().FirstOrDefault();
            // Glow in the same frame as the first scroll, not after the corrections below.
            if (message is not null)
                FlashMessage(message);

            await LandOnReadingLineAsync(vm, version, () => GetLandingY(turn));
        }
        finally
        {
            if (version == _userNavVersion)
                _userNavInFlight = false;
        }
    }

    /// <summary>
    /// Scrolls what <paramref name="getLandingY"/> finds (its top in the transcript's viewport) onto the
    /// reading line, and records where the jump left the transcript so Ctrl+↑/↓ go on from it. Returns
    /// false when a newer jump took over, or the target is gone.
    /// </summary>
    private async Task<bool> LandOnReadingLineAsync(ChatViewModel vm, int version, Func<double?> getLandingY)
    {
        if (_chatShell is null)
            return false;

        // Realizing the target and its neighbours re-measures them, shifting the target after the
        // first scroll; re-measure and correct until it settles on the landing line. Older exchanges
        // around the target are read and built once the viewport realizes them, re-measuring what is
        // above it again: realize the viewport now, wait for them, then land once more.
        _chatShell.PreserveViewport();
        if (!await LandAsync())
            return false;
        if (vm.HasTranscriptHistory)
        {
            (_transcript as TranscriptItemsControl)?.RealizeCurrentViewportNow();
            for (var wait = 0; wait < 40 && (vm.TranscriptHistory.HasPendingWork || TranscriptRealizationScheduler.Instance.HasPendingWork); wait++)
            {
                await Task.Delay(16);
                if (version != _userNavVersion)
                    return false;
            }

            if (!await LandAsync())
                return false;
        }

        if (_chatShell is null)
            return false;
        _userNavLandingOffset = _chatShell.VerticalOffset;
        return true;

        async Task<bool> LandAsync()
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                // Realizing again replaces the turn's controls, so find the target each time.
                if (_chatShell is null || getLandingY() is not { } y)
                    return false;

                var before = _chatShell.VerticalOffset;
                var desired = Math.Max(0, before + y - UserMessageLandingInset);
                if (Math.Abs(desired - before) < 1)
                    break;

                _chatShell.ScrollToVerticalOffset(desired);
                if (Math.Abs(_chatShell.VerticalOffset - before) < 1)
                    break; // clamped at an edge

                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Loaded);
                if (version != _userNavVersion)
                    return false;
            }

            return true;
        }
    }

    /// <summary>
    /// Finds where the reader is. Repeated presses continue from the last target while the viewport
    /// is still where that jump left it (or the jump is still realizing), so landings clamped at the
    /// top or bottom of the transcript never trap the reader on the same message.
    /// </summary>
    private bool TryResolveUserNavigationAnchor(IList<TranscriptTurn> turns, out int anchorIndex, out bool anchorStartsAbove)
    {
        anchorIndex = -1;
        anchorStartsAbove = false;
        if (_chatShell is null || _transcriptScrollViewer is null || turns.Count == 0)
            return false;

        if (_userNavTarget is { } last
            && (_userNavInFlight || Math.Abs(_chatShell.VerticalOffset - _userNavLandingOffset) < 1))
        {
            var lastIndex = turns.IndexOf(last);
            if (lastIndex >= 0)
            {
                anchorIndex = lastIndex;
                return true;
            }
        }

        // The realized panel's child order is not guaranteed to be index order, so take the
        // top-most turn still crossing the landing line.
        TranscriptTurnControl? anchor = null;
        var anchorTop = double.PositiveInfinity;
        foreach (var control in EnumerateRealizedTurnControls())
        {
            if (control.Turn is null || control.TranslatePoint(default, _transcriptScrollViewer) is not { } point)
                continue;

            if (point.Y + control.Bounds.Height <= UserMessageLandingInset || point.Y >= anchorTop)
                continue;

            anchor = control;
            anchorTop = point.Y;
        }

        if (anchor?.Turn is null)
            return false;

        anchorIndex = turns.IndexOf(anchor.Turn);
        // The reader is partway through the turn when what a jump lands — its message — starts above
        // the landing line by more than the few pixels layout settles after a jump. A jump puts the
        // message, not the turn's edge, on the line, and older exchanges built above it move the scroll
        // offset, so this is where repeated presses resume.
        anchorStartsAbove = (GetLandingY(anchor.Turn) ?? anchorTop) < UserMessageLandingInset - UserMessageLandingSlack;
        return anchorIndex >= 0;
    }
}
