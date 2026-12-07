using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;
using Lumi.Mobile.Services;

namespace Lumi.Mobile.Browser;

/// <summary>
/// Takes a photo from the web app: a mobile browser opens the phone's camera for a file input that asks to
/// capture an image, and the photo comes back as a picked file would, held by the page until it is read.
/// </summary>
internal sealed class BrowserPhotoCapture : IPhotoCapture
{
    // Desktop browsers have no camera handoff for a file input; there it would only be a second file picker.
    public bool IsAvailable { get; } = BrowserInterop.CanTakePhoto();

    public async Task<CapturedPhoto?> TakePhotoAsync()
    {
        if (await BrowserInterop.TakePhoto() is not { } file)
            return null;

        try
        {
            var size = (long)file.GetPropertyAsDouble("size");
            return new CapturedPhoto(
                file.GetPropertyAsString("name") ?? "photo.jpg",
                size,
                () => Task.FromResult<Stream>(new BrowserFileStream(file, size)),
                file.Dispose);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }
}

/// <summary>
/// Reads a file the page holds a slice at a time, each copied by the page straight into managed memory, so the
/// photo is never held twice while it is read. The browser reads files only asynchronously.
/// </summary>
internal sealed class BrowserFileStream(JSObject file, long length) : Stream
{
    private long _position;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => length;

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var count = (int)Math.Min(buffer.Length, length - _position);
        if (count <= 0)
            return 0;
        if (!MemoryMarshal.TryGetArray<byte>(buffer, out var segment))
            throw new NotSupportedException("The page copies a file only into array-backed memory.");

        var read = await BrowserInterop.ReadFileInto(file, _position, segment[..count]);
        _position += read;
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("The browser reads files only asynchronously.");

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
