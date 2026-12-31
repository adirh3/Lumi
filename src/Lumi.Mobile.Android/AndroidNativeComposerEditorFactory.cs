using System.Runtime.CompilerServices;
using Android.App;
using Android.Content;
using Android.Graphics;
using Android.Runtime;
using Android.Text;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using Avalonia;
using Avalonia.Android;
using Avalonia.Platform;
using Avalonia.Styling;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using Lumi.Mobile.Views;
using ClipboardManager = Android.Content.ClipboardManager;
using TopLevel = Avalonia.Controls.TopLevel;

namespace Lumi.Mobile.Android;

internal sealed class AndroidNativeComposerEditorFactory(Activity activity)
    : INativeComposerEditorFactory
{
    private readonly Activity _activity = activity;
    private readonly ConditionalWeakTable<NativeComposerEditorHost, EditorState> _states = new();
    private EditText? _focusedEditor;

    public bool IsAvailable => true;

#if LUMI_MOBILE_SMOOTHNESS
    internal bool CanReceiveSmoothnessTouch(NativeComposerEditorHost host, Avalonia.Point point)
    {
        if (!_states.TryGetValue(host, out var state) || state.IsDestroyed
            || !host.IsEffectivelyVisible || !state.Editor.IsShown
            || !state.Editor.Enabled || !state.Editor.Clickable || state.Editor.Alpha <= 0)
            return false;
        using var visible = new global::Android.Graphics.Rect();
        var scale = host.RenderScaling;
        return state.Editor.GetGlobalVisibleRect(visible)
            && visible.Contains((int)Math.Round(point.X * scale), (int)Math.Round(point.Y * scale));
    }
#endif

    public IPlatformHandle Create(
        NativeComposerEditorHost host,
        IPlatformHandle parent)
    {
        var context = (parent as AndroidViewControlHandle)?.View.Context
                      ?? _activity;
        var editor = new ComposerEditText(context)
        {
            Gravity = GravityFlags.Start | GravityFlags.CenterVertical,
            InputType = InputTypes.ClassText
                        | InputTypes.TextFlagMultiLine
                        | InputTypes.TextFlagAutoCorrect
                        | InputTypes.TextFlagCapSentences,
            ImeOptions = SendKeyOptions(host.SendWithEnter),
            Clickable = true,
            LongClickable = true,
            Focusable = true,
            FocusableInTouchMode = true,
            DefaultFocusHighlightEnabled = false,
            Alpha = host.IsVisible ? 1f : 0f,
            VerticalScrollBarEnabled = true,
            Hint = host.Placeholder,
            Text = host.Text
        };
        editor.SetBackgroundColor(Color.Transparent);
        AndroidAppTypeface.Apply(editor);
        editor.SetSingleLine(false);
        editor.SetHorizontallyScrolling(false);
        editor.SetMinLines(1);
        editor.SetMaxLines(8);
        editor.SetSelection(editor.Text?.Length ?? 0);
        editor.SelectionChanged = host.NotifyInputSelectionChanged;
        editor.ImagePasteTarget = host.ImagePasteTarget;

        var state = new EditorState(
            editor,
            TopLevel.GetTopLevel(host),
            FindAvaloniaView((parent as AndroidViewControlHandle)?.View)
            ?? FindAvaloniaViewDescendant(_activity.Window?.DecorView));
        state.TextChangedHandler = (_, _) =>
        {
            if (!state.ApplyingModel)
                host.SetTextFromNative(editor.Text ?? "");
            QueueHeightUpdate(host, state);
        };
        state.KeyHandler = (_, args) =>
        {
            // Android's managed key listener starts with Handled=true.
            args.Handled = false;
            var key = args.Event;
            if (!host.SendWithEnter || key is null
                || args.KeyCode is not (Keycode.Enter or Keycode.NumpadEnter)
                || key.IsShiftPressed || key.IsCtrlPressed || key.IsAltPressed || key.IsMetaPressed
                || IsComposing(editor))
                return;

            args.Handled = key.Action switch
            {
                KeyEventActions.Down when key.RepeatCount == 0 => host.RequestEnterFromNative(),
                KeyEventActions.Down or KeyEventActions.Up => true,
                _ => false
            };
        };
        state.EditorActionHandler = (_, args) =>
        {
            var key = args.Event;
            args.Handled = host.SendWithEnter && args.ActionId == ImeAction.Send
                && (key is null || key.Action == KeyEventActions.Down
                    && !key.IsShiftPressed && !IsComposing(editor))
                && host.RequestEnterFromNative();
        };
        state.LayoutChangedHandler = (_, _) =>
        {
            QueueHeightUpdate(host, state);
            if (editor.HasCompletion)
                host.NotifyInputSelectionChanged();
        };
        state.TouchHandler = (_, args) =>
        {
            // This listener only protects focus; consuming the event bypasses EditText selection.
            args.Handled = false;
            if (args.Event?.ActionMasked == MotionEventActions.Down)
            {
                var focusVersion = ++state.FocusVersion;
                state.HoldAvaloniaFocus();
                state.DeferFocusNotification = true;
                try
                {
                    editor.RequestFocus();
                    // Request before revealing the toolbar; its first style/binding pass is synchronous.
                    if (!TryShowKeyboard(host, state, focusVersion))
                        editor.Post(() => TryShowKeyboard(host, state, focusVersion));
                }
                finally
                {
                    state.DeferFocusNotification = false;
                    host.SetInputFocusFromNative(editor.HasFocus);
                }
            }
            else if (args.Event?.ActionMasked == MotionEventActions.Up)
            {
                var focusVersion = state.FocusVersion;
                editor.Post(() =>
                {
                    if (state.IsDestroyed
                        || focusVersion != state.FocusVersion
                        || !host.IsInputFocused
                        || !host.IsVisible
                        || editor.Visibility != ViewStates.Visible
                        || editor.HasFocus)
                        return;

                    state.HoldAvaloniaFocus();
                    editor.RequestFocus();
                    TryShowKeyboard(host, state, focusVersion);
                });
            }
        };
        state.FocusChangedHandler = (_, args) =>
        {
            if (args.HasFocus)
            {
                _focusedEditor = editor;
                state.HoldAvaloniaFocus();
            }
            else
            {
                if (ReferenceEquals(_focusedEditor, editor))
                    _focusedEditor = null;
                state.ReleaseAvaloniaFocus();
            }
            if (!state.DeferFocusNotification)
                host.SetInputFocusFromNative(args.HasFocus);
        };
        state.ThemeChangedHandler = (_, _) =>
        {
            if (!state.IsDestroyed)
                ApplyTheme(host, editor);
        };
        state.ScalingChangedHandler = (_, _) => ApplyEditorSize(host, state);
        state.HostPropertyChangedHandler = (_, args) =>
        {
            if (state.IsDestroyed)
                return;
            if (args.Property == NativeComposerEditorHost.FontSizeProperty)
            {
                ApplyEditorSize(host, state);
                return;
            }
            if (args.Property == NativeComposerEditorHost.SendWithEnterProperty)
            {
                editor.ImeOptions = SendKeyOptions(host.SendWithEnter);
                if (editor.HasFocus)
                    editor.Context?.GetSystemService(Context.InputMethodService)
                        ?.JavaCast<InputMethodManager>()?.RestartInput(editor);
                return;
            }
            if (args.Property != NativeComposerEditorHost.IsVisibleProperty)
                return;
            // The platform host applies visibility during layout; hide its old surface immediately.
            editor.Alpha = host.IsVisible ? 1f : 0f;
            if (!host.IsVisible)
                Blur(host);
        };
        editor.TextChanged += state.TextChangedHandler;
        editor.KeyPress += state.KeyHandler;
        editor.EditorAction += state.EditorActionHandler;
        editor.LayoutChange += state.LayoutChangedHandler;
        editor.Touch += state.TouchHandler;
        editor.FocusChange += state.FocusChangedHandler;
        host.ActualThemeVariantChanged += state.ThemeChangedHandler;
        host.PropertyChanged += state.HostPropertyChangedHandler;
        if (state.TopLevel is { } topLevel)
            topLevel.ScalingChanged += state.ScalingChangedHandler;
        _states.Add(host, state);
        ApplyTheme(host, editor);
        ApplyEditorSize(host, state);
        return new AndroidViewControlHandle(editor);
    }

    private static ImeAction SendKeyOptions(bool sendWithEnter) =>
        (sendWithEnter ? ImeAction.Send : ImeAction.None | (ImeAction)ImeFlags.NoEnterAction)
        | (ImeAction)ImeFlags.NoExtractUi
        | (ImeAction)ImeFlags.NoFullscreen;

    private static bool IsComposing(EditText editor) =>
        editor.EditableText is { } text && BaseInputConnection.GetComposingSpanStart(text) >= 0;

    private static bool TryShowKeyboard(NativeComposerEditorHost host, EditorState state, int focusVersion)
    {
        if (state.IsDestroyed || focusVersion != state.FocusVersion || !host.IsVisible
            || state.Editor.Visibility != ViewStates.Visible || !state.Editor.HasFocus
            || !state.Editor.HasWindowFocus)
            return false;
        var manager = state.Editor.Context?.GetSystemService(Context.InputMethodService)
            ?.JavaCast<InputMethodManager>();
        if (manager is null)
        {
            global::Android.Util.Log.Warn("LumiIme", "The input method service is unavailable.");
            return false;
        }
#if LUMI_MOBILE_SMOOTHNESS
        MainActivity.Current?.ObserveSmoothnessKeyboardRequest();
#endif
        return manager.ShowSoftInput(state.Editor, ShowFlags.Implicit);
    }

    private static void QueueHeightUpdate(NativeComposerEditorHost host, EditorState state)
    {
        if (state.IsDestroyed || state.HeightUpdateQueued)
            return;

        state.HeightUpdateQueued = true;
        state.Editor.Post(() =>
        {
            state.HeightUpdateQueued = false;
            if (state.IsDestroyed || state.Editor.Layout is not { } layout || state.Editor.Width <= 0)
                return;

            var height = layout.Height + state.Editor.CompoundPaddingTop + state.Editor.CompoundPaddingBottom;
            host.SetContentHeightFromNative(height / host.RenderScaling);
        });
    }

    public void Destroy(
        NativeComposerEditorHost host,
        IPlatformHandle control)
    {
        if (!_states.TryGetValue(host, out var state))
            return;

        state.IsDestroyed = true;
        // Android can dispose the native peer before Avalonia's deferred destruction callback.
        if (state.Editor.PeerReference.IsValid)
        {
            state.Editor.SelectionChanged = null;
            state.Editor.ImagePasteTarget = null;
            state.Editor.TextChanged -= state.TextChangedHandler;
            state.Editor.KeyPress -= state.KeyHandler;
            state.Editor.EditorAction -= state.EditorActionHandler;
            state.Editor.LayoutChange -= state.LayoutChangedHandler;
            state.Editor.Touch -= state.TouchHandler;
            state.Editor.FocusChange -= state.FocusChangedHandler;
        }
        if (state.ThemeChangedHandler is not null)
            host.ActualThemeVariantChanged -= state.ThemeChangedHandler;
        if (state.TopLevel is { } topLevel)
            topLevel.ScalingChanged -= state.ScalingChangedHandler;
        if (state.HostPropertyChangedHandler is not null)
            host.PropertyChanged -= state.HostPropertyChangedHandler;
        if (ReferenceEquals(_focusedEditor, state.Editor))
            _focusedEditor = null;
        state.ReleaseAvaloniaFocus();
        host.SetInputFocusFromNative(false);
        _states.Remove(host);
    }

    public bool TryDispatchKeyEvent(KeyEvent? keyEvent)
    {
        var editor = _focusedEditor;
        return keyEvent is not null
               && editor is not null && editor.PeerReference.IsValid
               && editor is { HasFocus: true, Visibility: ViewStates.Visible }
               && editor.DispatchKeyEvent(keyEvent);
    }

    public void ApplyText(NativeComposerEditorHost host, string text)
    {
        if (!_states.TryGetValue(host, out var state)
            || state.IsDestroyed
            || string.Equals(state.Editor.Text, text, StringComparison.Ordinal))
        {
            return;
        }

        state.ApplyingModel = true;
        try
        {
            state.Editor.Text = text;
            state.Editor.SetSelection(state.Editor.Text?.Length ?? 0);
        }
        finally
        {
            state.ApplyingModel = false;
        }
        QueueHeightUpdate(host, state);
    }

    public void ApplyPlaceholder(
        NativeComposerEditorHost host,
        string placeholder)
    {
        if (_states.TryGetValue(host, out var state) && !state.IsDestroyed)
            state.Editor.Hint = placeholder;
    }

    public void Blur(NativeComposerEditorHost host)
    {
        if (!_states.TryGetValue(host, out var state) || state.IsDestroyed)
        {
            host.SetInputFocusFromNative(false);
            return;
        }

        state.FocusVersion++;
        var hadFocus = host.IsInputFocused || state.Editor.HasFocus;
        host.SetInputFocusFromNative(false);
        if (!hadFocus)
            return;

        if (_activity.Window?.DecorView is ViewGroup decor)
        {
            // A neutral focus target avoids reactivating either the editor or Avalonia's input surface.
            var focusability = decor.DescendantFocusability;
            decor.DescendantFocusability = DescendantFocusability.BeforeDescendants;
            decor.FocusableInTouchMode = true;
            decor.DefaultFocusHighlightEnabled = false;
            decor.RequestFocus();
            decor.DescendantFocusability = focusability;
        }
        state.ReleaseAvaloniaFocus();
        state.Editor.ClearFocus();
        if (ReferenceEquals(_focusedEditor, state.Editor))
            _focusedEditor = null;
        state.Editor.Context?.GetSystemService(Context.InputMethodService)
            ?.JavaCast<InputMethodManager>()
            ?.HideSoftInputFromWindow(state.Editor.WindowToken, HideSoftInputFlags.None);
    }

    public int GetCaretIndex(NativeComposerEditorHost host)
    {
        if (!_states.TryGetValue(host, out var state))
            return host.Text.Length;
        if (state.IsDestroyed)
            return host.Text.Length;

        return Math.Clamp(state.Editor.SelectionStart, 0, state.Editor.Text?.Length ?? 0);
    }

    public bool CanCompletePrompt(NativeComposerEditorHost host) =>
        _states.TryGetValue(host, out var state) && !state.IsDestroyed
        && state.Editor.IsInsertionAtEnd && !IsComposing(state.Editor);

    public bool PromptCompletionFits(NativeComposerEditorHost host) =>
        _states.TryGetValue(host, out var state) && !state.IsDestroyed && state.Editor.CompletionPlacement() is not null;

    public void ShowPromptCompletion(NativeComposerEditorHost host, string? suffix)
    {
        if (_states.TryGetValue(host, out var state) && !state.IsDestroyed)
            state.Editor.ShowCompletion(suffix);
    }

    public void FocusAt(NativeComposerEditorHost host, int caretIndex) =>
        FocusSelect(host, caretIndex, 0);

    /// <summary>Focuses the editor with <paramref name="length"/> characters from <paramref name="start"/> selected.</summary>
    public void FocusSelect(NativeComposerEditorHost host, int start, int length)
    {
        if (!_states.TryGetValue(host, out var state) || state.IsDestroyed)
            return;

        var focusVersion = ++state.FocusVersion;
        state.Editor.Post(() =>
        {
            if (state.IsDestroyed || focusVersion != state.FocusVersion || !host.IsVisible)
                return;

            var textLength = state.Editor.Text?.Length ?? 0;
            var from = Math.Clamp(start, 0, textLength);
            var to = Math.Clamp(start + Math.Max(0, length), from, textLength);
            host.SetInputFocusFromNative(true);
            state.Editor.RequestFocus();
            state.Editor.SetSelection(from, to);
            TryShowKeyboard(host, state, focusVersion);
        });
    }

    public void FocusAtEnd(NativeComposerEditorHost host)
    {
        FocusAt(host, host.Text.Length);
    }

    private static void ApplyTheme(
        NativeComposerEditorHost host,
        EditText editor)
    {
        var dark = host.ActualThemeVariant == ThemeVariant.Dark;
        editor.SetTextColor(dark
            ? Color.Rgb(242, 242, 247)
            : Color.Rgb(24, 24, 28));
        editor.SetHintTextColor(dark
            ? Color.Rgb(151, 151, 164)
            : Color.Rgb(126, 126, 142));
    }

    private static void ApplyEditorSize(NativeComposerEditorHost host, EditorState state)
    {
        if (state.IsDestroyed)
            return;

        // The shared body size already includes Android's font scaling. Use the host
        // display's scale, not EditText's context metrics, which can differ on DeX.
        var scale = host.RenderScaling;
        state.Editor.SetTextSize(global::Android.Util.ComplexUnitType.Px, host.FontSizeInPixels);
        var horizontal = (int)Math.Round(12 * scale);
        var vertical = (int)Math.Round(10 * scale);
        state.Editor.SetPadding(horizontal, vertical, horizontal, vertical);
        QueueHeightUpdate(host, state);
    }

    private static AvaloniaView? FindAvaloniaView(View? view)
    {
        while (view is not null)
        {
            if (view is AvaloniaView avaloniaView)
                return avaloniaView;
            view = view.Parent as View;
        }

        return null;
    }

    private static AvaloniaView? FindAvaloniaViewDescendant(View? view)
    {
        if (view is AvaloniaView avaloniaView)
            return avaloniaView;
        if (view is not ViewGroup group)
            return null;

        for (var index = 0; index < group.ChildCount; index++)
        {
            if (FindAvaloniaViewDescendant(group.GetChildAt(index)) is { } child)
                return child;
        }

        return null;
    }

    private sealed class ComposerEditText(Context context) : EditText(context)
    {
        private string? _completion;
        public bool HasCompletion => _completion is not null;
        public Action? SelectionChanged { get; set; }
        public Func<MobileChatViewModel.AttachmentTarget?>? ImagePasteTarget { get; set; }
        public bool IsInsertionAtEnd => Text is { } text
            && SelectionStart == text.Length && SelectionEnd == text.Length;

        public void ShowCompletion(string? suffix)
        {
            if (string.Equals(_completion, suffix, StringComparison.Ordinal))
                return;
            _completion = suffix;
            Invalidate();
        }

        protected override void OnSelectionChanged(int selStart, int selEnd)
        {
            base.OnSelectionChanged(selStart, selEnd);
            SelectionChanged?.Invoke();
        }

        protected override void OnDraw(Canvas canvas)
        {
            base.OnDraw(canvas);
            if (_completion is not { } suffix || CompletionPlacement() is not { } placement)
                return;

            using var paint = new TextPaint(Paint) { Color = new Color(CurrentHintTextColor) };
            var visible = TextUtils.Ellipsize(suffix, paint, placement.Width, TextUtils.TruncateAt.End);
            if (string.IsNullOrEmpty(visible))
                return;

            paint.TextAlign = placement.Rtl ? global::Android.Graphics.Paint.Align.Right : global::Android.Graphics.Paint.Align.Left;
            canvas.DrawText(visible, placement.X, placement.Baseline, paint);
        }

        public (float X, float Baseline, float Width, bool Rtl)? CompletionPlacement()
        {
            if (!HasFocus || !IsInsertionAtEnd || !HasCompletion
                || Text is not { } text || Layout is not { LineCount: > 0 } layout || IsComposing(this))
                return null;

            var line = layout.GetLineForOffset(text.Length);
            var rtl = layout.GetParagraphDirection(line) < 0;
            var caret = CompoundPaddingLeft + layout.GetPrimaryHorizontal(text.Length);
            var gap = Resources?.DisplayMetrics?.Density ?? 1;
            var available = (rtl ? caret - ScrollX - CompoundPaddingLeft
                : ScrollX + Width - CompoundPaddingRight - caret) - gap;
            if (available < TextSize)
                return null;

            var baseline = Baseline + layout.GetLineBaseline(line) - layout.GetLineBaseline(0);
            return (caret + (rtl ? -gap : gap), baseline, available, rtl);
        }

        public override bool OnTextContextMenuItem(int id)
        {
            if (id == global::Android.Resource.Id.Paste && HasFocus
                && Context?.GetSystemService(Context.ClipboardService)?.JavaCast<ClipboardManager>()?.PrimaryClip is { } clip
                && TryPasteImages(clip))
                return true;
            return base.OnTextContextMenuItem(id);
        }

        private bool TryPasteImages(ClipData clip)
        {
            if (clip.Description?.HasMimeType("image/*") != true || Context is not { } context
                || ImagePasteTarget?.Invoke() is not { } target)
                return false;
            var uris = Enumerable.Range(0, clip.ItemCount)
                .Select(i => clip.GetItemAt(i)?.Uri).OfType<global::Android.Net.Uri>().ToArray();
            if (uris.Length == 0)
                return false;
            _ = AndroidShareIntent.PasteImagesAsync(target, context, uris, clip.Description);
            return true;
        }

        public override IInputConnection? OnCreateInputConnection(EditorInfo? outAttrs)
        {
            var connection = base.OnCreateInputConnection(outAttrs);
            if (outAttrs is not null)
                outAttrs.ContentMimeTypes = ["image/*"];
            // TextView adds NoEnterAction for multiline inputs, even when the IME action is Send.
            if (outAttrs is not null && (ImeOptions & ImeAction.ImeMaskAction) == ImeAction.Send)
                outAttrs.ImeOptions &= ~ImeFlags.NoEnterAction;
            return connection is null ? null : new CompletionInputConnection(connection, this);
        }

        private sealed class CompletionInputConnection(IInputConnection connection, ComposerEditText editor)
            : InputConnectionWrapper(connection, false)
        {
            public override bool CommitContent(InputContentInfo? content, InputContentFlags flags, global::Android.OS.Bundle? opts)
            {
                if (content?.Description?.HasMimeType("image/*") != true || content.ContentUri is not { } uri)
                    return base.CommitContent(content, flags, opts);
                if (!editor.HasFocus || editor.Context is not { } context || editor.ImagePasteTarget?.Invoke() is not { } target)
                    return false;

                _ = AndroidShareIntent.PasteImagesAsync(target, context, [uri], content.Description,
                    flags.HasFlag(InputContentFlags.GrantReadUriPermission) ? content : null);
                return true;
            }

            public override bool FinishComposingText() => RefreshAfter(base.FinishComposingText());

            public override bool CommitText(Java.Lang.ICharSequence? text, int newCursorPosition) =>
                RefreshAfter(base.CommitText(text, newCursorPosition));

            private bool RefreshAfter(bool handled)
            {
                if (handled)
                    editor.Post(() => editor.SelectionChanged?.Invoke());
                return handled;
            }
        }
    }

    private sealed class EditorState(
        ComposerEditText editor,
        TopLevel? topLevel,
        AvaloniaView? avaloniaView)
    {
        private bool _holdingAvaloniaFocus;
        private bool _avaloniaFocusable;
        private bool _avaloniaFocusableInTouchMode;
        private bool _isDestroyed;

        public ComposerEditText Editor { get; } = editor;
        public TopLevel? TopLevel { get; } = topLevel;
        public bool IsDestroyed
        {
            get => _isDestroyed || !Editor.PeerReference.IsValid;
            set => _isDestroyed = value;
        }
        public bool ApplyingModel { get; set; }
        public bool HeightUpdateQueued { get; set; }
        public bool DeferFocusNotification { get; set; }
        public int FocusVersion { get; set; }
        public EventHandler<global::Android.Text.TextChangedEventArgs>? TextChangedHandler { get; set; }
        public EventHandler<View.KeyEventArgs>? KeyHandler { get; set; }
        public EventHandler<TextView.EditorActionEventArgs>? EditorActionHandler { get; set; }
        public EventHandler<View.LayoutChangeEventArgs>? LayoutChangedHandler { get; set; }
        public EventHandler<View.TouchEventArgs>? TouchHandler { get; set; }
        public EventHandler<View.FocusChangeEventArgs>? FocusChangedHandler { get; set; }
        public EventHandler<AvaloniaPropertyChangedEventArgs>? HostPropertyChangedHandler { get; set; }
        public EventHandler? ScalingChangedHandler { get; set; }
        public EventHandler? ThemeChangedHandler { get; set; }

        public void HoldAvaloniaFocus()
        {
            if (_holdingAvaloniaFocus || avaloniaView is null || !avaloniaView.PeerReference.IsValid)
                return;

            _avaloniaFocusable = avaloniaView.Focusable;
            _avaloniaFocusableInTouchMode = avaloniaView.FocusableInTouchMode;
            // AvaloniaView otherwise reclaims focus after dispatch and closes Android's selection UI.
            avaloniaView.Focusable = false;
            avaloniaView.FocusableInTouchMode = false;
            _holdingAvaloniaFocus = true;
        }

        public void ReleaseAvaloniaFocus()
        {
            if (!_holdingAvaloniaFocus || avaloniaView is null)
                return;

            _holdingAvaloniaFocus = false;
            if (avaloniaView.PeerReference.IsValid)
            {
                avaloniaView.Focusable = _avaloniaFocusable;
                avaloniaView.FocusableInTouchMode = _avaloniaFocusableInTouchMode;
            }
        }

    }
}
