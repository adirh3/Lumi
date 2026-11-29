using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Mobile.Behaviors;

namespace Lumi.Mobile.Views;

public partial class MobileSearchView : UserControl
{
    private bool _initialized;

    public MobileSearchView() : this(deferContent: OperatingSystem.IsBrowser()) { }

    internal MobileSearchView(bool deferContent)
    {
        if (!deferContent)
            InitializeContent();
    }

    internal void EnsureInitialized()
    {
        if (!_initialized)
            InitializeContent();
    }

    private void InitializeContent()
    {
        _initialized = true;
        AvaloniaXamlLoader.Load(this);
    }

    private void InitializeVisibleContent()
    {
        if (!_initialized && IsVisible)
            InitializeContent();
    }

    /// <summary>
    /// Focus the field the moment the page appears so the keyboard is already up. Opening a search
    /// screen and then making the user tap the field is a wasted step on a phone.
    /// </summary>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        if (IsVisible)
        {
            InitializeVisibleContent();
            QueueSearchFocus();
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == IsVisibleProperty && change.GetNewValue<bool>())
        {
            InitializeVisibleContent();
            QueueSearchFocus();
        }
    }

    private void QueueSearchFocus()
    {
        // IsVisible flips before the page has completed its layout/focus-scope transition. A direct
        // Focus() at that point reports success but is immediately displaced by the control that
        // opened the page, leaving Android with no focused field and therefore no keyboard.
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsEffectivelyVisible || this.FindControl<TextBox>("SearchField") is not { } field)
                return;

            if (NativeTextInputOverlay.TryFocus(field))
                return;

            field.Focus(NavigationMethod.Unspecified);
            field.CaretIndex = field.Text?.Length ?? 0;
        }, DispatcherPriority.Input);
    }
}
