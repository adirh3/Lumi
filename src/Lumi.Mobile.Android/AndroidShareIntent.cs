using Android.Content;
using Android.Provider;
using Lumi.Mobile.Services;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;
using Uri = Android.Net.Uri;

namespace Lumi.Mobile.Android;

internal static class AndroidShareIntent
{
    internal static bool IsShare(Intent? intent) =>
        intent?.Action is Intent.ActionSend or Intent.ActionSendMultiple;

    internal static MobileShareRequest Read(Intent intent, ContentResolver resolver, string packageName)
    {
        var uris = new List<Uri>();
        if (intent.Action == Intent.ActionSendMultiple)
        {
#pragma warning disable CA1422 // The untyped overload works on the app's Android 8+ minimum.
            if (intent.GetParcelableArrayListExtra(Intent.ExtraStream) is { } streams)
                uris.AddRange(streams.OfType<Uri>());
        }
        else if (intent.GetParcelableExtra(Intent.ExtraStream) is Uri stream)
            uris.Add(stream);
#pragma warning restore CA1422

        if (intent.ClipData is { } clip)
            for (var index = 0; index < clip.ItemCount; index++)
                if (clip.GetItemAt(index)?.Uri is { } uri)
                    uris.Add(uri);

        var files = uris.DistinctBy(uri => uri.ToString()).Select(uri => ReadFile(uri, resolver, packageName)).ToArray();
        var text = intent.GetCharSequenceExtra(Intent.ExtraText)?.ToString();
        if (string.IsNullOrEmpty(text))
            text = intent.GetStringExtra(Intent.ExtraSubject);
        if (string.IsNullOrEmpty(text) && files.Length == 0 && intent.ClipData is { ItemCount: > 0 } textClip)
            text = textClip.GetItemAt(0)?.Text?.ToString();
        return new MobileShareRequest(text, files);
    }

    private static MobileSharedFile ReadFile(Uri uri, ContentResolver resolver, string packageName)
    {
        if (uri.Scheme != ContentResolver.SchemeContent || uri.Authority == packageName + ".files")
            throw new InvalidDataException("A shared file must use a content URI.");

        string? name = null;
        long? size = null;
        try
        {
            using var cursor = resolver.Query(uri, [IOpenableColumns.DisplayName, IOpenableColumns.Size], null, null, null);
            if (cursor?.MoveToFirst() == true)
            {
                var nameIndex = cursor.GetColumnIndex(IOpenableColumns.DisplayName);
                var sizeIndex = cursor.GetColumnIndex(IOpenableColumns.Size);
                if (nameIndex >= 0 && !cursor.IsNull(nameIndex))
                    name = cursor.GetString(nameIndex);
                if (sizeIndex >= 0 && !cursor.IsNull(sizeIndex))
                    size = cursor.GetLong(sizeIndex);
            }
        }
        catch (Exception ex)
        {
            // Metadata is optional; the bounded read still enforces the upload limit.
            global::Android.Util.Log.Warn("LumiShare", $"Shared file metadata unavailable: {ex}");
        }

        name = name?.Replace('\\', '/').Split('/').LastOrDefault();
        if (string.IsNullOrWhiteSpace(name))
            name = Strings.Get("SharedFileName");
        return new MobileSharedFile(name, size, cancellationToken => Task.Run<Stream>(() =>
            resolver.OpenInputStream(uri) ?? throw new IOException("The shared file could not be opened."),
            cancellationToken));
    }
}
