using System.Diagnostics;
using Avalonia.Threading;
using Lumi.Models;
using Lumi.Remote.Protocol;

namespace Lumi.Services.Remote;

public sealed partial class LumiRemoteServer
{
    private async Task<RemoteFileAssets?> ReadPreviewAssetsAsync(
        Chat chat, FileInfo document, Stream stream, RemoteAttachmentFiles.Entry[]? uploads, CancellationToken token)
    {
        if (!PreviewResources.IsDocument(document.Name)
            || await FilePreviewText.ReadAsync(stream, token).ConfigureAwait(false) is not { } content)
            return null;

        var result = new RemoteFileAssets();
        var references = PreviewResources.References(document.Name, content.Text).ToArray();
        if (references.Length == 0)
            return result;

        // Do not resolve the references as file names on this PC. Instead, match them against
        // what the chat already shares, using the same indexed read as the inline image route.
        var shared = new Dictionary<string, string>(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (uploads is not null)
        {
            // Uploads have opaque disk names. Only names unique within the document's own
            // message can stand in for siblings, never an upload from another message.
            foreach (var group in uploads.Where(file => file.IsMobileUpload).GroupBy(file => file.DisplayName!, shared.Comparer))
            {
                if (group.Count() == 1 && references.Contains(group.Key, shared.Comparer)
                    && group.First().TryResolve(out var path)
                    && shared.Comparer.Equals(Path.GetDirectoryName(path), document.DirectoryName))
                    shared[group.Key] = path;
            }
        }
        else
        {
            Collect(await _dataStore.ReadImageSourceMessagesAsync(chat.Id, token).ConfigureAwait(false));
            await Dispatcher.UIThread.InvokeAsync(() => Collect(chat.Messages), DispatcherPriority.Background, token);
        }

        var remaining = RemoteFileAssets.MaxBytes;
        foreach (var name in references.Take(RemoteFileAssets.MaxCount))
        {
            if (!shared.TryGetValue(name, out var path))
                continue;
            try
            {
                if (uploads is not null && !RemoteAttachmentFiles.IsRegularUpload(new FileInfo(path)))
                    continue;
                await using var asset = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (asset.Length <= 0 || asset.Length > remaining)
                    continue;
                var bytes = new byte[(int)asset.Length];
                await asset.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
                result.Items.Add(name, bytes);
                remaining -= bytes.Length;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning($"[Preview] A shared resource is unavailable: {error.Message}");
            }
        }
        result.IsIncomplete = result.Items.Count < references.Length;
        return result;

        void Collect(IEnumerable<ChatMessage> messages)
        {
            foreach (var message in messages)
            {
                if (message.Role == "user")
                {
                    foreach (var attachment in message.Attachments)
                        Add(attachment);
                }
                else if (message is { ToolName: "announce_file", ToolStatus: "Completed" })
                    Add(RemoteProjector.ExtractJsonField(message.Content, "filePath"));
                foreach (var image in message.GeneratedImages ?? [])
                    Add(image);
            }
        }

        void Add(string? candidate)
        {
            if (string.IsNullOrEmpty(candidate) || !new RemoteAttachmentFiles.Entry(candidate).TryResolve(out var path))
                return;
            var relative = Path.GetRelativePath(document.DirectoryName!, path).Replace('\\', '/');
            if (references.Contains(relative, shared.Comparer))
                shared[relative] = path;
        }
    }
}
