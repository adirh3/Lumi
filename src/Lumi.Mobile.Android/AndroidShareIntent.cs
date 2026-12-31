using Android.Content;
using Android.Provider;
using Android.Views.InputMethods;
using Lumi.Mobile.Services;
using Lumi.Mobile.ViewModels;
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
        var textParts = new List<string>();
        void AddText(string? text)
        {
            if (!string.IsNullOrEmpty(text))
                textParts.Add(text);
        }

        var captions = intent.Action == Intent.ActionSendMultiple
            ? intent.GetCharSequenceArrayListExtra(Intent.ExtraText)
            : null;
        if (captions is not null)
        {
            foreach (var caption in captions)
                if (caption?.ToString() is { Length: > 0 } text)
                    textParts.Add(text);
        }
        else
            AddText(intent.GetCharSequenceExtra(Intent.ExtraText)?.ToString());
        if (textParts.Count == 0)
            AddText(intent.GetStringExtra(Intent.ExtraSubject));

        if (intent.Action == Intent.ActionSendMultiple)
        {
#pragma warning disable CA1422 // The untyped overload works on the app's Android 8+ minimum.
            if (intent.GetParcelableArrayListExtra(Intent.ExtraStream) is { } streams)
                uris.AddRange(streams.OfType<Uri>());
        }
        else if (intent.GetParcelableExtra(Intent.ExtraStream) is Uri stream)
            uris.Add(stream);
#pragma warning restore CA1422

        // Senders can mirror EXTRA_TEXT in ClipData; do not duplicate that copy.
        var extraTexts = textParts.ToHashSet(StringComparer.Ordinal);
        if (intent.ClipData is { } clip)
            for (var index = 0; index < clip.ItemCount; index++)
            {
                if (clip.GetItemAt(index) is not { } item)
                    continue;
                if (item.Text?.ToString() is { Length: > 0 } caption && !extraTexts.Contains(caption))
                    textParts.Add(caption);
                if (item.Uri is { } uri)
                    uris.Add(uri);
            }

        var files = new List<MobileSharedFile>();
        var errors = new List<string>();
        foreach (var uri in uris.DistinctBy(uri => uri.ToString()))
        {
            try
            {
                files.Add(ReadFile(uri, resolver, packageName));
            }
            catch (InvalidDataException ex)
            {
                global::Android.Util.Log.Warn("LumiShare", $"Rejected shared file: {ex}");
                errors.Add(Strings.Get("SharedFileFailed", uri.LastPathSegment ?? Strings.Get("SharedFileName"),
                    Strings.Get("AttachFileFailed")));
            }
        }
        return new MobileShareRequest(
            textParts.Count == 0 ? null : string.Join("\n\n", textParts),
            files,
            errors.Count == 0 ? null : string.Join("\n", errors));
    }

    internal static async Task PasteImagesAsync(MobileChatViewModel.AttachmentTarget target,
        Context context, Uri[] uris, ClipDescription description, InputContentInfo? grant = null)
    {
        InputContentInfo? acquired = null;
        async Task<IEnumerable<AttachmentSource>> CollectAsync()
        {
            grant?.RequestPermission();
            acquired = grant;
            return await Task.Run(() => ReadImages(context, uris, description));
        }

        try
        {
            await target.AddAsync(CollectAsync());
        }
        finally
        {
            // The keyboard grants access to the URI, not just to its metadata.
            acquired?.ReleasePermission();
        }
    }

    private static List<AttachmentSource> ReadImages(Context context, Uri[] uris, ClipDescription description)
    {
        var resolver = context.ContentResolver ?? throw new IOException("No content resolver.");
        var declaredType = Enumerable.Range(0, description.MimeTypeCount).Select(description.GetMimeType)
            .FirstOrDefault(type => type?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true);
        var images = new List<AttachmentSource>();
        foreach (var uri in uris)
        {
            var file = ReadFile(uri, resolver, context.PackageName!);
            var type = resolver.GetType(uri) ?? declaredType;
            if (type?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true)
                continue;
            images.Add(new AttachmentSource(AttachmentSource.PastedImageName(file.Name, type),
                () => Task.FromResult(file.Size ?? 0),
                () => file.OpenReadAsync(CancellationToken.None)));
        }
        return images.Count > 0 ? images : throw new InvalidDataException("No image in the clipboard content.");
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
