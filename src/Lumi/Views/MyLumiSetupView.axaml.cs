using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Localization;
using Lumi.UI;
using Lumi.Views.Management;
using StrataTheme.Animation;
using StrataTheme.Controls;

namespace Lumi.Views;

/// <summary>
/// The sheet that names My Lumi and gives it a face and a manner, on this computer or the one the window shows. Its
/// stage comes alive (<see cref="CompanionStage"/>) as the parts rise in. With animations off everything simply shows.
/// </summary>
public partial class MyLumiSetupView : UserControl
{
    /// <summary>What else can be changed here, at the foot of the stage: on another computer, what this one keeps in Settings.</summary>
    public static readonly StyledProperty<Control?> ExtrasProperty =
        AvaloniaProperty.Register<MyLumiSetupView, Control?>(nameof(Extras));

    // The stage beside the choices needs its own 336 and about 420 for them; a narrower card stacks them. The dialog keeps
    // its card 32 from each side of the window.
    private const double TwoColumnWidth = 760;
    private const double CardInset = 64;

    private readonly Grid _root;
    private readonly Border _stage;
    private readonly Control _form;
    private readonly CompanionStage _companion;
    private readonly Control _heroName;
    private readonly Control _heroManner;
    private readonly Control _wave;
    private readonly TextBox _nameBox;
    private readonly Control[] _abilities;
    private readonly Control[] _sections;

    private ICompanionSetup? _setup;
    private ICompanionProfile? _draft;
    private StrataDialog? _dialog;
    private bool _isOpen;
    private bool _animates;
    private bool? _stacked;

    public MyLumiSetupView()
    {
        AvaloniaXamlLoader.Load(this);
        _root = this.FindControl<Grid>("MyLumiSetupRoot")!;
        _stage = this.FindControl<Border>("MyLumiStage")!;
        _form = this.FindControl<Control>("MyLumiForm")!;
        _heroName = this.FindControl<Control>("MyLumiHeroName")!;
        _heroManner = this.FindControl<Control>("MyLumiHeroManner")!;
        _companion = new CompanionStage(
            this.FindControl<Control>("MyLumiHeroAvatar")!, this.FindControl<Control>("MyLumiHeroFloat")!,
            this.FindControl<Ellipse>("MyLumiHalo")!, this.FindControl<Ellipse>("MyLumiStageGlow")!,
            this.FindControl<Control>("MyLumiPreviewBubble")!, this.FindControl<StrataTypingIndicator>("MyLumiPreviewTyping")!);
        _wave = this.FindControl<Control>("MyLumiWave")!;
        _nameBox = this.FindControl<TextBox>("MyLumiNameBox")!;
        _abilities = this.FindControl<StackPanel>("MyLumiAbilities")!.Children.ToArray();
        _sections =
        [
            this.FindControl<Control>("MyLumiSetupHeader")!,
            this.FindControl<Control>("MyLumiNameSection")!,
            this.FindControl<Control>("MyLumiFaceSection")!,
            this.FindControl<Control>("MyLumiMannerSection")!,
            this.FindControl<Control>("MyLumiSetupFooter")!,
            this.FindControl<Control>("MyLumiSetupExtras")!,
        ];

        this.FindControl<Control>("MyLumiSetupConfirm")!.PointerEntered += (_, _) => Wave();
        ActualThemeVariantChanged += (_, _) => Light();
    }

    public Control? Extras
    {
        get => GetValue(ExtrasProperty);
        set => SetValue(ExtrasProperty, value);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_setup is not null)
            _setup.PropertyChanged -= OnSetupPropertyChanged;
        if (_draft is not null)
            _draft.PropertyChanged -= OnDraftPropertyChanged;

        _setup = DataContext as ICompanionSetup;
        _draft = _setup?.Draft;
        if (_setup is not null)
            _setup.PropertyChanged += OnSetupPropertyChanged;
        if (_draft is not null)
            _draft.PropertyChanged += OnDraftPropertyChanged;
        Light();
        SyncOpenState();
    }

    // The dialog builds its content the first time it opens, so the sheet may already be open when this view first
    // gets its view model and joins the window.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _dialog = this.FindAncestorOfType<StrataDialog>();
        if (_dialog is not null)
        {
            _dialog.SizeChanged += OnDialogSizeChanged;
            Arrange(_dialog.Bounds.Width);
        }
        SyncOpenState();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_dialog is not null)
            _dialog.SizeChanged -= OnDialogSizeChanged;
        _dialog = null;
        Close();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnSetupPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ICompanionSetup.IsSetupOpen))
            SyncOpenState();
    }

    private void SyncOpenState()
    {
        if (_setup is null || !this.IsAttachedToVisualTree())
            return;
        if (_setup.IsSetupOpen && !_isOpen)
            Open();
        else if (!_setup.IsSetupOpen && _isOpen)
            Close();
    }

    private void OnDialogSizeChanged(object? sender, SizeChangedEventArgs e) => Arrange(e.NewSize.Width);

    /// <summary>The stage beside the choices, or above them when the window leaves the card too narrow for both.</summary>
    private void Arrange(double dialogWidth)
    {
        var stacked = dialogWidth > 0 && dialogWidth - CardInset < TwoColumnWidth;
        if (_stacked == stacked)
            return;
        _stacked = stacked;
        _root.ColumnDefinitions = stacked ? new ColumnDefinitions("*") : new ColumnDefinitions("336,*");
        _root.RowDefinitions = stacked ? new RowDefinitions("Auto,Auto") : new RowDefinitions("*");
        Grid.SetColumn(_form, stacked ? 0 : 1);
        Grid.SetRow(_form, stacked ? 1 : 0);
        _stage.Classes.Set("stacked", stacked);
    }

    /// <summary>
    /// The sheet opened. Its parts are hidden until the first animated frame, so the finished stage never flashes before
    /// it arrives; the name is focused, so typing names the companion rather than reaching the chat behind.
    /// </summary>
    private void Open()
    {
        _isOpen = true;
        _animates = ManagementMotion.IsEnabledFor(this);
        Light();
        _companion.Rest();
        foreach (var part in EntranceParts())
            part.Opacity = _animates ? 0 : 1;
        if (_animates)
            _companion.Hide();

        Dispatcher.UIThread.Post(() =>
        {
            if (!_isOpen)
                return;
            _nameBox.Focus();
            _nameBox.SelectAll();
            if (_animates)
                PlayEntrance();
        }, DispatcherPriority.Loaded);
    }

    private void Close()
    {
        _isOpen = false;
        _companion.Rest();
    }

    private IEnumerable<Control> EntranceParts()
    {
        yield return _heroName;
        yield return _heroManner;
        foreach (var part in _abilities)
            yield return part;
        foreach (var section in _sections)
            yield return section;
    }

    // The stage lights up and the companion pops into its glow, then its name, its manner and what it can do follow;
    // the choices cascade in beside it, and a moment later it types its hello. Then it floats, breathing, and the hand
    // on Say hello waves.
    private void PlayEntrance()
    {
        _companion.Arrive(_setup?.IsEditing == false ? _wave : null);
        SlideFadeEntrance.PlayComposited(_heroName, 10, TimeSpan.FromMilliseconds(440), TimeSpan.FromMilliseconds(240));
        SlideFadeEntrance.PlayComposited(_heroManner, 8, TimeSpan.FromMilliseconds(420), TimeSpan.FromMilliseconds(300));
        for (var index = 0; index < _abilities.Length; index++)
            SlideFadeEntrance.PlayComposited(_abilities[index], 10, TimeSpan.FromMilliseconds(420),
                TimeSpan.FromMilliseconds(560 + 60 * index));
        for (var index = 0; index < _sections.Length; index++)
            SlideFadeEntrance.PlayComposited(_sections[index], 14, TimeSpan.FromMilliseconds(460),
                TimeSpan.FromMilliseconds(90 + 55 * index));
    }

    private void OnDraftPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ICompanionProfile.Glyph) or nameof(ICompanionProfile.Image) or nameof(ICompanionProfile.AvatarColor):
                Light();
                if (IsLive)
                    _companion.PopFace();
                break;
            case nameof(ICompanionProfile.PersonalityTitle) when IsLive:
                CompanionStage.Pop(_heroManner, 0.86);
                _companion.TypeHello();
                break;
        }
    }

    // A choice the user makes on the open sheet, as opposed to the sheet loading the companion as it was.
    private bool IsLive => _isOpen && _animates && _setup?.IsSetupOpen == true;

    private void Light()
    {
        if (_draft is not null)
            _companion.Light(_draft);
    }

    /// <summary>The hand on Say hello waves.</summary>
    private void Wave()
    {
        if (_isOpen && _animates)
            CompanionStage.Wave(_wave);
    }

    private async void OnPhotoClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage || _setup is null)
            return;

        await _setup.PickPhotoAsync(async () => (await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.MyLumi_SetupPhoto,
            AllowMultiple = false,
            FileTypeFilter = [FilePickerFileTypes.ImageAll],
        })).FirstOrDefault());
    }
}
