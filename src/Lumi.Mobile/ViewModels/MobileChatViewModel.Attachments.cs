using System.Diagnostics;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>A file of this device to attach: what it is called, how large it is, and how it is read.</summary>
public sealed record AttachmentSource(string Name, Func<Task<long>> GetSizeAsync, Func<Task<Stream>> OpenReadAsync)
{
    internal static string PastedImageName(string? name, string? mimeType)
    {
        var extension = mimeType?.ToLowerInvariant() switch
        {
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/gif" => ".gif",
            "image/webp" => ".webp",
            "image/bmp" => ".bmp",
            _ => null
        };
        if (string.IsNullOrWhiteSpace(name))
            return $"clipboard-{DateTime.Now:yyyyMMdd-HHmmssfff}{extension}";
        return extension is null || string.Equals(RemoteMarkdownImages.ImageContentType(name), mimeType, StringComparison.OrdinalIgnoreCase)
            ? name : Path.ChangeExtension(name, extension);
    }

    public static AttachmentSource FromPath(string path) => new(
        Path.GetFileName(path),
        () => Task.FromResult(new FileInfo(path).Length),
        () => Task.FromResult<Stream>(File.OpenRead(path)));
}

public sealed partial class MobileChatViewModel
{
    /// <summary>
    /// The draft on screen now, on the PC it is for. Files picked, dropped or pasted there are its own, whatever opens
    /// while they are read.
    /// </summary>
    public AttachmentTarget AttachHere() => new(this);

    public sealed class AttachmentTarget
    {
        private readonly MobileChatViewModel _chat;
        private readonly long _host;
        private readonly ChatSurfaceIdentity _surface;

        internal AttachmentTarget(MobileChatViewModel chat)
        {
            _chat = chat;
            _host = Volatile.Read(ref chat._hostGeneration);
            _surface = chat.CurrentSurface;
        }

        public Task AddAsync(IEnumerable<string> paths) => AddAsync(paths.Select(AttachmentSource.FromPath));

        /// <summary>
        /// Uploads files one after another, and the draft's Send waits for the last of them. Never throws: one that can't
        /// be read says so in its chat.
        /// </summary>
        public Task AddAsync(IEnumerable<AttachmentSource> files) => AddAsync(Task.FromResult(files));

        /// <summary>A drop belongs to the draft from the moment it is accepted, even while its source exports the files.</summary>
        public async Task AddAsync(Task<IEnumerable<AttachmentSource>> files)
        {
            _chat.BeginUpload(_host, _surface);
            try
            {
                foreach (var file in await files)
                {
                    try
                    {
                        await _chat.AttachBoundedAsync(
                            file.Name, await file.GetSizeAsync(), file.OpenReadAsync, AddAsync, ReportError);
                    }
                    catch (Exception ex)
                    {
                        ReportError(Strings.Get(ex is OutOfMemoryException ? "PhoneAttachTooLarge" : "AttachFileFailed"));
                        Trace.TraceWarning($"[Mobile] {file.Name} couldn't be attached: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                ReportError(Strings.Get("AttachFileFailed"));
                Trace.TraceWarning($"[Mobile] Files couldn't be collected: {ex.Message}");
            }
            finally
            {
                _chat.EndUpload(_host, _surface);
            }
        }

        /// <summary>Uploads one file that is read already. Nothing goes to another PC than the draft's.</summary>
        public Task AddAsync(string fileName, ReadOnlyMemory<byte> content) =>
            _chat.IsCurrentHost(_host) ? _chat.AttachFileAsync(fileName, content, _host, _surface) : Task.CompletedTask;

        private void ReportError(string error)
        {
            if (_chat.IsCurrentHost(_host))
                _chat.ApplyUploadError(_surface, error);
        }
    }
}
