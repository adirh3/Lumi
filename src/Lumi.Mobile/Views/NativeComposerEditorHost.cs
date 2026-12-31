using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Data;
using Avalonia.Platform;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
using StrataTheme.Controls;

namespace Lumi.Mobile.Views;

public sealed class NativeComposerEditorHost
    : NativeControlHost, IStrataComposerEditor
{
    internal const double MinimumEditorHeight = 48;
    internal const double MaximumEditorHeight = 176;

    public static readonly StyledProperty<string> TextProperty =
        AvaloniaProperty.Register<NativeComposerEditorHost, string>(
            nameof(Text),
            "",
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<string> PlaceholderProperty =
        AvaloniaProperty.Register<NativeComposerEditorHost, string>(
            nameof(Placeholder),
            "");

    public static readonly StyledProperty<bool> SendWithEnterProperty =
        AvaloniaProperty.Register<NativeComposerEditorHost, bool>(nameof(SendWithEnter));

    public static readonly StyledProperty<double> FontSizeProperty =
        TextElement.FontSizeProperty.AddOwner<NativeComposerEditorHost>();

    private INativeComposerEditorFactory? _factory;
    private double _contentHeight = MinimumEditorHeight;

    public NativeComposerEditorHost()
    {
        MinHeight = MinimumEditorHeight;
        MaxHeight = MaximumEditorHeight;
        Height = MinimumEditorHeight;
        Transitions =
        [
            new DoubleTransition
            {
                Property = HeightProperty,
                Duration = TimeSpan.FromMilliseconds(220),
                Easing = new CubicEaseOut()
            }
        ];
    }

    static NativeComposerEditorHost()
    {
        TextProperty.Changed.AddClassHandler<NativeComposerEditorHost>(
            (host, change) => host.Factory.ApplyText(
                host,
                change.GetNewValue<string>() ?? ""));
        PlaceholderProperty.Changed.AddClassHandler<NativeComposerEditorHost>(
            (host, change) => host.Factory.ApplyPlaceholder(
                host,
                change.GetNewValue<string>() ?? ""));
    }

    public string Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public string Placeholder
    {
        get => GetValue(PlaceholderProperty);
        set => SetValue(PlaceholderProperty, value);
    }

    public bool SendWithEnter
    {
        get => GetValue(SendWithEnterProperty);
        set => SetValue(SendWithEnterProperty, value);
    }

    public double FontSize
    {
        get => GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    internal double RenderScaling => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
    internal float FontSizeInPixels => (float)(FontSize * RenderScaling);

    internal bool IsInputFocused { get; private set; }
    internal event Action<bool>? InputFocusChanged;
    internal event Action? InputSelectionChanged;
    internal event Func<bool>? EnterRequested;
    internal Func<MobileChatViewModel.AttachmentTarget?>? ImagePasteTarget { get; set; }

    internal bool CanCompletePrompt => IsInputFocused && Factory.CanCompletePrompt(this);

    internal bool PromptCompletionFits => IsInputFocused && Factory.PromptCompletionFits(this);

    internal void ShowPromptCompletion(string? suffix) => Factory.ShowPromptCompletion(this, suffix);

    internal void NotifyInputSelectionChanged() => InputSelectionChanged?.Invoke();

    internal bool RequestEnterFromNative() => SendWithEnter && EnterRequested?.Invoke() == true;

    internal void SetInputFocusFromNative(bool focused)
    {
        IsInputFocused = focused;
        InputFocusChanged?.Invoke(focused);
    }

    internal INativeComposerEditorFactory Factory =>
        _factory ?? MobilePlatformServices.NativeComposerEditorFactory;

    internal void SetTextFromNative(string value) =>
        SetCurrentValue(TextProperty, value);

    internal void SetContentHeightFromNative(double height)
    {
        if (!double.IsFinite(height))
            throw new ArgumentOutOfRangeException(nameof(height));
        var bounded = Math.Clamp(Math.Ceiling(height), MinimumEditorHeight, MaximumEditorHeight);
        if (Math.Abs(_contentHeight - bounded) < 1)
            return;
        _contentHeight = bounded;
        Height = bounded;
    }

    internal void CollapseAfterSend()
    {
        // The platform reports the empty editor on a later layout. Commit its single
        // line now, without a second height animation racing the keyboard dismissal.
        var transitions = Transitions;
        Transitions = null;
        SetContentHeightFromNative(MinimumEditorHeight);
        Transitions = transitions;
    }

    public int CaretIndex => Factory.GetCaretIndex(this);

    public void FocusAt(int caretIndex) => Factory.FocusAt(this, caretIndex);

    public void FocusSelect(int start, int length) => Factory.FocusSelect(this, start, length);

    public void FocusAtEnd() => Factory.FocusAtEnd(this);

    internal void Blur() => Factory.Blur(this);

    protected override IPlatformHandle CreateNativeControlCore(
        IPlatformHandle parent)
    {
        _factory = MobilePlatformServices.NativeComposerEditorFactory;
        return _factory.Create(this, parent);
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        _factory?.Destroy(this, control);
        _factory = null;
        base.DestroyNativeControlCore(control);
    }
}
