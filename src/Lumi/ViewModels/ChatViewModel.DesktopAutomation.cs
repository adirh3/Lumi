using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia.Threading;
using Microsoft.Copilot;
using Lumi.Localization;
using Lumi.Services;

namespace Lumi.ViewModels;

public partial class ChatViewModel
{
    /// <summary>Longer than any legitimate desktop call (a batch stops after 30 seconds, and a queued call
    /// waits at most 30 seconds for the desktop), so only a native call that never returns reaches it.</summary>
    internal static readonly TimeSpan DesktopToolTimeout = TimeSpan.FromMinutes(2);

    internal const string DesktopToolTimeoutMessage =
        "The target app stopped responding to UI Automation. An action may still take effect; inspect the window before retrying.";

    /// <summary>
    /// Runs a desktop call so the agent always gets an answer. A UI Automation provider can block a native
    /// call indefinitely and ignore cancellation; the call is abandoned rather than awaited forever, and the
    /// token it receives is cancelled so a batch performs no further steps.
    /// </summary>
    internal static async Task<T> RunDesktopToolAsync<T>(Func<CancellationToken, T> operation,
        CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout ?? DesktopToolTimeout);
        var work = Task.Run(() => operation(deadline.Token));
        // Disposed only once the call really ends, since a batch keeps waiting on its token.
        _ = work.ContinueWith(task =>
        {
            deadline.Dispose();
            if (task.IsFaulted)
                Trace.TraceWarning($"[UIAutomation] {task.Exception?.GetBaseException()}");
        }, TaskScheduler.Default);
        try
        {
            return await work.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Trace.TraceWarning("[UIAutomation] A desktop call did not return in time and was abandoned.");
            throw new TimeoutException(DesktopToolTimeoutMessage);
        }
    }

    private Task<string> RunDesktopOperationAsync(Guid chatId, string action, Func<string> operation,
        CancellationToken cancellationToken, string? title = null, int? elementId = null)
        => RunDesktopOperationAsync(chatId, action, _ => operation(), cancellationToken, title, elementId);

    private async Task<string> RunDesktopOperationAsync(Guid chatId, string action, Func<CancellationToken, string> operation,
        CancellationToken cancellationToken, string? title = null, int? elementId = null)
    {
        string result;
        try
        {
            result = await RunDesktopToolAsync(operation, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            return $"UI automation failed: {ex.Message}";
        }
        var (status, failed) = DesktopOperationStatus(result);
        await PublishDesktopOperationAsync(chatId, action, status, title, elementId, !failed).ConfigureAwait(false);
        return result;
    }

    private async Task PublishDesktopOperationAsync(Guid chatId, string action, string status,
        string? title, int? elementId, bool refreshImage)
    {
        UIAutomationWindowInfo? window;
        try
        {
            window = await Task.Run(() => _uiAutomation.GetWindowInfo(title, elementId)).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsDesktopCaptureFailure(ex))
        {
            Trace.TraceInformation($"[DesktopPreview] Target metadata unavailable: {ex.Message}");
            return;
        }
        if (window is null) return;
        PublishDesktopPreview(new DesktopPreviewUpdate(chatId, window.WindowKey, window.Title,
            window.ProcessName, action, status, DateTimeOffset.UtcNow));
        var shouldCapture = refreshImage && await Dispatcher.UIThread.InvokeAsync(
            () => CurrentChat?.Id == chatId && HasVisibleDesktopPreviewHost);
        if (shouldCapture)
            await RefreshDesktopFrameAsync(chatId, window.WindowKey).ConfigureAwait(false);
    }

    private async Task RefreshDesktopFrameAsync(Guid chatId, string? title = null)
    {
        DesktopPreviewUpdate? origin = null;
        try
        {
            origin = await Dispatcher.UIThread.InvokeAsync(
                () => CurrentChat?.Id == chatId ? DesktopPreview : null);
            if (origin is null) return;
            if (title is not null && title != origin.WindowKey) return;
            var window = await Task.Run(() => _uiAutomation.GetWindowInfo(title ?? origin.WindowKey)).ConfigureAwait(false);
            if (window is null) return;
            var capture = await Task.Run(() => _uiAutomation.CaptureWindow(window.WindowKey, retainForClick: false)).ConfigureAwait(false);
            PublishDesktopRefresh(origin, origin with
            {
                WindowKey = capture.Window.WindowKey,
                WindowTitle = capture.Window.Title,
                ProcessName = capture.Window.ProcessName,
                NewFrame = new DesktopPreviewFrame(capture.PngBytes, capture.PixelWidth, capture.PixelHeight, capture.CapturedAt)
            });
        }
        catch (Exception ex) when (IsDesktopCaptureFailure(ex))
        {
            Trace.TraceWarning($"[DesktopPreview] Capture unavailable: {ex.Message}");
            if (origin is not null)
                PublishDesktopRefresh(origin, origin with
                {
                    StatusText = Loc.Get(nameof(Loc.Desktop_PreviewFailed), ex.Message),
                    NewFrame = null
                });
        }
    }

    internal void PublishDesktopRefresh(DesktopPreviewUpdate origin, DesktopPreviewUpdate update)
    {
        if (_isDisposed) return;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => PublishDesktopRefresh(origin, update));
            return;
        }
        if (ReferenceEquals(DesktopPreview, origin))
            PublishDesktopPreview(update);
    }

    private async Task<ToolResultAIContent> CaptureDesktopToolAsync(Guid chatId, string title, int maxWidth,
        CancellationToken cancellationToken)
    {
        try
        {
            var capture = await RunDesktopToolAsync(_ => _uiAutomation.CaptureWindow(title, maxWidth), cancellationToken)
                .ConfigureAwait(false);
            PublishCapture(chatId, Loc.Lumis_ToolScreenshotWindow, Loc.Desktop_CapturedWithoutFocus, capture);
            return CreateDesktopScreenshotContent(capture);
        }
        catch (Exception ex) when (IsDesktopCaptureFailure(ex) || ex is TimeoutException)
        {
            Trace.TraceWarning($"[UIAutomation] Screenshot failed: {ex.Message}");
            if (ex is not TimeoutException)
                await PublishDesktopOperationAsync(chatId, Loc.Lumis_ToolScreenshotWindow, ex.Message, title, null, false).ConfigureAwait(false);
            return new ToolResultAIContent(new ToolResultObject
            {
                ResultType = "failure",
                Error = ex.Message,
                TextResultForLlm = $"Window screenshot failed: {ex.Message}"
            });
        }
    }

    private void PublishCapture(Guid chatId, string action, string status, UIAutomationCapture capture)
        => PublishDesktopPreview(new DesktopPreviewUpdate(chatId, capture.Window.WindowKey,
            capture.Window.Title, capture.Window.ProcessName, action, status, capture.CapturedAt,
            new DesktopPreviewFrame(capture.PngBytes, capture.PixelWidth, capture.PixelHeight, capture.CapturedAt)));

    internal static ToolResultAIContent CreateDesktopScreenshotContent(UIAutomationCapture capture)
        => new(new ToolResultObject
        {
            ResultType = "success",
            TextResultForLlm = capture.Describe(),
            SessionLog = $"Window screenshot: {capture.Window.Title} ({capture.PixelWidth}x{capture.PixelHeight})",
            BinaryResultsForLlm =
            [
                new ToolBinaryResult
                {
                    Type = ToolBinaryResultType.Image,
                    MimeType = "image/png",
                    Data = Convert.ToBase64String(capture.PngBytes.Span),
                    Description = $"Window '{capture.Window.Title}', captureId {capture.CaptureId}; coordinates are pixels in this image."
                }
            ]
        });

    private static bool IsDesktopCaptureFailure(Exception exception)
        => exception is InvalidOperationException or Win32Exception or ExternalException
            or ArgumentException or PlatformNotSupportedException;

    private static (string Status, bool Failed) DesktopOperationStatus(string result)
    {
        if (result.StartsWith('{'))
        {
            try
            {
                using var document = JsonDocument.Parse(result);
                if (document.RootElement.TryGetProperty("success", out var success))
                {
                    if (!success.GetBoolean())
                        return (document.RootElement.TryGetProperty("error", out var error)
                            ? error.GetString() ?? Loc.Desktop_AutomationIncomplete : Loc.Desktop_AutomationIncomplete, true);
                    if (document.RootElement.TryGetProperty("completedSteps", out var completed))
                        return (Loc.Get(nameof(Loc.Desktop_CompletedActions), completed.GetInt32()), false);
                }
            }
            catch (JsonException ex)
            {
                Trace.TraceWarning($"[DesktopPreview] Invalid operation result: {ex.Message}");
                return (Loc.Desktop_AutomationResultUnreadable, true);
            }
        }
        var firstLine = result.Split('\n', 2)[0].Trim();
        if (firstLine.Length > 240) firstLine = firstLine[..240] + "...";
        return (firstLine, result.StartsWith("UI automation failed:", StringComparison.Ordinal));
    }
}
