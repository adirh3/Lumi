using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Logging;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using Lumi.Views.Controls;
using StrataTheme.Animation;
using StrataTheme.Controls;

namespace Lumi.Views;

public partial class ChatView : UserControl
{
    private const double TranscriptKeyboardScrollStep = 48;

    public static readonly StyledProperty<bool> ShowInternalTitleProperty =
        AvaloniaProperty.Register<ChatView, bool>(nameof(ShowInternalTitle), true);

    public static readonly StyledProperty<bool> UseShellChromeProperty =
        AvaloniaProperty.Register<ChatView, bool>(nameof(UseShellChrome), true);

    private StrataChatShell? _chatShell;
    private StrataChatComposer? _composer;
    private ComposerPromptCompletion? _promptCompletion;
    private Panel? _composerSpacer;
    private Panel? _dropOverlay;
    private TranscriptViewport? _transcript;
    private Panel? _loadingOverlay;
    private bool _realizingTranscript;
    internal bool IsChatSurfaceLoading => _realizingTranscript || _subscribedVm?.IsLoadingChat == true;
    private ScrollViewer? _transcriptScrollViewer;

    private Transitions? _transcriptRevealTransitions;

    private ChatViewModel? _subscribedVm;
    private Chat? _lastObservedCurrentChat;
    private int _transcriptOpenVersion;

    // ── Ctrl+F search state ──
    private Border? _searchBar;
    private TextBox? _searchInput;
    private TextBlock? _searchMatchCounter;
    private readonly List<SearchRange> _searchHits = [];
    private int _currentHitIndex = -1;
    private SelectableTextBlock? _highlightedStb;
    private IDisposable? _searchDebounce;
    private CancellationTokenSource? _searchRequest;
    private Task _searchTask = Task.CompletedTask;

    // One range per cold exchange or live item, never a reference to an evictable visual or turn.
    private readonly record struct SearchRange(int End, TranscriptHistorySegment? Segment, TranscriptTurn? Turn, TranscriptItem? Item);
    private int SearchCount => _searchHits.Count == 0 ? 0 : _searchHits[^1].End;

    // ── Reply jump state ──
    private readonly List<SelectableTextBlock> _replyHighlights = [];
    private Control? _replyFlashMessage;
    private DispatcherTimer? _replyFlashTimer;

    private static readonly string ClipboardImagesDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Lumi", "clipboard-images");
    private static readonly DataFormat<string> LumiChatContextClipboardFormat =
        DataFormat.CreateStringApplicationFormat("lumi-chat-context-v1");

    private sealed record ClipboardCopyPayload(
        string Text,
        List<string> AttachmentPaths,
        List<string> SkillNames,
        List<string> Sources);

    [JsonSerializable(typeof(ClipboardCopyPayload))]
    private partial class ClipboardJsonContext : JsonSerializerContext;

    public ChatView()
    {
        InitializeComponent();
    }

    public bool ShowInternalTitle
    {
        get => GetValue(ShowInternalTitleProperty);
        set => SetValue(ShowInternalTitleProperty, value);
    }

    public bool UseShellChrome
    {
        get => GetValue(UseShellChromeProperty);
        set => SetValue(UseShellChromeProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == UseShellChromeProperty)
            ApplyShellChrome();
    }

    private void OnInteractiveRequest(object? sender, InteractiveRequestEventArgs request)
    {
        var messageId = request.Source is Control control ? control.DataContext switch
        {
            AssistantMessageItem item => item.MessageId,
            InputRequestItem item => item.Message.Id,
            _ => (Guid?)null
        } : null;
        request.Handled = true;
        // A local preview, such as a fence quoted in the user's own message, has nothing to save or send.
        if (messageId is null)
            return;
        if (_subscribedVm is null)
        {
            request.Completion = Task.FromResult(new InteractiveActionResult(false, Loc.Chat_InteractionClosed));
            return;
        }
        request.Completion = _subscribedVm.RequestInteractionAsync(
            messageId.Value, request.Definition.Id, request.StateJson, request.Action);
    }

    private async void OnInteractionSourceRequested(object? sender, RoutedEventArgs args)
    {
        if (_subscribedVm?.CurrentChat is null
            || args.Source is not Control { DataContext: InteractionReceiptItem item })
            return;
        args.Handled = true;
        await JumpToMessageAsync(item.Receipt.SourceMessageId, blockId: item.Receipt.BlockId);
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);

        _chatShell = this.FindControl<StrataChatShell>("ChatShell");
        ApplyShellChrome();
        InitializeHeader();
        _composer = this.FindControl<StrataChatComposer>("Composer");
        if (_composer is not null)
            _composer.ClipboardPasteInterceptFormats = new DataFormat[] { LumiChatContextClipboardFormat, DataFormat.Text };
        _composerSpacer = this.FindControl<Panel>("ComposerSpacer");
        _dropOverlay = this.FindControl<Panel>("DropOverlay");
        _transcript = this.FindControl<TranscriptViewport>("Transcript");
        if (_transcript is not null)
            _transcript.SizeChanged += (_, e) =>
            {
                if (e.PreviousSize.Height <= 0 && e.NewSize.Height > 0) OnMessageJumpRequested();
            };
        _loadingOverlay = this.FindControl<Panel>("LoadingOverlay");
        _sideChatHost = this.FindControl<ContentControl>("SideChatHost");
        ApplyAgentAutomationLandmarks();

        // Follow-up chips rise in one after another when a reply's suggestions arrive. The motion runs on
        // the render thread, so it still plays while opening a chat keeps the UI thread busy. Suggestions
        // are applied one at a time, so it starts once the set is complete, still before the next frame.
        var suggestionRow = this.FindControl<Panel>("SuggestionChipsRow");
        if (suggestionRow is not null)
        {
            suggestionRow.PropertyChanged += (_, e) =>
            {
                if (e.Property == IsVisibleProperty && suggestionRow.IsVisible
                    && _subscribedVm?.AreAnimationsEnabled != false)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (suggestionRow.IsVisible)
                            PlayFollowUpEntrance(suggestionRow);
                    }, DispatcherPriority.Normal);
                }
            };
        }

        // Keep the shell spacer height in sync with the real composer container
        var composerContainer = this.FindControl<StackPanel>("ComposerContainer");
        if (composerContainer is not null && _composerSpacer is not null)
        {
            composerContainer.SizeChanged += (_, _) =>
                _composerSpacer.Height = composerContainer.Bounds.Height;
        }

        AddHandler(DragDrop.DragEnterEvent, OnDragEnter);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDrop);
        AddHandler(StrataFileAttachment.OpenRequestedEvent, OnFileAttachmentOpenRequested);
        AddHandler(StrataFileAttachment.PreviewRequestedEvent, OnFileAttachmentPreviewRequested);
        AddHandler(StrataChatMessage.CopyRequestedEvent, OnCopyMessageRequested);
        AddHandler(StrataChatMessage.PreparingContextMenuEvent, OnPreparingMessageMenu);
        AddHandler(StrataChatMessage.AskRequestedEvent, OnSelectionAskRequested);
        AddHandler(StrataChatMessage.ForkRequestedEvent, OnForkRequested);
        AddHandler(StrataChatMessage.ReplyRequestedEvent, OnReplyRequested);
        AddHandler(StrataChatMessage.CommentRequestedEvent, OnCommentRequested);
        AddHandler(StrataChatMessage.ShareRequestedEvent, OnSharePromptRequested);
        AddHandler(StrataInteractiveBlock.RequestedEvent, OnInteractiveRequest);
        AddHandler(StrataActionReceipt.SourceRequestedEvent, OnInteractionSourceRequested);
        AddHandler(KeyDownEvent, OnLinkedChatKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyDownEvent, OnChatReadingKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnCommentEditorKeyDown, RoutingStrategies.Tunnel);
        AddHandler(LostFocusEvent, OnCommentEditorLostFocus);
        AddHandler(KeyDownEvent, OnTranscriptScrollKeyDown, RoutingStrategies.Bubble);
        AddHandler(KeyDownEvent, OnComposerReplyKeyDown, RoutingStrategies.Bubble);
        InitializeQueuedSends();

        // The pending-reply card rises into the composer like the other composer chrome, and so do comments.
        foreach (var name in new[] { "ComposerReplyCard", "ComposerCommentsCard" })
        {
            if (this.FindControl<Border>(name) is not { } card)
                continue;
            card.PropertyChanged += (_, e) =>
            {
                if (e.Property == IsVisibleProperty && card.IsVisible
                    && _subscribedVm?.AreAnimationsEnabled != false)
                    SlideFadeEntrance.Play(card, offsetY: 6);
            };
        }

        // So does the paused bar, when a chat pauses or a paused chat opens. It moves on the render thread,
        // as opening a chat keeps the UI thread busy.
        var pauseBar = this.FindControl<Border>("ChatPauseStatusPanel");
        if (pauseBar is not null)
        {
            pauseBar.PropertyChanged += (_, e) =>
            {
                if (e.Property == IsVisibleProperty && pauseBar.IsVisible
                    && _subscribedVm?.AreAnimationsEnabled != false)
                    SlideFadeEntrance.PlayComposited(pauseBar, offsetY: 6);
            };
        }

        // Voice typing's cards rise into the composer as they take over from one another.
        foreach (var name in new[] { "VoiceSetupCard", "VoiceDownloadCard", "VoiceProblemCard" })
        {
            if (this.FindControl<Border>(name) is not { } voiceCard)
                continue;
            voiceCard.PropertyChanged += (_, e) =>
            {
                if (e.Property == IsVisibleProperty && voiceCard.IsVisible
                    && _subscribedVm?.AreAnimationsEnabled != false)
                    SlideFadeEntrance.Play(voiceCard, offsetY: 6);
            };
        }

        // ── Search bar controls ──
        _searchBar = this.FindControl<Border>("SearchBar");
        _searchInput = this.FindControl<TextBox>("SearchInput");
        _searchMatchCounter = this.FindControl<TextBlock>("SearchMatchCounter");

        var searchPrevBtn = this.FindControl<Button>("SearchPrevBtn");
        var searchNextBtn = this.FindControl<Button>("SearchNextBtn");
        var searchCloseBtn = this.FindControl<Button>("SearchCloseBtn");

        if (_searchInput is not null)
        {
            _searchInput.TextChanged += (_, _) => OnSearchQueryChanged();
            _searchInput.KeyDown += OnSearchInputKeyDown;
        }

        if (searchPrevBtn is not null) searchPrevBtn.Click += (_, _) => NavigateSearchMatch(-1);
        if (searchNextBtn is not null) searchNextBtn.Click += (_, _) => NavigateSearchMatch(1);
        if (searchCloseBtn is not null) searchCloseBtn.Click += (_, _) => CloseSearch();

        InitializeLaunchpad();
    }

    private void ApplyShellChrome()
    {
        _chatShell?.Classes.Set("flat-window", !UseShellChrome);
    }

    private static void PlayFollowUpEntrance(Panel row)
    {
        var delay = TimeSpan.Zero;
        foreach (var chip in row.Children)
        {
            if (!chip.IsVisible)
                continue;
            SlideFadeEntrance.PlayComposited(chip, offsetY: 8, TimeSpan.FromMilliseconds(280), delay);
            delay += TimeSpan.FromMilliseconds(60);
        }
    }

    private void ApplyAgentAutomationLandmarks()
    {
        if (_chatShell is not null)
        {
            AutomationProperties.SetName(_chatShell, "ChatShell - main chat surface");
            AutomationProperties.SetHelpText(_chatShell, "Contains the header, transcript, and composer for the active Lumi chat.");
        }

        if (_composer is not null)
        {
            AutomationProperties.SetName(_composer, "Composer - type and send chat prompts");
            AutomationProperties.SetHelpText(_composer, "Primary text input for Lumi chat prompts. Use this for new messages.");
        }

        if (_transcript is not null)
        {
            AutomationProperties.SetName(_transcript, "Transcript - chat turns");
            AutomationProperties.SetHelpText(_transcript, "Virtualized chat transcript.");
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _promptCompletion?.Reset();
        UnsubscribeFromViewModel();
        _lastObservedCurrentChat = null;
        if (this.IsAttachedToVisualTree())
            SubscribeToViewModel();
    }

    private void SubscribeToViewModel()
    {
        if (_subscribedVm is null && DataContext is ChatViewModel vm)
        {
            _subscribedVm = vm;
            _lastObservedCurrentChat = vm.CurrentChat;
            // A cached chat already has a CurrentChat; it won't raise a change to reset the
            // previous chat's reading intent. Do this now, never after input during the reveal.
            _chatShell?.EnterFollowTailMode();
            // A cached surface shown again reads back what it released while idle.
            vm.RestoreReleasedHistorySnapshots();
            vm.ScrollToEndRequested += OnScrollToEndRequested;
            vm.UserMessageSent += OnUserMessageSent;
            vm.TranscriptRebuilt += OnTranscriptRebuilt;
            vm.TranscriptHistory.TailRolled += OnSearchTailRolled;
            vm.TranscriptHistory.ExchangeChanged += OnSearchExchangeChanged;
            vm.PropertyChanged += OnViewModelPropertyChanged;
            vm.AttachFilesRequested += OnAttachFilesRequested;
            vm.ClipboardPasteRequested += OnClipboardPasteRequested;
            vm.CopyToClipboardRequested += OnCopyToClipboardRequested;
            vm.FocusComposerRequested += FocusComposer;
            vm.FocusComposerAtEndRequested += FocusComposerAtEnd;
            vm.ComposerFillInRequested += OnComposerFillInRequested;
            vm.WorkspaceJumpToTurnRequested += OnWorkspaceJumpToTurnRequested;
            vm.ReplySourceJumpRequested += OnReplySourceJumpRequested;
            vm.CommentEditStarted += OnCommentEditStarted;
            vm.MessageJumpRequested += OnMessageJumpRequested;
            vm.SubagentRunShowRequested += OnSubagentRunShowRequested;
            Dispatcher.UIThread.Post(EnsureTranscriptScrollViewer, DispatcherPriority.Loaded);
            Dispatcher.UIThread.Post(OnMessageJumpRequested, DispatcherPriority.Loaded);
            QueueTranscriptOpenIfNeeded(vm);
        }

        UpdateTranscriptReveal();
        UpdateLaunchpadActivation();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_composer is { } composer)
            _promptCompletion = new ComposerPromptCompletion(composer, (prefix, token) =>
                DataContext is ChatViewModel vm ? vm.FindPromptCompletionAsync(prefix, token) : Task.FromResult<string?>(null));
        AttachChatNavigation(TopLevel.GetTopLevel(this));
        SubscribeToViewModel();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _promptCompletion?.Dispose();
        _promptCompletion = null;
        AttachChatNavigation(null);
        DetachTranscriptScrollViewer();
        UnsubscribeFromViewModel();
        base.OnDetachedFromVisualTree(e);
    }

    public void FocusComposer()
    {
        _composer?.FocusInput();
    }

    internal static bool IsFocusCycleGesture(KeyEventArgs e)
        => e.Key == Key.F6 && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift;

    internal bool IsInTranscript(object? source)
        => _transcriptScrollViewer is { } viewer && source is Visual visual
            && (ReferenceEquals(viewer, visual) || viewer.IsVisualAncestorOf(visual));

    internal bool TryFocusTranscript()
        => _subscribedVm is { IsChatVisible: true, IsLoadingChat: false }
            && _transcriptScrollViewer?.Focus(NavigationMethod.Tab) == true;

    private void FocusComposerAtEnd() => _composer?.FocusInputAtEnd();

    private void OnSuggestionRightTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Button { CommandParameter: string suggestion }
            || string.IsNullOrWhiteSpace(suggestion)
            || DataContext is not ChatViewModel vm)
            return;

        vm.PromptText = suggestion;
        FocusComposerAtEnd();
        e.Handled = true;
    }

    /// <summary>An agent's run opening in the Workspace takes over from the transient activity list.</summary>
    private void OnSubagentRunShowRequested() => HideRunningCard();

    private void UnsubscribeFromViewModel()
    {
        DeactivateLaunchpad();
        HideRunningCard();
        CloseSideChat();
        if (_subscribedVm is null) return;
        _subscribedVm.StopVoiceIfRecording();
        _subscribedVm.ScrollToEndRequested -= OnScrollToEndRequested;
        _subscribedVm.UserMessageSent -= OnUserMessageSent;
        _subscribedVm.TranscriptRebuilt -= OnTranscriptRebuilt;
        _subscribedVm.TranscriptHistory.TailRolled -= OnSearchTailRolled;
        _subscribedVm.TranscriptHistory.ExchangeChanged -= OnSearchExchangeChanged;
        StopFlash();
        ResetSearchState();
        ResetUserMessageNavigation();
        _subscribedVm.PropertyChanged -= OnViewModelPropertyChanged;
        _subscribedVm.AttachFilesRequested -= OnAttachFilesRequested;
        _subscribedVm.ClipboardPasteRequested -= OnClipboardPasteRequested;
        _subscribedVm.CopyToClipboardRequested -= OnCopyToClipboardRequested;
        _subscribedVm.FocusComposerRequested -= FocusComposer;
        _subscribedVm.FocusComposerAtEndRequested -= FocusComposerAtEnd;
        _subscribedVm.ComposerFillInRequested -= OnComposerFillInRequested;
        _subscribedVm.WorkspaceJumpToTurnRequested -= OnWorkspaceJumpToTurnRequested;
        _subscribedVm.ReplySourceJumpRequested -= OnReplySourceJumpRequested;
        _subscribedVm.CommentEditStarted -= OnCommentEditStarted;
        _subscribedVm.MessageJumpRequested -= OnMessageJumpRequested;
        _subscribedVm.SubagentRunShowRequested -= OnSubagentRunShowRequested;
        _realizingTranscript = false;
        _subscribedVm = null;
        _lastObservedCurrentChat = null;
        _transcriptOpenVersion++;
    }

    private void EnsureTranscriptScrollViewer()
    {
        if (_transcriptScrollViewer is not null || _chatShell is null || !this.IsAttachedToVisualTree())
            return;

        _transcriptScrollViewer = _chatShell.TranscriptScrollViewer;
        if (_transcriptScrollViewer is null) return;

        _chatShell.TranscriptViewportChanged += OnTranscriptViewportChanged;
        _chatShell.JumpToLatestRequested += OnJumpToLatestRequested;
        AttachTranscriptRail();
        OnMessageJumpRequested();
    }

    private void DetachTranscriptScrollViewer()
    {
        if (_transcriptScrollViewer is null)
            return;

        if (_chatShell is not null)
        {
            _chatShell.TranscriptViewportChanged -= OnTranscriptViewportChanged;
            _chatShell.JumpToLatestRequested -= OnJumpToLatestRequested;
            DetachTranscriptRail();
        }
        _transcriptScrollViewer = null;
    }

    private void OnScrollToEndRequested() => _chatShell?.NotifyTranscriptContentChanged();

    // Expanding from a search jump must not cancel the jump as a reader's click would.
    private void OnJobWakeHeaderClick(object? sender, RoutedEventArgs e) => _chatShell?.PreserveViewport();

    private void OnChatReadingKeyDown(object? sender, KeyEventArgs e)
    {
        if (_transcriptScrollViewer is not { } viewer
            || _subscribedVm is not { IsChatVisible: true, IsLoadingChat: false }
            || _chatNavigationKeySource is MainWindow { CanNavigateChatsWithKeyboard: false }
            || e.Key is not (Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End))
            return;

        var transcriptFocused = ReferenceEquals(e.Source, viewer) || IsWindowWithoutFocusedControl(e.Source);
        var composer = e.Source is TextBox { Name: "PART_Input" } input
            && ReferenceEquals(input.FindAncestorOfType<StrataChatComposer>(), _composer) ? input : null;
        if (!transcriptFocused && composer is null)
            return;

        var plain = e.KeyModifiers == KeyModifiers.None;
        var emptyComposer = composer is not null && string.IsNullOrEmpty(composer.Text);
        var command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;

        switch (e.Key)
        {
            case Key.Up or Key.Down when plain && (transcriptFocused || emptyComposer):
                ScrollTranscriptByKeyboard(e);
                break;

            case Key.PageUp or Key.PageDown when (plain && (transcriptFocused || emptyComposer))
                                                || (composer is not null && e.KeyModifiers == KeyModifiers.Alt):
                PageTranscriptByKeyboard(e);
                break;

            case Key.Home when (transcriptFocused && plain) || (emptyComposer && e.KeyModifiers == command):
                ScrollTranscriptByKeyboard(e, 0);
                break;

            case Key.End when (transcriptFocused && plain) || (emptyComposer && e.KeyModifiers == command):
                JumpToLatest(focusComposer: false);
                e.Handled = true;
                break;
        }
    }

    private void OnTranscriptScrollKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled
            || e.KeyModifiers != KeyModifiers.None
            || e.Key is not (Key.Up or Key.Down)
            || _transcriptScrollViewer is null
            || e.Source is not Control sourceControl)
        {
            return;
        }

        if (!IsInTranscript(sourceControl)
            || sourceControl is TextBox or ScrollBar or ScrollViewer
            || sourceControl.FindAncestorOfType<TextBox>() is not null
            || sourceControl.FindAncestorOfType<ScrollBar>() is not null
            || sourceControl.FindAncestorOfType<ScrollViewer>() != _transcriptScrollViewer)
        {
            return;
        }

        ScrollTranscriptByKeyboard(e);
    }

    private void ScrollTranscriptByKeyboard(KeyEventArgs e)
    {
        if (_transcriptScrollViewer is not { } viewer)
            return;

        var towardOlder = e.Key == Key.Up;
        var delta = towardOlder ? -TranscriptKeyboardScrollStep : TranscriptKeyboardScrollStep;
        ScrollTranscriptByKeyboard(e, viewer.Offset.Y + delta);
    }

    private void PageTranscriptByKeyboard(KeyEventArgs e)
    {
        if (_chatShell is not { } shell || _transcriptScrollViewer is not { } viewer)
            return;

        var page = Math.Max(0, viewer.Viewport.Height - shell.ReadingLineInset - (_composerSpacer?.Bounds.Height ?? 0));
        var towardOlder = e.Key == Key.PageUp;
        ScrollTranscriptByKeyboard(e, viewer.Offset.Y + (towardOlder ? -page : page));
    }

    private void ScrollTranscriptByKeyboard(KeyEventArgs e, double offset)
    {
        if (_transcriptScrollViewer is not { } viewer || viewer.Extent.Height <= viewer.Viewport.Height)
            return;

        var before = viewer.Offset.Y;
        viewer.Offset = viewer.Offset.WithY(offset);
        if (viewer.Offset.Y == before)
            _chatShell?.OnBoundaryInput(e.Key is Key.Up or Key.Home or Key.PageUp ? -1 : 1);
        e.Handled = true;
    }

    private void SyncTranscriptPinnedState()
    {
        if (_subscribedVm is null || _chatShell is null)
            return;

        _subscribedVm.UpdateTranscriptScrollState(
            _chatShell.IsFollowingTail, _chatShell.IsPinnedToBottom, _chatShell.CurrentDistanceFromBottom);
    }

    private void OnJumpToLatestRequested() => JumpToLatest(focusComposer: false);

    private void JumpToLatest(bool focusComposer)
    {
        _chatShell?.JumpToLatest();
        SyncTranscriptPinnedState();
        Dispatcher.UIThread.Post(SyncTranscriptPinnedState, DispatcherPriority.Loaded);

        if (focusComposer)
            Dispatcher.UIThread.Post(() =>
            {
                // A queued send can enter the transcript while the user types a side question.
                if (_sideChatHost?.IsKeyboardFocusWithin != true)
                    FocusComposer();
            }, DispatcherPriority.Input);
    }

    private void OnUserMessageSent()
    {
        JumpToLatest(focusComposer: true);
    }

    private async void OnTranscriptRebuilt()
    {
        // Only a load/switch-driven rebuild may raise the loading overlay. RebuildTranscript also fires
        // on incidental in-place rebuilds of the visible chat (stream completion attaching web sources,
        // settings toggles like ShowReasoning/ShowToolCalls, edit/resend) where IsLoadingChat is false —
        // those must NOT flash the full-surface overlay or absorb clicks while the transcript re-realizes.
        // During a genuine load IsLoadingChat is already true here (RebuildTranscript runs inside
        // LoadChatAsync before its finally clears the flag), so raising the gate synchronously keeps the
        // overlay continuously up from load → realization with no blank frame in between.
        if (_subscribedVm is not { IsLoadingChat: true })
        {
            _chatShell?.NotifyTranscriptLayoutChanged();
            if (_searchBar?.Classes.Contains("open") == true) ExecuteSearch();
            return;
        }
        _realizingTranscript = true;
        UpdateTranscriptReveal();
        var syncVersion = ++_transcriptOpenVersion;
        await OpenTranscriptAsync(focusComposer: true, searchAfterOpen: true, syncVersion);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ChatViewModel.CurrentChat))
        {
            var currentChat = _subscribedVm?.CurrentChat;
            var chatReferenceChanged = !ReferenceEquals(currentChat, _lastObservedCurrentChat);
            if (chatReferenceChanged)
                _promptCompletion?.Reset();
            _lastObservedCurrentChat = currentChat;

            if (chatReferenceChanged)
            {
                HideRunningCard();
                CloseSideChat();
                ResetSearchState();
                StopFlash();
                ResetUserMessageNavigation();
            }

            if (chatReferenceChanged && currentChat is not null)
            {
                _chatShell?.EnterFollowTailMode();
                SyncTranscriptPinnedState();
            }
        }

        if (e.PropertyName == nameof(ChatViewModel.HasBackgroundActivity)
            && _subscribedVm?.HasBackgroundActivity != true)
        {
            HideRunningCard();
        }

        if (e.PropertyName == nameof(ChatViewModel.IsWelcomeVisible))
            UpdateLaunchpadActivation();

        if (e.PropertyName == nameof(ChatViewModel.IsLoadingChat))
        {
            UpdateTranscriptReveal();
            OnMessageJumpRequested();
        }
    }

    // Never translate the reading surface: a jump or gesture can start on the first visible frame.
    private void UpdateTranscriptReveal()
    {
        // Loading the chat is shared, realizing it is not: another window may already be reading it.
        var ready = !IsChatSurfaceLoading;
        if (_loadingOverlay is not null)
            _loadingOverlay.IsVisible = !ready;
        if (_transcript is null)
            return;

        _transcript.PreparingFirstScreen = !ready;
        _transcript.Transitions = ready && _subscribedVm?.AreAnimationsEnabled == true && _chatShell?.IsFollowingTail == true
            ? _transcriptRevealTransitions ??= [new DoubleTransition
                {
                    Property = Visual.OpacityProperty,
                    Duration = TimeSpan.FromMilliseconds(90),
                    Easing = new CubicEaseOut(),
                }]
            : null;
        _transcript.Opacity = ready ? 1 : 0;
    }

    private void QueueTranscriptOpenIfNeeded(ChatViewModel viewModel)
    {
        if (viewModel.CurrentChat is null || viewModel.TranscriptTurns.Count == 0 && !viewModel.HasTranscriptHistory)
            return;

        _realizingTranscript = true;
        var syncVersion = ++_transcriptOpenVersion;
        var generation = _chatShell?.ScrollGeneration;
        Dispatcher.UIThread.Post(
            () => _ = OpenTranscriptAsync(focusComposer: false, searchAfterOpen: false, syncVersion, generation),
            DispatcherPriority.Loaded);
    }

    private async Task OpenTranscriptAsync(bool focusComposer, bool searchAfterOpen, int syncVersion, long? generationAtBind = null)
    {
        if (_subscribedVm is null || _chatShell is null)
            return;

        try
        {
            var ready = await EnsureTranscriptScrollViewerReadyAsync();
            if (!ready || _subscribedVm is null || _chatShell is null || syncVersion != _transcriptOpenVersion)
                return;

            var chatShell = _chatShell;
            var viewModel = _subscribedVm;
            if (viewModel.CurrentChat is not { } chat)
                return;

            if (generationAtBind == chatShell.ScrollGeneration && _readingPositions.TryGetValue(chat, out var position)
                && BeginJump() is { } jump)
                await jump.RestoreAsync(position);
            else if (chatShell.IsFollowingTail)
                chatShell.RequestInitialBottom();
            var generation = chatShell.ScrollGeneration;
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Loaded);
            // Only this surface's visible content gates the reveal, not overscan or a second window.
            var deadline = Environment.TickCount64 + 2000;
            while (syncVersion == _transcriptOpenVersion && Environment.TickCount64 < deadline
                && _transcript is { HasPendingVisibleWork: true, Viewport.Height: > 0 }
                && (_transcript.HasPendingWork || viewModel.TranscriptHistory.HasPendingWork))
                await Task.Delay(8);
            if (syncVersion != _transcriptOpenVersion || !ReferenceEquals(viewModel, _subscribedVm)) return;
            SyncTranscriptPinnedState();
            if (focusComposer && chatShell.IsFollowingTail && generation == chatShell.ScrollGeneration) FocusComposer();
            if (searchAfterOpen && _searchBar?.Classes.Contains("open") == true) ExecuteSearch();
        }
        finally
        {
            // Only the newest open clears the gate; a superseded open leaves it set for whichever open
            // replaced it (that one clears it once its own realization completes).
            if (syncVersion == _transcriptOpenVersion && _subscribedVm is not null)
            {
                _realizingTranscript = false;
                UpdateTranscriptReveal();
            }
        }
    }

    private void OnTranscriptViewportChanged(object? sender, StrataTranscriptViewportChangedEventArgs e)
    {
        if (_chatShell?.IsFollowingTail == false && _transcript is { Transitions: not null })
            _transcript.Transitions = null;
        if (_userNavTarget is not null && _userNavGeneration != _chatShell?.ScrollGeneration)
            ResetUserMessageNavigation();
        UpdateBackToMessage();
        SyncTranscriptPinnedState();
    }

    private async Task<bool> EnsureTranscriptScrollViewerReadyAsync()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            EnsureTranscriptScrollViewer();
            if (_transcriptScrollViewer is not null && _chatShell is not null)
                return true;

            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        }

        return false;
    }

    // ── File picker (requires View-level StorageProvider) ──

    private async void OnAttachFilesRequested()
    {
        if (DataContext is not ChatViewModel vm) return;

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null) return;

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.FilePicker_AttachFiles,
            AllowMultiple = true
        });

        foreach (var file in files)
        {
            var path = file.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path))
                vm.AddAttachment(path);
        }

        if (files.Count > 0)
            FocusComposer();
    }

    // ── Clipboard image paste (requires View-level Clipboard) ──

    private async void OnClipboardPasteRequested()
    {
        if (DataContext is not ChatViewModel vm) return;

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;

        try
        {
            using var dataTransfer = await clipboard.TryGetDataAsync();
            if (dataTransfer is null) return;

            if (await TryPasteLumiChatContextAsync(vm, dataTransfer))
            {
                FocusComposer();
                return;
            }

            var clipboardText = await ClipboardExtensions.TryGetTextAsync(clipboard);
            if (vm.TryImportPastedPrompt(clipboardText))
                return;
            if (TryPasteFormattedChatContext(vm, clipboardText))
            {
                FocusComposer();
                return;
            }

            if (await TryPasteClipboardFilesAsync(vm, dataTransfer))
            {
                FocusComposer();
                return;
            }

            // Office also copies a picture of rich text; keep the editable content, not that picture.
            var pastedText = await ChatClipboardText.ReadAsync(dataTransfer, clipboardText);
            if (!string.IsNullOrEmpty(pastedText))
            {
                _composer?.InsertTextAtSelection(pastedText);
                FocusComposer();
                return;
            }

            // Skia can't decode macOS clipboard TIFF; supply the AppKit transcoder on macOS so those
            // (e.g. screenshots) still paste. Null elsewhere — the built-in decode path is used as before.
            Func<byte[], byte[]?>? nativeImageToPng = null;
            if (OperatingSystem.IsMacOS())
                nativeImageToPng = Services.MacOsNative.TryConvertImageToPng;

            using var bitmap = await ClipboardImage.TryGetImageAsync(dataTransfer, nativeImageToPng);
            if (bitmap is not null)
            {
                Directory.CreateDirectory(ClipboardImagesDir);
                var fileName = $"clipboard-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}.png";
                var filePath = Path.Combine(ClipboardImagesDir, fileName);
                bitmap.Save(filePath, PngBitmapEncoderOptions.Default);

                vm.AddAttachment(filePath);
                FocusComposer();
                return;
            }
        }
        catch
        {
            // Ignore transient clipboard failures.
        }
    }

    private async Task<bool> TryPasteLumiChatContextAsync(ChatViewModel vm, IAsyncDataTransfer dataTransfer)
    {
        var json = await dataTransfer.TryGetValueAsync(LumiChatContextClipboardFormat);
        if (string.IsNullOrWhiteSpace(json))
            return false;

        ClipboardCopyPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize(json, ClipboardJsonContext.Default.ClipboardCopyPayload);
        }
        catch (JsonException)
        {
            return false;
        }

        if (payload is null)
            return false;

        if (!string.IsNullOrEmpty(payload.Text))
            _composer?.InsertTextAtSelection(payload.Text);

        foreach (var path in payload.AttachmentPaths.Where(static p => File.Exists(p) || Directory.Exists(p)))
            vm.AddAttachment(path);

        foreach (var skillName in payload.SkillNames.Where(static s => !string.IsNullOrWhiteSpace(s)))
            vm.AddSkillByName(skillName);

        return true;
    }

    private bool TryPasteFormattedChatContext(ChatViewModel vm, string? clipboardText)
    {
        if (string.IsNullOrWhiteSpace(clipboardText))
            return false;

        if (!TryParseFormattedClipboardPayload(vm, clipboardText, out var payload))
            return false;

        if (!string.IsNullOrEmpty(payload.Text))
            _composer?.InsertTextAtSelection(payload.Text);

        foreach (var path in payload.AttachmentPaths)
            vm.AddAttachment(path);

        foreach (var skillName in payload.SkillNames)
            vm.AddSkillByName(skillName);

        return true;
    }

    private static bool TryParseFormattedClipboardPayload(
        ChatViewModel vm,
        string clipboardText,
        out ClipboardCopyPayload payload)
    {
        payload = new ClipboardCopyPayload(string.Empty, [], [], []);

        var normalized = clipboardText.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');
        var promptLines = new List<string>();
        var attachmentPaths = new List<string>();
        var skillNames = new List<string>();
        var sources = new List<string>();
        var section = ClipboardTextSection.None;
        var sawSection = false;

        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim();
            if (IsClipboardSection(trimmed, out var nextSection))
            {
                section = nextSection;
                sawSection = true;
                continue;
            }

            if (!sawSection)
            {
                promptLines.Add(rawLine);
                continue;
            }

            if (trimmed.Length == 0 || !trimmed.StartsWith("- ", StringComparison.Ordinal))
                continue;

            var value = trimmed[2..].Trim();
            if (value.Length == 0)
                continue;

            switch (section)
            {
                case ClipboardTextSection.Files:
                    if (File.Exists(value) || Directory.Exists(value))
                        attachmentPaths.Add(value);
                    break;
                case ClipboardTextSection.UsedSkills:
                    if (vm.FindSkillReferenceByName(value) is not null)
                        skillNames.Add(value);
                    break;
                case ClipboardTextSection.Sources:
                    sources.Add(value);
                    break;
            }
        }

        if (attachmentPaths.Count == 0 && skillNames.Count == 0)
            return false;

        payload = new ClipboardCopyPayload(
            string.Join('\n', promptLines).Trim(),
            DistinctNonEmpty(attachmentPaths),
            DistinctNonEmpty(skillNames),
            DistinctNonEmpty(sources));
        return true;
    }

    private static bool IsClipboardSection(string line, out ClipboardTextSection section)
    {
        section = line.ToLowerInvariant() switch
        {
            "files:" => ClipboardTextSection.Files,
            "used skills:" => ClipboardTextSection.UsedSkills,
            "sources:" => ClipboardTextSection.Sources,
            _ when line.Equals(Loc.Chat_ClipboardFilesHeading, StringComparison.OrdinalIgnoreCase) => ClipboardTextSection.Files,
            _ when line.Equals(Loc.Chat_ClipboardSkillsHeading, StringComparison.OrdinalIgnoreCase) => ClipboardTextSection.UsedSkills,
            _ when line.Equals(Loc.Chat_ClipboardSourcesHeading, StringComparison.OrdinalIgnoreCase) => ClipboardTextSection.Sources,
            _ => ClipboardTextSection.None
        };

        return section != ClipboardTextSection.None;
    }

    private enum ClipboardTextSection
    {
        None,
        Files,
        UsedSkills,
        Sources
    }

    private static async Task<bool> TryPasteClipboardFilesAsync(ChatViewModel vm, IAsyncDataTransfer dataTransfer)
    {
        var files = await dataTransfer.TryGetFilesAsync();
        if (files is null || files.Length == 0)
            return false;

        var added = false;
        var virtualFiles = new List<IStorageFile>();
        foreach (var file in files)
        {
            var path = file.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path) && (File.Exists(path) || Directory.Exists(path)))
            {
                vm.AddAttachment(path);
                added = true;
            }
            else if (file is IStorageFile storageFile)
            {
                virtualFiles.Add(storageFile);
            }
            else
            {
                file.Dispose();
            }
        }

        if (virtualFiles.Count > 0)
        {
            var materialized = await DroppedFileMaterializer.MaterializeStorageFilesAsync(virtualFiles);
            foreach (var path in materialized)
            {
                vm.AddAttachment(path);
                added = true;
            }
        }

        return added;
    }

    // ── Copy to clipboard (ViewModel raises event, View handles clipboard API) ──

    private async void OnCopyToClipboardRequested(string text)
    {
        try
        {
            await SetClipboardTextAsync(text);
        }
        catch (Exception error)
        {
            Logger.TryGet(LogEventLevel.Error, "Clipboard")?.Log(
                this, "Could not copy text: {Error}", error.Message);
        }
    }

    private Task SetClipboardTextAsync(string text, ClipboardCopyPayload? payload = null) =>
        SetClipboardDataAsync(ChatClipboardData.CreateText(text), payload);

    private async Task SetClipboardDataAsync(DataTransfer data, ClipboardCopyPayload? payload = null)
    {
        using (data)
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard
                ?? throw new InvalidOperationException("The system clipboard is unavailable.");
            if (payload is not null && HasCopyContext(payload))
            {
                data.Add(Avalonia.Input.DataTransferItem.Create(
                    LumiChatContextClipboardFormat,
                    JsonSerializer.Serialize(payload, ClipboardJsonContext.Default.ClipboardCopyPayload)));

                var storageProvider = TopLevel.GetTopLevel(this)?.StorageProvider;
                if (storageProvider is not null)
                {
                    foreach (var path in payload.AttachmentPaths.Where(static p => File.Exists(p) || Directory.Exists(p)))
                    {
                        IStorageItem? storageItem;
                        if (File.Exists(path))
                            storageItem = await storageProvider.TryGetFileFromPathAsync(path);
                        else
                            storageItem = await storageProvider.TryGetFolderFromPathAsync(path);

                        if (storageItem is not null)
                            data.Add(Avalonia.Input.DataTransferItem.CreateFile(storageItem));
                    }
                }
            }
            await clipboard.SetDataAsync(data);
        }
    }

    private static bool HasCopyContext(ClipboardCopyPayload payload)
        => payload.AttachmentPaths.Count > 0 || payload.SkillNames.Count > 0 || payload.Sources.Count > 0;

    private Task SetClipboardFormattedAsync(
        string markdown, StrataCopyFormat format, ClipboardCopyPayload? payload = null, Control? renderedContent = null)
        => SetClipboardDataAsync(format switch
        {
            StrataCopyFormat.RichText => ChatClipboardData.CreateRichText(markdown, renderedContent),
            StrataCopyFormat.Markdown => ChatClipboardData.CreateMarkdown(markdown),
            _ => ChatClipboardData.CreateText(MarkdownClipboardFormatter.ToPlainText(markdown))
        }, payload);

    private void OnCopyMessageRequested(object? sender, StrataCopyRequestedEventArgs e)
    {
        if (e.Source is not StrataChatMessage message)
            return;

        e.Handled = true;

        if (e.IsSelection)
            return;

        var payload = BuildMessageCopyPayload(message.DataContext, message.Content);
        if (payload is null)
            return;

        var renderedMarkdown = message.GetVisualDescendants().OfType<StrataMarkdown>()
            .FirstOrDefault(markdown => string.Equals(markdown.Markdown?.Trim(), payload.Text, StringComparison.Ordinal));
        var portable = payload with
        {
            Text = renderedMarkdown?.GetCopyMarkdown() ?? MarkdownClipboardFormatter.ToPortableMarkdown(
                payload.Text, (message.DataContext as AssistantMessageItem)?.InteractionStates)
        };
        var text = FormatClipboardText(portable);
        if (string.IsNullOrWhiteSpace(text))
            return;

        e.ClipboardWriteTask = SetClipboardFormattedAsync(text, e.Format, portable, message);
    }

    // ── Fork from here (context menu on any transcript message) ───

    private void OnForkRequested(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        e.Handled = true;

        if (e.Source is not StrataChatMessage message)
            return;

        // The message's DataContext is the transcript item, which carries the underlying
        // ChatMessage id — the point the new branch is cut at.
        var messageId = message.DataContext switch
        {
            UserMessageItem user => user.Message.Id,
            AssistantMessageItem assistant => assistant.MessageId,
            _ => (Guid?)null
        };

        if (messageId is Guid id && DataContext is ChatViewModel vm)
            vm.RequestForkFromMessage(id);
    }

    private void OnSharePromptRequested(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        e.Handled = true;
        if (e.Source is StrataChatMessage { DataContext: AssistantMessageItem { CanSharePrompt: true } assistant }
            && DataContext is ChatViewModel vm)
            vm.RequestSharePrompt(assistant.MessageId);
    }

    // ── Reply to (meta-row action, context menu, or selection pill on assistant messages) ───

    private void OnReplyRequested(object? sender, StrataReplyRequestedEventArgs e)
    {
        e.Handled = true;

        if (e.Source is not StrataChatMessage { DataContext: AssistantMessageItem assistant }
            || DataContext is not ChatViewModel vm)
        {
            return;
        }

        // A whole-message reply quotes the message's own markdown, not the extracted visual text.
        vm.BeginReply(
            assistant.MessageId,
            e.IsSelection ? e.Text : assistant.Content,
            e.IsSelection,
            assistant.Author);
    }

    // ── Comments (the selection pill's Comment, its editor at the text, and the composer's card) ───

    private void OnCommentRequested(object? sender, StrataCommentRequestedEventArgs e)
    {
        e.Handled = true;
        if (e.Source is StrataChatMessage { DataContext: AssistantMessageItem assistant }
            && DataContext is ChatViewModel vm)
            vm.ApplyCommentRequest(assistant.MessageId, assistant.Author, e.Text, e.Comment, e.Highlight, e.IsRemoval);
    }

    /// <summary>Puts the caret in a comment the composer's card opened for editing.</summary>
    private void OnCommentEditStarted(PendingCommentItem item)
        => Dispatcher.UIThread.Post(() =>
        {
            var editor = this.FindControl<ItemsControl>("ComposerCommentList")?
                .GetVisualDescendants()
                .OfType<TextBox>()
                .FirstOrDefault(box => ReferenceEquals(box.DataContext, item) && box.Classes.Contains("composer-comment-editor"));
            if (editor is null)
                return;
            editor.Focus();
            editor.CaretIndex = editor.Text?.Length ?? 0;
        }, DispatcherPriority.Loaded);

    /// <summary>In a comment being edited, Enter saves it and Esc leaves it as it was; Shift+Enter starts a new line.</summary>
    private void OnCommentEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is not TextBox { DataContext: PendingCommentItem item } box
            || !box.Classes.Contains("composer-comment-editor"))
            return;

        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            item.CancelEditCommand.Execute(null);
            FocusComposer();
        }
        else if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            e.Handled = true;
            item.SaveCommand.Execute(null);
            FocusComposer();
        }
    }

    /// <summary>Clicking away from a comment being edited keeps what was written.</summary>
    private void OnCommentEditorLostFocus(object? sender, RoutedEventArgs e)
    {
        if (e.Source is TextBox { DataContext: PendingCommentItem { IsEditing: true } item } box
            && box.Classes.Contains("composer-comment-editor"))
            item.SaveCommand.Execute(null);
    }

    /// <summary>Esc in the composer drops a pending reply (after autocomplete and edit mode had their turn).</summary>
    private void OnComposerReplyKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape
            || e.KeyModifiers != KeyModifiers.None
            || _subscribedVm is not { HasPendingReply: true, IsEditingMessage: false } vm
            || _composer is null
            || e.Source is not Visual source
            || !(ReferenceEquals(source, _composer) || _composer.IsVisualAncestorOf(source)))
        {
            return;
        }

        e.Handled = true;
        vm.CancelReplyCommand.Execute(null);
    }

    /// <summary>
    /// Scrolls to the message a reply quotes. A selected excerpt is re-selected in place so the eye
    /// lands on the exact words; the message itself briefly glows either way.
    /// </summary>
    private async void OnReplySourceJumpRequested(MessageReply reply)
        => await JumpToMessageAsync(reply.MessageId, reply.IsSelection ? reply.Quote : null);

    /// <summary>Selects the quoted words, on both sides of any display formula among them, and returns the text they start in.</summary>
    private SelectableTextBlock? SelectReplyQuote(Control message, string quote)
    {
        ClearReplyQuoteHighlight();
        foreach (var (textBlock, start, end) in StrataExcerptLocator.Locate(StrataTextSelection.TextAndFormulasIn(message), quote))
        {
            textBlock.SelectionStart = start;
            textBlock.SelectionEnd = end;
            _replyHighlights.Add(textBlock);
        }

        return _replyHighlights.FirstOrDefault();
    }

    private void ClearReplyQuoteHighlight()
    {
        foreach (var textBlock in _replyHighlights)
        {
            // Once the user clicks into that text, its selection is theirs rather than the jump's.
            if (textBlock.IsFocused)
                continue;
            textBlock.SelectionStart = 0;
            textBlock.SelectionEnd = 0;
            // So is what they have selected across several texts, before the jump or since.
            StrataTextSelection.PreserveSelection(textBlock);
        }

        _replyHighlights.Clear();
    }

    /// <summary>
    /// Briefly glows a jumped-to message (a reply source or a user message reached by keyboard), or a card
    /// the transcript rail landed (a question, form, approval or receipt). Any
    /// reply-quote highlight goes with the glow: left in place it would linger as a selection that the
    /// message's copy and reply actions would act on.
    /// </summary>
    private void FlashMessage(Control message)
    {
        _replyFlashMessage = message;
        message.Classes.Add("reply-flash");
        message.DetachedFromVisualTree += OnFlashDetached;
        if (_replyFlashTimer is null)
        {
            _replyFlashTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _replyFlashTimer.Tick += (_, _) => StopFlash();
        }
        _replyFlashTimer.Start();
    }

    private void OnFlashDetached(object? sender, VisualTreeAttachmentEventArgs e) => StopFlash();

    private void StopFlash()
    {
        _replyFlashTimer?.Stop();
        if (_replyFlashMessage is { } message)
        {
            message.DetachedFromVisualTree -= OnFlashDetached;
            message.Classes.Remove("reply-flash");
            _replyFlashMessage = null;
        }
        ClearReplyQuoteHighlight();
    }

    private static ClipboardCopyPayload? BuildMessageCopyPayload(object? dataContext, object? content)
    {
        return dataContext switch
        {
            InteractionReceiptItem receipt => CreatePayload(receipt.Receipt.Detail, [], [], []),
            InputRequestItem input => CreatePayload(input.Message.ToolOutput ?? input.Definition.Title, [], [], []),
            UserMessageItem user => CreatePayload(
                user.Content,
                user.Attachments.Select(static a => a.FilePath),
                user.Skills.Select(static s => s.Name),
                []),
            AssistantMessageItem assistant => CreatePayload(
                assistant.Content,
                assistant.FileAttachments.Select(static a => a.FilePath),
                assistant.Skills.Select(static s => s.Name),
                assistant.Sources.Select(static s => string.IsNullOrWhiteSpace(s.Url) ? s.Title : $"{s.Title} - {s.Url}")),
            _ => CreatePayload(
                ChatContentExtractor.ExtractText(content).Trim(),
                [],
                [],
                [])
        };
    }

    private static ClipboardCopyPayload? CreatePayload(
        string? text,
        IEnumerable<string> attachmentPaths,
        IEnumerable<string> skillNames,
        IEnumerable<string> sources)
    {
        var payload = new ClipboardCopyPayload(
            text?.Trim() ?? string.Empty,
            DistinctNonEmpty(attachmentPaths),
            DistinctNonEmpty(skillNames),
            DistinctNonEmpty(sources));

        return string.IsNullOrWhiteSpace(payload.Text) && !HasCopyContext(payload)
            ? null
            : payload;
    }

    private static List<string> DistinctNonEmpty(IEnumerable<string> values)
        => values
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static string FormatClipboardText(ClipboardCopyPayload payload)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(payload.Text))
            sb.Append(payload.Text.Trim());

        AppendClipboardSection(sb, Loc.Chat_ClipboardFilesHeading, payload.AttachmentPaths);
        AppendClipboardSection(sb, Loc.Chat_ClipboardSkillsHeading, payload.SkillNames);
        AppendClipboardSection(sb, Loc.Chat_ClipboardSourcesHeading, payload.Sources);

        return sb.ToString();
    }

    private static void AppendClipboardSection(StringBuilder sb, string heading, IReadOnlyList<string> values)
    {
        if (values.Count == 0)
            return;

        if (sb.Length > 0)
            sb.AppendLine().AppendLine();

        sb.AppendLine(heading);
        foreach (var value in values)
            sb.Append("- ").AppendLine(value);
    }

    // ── Drag & drop ──────────────────────────────────────

    private void OnFileAttachmentOpenRequested(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (e.Source is StrataFileAttachment { DataContext: FileAttachmentItem item } chip)
        {
            if (TryOpenAttachmentGallery(chip, item))
            {
                e.Handled = true;
                return;
            }
            item.OpenCommand.Execute(null);
        }
    }

    private void OnFileAttachmentPreviewRequested(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (e.Source is StrataFileAttachment { DataContext: FileAttachmentItem item } chip
            && DataContext is ChatViewModel viewModel)
        {
            if (!TryOpenAttachmentGallery(chip, item))
                viewModel.OpenFilePreview(item.FilePath);
            e.Handled = true;
        }
    }

    private static bool TryOpenAttachmentGallery(StrataFileAttachment chip, FileAttachmentItem item)
    {
        if (!FilePreviewContent.IsImageFile(item.FilePath)
            || chip.FindAncestorOfType<ItemsControl>()?.ItemsSource is not IEnumerable<FileAttachmentItem> attachments)
            return false;

        var images = attachments.Where(file => Path.IsPathFullyQualified(file.FilePath)
            && FilePreviewContent.IsImageFile(file.FilePath)).ToList();
        var index = images.IndexOf(item);
        return index >= 0 && images.Count > 1
            && StrataMarkdown.TryOpenImageFileGallery(chip, images.Select(file => file.FilePath).ToArray(),
                index, Loc.Culture.Name);
    }

    private static bool HasFiles(DragEventArgs e)
        => DroppedFileMaterializer.HasDroppableFiles(e.DataTransfer);

    private void OnDragEnter(object? sender, DragEventArgs e)
    {
        if (HasFiles(e))
        {
            e.DragEffects = DragDropEffects.Copy;
            if (_dropOverlay is not null) _dropOverlay.IsVisible = true;
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
        => e.DragEffects = HasFiles(e) ? DragDropEffects.Copy : DragDropEffects.None;

    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        if (_dropOverlay is not null) _dropOverlay.IsVisible = false;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (_dropOverlay is not null) _dropOverlay.IsVisible = false;
        if (DataContext is not ChatViewModel vm)
        {
            e.DragEffects = DragDropEffects.None;
            return;
        }

        var collected = DroppedFileMaterializer.CollectDrop(e.DataTransfer);
        e.DragEffects = collected.HasAnyWork ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;

        foreach (var path in collected.LocalPaths)
            vm.AddAttachment(path);

        if (collected.LocalPaths.Count > 0)
            FocusComposer();

        var targetChatId = vm.CurrentChat?.Id;

        if (collected.VirtualFiles.Count > 0)
        {
            _ = AttachMaterializedFilesAsync(
                vm,
                targetChatId,
                () => DroppedFileMaterializer.MaterializeStorageFilesAsync(collected.VirtualFiles));
        }

        if (collected.AsyncFallback is { } asyncFallback)
        {
            // Post so IDropTarget.Drop returns to OLE (letting the drag source exit DoDragDrop)
            // before the background thread invokes GetData on the marshaled IDataObject.
            Dispatcher.UIThread.Post(
                () => _ = AttachMaterializedFilesAsync(vm, targetChatId, asyncFallback),
                DispatcherPriority.Background);
        }
    }

    private async Task AttachMaterializedFilesAsync(
        ChatViewModel vm,
        Guid? targetChatId,
        Func<Task<List<string>>> materializeAsync)
    {
        try
        {
            var paths = await materializeAsync();
            if (paths.Count == 0 || !ReferenceEquals(DataContext, vm) || vm.CurrentChat?.Id != targetChatId)
                return;

            foreach (var path in paths)
                vm.AddAttachment(path);

            FocusComposer();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Drop] Failed to attach materialized files: {ex.Message}");
        }
    }

    // ── Ctrl+F in-chat search ────────────────────────────

    private void OnLinkedChatKeyDown(object? sender, KeyEventArgs e)
    {
        var source = e.Source as Control;
        var chip = source?.DataContext as LinkedChatChipItem
            ?? source?.GetVisualAncestors()
                .OfType<Control>()
                .Select(control => control.DataContext)
                .OfType<LinkedChatChipItem>()
                .FirstOrDefault();
        if (chip is null ||
            !IsOpenLinkedChatInNewWindowShortcut(e.Key, e.KeyModifiers, OperatingSystem.IsMacOS()))
            return;

        e.Handled = true;
        if (Application.Current is App app)
        {
            var owner = TopLevel.GetTopLevel(this)?.DataContext as MainViewModel;
            app.OpenChatInNewWindow(chip.ChatId, owner);
        }
    }

    internal static bool IsOpenLinkedChatInNewWindowShortcut(
        Key key,
        KeyModifiers modifiers,
        bool isMac)
    {
        var primaryCommand = isMac ? KeyModifiers.Meta : KeyModifiers.Control;
        return key == Key.Enter
            && (modifiers & primaryCommand) != 0
            && (modifiers & (KeyModifiers.Alt | KeyModifiers.Shift)) == 0;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;

        // Command modifier: Cmd on macOS, Ctrl on Windows/Linux (unchanged on Windows/Linux).
        var ctrl = OperatingSystem.IsMacOS()
            ? (e.KeyModifiers & KeyModifiers.Meta) != 0
            : (e.KeyModifiers & KeyModifiers.Control) != 0;

        if (ctrl && e.Key == Key.F)
        {
            OpenSearch();
            e.Handled = true;
        }
    }

    private void OnSearchInputKeyDown(object? sender, KeyEventArgs e)
    {
        var shift = (e.KeyModifiers & KeyModifiers.Shift) != 0;

        switch (e.Key)
        {
            case Key.Escape:
                CloseSearch();
                e.Handled = true;
                break;
            case Key.Enter:
            case Key.F3:
                NavigateSearchMatch(shift ? -1 : 1);
                e.Handled = true;
                break;
        }
    }

    private void OpenSearch()
    {
        if (_searchBar is null || _searchInput is null) return;

        _searchBar.Classes.Add("open");
        SetBackToMessage(null);
        if (!string.IsNullOrWhiteSpace(_searchInput.Text)) ExecuteSearch();

        Dispatcher.UIThread.Post(() =>
        {
            if (!_searchBar.Classes.Contains("open") || !this.IsAttachedToVisualTree()) return;
            _searchInput.Focus();
            _searchInput.SelectAll();
        }, DispatcherPriority.Input);
    }

    private void CloseSearch()
    {
        if (_searchBar is null) return;

        _searchBar.Classes.Remove("open");
        ResetSearchState();

        FocusComposer();
    }

    private void OnSearchQueryChanged()
    {
        ResetSearchState();
        if (_searchBar?.Classes.Contains("open") != true) return;
        _searchDebounce = DispatcherTimer.RunOnce(ExecuteSearch, TimeSpan.FromMilliseconds(200));
    }

    private void ExecuteSearch()
    {
        ResetSearchState();
        if (_subscribedVm is not { } vm || _searchInput?.Text is not { } query || string.IsNullOrWhiteSpace(query)) return;
        _searchRequest = new CancellationTokenSource();
        _searchTask = SearchAsync(vm, query, _searchRequest.Token);
    }

    private async Task SearchAsync(ChatViewModel vm, string query, CancellationToken token)
    {
        try
        {
            var stored = await vm.SearchStoredHistoryAsync(query, token);
            if (token.IsCancellationRequested) return;
            foreach (var (segment, count) in stored)
                _searchHits.Add(new(SearchCount + count, segment, null, null));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or JsonException or InvalidOperationException)
        {
            System.Diagnostics.Trace.TraceWarning("[Search] Could not search older messages: {0}", ex.Message);
        }
        if (token.IsCancellationRequested) return;
        foreach (var turn in vm.TranscriptTurns)
        {
            if (turn.HistorySegment is not null) continue;
            foreach (var (item, count) in Matches(turn, query))
                _searchHits.Add(new(SearchCount + count, null, turn, item));
        }
        UpdateSearchCounter();
    }

    private static IEnumerable<(TranscriptItem Item, int Count)> Matches(TranscriptTurn turn, string query)
    {
        foreach (var item in turn.EnumerateItems())
        {
            var content = item switch
            {
                UserMessageItem u => u.Content,
                CompanionBubbleItem bubble => bubble.Text,
                InteractionReceiptItem receipt => TranscriptSearchText.Receipt(receipt.Receipt),
                InputRequestItem input => TranscriptSearchText.Input(input.Definition),
                JobWakeItem j => j.SearchText,
                AssistantMessageItem a => a.Content,
                ErrorMessageItem err => err.Content,
                ReasoningItem r => r.Content,
                _ => null
            };
            if (content is not null && TranscriptSearchText.CountOccurrences(content, query) is var count and > 0)
                yield return (item, count);
        }
    }

    private async void NavigateSearchMatch(int direction)
    {
        if (_searchRequest is null) ExecuteSearch();
        if (_searchRequest is null) return;
        var token = _searchRequest.Token;
        var generation = _chatShell?.ScrollGeneration;
        await _searchTask;
        if (token.IsCancellationRequested || generation != _chatShell?.ScrollGeneration || SearchCount == 0
            || _searchInput?.Text is not { Length: > 0 } query || BeginJump(token) is not { } jump) return;

        _currentHitIndex = _currentHitIndex < 0 ? (direction > 0 ? 0 : SearchCount - 1)
            : (_currentHitIndex + direction + SearchCount) % SearchCount;
        UpdateSearchCounter();
        var low = 0;
        var high = _searchHits.Count - 1;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (_searchHits[middle].End <= _currentHitIndex) low = middle + 1;
            else high = middle;
        }
        var hit = _searchHits[low];
        var ordinal = _currentHitIndex - (low == 0 ? 0 : _searchHits[low - 1].End);
        if (hit.Segment is { } segment)
        {
            var turns = await jump.Model.BuildExchangeWithFoldedStepsAsync(segment, () => jump.Current);
            if (!jump.Current || turns is null) return;
            foreach (var turn in turns)
            {
                foreach (var (item, count) in Matches(turn, query))
                {
                    if (ordinal < count)
                    {
                        await ShowHitAsync(turn, item);
                        return;
                    }
                    ordinal -= count;
                }
            }
        }
        else if (hit.Turn is not null && hit.Item is not null)
            await ShowHitAsync(hit.Turn, hit.Item);

        async Task ShowHitAsync(TranscriptTurn turn, TranscriptItem item)
        {
            if (await jump.RealizeAsync(turn, item) is not { } view) return;
            var target = SelectOccurrence(view, query, ordinal);
            if (target is SelectableTextBlock text)
            {
                _highlightedStb = text;
                text.DetachedFromVisualTree += OnSearchHighlightDetached;
            }
            await jump.LandAsync(target ?? view, context: true);
        }
    }

    // Search uses the rendered words and UTF-16 positions, including inline code and task
    // markers. A formula reads as its LaTeX, as in the message that was searched: within text
    // it is a single character, and on its own it has no text to select, only a place to land.
    // Only allocate a position map for decorated text.
    private static Control? SelectOccurrence(Control root, string query, int ordinal)
    {
        if (query.Length == 0) return null;
        foreach (var part in StrataTextSelection.TextAndFormulasIn(root))
        {
            var block = part as SelectableTextBlock;
            var text = block is null ? ((StrataMath)part).SourceMarkdown : StrataTextSelection.GetSelectableText(block);
            List<int>? positions = null;
            if (text.Any(MessageReplyFormatter.IsRenderingArtifact))
            {
                var words = new StringBuilder(text.Length);
                positions = new List<int>(text.Length);
                for (var i = 0; i < text.Length; i++)
                {
                    if (text[i] == '\uFFFC' && block?.Inlines is { } inlines)
                    {
                        var latex = StrataMarkdown.GetSelectedInlineText(inlines, i, i + 1);
                        positions.AddRange(Enumerable.Repeat(i, latex.Length));
                        words.Append(latex);
                    }
                    if (MessageReplyFormatter.IsRenderingArtifact(text[i])) continue;
                    positions.Add(i);
                    words.Append(text[i]);
                }
                text = words.ToString();
            }

            for (var at = text.IndexOf(query, StringComparison.OrdinalIgnoreCase); at >= 0;
                 at = text.IndexOf(query, at + query.Length, StringComparison.OrdinalIgnoreCase))
            {
                if (ordinal-- > 0) continue;
                if (block is not null)
                {
                    block.SelectionStart = positions?[at] ?? at;
                    block.SelectionEnd = positions is null ? at + query.Length : positions[at + query.Length - 1] + 1;
                }
                return part;
            }
        }

        return null;
    }

    /// <summary>
    /// The view of a transcript item. Turn items are directly-built hosts carrying the HostedItem
    /// attached property; items inside an opened history row are presented by its item list.
    /// </summary>
    private static Control? FindTranscriptItemView(Visual root, TranscriptItem item)
    {
        foreach (var visual in root.GetVisualDescendants())
        {
            if (visual is Control control
                && (ReferenceEquals(TranscriptTurnControl.GetHostedItem(control), item)
                    || control is ContentPresenter { Content: var content } && ReferenceEquals(content, item)))
            {
                return control;
            }
        }

        return null;
    }

    private void UpdateSearchCounter()
    {
        if (_searchMatchCounter is null) return;

        if (_searchHits.Count == 0)
        {
            var hasQuery = !string.IsNullOrWhiteSpace(_searchInput?.Text);
            _searchMatchCounter.Text = hasQuery ? Loc.Search_NoResults : "";
        }
        else
        {
            _searchMatchCounter.Text = Loc.Get("Chat_SearchPosition", Math.Max(1, _currentHitIndex + 1), SearchCount);
        }
    }

    private void OnSearchHighlightDetached(object? sender, VisualTreeAttachmentEventArgs e) => ClearSearchHighlight();

    private void ClearSearchHighlight()
    {
        if (_highlightedStb is not null)
        {
            _highlightedStb.DetachedFromVisualTree -= OnSearchHighlightDetached;
            _highlightedStb.SelectionStart = 0;
            _highlightedStb.SelectionEnd = 0;
            _highlightedStb = null;
        }
    }

    private void ResetSearchState()
    {
        _searchDebounce?.Dispose();
        _searchDebounce = null;
        _searchRequest?.Cancel();
        _searchRequest?.Dispose();
        _searchRequest = null;
        _searchTask = Task.CompletedTask;
        ClearSearchHighlight();
        _searchHits.Clear();
        _currentHitIndex = -1;
        if (_searchMatchCounter is not null) _searchMatchCounter.Text = "";
    }

    private void OnSearchTailRolled()
    {
        if (_searchRequest is null) return;
        if (!_searchTask.IsCompleted)
        {
            // The read used the previous boundary and hasn't counted the live suffix yet.
            ExecuteSearch();
            return;
        }

        // The same hits in the same order now belong to storage. Coalesce their ranges
        // before eviction, keeping the current occurrence and its on-screen selection.
        var write = _searchHits.FindLastIndex(static hit => hit.Segment is not null) + 1;
        for (var i = write; i < _searchHits.Count; i++)
        {
            var hit = _searchHits[i];
            if (hit.Turn?.HistorySegment is { } owner)
            {
                if (write > 0 && _searchHits[write - 1].Segment == owner) write--;
                hit = new(hit.End, owner, null, null);
            }
            _searchHits[write++] = hit;
        }
        _searchHits.RemoveRange(write, _searchHits.Count - write);
    }

    private void OnSearchExchangeChanged(TranscriptHistorySegment segment, TranscriptHistory.Mutation change)
    {
        if (change != TranscriptHistory.Mutation.Remove
            || _searchBar?.Classes.Contains("open") != true || _searchDebounce is not null) return;
        OnSearchQueryChanged();
    }
}
