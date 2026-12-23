using System.Diagnostics;
using System.Text;

namespace Lumi.Mobile.Services;

/// <summary>One entry of the phone's copy, as a listing gives it. <see cref="Tag"/> says what the bytes are a copy of.</summary>
public sealed record PhoneCopyEntry(string Name, string Tag, long Size, DateTimeOffset WrittenAt);

public sealed record PhoneCopyContent(string Tag, byte[] Bytes);

/// <summary>
/// Where a platform keeps the phone's copy of the PC (<see cref="PhoneCopy"/>): named entries inside one scope per
/// pairing. It only stores bytes. Which entries exist, what they mean, how long they stay and when they go is
/// <see cref="PhoneCopy"/>'s, the same on every platform.
/// <para>An entry and its tag are written together, so a tag never describes other bytes. Methods throw when storage
/// fails; the copy then goes on in memory.</para>
/// </summary>
public interface IPhoneCopyStore
{
    /// <summary>Opens a scope for writing and lists its entries without reading them.</summary>
    Task<IReadOnlyList<PhoneCopyEntry>> OpenAsync(string scope);

    Task<PhoneCopyContent?> ReadAsync(string scope, string name);

    Task WriteAsync(string scope, string name, string tag, byte[] content);

    Task DeleteAsync(string scope, IReadOnlyCollection<string> names);

    /// <summary>Removes every scope but this one. Null removes them all, and nothing is written until one is opened again.</summary>
    Task KeepOnlyAsync(string? scope);
}

/// <summary>
/// The copy as files in the app's own folder: Android's, and the simulator's. Reads finish before they return, so the
/// app can show its copy in the first frame; writes leave the calling thread.
/// </summary>
public sealed class FilePhoneCopyStore(string root) : IPhoneCopyStore
{
    private const string PartialExtension = ".partial";
    private const int MaxTagBytes = 1024;

    public Task<IReadOnlyList<PhoneCopyEntry>> OpenAsync(string scope)
    {
        var folder = new DirectoryInfo(FolderOf(scope));
        if (!folder.Exists)
            return Task.FromResult<IReadOnlyList<PhoneCopyEntry>>([]);

        var entries = new List<PhoneCopyEntry>();
        foreach (var file in folder.EnumerateFiles())
        {
            // A write the app didn't live to finish.
            if (file.Extension == PartialExtension)
            {
                file.Delete();
                continue;
            }

            using var stream = file.OpenRead();
            if (ReadTag(stream) is { } tag)
                entries.Add(new PhoneCopyEntry(file.Name, tag, file.Length, file.LastWriteTimeUtc));
        }
        return Task.FromResult<IReadOnlyList<PhoneCopyEntry>>(entries);
    }

    public Task<PhoneCopyContent?> ReadAsync(string scope, string name)
    {
        var path = PathOf(scope, name);
        if (!File.Exists(path))
            return Task.FromResult<PhoneCopyContent?>(null);

        using var stream = File.OpenRead(path);
        if (ReadTag(stream) is not { } tag)
            return Task.FromResult<PhoneCopyContent?>(null);

        var bytes = new byte[stream.Length - stream.Position];
        stream.ReadExactly(bytes);
        return Task.FromResult<PhoneCopyContent?>(new PhoneCopyContent(tag, bytes));
    }

    public Task WriteAsync(string scope, string name, string tag, byte[] content)
    {
        var path = PathOf(scope, name);
        var header = Encoding.UTF8.GetBytes(tag + "\n");
        if (header.Length > MaxTagBytes || tag.Contains('\n', StringComparison.Ordinal))
            throw new ArgumentException("A tag is one short line.", nameof(tag));

        return Task.Run(() =>
        {
            Directory.CreateDirectory(FolderOf(scope));
            var partial = path + PartialExtension;
            using (var stream = File.Create(partial))
            {
                stream.Write(header);
                stream.Write(content);
            }
            File.Move(partial, path, overwrite: true);
        });
    }

    public Task DeleteAsync(string scope, IReadOnlyCollection<string> names) => Task.Run(() =>
    {
        foreach (var name in names)
            File.Delete(PathOf(scope, name));
    });

    public Task KeepOnlyAsync(string? scope) => Task.Run(() =>
    {
        if (!Directory.Exists(root))
            return;

        foreach (var folder in Directory.EnumerateDirectories(root))
        {
            if (scope is null || !string.Equals(Path.GetFileName(folder), scope, StringComparison.Ordinal))
                Directory.Delete(folder, recursive: true);
        }
    });

    private static string? ReadTag(FileStream stream)
    {
        Span<byte> buffer = stackalloc byte[MaxTagBytes];
        var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        var end = buffer[..read].IndexOf((byte)'\n');
        if (end < 0)
        {
            Trace.TraceWarning($"[Mobile] An entry of the phone's copy has no tag: {Path.GetFileName(stream.Name)}");
            return null;
        }

        stream.Position = end + 1;
        return Encoding.UTF8.GetString(buffer[..end]);
    }

    private string FolderOf(string scope) => Path.Combine(root, SafeName(scope));

    private string PathOf(string scope, string name) => Path.Combine(FolderOf(scope), SafeName(name));

    // Names are the copy's own (section names, chat ids), never text from the PC.
    private static string SafeName(string name) =>
        name.Length is > 0 and <= 200 && name.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_')
        && !name.StartsWith('.')
            ? name
            : throw new ArgumentException("Not a name of the phone's copy.", nameof(name));
}
