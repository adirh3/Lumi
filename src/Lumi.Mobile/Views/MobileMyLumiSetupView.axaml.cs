using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Lumi.Mobile.ViewModels;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.Views;

public partial class MobileMyLumiSetupView : UserControl
{
    public MobileMyLumiSetupView() => InitializeComponent();

    private void OnDraftChanged(object? sender, EventArgs e)
    {
        if (sender is ScrollViewer scroll)
            scroll.Offset = default;
    }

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
        if (sender is not Button { DataContext: MyLumiChoice face } || DataContext is not MobileShellViewModel shell)
            return;
        if (!face.IsPhoto)
        {
            shell.MyLumiDraft?.ChooseFaceCommand.Execute(face);
            return;
        }

        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanOpen: true } storage)
            return;
        IStorageFile? photo = null;
        try
        {
            await shell.PickMyLumiPhotoAsync(async () =>
            {
                var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = Strings.Get("CompanionChoosePhoto"),
                    FileTypeFilter = [FilePickerFileTypes.ImageAll]
                });
                photo = files.FirstOrDefault();
                return photo is null ? null : await photo.OpenReadAsync();
            });
        }
        finally
        {
            photo?.Dispose();
        }
    }
}
