using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lumi.Localization;

namespace Lumi.Services.Acp;

/// <summary>An error the agent answered a request with.</summary>
internal sealed class AcpException(int code, string message) : InvalidOperationException(message)
{
    public const int SignInRequired = -32000;
    public const int NotFound = -32002;
    public int Code => code;
}

/// <summary>The agent's process has ended. What failed never reached it, so it can be done again in a new one.</summary>
internal sealed class AcpClosedException(string message, Exception? inner = null) : InvalidOperationException(message, inner);

/// <summary>
/// JSON-RPC over the agent's standard input and output. One reader delivers its messages in order and never
/// waits for an answer, so the agent can ask for approval, and take another message, while a prompt runs.
/// </summary>
internal sealed class AcpConnection : IAsyncDisposable
{
    private static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(2);
    private static readonly ConcurrentDictionary<Process, Lazy<Task>> OpenProcesses = new();

    static AcpConnection()
    {
        // Closing a surface starts disposal without waiting. At process exit, finish those releases
        // together with any agent still open for a sign-in, model list or AI feature.
        AppDomain.CurrentDomain.ProcessExit += static (_, _) =>
        {
            try
            {
                Task.WhenAll(OpenProcesses.Values.Select(static end => end.Value))
                    .WaitAsync(ExitGrace + TimeSpan.FromSeconds(1)).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException or Win32Exception or AggregateException)
            {
                Trace.TraceWarning("[ACP] Could not close all agents on exit: {0}", ex.Message);
            }
        };
    }

    private readonly Process _process;
    private readonly Action<string, JsonNode?> _notified;
    private readonly Func<string, JsonNode?, Task<JsonNode?>> _requested;
    private readonly ConcurrentDictionary<int, (TaskCompletionSource<JsonNode> Answer, Action<JsonNode>? Answered)> _replies = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Lazy<Task> _ended;
    private readonly Queue<string> _complaints = [];
    private volatile Exception? _closed;
    private int _nextId;

    /// <param name="requested">Answers the agent's own requests; null means Lumi doesn't support that method.</param>
    /// <param name="exited">The agent's process is over, whoever ended it.</param>
    public AcpConnection(Process process, Action<string, JsonNode?> notified, Func<string, JsonNode?, Task<JsonNode?>> requested, Action exited)
    {
        _process = process;
        _notified = notified;
        _requested = requested;
        _ended = new(EndAsync);
        OpenProcesses[process] = _ended;
        process.ErrorDataReceived += (_, line) =>
        {
            lock (_complaints)
            {
                // What npx says about itself comes last, and would hide why the agent it runs stopped.
                if (!string.IsNullOrWhiteSpace(line.Data) && !line.Data.StartsWith("npm notice", StringComparison.Ordinal))
                    _complaints.Enqueue(line.Data.Trim());
                if (_complaints.Count > 4)
                    _complaints.Dequeue();
            }
        };
        process.BeginErrorReadLine();
        // .NET tells of this under a lock that disposing of the process needs too.
        process.Exited += (_, _) => Task.Run(exited);
        process.EnableRaisingEvents = true;
        _ = Task.Run(ReadAsync);
    }

    public bool IsOpen => _closed is null && !_process.HasExited;

    /// <summary>What the agent said was something else than this protocol.</summary>
    public bool WasUnreadable => _closed is InvalidDataException;

    /// <summary>The last lines the program wrote for people rather than for Lumi.</summary>
    public string Complaints
    {
        get
        {
            lock (_complaints)
                return ToolDisplayHelper.NormalizeDisplayText(string.Join('\n', _complaints))!;
        }
    }

    public async Task<JsonNode> RequestAsync(string method, JsonObject parameters, CancellationToken ct, Action<JsonNode>? answered = null) =>
        await (await SendAsync(method, parameters, ct, answered).ConfigureAwait(false)).WaitAsync(ct).ConfigureAwait(false);

    /// <summary>Returns once the agent has been sent the request, with the reply still to come.</summary>
    /// <param name="ct">Gives up on sending it.</param>
    /// <param name="answered">Takes the result in its place among the agent's messages, before any that follow it.</param>
    public async Task<Task<JsonNode>> SendAsync(string method, JsonObject parameters, CancellationToken ct, Action<JsonNode>? answered = null)
    {
        var id = Interlocked.Increment(ref _nextId);
        var reply = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
        _replies[id] = (reply, answered);
        await WriteAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters, ["id"] = id
        }, ct).ConfigureAwait(false);
        return reply.Task;
    }

    public Task NotifyAsync(string method, JsonObject parameters, CancellationToken ct) =>
        WriteAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters }, ct);

    private async Task ReadAsync()
    {
        Exception closed = new EndOfStreamException(Loc.Status_ConnectionFailedShort);
        try
        {
            while (await _process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
                if (!string.IsNullOrWhiteSpace(line))
                    Dispatch(JsonNode.Parse(line)!);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            closed = ex;
        }
        catch (Exception ex)
        {
            // What the agent says next can't be trusted to match what it was asked.
            Trace.TraceWarning("[ACP] The agent sent a message Lumi can't read: {0}", ex.Message);
            closed = new InvalidDataException(Loc.Get("AgentRuntime_Incompatible"), ex);
        }
        finally
        {
            _closed = closed;
            foreach (var (reply, _) in _replies.Values)
                if (reply.TrySetException(closed))
                    _ = reply.Task.Exception; // Nobody may be waiting for it any more.
        }
    }

    private void Dispatch(JsonNode message)
    {
        if ((string?)message["method"] is { } method)
        {
            if (message["id"] is { } request)
                _ = AnswerAsync(method, message["params"], request.DeepClone());
            else
                try
                {
                    _notified(method, message["params"]);
                }
                catch (Exception ex)
                {
                    // One update Lumi can't make sense of isn't worth the agent's work.
                    Trace.TraceWarning("[ACP] Skipped a {0} Lumi can't read: {1}", method, ex.Message);
                }
        }
        // A late reply to an abandoned request has nobody waiting for it.
        else if (_replies.TryRemove(message["id"]!.GetValue<int>(), out var reply))
        {
            if (message["error"] is { } error)
            {
                reply.Answer.TrySetException(new AcpException((int?)error["code"] ?? 0,
                    (string?)error["message"] ?? Loc.Status_ConnectionFailedShort));
                return;
            }
            try
            {
                var result = message["result"] ?? new JsonObject();
                reply.Answered?.Invoke(result);
                reply.Answer.TrySetResult(result);
            }
            catch (Exception ex)
            {
                reply.Answer.TrySetException(ex);
            }
        }
    }

    private async Task AnswerAsync(string method, JsonNode? parameters, JsonNode id)
    {
        var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id };
        try
        {
            if (await _requested(method, parameters).ConfigureAwait(false) is { } result)
                reply["result"] = result;
            else
                reply["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not supported" };
        }
        catch (Exception ex)
        {
            reply["error"] = new JsonObject { ["code"] = -32603, ["message"] = ex.Message };
        }

        try
        {
            await WriteAsync(reply, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The agent left before hearing the answer; its reader reports that.
        }
    }

    private async Task WriteAsync(JsonObject message, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_closed is { } closed)
                throw new EndOfStreamException(closed.Message, closed);

            // Cancelling the wait alone would leave the write running. End the reader instead.
            using var stop = ct.Register(() => _ = _ended.Value);
            var input = _process.StandardInput;
            await input.WriteLineAsync(message.ToJsonString()).ConfigureAwait(false);
            await input.FlushAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        catch (IOException ex) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(null, ex, ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Ends the agent's process. Everyone who asks waits for it, so its session isn't opened again before.</summary>
    public ValueTask DisposeAsync() => new(_ended.Value);

    private async Task EndAsync()
    {
        _closed ??= new EndOfStreamException(Loc.Status_ConnectionFailedShort);
        try
        {
            if (!_writeLock.Wait(0))
            {
                // Closing a StreamWriter during a write can strand it. Break a full pipe at the other end first.
                if (!_process.HasExited)
                    _process.Kill(entireProcessTree: true);
                await _writeLock.WaitAsync().ConfigureAwait(false);
            }
            try
            {
                _process.StandardInput.Close();
            }
            finally
            {
                _writeLock.Release();
            }
            await _process.WaitForExitAsync().WaitAsync(ExitGrace).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or InvalidOperationException)
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        finally
        {
            OpenProcesses.TryRemove(_process, out _);
            _process.Dispose();
        }
    }
}
