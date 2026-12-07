using Avalonia.Platform.Storage;
using Lumi.Mobile.Services;

namespace Lumi.Mobile.Browser;

/// <summary>
/// Takes a photo from the web app with the page's own file picker, asked for the camera: a mobile browser opens
/// the phone's camera for an image input that asks to capture one, and the photo is read as any picked file is.
/// </summary>
internal sealed class BrowserPhotoCapture : IPhotoCapture
{
    // Desktop browsers have no camera handoff for a file input; there it would only be a second file picker.
    public bool IsAvailable { get; } = BrowserInterop.CanTakePhoto();

    public async Task<CapturedPhoto?> TakePhotoAsync()
    {
        if (Program.StorageProvider is not { } storage)
            throw new InvalidOperationException("The page's file picker is unavailable.");

        IReadOnlyList<IStorageFile> files;
        BrowserInterop.SetPickWithCamera(true);
        try
        {
            files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions());
        }
        finally
        {
            BrowserInterop.SetPickWithCamera(false);
        }

        if (files.Count == 0)
            return null;

        var file = files[0];
        try
        {
            var size = (long?)(await file.GetBasicPropertiesAsync()).Size ?? 0;
            return new CapturedPhoto(CapturedPhoto.NameTakenNow(file.Name), size, file.OpenReadAsync, file.Dispose);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }
}