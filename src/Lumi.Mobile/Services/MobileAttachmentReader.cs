using System.Buffers;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.Services;

internal static class MobileAttachmentReader
{
    // Unknown-size Android providers must not make an arbitrarily large allocation.
    internal static async Task<(MemoryStream Buffer, bool IsTooLarge)> ReadBoundedAsync(
        Stream source,
        int maxBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        if (maxBytes == int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));

        var limit = maxBytes + 1;
        var initialCapacity = Math.Min(64 * 1024, limit);
        var output = new MemoryStream(initialCapacity);
        var rented = ArrayPool<byte>.Shared.Rent(Math.Max(1, initialCapacity));
        try
        {
            while (output.Length < limit)
            {
                var remaining = limit - (int)output.Length;
                var read = await source.ReadAsync(
                    rented.AsMemory(0, Math.Min(rented.Length, remaining)), cancellationToken);
                if (read == 0)
                {
                    output.Position = 0;
                    return (output, false);
                }

                var required = checked((int)output.Length + read);
                if (output.Capacity < required)
                    output.Capacity = (int)Math.Min(limit, Math.Max(required, (long)Math.Max(1, output.Capacity) * 2));
                output.Write(rented, 0, read);
            }

            output.Position = 0;
            return (output, true);
        }
        catch
        {
            output.Dispose();
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }

    internal static string FileTooLargeMessage(string fileName, long? size) =>
        size is { } knownSize
            ? Strings.Get("FileTooLargeKnownSize", fileName, knownSize / (1024 * 1024),
                RemoteProtocol.MaxUploadBytes / (1024 * 1024))
            : Strings.Get("FileTooLargeUnknownSize", fileName, RemoteProtocol.MaxUploadBytes / (1024 * 1024));
}
