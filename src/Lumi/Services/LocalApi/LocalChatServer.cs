using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Lumi.Models;
using Lumi.Services.Remote;

namespace Lumi.Services.LocalApi;

/// <summary>A separate, loopback-only listener. Mobile pairing never authorizes a local client or vice versa.</summary>
internal sealed class LocalChatServer(ChatOrchestrationService chats, int port) : IDisposable
{
    internal const int DefaultPort = 8250;
    private const int BodyLimit = 1024 * 1024;
    private readonly Dictionary<Guid, LocalChatTurn> _active = [];
    private volatile LocalApiKey[] _keys = [];
    private RemoteHttpListener? _listener;

    public int Port => _listener?.Port ?? 0;

    internal static (LocalApiKey Key, string Token) IssueKey(Project? project, Guid? grantId = null)
    {
        var id = grantId ?? Guid.NewGuid();
        var token = $"lumi_{id.ToString("N")[..8]}_{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32))}";
        return (new(id, Digest(token), project?.Id, project?.WorkingDirectory), token);
    }

    private static string Digest(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public void SetKeys(IReadOnlyList<LocalApiKey> keys)
    {
        if (keys.Count > 0 && _listener is null)
        {
            // Consume bounded request bodies before returning errors. Closing a socket with
            // unread request bytes can reset it before the client receives the 401/403.
            var listener = new RemoteHttpListener(HandleAsync, static (_, _, _) => RemoteHttpPreflightResult.Allow(BodyLimit));
            listener.Start(port, loopbackOnly: true);
            _listener = listener;
        }
        _keys = [.. keys];
        foreach (var turn in _active.Values.ToArray())
            if (!keys.Any(key => key.Id == turn.Chat.LocalApiKeyId))
                turn.Cancel(new(401, "unauthorized", "This key was revoked."));

        if (keys.Count == 0)
        {
            _listener?.Dispose();
            _listener = null;
        }
    }

    public void Dispose() => SetKeys([]);

    private LocalApiKey Authorize(RemoteHttpContext context)
    {
        var request = context.Request;
        var host = request.Header("Host");
        if (context.LocalEndPoint is not IPEndPoint endpoint || context.RemoteEndPoint is not IPEndPoint peer || !IPAddress.IsLoopback(peer.Address)
            || (host != $"127.0.0.1:{endpoint.Port}" && host != $"localhost:{endpoint.Port}")
            || request.Header("Origin") is not null || request.Header("Sec-Fetch-Site") is not null)
            throw new LocalApiException(403, "forbidden", "Only local, non-browser clients are allowed.");

        if (request.Header("Authorization") is { } header && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var digest = Encoding.ASCII.GetBytes(Digest(header[7..]));
            foreach (var key in _keys)
                if (CryptographicOperations.FixedTimeEquals(digest, Encoding.ASCII.GetBytes(key.Digest)))
                    return key;
        }
        throw new LocalApiException(401, "unauthorized", "Missing or invalid Lumi API key.");
    }

    private static void ValidateRequest(RemoteHttpRequest request)
    {
        if (request.Method != "POST")
            throw new LocalApiException(405, "invalid_method", "Use POST.");
        if (request.Path is not ("/chats" or "/sessions" or "/cancel" or "/sessions/load" or "/sessions/list"
            or "/sessions/title" or "/sessions/close" or "/sessions/delete" or "/sessions/options" or "/sessions/configure")
            || request.Query.Length != 0)
            throw new LocalApiException(404, "not_found", "Unknown API route.");
        if (!string.Equals(request.Header("Content-Type")?.Split(';')[0].Trim(), "application/json", StringComparison.OrdinalIgnoreCase))
            throw new LocalApiException(400, "invalid_request", "Expected application/json.");
    }

    private async Task<LocalSessionResult> SessionAsync(LocalApiKey key, string path, LocalSessionRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (path == "/sessions/list")
            return chats.ListLocalSessions(key, request.Cwd, request.Cursor);
        if (path == "/sessions/options")
            return new(ConfigOptions: chats.GetLocalOptions(key, request.SessionId, request.Cwd));

        var id = request.SessionId ?? throw new LocalApiException(400, "invalid_request", "Expected a sessionId.");
        switch (path)
        {
            case "/sessions/title":
                return await chats.SetLocalTitleAsync(key, id, request.Title, ct);
            case "/sessions/configure":
                if (request.ConfigId is null || request.Value is null)
                    throw new LocalApiException(400, "invalid_config", "Expected a configId and value.");
                return new(ConfigOptions: await chats.ConfigureLocalSessionAsync(key, id, new(request.ConfigId, request.Value), ct));
            case "/sessions/close":
                await chats.CloseLocalSessionAsync(key, id, ct);
                return new();
            case "/sessions/delete":
                await chats.DeleteLocalSessionAsync(key, id, ct);
                return new();
            default:
                throw new LocalApiException(404, "not_found", "Unknown session operation.");
        }
    }

    private async Task HandleAsync(RemoteHttpContext context, CancellationToken lifetime)
    {
        var request = context.Request;
        context.KeepAlive = false;
        Stream? events = null;
        Guid? sessionId = null;
        try
        {
            var key = Authorize(context);
            ValidateRequest(request);
            if (request.Path.StartsWith("/sessions/", StringComparison.Ordinal) && request.Path != "/sessions/load")
            {
                var command = JsonSerializer.Deserialize(request.Body, LocalChatJson.Default.LocalSessionRequest) ?? throw new JsonException();
                sessionId = command.SessionId;
                var result = await Dispatcher.UIThread.InvokeAsync(() => SessionAsync(key, request.Path, command, lifetime));
                await context.WriteJsonAsync(JsonSerializer.Serialize(result, LocalChatJson.Default.LocalSessionResult), lifetime);
                return;
            }
            if (request.Path == "/cancel")
            {
                using var json = JsonDocument.Parse(request.Body);
                if (json.RootElement.ValueKind != JsonValueKind.Object
                    || !json.RootElement.TryGetProperty("turnId", out var id)
                    || id.ValueKind != JsonValueKind.String || !id.TryGetGuid(out var turnId))
                    throw new LocalApiException(400, "invalid_request", "Expected a turnId.");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_active.TryGetValue(turnId, out var turn) && turn.Chat.LocalApiKeyId == key.Id)
                        turn.Cancel();
                });
                await context.WriteJsonAsync("{}", lifetime);
                return;
            }

            var input = JsonSerializer.Deserialize(request.Body, LocalChatJson.Default.LocalChatRequest);
            var load = request.Path == "/sessions/load";
            var open = request.Path == "/sessions" || load;
            if (input is null || (open ? input.Message is not null : string.IsNullOrWhiteSpace(input.Message)))
                throw new LocalApiException(400, "invalid_request", open ? "Expected session options." : "A message is required.");
            if (load && input.SessionId is null)
                throw new LocalApiException(400, "invalid_request", "Expected a sessionId.");
            if (input.ConfigOptions is not null && (!open || input.Cwd is null))
                throw new LocalApiException(400, "invalid_config", "Supply configOptions only during session setup with a cwd.");

            var chat = await Dispatcher.UIThread.InvokeAsync(() => chats.OpenLocalSessionAsync(key, input, lifetime));
            sessionId = chat.Id;
            if (open)
            {
                var options = input.ConfigOptions is null ? null
                    : await Dispatcher.UIThread.InvokeAsync(() => chats.GetLocalOptions(key, chat.Id, input.Cwd));
                var setup = new LocalSessionResult(SessionId: chat.Id, ConfigOptions: options);
                if (!load)
                {
                    await context.WriteJsonAsync(JsonSerializer.Serialize(setup, LocalChatJson.Default.LocalSessionResult), lifetime);
                    return;
                }
                events = await context.BeginEventStreamAsync(lifetime);
                await foreach (var item in chats.ReplayLocalSessionAsync(key, chat, lifetime))
                    await WriteEventAsync(events, JsonSerializer.Serialize(item, LocalChatJson.Default.LocalChatUpdate), lifetime);
                await WriteEventAsync(events, LocalChatJson.ResultEvent(setup, LocalChatJson.Default.LocalSessionResult), lifetime);
                return;
            }

            using var connection = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            var disconnect = WatchDisconnectAsync(context.Stream, connection);
            try
            {
                var stream = request.Header("Accept") == "text/event-stream";
                using var turn = new LocalChatTurn(chat, input, stream, connection.Token);
                var pending = Dispatcher.UIThread.InvokeAsync(() => RunAsync(key, input, turn));
                if (turn.Updates is { } updates)
                {
                    try
                    {
                        await foreach (var update in updates.ReadAllAsync(connection.Token))
                        {
                            events ??= await context.BeginEventStreamAsync(connection.Token);
                            await WriteEventAsync(events, JsonSerializer.Serialize(update, LocalChatJson.Default.LocalChatUpdate), connection.Token);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
                    {
                        await connection.CancelAsync();
                        await pending;
                        return;
                    }
                }

                var reply = await pending;
                if (events is null)
                    await context.WriteJsonAsync(JsonSerializer.Serialize(reply, LocalChatJson.Default.LocalChatReply), lifetime);
                else
                    await WriteEventAsync(events, reply.AsResultEvent(), lifetime);
            }
            finally
            {
                await connection.CancelAsync();
                await disconnect;
            }
        }
        catch (JsonException)
        {
            await ErrorAsync(new(400, "invalid_request", "Invalid JSON request."));
        }
        catch (LocalApiException error)
        {
            await ErrorAsync(error);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or IOException or ObjectDisposedException))
        {
            Trace.TraceError("[Local API] {0}: {1}", sessionId, ex);
            await ErrorAsync(new(500, "turn_failed", "Could not run the request. Check Lumi's account and chat status."));
        }
        finally
        {
            if (events is not null)
                await context.CompleteEventStreamAsync(events);
        }

        Task ErrorAsync(LocalApiException error)
        {
            var body = new JsonObject { ["type"] = "error", ["code"] = error.Code, ["error"] = error.Message };
            if (events is not null)
                body["status"] = error.Status;
            if (sessionId.HasValue)
                body["sessionId"] = sessionId.Value;
            return events is null
                ? context.WriteJsonAsync(body.ToJsonString(), lifetime, error.Status)
                : WriteEventAsync(events, body.ToJsonString(), lifetime);
        }
    }

    private async Task<LocalChatReply> RunAsync(LocalApiKey key, LocalChatRequest request, LocalChatTurn turn)
    {
        _active.Add(turn.Id, turn);
        try { return await chats.RunLocalTurnAsync(key, request, turn); }
        finally
        {
            _active.Remove(turn.Id);
            turn.CompleteUpdates();
        }
    }

    // No request pipelining: once the body is consumed, EOF means the caller went away,
    // including while a tool or an approval has nothing to write to the response.
    private static async Task WatchDisconnectAsync(Stream stream, CancellationTokenSource connection)
    {
        try { _ = await stream.ReadAsync(new byte[1], connection.Token); }
        catch (OperationCanceledException) when (connection.IsCancellationRequested) { return; }
        catch (IOException) { /* Connection reset. */ }
        await connection.CancelAsync();
    }

    private static async Task WriteEventAsync(Stream stream, string json, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(RemoteHttpListener.ResponseWriteTimeout);
        await stream.WriteAsync(Encoding.UTF8.GetBytes($"data: {json}\n\n"), timeout.Token);
        await stream.FlushAsync(timeout.Token);
    }
}
