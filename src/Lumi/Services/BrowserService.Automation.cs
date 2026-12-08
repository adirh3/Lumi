#if WINDOWS
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace Lumi.Services;

public sealed partial class BrowserService
{
    private readonly BrowserOperationGate _operationGate = new();
    private readonly CancellationTokenSource _tabClosed = new();
    private const int WebViewReplyTimeoutMs = 10000;
    // A read-only poll that starts just before its loop's deadline still gets this long to reply, so a page that
    // is briefly busy isn't reported as unresponsive. The loop can end up to this long after its deadline, but
    // readiness reported after the deadline is only observed: it never starts an action or completes a `wait`
    // action. Choosing a dropdown option clicks it, so that poll keeps its exact deadline.
    private const int MinPollReplyMs = 250;

    private static int RemainingMs(long deadline) => (int)Math.Max(0, deadline - Environment.TickCount64);

    private static int PollReplyMs(long deadline) => Math.Max(RemainingMs(deadline), MinPollReplyMs);

    private async Task<string> CallPageAsync(Func<CoreWebView2, Task<string>> send,
        int timeoutMs = WebViewReplyTimeoutMs, bool mutates = false)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        const int queued = 0, dispatched = 1, expired = 2;
        var state = queued;
        var reply = InvokeOnUiThreadAsync(async () =>
        {
            if (_isDisposed)
                throw new OperationCanceledException(_tabClosed.Token);
            // Claim dispatch before entering WebView2; a timed-out waiter can revoke only queued work.
            if (RemainingMs(deadline) == 0 ||
                Interlocked.CompareExchange(ref state, dispatched, queued) != queued)
                throw new TimeoutException();
            return await send(_webView!);
        });
        try
        {
            return await reply.WaitAsync(TimeSpan.FromMilliseconds(RemainingMs(deadline)), _tabClosed.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException || ex is OperationCanceledException && _isDisposed)
        {
            var sent = Interlocked.CompareExchange(ref state, expired, queued) == dispatched;
            _ = reply.ContinueWith(task => Debug.WriteLine(task.Exception),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            var reason = _isDisposed ? "The browser tab closed" : $"WebView2 did not reply within {timeoutMs} ms";
            var outcome = !sent ? " No page command was sent."
                : mutates ? " The command was sent and may still finish; its outcome is unknown and it was not retried." : "";
            throw new BrowserReplyInterruptedException(reason + "." + outcome);
        }
    }

    private async Task<string> RunOperationAsync(Func<Task<string>> operation)
    {
        try
        {
            return await _operationGate.RunAsync(() =>
            {
                ObjectDisposedException.ThrowIf(_isDisposed, this);
                return operation();
            });
        }
        catch (BrowserReplyInterruptedException ex) { return BrowserActionResult.FromException(ex).ToDisplayText(); }
    }

    private async Task<BrowserActionResult> RunDomActionAsync(
        string operation, string? target = null, string? value = null, int limit = 50, bool preferDialog = true,
        long? probeDeadline = null)
    {
        long targetWaitMs = 0;
        try
        {
            await EnsureInitializedAsync();
            await WaitForActionLockAsync();
            try
            {
                if (operation is "click" or "type" or "clear" or "select")
                {
                    const int targetTimeoutMs = 2500;
                    var targetTimer = Stopwatch.StartNew();
                    var targetDeadline = Environment.TickCount64 + targetTimeoutMs;
                    while (true)
                    {
                        var targetState = await ExecuteDomScriptAsync("probe", target, operation,
                            timeoutMs: PollReplyMs(targetDeadline));
                        if (targetState.Succeeded && targetTimer.ElapsedMilliseconds < targetTimeoutMs) break;
                        if (!targetState.Succeeded && !targetState.Pending)
                            return targetState with { TargetWaitMs = targetTimer.ElapsedMilliseconds };
                        await Task.Delay(Math.Min(100, RemainingMs(targetDeadline)));
                        if (Environment.TickCount64 >= targetDeadline)
                            return BrowserActionResult.Failure("Timeout waiting for a visible, enabled target; no action was executed.")
                                with { TargetWaitMs = targetTimer.ElapsedMilliseconds };
                    }
                    targetWaitMs = targetTimer.ElapsedMilliseconds;
                }
                var result = await ExecuteDomScriptAsync(operation, target, value, limit, preferDialog,
                    probeDeadline is { } end ? PollReplyMs(end) : WebViewReplyTimeoutMs);
                if (operation != "select" || !result.Pending)
                    return result with { TargetWaitMs = targetWaitMs };

                // Opening the dropdown is a side effect: only poll for the option, never re-click the opener.
                var optionTimer = Stopwatch.StartNew();
                var deadline = Environment.TickCount64 + 2500;
                do
                {
                    result = await ExecuteDomScriptAsync("select_option", target, value, timeoutMs: RemainingMs(deadline));
                    if (!result.Pending)
                        return result with { TargetWaitMs = targetWaitMs + optionTimer.ElapsedMilliseconds };
                    await Task.Delay(Math.Min(100, RemainingMs(deadline)));
                } while (Environment.TickCount64 < deadline);
                return BrowserActionResult.Failure("The dropdown opened, but the requested option did not appear before timeout.")
                    with { TargetWaitMs = targetWaitMs + optionTimer.ElapsedMilliseconds };
            }
            finally { _actionLock.Release(); }
        }
        catch (Exception ex) { return BrowserActionResult.FromException(ex); }
    }

    private async Task<BrowserActionResult> ExecuteDomScriptAsync(
        string operation, string? target = null, string? value = null, int limit = 50, bool preferDialog = true,
        int timeoutMs = WebViewReplyTimeoutMs)
    {
        var script = BrowserDomScript.Build(operation, target, value, limit, preferDialog);
        var json = await CallPageAsync(view =>
        {
            if (_isNavigating && operation is "probe" or "ready" or "wait")
                return Task.FromResult("""{"ok":false,"message":"The document is navigating.","pending":true}""");
            return view.ExecuteScriptAsync(script);
        }, timeoutMs, mutates: operation is "click" or "type" or "clear" or "select" or "select_option" or "press" or "fill");
        return BrowserActionResult.FromScript(json);
    }

    private async Task<BrowserActionResult> WaitForDomElementAsync(string target, int timeoutMs)
    {
        var started = Environment.TickCount64;
        var timer = Stopwatch.StartNew();
        var waitMs = Math.Clamp(timeoutMs, 0, 30000);
        var limitMs = waitMs == 0 ? 500 : waitMs;
        var deadline = started + limitMs;
        do
        {
            var result = await RunDomActionAsync("wait", target, probeDeadline: deadline);
            if (result.Succeeded && timer.ElapsedMilliseconds >= limitMs) break;
            if (!result.Pending)
                return result with { TargetWaitMs = Environment.TickCount64 - started };
            if (waitMs == 0) break;
            await Task.Delay(Math.Min(100, RemainingMs(deadline)));
        } while (RemainingMs(deadline) > 0);
        return BrowserActionResult.Failure("Timeout waiting for a visible, enabled target.")
            with { TargetWaitMs = Environment.TickCount64 - started };
    }

    private async Task<BrowserActionResult> WaitForDocumentReadyAsync(int maxWaitMs = 2500, int pollMs = 100)
    {
        var started = Environment.TickCount64;
        var deadline = started + maxWaitMs;
        do
        {
            var result = await RunDomActionAsync("ready", probeDeadline: deadline);
            if (!result.Pending)
                return result with { ElapsedMs = Environment.TickCount64 - started };
            await Task.Delay(Math.Min(pollMs, RemainingMs(deadline)));
        } while (RemainingMs(deadline) > 0);
        return new(false,
            $"Observation: document readiness reached its {Environment.TickCount64 - started} ms limit; the snapshot may still change. " +
            "Completed actions were not retried. The next action waits for its own target.",
            Pending: true, ElapsedMs: Environment.TickCount64 - started);
    }

    private async Task<BrowserActionResult> ExecuteActionAsync(BrowserAutomationStep step)
    {
        var timer = Stopwatch.StartNew();
        var result = await ExecuteActionCoreAsync(step);
        var action = BrowserAutomationBatch.Supports(step.Action) || step.Action == "download" ? step.Action : "unsupported";
        Debug.WriteLine($"Browser action={action}; target_ms={result.TargetWaitMs}; elapsed_ms={timer.ElapsedMilliseconds}; success={result.Succeeded}");
        return result with { ElapsedMs = timer.ElapsedMilliseconds };
    }

    private async Task<BrowserActionResult> ExecuteActionCoreAsync(BrowserAutomationStep step)
    {
        try
        {
            var (action, target, value) = step;
            if (action is "click" or "press" or "scroll" or "clear" or "back")
            {
                if (target?.EndsWith(" quiet", StringComparison.OrdinalIgnoreCase) == true)
                    target = target[..^6].TrimEnd();
                if (string.Equals(value, "quiet", StringComparison.OrdinalIgnoreCase))
                    value = null;
            }
            if (action is "click" or "type" or "select" or "clear" && string.IsNullOrWhiteSpace(target))
                return BrowserActionResult.Failure("This action needs a target.");
            if (action is "type" or "select" or "fill" && value is null)
                return BrowserActionResult.Failure("This action needs a value.");
            if (action == "scroll" && target is not (null or "up" or "down"))
                return BrowserActionResult.Failure("Scroll direction must be up or down.");

            BrowserActionResult result;
            switch (action)
            {
                case "click": case "type": case "select": case "clear": case "fill": case "read_form":
                    result = await RunDomActionAsync(action, target, value);
                    break;
                case "press":
                    result = await RunDomActionAsync("press", target ?? "Enter");
                    break;
                case "wait":
                    result = await WaitForDomElementAsync(target ?? "body", int.TryParse(value, out var ms) ? ms : 10000);
                    break;
                case "scroll":
                    result = BrowserActionResult.FromLegacy(await ScrollCoreAsync(target ?? "down", int.TryParse(value, out var px) ? px : 500));
                    break;
                case "back":
                    result = BrowserActionResult.FromLegacy(await GoBackCoreAsync());
                    break;
                case "download":
                    result = BrowserActionResult.FromLegacy(await WaitForDownloadAsync(target));
                    break;
                case "upload":
                    result = BrowserActionResult.FromLegacy(await UploadFileCoreAsync(target, value));
                    break;
                default:
                    return BrowserActionResult.Failure("Unknown or unsupported browser action.");
            }

            if (!result.Succeeded || action is "read_form" or "wait" or "download")
                return result;
            if (action is "type" or "select" or "fill" or "clear")
            {
                var validation = await RunDomActionAsync("validate_edits", value: action);
                if (!validation.Succeeded)
                    return validation with
                    {
                    Message = validation.SkipObservation ? result.Message + "\nEdit validation did not complete. " + validation.Message
                        : action == "fill" ? validation.Message : result.Message + "\n" + validation.Message,
                    TargetWaitMs = result.TargetWaitMs
                    };
            }
            return result;
        }
        catch (Exception ex) { return BrowserActionResult.FromException(ex); }
    }
}
#endif
