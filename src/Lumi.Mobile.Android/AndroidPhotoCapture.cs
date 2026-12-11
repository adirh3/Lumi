using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Provider;
using AndroidX.Core.Content;
using Lumi.Mobile.Services;

namespace Lumi.Mobile.Android;

/// <summary>
/// Takes a photo with the phone's own camera app (<c>ACTION_IMAGE_CAPTURE</c>), so Lumi asks for no camera
/// permission: the camera writes the full-size picture into Lumi's cache through the app's FileProvider,
/// the shared app uploads it as it uploads a picked file, and the cache copy goes once the photo is let go.
/// </summary>
internal sealed class AndroidPhotoCapture(Context context) : IPhotoCapture
{
    internal const int RequestCode = 47656;
    private const string CaptureFolder = "camera";

    // The application object is not attached yet when this is built, so Android is asked lazily.
    private readonly Context _context = context;
    private TaskCompletionSource<bool>? _pending;

    public bool IsAvailable =>
        _context.PackageManager is { } packageManager
        && packageManager.HasSystemFeature(PackageManager.FeatureCameraAny)
        && new Intent(MediaStore.ActionImageCapture).ResolveActivity(packageManager) is not null;

    public async Task<CapturedPhoto?> TakePhotoAsync()
    {
        if (MainActivity.Current is not { } activity || activity.CacheDir?.AbsolutePath is not { } cache)
            throw new InvalidOperationException("No activity is on screen to open the camera from.");

        // One photo is taken at a time and deleted once uploaded, so anything left here is from a capture
        // Android ended early, such as Lumi being closed while the camera was open.
        var folder = Path.Combine(cache, CaptureFolder);
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
        Directory.CreateDirectory(folder);

        var path = Path.Combine(folder, $"{Guid.NewGuid():N}.jpg");
        var fileName = CapturedPhoto.NameTakenNow();
        var output = FileProvider.GetUriForFile(activity, $"{activity.PackageName}.files", new Java.IO.File(path));
        var intent = new Intent(MediaStore.ActionImageCapture)
            .PutExtra(MediaStore.ExtraOutput, output)
            .AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission);

        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _pending, pending)?.TrySetResult(false);
        try
        {
            activity.StartActivityForResult(intent, RequestCode);
        }
        catch
        {
            Interlocked.CompareExchange(ref _pending, null, pending);
            throw;
        }

        if (!await pending.Task)
        {
            TryDelete(path);
            return null;
        }

        if (!File.Exists(path) || new FileInfo(path).Length == 0)
        {
            TryDelete(path);
            throw new IOException("The camera closed without saving a photo.");
        }

        return new CapturedPhoto(
            fileName,
            new FileInfo(path).Length,
            () => Task.FromResult<Stream>(File.OpenRead(path)),
            () => TryDelete(path));
    }

    /// <summary>
    /// The camera closed, with a photo or without. Android delivers this to whichever activity is on screen
    /// then, which can be a new one, so the activity hands it here rather than to the one that asked. The
    /// activity finishing for good while the camera is up also closes it, without a photo.
    /// </summary>
    internal void OnCameraClosed(Result resultCode) =>
        Interlocked.Exchange(ref _pending, null)?.TrySetResult(resultCode == Result.Ok);

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
