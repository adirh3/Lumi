using System.Diagnostics;
using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

public sealed partial class MobileChatViewModel
{
    private readonly List<(long Host, ChatSurfaceIdentity Surface)> _attachmentUploads = [];

    private bool HasAttachmentUpload => _attachmentUploads.Any(upload =>
        IsCurrentHost(upload.Host) && IsCurrentSurface(ResolveSurface(upload.Surface)));

    /// <summary>Stages a share in this draft, never sending it or following later chat switches.</summary>
    public async Task StageShareAsync(MobileShareRequest request, CancellationToken cancellationToken = default)
    {
        var host = Volatile.Read(ref _hostGeneration);
        var surface = CurrentSurface;
        PromptText = MobileShareRequest.JoinText(PromptText, request.Text);
        if (request.Error is { Length: > 0 } error)
            ApplyUploadError(surface, error);
        StoreDraft(surface, CaptureCurrentDraft());
        if (request.Files.Count == 0)
            return;

        _attachmentUploads.Add((host, surface));
        _uploadsInFlight++;
        IsUploading = true;
        var errors = new List<string>();
        if (request.Error is { Length: > 0 } receiveError)
            errors.Add(receiveError);
        try
        {
            foreach (var file in request.Files)
            {
                if (!IsCurrentHost(host) || cancellationToken.IsCancellationRequested)
                    return;

                try
                {
                    if (file.Size > RemoteProtocol.MaxUploadBytes)
                    {
                        ReportError(MobileAttachmentReader.FileTooLargeMessage(file.Name, file.Size));
                        continue;
                    }

                    await using var stream = await file.OpenReadAsync(cancellationToken);
                    var read = await MobileAttachmentReader.ReadBoundedAsync(
                        stream, checked((int)RemoteProtocol.MaxUploadBytes), cancellationToken);
                    using var buffer = read.Buffer;
                    if (!IsCurrentHost(host))
                        return;
                    if (read.IsTooLarge)
                    {
                        ReportError(MobileAttachmentReader.FileTooLargeMessage(file.Name, null));
                        continue;
                    }

                    var result = await _sink.UploadAsync(file.Name, buffer.GetBuffer().AsMemory(0, (int)buffer.Length));
                    if (!IsCurrentHost(host))
                        return;
                    if (result.Ok && result.Path is { Length: > 0 } path)
                        ApplyUploadedAttachment(surface, new PendingAttachment(result.FileName ?? file.Name, path));
                    else
                        ReportError(Strings.Get("SharedFileFailed", file.Name, result.Error ?? Strings.Get("ReceiveFileFailed")));
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    if (!IsCurrentHost(host))
                        return;
                    ReportError(Strings.Get("SharedFileFailed", file.Name, Strings.Get("AttachFileFailed")));
                    Trace.TraceWarning($"[Mobile] Shared file could not be attached: {ex}");
                }
            }
        }
        finally
        {
            _attachmentUploads.Remove((host, surface));
            _uploadsInFlight--;
            if (IsCurrentHost(host) && IsCurrentSurface(ResolveSurface(surface)))
                IsUploading = HasAttachmentUpload;
            NotifyUnsentWorkChanged();
        }

        void ReportError(string error)
        {
            errors.Add(error);
            ApplyUploadError(surface, string.Join("\n", errors));
        }
    }
}
