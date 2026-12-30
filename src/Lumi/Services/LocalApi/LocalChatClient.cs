using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace Lumi.Services.LocalApi;

/// <summary>The CLI and the stdio agent are ordinary clients of the same local HTTP API.</summary>
internal sealed class LocalChatClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly int _port;
    private readonly string? _token;
    private AcpAccessPipe? _access;

    public LocalChatClient()
    {
        var port = LocalChatServer.DefaultPort;
        if (Environment.GetEnvironmentVariable("LUMI_API_PORT") is { Length: > 0 } value
            && (!int.TryParse(value, out port) || port is < 1 or > 65535))
            throw new ArgumentException("LUMI_API_PORT must be a valid port number.");

        _port = port;
        _token = Environment.GetEnvironmentVariable("LUMI_API_TOKEN");
        _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public async Task ConnectAgentAsync(AcpAccessRequest request, CancellationToken ct)
    {
        if (_access is { IsOpen: true } || (_access is null && !request.Interactive && !string.IsNullOrEmpty(_token)))
            return;
        _access?.Dispose();
        _access = await AcpAccessPipe.ConnectAsync(request, ct);
    }

    public void Dispose()
    {
        _access?.Dispose();
        _http.Dispose();
    }

    public Task<LocalSessionResult> OpenAsync(LocalChatRequest request, Action<LocalChatUpdate>? replay, CancellationToken ct)
        => SendAsync(replay is null ? "sessions" : "sessions/load",
            JsonSerializer.Serialize(request, LocalChatJson.Default.LocalChatRequest), LocalChatJson.Default.LocalSessionResult,
            replay, ct);

    public Task<LocalSessionResult> SessionAsync(string action, LocalSessionRequest request, CancellationToken ct)
        => SendAsync($"sessions/{action}", JsonSerializer.Serialize(request, LocalChatJson.Default.LocalSessionRequest),
            LocalChatJson.Default.LocalSessionResult, null, ct);

    public Task<LocalChatReply> AskAsync(LocalChatRequest request, Action<LocalChatUpdate>? update,
        CancellationToken ct, Task? cancel = null)
        => SendAsync("chats", JsonSerializer.Serialize(request, LocalChatJson.Default.LocalChatRequest),
            LocalChatJson.Default.LocalChatReply, update, ct, cancel);

    private async Task<T> SendAsync<T>(string path, string json, JsonTypeInfo<T> resultType,
        Action<LocalChatUpdate>? update, CancellationToken ct, Task? cancel = null) where T : class
    {
        using var response = await PostAsync(path, json, update is not null, ct);
        await using var body = await response.Content.ReadAsStreamAsync(ct);
        if (update is null)
            return await JsonSerializer.DeserializeAsync(body, resultType, ct)
                ?? throw new InvalidDataException("Lumi returned no reply.");

        using var reader = new StreamReader(body, Encoding.UTF8);
        Guid? turnId = null;
        while (true)
        {
            var read = reader.ReadLineAsync(ct).AsTask();
            if (cancel is not null && turnId is { } id && await Task.WhenAny(cancel, read) == cancel)
            {
                // Keep consuming the original stream through the acknowledged stop.
                using var stopped = await PostAsync("cancel", new JsonObject { ["turnId"] = id }.ToJsonString(), false, ct);
                cancel = null;
            }
            if (await read is not { } line)
                throw new IOException("Lumi disconnected before completing the request.");
            if (!line.StartsWith("data: ", StringComparison.Ordinal))
                continue;
            using var document = JsonDocument.Parse(line.AsMemory(6));
            var item = document.RootElement;
            switch (item.GetProperty("type").GetString())
            {
                case "result":
                    return item.Deserialize(resultType) ?? throw new InvalidDataException("Lumi returned no reply.");
                case "error":
                    throw Error(item, item.TryGetProperty("status", out var status) ? status.GetInt32() : 500);
                default:
                    var progress = item.Deserialize(LocalChatJson.Default.LocalChatUpdate)!;
                    turnId ??= progress.TurnId;
                    update(progress);
                    break;
            }
        }
    }

    private async Task<HttpResponseMessage> PostAsync(string path, string json, bool stream, CancellationToken ct)
    {
        var access = _access;
        if (access is { IsOpen: false })
            throw new LocalApiException(401, "auth_required", "Reconnect to Lumi Desktop.");
        var token = access?.Access.Token ?? _token;
        if (string.IsNullOrEmpty(token))
            throw new LocalApiException(401, "unauthorized",
                "Set LUMI_API_TOKEN to a key from Lumi > Settings > Permissions > Programmatic access.");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{access?.Access.Port ?? _port}/{path}")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (stream)
            request.Headers.Accept.Add(new("text/event-stream"));
        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.IsSuccessStatusCode)
            return response;

        using (response)
        using (var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct)))
            throw Error(document.RootElement, (int)response.StatusCode);
    }

    private static LocalApiException Error(JsonElement body, int status) => new(status,
        body.TryGetProperty("code", out var code) ? code.GetString()! : status == 401 ? "unauthorized" : "request_failed",
        body.GetProperty("error").GetString()!);
}
