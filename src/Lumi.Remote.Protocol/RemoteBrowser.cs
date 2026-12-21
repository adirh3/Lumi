using System.Buffers.Binary;
using System.Net.WebSockets;

namespace Lumi.Remote.Protocol;

/// <summary>One paired device watching one chat. WebSocket text is control, binary is a complete, replaceable JPEG.</summary>
public static class RemoteBrowser
{
    public const string Protocol = "lumi-browser-v1";
    public const string TicketPrefix = "ticket.";
    public const int MaxInputBytes = 32 * 1024;
    public const int MaxStateBytes = 128 * 1024;
    public const int MaxFrameBytes = 2 * 1024 * 1024;
    public const int MaxTabCount = 64;
    public const int FrameHeader = 8;
    public const int HeartbeatSeconds = 6;
    public const int TimeoutSeconds = 20;

    public static void WriteFrameHeader(Span<byte> header, int epoch, int number)
    {
        BinaryPrimitives.WriteInt32LittleEndian(header, epoch);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], number);
    }

    public static (int Epoch, int Number) ReadFrameHeader(ReadOnlySpan<byte> header) =>
        (BinaryPrimitives.ReadInt32LittleEndian(header), BinaryPrimitives.ReadInt32LittleEndian(header[4..]));

    /// <summary>Read one bounded message, including fragments. A trickle of partial frames cannot renew the deadline.</summary>
    public static async ValueTask<(WebSocketMessageType Type, int Length)> ReceiveAsync(
        WebSocket socket, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));
        var length = 0;
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer[length..], timeout.Token).ConfigureAwait(false);
            length += part.Count;
            if (part.MessageType == WebSocketMessageType.Close || part.EndOfMessage)
                return (part.MessageType, length);
            if (length == buffer.Length)
                throw new InvalidDataException("Browser message exceeds the size limit.");
        }
    }
}

public sealed class RemoteBrowserTicket
{
    public string? Ticket { get; init; }
    public string? Error { get; init; }
}

public sealed record RemoteBrowserTab(string Id, string Title);
public sealed record RemoteBrowserSelection(Guid Id, string Quote);
public sealed record RemoteBrowserDownload(Guid Id, string Name, long Length);
public sealed record RemoteBrowserDate(DateOnly? Value, DateOnly? Minimum, DateOnly? Maximum);

public sealed record RemoteBrowserState
{
    public int Epoch { get; init; }
    public string TabId { get; init; } = "";
    public string Address { get; init; } = "";
    public RemoteBrowserTab[] Tabs { get; init; } = [];
    public bool CanGoBack { get; init; }
    public bool CanGoForward { get; init; }
    public bool IsLoading { get; init; }
    public bool Watching { get; init; }
    public bool TakingControl { get; init; }
    public bool InControl { get; init; }
    public bool FitsDevice { get; init; }
    public bool CanFitDevice { get; init; }
    public string? Editor { get; init; }
    /// <summary>Null outside a dropdown. An empty list asks the user to choose on the PC rather than showing a partial list.</summary>
    public string[]? Options { get; init; }
    public RemoteBrowserDate? Date { get; init; }
    public RemoteBrowserSelection? Selection { get; init; }
    public Guid? FileField { get; init; }
    public RemoteBrowserDownload? Download { get; init; }
    public string? Error { get; init; }
}

/// <summary>Only named browser operations. Coordinates are fractions of the displayed page, not screen coordinates.</summary>
public sealed record RemoteBrowserInput
{
    public string Action { get; init; } = "";
    public int Epoch { get; init; }
    public string? TabId { get; init; }
    public int Frame { get; init; }
    public double X { get; init; }
    public double Y { get; init; }
    public double Dx { get; init; }
    public double Dy { get; init; }
    public string? Value { get; init; }
}
