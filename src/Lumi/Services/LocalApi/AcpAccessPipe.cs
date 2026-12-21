using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Avalonia.Threading;

namespace Lumi.Services.LocalApi;

internal sealed record AcpAccessRequest(string? Name, string? Title, bool Interactive)
{
    public string? Name { get; init; } = DisplayText(Name);
    public string? Title { get; init; } = DisplayText(Title);

    private static string? DisplayText(string? value) =>
        value is { Length: <= 100 } && !string.IsNullOrWhiteSpace(value)
        && !value.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format)
            ? value.Trim() : null;
}

internal sealed record AcpAccessReply(int Port, string? Token, string? Error = null);

/// <summary>
/// Bootstrap without an API key or an open HTTP port. The pipe stays open for the lifetime
/// of one adapter. Only a short-lived grant crosses it, never the editor's ACP stream.
/// </summary>
internal sealed class AcpAccessPipe : IDisposable
{
    private static string Name => SingleInstanceCoordinator.CurrentPipeName + ".acp";
    private const PipeOptions Options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
    private readonly NamedPipeClientStream _pipe;
    private readonly Task _closed;

    private AcpAccessPipe(NamedPipeClientStream pipe, AcpAccessReply access)
    {
        _pipe = pipe;
        Access = access;
        _closed = WaitForEndAsync(pipe, CancellationToken.None);
    }

    public AcpAccessReply Access { get; }
    public bool IsOpen => !_closed.IsCompleted;
    public void Dispose() => _pipe.Dispose();

    public static async Task<AcpAccessPipe> ConnectAsync(AcpAccessRequest request, CancellationToken ct)
    {
        var pipe = new NamedPipeClientStream(".", Name, PipeDirection.InOut, Options);
        try
        {
            await pipe.ConnectAsync(2000, ct);
            await WriteAsync(pipe, request, LocalChatJson.Default.AcpAccessRequest, ct);
            var reply = await ReadAsync(pipe, LocalChatJson.Default.AcpAccessReply, ct);
            if (reply.Token is not { Length: > 0 } || reply.Port is < 1 or > 65535)
                throw new LocalApiException(401, "auth_required", reply.Error ?? "Choose Connect to Lumi first.");
            return new(pipe, reply);
        }
        catch (Exception ex) when (ex is TimeoutException or UnauthorizedAccessException or IOException or InvalidDataException)
        {
            pipe.Dispose();
            throw new LocalApiException(401, "auth_required", "Open Lumi Desktop, then choose Connect to Lumi.");
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    internal delegate Task<AcpAccessReply> Authorize(
        AcpAccessRequest request, AcpLauncher? launcher, Action disconnect, CancellationToken lifetime);

    public static async Task ListenAsync(Authorize authorize, CancellationToken shutdown)
    {
        while (!shutdown.IsCancellationRequested)
        {
            var pipe = new NamedPipeServerStream(Name, PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, Options);
            try { await pipe.WaitForConnectionAsync(shutdown).ConfigureAwait(false); }
            catch
            {
                pipe.Dispose();
                throw;
            }
            _ = ServeAsync(pipe, authorize, shutdown);
        }
    }

    private static async Task ServeAsync(NamedPipeServerStream pipe, Authorize authorize, CancellationToken shutdown)
    {
        using var server = pipe;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        var monitor = Task.CompletedTask;
        try
        {
            lifetime.CancelAfter(TimeSpan.FromSeconds(10));
            var request = await ReadAsync(pipe, LocalChatJson.Default.AcpAccessRequest, lifetime.Token);
            lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
            monitor = WatchDisconnectAsync(pipe, lifetime);
            var launcher = await AcpLauncher.IdentifyAsync(pipe, lifetime.Token);
            var reply = await Dispatcher.UIThread.InvokeAsync(() =>
                authorize(request, launcher, pipe.Dispose, lifetime.Token));
            await WriteAsync(pipe, reply, LocalChatJson.Default.AcpAccessReply, lifetime.Token);
            if (reply.Token is not null)
                await monitor;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or JsonException or InvalidDataException)
        {
            Trace.TraceWarning("[ACP] Access connection closed: {0}", ex.Message);
        }
        finally
        {
            await lifetime.CancelAsync();
            await monitor;
        }
    }

    private static async Task WatchDisconnectAsync(Stream pipe, CancellationTokenSource lifetime)
    {
        await WaitForEndAsync(pipe, lifetime.Token);
        await lifetime.CancelAsync();
    }

    private static async Task WaitForEndAsync(Stream pipe, CancellationToken ct)
    {
        try { _ = await pipe.ReadAsync(new byte[1], ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { /* The other end closed. */ }
    }

    private static async Task<T> ReadAsync<T>(Stream pipe, JsonTypeInfo<T> type, CancellationToken ct)
    {
        var size = new byte[sizeof(int)];
        await pipe.ReadExactlyAsync(size, ct);
        var length = BitConverter.ToInt32(size);
        if (length is < 1 or > 4096)
            throw new InvalidDataException("Invalid ACP access message length.");
        var buffer = new byte[length];
        await pipe.ReadExactlyAsync(buffer, ct);
        return JsonSerializer.Deserialize(buffer, type) ?? throw new JsonException();
    }

    private static async Task WriteAsync<T>(Stream pipe, T message, JsonTypeInfo<T> type, CancellationToken ct)
    {
        var buffer = JsonSerializer.SerializeToUtf8Bytes(message, type);
        await pipe.WriteAsync(BitConverter.GetBytes(buffer.Length), ct);
        await pipe.WriteAsync(buffer, ct);
    }
}
