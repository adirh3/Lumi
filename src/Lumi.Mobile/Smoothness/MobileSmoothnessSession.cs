#if DEBUG || LUMI_MOBILE_SMOOTHNESS
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Views;
using StrataTheme.Controls;

namespace Lumi.Mobile.Smoothness;

internal sealed record SmoothnessRequest(string Operation, string? Scenario = null, int StallMs = 0);
internal sealed record SmoothnessTarget(double X, double Y, double Width, double Height, double Scale);
internal sealed record SmoothnessFrame(double TimeMs, double Offset, double BlankFraction, double KeyboardInset = 0,
    double? TailError = null, double? BubbleBottom = null, double? HistoryShift = null, double? ContentOffset = null);
internal sealed record SmoothnessPresentation(double TimeMs, string TurnId, string[] Kinds, string Phase,
    double DurationMs, double ViewportDistance, int VisualCount = 0);
internal sealed record SmoothnessTyping(double TimeMs, int Length);

internal sealed class SmoothnessMeasurement
{
    public string Scenario { get; set; } = "";
    public bool Complete { get; set; }
    public string? Error { get; set; }
    public double? InputToReadyMs { get; set; }
    /// <summary>How long the tap waited for the UI thread, where the host reports when it happened.</summary>
    public double? InputDelayMs { get; set; }
    /// <summary>A second tap made while the first was still being answered, from the first.</summary>
    public double? SecondInputMs { get; set; }
    public double? SecondInputDelayMs { get; set; }
    /// <summary>What the action had cost by the time it was ready.</summary>
    public long AllocatedBytes { get; set; }
    public int LayoutPasses { get; set; }
    public int VisualsBefore { get; set; }
    public int VisualsAfter { get; set; }
    public List<SmoothnessTyping> Typing { get; set; } = [];
    /// <summary>For switches, when the opened chat is shown and the PC has confirmed it, so it can be acted on.</summary>
    public double? InputToActionableMs { get; set; }
    public double? InputToTranscriptMs { get; set; }
    public double? InputToTailMs { get; set; }
    public double? InputToUncoveredMs { get; set; }
    public double? InputToConfirmationMs { get; set; }
    public double? InputToStreamMs { get; set; }
    public double? InputToReplyMs { get; set; }
    public int BubbleReplacements { get; set; }
    public double? InputToScrollMs { get; set; }
    public double? InputToFocusMs { get; set; }
    public double? InputToKeyboardRequestMs { get; set; }
    public double? InputToKeyboardReportedMs { get; set; }
    public double? KeyboardAnimationMs { get; set; }
    public bool SoftKeyboardExpected { get; set; }
    public double StartMs { get; set; }
    public double ActiveEndMs { get; set; }
    public double EndMs { get; set; }
    public double InputFinishedMs { get; set; }
    public double Travel { get; set; }
    public int GestureUpdates { get; set; }
    public int InjectedStallMs { get; set; }
    public double? InjectedStallAtMs { get; set; }
    public int Gen2Collections { get; set; }
    public List<SmoothnessFrame> Frames { get; set; } = [];
    public List<SmoothnessPresentation> Presentations { get; set; } = [];
}

internal sealed class SmoothnessState
{
#if DEBUG
    public string Configuration { get; set; } = "Debug";
#else
    public string Configuration { get; set; } = "Release";
#endif
    public string Fixture { get; set; } = MobileSmoothnessFixture.Version;
    public string[] Scenarios { get; set; } = MobileSmoothnessSession.Scenarios;
    public SmoothnessTarget? Target { get; set; }
    /// <summary>Where the driver taps again before the first tap has been answered.</summary>
    public SmoothnessTarget? SecondTarget { get; set; }
    public string? TextToType { get; set; }
    public int ActionTimeoutMs { get; set; }
    public SmoothnessMeasurement? Measurement { get; set; }
    public List<SmoothnessPresentation> PreparationPresentations { get; set; } = [];
    public int ChatCount { get; set; } = MobileSmoothnessFixture.ChatCount;
    public int TotalMessageCount { get; set; } = MobileSmoothnessFixture.TurnCount * 2;
    public int LoadedTurns { get; set; }
    public double ViewWidth { get; set; }
    public double ViewHeight { get; set; }
    public double Scale { get; set; }
    public double ClockMs { get; set; }
    public double NativeClockMs { get; set; }
    public string? Error { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SmoothnessRequest))]
[JsonSerializable(typeof(SmoothnessState))]
internal sealed partial class SmoothnessJsonContext : JsonSerializerContext;

/// <summary>
/// Observes real host-injected touches and semantic readiness. UI frame opportunities are deliberately
/// not called presented frames; the runner independently records canvas/surface output.
/// </summary>
internal sealed class MobileSmoothnessSession : IDisposable
{
    internal static readonly string[] Scenarios =
    [
        "scroll-plain", "scroll-rich", "scroll-code", "scroll-chats", "scroll-models",
        "switch-plain", "switch-rich", "switch-code",
        "popup-model", "popup-project", "popup-title",
        "nav-jobs", "nav-customize", "nav-settings", "nav-chats",
        "composer-empty", "composer-plain", "composer-rich", "composer-code",
        "scroll-reveal-cold", "scroll-reveal-retained",
        "send-plain", "send-rich", "send-work",
        "open-rich", "chat-back",
        "settings-appearance", "settings-defaults", "settings-back",
        "rapid-return", "stream-back", "stream-settings", "type-plain"
    ];
    private const string TextToType = "make it feel instant";
    private readonly MobileShellView _view;
    private readonly MobileShellViewModel _shell;
    private readonly TopLevel _root;
    private readonly StrataChatShell _chatShell;
    private readonly ItemsControl _transcript;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Func<double> _nativeClock;
    private readonly bool _hostTimesInput;
    private readonly bool _softKeyboardExpected;
    private readonly Func<NativeComposerEditorHost, Point, bool>? _nativeEditorHitTest;
    private StrataChatComposer? _composer;
    private TextBox? _composerInput;
    private SmoothnessMeasurement? _measurement;
    private SmoothnessTarget? _target;
    private SmoothnessTarget? _secondTarget;
    private double _hostClockOffset;
    private long _allocated;
    private int _layoutPasses;
    private ScrollViewer? _scroll;
    private TranscriptTurnView[] _turns = [];
    private Func<bool>? _ready;
    private TranscriptTurnView? _scrollAnchor;
    private double _anchorY;
    private double _previousContentOffset;
    private double _lastMovementMs;
    private double? _releasedMs;
    private int _gen2;
    private int _stallMs;
    private int _version;
    private bool _disposed;
    private bool _capturePreparation;
    private readonly List<SmoothnessPresentation> _preparationPresentations = [];

    public MobileSmoothnessSession(
        MobileShellView view, Func<double>? nativeClock = null, bool softKeyboardExpected = false,
        Func<NativeComposerEditorHost, Point, bool>? nativeEditorHitTest = null)
    {
        _view = view;
        _shell = view.DataContext as MobileShellViewModel
            ?? throw new InvalidOperationException("The benchmark shell is not mounted.");
        _root = TopLevel.GetTopLevel(view)
            ?? throw new InvalidOperationException("A headed renderer is required.");
        var chat = view.FindControl<ChatDetailView>("ChatSurface")!;
        _chatShell = chat.FindControl<StrataChatShell>("ChatShell")!;
        _transcript = chat.FindControl<ItemsControl>("Transcript")!;
        _hostTimesInput = nativeClock is not null;
        _nativeClock = nativeClock ?? (() => Stopwatch.GetTimestamp() * 1000d / Stopwatch.Frequency);
        _softKeyboardExpected = softKeyboardExpected;
        _nativeEditorHitTest = nativeEditorHitTest;
        view.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel, true);
        view.AddHandler(InputElement.PointerReleasedEvent, OnReleased, RoutingStrategies.Tunnel, true);
        view.AddHandler(InputElement.ScrollGestureEvent, OnScrollGesture, RoutingStrategies.Bubble, true);
        view.AddHandler(InputElement.ScrollGestureEndedEvent, OnScrollEnded, RoutingStrategies.Bubble, true);
        _view.SmoothnessKeyboardReported += OnKeyboardReported;
        TranscriptTurnView.PresentationMeasured += OnPresentationMeasured;
        _root.LayoutUpdated += OnLayoutUpdated;
        _shell.Chat.PropertyChanged += OnChatPropertyChanged;
    }

    private double Now => _clock.Elapsed.TotalMilliseconds;

    // Opening overlaps the subscription and first read, then confirms. A send has three
    // successive reads: confirmation, first answer and final answer.
    private const int DefaultTimeoutMs = 15_000;
    private const int OpenTimeoutMs = DefaultTimeoutMs + 2 * MobileSmoothnessFixture.MaxDelayMs;
    private int ActionTimeoutMs => _sendText is not null ? DefaultTimeoutMs + 3 * MobileSmoothnessFixture.MaxDelayMs
        : _switchTo is not null ? OpenTimeoutMs : DefaultTimeoutMs;

    public async Task<string> CommandAsync(string json)
    {
        try
        {
            var request = JsonSerializer.Deserialize(json, SmoothnessJsonContext.Default.SmoothnessRequest)
                ?? throw new InvalidDataException("Missing benchmark request.");
            switch (request.Operation)
            {
                case "prepare":
                case "prepare-layout-costs":
                    _preparationPresentations.Clear();
                    _capturePreparation = request.Operation == "prepare-layout-costs";
                    try { await PrepareAsync(request.Scenario ?? ""); }
                    finally { _capturePreparation = false; }
                    break;
                case "arm":
                    if (_target is null || _ready is null || _measurement?.StartMs > 0 && !_measurement.Complete)
                        throw new InvalidOperationException("Prepare and finish an action before arming it.");
                    if (request.StallMs is < 0 or > 250)
                        throw new ArgumentOutOfRangeException(nameof(request.StallMs));
                    if (request.Scenario != _scenario)
                        throw new InvalidDataException("The armed scenario must match the prepared surface.");
                    if (_sendText is not null)
                    {
                        if (!_chatShell.IsPinnedToBottom || !TailIsLaidOut()
                            || _chatShell.GetUnobscuredTranscriptBounds(_transcript, _transcript) is not { } area
                            || _softKeyboardExpected && !ComposerReady())
                            throw new InvalidOperationException("Send must start on a realized, pinned tail with its editor ready.");
                        _restingTail = _transcript.Bounds.Height - area.Bottom;
                        _historyItem = _shell.Chat.Turns[^1].DisplayItems[^1].Id;
                        _historyBottom = HistoryBottom()
                            ?? throw new InvalidOperationException("The answer above the send is not visible.");
                    }
                    _stallMs = request.StallMs;
                    _measurement = new SmoothnessMeasurement
                    {
                        Scenario = request.Scenario ?? _scenario,
                        SoftKeyboardExpected = _softKeyboardExpected
                            && (_sendText is not null || _scenario.StartsWith("composer-", StringComparison.Ordinal))
                    };
                    _releasedMs = null;
                    _scrollAnchor = null;
                    _previousContentOffset = SampleScroll().ContentOffset;
                    _measurement.VisualsBefore = CountVisuals();
                    _allocated = GC.GetTotalAllocatedBytes(precise: true);
                    var asked = Now;
                    var hostNow = _nativeClock();
                    _hostClockOffset = hostNow - (asked + Now) / 2;
                    _gen2 = GC.CollectionCount(2);
                    _version++;
                    break;
                case "finish-input":
                    if (_measurement is not { Complete: false, StartMs: > 0 } active)
                        throw new InvalidOperationException("Finish input only after the armed action received touch input.");
                    active.InputFinishedMs = Now;
                    if (_scenario == "type-plain")
                        _releasedMs = Now;
                    break;
                case "read":
                    if (_measurement is { Complete: false, StartMs: > 0 } measurement
                        && Now - measurement.StartMs > ActionTimeoutMs)
                        Fail($"The action did not reach visible, settled content within {ActionTimeoutMs} ms.");
                    break;
                default:
                    throw new InvalidDataException($"Unknown benchmark operation: {request.Operation}.");
            }
            return SerializeState();
        }
        catch (Exception error)
        {
            Trace.TraceError($"[Mobile] Smoothness: {error}");
            return JsonSerializer.Serialize(new SmoothnessState { Error = $"{_scenario}: {error}" },
                SmoothnessJsonContext.Default.SmoothnessState);
        }
    }

    private string _scenario = "";
    private string? _sendText;
    private Guid? _switchTo;
    private double _restingTail;
    private double _historyBottom;
    private string? _historyItem;

    private async Task PrepareAsync(string scenario)
    {
        if (!Scenarios.Contains(scenario, StringComparer.Ordinal))
            throw new InvalidDataException($"Unknown mobile scenario: {scenario}.");
        _version++;
        _measurement = null;
        _target = _secondTarget = null;
        _scenario = scenario;
        _switchTo = null;
        _sentBubble = null;
        _sendText = scenario switch
        {
            "send-plain" => "How does this work?",
            "send-rich" => "Compare these steps.\nExplain each trade-off.\nWhich one is best?",
            "send-work" => MobileSmoothnessFixture.WorkMessage,
            _ => null
        };
        await WaitAsync(() => _shell.IsConnected && _shell.IsHostReady && _shell.ChatList.Groups.Count > 0
            && _shell.Chat.AvailableModels.Count == MobileSmoothnessFixture.ModelCount && _shell.Projects.Count == 20,
            "The in-memory PC did not bootstrap.");
        while (_shell.Chat.DismissTopmostSheet()) { }
        _shell.IsProjectPickerOpen = false;
        _shell.IsChatActionsOpen = false;
        await WaitAsync(() => !_shell.IsModalSheetPresented, "Previous sheet did not dismiss.");
        _shell.ActiveProjectId = null;
        _shell.Chat.PromptText = "";
        var reveal = scenario.StartsWith("scroll-reveal-", StringComparison.Ordinal);
        var streams = scenario.StartsWith("stream-", StringComparison.Ordinal);
        var settings = scenario.StartsWith("settings-", StringComparison.Ordinal);
        var index = reveal ? 3 : scenario.EndsWith("plain", StringComparison.Ordinal) ? 0
            : scenario.EndsWith("code", StringComparison.Ordinal) ? 2 : 1;
        var chatView = _view.FindControl<ChatDetailView>("ChatSurface")!;
        chatView.ResetSmoothnessComposerFocus();
        await WaitAsync(() => !_shell.IsKeyboardOpen, "The previous soft keyboard did not close.");
        _composer = chatView.FindControl<StrataChatComposer>("Composer");
        _composerInput = _composer?.GetVisualDescendants().OfType<TextBox>()
            .FirstOrDefault(input => input.Name == "PART_Input");
        _scroll = null;
        if (((reveal || _sendText is not null) && _shell.Chat.ChatId == MobileSmoothnessFixture.ChatId(index))
            || ((streams || scenario == "open-rich") && _shell.Chat.ChatId != Guid.Empty))
        {
            _shell.ChatList.NewChatCommand.Execute(null);
            await WaitAsync(() => _shell.Chat.ChatId == Guid.Empty && !_shell.IsDrawerMoving,
                "The cold transcript did not reset.");
        }

        if (scenario == "composer-empty")
        {
            _shell.ChatList.NewChatCommand.Execute(null);
            await WaitAsync(() => _shell.Chat.ChatId == Guid.Empty && !_shell.IsDrawerMoving
                && !_shell.IsNavigationCoveringContent, "The empty composer did not appear.");
        }
        else if (scenario is not ("scroll-chats" or "popup-project" or "open-rich" or "rapid-return") && !settings
            && !scenario.StartsWith("nav-", StringComparison.Ordinal))
        {
            var setupIndex = scenario.StartsWith("switch-", StringComparison.Ordinal) ? (index + 1) % 3 : index;
            var row = _shell.ChatList.Groups.SelectMany(group => group.Chats)
                .First(chat => chat.Id == MobileSmoothnessFixture.ChatId(setupIndex));
            _shell.ChatList.OpenChatCommand.Execute(row);
            await WaitAsync(() => _shell.Chat.ChatId == row.Id && !_shell.Chat.IsLoading
                && !_shell.Chat.IsConfirmingTranscript
                && chatView.IsConversationInView && !_shell.IsDrawerMoving, "The setup chat did not appear.", OpenTimeoutMs);
        }
        if (streams)
        {
            _shell.Chat.PromptText = MobileSmoothnessFixture.LongMessage;
            _shell.Chat.SendCommand.Execute(null);
            await WaitAsync(() => _shell.Chat.Turns.LastOrDefault()?.DisplayItems.LastOrDefault() is AssistantItemViewModel
                { IsStreaming: true, Text.Length: > 100 }, "The long reply did not start arriving.");
        }
        if (scenario.StartsWith("switch-", StringComparison.Ordinal)
            || scenario is "scroll-chats" or "popup-project" or "open-rich" or "rapid-return" or "stream-settings"
            || settings || scenario.StartsWith("nav-", StringComparison.Ordinal))
        {
            if (settings || scenario == "nav-chats")
                _shell.SelectPlace(MobilePlace.Settings);
            else
                _shell.ShowHome();
            if (scenario == "settings-back")
                _shell.OpenSettingsSectionCommand.Execute(nameof(SettingsSection.Appearance));
            await WaitAsync(() => !_shell.IsDrawerMoving, "Navigation did not settle.");
            if (scenario.StartsWith("switch-", StringComparison.Ordinal) || scenario == "open-rich")
                Find<ScrollViewer>("DrawerScroll").Offset = default;
        }
        if (scenario == "type-plain")
        {
            chatView.FocusSmoothnessComposer();
            await WaitAsync(ComposerReady, "The composer did not become ready for typing.");
        }
        if (scenario == "scroll-models")
        {
            _shell.Chat.OpenModelSheetCommand.Execute(null);
            await WaitAsync(() => SheetReady("ModelSheet"), "The model sheet did not appear.");
        }
        // Compact mobile chrome exposes the model while a draft is being composed.
        if (scenario == "popup-model")
            _shell.Chat.PromptText = "Benchmark draft";
        if (_sendText is not null)
        {
            _shell.Chat.PromptText = _sendText;
            chatView.FocusSmoothnessComposer();
            await WaitAsync(ComposerReady, "The send draft's editor or keyboard did not settle.");
        }
        // Setup is excluded from measurement. Keep the exact same starting position for every repetition.
        _scroll = scenario switch
        {
            "scroll-chats" => Find<ScrollViewer>("DrawerScroll"),
            "scroll-models" => Find<ScrollViewer>("ModelSheetScroll"),
            _ when scenario.StartsWith("scroll-", StringComparison.Ordinal) =>
                chatView.GetVisualDescendants().OfType<ScrollViewer>()
                    .FirstOrDefault(scroll => scroll.Name == "PART_TranscriptScroll")
                    ?? throw new InvalidOperationException("The real transcript scroll presenter did not attach."),
            _ => null
        };
        if (_scroll is not null)
        {
            if (scenario == "scroll-reveal-retained")
            {
                var chatShell = chatView.FindControl<StrataChatShell>("ChatShell")!;
                chatShell.PreserveViewport();
                foreach (var turn in _shell.Chat.Turns.Reverse().ToArray())
                {
                    // By the turn itself: rows of the chat just left can still be ahead of it in the list.
                    _transcript.ScrollIntoView(turn);
                    await WaitAsync(() => _root.IsMeasureValid && _root.IsArrangeValid,
                        "Retained transcript preparation did not settle.");
                    await Task.Delay(32);
                }
            }
            _scroll.Offset = new Vector(0, scenario is "scroll-chats" or "scroll-models" ? 0
                : Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height));
        }
        await WaitAsync(() => _root.IsMeasureValid && _root.IsArrangeValid
            && (_scroll is null || _scroll.IsMeasureValid && _scroll.IsArrangeValid), "Setup layout did not settle.");
        // The setup's entrances must finish before recording a new, independent interaction.
        await Task.Delay(450);

        Control target;
        if (scenario.StartsWith("scroll-", StringComparison.Ordinal))
        {
            target = _scroll!;
            _ready = () => _scroll!.IsMeasureValid && _scroll.IsArrangeValid;
        }
        else if (scenario.StartsWith("switch-", StringComparison.Ordinal) || scenario == "open-rich")
        {
            var id = MobileSmoothnessFixture.ChatId(index);
            _switchTo = id;
            target = _view.GetVisualDescendants().OfType<ListBoxItem>().First(row =>
                row.IsEffectivelyVisible && row.DataContext is ChatListItemViewModel chat && chat.Id == id);
            _ready = () => _shell.Chat.ChatId == id && !_shell.Chat.IsLoading && TailIsLaidOut()
                && chatView.IsConversationInView && !_shell.IsNavigationCoveringContent;
        }
        else if (_sendText is not null)
        {
            target = Find<Button>("PART_SendButton");
            _ready = () => _shell.Chat.ShowThinking && _shell.Chat.PromptText.Length == 0
                && _sentBubble is { IsArrangeValid: true, IsMeasureValid: true }
                && _measurement?.Frames[^1].BubbleBottom is <= 1;
        }
        else if (scenario.StartsWith("composer-", StringComparison.Ordinal))
        {
            target = _composer?.EditorContent as NativeComposerEditorHost
                ?? (Control?)_composerInput
                ?? throw new InvalidOperationException("The production composer input did not attach.");
            _ready = ComposerReady;
        }
        else if (scenario == "type-plain")
        {
            target = _composer?.EditorContent as NativeComposerEditorHost
                ?? (Control?)_composerInput
                ?? throw new InvalidOperationException("The production composer input did not attach.");
            _ready = () => _shell.Chat.PromptText == TextToType;
        }
        else
        {
            var name = scenario switch
            {
                "chat-back" or "stream-back" => "MenuButton",
                "settings-appearance" => "SettingsAppearanceRow",
                "settings-defaults" => "SettingsChatDefaultsRow",
                "settings-back" => "SettingsBackButton",
                "rapid-return" or "stream-settings" => "PlacesSettingsButton",
                "popup-model" => "ComposerModelButton",
                "popup-project" => "DrawerProjectButton",
                "popup-title" => "HeaderDetailsButton",
                "nav-jobs" => "PlacesJobsButton",
                "nav-customize" => "PlacesCustomizeButton",
                "nav-settings" => "PlacesSettingsButton",
                "nav-chats" => "PlacesChatsButton",
                _ => throw new InvalidDataException(scenario)
            };
            target = Find<Button>(name);
            _ready = scenario switch
            {
                "popup-model" => () => SheetReady("ModelSheet"),
                "popup-project" => () => SheetReady("ProjectPickerSheet"),
                "popup-title" => () => SheetReady("RunSettingsSheet"),
                "nav-jobs" => () => _shell.Place == MobilePlace.Jobs
                    && Usable("LibraryPage", control => control.Name == "LibraryEntryButton"),
                "nav-customize" => () => _shell.Place == MobilePlace.Customize
                    && Usable("LibraryPage", control => control is ListBoxItem),
                "nav-settings" or "stream-settings" or "settings-back" => () =>
                    _shell is { Place: MobilePlace.Settings, SettingsSection: SettingsSection.None }
                    && Usable("SettingsPage", control => control.Name == "SettingsAppearanceRow"),
                "settings-appearance" => () => _shell.SettingsSection == SettingsSection.Appearance
                    && Usable("SettingsPage", control => control.Name == "ThemeSystemButton"),
                "settings-defaults" => () => _shell.SettingsSection == SettingsSection.ChatDefaults
                    && Usable("SettingsPage", control => control.Name == "ChatDefaultModelRow"),
                "nav-chats" or "chat-back" or "stream-back" => ChatListUsable,
                "rapid-return" => () => _measurement?.SecondInputMs is not null && _releasedMs is not null && ChatListUsable(),
                _ => throw new InvalidDataException(scenario)
            };
            if (scenario == "rapid-return")
            {
                // The leading place keeps its spot while the open place's name folds away beside it, so a
                // finger that comes straight back meets the same icon before and after the first tap lands.
                var chats = Find<Button>("PlacesChatsButton");
                var icon = Find<Button>("PlacesJobsButton").Bounds.Width / 2;
                if (chats.TranslatePoint(new Point(icon, chats.Bounds.Height / 2), _root) is not { } again)
                    throw new InvalidOperationException("The place to return to has no position.");
                _secondTarget = new(again.X, again.Y, icon * 2, chats.Bounds.Height, _root.RenderScaling);
            }
        }
        var point = default(Point);
        await WaitAsync(() =>
        {
            if (!target.IsEffectivelyVisible || !target.IsEnabled
                || target.Bounds.Width <= 0 || target.Bounds.Height <= 0
                || target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height * 0.5), _root)
                    is not { } position)
                return false;
            point = position;
            var hit = _root.InputHitTest(point) as Visual;
            var nativeHit = target is NativeComposerEditorHost native
                && _nativeEditorHitTest?.Invoke(native, point) == true;
            return nativeHit || hit is not null && (ReferenceEquals(hit, target) || target.IsVisualAncestorOf(hit));
        }, $"The rendered target did not become touch-reachable: {scenario}, {target.Name}.");
        _target = new(point.X, point.Y, target.Bounds.Width, target.Bounds.Height, _root.RenderScaling);
        _turns = chatView.GetVisualDescendants().OfType<TranscriptTurnView>().Where(turn => turn.IsEffectivelyVisible).ToArray();
    }

    private void OnPresentationMeasured(TranscriptTurnView view, string phase, double duration)
    {
        if (_capturePreparation && phase == "measure" && _view.IsVisualAncestorOf(view)
            && view.DataContext is TranscriptTurnViewModel preparedTurn)
        {
            if (_preparationPresentations.Count >= 2000)
                throw new InvalidOperationException("The bounded preparation observer exceeded its event budget.");
            _preparationPresentations.Add(new(Now, preparedTurn.Id,
                preparedTurn.DisplayItems.Select(item => item.Kind).ToArray(), phase, duration,
                view.ViewportDistance, view.GetVisualDescendants().Count()));
        }
        if (_measurement is not { Complete: false, StartMs: > 0 } measurement
            || !_view.IsVisualAncestorOf(view) || view.DataContext is not TranscriptTurnViewModel turn)
            return;
        if (measurement.Presentations.Count >= 2000)
        {
            Fail("The bounded presentation observer exceeded its event budget.");
            return;
        }
        measurement.Presentations.Add(new(Now, turn.Id, turn.DisplayItems.Select(item => item.Kind).ToArray(),
            phase, duration, view.ViewportDistance));
    }

    private T Find<T>(string name) where T : Control => _view.GetVisualDescendants().OfType<T>()
        .First(control => control.Name == name && control.IsEffectivelyVisible);

    private bool ChatListUsable() => _shell is { Place: MobilePlace.Chats, IsDrawerPresented: true }
        && Usable("DrawerContent", control => control is ListBoxItem { DataContext: ChatListItemViewModel });

    /// <summary>
    /// A page counts once its content could be acted on: laid out, drawn, and on top where a finger would land.
    /// The renderer answers hit tests from what it last drew, so a page that is only bound or measured doesn't pass.
    /// </summary>
    private bool Usable(string page, Func<Control, bool> content)
    {
        if (!_root.IsMeasureValid || !_root.IsArrangeValid
            || _view.FindControl<Control>(page) is not { IsEffectivelyVisible: true } root
            || FindShown(root, content) is not { Bounds: { Width: > 0, Height: > 0 } } control
            || control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), _root) is not { } point)
            return false;
        return _root.InputHitTest(point) is Visual hit && (ReferenceEquals(hit, control) || control.IsVisualAncestorOf(hit));
    }

    /// <summary>The first match on screen, without looking into anything hidden: that is not what the user was shown.</summary>
    private static Control? FindShown(Visual root, Func<Control, bool> match)
    {
        foreach (var child in root.GetVisualChildren())
        {
            if (!child.IsVisible)
                continue;
            if (child is Control control && match(control))
                return control;
            if (FindShown(child, match) is { } found)
                return found;
        }
        return null;
    }

    private int CountVisuals() => _view.GetVisualDescendants().Count();

    private bool SheetReady(string name)
    {
        var sheet = _view.FindControl<StrataBottomSheet>(name);
        return sheet is { IsOpen: true, IsPresented: true, IsMeasureValid: true, IsArrangeValid: true }
            && sheet.GetVisualDescendants().OfType<Border>().Any(border =>
                border.Name == "PART_Sheet" && border.Bounds.Height > 0);
    }

    private async Task WaitAsync(Func<bool> predicate, string failure, int timeoutMs = DefaultTimeoutMs)
    {
        var deadline = Now + timeoutMs;
        while (!predicate())
        {
            if (Now > deadline)
                throw new TimeoutException(failure);
            if (_shell.Chat.TranscriptErrorText is { Length: > 0 } error)
                throw new InvalidOperationException(error);
            await Task.Delay(16);
        }
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Pointer.Type != PointerType.Touch)
        {
            if (_measurement is { Complete: false, StartMs: 0 })
                Fail("The benchmark requires actual host touch input, not a command or mouse click.");
            return;
        }
        // A host with a clock reports every touch itself, with the time it happened. This route may hear of it first.
        if (!_hostTimesInput)
            ObserveHostTouch(e.GetPosition(_root).X, e.GetPosition(_root).Y, pressed: true);
    }

    /// <summary>
    /// Native EditText/DOM editors receive input outside Avalonia's routed pointer events. A host that knows when
    /// the finger landed, on the clock it was given, passes it: a busy UI thread hears about a tap late.
    /// </summary>
    internal void ObserveHostTouch(double x, double y, bool pressed, double? hostTimeMs = null)
    {
        var arrived = Now;
        var happened = hostTimeMs is { } time ? Math.Min(arrived, time - _hostClockOffset) : arrived;
        if (!pressed)
        {
            if (_measurement is { Complete: false, StartMs: > 0 })
                _releasedMs = Now;
            return;
        }
        if (_measurement is not { Complete: false } measurement || _target is not { } target || _scenario == "type-plain")
            return;
        if (measurement.StartMs > 0 && _secondTarget is not null && _releasedMs is not null)
        {
            measurement.SecondInputMs ??= happened - measurement.StartMs;
            measurement.SecondInputDelayMs ??= arrived - happened;
        }
        _releasedMs = null;
        if (measurement.StartMs > 0)
            return;
        var point = new Point(x, y);
        if (Math.Abs(point.X - target.X) > Math.Max(target.Width / 2, 30)
            || Math.Abs(point.Y - target.Y) > Math.Max(target.Height / 2, 30))
        {
            Fail("Input landed outside the verified target.");
            return;
        }
        Begin(measurement, happened, hostTimeMs is null ? null : arrived - happened);
    }

    /// <summary>The first real keystroke starts a typing measurement, as the first touch does everywhere else.</summary>
    internal void ObserveHostKey(double hostTimeMs)
    {
        var arrived = Now;
        if (_scenario == "type-plain" && _measurement is { Complete: false, StartMs: 0 } measurement)
        {
            var happened = Math.Min(arrived, hostTimeMs - _hostClockOffset);
            Begin(measurement, happened, arrived - happened);
        }
    }

    private void Begin(SmoothnessMeasurement measurement, double happened, double? delay)
    {
        measurement.StartMs = happened;
        measurement.InputDelayMs = delay;
        _lastMovementMs = happened;
        _layoutPasses = 0;
        var version = _version;
        _root.RequestAnimationFrame(_ => OnFrame(version));
    }

    private void OnLayoutUpdated(object? sender, EventArgs e) => _layoutPasses++;

    private void OnChatPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MobileChatViewModel.PromptText) && _scenario == "type-plain"
            && _measurement is { Complete: false, StartMs: > 0 } measurement)
            measurement.Typing.Add(new(Now, _shell.Chat.PromptText.Length));
    }

    internal void ObserveKeyboardRequest()
    {
        if (_measurement is { Complete: false, StartMs: > 0, SoftKeyboardExpected: true } measurement)
            measurement.InputToKeyboardRequestMs ??= Now - measurement.StartMs;
    }

    private void OnKeyboardReported(double target, double durationMs)
    {
        if (target > 0
            && _measurement is { Complete: false, StartMs: > 0, SoftKeyboardExpected: true } measurement)
        {
            measurement.InputToKeyboardReportedMs ??= Now - measurement.StartMs;
            measurement.KeyboardAnimationMs ??= durationMs;
        }
    }

    private bool ComposerFocused() =>
        _composer?.EditorContent is NativeComposerEditorHost native
            ? native.IsInputFocused
            : _composerInput is { } input && (input.IsFocused || input.Classes.Contains("native-input-focused"));

    private bool ComposerReady()
    {
        if (!ComposerFocused())
            return false;
        if (!_softKeyboardExpected)
            return true;
        return _shell.IsKeyboardOpen && _view.IsSmoothnessKeyboardSettled
            && _composer?.TranslatePoint(new Point(0, _composer.Bounds.Height), _root) is { } bottom
            && bottom.Y <= _root.ClientSize.Height - _view.SmoothnessKeyboardInset + 1;
    }

    private void OnScrollGesture(object? sender, ScrollGestureEventArgs e)
    {
        if (_measurement is not { Complete: false, StartMs: > 0 } measurement || _scroll is null)
            return;
        measurement.GestureUpdates++;
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_hostTimesInput && _measurement is { Complete: false, StartMs: > 0 } && e.Pointer.Type == PointerType.Touch)
            _releasedMs = Now;
    }

    private void OnScrollEnded(object? sender, ScrollGestureEndedEventArgs e)
    {
        if (_measurement is { Complete: false, StartMs: > 0 } && _scroll is not null)
            _releasedMs = Now;
    }

    private TranscriptTurnView? TurnFromEnd(int distance) => _transcript.ItemCount < distance ? null
        : _transcript.ContainerFromIndex(_transcript.ItemCount - distance)?.GetVisualDescendants()
            .OfType<TranscriptTurnView>().FirstOrDefault();

    private bool TailIsLaidOut() => _chatShell.CurrentDistanceFromBottom < 1
        && TurnFromEnd(1) is { IsRealized: true, IsMeasureValid: true, IsArrangeValid: true, Bounds.Height: > 0 } tail
        && ReferenceEquals(tail.DataContext, _shell.Chat.Turns.LastOrDefault())
        && _chatShell.GetUnobscuredTranscriptBounds(tail, tail) is { } area
        && area.Intersects(new Rect(tail.Bounds.Size));

    // The last answer should make room for a send once, not overshoot and then drop back
    // down while the expanded composer collapses. Remove only the keyboard/safe-area motion.
    private double? HistoryBottom()
    {
        var distance = _shell.Chat.Turns.LastOrDefault()?.DisplayItems.LastOrDefault()?.Id == _historyItem ? 1 : 2;
        if (TurnFromEnd(distance) is not { IsRealized: true, DataContext: TranscriptTurnViewModel turn } host
            || turn.DisplayItems.LastOrDefault()?.Id != _historyItem)
            return null;
        return host.TranslatePoint(new Point(0, host.Bounds.Height), _root)?.Y + _shell.ComposerSafeAreaBottom.Bottom;
    }

    private Control? _sentBubble;

    private SmoothnessFrame SendFrame(SmoothnessMeasurement measurement, double now, Rect area)
    {
        // Relative to the reading edge, not Offset: a rolling page can shed thousands of DIPs
        // above the reader, and the composer moves with the keyboard. Neither is a visible jump.
        var error = _transcript.Bounds.Height - area.Bottom - _restingTail;
        double? bubbleBottom = null;
        if (TurnFromEnd(1) is { IsRealized: true, Child: ItemsControl items, DataContext: TranscriptTurnViewModel turn }
            && items.ContainerFromIndex(0) is { Bounds.Height: > 0, IsEffectivelyVisible: true,
                DataContext: UserTurnItemViewModel user } bubble && user.Text == _sendText
            && bubble.TranslatePoint(new Point(0, bubble.Bounds.Height), _transcript) is { } point && point.Y > area.Top)
        {
            if (_sentBubble is not null && !ReferenceEquals(_sentBubble, bubble))
                measurement.BubbleReplacements++;
            _sentBubble = bubble;
            bubbleBottom = point.Y - area.Bottom;
            if (user.Id == MobileSmoothnessFixture.SentUserId)
            {
                var elapsed = now - measurement.StartMs;
                measurement.InputToConfirmationMs ??= elapsed;
                if (turn.DisplayItems.LastOrDefault() is AssistantItemViewModel answer)
                {
                    if (answer.IsStreaming && answer.Text == MobileSmoothnessFixture.FinalReply(_sendText!))
                        measurement.InputToStreamMs ??= elapsed;
                    if (answer.IsFinalAnswer && !_shell.Chat.IsWorking && !_shell.IsKeyboardOpen
                        && answer.Text == MobileSmoothnessFixture.FinalReply(_sendText!)
                        && items.ContainerFromIndex(items.ItemCount - 1) is { Bounds.Height: > 0 } last
                        && ReferenceEquals(last.DataContext, answer) && TailIsLaidOut() && _root.IsArrangeValid)
                        measurement.InputToReplyMs ??= elapsed;
                }
            }
        }
        return new(now, _chatShell.VerticalOffset, 0, _view.SmoothnessKeyboardInset, error, bubbleBottom,
            _historyBottom - HistoryBottom());
    }

    private void OnFrame(int version)
    {
        if (_disposed || version != _version || _measurement is not { Complete: false } measurement)
            return;
        var now = Now;
        var switching = _switchTo is not null;
        if (_switchTo is { } id && _shell.Chat.ChatId == id)
        {
            if (!_shell.IsNavigationCoveringContent)
                measurement.InputToUncoveredMs ??= now - measurement.StartMs;
            if (!_shell.Chat.IsLoading && _shell.Chat.Turns.Count > 0)
            {
                measurement.InputToTranscriptMs ??= now - measurement.StartMs;
                if (measurement.InputToTailMs is null && TailIsLaidOut())
                    measurement.InputToTailMs = now - measurement.StartMs;
            }
        }
        if (_scenario.StartsWith("composer-", StringComparison.Ordinal) && ComposerFocused())
            measurement.InputToFocusMs ??= now - measurement.StartMs;
        if (_sendText is not null)
        {
            if (_chatShell.GetUnobscuredTranscriptBounds(_transcript, _transcript) is not { } area)
            {
                Fail("Lost the transcript during send.");
                return;
            }
            measurement.Frames.Add(SendFrame(measurement, now, area));
        }
        else
        {
            var (contentOffset, blank) = SampleScroll();
            var movement = Math.Abs(contentOffset - _previousContentOffset);
            if (movement > 0.2)
            {
                measurement.InputToScrollMs ??= now - measurement.StartMs;
                measurement.Travel += movement;
                _lastMovementMs = now;
            }
            _previousContentOffset = contentOffset;
            measurement.Frames.Add(new(now, _scroll?.Offset.Y ?? 0, blank,
                _scenario.StartsWith("composer-", StringComparison.Ordinal) ? _view.SmoothnessKeyboardInset : 0,
                ContentOffset: _scroll is null ? null : contentOffset));
        }
        if (_stallMs > 0 && measurement.InjectedStallMs == 0
            && measurement.GestureUpdates > 0 && measurement.Frames.Count >= 3)
        {
            measurement.InjectedStallMs = _stallMs;
            measurement.InjectedStallAtMs = Now;
            var until = Now + _stallMs;
            while (Now < until)
                Thread.SpinWait(64);
        }
        if ((measurement.InputToReadyMs is null || switching && measurement.InputToActionableMs is null)
            && _ready?.Invoke() == true && _root.IsMeasureValid && _root.IsArrangeValid)
        {
            if (measurement.InputToReadyMs is null)
            {
                measurement.InputToReadyMs = now - measurement.StartMs;
                measurement.AllocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - _allocated;
                measurement.LayoutPasses = _layoutPasses;
            }
            // A chat shown from a read made before its subscription can be acted on once the PC confirms it.
            if (switching && !_shell.Chat.IsConfirmingTranscript)
                measurement.InputToActionableMs ??= now - measurement.StartMs;
        }
        if (now - measurement.StartMs > ActionTimeoutMs || measurement.Frames.Count > ActionTimeoutMs / 5)
        {
            Fail("The measured action did not finish with valid frame/readiness evidence.");
            return;
        }
        var scroll = _scroll is not null;
        var settleFrom = switching ? measurement.InputToActionableMs
            : _sendText is not null ? measurement.InputToReplyMs : measurement.InputToReadyMs;
        if (measurement.InputFinishedMs > 0 && _releasedMs is not null && measurement.InputToReadyMs is not null
            && settleFrom is not null
            && now - Math.Max(measurement.InputFinishedMs,
                scroll ? _lastMovementMs : measurement.StartMs + settleFrom.Value) >= 450)
        {
            measurement.ActiveEndMs = scroll ? _lastMovementMs : now;
            measurement.EndMs = now;
            measurement.Gen2Collections = GC.CollectionCount(2) - _gen2;
            if (scroll && (measurement.Travel < 150 || measurement.GestureUpdates == 0))
                Fail("The gesture did not move enough real content (150 DIPs and a real scroll gesture required).");
            else
            {
                measurement.VisualsAfter = CountVisuals();
                measurement.Complete = true;
            }
            return;
        }
        _root.RequestAnimationFrame(_ => OnFrame(version));
    }

    private (double ContentOffset, double BlankFraction) SampleScroll()
    {
        if (_scroll is null || _scenario is "scroll-chats" or "scroll-models")
            return (_scroll?.Offset.Y ?? 0, 0);
        if (_chatShell.GetUnobscuredTranscriptBounds(_transcript, _scroll) is not { Height: > 0 } area)
            return (_previousContentOffset, 1);

        // Measure the previous frame's visible turn in viewport coordinates before handing
        // off to the most visible turn. Layout above it can change Offset without moving it.
        var position = _scrollAnchor is null ? 0 : _previousContentOffset;
        TranscriptTurnView? next = null;
        var nextY = 0d;
        var mostVisible = 0d;
        var blank = 0d;
        foreach (var turn in _turns)
        {
            if (turn.TranslatePoint(default, _scroll) is not { } point)
                continue;
            if (ReferenceEquals(turn, _scrollAnchor))
                position += _anchorY - point.Y;
            var visible = Math.Min(area.Bottom, point.Y + turn.Bounds.Height) - Math.Max(area.Top, point.Y);
            if (visible <= 0)
                continue;
            if (!turn.IsRealized || turn.Child is not { Bounds.Height: > 0 })
                blank += visible;
            else if (visible > mostVisible)
            {
                mostVisible = visible;
                next = turn;
                nextY = point.Y;
            }
        }
        if (next is null)
            return (_previousContentOffset, 1);
        _scrollAnchor = next;
        _anchorY = nextY;
        return (position, Math.Clamp(blank / area.Height, 0, 1));
    }

    private void Fail(string error)
    {
        if (_measurement is not { } measurement)
            return;
        var chatView = _view.FindControl<ChatDetailView>("ChatSurface");
        var chatShell = chatView?.FindControl<StrataChatShell>("ChatShell");
        measurement.Error = error + $" Chat={_shell.Chat.ChatId}; page={_shell.Page}; " +
            $"loading={_shell.Chat.IsLoading}; confirming={_shell.Chat.IsConfirmingTranscript}; " +
            $"drawer={_shell.IsDrawerPresented}/{_shell.IsDrawerMoving}; " +
            $"arrivalReady={chatView?.IsConversationInView}; tailGap={chatShell?.CurrentDistanceFromBottom}.";
        measurement.EndMs = Now;
        measurement.Complete = true;
    }

    private string SerializeState() => JsonSerializer.Serialize(new SmoothnessState
    {
        Target = _target,
        SecondTarget = _secondTarget,
        TextToType = _scenario == "type-plain" ? TextToType : null,
        ActionTimeoutMs = ActionTimeoutMs,
        Measurement = _measurement is { Complete: true } ? _measurement : _measurement is null ? null
            : new SmoothnessMeasurement
            {
                Scenario = _measurement.Scenario, StartMs = _measurement.StartMs,
                InputToReadyMs = _measurement.InputToReadyMs, InputToActionableMs = _measurement.InputToActionableMs,
                InputToScrollMs = _measurement.InputToScrollMs
            },
        LoadedTurns = _shell.Chat.Turns.Count,
        PreparationPresentations = _preparationPresentations,
        ViewWidth = _view.Bounds.Width, ViewHeight = _view.Bounds.Height,
        Scale = _root.RenderScaling, ClockMs = Now, NativeClockMs = _nativeClock()
    }, SmoothnessJsonContext.Default.SmoothnessState);

    public void Dispose()
    {
        _disposed = true;
        _version++;
        _view.RemoveHandler(InputElement.PointerPressedEvent, OnPressed);
        _view.RemoveHandler(InputElement.PointerReleasedEvent, OnReleased);
        _view.RemoveHandler(InputElement.ScrollGestureEvent, OnScrollGesture);
        _view.RemoveHandler(InputElement.ScrollGestureEndedEvent, OnScrollEnded);
        _view.SmoothnessKeyboardReported -= OnKeyboardReported;
        TranscriptTurnView.PresentationMeasured -= OnPresentationMeasured;
        _root.LayoutUpdated -= OnLayoutUpdated;
        _shell.Chat.PropertyChanged -= OnChatPropertyChanged;
    }
}
#endif
