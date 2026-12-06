using System;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.Composition.Animations;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Localization;
using Lumi.ViewModels;
using Lumi.Views.Management;
using StrataTheme;
using StrataTheme.Animation;
using StrataTheme.Controls;

namespace Lumi.Views;

/// <summary>
/// The sheet that names My Lumi and gives it a face and a manner. Its stage comes alive on the render thread: the
/// parts rise in, the face floats in a breathing glow of its colour and pops when it changes, and the hello is typed
/// again in each new manner. With animations off everything simply shows.
/// </summary>
public partial class MyLumiSetupView : UserControl
{
    private static readonly TimeSpan TypingFor = TimeSpan.FromMilliseconds(950);
    private static readonly TimeSpan FloatPeriod = TimeSpan.FromSeconds(3.6);
    private static readonly TimeSpan AliveAfter = TimeSpan.FromMilliseconds(1100);
    private static readonly Easing Settle = new CubicEaseOut();
    private static readonly Easing Sway = new SineEaseInOut();

    // The stage beside the choices needs its own 336 and about 420 for them; a narrower card stacks them. The dialog keeps
    // its card 32 from each side of the window.
    private const double TwoColumnWidth = 760;
    private const double CardInset = 64;

    private readonly Grid _root;
    private readonly Border _stage;
    private readonly Control _form;
    private readonly Ellipse _stageGlow;
    private readonly Ellipse _halo;
    private readonly Control _heroFloat;
    private readonly Control _hero;
    private readonly Control _heroName;
    private readonly Control _heroManner;
    private readonly Control _bubble;
    private readonly StrataTypingIndicator _typing;
    private readonly Control _wave;
    private readonly TextBox _nameBox;
    private readonly Control[] _abilities;
    private readonly Control[] _sections;

    private MyLumiViewModel? _viewModel;
    private MyLumiProfile? _draft;
    private StrataDialog? _dialog;
    private IDisposable? _helloTimer;
    private IDisposable? _aliveTimer;
    private CompositionVisual? _floating;
    private bool _isOpen;
    private bool _animates;
    private bool? _stacked;

    public MyLumiSetupView()
    {
        AvaloniaXamlLoader.Load(this);
        _root = this.FindControl<Grid>("MyLumiSetupRoot")!;
        _stage = this.FindControl<Border>("MyLumiStage")!;
        _form = this.FindControl<Control>("MyLumiForm")!;
        _stageGlow = this.FindControl<Ellipse>("MyLumiStageGlow")!;
        _halo = this.FindControl<Ellipse>("MyLumiHalo")!;
        _heroFloat = this.FindControl<Control>("MyLumiHeroFloat")!;
        _hero = this.FindControl<Control>("MyLumiHeroAvatar")!;
        _heroName = this.FindControl<Control>("MyLumiHeroName")!;
        _heroManner = this.FindControl<Control>("MyLumiHeroManner")!;
        _bubble = this.FindControl<Control>("MyLumiPreviewBubble")!;
        _typing = this.FindControl<StrataTypingIndicator>("MyLumiPreviewTyping")!;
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
        ];

        this.FindControl<Control>("MyLumiSetupConfirm")!.PointerEntered += (_, _) => Wave();
        ActualThemeVariantChanged += (_, _) => PaintGlow();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel is not null)
        {
            _viewModel.PhotoPickRequested -= OnPhotoPickRequested;
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }
        if (_draft is not null)
            _draft.PropertyChanged -= OnDraftPropertyChanged;

        _viewModel = DataContext as MyLumiViewModel;
        _draft = _viewModel?.Draft;
        if (_viewModel is not null)
        {
            _viewModel.PhotoPickRequested += OnPhotoPickRequested;
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        }
        if (_draft is not null)
            _draft.PropertyChanged += OnDraftPropertyChanged;
        PaintGlow();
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

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MyLumiViewModel.IsSetupOpen))
            SyncOpenState();
    }

    private void SyncOpenState()
    {
        if (_viewModel is null || !this.IsAttachedToVisualTree())
            return;
        if (_viewModel.IsSetupOpen && !_isOpen)
            Open();
        else if (!_viewModel.IsSetupOpen && _isOpen)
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
        PaintGlow();
        StopHello();
        foreach (var part in EntranceParts())
            part.Opacity = _animates ? 0 : 1;
        if (_animates)
            _bubble.Opacity = 0;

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
        StopHello();
        _aliveTimer?.Dispose();
        _aliveTimer = null;
        StopFloat();
        LifecycleOpacityPulse.SetIsActive(_halo, false);
    }

    private System.Collections.Generic.IEnumerable<Control> EntranceParts()
    {
        yield return _stageGlow;
        yield return _halo;
        yield return _hero;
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
        SlideFadeEntrance.PlayComposited(_stageGlow, 0, TimeSpan.FromMilliseconds(900));
        SlideFadeEntrance.PlayComposited(_halo, 0, TimeSpan.FromMilliseconds(820), TimeSpan.FromMilliseconds(60),
            fromScale: 0.5, scaleOrigin: new Point(0.5, 0.5));
        SlideFadeEntrance.PlayComposited(_hero, 8, TimeSpan.FromMilliseconds(640), TimeSpan.FromMilliseconds(110),
            fromScale: 0.62, scaleOrigin: new Point(0.5, 0.5));
        SlideFadeEntrance.PlayComposited(_heroName, 10, TimeSpan.FromMilliseconds(440), TimeSpan.FromMilliseconds(240));
        SlideFadeEntrance.PlayComposited(_heroManner, 8, TimeSpan.FromMilliseconds(420), TimeSpan.FromMilliseconds(300));
        for (var index = 0; index < _abilities.Length; index++)
            SlideFadeEntrance.PlayComposited(_abilities[index], 10, TimeSpan.FromMilliseconds(420),
                TimeSpan.FromMilliseconds(560 + 60 * index));
        for (var index = 0; index < _sections.Length; index++)
            SlideFadeEntrance.PlayComposited(_sections[index], 14, TimeSpan.FromMilliseconds(460),
                TimeSpan.FromMilliseconds(90 + 55 * index));

        TypeHello(TimeSpan.FromMilliseconds(460));
        _aliveTimer = DispatcherTimer.RunOnce(() =>
        {
            _aliveTimer = null;
            if (!_isOpen)
                return;
            StartFloat();
            LifecycleOpacityPulse.SetIsActive(_halo, true);
            if (_viewModel?.IsEditing == false)
                Wave();
        }, AliveAfter, DispatcherPriority.Background);
    }

    private void OnDraftPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MyLumiProfile.Glyph) or nameof(MyLumiProfile.ImagePath) or nameof(MyLumiProfile.ColorId):
                PaintGlow();
                if (IsLive)
                {
                    Pop(_hero, 0.82);
                    Pop(_halo, 0.9);
                }
                break;
            case nameof(MyLumiProfile.Personality) when IsLive:
                Pop(_heroManner, 0.86);
                TypeHello(TimeSpan.Zero);
                break;
        }
    }

    // A choice the user makes on the open sheet, as opposed to the sheet loading the companion as it was.
    private bool IsLive => _isOpen && _animates && _viewModel?.IsSetupOpen == true;

    // ── The hello ──

    /// <summary>Its hello goes, three dots type for a moment, and the hello arrives again in its new words.</summary>
    private void TypeHello(TimeSpan delay)
    {
        StopHello();
        SlideFadeEntrance.StopComposited(_bubble);
        _bubble.Opacity = 0;
        _helloTimer = DispatcherTimer.RunOnce(() =>
        {
            if (!_isOpen)
                return;
            _typing.IsVisible = true;
            SlideFadeEntrance.PlayComposited(_typing, 4, TimeSpan.FromMilliseconds(260), fromScale: 0.8,
                scaleOrigin: new Point(0, 1));
            _helloTimer = DispatcherTimer.RunOnce(() =>
            {
                _helloTimer = null;
                if (!_isOpen)
                    return;
                _typing.IsVisible = false;
                // A window hidden meanwhile (to the tray, say) can't play the entrance, so the hello just shows.
                if (_bubble.IsEffectivelyVisible)
                    SlideFadeEntrance.PlayComposited(_bubble, 6, TimeSpan.FromMilliseconds(340), fromScale: 0.9,
                        scaleOrigin: new Point(0, 1));
                else
                    _bubble.Opacity = 1;
            }, TypingFor, DispatcherPriority.Normal);
        }, delay, DispatcherPriority.Normal);
    }

    // Leaves the hello showing, as it is with animations off and once the sheet closes.
    private void StopHello()
    {
        _helloTimer?.Dispose();
        _helloTimer = null;
        _typing.IsVisible = false;
        _bubble.Opacity = 1;
    }

    // ── The glow ──

    // The stage and the halo glow in the face's colour: an emoji's, or the accent for Lumi's mark and a photo.
    private void PaintGlow()
    {
        if (_draft is null)
            return;

        Color inner, outer;
        if (_draft.UsesGlyph)
        {
            inner = _draft.AvatarColor.From;
            outer = _draft.AvatarColor.To;
        }
        else
        {
            inner = outer = this.TryFindResource("Color.AccentDefault", ActualThemeVariant, out var accent) && accent is Color color
                ? color
                : Color.Parse("#818CF8");
        }

        var dark = ActualThemeVariant != ThemeVariant.Light;
        _halo.Fill = Glow(inner, outer, dark ? 0.62 : 0.5);
        _stageGlow.Fill = Glow(inner, outer, dark ? 0.34 : 0.24);
    }

    private static RadialGradientBrush Glow(Color inner, Color outer, double alpha) => new()
    {
        GradientStops =
        [
            new GradientStop(WithAlpha(inner, alpha), 0),
            new GradientStop(WithAlpha(outer, alpha * 0.42), 0.5),
            new GradientStop(WithAlpha(outer, 0), 1),
        ],
    };

    private static Color WithAlpha(Color color, double alpha)
        => Color.FromArgb((byte)Math.Round(255 * alpha), color.R, color.G, color.B);

    // ── Motion on the render thread ──

    /// <summary>A quick pop from <paramref name="from"/>, past full size and back, around the target's centre.</summary>
    private static void Pop(Control target, double from)
    {
        if (ElementComposition.GetElementVisual(target) is not { } visual)
            return;

        var size = target.Bounds.Size;
        visual.CenterPoint = new Vector3D(size.Width / 2, size.Height / 2, 0);
        var pop = visual.Compositor.CreateStableVector3DKeyFrameAnimation();
        pop.Duration = TimeSpan.FromMilliseconds(440);
        pop.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        pop.InsertKeyFrame(0f, new Vector3D(from, from, 1), Settle);
        pop.InsertKeyFrame(0.55f, new Vector3D(1.06, 1.06, 1), Settle);
        pop.InsertKeyFrame(1f, new Vector3D(1, 1, 1), Settle);
        visual.Scale = new Vector3D(1, 1, 1);
        visual.StartAnimation(nameof(CompositionVisual.Scale), pop);
    }

    /// <summary>The face bobs gently while the sheet is open.</summary>
    private void StartFloat()
    {
        StopFloat();
        if (ElementComposition.GetElementVisual(_heroFloat) is not { } visual)
            return;

        var bob = visual.Compositor.CreateStableVector3DKeyFrameAnimation();
        bob.Duration = FloatPeriod;
        bob.IterationBehavior = AnimationIterationBehavior.Forever;
        bob.InsertKeyFrame(0f, default, Sway);
        bob.InsertKeyFrame(0.5f, new Vector3D(0, -6, 0), Sway);
        bob.InsertKeyFrame(1f, default, Sway);
        visual.Translation = default;
        visual.StartAnimation(nameof(CompositionVisual.Translation), bob);
        _floating = visual;
    }

    private void StopFloat()
    {
        if (_floating is not { } visual)
            return;
        _floating = null;
        visual.StopAnimation(nameof(CompositionVisual.Translation));
        // An unchanged base value isn't sent to the renderer even after StopAnimation, so it changes and comes back.
        visual.Translation = new Vector3D(0, 1, 0);
        visual.Translation = default;
    }

    /// <summary>The hand on Say hello waves, from the wrist.</summary>
    private void Wave()
    {
        if (!_isOpen || !_animates || !_wave.IsEffectivelyVisible || ElementComposition.GetElementVisual(_wave) is not { } visual)
            return;

        var size = _wave.Bounds.Size;
        visual.CenterPoint = new Vector3D(size.Width * 0.7, size.Height * 0.85, 0);
        var wave = visual.Compositor.CreateStableScalarKeyFrameAnimation();
        wave.Duration = TimeSpan.FromMilliseconds(900);
        wave.StopBehavior = AnimationStopBehavior.SetToFinalValue;
        wave.InsertKeyFrame(0f, 0f);
        wave.InsertKeyFrame(0.16f, 0.36f, Sway);
        wave.InsertKeyFrame(0.32f, -0.14f, Sway);
        wave.InsertKeyFrame(0.48f, 0.32f, Sway);
        wave.InsertKeyFrame(0.64f, -0.1f, Sway);
        wave.InsertKeyFrame(0.8f, 0.18f, Sway);
        wave.InsertKeyFrame(1f, 0f, Sway);
        visual.RotationAngle = 0f;
        visual.StartAnimation(nameof(CompositionVisual.RotationAngle), wave);
    }

    private async void OnPhotoPickRequested()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage || _viewModel is null)
            return;

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.MyLumi_SetupPhoto,
            AllowMultiple = false,
            FileTypeFilter = [FilePickerFileTypes.ImageAll],
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path)
            _viewModel.SetPhoto(path);
    }
}
