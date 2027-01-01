using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.VisualTree;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Input.GestureRecognizers;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Rendering.Composition;
using Avalonia.Styling;
using Avalonia.Threading;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;
using Lumi.Mobile.Behaviors;
using Lumi.UI;
using Lumi.Views.Controls;
using Lumi.Remote.Protocol;
using Lumi.Views;
using StrataTheme.Animation;
using StrataTheme.Controls;

namespace Lumi.Mobile.Views;

public partial class ChatDetailView : UserControl
{
    /// <summary>Latest copy confirmation per button, so an earlier tap's timer cannot cut a newer one short.</summary>

    public Panel? InteractivePickerHost => this.FindControl<Panel>("ChatSheets");
    private MobilePresenceController? _presence;
    private MobileShellViewModel? _shell;
    private StrataChatComposer? _composer;
    private ComposerPromptCompletion? _promptCompletion;
    private Button? _composerSendButton;
    private ContextMenu? _composerSendMenu;
    /// <summary>The send menu was asked for from a keyboard, so it opens on its first row and closing it returns to Send.</summary>
    private bool _sendMenuFromKeyboard;
    private NativeComposerEditorHost? _nativeComposerEditor;
    private TextBox? _sharedComposerInput;
    private bool _isFullScreenPresented;

    /// <summary>Every collection and item we have hooked, so detach is exact and nothing leaks.</summary>
    private readonly HashSet<TranscriptTurnViewModel> _observedTurns =
        new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<TranscriptItemViewModel> _observedItems =
        new(ReferenceEqualityComparer.Instance);
    /// <summary>
    /// Coalesces streaming follow-ups into one per frame.
    ///
    /// <para>Streaming raises a property change per token. Posting a dispatcher job for each — which
    /// is what the first version did — queues hundreds of jobs deep during a long answer, and each
    /// one lands after the layout it was meant to react to. The result was a transcript that lurched,
    /// fought the finger, and drifted behind the text. Strata's own scroll queue is already
    /// coalesced, so the fix is to stop re-queuing on top of it and simply not call it more than
    /// once per frame.</para>
    /// </summary>
    private bool _followQueued;
    private bool _transcriptContentChanged;
    private readonly Button _backToMessage;
    private readonly TranscriptList _transcript;
    private readonly SideChatHost _sideChat;
    private long _positionedGeneration = -1;
    private int? _transcriptGesture;
    private int? _interruptedFling;
    private double _lastTranscriptOffset;
    private MobileEntrance? _transcriptEntrance;
    private MobileEntrance[]? _welcomeEntrances;
    private bool _isWelcomeLeaving;
    private MobileEntrance? _workingEntrance;
    private MobileEntrance? _followUpEntrance;
    private bool _followUpsShown;
    private bool _wasWorking;
    private int _chatEntranceVersion;
    private int _messageJump;
    private bool _awaitingChatEntrance;
    private bool _chatEntranceQueued;
    internal bool IsAwaitingChatEntrance => _awaitingChatEntrance;
    private TaskCompletionSource? _startupChat;
    private IDisposable? _loadingDelay;
    private bool _transcriptWidthHeld;
    private StrataInteractiveBlock? _pickerOwner;
    private readonly List<TranscriptTurnView> _pendingRealizations = [];
    private bool _realizationQueued;
    private bool _awaitingRealizationLayout;
    private int _realizationVersion;
    private const double PreparationBudgetMs = 4;
    private long _preparationStarted;
    private long _lastInteraction;
    private bool _readingUp = true;
    private DispatcherTimer? _readingPause;

    public ChatDetailView()
    {
        InitializeComponent();
        // Lumi's work, what surrounds a message's words and My Lumi's bubbles are drawn by the desktop's own templates.
        DataTemplates.AddRange(new WorkCardTemplates());
        DataTemplates.AddRange(new WorkRowTemplates());
        DataTemplates.AddRange(new MessageTemplates());
        DataTemplates.AddRange(new CompanionTemplates());
        _backToMessage = this.FindControl<Button>("BackToMessageButton")!;
        _transcript = this.FindControl<TranscriptList>("Transcript")!;
        _sideChat = this.GetControl<SideChatHost>("SideChatHost");
        _composerLayer = this.GetControl<Panel>("ComposerLayer");
        _composerLayer.PropertyChanged += (_, args) =>
        {
            if (args.Property == IsHitTestVisibleProperty)
                UpdateNativeComposerVisibility();
        };
        _sideChat.ReturnFocus = () =>
        {
            if (IsInDesktopWindow)
                _composer?.FocusInput();
            else if (_sideChat.IsKeyboardFocusWithin)
                TopLevel.GetTopLevel(this)?.FocusManager?.Focus(null);
        };
        AddHandler(StrataChatMessage.PreparingContextMenuEvent, OnPreparingMessageMenu);
        AddHandler(StrataChatMessage.AskRequestedEvent, OnSelectionAskRequested);
        this.FindControl<QueuedSendsPanel>("QueuedSendsPanel")!.Serve(this.FindControl<StrataChatComposer>("Composer")!);
        UIMotion.RiseIn(this.FindControl<Panel>("PauseBarHost")!, isComposited: true);
        // A swipe can start on the floating button. Only the transcript should own a fling.
        _backToMessage.GestureRecognizers.Add(new ScrollGestureRecognizer
        {
            CanVerticallyScroll = true,
            IsScrollInertiaEnabled = false
        });
        Shell?.AddHandler(ScrollViewer.ScrollChangedEvent, OnTranscriptScrollChanged);
        Shell?.AddHandler(ScrollGestureEvent, OnTranscriptGesture, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(StrataInteractiveBlock.RequestedEvent, OnInteractiveRequest);
        AddHandler(StrataActionReceipt.SourceRequestedEvent, OnInteractionSourceRequested);
        AddHandler(StrataInteractiveBlock.PickerPresentationChangedEvent, OnPickerPresentationChanged);
        AddHandler(StrataChatMessage.CopyRequestedEvent, OnMessageCopyRequested);
        AddHandler(StrataChatMessage.ReplyRequestedEvent, OnMessageReplyRequested);
        AddHandler(StrataChatMessage.CommentRequestedEvent, OnMessageCommentRequested);
        AddHandler(StrataChatMessage.ShareRequestedEvent, OnMessageShareRequested);
        AddHandler(StrataFileAttachment.OpenRequestedEvent, OnFileOpenRequested);
        AddHandler(StrataFileAttachment.PreviewRequestedEvent, OnFileOpenRequested);
        AddHandler(StrataTextSelection.TouchSelectionStartedEvent, OnTouchSelectionStarted);
        AddHandler(PointerPressedEvent, OnSurfacePointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(Button.ClickEvent, OnTranscriptClick);
        LayoutUpdated += (_, _) =>
        {
            if (_awaitingChatEntrance)
                QueueChatEntrance();
            if (!IsEffectivelyVisible)
                return;
            UpdateWelcomeInsets();
            var fullScreen = StrataFullScreenOverlay.IsPresented(this);
            if (_isFullScreenPresented != fullScreen)
            {
                _isFullScreenPresented = fullScreen;
                UpdateNativeComposerVisibility();
            }
        };

        // The ambient field is created in code rather than XAML because the controller owns it: it
        // has to insert it as the bottom-most child and keep it out of the hit-test path. It lives in
        // the chat's island, so it glows within the island's curve and never over the canvas.
        if (this.FindControl<Panel>("ChatIslandContent") is { } island)
            _presence = new MobilePresenceController(island);

        // A wider or narrower row (the phone turned, a pane opened) or capsules of another size (the text size) fit the
        // starters again.
        if (this.FindControl<Panel>("WelcomeSetupsHost") is { } setupsHost)
            setupsHost.SizeChanged += OnStarterRowSizeChanged;
        if (this.FindControl<StackPanel>("WelcomeSetupRow") is { } setupRow)
            setupRow.SizeChanged += OnStarterRowSizeChanged;
    }

    private void OnStarterRowSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) > 0.5)
            QueueStarterRowFit();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _wasWorking = _shell?.Chat.IsWorking == true;
        Dispatcher.UIThread.Post(AttachNativeComposerEditor, DispatcherPriority.Loaded);
        // One that opened before the first layout arrives like any other, then where the user was reading.
        if (_shell is { Chat.IsInitialLoading: true } or { HasRestoredTranscriptOffset: true })
            OnChatSurfaceReset();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _backToMessage.IsVisible = false;
        SetTranscriptMotionWidth(false);
        DetachNativeComposerEditor();
        _loadingDelay?.Dispose();
        _loadingDelay = null;
        _chatEntranceVersion++;
        _transcriptEntrance?.Dispose();
        _transcriptEntrance = null;
        DisposeWelcomeEntrances();
        _workingEntrance?.Dispose();
        _workingEntrance = null;
        _followUpEntrance?.Dispose();
        _followUpEntrance = null;
        SetAwaitingChatEntrance(false);
        _chatEntranceQueued = false;
        _transcriptContentChanged = false;
        ResetRealizations();
        SetMessageMenuAnchor(null);
        if (this.FindControl<Border>("ChatTranscriptSideInset") is { } transcript)
            transcript.IsHitTestVisible = true;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnInteractiveRequest(object? sender, InteractiveRequestEventArgs request)
    {
        if (_shell is null || request.Source is not Control { DataContext: TranscriptItemViewModel item }
            || item is not (AssistantItemViewModel or InputRequestItemViewModel))
        {
            request.Completion = Task.FromResult(new InteractiveActionResult(false, Strings.Get("AnswerClosed")));
            request.Handled = true;
            return;
        }
        if (!_shell.Chat.SupportsInteractiveResponses && request.Action is null)
        {
            request.Handled = true;
            return;
        }
        request.Completion = _shell.Chat.RequestInteractionAsync(
            item.Id, request.Definition.Id, request.StateJson, request.Action);
        request.Handled = true;
    }

    private async void OnInteractionSourceRequested(object? sender, RoutedEventArgs args)
    {
        if (args.Source is not Control { DataContext: InteractionReceiptItemViewModel item })
            return;
        args.Handled = true;
        var sourceId = item.Receipt.SourceMessageId.ToString("N");
        if (await ShowMessageAsync(sourceId, InteractiveLabels.ForLanguage(item.Language)["sourceUnavailable"]) is null)
            return;
        var target = this.GetVisualDescendants().OfType<StrataInteractiveBlock>()
            .FirstOrDefault(control => control.DataContext is AssistantItemViewModel answer && answer.Id == sourceId
                && control.Definition?.Id == item.Receipt.BlockId);
        if (target is null && _shell is { } shell)
            shell.Chat.ErrorText = InteractiveLabels.ForLanguage(item.Language)["sourceUnavailable"];
        target?.BringIntoView();
        target?.Focus();
    }

    /// <summary>
    /// A quote, or a row of the Workspace, leads to the message it is from, which lights up for a moment, or to the card that
    /// shows it.
    /// </summary>
    private async void OnMessageRequested(Guid messageId)
    {
        if (_shell is { IsFilePreviewCoveringChat: true } covered)
            covered.Chat.CloseFilePreviewCommand.Execute(null);
        if (await ShowMessageAsync(messageId.ToString("N"), InteractiveLabels.ForLanguage(Strings.Language)["sourceUnavailable"]) is not { } item
            || _transcript.GetVisualDescendants().OfType<Control>()
                .FirstOrDefault(control => ReferenceEquals(control.DataContext, item)) is not { } row)
            return;
        var target = row.GetSelfAndVisualDescendants().OfType<StrataChatMessage>().FirstOrDefault() ?? row;
        if (target.FindAncestorOfType<WorkScroller>()?.Presenter is ScrollContentPresenter inner
            && inner.BringDescendantIntoView(target, new Rect(target.Bounds.Size)))
            UpdateLayout();
        if (Shell is { } shell && _transcript.ItemsPanelRoot is { } panel
            && shell.GetUnobscuredTranscriptBounds(panel, panel) is { Height: > 0 } area
            && target.TranslatePoint(default, panel) is { } top)
            PositionTranscript(shell, shell.VerticalOffset + top.Y - area.Top - shell.ReadingLineGap);
        else
            target.BringIntoView();
        Flash(target);
    }

    /// <summary>
    /// Brings a message's turn into view, reading earlier ones until the phone has it, and tells the row that shows it. Null
    /// when it can't.
    /// </summary>
    private async Task<TranscriptItemViewModel?> ShowMessageAsync(string messageId, string unavailable)
    {
        if (_shell is not { } shell)
            return null;
        var chatId = shell.Chat.ChatId;
        var version = _chatEntranceVersion;
        var jump = ++_messageJump;
        bool Current() => jump == _messageJump && _shell == shell && shell.Chat.ChatId == chatId && _chatEntranceVersion == version;
        var (rowId, foldId) = shell.Chat.Turns.Any(turn => turn.ContainsRow(messageId))
            ? (messageId, null) : await shell.PlaceOfMessageAsync(messageId);
        TranscriptTurnViewModel? FindTurn() => shell.Chat.Turns.FirstOrDefault(turn => turn.ContainsRow(foldId ?? rowId));
        // The page on screen can be older than the message, or than what the PC just told.
        if (Current() && FindTurn() is null)
            await shell.ReadNewestPageAsync();
        while (Current() && FindTurn() is null && shell.Chat.HasEarlierMessages && shell.Chat.CanNavigateTranscript)
        {
            var start = shell.Chat.WindowStartMessageIndex;
            await shell.LoadEarlierActivityCommand.ExecuteAsync(null);
            if (shell.Chat.WindowStartMessageIndex >= start)
                break;
        }
        if (!Current())
            return null;
        var found = FindTurn();
        var item = found is null ? null : await found.RevealMessageAsync(rowId, foldId ?? rowId);
        if (!Current())
            return null;
        if (found is null || item is null)
        {
            shell.Chat.ErrorText = unavailable;
            return null;
        }

        UpdateLayout();
        var host = TranscriptHosts().FirstOrDefault(view => ReferenceEquals(view.DataContext, found));
        if (host is null)
        {
            shell.Chat.ErrorText = unavailable;
            return null;
        }
        host.BringIntoView();
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        if (!Current())
            return null;
        // A turn far from where the chat was is built only as it comes into view, which can be later than this.
        host.Realize(anywhere: true);
        UpdateLayout();
        if (!found.Items.Contains(item))
        {
            var list = host.GetVisualDescendants().OfType<ProgressiveItemsControl>()
                .FirstOrDefault(control => control.Source?.Contains(item) == true);
            if (list is not null)
                await list.ShowThroughAsync(item, Current);
            if (!Current())
                return null;
            UpdateLayout();
        }
        return item;
    }

    private static void Flash(Control message)
    {
        message.Classes.Add("reply-flash");
        DispatcherTimer.RunOnce(() => message.Classes.Remove("reply-flash"), TimeSpan.FromSeconds(1.5));
    }
    private void AttachNativeComposerEditor()
    {
        DetachNativeComposerEditor();
        if (!this.IsAttachedToVisualTree()
            || this.FindControl<StrataChatComposer>("Composer") is not { } composer)
        {
            return;
        }

        _composer = composer;
        var accept = new Button
        {
            Name = "PromptCompletionButton",
            Theme = (ControlTheme)Resources["PromptCompletionActionTheme"]!,
            IsVisible = false,
        };
        TouchScrollClickGuard.SetIsEnabled(accept, true);
        _promptCompletion = new ComposerPromptCompletion(composer, (prefix, token) =>
            _shell?.FindPromptCompletionAsync(prefix, token) ?? Task.FromResult<string?>(null),
            touchAccept: accept,
            nativeCaretAtEnd: () => _nativeComposerEditor?.CanCompletePrompt == true,
            overlayCaretAtEnd: NativeTextInputOverlay.CanCompletePrompt,
            showNativeSuffix: suffix => _nativeComposerEditor?.ShowPromptCompletion(suffix),
            nativeSuffixFits: () => _nativeComposerEditor?.PromptCompletionFits == true,
            canShow: () => ShouldShowNativeComposerEditor(_shell)
                && _shell is { IsPaired: true, IsConnectionOffline: false, Chat.IsLoading: false,
                    Chat.IsEditingMessage: false });
        composer.PropertyChanged += OnComposerPropertyChanged;
        composer.AddHandler(KeyDownEvent, OnComposerKeyDown, RoutingStrategies.Tunnel);
        composer.GotFocus += OnComposerGotFocus;
        composer.LostFocus += OnComposerLostFocus;
        composer.SendRequested += OnComposerActionRequested;
        composer.StopRequested += OnComposerActionRequested;
        composer.StopAndSendRequested += OnComposerActionRequested;
        composer.QueueRequested += OnComposerActionRequested;
        _composerSendButton = composer.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(button => button.Name == "PART_SendButton");
        if (_composerSendButton is { } sendButton)
        {
            // The guard keeps the release that ends a hold from also sending or stopping.
            TouchScrollClickGuard.SetIsEnabled(sendButton, true);
            AutomationProperties.SetHelpText(sendButton, Strings.Get("HoldForSendOptions"));
            sendButton.AddHandler(ContextCanceledEvent, OnSendMenuCanceled, RoutingStrategies.Tunnel);
            sendButton.AddHandler(KeyUpEvent, OnSendButtonKeyUp);
            sendButton.AddHandler(ContextRequestedEvent, OnSendMenuRequested, RoutingStrategies.Tunnel);
            if (sendButton.ContextMenu is { } sendMenu)
            {
                // Strata's own send menu, opened by a hold as a right-click opens it on the desktop.
                _composerSendMenu = sendMenu;
                sendMenu.Classes.Add("mobile-send-menu");
                sendMenu.FlowDirection = Strings.UiFlowDirection;
                // Taking focus would close the soft keyboard under the draft the menu is about.
                Popup.SetTakesFocusFromNativeControl(sendMenu, false);
                sendMenu.Opening += OnSendMenuOpening;
                sendMenu.Opened += OnSendMenuOpened;
                sendMenu.Closed += OnSendMenuClosed;
            }
        }
        if (!MobilePlatformServices.NativeComposerEditorFactory.IsAvailable)
        {
            _sharedComposerInput = composer.GetVisualDescendants().OfType<TextBox>()
                .FirstOrDefault(input => input.Name == "PART_Input");
            if (_sharedComposerInput is not null)
                _sharedComposerInput.Classes.CollectionChanged += OnSharedEditorClassesChanged;
            UpdateComposerFocus();
            return;
        }

        var editor = new NativeComposerEditorHost
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Placeholder = composer.Placeholder,
            Text = composer.PromptText ?? "",
            ImagePasteTarget = GetImagePasteTarget,
            SendWithEnter = composer.SendWithEnter
        };
        _nativeComposerEditor = editor;
        editor.PropertyChanged += OnNativeComposerEditorPropertyChanged;
        editor.InputFocusChanged += OnNativeInputFocusChanged;
        editor.InputSelectionChanged += OnNativeInputSelectionChanged;
        editor.EnterRequested += OnNativeComposerEnterRequested;
        composer.EditorContent = editor;
        UpdateNativeComposerVisibility();
        UpdateComposerFocus();
    }

    private void DetachNativeComposerEditor()
    {
        _promptCompletion?.Dispose();
        _promptCompletion = null;
        if (_composer is not null)
        {
            _composer.PropertyChanged -= OnComposerPropertyChanged;
            _composer.RemoveHandler(KeyDownEvent, OnComposerKeyDown);
            _composer.GotFocus -= OnComposerGotFocus;
            _composer.LostFocus -= OnComposerLostFocus;
            _composer.SendRequested -= OnComposerActionRequested;
            _composer.StopRequested -= OnComposerActionRequested;
            _composer.StopAndSendRequested -= OnComposerActionRequested;
            _composer.QueueRequested -= OnComposerActionRequested;
        }
        if (_composerSendMenu is not null)
        {
            _composerSendMenu.Opening -= OnSendMenuOpening;
            _composerSendMenu.Opened -= OnSendMenuOpened;
            _composerSendMenu.Closed -= OnSendMenuClosed;
            _composerSendMenu.Close();
            _composerSendMenu.Classes.Remove("mobile-send-menu");
            _composerSendMenu.ClearValue(FlowDirectionProperty);
            _composerSendMenu.ClearValue(Popup.TakesFocusFromNativeControlProperty);
            _composerSendMenu = null;
        }
        if (_composerSendButton is not null)
        {
            _composerSendButton.RemoveHandler(ContextCanceledEvent, OnSendMenuCanceled);
            _composerSendButton.RemoveHandler(KeyUpEvent, OnSendButtonKeyUp);
            _composerSendButton.RemoveHandler(ContextRequestedEvent, OnSendMenuRequested);
            TouchScrollClickGuard.SetIsEnabled(_composerSendButton, false);
            _composerSendButton.ClearValue(AutomationProperties.HelpTextProperty);
            _composerSendButton = null;
        }
        if (_sharedComposerInput is not null)
            _sharedComposerInput.Classes.CollectionChanged -= OnSharedEditorClassesChanged;
        if (_nativeComposerEditor is not null)
        {
            _nativeComposerEditor.ImagePasteTarget = null;
            _nativeComposerEditor.PropertyChanged -= OnNativeComposerEditorPropertyChanged;
            _nativeComposerEditor.InputFocusChanged -= OnNativeInputFocusChanged;
            _nativeComposerEditor.InputSelectionChanged -= OnNativeInputSelectionChanged;
            _nativeComposerEditor.EnterRequested -= OnNativeComposerEnterRequested;
        }
        if (_composer is not null
            && ReferenceEquals(_composer.EditorContent, _nativeComposerEditor))
        {
            _composer.EditorContent = null;
            _composer.IsEditorContentVisible = true;
        }

        _nativeComposerEditor = null;
        _sharedComposerInput = null;
        _composer = null;
        _sendMenuFromKeyboard = false;
    }

    private void OnComposerPropertyChanged(
        object? sender,
        AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == StrataChatComposer.PromptTextProperty)
        {
            var prompt = e.GetNewValue<string?>() ?? "";
            _nativeComposerEditor?.SetCurrentValue(NativeComposerEditorHost.TextProperty, prompt);
            if (prompt.Length == 0 && _composer?.Classes.Contains("submitting") == true)
                _nativeComposerEditor?.CollapseAfterSend();
            UpdateComposerFocus();
        }
        else if (e.Property == StrataChatComposer.SendWithEnterProperty && _nativeComposerEditor is not null)
        {
            _nativeComposerEditor.SendWithEnter = e.GetNewValue<bool>();
        }
    }

    private bool OnNativeComposerEnterRequested()
    {
        var input = _composer?.GetVisualDescendants().OfType<TextBox>()
            .FirstOrDefault(control => control.Name == "PART_Input");
        if (input is null)
            return false;
        var args = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter };
        input.RaiseEvent(args);
        return args.Handled;
    }

    private void OnComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (_composer is not { SendWithEnter: true, IsBusy: true } composer
            || e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None
            || e.Source is not TextBox { Name: "PART_Input" } input
            || composer.CanSendWithoutPrompt)
            return;

        var text = composer.EditorContent is null ? input.Text : composer.PromptText;
        if (string.IsNullOrWhiteSpace(text))
            e.Handled = true;
    }

    private void OnComposerGotFocus(object? sender, RoutedEventArgs e)
    {
        if (e.Source is TextBox || _composer?.IsCompact == false)
            UpdateComposerFocus();
    }

    private void OnComposerLostFocus(object? sender, RoutedEventArgs e) =>
        Dispatcher.UIThread.Post(UpdateComposerFocus, DispatcherPriority.Input);

    private void OnSharedEditorClassesChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        UpdateComposerFocus();

    private void OnNativeInputFocusChanged(bool focused)
    {
        // Unhandled native key-up events must not activate the last focused Avalonia button.
        if (focused)
            TopLevel.GetTopLevel(this)?.FocusManager?.Focus(null);
        UpdateComposerFocus();
    }

    private void OnNativeInputSelectionChanged() => _promptCompletion?.Refresh();

    private void UpdateComposerFocus()
    {
        if (_composer is null)
            return;

        var focused = _sharedComposerInput?.IsFocused == true
                      || _nativeComposerEditor?.IsInputFocused == true
                      || _sharedComposerInput?.Classes.Contains("native-input-focused") == true
                      || _composer is { IsCompact: false, IsKeyboardFocusWithin: true };
        _composer.IsCompact = !IsInDesktopWindow
                              && !focused && string.IsNullOrEmpty(_composer.PromptText)
                              && _shell?.Chat.HasAttachments != true;
        _promptCompletion?.Refresh();
    }

    private void OnComposerActionRequested(object? sender, RoutedEventArgs e)
    {
        // Nothing goes until the PC confirms the chat: the draft, and the keyboard it is written with, stay.
        if (_shell?.Chat.AwaitsPc == true)
            return;

        // Strata raises this synchronously before the command clears the draft. If the
        // toolbar shrinks after the bubble lands, the entire conversation bounces back.
        if (sender is StrataChatComposer composer
            && (e.RoutedEvent == StrataChatComposer.SendRequestedEvent
                || e.RoutedEvent == StrataChatComposer.StopAndSendRequestedEvent))
        {
            composer.Classes.Add("submitting");
            Dispatcher.UIThread.Post(() => composer.Classes.Remove("submitting"), DispatcherPriority.Loaded);
        }
        ReleaseComposerFocus();
    }

    /// <summary>
    /// While blanks are left the send button walks them, so the menu stays shut and the hold's release
    /// takes the user to the next blank. Strata has already cancelled the menu when there is nothing to
    /// choose; this only ever cancels more.
    /// </summary>
    private void OnSendMenuOpening(object? sender, CancelEventArgs e)
    {
        if (_composer?.Classes.Contains(":fill-in-next") == true)
            e.Cancel = true;
        if (e.Cancel)
            _sendMenuFromKeyboard = false;
    }

    /// <summary>
    /// A request without a pointer position came from a keyboard, as Avalonia tells them apart. A hold or a
    /// right-click leaves focus where it is: focusing the menu would close the soft keyboard under the draft.
    /// </summary>
    private void OnSendMenuRequested(object? sender, ContextRequestedEventArgs e) =>
        _sendMenuFromKeyboard = !e.TryGetPosition(null, out _);

    /// <summary>
    /// The menu opens from Send, as the desktop's does, whatever opened it: a hold may land on Send's icon,
    /// and a keyboard asks Avalonia for a menu below. A draft's editor stands above Send, and the phone's
    /// native editor or the browser's input draws over anything on it, so the menu rises clear of its top.
    /// </summary>
    private void OnSendMenuOpened(object? sender, RoutedEventArgs e)
    {
        if (_composerSendButton is { } sendButton)
        {
            TouchScrollClickGuard.ConsumeHold(sendButton);
            if (_composerSendMenu is { Parent: Popup popup } menu)
            {
                popup.PlacementTarget = sendButton;
                popup.Placement = menu.Placement;
                popup.HorizontalOffset = menu.HorizontalOffset;
                popup.VerticalOffset = menu.VerticalOffset + LiftAboveEditor(sendButton);
            }
        }
        FocusFirstSendOption(retry: true);
    }

    /// <summary>How far the draft's editor reaches above Send, as an offset upward; nothing when it doesn't.</summary>
    private double LiftAboveEditor(Visual sendButton)
    {
        Visual? editor = _nativeComposerEditor is { IsEffectivelyVisible: true } native ? native
            : _sharedComposerInput is { IsEffectivelyVisible: true } input ? input
            : null;
        if (editor is null || TopLevel.GetTopLevel(sendButton) is not { } topLevel
            || editor.TranslatePoint(default, topLevel) is not { } editorTop
            || sendButton.TranslatePoint(default, topLevel) is not { } sendTop)
            return 0;
        return Math.Min(0, editorTop.Y - sendTop.Y);
    }

    /// <summary>
    /// A keyboard opens the menu on its first row, so the arrows and Enter choose there rather than on Send.
    /// The rows can join the window just after the menu opens, so it tries once more when they have.
    /// </summary>
    private void FocusFirstSendOption(bool retry)
    {
        if (!_sendMenuFromKeyboard || _composerSendMenu is not { IsOpen: true } menu)
            return;

        var first = menu.Items.OfType<MenuItem>()
            .FirstOrDefault(item => item.IsVisible && item.IsEffectivelyEnabled);
        if (first?.Focus(NavigationMethod.Tab) != true && retry)
            Dispatcher.UIThread.Post(() => FocusFirstSendOption(retry: false), DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Closing a menu the keyboard opened gives the keyboard back to Send. Avalonia leaves focus nowhere once
    /// the menu's rows are gone, so this only takes it back from there, never from wherever the user went next,
    /// such as the phone's or the browser's own editor, which keep their focus outside Avalonia.
    /// </summary>
    private void OnSendMenuClosed(object? sender, RoutedEventArgs e)
    {
        var fromKeyboard = _sendMenuFromKeyboard;
        _sendMenuFromKeyboard = false;
        if (!fromKeyboard || sender is not ContextMenu menu || _composerSendButton is not { } sendButton
            || _nativeComposerEditor?.IsInputFocused == true
            || _sharedComposerInput?.Classes.Contains("native-input-focused") == true)
            return;

        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        if (focused is null or TopLevel || ReferenceEquals(focused, menu)
            || (focused is Visual visual && menu.IsVisualAncestorOf(visual)))
            sendButton.Focus(NavigationMethod.Tab);
    }

    /// <summary>
    /// Shift+F10 asks for the send options from a keyboard, as the menu key does. Avalonia maps only the menu
    /// key on phones and in browsers. Asking (rather than opening the menu) keeps Strata's labels and gating
    /// and the walk through blanks; on key up, so the menu doesn't see the release of the key that opened it.
    /// </summary>
    private static void OnSendButtonKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key != Key.F10 || e.KeyModifiers != KeyModifiers.Shift
            || sender is not Control button || !ReferenceEquals(e.Source, button))
            return;

        var request = new ContextRequestedEventArgs();
        button.RaiseEvent(request);
        e.Handled = request.Handled;
    }

    /// <summary>A finger that moves on after the menu opened leaves it open, so the user can lift it and choose.</summary>
    private void OnSendMenuCanceled(object? sender, RoutedEventArgs e)
    {
        if (_composerSendMenu?.IsOpen == true)
            e.Handled = true;
    }

    /// <summary>
    /// Back closes the send menu before it leaves the chat. A menu playing its exit has already closed
    /// for the user, so Back goes on to the page.
    /// </summary>
    internal bool TryCloseSendMenu()
    {
        if (_composerSendMenu is not { IsOpen: true, Parent: Popup { IsOpen: true } } menu)
            return false;

        menu.Close();
        return true;
    }

    /// <summary>
    /// Holding a suggestion puts its words in the composer to finish first. A tap sends it, so holding,
    /// the phone's way of asking for more, is the one gesture that can mean "let me change it".
    /// </summary>
    private void OnFollowUpRowAttached(object? sender, VisualTreeAttachmentEventArgs e)
        => ((FollowUpRow)sender!).Serve(this.FindControl<StrataChatComposer>("Composer")!);

    private void OnFollowUpHolding(object? sender, HoldingRoutedEventArgs e)
    {
        if (e.HoldingState != HoldingState.Started
            || sender is not Button { CommandParameter: string suggestion } button
            || TouchScrollClickGuard.WasDragged(button))
            return;

        TouchScrollClickGuard.ConsumeHold(button);
        EditFollowUp(suggestion);
        e.Handled = true;
    }

    /// <summary>A mouse or trackpad on a tablet asks with a secondary click.</summary>
    private void OnFollowUpContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is Button { CommandParameter: string suggestion })
            EditFollowUp(suggestion);
        e.Handled = true;
    }

    private void EditFollowUp(string suggestion)
    {
        if (_shell?.Chat is not { } chat)
            return;

        chat.SelectFollowUpCommand.Execute(suggestion);
        if (chat.PromptText != suggestion)
            return;

        var chatId = chat.ChatId;
        Dispatcher.UIThread.Post(() =>
        {
            if (_shell?.Chat != chat || chat.ChatId != chatId || chat.PromptText != suggestion
                || !this.IsAttachedToVisualTree())
                return;
            FocusComposerAtEnd();
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Edit put a queued message back in the composer: the caret follows it there.</summary>
    private void OnComposerFocusRequested()
    {
        if (_shell?.Chat is not { } chat)
            return;

        var chatId = chat.ChatId;
        Dispatcher.UIThread.Post(() =>
        {
            if (_shell?.Chat != chat || chat.ChatId != chatId || !this.IsAttachedToVisualTree())
                return;
            FocusComposerAtEnd();
        }, DispatcherPriority.Loaded);
    }

    private void FocusComposerAtEnd()
    {
        if (_nativeComposerEditor is { } editor)
            editor.FocusAtEnd();
        else if (_sharedComposerInput is { } input)
        {
            input.Focus();
            input.CaretIndex = input.Text?.Length ?? 0;
        }
    }

    /// <summary>
    /// A turned-down queue request came back ahead of the draft. The browser's editor keeps its caret
    /// where it was, now inside the returned text, so the caret moves to the end; it reaches the
    /// browser only while the composer has focus, so this never raises the keyboard. Android's editor
    /// already puts the caret after text the model sets.
    /// </summary>
    private void OnComposerCaretToEndRequested()
    {
        if (_nativeComposerEditor is null && _sharedComposerInput is { } input)
            input.CaretIndex = input.Text?.Length ?? 0;
    }

    /// <summary>New suggestions rise onto the composer from its start, as a finished reply settles.</summary>
    private void OnFollowUpSuggestionsChanged()
    {
        var shown = _shell?.Chat.ShowFollowUpSuggestions == true;
        if (shown == _followUpsShown)
            return;

        _followUpsShown = shown;
        if (this.FindControl<ScrollViewer>("FollowUpSuggestions") is not { } row)
            return;
        if (!shown)
        {
            _followUpEntrance?.Stop();
            return;
        }

        row.Offset = default;
        if (this.IsAttachedToVisualTree() && IsEffectivelyVisible
            && _shell is { IsChatPage: true, HasPageOverlay: false })
        {
            _followUpEntrance ??= new MobileEntrance(row, offsetY: 8, duration: TimeSpan.FromMilliseconds(240));
            _followUpEntrance.Play();
        }
    }

    private void OnSurfacePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        NoteInteraction();
        if (_composer is null || e.Source is not Visual source
            || ReferenceEquals(source, _composer) || source.GetVisualAncestors().Contains(_composer))
            return;
        ReleaseComposerFocus();
    }

    /// <summary>The chat shows in a desktop's window, where it is typed in without a keyboard coming up over it.</summary>
    private bool IsInDesktopWindow => _shell?.IsDesktopHub == true;

    /// <summary>A new chat's launchpad under a thumb. A desktop's window has the desktop's own (LaunchpadWelcome).</summary>
    private bool ShowsPhoneWelcome => _shell is { IsWelcomeVisible: true, IsDesktopHub: false };

    /// <summary>Puts a phone's keyboard away. A desktop's composer keeps the caret, so the next message can follow at once.</summary>
    private void ReleaseComposerFocus()
    {
        if (IsInDesktopWindow)
            return;
        if (_composer?.IsKeyboardFocusWithin == true)
            TopLevel.GetTopLevel(this)?.FocusManager?.Focus(null);
        if (_sharedComposerInput is not null)
            NativeTextInputOverlay.Blur(_sharedComposerInput);
        _nativeComposerEditor?.Blur();
        UpdateComposerFocus();
    }

#if DEBUG || LUMI_MOBILE_SMOOTHNESS
    internal void ResetSmoothnessComposerFocus() => ReleaseComposerFocus();
    internal void FocusSmoothnessComposer() => FocusComposerAtEnd();
#endif

    /// <summary>
    /// Keeps the welcome between the floating bars, and drops Lumi's mark when that room is short. The
    /// welcome scrolls as one surface across its whole box, so the box must never reach under the bars:
    /// this runs after every layout pass, from the first, not only once the composer is wired up.
    /// </summary>
    private void UpdateWelcomeInsets()
    {
        if (_shell is { IsWelcomeVisible: true, IsDesktopHub: true } window
            && this.FindControl<Control>("DesktopWelcomeHost") is { } host)
        {
            // It lies over the header, which rarely has anything to press on a new chat: the list, or the connection.
            var inset = window.ShowMenuButton || window.ShowConnectionBanner
                ? this.FindControl<Border>("ChatHeaderSideInset")?.Bounds.Height ?? 0
                : 0;
            if (host.Margin.Top != inset)
                host.Margin = new Thickness(0, inset, 0, 0);
            return;
        }

        if (ShowsPhoneWelcome
            && this.FindControl<StackPanel>("ComposerStack") is { } composer
            && this.FindControl<Border>("WelcomeSideInset") is { Parent: Visual island } welcome
            && composer.TranslatePoint(default, island) is { } origin)
        {
            // Measured within the chat's island, which the welcome shares with the bars. The composer's stack also
            // holds what floats over it, such as a dictation's notice, which the setups then sit on.
            var header = this.FindControl<Border>("ChatHeaderSideInset");
            var headerBottom = header?.TranslatePoint(new Point(0, header.Bounds.Height), island)?.Y ?? 0;
            var top = Math.Max(0, headerBottom);
            var bottom = Math.Max(0, island.Bounds.Height - origin.Y + 8);
            var margin = new Thickness(0, top, 0, bottom);
            if (welcome.Margin != margin)
                welcome.Margin = margin;

            // A short screen keeps the greeting, starters and setups in view and lets the mark go, once the welcome
            // with its mark would not fit between the bars.
            if (this.FindControl<Grid>("NoChatPlaceholder") is { } placeholder)
            {
                var compact = island.Bounds.Height - top - bottom < WelcomeHeightWithMark(placeholder.Classes.Contains("compact"));
                placeholder.Classes.Set("compact", compact);
                if (this.FindControl<StackPanel>("WelcomeLaunch") is { } launch)
                {
                    var launchMargin = compact ? WelcomeLaunchCompactMargin : WelcomeLaunchMargin;
                    if (launch.Margin != launchMargin)
                        launch.Margin = launchMargin;
                }
            }

            UpdateStarterRoom();
        }
    }

    /// <summary>The space around the greeting and the starters, tighter on a short screen.</summary>
    private static readonly Thickness WelcomeLaunchMargin = new(12, 24);
    private static readonly Thickness WelcomeLaunchCompactMargin = new(12, 8);

    /// <summary>
    /// The height the welcome needs with Lumi's mark, from its parts as last measured; without the mark on a short
    /// screen, the mark's room and the margins it gave back are added in, so the welcome only shows the mark again
    /// once it fits.
    /// </summary>
    private double WelcomeHeightWithMark(bool isCompact)
    {
        if (this.FindControl<StackPanel>("WelcomeLaunch") is not { } launch
            || this.FindControl<Control>("WelcomeDock") is not { } dock)
        {
            return 0;
        }

        var height = launch.DesiredSize.Height + dock.DesiredSize.Height;
        if (this.FindControl<Control>("WelcomeNeedsYou") is { IsVisible: true } needsYou)
            height += needsYou.DesiredSize.Height;
        if (isCompact && this.FindControl<Control>("WelcomeMark") is { } mark)
        {
            height += mark.Height + mark.Margin.Top + mark.Margin.Bottom
                      + WelcomeLaunchMargin.Top + WelcomeLaunchMargin.Bottom
                      - WelcomeLaunchCompactMargin.Top - WelcomeLaunchCompactMargin.Bottom;
        }

        return height;
    }

    /// <summary>What a finger aims for, and a starter capsule's line: 48 dp, or less for a mouse in a desktop window.</summary>
    private double ActionSize => this.FindResource("Touch.MinTarget") is double size ? size : 48;

    private (double Width, double FontSize, IReadOnlyList<IReadOnlyList<string>>? Texts) _starterRoomKey;
    private TextBlock? _starterMeasure;

    /// <summary>
    /// The starters keep room for the lines the tab needing the most needs at this width, two capsules sharing a line
    /// where they fit, so switching tabs moves nothing above them: a tab needing fewer leaves the room below them.
    /// Until a capsule is laid out, and for an older PC's starters, a line each.
    /// </summary>
    private void UpdateStarterRoom()
    {
        if (this.FindControl<ItemsControl>("WelcomeStarters") is not { } starters)
            return;

        var texts = _shell?.Launchpad.SuggestionTexts ?? [];
        var capsule = texts.Count > 0
            ? starters.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => button.Classes.Contains("welcome-starter"))
            : null;
        var label = capsule?.GetVisualDescendants().OfType<LaunchpadStarterLabel>().FirstOrDefault();
        var width = starters.Bounds.Width;
        int lines;
        if (capsule is { Bounds.Width: > 0 } && label is { Bounds.Width: > 0 } && width > 0)
        {
            var key = (width, label.FontSize, (IReadOnlyList<IReadOnlyList<string>>?)texts);
            if (key == _starterRoomKey)
                return;

            _starterRoomKey = key;
            var chrome = capsule.Bounds.Width - label.Bounds.Width;
            var spacing = (starters.ItemsPanelRoot as WrapPanel)?.ItemSpacing ?? 0;
            lines = texts.Max(set => StarterLines(set, width, chrome, spacing, label));
        }
        else
        {
            _starterRoomKey = default;
            lines = starters.ItemCount;
        }

        var room = lines * ActionSize;
        if (starters.MinHeight != room)
            starters.MinHeight = room;
    }

    /// <summary>The lines a tab's capsules take at this width, laid out as the starters' wrap panel lays them out.</summary>
    private int StarterLines(IReadOnlyList<string> texts, double width, double chrome, double spacing, TextBlock label)
    {
        var measure = _starterMeasure ??= new TextBlock();
        measure.FontFamily = label.FontFamily;
        measure.FontSize = label.FontSize;
        measure.FontWeight = label.FontWeight;
        measure.FontStyle = label.FontStyle;
        measure.LetterSpacing = label.LetterSpacing;

        var lines = 0;
        var used = 0.0;
        foreach (var text in texts)
        {
            measure.Text = text;
            measure.Measure(Size.Infinity);
            // A pixel to spare, so rounding never pairs two capsules the panel would not.
            var capsule = Math.Min(width, Math.Ceiling(measure.DesiredSize.Width + chrome) + 1);
            if (lines == 0 || used + spacing + capsule > width)
            {
                lines++;
                used = capsule;
            }
            else
            {
                used += spacing + capsule;
            }
        }

        return lines;
    }

    /// <summary>A starter went in the composer: its first blank is selected, and send walks the rest.</summary>
    private void OnStarterApplied(IReadOnlyList<string> blanks)
    {
        if ((_composer ?? this.FindControl<StrataChatComposer>("Composer")) is { } composer)
            composer.BeginFillIn(blanks);
    }

    private HorizontalGlide? _tabsGlide;

    // The stack's capsule around its badges and count (ChatDetailView.axaml): its host's margins (4 + 4), rim (1 + 1),
    // padding (6 + 14), the first badge's overlap given back (8) and the count's margin (6); each badge adds 16 once
    // they overlap.
    private const double StarterStackChrome = 44;
    private const double StarterStackBadge = 16;

    private bool _starterFitQueued;
    private TextBlock? _stackCountMeasure;

    private void QueueStarterRowFit()
    {
        if (_starterFitQueued)
            return;

        _starterFitQueued = true;
        Dispatcher.UIThread.Post(FitStarterRow, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Shows on the starters row as many starters as fit the composer's width, in order, and the lit one always; the rest
    /// gather into the stack. Each starter is measured as its capsule would show it, so one in the stack is measured too.
    /// </summary>
    private void FitStarterRow()
    {
        _starterFitQueued = false;
        if (_shell is not { IsDesktopHub: false, Launchpad: { ShowsSetups: true } launchpad }
            || this.FindControl<Panel>("WelcomeSetupsHost") is not { Bounds.Width: > 0 } host
            || this.FindControl<ContentControl>("StarterMeasure") is not { } measure)
        {
            return;
        }

        var setups = launchpad.Setups;
        var widths = new double[setups.Count];
        for (var index = 0; index < setups.Count; index++)
        {
            // Another content reuses the template's controls, whose measures stay valid: measure them all again.
            measure.Content = setups[index];
            LayoutHelper.InvalidateSelfAndChildrenMeasure(measure);
            measure.Measure(Size.Infinity);
            widths[index] = measure.DesiredSize.Width;
        }

        measure.Content = null;
        var draft = 0d;
        if (launchpad.HasUnsavedDraft && this.FindControl<Control>("WelcomeDraftChip") is { } chip)
        {
            LayoutHelper.InvalidateSelfAndChildrenMeasure(chip);
            chip.Measure(Size.Infinity);
            draft = chip.DesiredSize.Width;
        }

        var newStarter = this.FindControl<Button>("WelcomeNewStarter") is { } plus
            ? plus.Width + plus.Margin.Left + plus.Margin.Right
            : 0;
        launchpad.FitRow(widths, host.Bounds.Width, draft, newStarter, StarterStackWidth(setups.Count));
    }

    /// <summary>The stack's width at most: three badges and the count of every starter.</summary>
    private double StarterStackWidth(int count)
    {
        var text = this.FindControl<TextBlock>("WelcomeStarterStackCount");
        var measure = _stackCountMeasure ??= new TextBlock();
        measure.FontFamily = text?.FontFamily ?? measure.FontFamily;
        measure.FontSize = text?.FontSize ?? measure.FontSize;
        measure.FontWeight = text?.FontWeight ?? measure.FontWeight;
        measure.Text = "+" + count.ToString(System.Globalization.CultureInfo.CurrentCulture);
        measure.Measure(Size.Infinity);
        return StarterStackChrome + StarterStackBadge * Math.Min(3, count) + Math.Ceiling(measure.DesiredSize.Width);
    }

    private bool _starterDialLayoutQueued;
    private bool _starterDialEntrancePending;

    private void OnStarterDialOpenChanged()
    {
        if (_shell?.Launchpad.IsDialOpen == true)
        {
            // The column waits, unseen, until it stands above the stack and its starters can rise in.
            if (this.FindControl<ScrollViewer>("StarterDialScroll") is { } column)
                column.Opacity = 0;
            _starterDialEntrancePending = true;
            QueueStarterDialLayout();
            return;
        }

        this.FindControl<Avalonia.Controls.Shapes.Path>("StarterDialScrim")?.Classes.Set("shown", false);
    }

    private void QueueStarterDialLayout()
    {
        if (_starterDialLayoutQueued)
            return;

        _starterDialLayoutQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _starterDialLayoutQueued = false;
            LayoutStarterDial();
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Raises the speed dial above the stack: its column ends where the stack ends, the nearest starter just above it,
    /// scrolling once there are more than the room above the stack holds; the scrim dims everything but the stack, whose
    /// capsule it rises from.
    /// </summary>
    private void LayoutStarterDial()
    {
        if (_shell is not { Launchpad.IsDialOpen: true } shell
            || this.FindControl<Panel>("StarterDialLayer") is not { Bounds.Width: > 0 } layer
            || this.FindControl<ScrollViewer>("StarterDialScroll") is not { } column
            || this.FindControl<Avalonia.Controls.Shapes.Path>("StarterDialScrim") is not { } scrim)
        {
            return;
        }

        // Without the stack on screen there is nothing for the starters to rise from.
        if (this.FindControl<Button>("WelcomeStarterStack") is not { IsEffectivelyVisible: true } stack
            || stack.TransformToVisual(layer) is not { } stackToLayer)
        {
            shell.Launchpad.CloseDialCommand.Execute(null);
            return;
        }

        var screen = new Rect(layer.Bounds.Size);
        var stackBounds = new Rect(stack.Bounds.Size).TransformToAABB(stackToLayer);
        // The capsule's surface stands 4 dp inside its 48 dp target, as every starter's does.
        var lit = stackBounds.Deflate(new Thickness(0, 4));
        scrim.Data = new CombinedGeometry(
            GeometryCombineMode.Exclude,
            new RectangleGeometry(screen),
            new RectangleGeometry(lit, lit.Height / 2, lit.Height / 2));

        var header = this.FindControl<Border>("ChatHeaderSideInset");
        var top = (header?.TranslatePoint(new Point(0, header.Bounds.Height), layer)?.Y ?? shell.SafeArea.Top) + StarterDialGap;
        column.MaxWidth = Math.Max(0, screen.Width - 2 * StarterDialEdge);
        column.MaxHeight = Math.Max(0, stackBounds.Top - StarterDialGap - top);
        column.Measure(Size.Infinity);
        var size = column.DesiredSize;
        // The column's capsules stand in hosts like the stack's, so ending it where the stack's host ends lines them up.
        var hostMargin = (stack.Parent as Control)?.Margin ?? default;
        var end = stackBounds.Right + hostMargin.Right - size.Width;
        Canvas.SetLeft(column, Math.Clamp(end, StarterDialEdge, Math.Max(StarterDialEdge, screen.Width - StarterDialEdge - size.Width)));
        Canvas.SetTop(column, stackBounds.Top - size.Height);
        scrim.Classes.Set("shown", true);

        if (!_starterDialEntrancePending)
            return;

        _starterDialEntrancePending = false;
        Dispatcher.UIThread.Post(() =>
        {
            // The nearest starter sits at the column's foot: it shows first, and the column rises from there.
            column.Offset = new Vector(0, Math.Max(0, column.Extent.Height - column.Viewport.Height));
            column.Opacity = 1;
            if (UIMotion.GetIsOff(this) || this.FindControl<ItemsControl>("StarterDialItems") is not { } items)
                return;

            var delay = 0;
            foreach (var container in items.GetRealizedContainers())
            {
                SlideFadeEntrance.PlayComposited(container, offsetY: 14, duration: TimeSpan.FromMilliseconds(240),
                    delay: TimeSpan.FromMilliseconds(delay));
                delay += 28;
            }

            if (this.FindControl<Control>("StarterDialNewStarter") is { IsVisible: true } newStarter)
            {
                SlideFadeEntrance.PlayComposited(newStarter, offsetY: 14, duration: TimeSpan.FromMilliseconds(240),
                    delay: TimeSpan.FromMilliseconds(delay));
            }
        }, DispatcherPriority.Loaded);
    }

    private const double StarterDialGap = 8;
    private const double StarterDialEdge = 12;

    private void OnStarterDialLayerSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_shell?.Launchpad.IsDialOpen == true)
            QueueStarterDialLayout();
    }

    /// <summary>A tap anywhere but the speed dial's starters folds it, the stack's own included.</summary>
    private void OnStarterDialDismissPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        _shell?.Launchpad.CloseDialCommand.Execute(null);
    }

    /// <summary>Rename kept the starter: its name, selected, is ready to type over.</summary>
    private void OnStarterNameFocusRequested()
        => Dispatcher.UIThread.Post(() =>
        {
            if (this.FindControl<TextBox>("LaunchpadStarterName") is not { IsEffectivelyVisible: true } name)
                return;

            if (NativeTextInputOverlay.TryFocus(name))
                return;

            name.Focus();
            name.SelectAll();
        }, DispatcherPriority.Loaded);

    /// <summary>Done keeps a kept starter's name; a new starter's waits for Add.</summary>
    private void OnStarterNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _shell?.Launchpad.Editor is not { IsNew: false } editor)
            return;

        e.Handled = true;
        editor.CommitNameCommand.Execute(null);
    }

    /// <summary>The open tab glides to the middle of the strip, so the tabs on either side of it show.</summary>
    private void OnWelcomeTabsSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not ListBox { SelectedItem: { } selected } tabs)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (tabs.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is not { } scroller
                || scroller.Extent.Width <= scroller.Viewport.Width
                || tabs.ContainerFromItem(selected) is not Control container
                || scroller.Content is not Visual content
                || container.TranslatePoint(new Point(container.Bounds.Width / 2, 0), content) is not { } middle)
            {
                return;
            }

            if (_tabsGlide?.Scroller != scroller)
                _tabsGlide = new HorizontalGlide(scroller);
            _tabsGlide.To(middle.X - scroller.Viewport.Width / 2, animate: true);
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Eases a horizontal scroller toward an offset a frame at a time, so it glides rather than jumps.</summary>
    private sealed class HorizontalGlide(ScrollViewer scroller)
    {
        private double _target;
        private bool _gliding;
        private TimeSpan? _lastFrame;

        public ScrollViewer Scroller => scroller;

        public void To(double target, bool animate)
        {
            _target = Math.Clamp(target, 0, Math.Max(0, scroller.Extent.Width - scroller.Viewport.Width));
            if (!animate || TopLevel.GetTopLevel(scroller) is not { } top)
            {
                _gliding = false;
                scroller.Offset = new Vector(_target, scroller.Offset.Y);
                return;
            }

            if (_gliding)
                return;

            _gliding = true;
            _lastFrame = null;
            top.RequestAnimationFrame(Step);
        }

        private void Step(TimeSpan now)
        {
            if (!_gliding)
                return;

            var elapsed = _lastFrame is { } last ? (now - last).TotalMilliseconds : 16;
            _lastFrame = now;
            // The row may have changed under the glide (a setup kept or removed): never aim past its end.
            _target = Math.Clamp(_target, 0, Math.Max(0, scroller.Extent.Width - scroller.Viewport.Width));
            var current = scroller.Offset.X;
            var next = current + (_target - current) * (1 - Math.Exp(-Math.Clamp(elapsed, 1, 50) / 70));
            if (Math.Abs(_target - next) < 0.5)
            {
                next = _target;
                _gliding = false;
            }

            scroller.Offset = new Vector(next, scroller.Offset.Y);
            if (_gliding)
                TopLevel.GetTopLevel(scroller)?.RequestAnimationFrame(Step);
        }
    }

    /// <summary>
    /// Holding a setup opens its sheet, the touch equivalent of the desktop's ⋯ and right-click: keep it, change what it
    /// starts with, or stop it being suggested.
    /// </summary>
    private void OnSetupHolding(object? sender, HoldingRoutedEventArgs e)
    {
        if (e.HoldingState != HoldingState.Started
            || sender is not Button { DataContext: LaunchpadSetupItem setup } button
            || TouchScrollClickGuard.WasDragged(button))
            return;

        TouchScrollClickGuard.ConsumeHold(button);
        setup.EditCommand.Execute(null);
        e.Handled = true;
    }

    /// <summary>A mouse or trackpad on a tablet asks with a secondary click.</summary>
    private void OnSetupContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is Button { DataContext: LaunchpadSetupItem setup })
            setup.EditCommand.Execute(null);
        e.Handled = true;
    }

    private void OnNativeComposerEditorPropertyChanged(
        object? sender,
        AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == NativeComposerEditorHost.TextProperty
            && _composer is { } composer)
        {
            composer.SetCurrentValue(
                StrataChatComposer.PromptTextProperty,
                e.GetNewValue<string?>() ?? "");
        }
    }

    private readonly Panel _composerLayer;

    // Ask Lumi keeps the main composer's layout, but its browser input must not sit over the card.
    internal bool IsCoveredComposerInput(Control input) =>
        ReferenceEquals(input, _sharedComposerInput) && !_composerLayer.IsHitTestVisible;

    internal MobileChatViewModel.AttachmentTarget? GetImagePasteTarget() =>
        _composer is { CanAttach: true, IsEffectivelyVisible: true, IsEffectivelyEnabled: true }
        && _composerLayer.IsHitTestVisible && ShouldShowNativeComposerEditor(_shell)
        && _shell is { IsPaired: true, Chat: { AwaitsPc: false, IsLoading: false, IsEditingMessage: false } chat }
            ? chat.AttachHere()
            : null;

    private void UpdateNativeComposerVisibility()
    {
        var visible = ShouldShowNativeComposerEditor(_shell) && _composerLayer.IsHitTestVisible
            && !StrataFullScreenOverlay.IsPresented(this);
        if (!visible)
            ReleaseComposerFocus();
        if (_nativeComposerEditor is not null)
        {
            if (visible && _composer is not null)
                _composer.IsEditorContentVisible = true;
            _nativeComposerEditor.IsVisible = visible;
            if (!visible && _composer is not null)
                _composer.IsEditorContentVisible = false;
        }
    }

    internal static bool ShouldShowNativeComposerEditor(MobileShellViewModel? shell) =>
        shell is
        {
            IsChatPage: true,
            IsDrawerOverlay: false,
            IsNavigationCoveringContent: false,
            IsModalSheetPresented: false,
            IsChatActionsOpen: false,
            // The speed dial's scrim dims the composer, which a native editor would draw over.
            Launchpad.IsDialOpen: false,
            HasPageOverlay: false,
            // A native editor draws over everything, so it waits out a preview over the chat and the
            // pane's own movement.
            IsFilePreviewCoveringChat: false,
            IsFilePreviewMoving: false
        }
        && !shell.Chat.HasOpenSheet;

    /// <summary>
    /// Picking a file needs a <see cref="TopLevel"/>, which is a view concern — so the command lives
    /// here and hands the bytes to the view model, which owns the upload.
    ///
    /// <para>This is an <c>async void</c> event handler, so it is a process boundary: anything that
    /// escapes it is rethrown on the synchronization context and takes the app down. On Android the
    /// picker alone can raise cancellation, a Java <see cref="SystemException"/> for a revoked URI
    /// permission, or a marshalled Java throwable — none of which a narrow filter anticipates. It
    /// therefore catches everything and reports, rather than listing exception types.</para>
    /// </summary>
    private async void OnPickAttachment()
    {
        if (_shell is not { } shell || TopLevel.GetTopLevel(this) is not { StorageProvider: { } storage })
            return;
        if (shell.Chat.IsPickingAttachment)
            return;

        shell.Chat.IsPickingAttachment = true;
        ReleaseComposerFocus();
        try
        {
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Strings.Get("AttachToLumi"),
                AllowMultiple = true
            });

            await shell.Chat.AttachHere().AddAsync(files.Select(static file =>
                new AttachmentSource(file.Name, () => TryGetSizeAsync(file), file.OpenReadAsync)));
        }
        catch (Exception ex)
        {
            shell.Chat.ErrorText = ex is OutOfMemoryException
                ? Strings.Get("PhoneAttachTooLarge")
                : Strings.Get("AttachFileFailed");
            Trace.TraceWarning($"[Mobile] Attach failed: {ex}");
        }
        finally
        {
            shell.Chat.IsPickingAttachment = false;
        }
    }

    /// <summary>
    /// Takes a photo with the phone's camera and attaches it as a picked file is: read within the upload
    /// limit, uploaded at once, then let go on the phone. The photo stays with the draft and PC on screen
    /// when Take photo was tapped, whose Send waits for it. Backing out of the camera attaches nothing and
    /// says nothing. Like <see cref="OnPickAttachment"/>, an <c>async void</c> handler that reports any
    /// failure instead of letting it escape.
    /// </summary>
    private async void OnTakePhoto()
    {
        if (_shell is not { } shell || shell.Chat.IsPickingAttachment)
            return;

        shell.Chat.IsPickingAttachment = true;
        shell.Chat.BeginPhotoCapture();
        ReleaseComposerFocus();
        try
        {
            // A browser opens its camera only within the tap, so nothing is awaited before this call.
            using var photo = await MobilePlatformServices.PhotoCapture.TakePhotoAsync();
            if (photo is not null)
                await shell.Chat.AttachBoundedAsync(photo.FileName, photo.Size, photo.OpenReadAsync, shell.Chat.AttachPhotoAsync);
        }
        catch (Exception ex)
        {
            shell.Chat.ErrorText = ex is OutOfMemoryException
                ? Strings.Get("PhoneAttachTooLarge")
                : Strings.Get("TakePhotoFailed");
            Trace.TraceWarning($"[Mobile] Taking a photo failed: {ex}");
        }
        finally
        {
            shell.Chat.EndPhotoCapture();
            shell.Chat.IsPickingAttachment = false;
        }
    }

    /// <summary>Best-effort size probe; a provider that cannot answer returns 0 so the read proceeds.</summary>
    private static async Task<long> TryGetSizeAsync(IStorageFile file)
    {
        try
        {
            var properties = await file.GetBasicPropertiesAsync();
            return (long?)properties.Size ?? 0;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Mobile] Could not read file size: {ex.Message}");
            return 0;
        }
    }

    private void FocusEffortSlider() =>
        Dispatcher.UIThread.Post(
            () => this.FindControl<Slider>("EffortSlider")?.Focus(),
            DispatcherPriority.Loaded);

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    private StrataChatShell? Shell => this.FindControl<StrataChatShell>("ChatShell");

    /// <summary>The conversation is on screen and has settled, at its latest messages.</summary>
    internal bool IsConversationInView =>
        !_awaitingChatEntrance && IsEffectivelyVisible
        && _shell is { IsChatPage: true, HasPageOverlay: false }
        && _shell.Chat.IsLatestWindow;

    internal bool CanAnimateArrival => IsConversationInView && !UIMotion.GetIsOff(this);

    internal bool ShouldDeferTranscriptRealization =>
        _awaitingChatEntrance && _shell is not null
        && (_shell.IsDrawerMoving || (!_shell.CanDockDrawer && _shell.IsDrawerPresented));

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _promptCompletion?.Reset();

        Detach();

        if (DataContext is not MobileShellViewModel shell)
        {
            _presence?.Detach();
            return;
        }

        _presence?.Attach(shell);

        _shell = shell;
        _wasWorking = shell.Chat.IsWorking;
        _followUpsShown = shell.Chat.ShowFollowUpSuggestions;
        shell.PropertyChanged += OnShellPropertyChanged;
        shell.Chat.Turns.CollectionChanged += OnTurnsChanged;
        shell.Chat.PropertyChanged += OnChatPropertyChanged;
        shell.Chat.ChatActivitySubmitted += OnChatActivitySubmitted;
        shell.Chat.ChatSurfaceReset += OnChatSurfaceReset;
        shell.Chat.SideChatRequested += OpenSideChat;
        shell.Chat.TranscriptApplied += OnTranscriptApplied;
        shell.Chat.AttachmentPickRequested += OnPickAttachment;
        shell.Chat.PhotoCaptureRequested += OnTakePhoto;
        shell.Chat.ComposerFocusRequested += OnComposerFocusRequested;
        shell.Chat.ComposerCaretToEndRequested += OnComposerCaretToEndRequested;
        shell.Chat.CopyTextRequested += OnCopyTextRequested;
        shell.Chat.PageRequested += OnPageRequested;
        shell.Chat.MessageRequested += OnMessageRequested;
        shell.Chat.ReviewApprovalsRequested += OnReviewApprovalsRequested;
        shell.Launchpad.PropertyChanged += OnLaunchpadPropertyChanged;
        shell.Launchpad.StarterApplied += OnStarterApplied;
        shell.Launchpad.Editor.NameFocusRequested += OnStarterNameFocusRequested;
        SetTouchSelectionActions(shell.Chat);
        SynchronizeObservers();
        UpdateNativeComposerVisibility();
        UpdateWelcome(enters: false);
        // The chat of a computer switched to opens like any other, not where the last one was scrolled to.
        if (this.IsAttachedToVisualTree())
            OnChatSurfaceReset();
    }

    private void Detach()
    {
        ResetRealizations();
        _backToMessage.IsVisible = false;
        SetTranscriptMotionWidth(false);
        if (_shell is null)
            return;

        _shell.Chat.Turns.CollectionChanged -= OnTurnsChanged;
        _shell.Chat.PropertyChanged -= OnChatPropertyChanged;
        _shell.Chat.ChatActivitySubmitted -= OnChatActivitySubmitted;
        _shell.Chat.ChatSurfaceReset -= OnChatSurfaceReset;
        _shell.Chat.SideChatRequested -= OpenSideChat;
        _sideChat.CloseSideChat();
        _shell.Chat.TranscriptApplied -= OnTranscriptApplied;
        _shell.Chat.AttachmentPickRequested -= OnPickAttachment;
        _shell.Chat.PhotoCaptureRequested -= OnTakePhoto;
        _shell.Chat.ComposerFocusRequested -= OnComposerFocusRequested;
        _shell.Chat.ComposerCaretToEndRequested -= OnComposerCaretToEndRequested;
        _shell.Chat.CopyTextRequested -= OnCopyTextRequested;
        _shell.Chat.PageRequested -= OnPageRequested;
        _shell.Chat.MessageRequested -= OnMessageRequested;
        _shell.Chat.ReviewApprovalsRequested -= OnReviewApprovalsRequested;
        _shell.Launchpad.PropertyChanged -= OnLaunchpadPropertyChanged;
        _shell.Launchpad.StarterApplied -= OnStarterApplied;
        _shell.Launchpad.Editor.NameFocusRequested -= OnStarterNameFocusRequested;
        _shell.PropertyChanged -= OnShellPropertyChanged;
        SetTouchSelectionActions(null);
        StrataTextSelection.ClearTouchSelection(this);

        ClearObservers();
        _loadingDelay?.Dispose();
        _loadingDelay = null;
        _chatEntranceVersion++;
        SetAwaitingChatEntrance(false);
        _chatEntranceQueued = false;
        _transcriptContentChanged = false;
        _transcriptEntrance?.Dispose();
        _transcriptEntrance = null;
        DisposeWelcomeEntrances();
        _workingEntrance?.Dispose();
        _workingEntrance = null;
        _followUpEntrance?.Dispose();
        _followUpEntrance = null;
        HideWelcome();

        _shell = null;
        UpdateNativeComposerVisibility();
    }

    private void OnShellPropertyChanged(
        object? sender,
        PropertyChangedEventArgs e)
    {
        if (_startupChat is not null && !IsOpeningChat)
            _startupChat.TrySetResult();

        if (e.PropertyName is nameof(MobileShellViewModel.IsChatPage) or nameof(MobileShellViewModel.IsKeyboardOpen)
            or nameof(MobileShellViewModel.IsModalSheetPresented) or nameof(MobileShellViewModel.IsDrawerPresented))
            ScheduleReadingPause();

        if (e.PropertyName is nameof(MobileShellViewModel.IsConnectionOffline) or nameof(MobileShellViewModel.IsPaired))
            _promptCompletion?.Reset();

        if (e.PropertyName == nameof(MobileShellViewModel.HasPageOverlay))
        {
            if (_shell?.HasPageOverlay == true)
            {
                _transcriptEntrance?.Stop();
                StopWelcomeEntrances();
                _workingEntrance?.Stop();
            }
            else
                PlayMountedChatEntrance();
        }

        if (e.PropertyName == nameof(MobileShellViewModel.IsDrawerOverlay)
            && _shell?.IsDrawerOverlay == true)
        {
            _transcriptEntrance?.Stop();
            StopWelcomeEntrances();
        }

        if (e.PropertyName == nameof(MobileShellViewModel.IsWelcomeVisible))
            UpdateWelcome();


        if (e.PropertyName is nameof(MobileShellViewModel.IsDrawerMoving)
            or nameof(MobileShellViewModel.CanDockDrawer)
            or nameof(MobileShellViewModel.HasHingeGap)
            or nameof(MobileShellViewModel.IsFilePreviewMoving))
        {
            // Only the surrounding canvas follows moving panes: the drawer docking beside the chat, or
            // a file preview growing beside it. The transcript reflows once, at rest.
            SetTranscriptMotionWidth(_shell is { IsDrawerMoving: true, CanDockDrawer: true, HasHingeGap: false }
                                     || _shell is { IsFilePreviewMoving: true, IsDesktopHub: false, Layout.CanShowTwoPanes: true });
        }

        if (e.PropertyName == nameof(MobileShellViewModel.IsDrawerMoving)
            && _shell?.IsDrawerMoving == false && _pendingRealizations.Count > 0 && !_awaitingRealizationLayout)
        {
            QueueRealization();
        }

        if (e.PropertyName is nameof(MobileShellViewModel.IsDrawerMoving)
            or nameof(MobileShellViewModel.IsDrawerPresented)
            or nameof(MobileShellViewModel.HasPageOverlay))
        {
            if (_awaitingChatEntrance && !ShouldDeferTranscriptRealization)
            {
                foreach (var turn in TranscriptHosts())
                    turn.QueueUpdate();
            }
            QueueChatEntrance();
        }

        if (e.PropertyName == nameof(MobileShellViewModel.IsKeyboardOpen))
        {
            if (_shell?.IsKeyboardOpen == true)
                UpdateComposerFocus();
            else
                ReleaseComposerFocus();
        }

        if (e.PropertyName is nameof(MobileShellViewModel.IsChatPage)
            or nameof(MobileShellViewModel.IsDrawerOverlay)
            or nameof(MobileShellViewModel.IsNavigationCoveringContent)
            or nameof(MobileShellViewModel.IsModalSheetPresented)
            or nameof(MobileShellViewModel.IsChatActionsOpen)
            or nameof(MobileShellViewModel.HasPageOverlay)
            or nameof(MobileShellViewModel.IsFilePreviewCoveringChat)
            or nameof(MobileShellViewModel.IsFilePreviewMoving))
        {
            UpdateNativeComposerVisibility();
        }
    }

    private void OnLaunchpadPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            // The row fits its starters again when they change, when another is lit (it may take a learned one's place),
            // and while the draft's dashed chip comes or goes.
            case nameof(LaunchpadViewModel.Setups) or nameof(LaunchpadViewModel.ActiveSetup)
                or nameof(LaunchpadViewModel.HasUnsavedDraft) or nameof(LaunchpadViewModel.DraftPlace)
                or nameof(LaunchpadViewModel.IsSupported):
                QueueStarterRowFit();
                break;
            case nameof(LaunchpadViewModel.IsDialOpen):
                OnStarterDialOpenChanged();
                UpdateNativeComposerVisibility();
                break;
            case nameof(LaunchpadViewModel.Overflow) when _shell?.Launchpad.IsDialOpen == true:
                QueueStarterDialLayout();
                break;
            case nameof(LaunchpadViewModel.SuggestionTexts):
                UpdateStarterRoom();
                break;
        }
    }

    private void SetTranscriptMotionWidth(bool hold)
    {
        if (_transcriptWidthHeld == hold
            || this.FindControl<Border>("ChatTranscriptSideInset") is not { } transcript)
            return;

        if (hold)
        {
            if (transcript.Bounds.Width <= 0)
                return;
            // Only the surrounding canvas resizes during motion; long markdown reflows once at rest.
            // It stays with the edge the list moves: the left on a phone in any language, the start in a desktop's window.
            transcript.Width = transcript.Bounds.Width;
            transcript.HorizontalAlignment = FlowDirection == Avalonia.Media.FlowDirection.RightToLeft && !IsInDesktopWindow
                ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        }
        else
        {
            transcript.ClearValue(WidthProperty);
            transcript.ClearValue(HorizontalAlignmentProperty);
        }
        _transcriptWidthHeld = hold;
    }

    private void OnTurnsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_shell?.Chat.IsApplyingTranscript == true)
        {
            _transcriptContentChanged = true;
            return;
        }

        SynchronizeObservers();

        // Replacing an older bounded page is navigation, not new tail content. Let the reader keep
        // their place instead of applying the latest-window auto-follow policy to this segment.
        if (_shell?.Chat.IsLatestWindow != true)
            return;

        // Server reconciliation can append turns repeatedly while Lumi is working. Treat those as
        // new content and honour a reader who scrolled away; explicit local sends have their own
        // ChatActivitySubmitted signal below and are the only additions that force the tail.
        RequestFollow(newContent: true);
    }

    private void OnChatActivitySubmitted(Guid chatId, string _)
    {
        if (_shell?.Chat.ChatId == chatId)
            Shell?.JumpToLatest();
    }

    private void OnReviewApprovalsRequested()
    {
        _shell?.ReturnToLatestCommand.Execute(null);
        Shell?.JumpToLatest();
    }

    private void RememberReadingPlace(StrataChatShell shell)
    {
        if (_awaitingChatEntrance || _transcript.ItemsPanelRoot is not { } panel)
            return;

        // Turns not built yet only have estimated heights, so the place is a message more than a distance from the top.
        // It is the first that shows more than its margin or a rounded pixel, because only one in view can be the anchor.
        var top = shell.VerticalOffset - TopInTranscript(panel);
        if (panel.Children.Skip(_transcript.LeavingRows).FirstOrDefault(turn => turn is ContentPresenter { Child: { } content }
                && turn.Bounds.Top + content.Bounds.Bottom > top + 1) is { } reading)
            _shell?.RememberTranscriptPosition(shell.VerticalOffset, FirstMessageOf(reading), top - reading.Bounds.Top, shell.IsPinnedToBottom);
    }

    private static string? FirstMessageOf(Control turn) => (turn.DataContext as TranscriptTurnViewModel)?.Items.FirstOrDefault()?.Id;

    /// <summary>Where this part of the transcript is laid out in it, wherever its entrance shows it.</summary>
    private double TopInTranscript(Visual part)
    {
        var top = 0d;
        for (var at = part; at is not null && at != Shell?.TranscriptScrollViewer?.Content; at = at.GetVisualParent())
            top += at.Bounds.Top;
        return top;
    }

    private void OnTranscriptScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (sender is not StrataChatShell shell || e.Source != shell.TranscriptScrollViewer)
            return;

        _lastTranscriptOffset = shell.VerticalOffset;
        if (_shell is { Chat: var chat })
            chat.IsReadBack = !shell.IsFollowingTail;
        RememberReadingPlace(shell);
        // Reflow and anchor compensation can move the offset without a gesture.
        var layout = e.ExtentDelta.Y != 0 || e.ViewportDelta.Y != 0;
        if (!layout && e.OffsetDelta.Y != 0)
        {
            _readingUp = shell.IsFollowingTail || e.OffsetDelta.Y < 0;
            NoteInteraction();
        }
        var readingUp = layout || e.OffsetDelta.Y == 0 ? _backToMessage.IsVisible : e.OffsetDelta.Y < 0;
        var show = readingUp && !shell.IsFollowingTail && shell.ScrollGeneration != _positionedGeneration
            && !_awaitingChatEntrance && _shell?.Chat.CanNavigateTranscript == true
            && BackToMessageTarget(shell) is not null;
        if (_backToMessage.IsVisible == show)
            return;
        _backToMessage.IsVisible = show;
        if (show && !UIMotion.GetIsOff(this))
            SlideFadeEntrance.PlayComposited(_backToMessage, offsetY: -6, duration: TimeSpan.FromMilliseconds(200));
    }

    private void OnTranscriptGesture(object? sender, ScrollGestureEventArgs e)
    {
        if (sender is not StrataChatShell { TranscriptScrollViewer: { } viewer } shell)
            return;

        if (e.Source == _backToMessage)
        {
            viewer.Offset = viewer.Offset.WithY(viewer.Offset.Y + e.Delta.Y);
            e.Handled = true;
            return;
        }

        if (e.Source is not ScrollContentPresenter presenter || presenter.TemplatedParent != viewer)
            return;

        // The floating button is outside the scroller, so tapping it doesn't stop a fling.
        // The presenter already took this last delta. Restore the last laid-out offset,
        // including any anchor compensation from turns realized after the jump.
        _transcriptGesture = e.Id;
        if (_interruptedFling == e.Id)
        {
            e.ShouldEndScrollGesture = true;
            shell.ScrollToVerticalOffset(_lastTranscriptOffset);
        }
        _interruptedFling = null;
    }

    private (Control Container, double Offset)? BackToMessageTarget(StrataChatShell shell)
    {
        // The bounded page keeps a lightweight host for each turn, even when its content isn't built.
        // Match the desktop's midpoint rule without walking the markdown or realizing offscreen items.
        if (_transcript.ItemsPanelRoot is not { } panel
            || shell.GetUnobscuredTranscriptBounds(panel, panel) is not { Height: > 0 } area)
            return null;

        for (var i = panel.Children.Count - 1; i >= _transcript.LeavingRows; i--)
        {
            var host = panel.Children[i];
            if (host.Bounds.Top > area.Center.Y || host.DataContext is not TranscriptTurnViewModel turn
                || turn.Items is not [UserTurnItemViewModel or CompanionBubbleItemViewModel { IsOutgoing: true }, ..])
                continue;
            if (host.Bounds.Top >= area.Top - shell.TopChromeInset)
                return null;
            return (host, shell.VerticalOffset + host.Bounds.Top - area.Top - shell.ReadingLineGap);
        }
        return null;
    }

    private void OnBackToMessageClick(object? sender, RoutedEventArgs e)
    {
        _backToMessage.IsVisible = false;
        if (Shell is not { } shell || BackToMessageTarget(shell) is not { } target)
            return;

        PositionTranscript(shell, target.Offset);
        _interruptedFling = _transcriptGesture;
        _lastTranscriptOffset = shell.VerticalOffset;
        if (target.Container.GetVisualDescendants().OfType<Control>().FirstOrDefault(
                control => control is StrataChatMessage or StrataChatBubble) is { } bubble)
            Flash(bubble);
    }

    private void OnBackToMessageWheel(object? sender, PointerWheelEventArgs e)
        => e.Handled = Shell?.ForwardWheelToTranscript(e) == true;

    private void OnChatSurfaceReset()
    {
        _sideChat.CloseSideChat();
        ResetRealizations();
        _readingUp = true;
        _backToMessage.IsVisible = false;
        _interruptedFling = _transcriptGesture = null;
        _promptCompletion?.Reset();
        MobilePlatformServices.ClearMessageLongPress();
        // Words selected in the chat being left go with it.
        StrataTextSelection.ClearTouchSelection(this);
        ReleaseComposerFocus();
        var version = ++_chatEntranceVersion;
        SetAwaitingChatEntrance(true);
        _chatEntranceQueued = false;
        _loadingDelay?.Dispose();
        if (this.FindControl<Border>("ChatTranscriptSideInset") is { } transcript)
        {
            TranscriptEntrance(transcript).Prepare();
            transcript.IsHitTestVisible = false;
        }
        Shell?.RequestInitialBottom();
        if (this.FindControl<Border>("ChatLoadingOverlay") is { } loading)
        {
            loading.IsVisible = false;
            ShowOutlineOfSlowChat(loading, version);
        }
        QueueChatEntrance();
    }

    // The wait starts once the empty page is on screen. Drawing it for the first time can take longer than the wait,
    // and a chat that is here by then just shows, without a flash of its outline.
    private async void ShowOutlineOfSlowChat(Border outline, int version)
    {
        if (ElementComposition.GetElementVisual(this)?.Compositor is { } compositor)
            await compositor.RequestCompositionBatchCommitAsync().Rendered;
        // Showing the chat ends the wait, also while it hasn't begun.
        if (version != _chatEntranceVersion || !_awaitingChatEntrance)
            return;
        _loadingDelay = DispatcherTimer.RunOnce(() =>
        {
            if (version == _chatEntranceVersion && _shell?.Chat.IsInitialLoading == true)
                outline.IsVisible = true;
        }, TimeSpan.FromMilliseconds(100));
    }

    private void SetAwaitingChatEntrance(bool value)
    {
        _awaitingChatEntrance = value;
        // Until the chat shows, there is no end of it to jump to.
        Shell?.Classes.Set("opening", value);
    }

    private void OnTranscriptApplied()
    {
        ScheduleReadingPause();
        var contentChanged = _transcriptContentChanged;
        _transcriptContentChanged = false;
        SynchronizeObservers();
        if (_awaitingChatEntrance)
        {
            Shell?.RequestInitialBottom();
            QueueChatEntrance();
        }
        else if (_shell?.Chat.IsLatestWindow == true)
        {
            RequestFollow(newContent: contentChanged);
        }
    }

    // A chat the phone has only needs reading and laying out. Another is worth waiting for while the PC may answer.
    private bool IsOpeningChat => _awaitingChatEntrance
        && _shell is { IsPaired: true, IsChatPage: true, IsDrawerOverlay: false } shell
        && (shell.IsChatOnPhone
            || shell is { IsNetworkAvailable: true, IsConnectionOffline: false, IsGatewaySignInRequired: false });

    // A host still showing its splash can hand straight to the laid-out conversation. One the phone has gets there however
    // slow the phone is; for another, the app's own reconnect, sign-in or loading UI isn't held up by a slow PC.
    internal async Task WaitForStartupChatAsync(TimeSpan? limit = null)
    {
        if (!IsOpeningChat)
            return;

        _startupChat = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await Task.WhenAny(_startupChat.Task, Task.Delay(limit ?? TimeSpan.FromSeconds(_shell!.IsChatOnPhone ? 3 : 1)));
        _startupChat = null;
    }

    internal void QueueChatEntrance()
    {
        if (!_awaitingChatEntrance || _chatEntranceQueued)
            return;

        _chatEntranceQueued = true;
        var version = _chatEntranceVersion;
        Dispatcher.UIThread.Post(() =>
        {
            if (version != _chatEntranceVersion)
                return;
            _chatEntranceQueued = false;
            if (!IsChatReadyForEntrance())
                return;

            RestoreTranscriptViewport();
            SetAwaitingChatEntrance(false);
            _loadingDelay?.Dispose();
            _loadingDelay = null;
            if (this.FindControl<Border>("ChatLoadingOverlay") is { } loading)
                loading.IsVisible = false;
            if (this.FindControl<Border>("ChatTranscriptSideInset") is { } transcript)
                transcript.IsHitTestVisible = true;
            if (_startupChat is { } startup)
            {
                _transcriptEntrance?.Stop();
                startup.TrySetResult();
            }
            else
                _transcriptEntrance?.Reveal();
            _transcript.ReleaseAfterEntrance();
            // As on the desktop, a chat opens ready to be typed in, unless it opens where it was being read.
            if (IsInDesktopWindow && Shell?.IsFollowingTail == true && !_sideChat.IsKeyboardFocusWithin)
                _composer?.FocusInput();
            PlayWelcomeEntrance();
            ScheduleReadingPause();
            // Hand the first complete viewport to the renderer before preparing the row
            // above it. On WebAssembly even deferred highlighting can share this thread.
            if (_pendingRealizations.Count > 0 && !_awaitingRealizationLayout)
                WaitForRealizationFrame();
        }, DispatcherPriority.Background);
    }

    private void RestoreTranscriptViewport()
    {
        if (Shell is not { } shell || _shell?.TakeRestoredTranscriptPosition() is not { } position)
            return;

        var offset = position.Offset;
        if (position.MessageId is { } messageId
            && _transcript.ItemsPanelRoot?.Children.Skip(_transcript.LeavingRows)
                .FirstOrDefault(turn => FirstMessageOf(turn) == messageId)
                is ContentPresenter { Child: TranscriptTurnView reading } turn)
        {
            // Built first, it is as tall as the place inside it needs. As the only anchor, it stays put while the turns
            // around it take their real heights.
            reading.Realize(anywhere: true);
            foreach (var host in TranscriptHosts())
                host.SetAnchor(host == reading);
            UpdateLayout();
            offset = TopInTranscript(turn) + position.PastMessage;
        }
        PositionTranscript(shell, offset);
    }

    private void PositionTranscript(StrataChatShell shell, double offset)
    {
        shell.PreserveViewport();
        _positionedGeneration = shell.ScrollGeneration;
        shell.ScrollToVerticalOffset(offset);
    }

    // A wake opens where it is, as every other card does.
    private void OnTranscriptClick(object? sender, RoutedEventArgs e)
    {
        if (e.Source is Button { Name: "JobWakeHeader" })
            Shell?.PreserveViewport();
    }

    private void NoteInteraction()
    {
        _lastInteraction = Stopwatch.GetTimestamp();
        ScheduleReadingPause();
    }

    private void ScheduleReadingPause()
    {
        if (_transcript.ItemCount == _transcript.LeavingRows || _awaitingChatEntrance)
            return;
        if (_readingPause is null)
        {
            _readingPause = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(180) };
            _readingPause.Tick += OnReadingPause;
        }
        _readingPause.Start();
    }

    private bool IsQuiet => IsConversationInView && !_isFullScreenPresented
        && _shell is { IsDrawerMoving: false, IsDrawerOverlay: false, IsModalSheetPresented: false, IsKeyboardOpen: false };

    internal bool CanWarm(TranscriptTurnView turn) =>
        IsQuiet && Stopwatch.GetElapsedTime(_lastInteraction).TotalMilliseconds >= 160 && turn.CanWarm(_readingUp);

    private void OnReadingPause(object? sender, EventArgs e)
    {
        if (Stopwatch.GetElapsedTime(_lastInteraction).TotalMilliseconds < 160)
            return;
        _readingPause?.Stop();
        if (!IsQuiet)
            return;

        // Spend the reading pause on the next two cold turns, not a larger always-live window.
        foreach (var turn in TranscriptHosts().Where(turn => turn.CanWarm(_readingUp))
                     .OrderBy(turn => turn.ViewportDistance).Take(2))
            RequestRealization(turn);
    }

    /// <summary>
    /// Prepares a transcript turn ahead of the viewport, one slice per frame and nearest first.
    /// Once inside the entrance band the turn finishes immediately, even in a fast fling.
    /// </summary>
    internal void RequestRealization(TranscriptTurnView turn)
    {
        if (!_pendingRealizations.Contains(turn))
            _pendingRealizations.Add(turn);
        if (!_awaitingRealizationLayout)
            QueueRealization();
    }

    internal void CancelRealization(TranscriptTurnView turn) => _pendingRealizations.Remove(turn);

    private void QueueRealization()
    {
        if (_realizationQueued)
            return;
        _realizationQueued = true;
        Dispatcher.UIThread.Post(RealizeNextTurn, DispatcherPriority.Background);
    }

    private void RealizeNextTurn()
    {
        _realizationQueued = false;
        // Preparing turns ahead can wait for the drawer to settle (see OnShellPropertyChanged).
        if (_shell?.IsDrawerMoving == true || _awaitingChatEntrance || _awaitingRealizationLayout)
            return;

        while (_pendingRealizations.Count > 0)
        {
            var next = _pendingRealizations[0];
            foreach (var turn in _pendingRealizations)
            {
                if (turn.ViewportDistance < next.ViewportDistance)
                    next = turn;
            }

            _pendingRealizations.Remove(next);
            _preparationStarted = Stopwatch.GetTimestamp();
            if (!next.Realize(ahead: true))
                continue;
            if (next.IsPreparing)
                _pendingRealizations.Add(next);

            // A new request can arrive while this turn is measured, even when the queue is empty now.
            // Keep the frame boundary for those requests too.
            _awaitingRealizationLayout = true;
            LayoutUpdated += OnRealizationLayoutUpdated;
            return;
        }
    }

    private void OnRealizationLayoutUpdated(object? sender, EventArgs e)
    {
        LayoutUpdated -= OnRealizationLayoutUpdated;
        // Attaching a row is cheap; its first layout often isn't. After an expensive slice
        // leave a frame to input before doing more speculative work. Visible rows never wait here.
        if (Stopwatch.GetElapsedTime(_preparationStarted).TotalMilliseconds >= PreparationBudgetMs
            && Stopwatch.GetElapsedTime(_lastInteraction).TotalMilliseconds < 160
            && TopLevel.GetTopLevel(this) is { } topLevel)
        {
            var version = _realizationVersion;
            topLevel.RequestAnimationFrame(_ =>
            {
                if (version == _realizationVersion)
                    WaitForRealizationFrame();
            });
            return;
        }
        WaitForRealizationFrame();
    }

    private void WaitForRealizationFrame()
    {
        _awaitingRealizationLayout = true;
        var version = _realizationVersion;
        if (TopLevel.GetTopLevel(this) is { } topLevel)
            topLevel.RequestAnimationFrame(_ => OnRealizationFrame(version));
        else
            OnRealizationFrame(version);
    }

    private void OnRealizationFrame(int version)
    {
        if (version != _realizationVersion || !_awaitingRealizationLayout)
            return;
        _awaitingRealizationLayout = false;
        if (_pendingRealizations.Count > 0)
            QueueRealization();
    }

    private void ResetRealizations()
    {
        _readingPause?.Stop();
        _pendingRealizations.Clear();
        if (_awaitingRealizationLayout)
            LayoutUpdated -= OnRealizationLayoutUpdated;
        _awaitingRealizationLayout = false;
        _realizationVersion++;
    }

    private IEnumerable<TranscriptTurnView> TranscriptHosts()
    {
        // Stop at the lightweight host; walking an already built markdown tree can
        // visit hundreds of descendants just to find the next turn.
        for (var i = _transcript.LeavingRows; i < _transcript.ItemCount; i++)
            if (_transcript.ContainerFromIndex(i) is ContentPresenter { Child: TranscriptTurnView host })
                yield return host;
    }

    private bool IsChatReadyForEntrance()
    {
        if (!_awaitingChatEntrance || !this.IsAttachedToVisualTree()
            || _shell is not { IsChatPage: true, HasPageOverlay: false }
            || _shell.Chat.IsLoading || ShouldDeferTranscriptRealization
            || this.FindControl<Border>("ChatTranscriptSideInset") is not { } transcript
            || !transcript.IsMeasureValid || !transcript.IsArrangeValid
            || (Shell is { IsFollowingTail: true, CurrentDistanceFromBottom: >= 1 }))
            return false;

        var ready = 0;
        foreach (var host in TranscriptHosts())
        {
            if (!host.IsReadyForEntrance)
                return false;
            ready++;
        }
        return ready == _shell.Chat.Turns.Count;
    }

    /// <summary>
    /// Shows the new chat, or lets it leave as the desktop's does (<see cref="NewChatMotion"/>), whether for the
    /// conversation or for the keyboard. Where nobody would see it go, it is simply gone.
    /// </summary>
    private void UpdateWelcome(bool enters = true)
    {
        if (this.FindControl<Border>("WelcomeSideInset") is not { } welcome)
            return;

        // A change of layout announces it too, which is no reason to come in or leave again.
        var shows = ShowsPhoneWelcome;
        if (shows == (welcome.IsVisible && !_isWelcomeLeaving))
            return;

        if (shows)
        {
            HideWelcome();
            welcome.IsVisible = true;
            if (enters && !_awaitingChatEntrance)
                PlayWelcomeEntrance();
            return;
        }

        StopWelcomeEntrances();
        if (!welcome.IsEffectivelyVisible || UIMotion.GetIsOff(this)
            || _shell is not { IsChatPage: true, HasPageOverlay: false, HasWelcomeSpace: true } shell
            || !shell.CanDockDrawer && (shell.IsDrawerOpen || shell.IsDrawerPresented)
            || this.FindControl<StackPanel>("WelcomeLaunch") is not { } launch
            || this.FindControl<StackPanel>("WelcomeDock") is not { } dock)
        {
            HideWelcome();
            return;
        }

        _isWelcomeLeaving = true;
        welcome.IsHitTestVisible = false;
        // The composer rises over it with the keyboard, and what leaves stays where it was.
        if (shell.IsKeyboardOpen && this.FindControl<ScrollViewer>("WelcomeScroll") is { } page)
        {
            page.Height = page.Bounds.Height;
            page.VerticalAlignment = VerticalAlignment.Top;
        }
        SlideFadeEntrance.LeaveComposited(launch, NewChatMotion.GreetingOffset, NewChatMotion.Slide, fades: false);
        SlideFadeEntrance.LeaveComposited(dock, dock.Bounds.Height, NewChatMotion.Slide, fades: false);
        SlideFadeEntrance.LeaveComposited(welcome, 0, NewChatMotion.Slide, HideWelcome);
    }

    private void HideWelcome()
    {
        _isWelcomeLeaving = false;
        if (this.FindControl<Border>("WelcomeSideInset") is not { } welcome)
            return;
        SlideFadeEntrance.StopComposited(welcome);
        foreach (var part in new[] { "WelcomeLaunch", "WelcomeDock" })
            if (this.FindControl<StackPanel>(part) is { } leaving)
                SlideFadeEntrance.StopComposited(leaving);
        welcome.IsVisible = false;
        welcome.IsHitTestVisible = true;
        if (this.FindControl<ScrollViewer>("WelcomeScroll") is { } page)
        {
            page.ClearValue(HeightProperty);
            page.ClearValue(VerticalAlignmentProperty);
        }
    }

    /// <summary>
    /// The welcome composes in as the desktop's launchpad does: the greeting rises first, the starters
    /// follow, and the setups settle onto the composer last.
    /// </summary>
    private void PlayWelcomeEntrance()
    {
        if (!ShowsPhoneWelcome || _shell?.HasPageOverlay != false)
            return;

        if (_welcomeEntrances is null)
        {
            if (this.FindControl<StackPanel>("WelcomeHero") is not { } hero
                || this.FindControl<ItemsControl>("WelcomeStarters") is not { } starters
                || this.FindControl<StackPanel>("WelcomeDock") is not { } dock)
                return;

            _welcomeEntrances =
            [
                new MobileEntrance(hero),
                new MobileEntrance(starters, offsetY: 14, delay: TimeSpan.FromMilliseconds(70)),
                new MobileEntrance(dock, offsetY: 10, delay: TimeSpan.FromMilliseconds(140))
            ];
        }

        foreach (var entrance in _welcomeEntrances)
            entrance.Play();
    }

    private void StopWelcomeEntrances()
    {
        if (_welcomeEntrances is null)
            return;
        foreach (var entrance in _welcomeEntrances)
            entrance.Stop();
    }

    private void DisposeWelcomeEntrances()
    {
        if (_welcomeEntrances is null)
            return;
        foreach (var entrance in _welcomeEntrances)
            entrance.Dispose();
        _welcomeEntrances = null;
    }

    private void PlayMountedChatEntrance()
    {
        if (_awaitingChatEntrance || !IsEffectivelyVisible
            || _shell is not { IsChatPage: true, HasPageOverlay: false }
            || (!_shell.CanDockDrawer && (_shell.IsDrawerOpen || _shell.IsDrawerPresented))
            || _shell.Chat.IsLoading)
            return;

        if (this.FindControl<Border>("ChatTranscriptSideInset") is { } transcript)
            TranscriptEntrance(transcript).Play();
        PlayWelcomeEntrance();
    }

    /// <summary>A phone's conversation rises into place. In a desktop window it fades in where it stands, as the window's own do.</summary>
    private MobileEntrance TranscriptEntrance(Border transcript) => _transcriptEntrance ??= _shell?.IsDesktopHub == true
        ? new MobileEntrance(transcript, offsetY: 0, duration: TimeSpan.FromMilliseconds(130))
        : new MobileEntrance(transcript);

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_shell?.Chat.IsApplyingTranscript == true)
        {
            _transcriptContentChanged = true;
            return;
        }

        SynchronizeObservers();
        if (_shell?.Chat.IsLatestWindow != true)
            return;

        RequestFollow(newContent: true);
    }

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is QuestionItemViewModel
            && e.PropertyName is nameof(QuestionItemViewModel.HasAnswerDraft)
                or nameof(QuestionItemViewModel.IsPending))
        {
            _shell?.Chat.NotifyUnsentWorkChanged();
        }

        if (_shell?.Chat.IsLatestWindow != true)
            return;

        // Streaming grows an existing row rather than adding one. That is layout growth, not new
        // content: it must not re-arm the "unseen content" badge on every token.
        if (e.PropertyName is nameof(AssistantItemViewModel.Text)
            or nameof(WorkCardViewModel.IsActive)
            or nameof(WorkGroupViewModel.ActivityPreview)
            or nameof(ReasoningCardViewModel.Content))
            RequestFollow(newContent: false);
    }

    private void OnPickerPresentationChanged(object? sender, InteractivePickerEventArgs args) =>
        SetPickerOwner(args.IsPresented ? args.Source as StrataInteractiveBlock : null);

    // Tracking the owner lets system Back close its sheet, and a removed owner (chat switch, reset)
    // cannot leave the chat believing a sheet still covers it.
    private void SetPickerOwner(StrataInteractiveBlock? owner)
    {
        if (_pickerOwner is not null)
            _pickerOwner.DetachedFromVisualTree -= OnPickerOwnerDetached;
        _pickerOwner = owner;
        if (owner is not null)
            owner.DetachedFromVisualTree += OnPickerOwnerDetached;
        if (_shell is not null)
            _shell.Chat.IsInteractivePickerOpen = owner is not null;
    }

    private void OnPickerOwnerDetached(object? sender, VisualTreeAttachmentEventArgs e) => SetPickerOwner(null);

    private void OnChatPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MobileChatViewModel.PromptText))
            NoteInteraction();
        if (e.PropertyName is nameof(MobileChatViewModel.IsLoading) or nameof(MobileChatViewModel.IsEditingMessage))
            _promptCompletion?.Refresh();

        if (e.PropertyName == nameof(MobileChatViewModel.ShowFollowUpSuggestions))
            OnFollowUpSuggestionsChanged();

        if (e.PropertyName == nameof(MobileChatViewModel.IsWorking))
        {
            var isWorking = _shell?.Chat.IsWorking == true;
            var started = isWorking && !_wasWorking;
            _wasWorking = isWorking;
            if (started && this.IsAttachedToVisualTree() && IsEffectivelyVisible
                && _shell is { IsChatPage: true, HasPageOverlay: false }
                && this.FindControl<StrataTypingIndicator>("ChatTyping") is { } working)
            {
                _workingEntrance ??= new MobileEntrance(
                    working, offsetY: 6, duration: TimeSpan.FromMilliseconds(180));
                _workingEntrance.Play();
            }
            else if (!isWorking)
                _workingEntrance?.Stop();
        }


        if (e.PropertyName == nameof(MobileChatViewModel.HasAttachments))
            UpdateComposerFocus();

        if (e.PropertyName == nameof(MobileChatViewModel.IsLoading))
        {
            if (_shell?.Chat.IsLoading == true)
                _backToMessage.IsVisible = false;
            if (_awaitingChatEntrance)
                QueueChatEntrance();
            else if (_shell is { HasRestoredTranscriptOffset: true, Chat.IsLoading: false })
                Dispatcher.UIThread.Post(RestoreTranscriptViewport, DispatcherPriority.Background);
        }

        if (e.PropertyName == nameof(MobileChatViewModel.IsInteractivePickerOpen)
            && _shell?.Chat.IsInteractivePickerOpen == false && _pickerOwner is { } pickerOwner)
        {
            pickerOwner.ClosePicker();
            return;
        }

        if (e.PropertyName == nameof(MobileChatViewModel.HasOpenSheet))
        {
            UpdateNativeComposerVisibility();
            return;
        }

        if (e.PropertyName == nameof(MobileChatViewModel.IsMessageMenuOpen))
        {
            OnMessageMenuOpenChanged();
            return;
        }

        if (e.PropertyName == nameof(MobileChatViewModel.IsEditingMessage))
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_shell?.Chat.IsEditingMessage == true
                    && this.FindControl<TextBox>("MessageEditTextBox") is { IsEffectivelyVisible: true } textBox)
                {
                    textBox.Focus();
                    textBox.CaretIndex = textBox.Text?.Length ?? 0;
                }
            }, DispatcherPriority.Loaded);
            return;
        }

        // The comment sheet opens with the keyboard up, the caret after what the comment already says.
        if (e.PropertyName == nameof(MobileChatViewModel.IsCommentEditorOpen) && _shell?.Chat.IsCommentEditorOpen == true)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_shell?.Chat.IsCommentEditorOpen == true
                    && this.FindControl<TextBox>("CommentTextBox") is { IsEffectivelyVisible: true } textBox)
                {
                    textBox.Focus();
                    textBox.CaretIndex = textBox.Text?.Length ?? 0;
                }
            }, DispatcherPriority.Loaded);
            return;
        }

        if (e.PropertyName == nameof(MobileChatViewModel.IsEffortSheetOpen)
            && _shell?.Chat.IsEffortSheetOpen == true)
        {
            FocusEffortSlider();
            return;
        }

        if (e.PropertyName == nameof(MobileChatViewModel.IsContextSheetOpen)
            && _shell?.Chat.IsContextSheetOpen == true)
        {
            Dispatcher.UIThread.Post(
                () =>
                {
                    var selected = this.FindControl<StrataBottomSheet>("ContextSheet")
                        ?.GetVisualDescendants()
                        .OfType<Button>()
                        .FirstOrDefault(button => button.DataContext is PickerOption { IsSelected: true });
                    selected?.Focus();
                },
                DispatcherPriority.Loaded);
            return;
        }

        // A card that waits for the user comes into view like any new row, unless the reader is elsewhere.
        if (e.PropertyName == nameof(MobileChatViewModel.HasPendingPermissionRequests)
            && _shell?.Chat is { IsLatestWindow: true, HasPendingPermissionRequests: true })
        {
            RequestFollow(newContent: true);
            return;
        }

        if (e.PropertyName is not (nameof(MobileChatViewModel.IsStreaming) or nameof(MobileChatViewModel.IsBusy)))
            return;

        // Status can originate from desktop or another mobile surface. It may update the progress
        // affordance, but it must not override a reader who deliberately scrolled away. Only the
        // explicit local ChatActivitySubmitted signal above forces the viewport to the tail.
        RequestFollow(newContent: false);
    }

    /// <summary>
    /// Asks the shell to follow the tail at most once per frame. Honours a reader who has
    /// deliberately scrolled up — that check lives in Strata's scroll policy.
    /// </summary>
    private void RequestFollow(bool newContent)
    {
        if (_shell?.Chat.IsApplyingTranscript == true || _awaitingChatEntrance)
            return;

        if (_followQueued)
            return;

        _followQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _followQueued = false;

            if (newContent)
                Shell?.NotifyTranscriptContentChanged();
            else
                Shell?.NotifyTranscriptLayoutChanged();
        }, DispatcherPriority.Background);
    }

    private void SynchronizeObservers()
    {
        if (_shell is not { } shell)
            return;

        var activeTurns = new HashSet<TranscriptTurnViewModel>(
            shell.Chat.Turns,
            ReferenceEqualityComparer.Instance);
        foreach (var turn in _observedTurns.Where(turn => !activeTurns.Contains(turn)).ToArray())
        {
            turn.Items.CollectionChanged -= OnItemsChanged;
            _observedTurns.Remove(turn);
        }

        foreach (var turn in activeTurns)
        {
            if (_observedTurns.Add(turn))
                turn.Items.CollectionChanged += OnItemsChanged;
        }

        // Items are also REPLACED in place when a row changes kind, so derive the complete active
        // set after every collection mutation. That both hooks the replacement and releases the old
        // row immediately instead of retaining every streamed message until the view is detached.
        var activeItems = new HashSet<TranscriptItemViewModel>(
            activeTurns
                .SelectMany(turn => turn.Items)
                .Where(item => item is AssistantItemViewModel
                    or QuestionItemViewModel
                    or WorkCardViewModel { IsActive: true }),
            ReferenceEqualityComparer.Instance);

        foreach (var item in _observedItems.Where(item => !activeItems.Contains(item)).ToArray())
        {
            item.PropertyChanged -= OnItemPropertyChanged;
            _observedItems.Remove(item);
        }

        foreach (var item in activeItems)
        {
            if (_observedItems.Add(item))
                item.PropertyChanged += OnItemPropertyChanged;
        }
    }

    private void ClearObservers()
    {
        foreach (var turn in _observedTurns)
            turn.Items.CollectionChanged -= OnItemsChanged;
        _observedTurns.Clear();

        foreach (var item in _observedItems)
            item.PropertyChanged -= OnItemPropertyChanged;
        _observedItems.Clear();
    }

    private void OnQuestionAnswered(object? sender, string answer)
    {
        if (sender is not StrataQuestionCard { DataContext: QuestionItemViewModel question })
            return;

        if (DataContext is MobileShellViewModel shell)
            _ = shell.Chat.AnswerQuestionAsync(question.QuestionId, answer);
    }

    /// <summary>
    /// An answer asked to be copied. A desktop takes it with its formatting; a phone's clipboard takes the words, without
    /// the paths its pictures have here.
    /// </summary>
    private void OnMessageCopyRequested(object? sender, StrataCopyRequestedEventArgs e)
    {
        if (e.Source is not StrataChatMessage { DataContext: AssistantItemViewModel answer }
            || e.IsSelection || _shell?.IsDesktopHub != false)
            return;
        e.Handled = true;
        e.ClipboardWriteTask = CopyAnswerAsync(answer);
    }

    private async Task CopyAnswerAsync(AssistantItemViewModel answer)
    {
        try
        {
            await CopyMessageTextAsync(this, answer.SelectionText);
        }
        catch (Exception ex)
        {
            if (_shell is { } shell)
                shell.Chat.ErrorText = Strings.Get("CopyAnswerFailed");
            Trace.TraceWarning($"[Mobile] Answer copy failed: {ex}");
            // The answer doesn't say it was copied.
            throw;
        }
    }

    private void OnMessageReplyRequested(object? sender, StrataReplyRequestedEventArgs e)
    {
        if (e.Source is not StrataChatMessage { DataContext: AssistantItemViewModel answer })
            return;
        e.Handled = true;
        _shell?.Chat.ReplyToAnswer(answer, e.IsSelection ? e.Text : null);
    }

    /// <summary>In a desktop's window a comment is written right where its words are.</summary>
    private void OnMessageCommentRequested(object? sender, StrataCommentRequestedEventArgs e)
    {
        if (e.Source is not StrataChatMessage { DataContext: AssistantItemViewModel answer })
            return;
        e.Handled = true;
        _shell?.Chat.ApplyComment(answer, e.Text, e.Comment, e.Highlight, e.IsRemoval);
    }
    /// <summary>A bubble of My Lumi's asked to be copied.</summary>
    private async void OnCopyTextRequested(string text)
    {
        try
        {
            await CopyMessageTextAsync(this, text);
        }
        catch (Exception ex)
        {
            if (_shell is { } shell)
                shell.Chat.ErrorText = Strings.Get("CopyMessageFailed");
            Trace.TraceWarning($"[Mobile] Bubble copy failed: {ex}");
        }
    }

    internal static async Task CopyMessageTextAsync(Control source, string text)
    {
        var clipboard = TopLevel.GetTopLevel(source)?.Clipboard
            ?? throw new InvalidOperationException(Strings.Get("CopyMessageFailed"));
        var data = new DataTransfer();
        data.Add(DataTransferItem.CreateText(text));
        await clipboard.SetDataAsync(data);
    }

    private async void OnCopyMessageClick(object? sender, RoutedEventArgs e)
    {
        if (_shell is not { } shell || !shell.Chat.HasSelectedMessageText)
            return;
        var text = shell.Chat.SelectedMessageText;
        shell.Chat.CloseMessageActionsCommand.Execute(null);
        try
        {
            await CopyMessageTextAsync(this, text);
        }
        catch (Exception ex)
        {
            if (_shell == shell)
                shell.Chat.ErrorText = Strings.Get("CopyMessageFailed");
            Trace.TraceWarning($"[Mobile] Message copy failed: {ex}");
        }
    }

    /// <summary>
    /// The menu's Select text: the pressed message's words are selected in place, with handles to narrow them and the
    /// bar of actions over them.
    /// </summary>
    private void OnSelectMessageTextClick(object? sender, RoutedEventArgs e)
    {
        if (_shell is not { Chat: { SelectedMessage: { } message } chat })
            return;
        var anchor = FindMessageAnchor(message);
        chat.CloseMessageActionsCommand.Execute(null);
        if (anchor is not null)
            StrataTextSelection.SelectAllForTouch(anchor);
    }

    private void OnAnswerCommentTapped(object? sender, StrataCommentHighlightEventArgs e)
    {
        e.Handled = true;
        _shell?.Chat.OpenCommentHighlight(e.Highlight);
    }

    /// <summary>A long press selected words in place: the platform answers with its tick.</summary>
    private static void OnTouchSelectionStarted(object? sender, RoutedEventArgs e) =>
        MobilePlatformServices.LongPressFeedback?.Invoke();

    internal bool TryMinimizeSideChat() =>
        IsEffectivelyVisible && _shell is { HasPageOverlay: false, Chat.HasOpenSheet: false, IsDrawerOverlay: false }
        && _sideChat.TryMinimize();

    private void OpenSideChat(string? selection)
    {
        if (_shell is not { Chat.CanAskLumi: true } shell)
            return;
        ReleaseComposerFocus();
        _sideChat.Open(() => shell.CreateSideChat(!UIMotion.GetIsOff(this)), selection, _transcript);
    }

    private void OnSelectionAskRequested(object? sender, StrataAskRequestedEventArgs e)
    {
        if (e.Source is not Visual source || !_transcript.IsVisualAncestorOf(source))
            return;
        e.Handled = true;
        OpenSideChat(e.Text);
    }

    private MenuItem CreateAskItem(string? selection)
    {
        var chat = _shell?.Chat;
        var id = chat?.ChatId;
        return SideChatHost.CreateAskItem(selection, () =>
        {
            if (_shell?.Chat == chat && chat?.ChatId == id)
                OpenSideChat(selection);
        });
    }

    private void OnPreparingMessageMenu(object? sender, StrataMessageMenuEventArgs e)
    {
        if (!IsInDesktopWindow || _shell?.Chat.CanAskLumi != true
            || e.Source is not StrataChatMessage { IsEditing: false } message || !_transcript.IsVisualAncestorOf(message))
            return;
        e.Items.Insert(0, CreateAskItem(e.SelectedText));
        e.Items.Insert(1, new Separator());
    }

    private void OnChatMenuOpening(object? sender, CancelEventArgs e)
    {
        if (!IsInDesktopWindow || _shell?.Chat.CanAskLumi != true)
            e.Cancel = true;
        else if (sender is ContextMenu menu)
            menu.ItemsSource = new[] { CreateAskItem(StrataTextSelection.GetActiveSelectedText(_transcript)) };
    }

    /// <summary>Actions for the selected words that the connected PC supports.</summary>
    private void SetTouchSelectionActions(MobileChatViewModel? chat) =>
        StrataTextSelection.SetTouchActions(this, chat is null ? null :
        [
            new StrataTextSelectionAction(Strings.Get("Reply"), StrataIcons.Reply, chat.ReplyToSelectionCommand),
            new StrataTextSelectionAction(Strings.Get("CommentAction"), StrataIcons.ChatMessage, chat.CommentOnSelectionCommand),
            new StrataTextSelectionAction(Strings.Get("Chat_Ask"), StrataIcons.ChatSpark, chat.AskAboutSelectionCommand)
        ]);

    private void OnMessageShareRequested(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not StrataChatMessage { DataContext: AssistantItemViewModel answer })
            return;

        e.Handled = true;
        if (!MobilePlatformServices.TextShare.TryShare(answer.SelectionText, _shell?.Chat.Title)
            && _shell is { } shell)
        {
            shell.Chat.ErrorText = Strings.Get("ShareAnswerFailed");
        }
    }

    /// <summary>A page an answer came from opens in the browser.</summary>
    private async void OnPageRequested(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || TopLevel.GetTopLevel(this)?.Launcher is not { } launcher)
        {
            return;
        }

        try
        {
            if (!await launcher.LaunchUriAsync(uri) && _shell is { } shell)
                shell.Chat.ErrorText = Strings.Get("OpenSourceFailed");
        }
        catch (Exception ex)
        {
            if (_shell is { } shell)
                shell.Chat.ErrorText = Strings.Get("OpenSourceFailed");
            Trace.TraceWarning($"[Mobile] Source launch failed: {ex}");
        }
    }

    /// <summary>A file the PC still has opens in its preview, where a picture leads on to those beside it.</summary>
    private void OnFileOpenRequested(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not Control { DataContext: FileChipViewModel { File: { MessageId: not null, FileName.Length: > 0 } file } } chip
            || _shell is not { } shell)
        {
            return;
        }

        e.Handled = true;
        shell.Chat.OpenAttachmentPreview(file,
            (chip.FindAncestorOfType<ItemsControl>()?.ItemsSource as IEnumerable<FileChipViewModel>)?.Select(static item => item.File),
            shell.IsDesktopHub ? (images, index) => OpenDesktopGallery(chip, shell, images, index) : null);
    }

    // Strata's desktop gallery asks for the current picture on navigation. Supplying bytes rather
    // than paths also keeps "Show in folder" and "Copy path" off files that live on another PC.
    private static bool OpenDesktopGallery(Control owner, MobileShellViewModel shell,
        IReadOnlyList<RemoteAttachment> images, int index)
    {
        var chatId = shell.Chat.ChatId;
        var frames = images.Select((image, i) => new MarkdownImageFrameInfo(
            new MarkdownImageSource($"{image.MessageId:N}:{i}", image.FileName, null, null), image.FileName, null)).ToArray();
        return MarkdownImageViewer.Open(owner, frames, index, InteractiveLabels.ForLanguage(Strings.Language),
            host: null, async (source, token) =>
            {
                var picture = images[Array.FindIndex(frames, frame => frame.Source == source)];
                var download = await shell.DownloadPreviewFileAsync(chatId, picture, token);
                if (download.Path is not { } path)
                    throw new IOException(download.Error);
                try
                {
                    if (new FileInfo(path).Length > RemoteProtocol.MaxMarkdownImageBytes)
                        throw new InvalidDataException(Strings.Get("ProducedFileTooLarge"));
                    return await File.ReadAllBytesAsync(path, token);
                }
                finally
                {
                    FilePreviewViewModel.DeleteQuietly(path);
                }
            }) is not null;
    }
}