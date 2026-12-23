using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Lumi.Mobile.Behaviors;
using Lumi.Mobile.ViewModels;
using System.ComponentModel;

namespace Lumi.Mobile.Views;

public partial class ConnectView : UserControl
{
    private ConnectViewModel? _viewModel;
    private bool _isAttached;
    private MobileEntrance? _stepEntrance;
    private bool _initialized;

    public ConnectView() : this(deferContent: OperatingSystem.IsBrowser()) { }

    internal ConnectView(bool deferContent)
    {
        if (!deferContent)
            InitializeContent();
        DataContextChanged += OnDataContextChanged;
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

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        if (!_initialized && IsEffectivelyVisible)
            InitializeContent();
        AttachViewModel();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isAttached = false;
        if (_viewModel is not null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel = null;
        _stepEntrance?.Dispose();
        _stepEntrance = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_isAttached)
            AttachViewModel();
    }

    private void AttachViewModel()
    {
        if (_viewModel is not null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;

        _viewModel = DataContext as ConnectViewModel;
        if (_viewModel is null)
            return;

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        FocusPairingCodeIfNeeded();
        RevealErrorIfNeeded();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConnectViewModel.Step))
        {
            _stepEntrance?.Dispose();
            _stepEntrance = null;
            if (this.FindControl<StackPanel>(_viewModel?.IsCodeStep == true ? "PairingStep" : "FindStep")
                is { } step)
            {
                _stepEntrance = new MobileEntrance(step, offsetY: 0);
                _stepEntrance.Play();
            }
        }

        if (e.PropertyName is nameof(ConnectViewModel.Step) or nameof(ConnectViewModel.CanRequestApproval))
            FocusPairingCodeIfNeeded();

        if (e.PropertyName is nameof(ConnectViewModel.ErrorText) or nameof(ConnectViewModel.Step))
            RevealErrorIfNeeded();
    }

    private void OnSetupViewportSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        // The keyboard brings the field into view, but not the button just below it.
        if (e.NewSize.Height < e.PreviousSize.Height && _viewModel is { IsCodeStep: true, CanRequestApproval: false }
            && this.FindControl<Border>("PairingPanel") is { } panel && panel.Bounds.Height <= e.NewSize.Height)
            panel.BringIntoView();
    }

    private void RevealErrorIfNeeded()
    {
        if (_viewModel is { ErrorText.Length: > 0 } model)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_isAttached && ReferenceEquals(_viewModel, model)
                    && !string.IsNullOrEmpty(model.ErrorText))
                {
                    // The error sits immediately above the retry action; keep both above the IME.
                    var target = !model.IsCodeStep ? "ManualConnectButton"
                        : model.CanRequestApproval ? "RequestPairingButton" : "PairButton";
                    this.FindControl<Button>(target)?.BringIntoView();
                }
            }, DispatcherPriority.Background);
        }
    }

    private void FocusPairingCodeIfNeeded()
    {
        if (_viewModel?.IsCodeStep != true || _viewModel.CanRequestApproval)
            return;

        Dispatcher.UIThread.Post(
            () =>
            {
                if (_viewModel is { IsCodeStep: true, CanRequestApproval: false }
                    && this.FindControl<TextBox>("PairingCodeBox") is { } textBox)
                {
                    if (NativeTextInputOverlay.TryFocus(textBox))
                        return;

                    textBox.Focus();
                    textBox.CaretIndex = textBox.Text?.Length ?? 0;
                }
            },
            DispatcherPriority.Input);
    }

    private void OnPairingCodeKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _viewModel?.CanSubmitCode != true)
            return;

        e.Handled = true;
        _viewModel.SubmitCodeCommand.Execute(null);
    }

    private void OnManualAddressKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter
            || string.IsNullOrWhiteSpace(_viewModel?.ManualAddress)
            || _viewModel.ConnectManuallyCommand.CanExecute(null) != true)
        {
            return;
        }

        e.Handled = true;
        _viewModel.ConnectManuallyCommand.Execute(null);
    }
}
