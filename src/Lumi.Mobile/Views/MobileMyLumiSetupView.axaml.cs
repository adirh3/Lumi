using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Mobile.ViewModels;
using Lumi.UI;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.Views;

public partial class MobileMyLumiSetupView : UserControl
{
    private readonly CompanionStage _stage;
    private MyLumiSetupDraft? _draft;
    private bool _isOpen;
    private bool _animates;

    public MobileMyLumiSetupView()
    {
        InitializeComponent();
        _stage = new CompanionStage(MyLumiSetupAvatar, MyLumiSetupFloat, MyLumiSetupHalo, MyLumiSetupWash,
            MyLumiSetupSampleBubble, MyLumiSetupTyping);
        ActualThemeVariantChanged += (_, _) => Light();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_draft is not null)
            _draft.PropertyChanged -= OnDraftPropertyChanged;
        _draft = DataContext as MyLumiSetupDraft;
        if (_draft is not null)
            _draft.PropertyChanged += OnDraftPropertyChanged;
        MyLumiSetupScroll.Offset = default;
        Light();
        SyncOpenState();
    }

    // The sheet builds this view the first time it opens, so it may be open already.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Light();
        SyncOpenState();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Close();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnDraftPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MyLumiSetupDraft.IsSetupOpen):
                SyncOpenState();
                break;
            case nameof(MyLumiSetupDraft.AvatarColor):
                Light();
                if (_isOpen && _animates)
                    _stage.PopFace();
                break;
            case nameof(MyLumiSetupDraft.PersonalityTitle) when _isOpen && _animates:
                _stage.TypeHello();
                break;
        }
    }

    private void SyncOpenState()
    {
        var opens = _draft?.IsSetupOpen == true && this.IsAttachedToVisualTree();
        if (opens && !_isOpen)
            Open();
        else if (!opens && _isOpen)
            Close();
    }

    private void Open()
    {
        _isOpen = true;
        _animates = !UIMotion.GetIsOff(this);
        _stage.Rest();
        if (_animates)
            _stage.Hide();
        Dispatcher.UIThread.Post(() =>
        {
            if (!_isOpen)
                return;
            PlaceLight();
            if (_animates)
                _stage.Arrive(_draft?.IsEditing == false ? MyLumiSetupWave : null);
        }, DispatcherPriority.Loaded);
    }

    private void Close()
    {
        _isOpen = false;
        _stage.Rest();
    }

    // The phone's mark keeps Lumi's violet whatever the accent.
    private void Light()
    {
        if (_draft is not null)
            _stage.Light(_draft, CompanionFace.Colors[0]);
    }

    /// <summary>The light has the whole sheet, header included, and stands around the face.</summary>
    private void PlaceLight()
    {
        if (this.FindAncestorOfType<Border>() is not { } sheet || this.TranslatePoint(default, sheet) is not { } origin
            || MyLumiSetupStage.TranslatePoint(default, sheet) is not { } stage)
            return;
        MyLumiSetupLightArea.Margin = new Thickness(-origin.X, -origin.Y, -origin.X, 0);
        MyLumiSetupLight.Margin = new Thickness(0, stage.Y + MyLumiSetupScroll.Offset.Y, 0, 0);
    }

    /// <summary>The light goes along with the face as the choices scroll.</summary>
    private void OnScrolled(object? sender, ScrollChangedEventArgs e) =>
        MyLumiSetupLight.RenderTransform = new TranslateTransform(0, -MyLumiSetupScroll.Offset.Y);

    /// <summary>Done puts the keyboard away, so the sheet shows its face and Save again.</summary>
    private void OnNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        TopLevel.GetTopLevel(this)?.FocusManager?.Focus(null);
    }

    /// <summary>A face is picked here; the photo face opens the phone's photo picker first.</summary>
    private async void OnFaceClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: MyLumiChoice face } || _draft is not { } draft)
            return;
        if (!face.IsPhoto)
            draft.ChooseFaceCommand.Execute(face);
        else if (TopLevel.GetTopLevel(this)?.StorageProvider is { CanOpen: true } storage)
            await draft.PickPhotoAsync(async () => (await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Strings.Get("MyLumi_SetupPhoto"),
                FileTypeFilter = [FilePickerFileTypes.ImageAll],
            })).FirstOrDefault());
    }
}
