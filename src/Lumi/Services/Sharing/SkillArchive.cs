using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using Lumi.Localization;
using Lumi.Models;

namespace Lumi.Services.Sharing;

/// <summary>A file a skill folder carries, as a relative path with <c>/</c> separators.</summary>
public sealed record SkillBundleFile(string Path, byte[] Content);

/// <summary>
/// Moves whole skill folders in and out of Lumi: as a <c>.zip</c>, as the file bundle a <c>lumi2.</c>
/// code carries, or as a folder on disk. Everything read from outside is held in memory and checked
/// before a byte is written: paths must stay inside the folder (no <c>..</c>, no absolute or drive
/// paths), links are refused, hidden entries are skipped, and the number of files and the bytes they
/// expand to are capped while reading, so a crafted archive can neither escape nor exhaust the disk.
/// Nothing read here is ever run.
/// </summary>
public static class SkillArchive
{
    /// <summary>A pack may carry several skills, each within <see cref="SkillLibrary.MaxImportFiles"/>.</summary>
    public const int MaxFiles = 4 * SkillLibrary.MaxImportFiles;

    /// <summary>Every file of every skill in one archive, decompressed.</summary>
    public const long MaxTotalBytes = 4 * SkillLibrary.MaxImportBytes;

    public const string ZipExtension = ".zip";

    private const int MaxPathLength = 400;
    private const byte BundleVersion = 1;

    // A fixed timestamp keeps the same skill producing the same zip.
    private static readonly DateTimeOffset ZipTimestamp = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly HashSet<string> ExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".app", ".bash", ".bat", ".bin", ".cjs", ".cmd", ".com", ".cpl", ".csh", ".dll", ".dylib", ".exe",
        ".fish", ".hta", ".jar", ".js", ".jse", ".ksh", ".lnk", ".mjs", ".msi", ".msp", ".php", ".pl", ".ps1",
        ".psd1", ".psm1", ".py", ".pyc", ".pyw", ".rb", ".reg", ".scr", ".sh", ".so", ".ts", ".vb", ".vbe",
        ".vbs", ".ws", ".wsf", ".wsh", ".zsh"
    };

    /// <summary>True for scripts and programs: files that could run on this computer if something started them.</summary>
    public static bool IsExecutable(string path)
    {
        var normalized = path.Replace('\\', '/');
        return ExecutableExtensions.Contains(System.IO.Path.GetExtension(normalized))
               || normalized.StartsWith("scripts/", StringComparison.OrdinalIgnoreCase)
               || normalized.StartsWith("bin/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The canonical form of an archive entry's path, or false when the entry must not be extracted:
    /// rooted or drive paths, <c>.</c> or <c>..</c> segments, empty segments, control characters or
    /// <c>:</c> (which also rules out NTFS alternate streams). <paramref name="hidden"/> is set for
    /// paths Lumi skips rather than refuses: dot-prefixed segments and macOS <c>__MACOSX</c> folders.
    /// </summary>
    public static bool TryNormalizePath(string? raw, out string path, out bool hidden)
    {
        path = "";
        hidden = false;
        if (string.IsNullOrEmpty(raw) || raw.Length > MaxPathLength)
            return false;

        var candidate = raw.Replace('\\', '/');
        if (candidate.StartsWith('/') || candidate.Contains(':', StringComparison.Ordinal) || System.IO.Path.IsPathRooted(candidate))
            return false;

        var segments = candidate.Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment is "." or ".." || segment.Trim().Length == 0
                || segment.EndsWith('.') || segment.EndsWith(' ')
                || segment.Any(static ch => char.IsControl(ch) || ch is '<' or '>' or '"' or '|' or '?' or '*'))
                return false;
        }

        hidden = segments.Any(static segment => segment.StartsWith('.'))
                 || segments[0].Equals("__MACOSX", StringComparison.OrdinalIgnoreCase);
        path = string.Join('/', segments);
        return true;
    }

    // ── Folders ────────────────────────────────────────────────────────────

    /// <summary>
    /// Reads a skill folder (its <c>SKILL.md</c> included) into memory, under the import rules of
    /// <see cref="SkillLibrary.TryCollectFolder"/>.
    /// </summary>
    public static bool TryReadFolder(string folder, out IReadOnlyList<SkillBundleFile> files, out string? error)
    {
        files = [];
        if (!SkillLibrary.TryCollectFolder(folder, out var relative, out error))
            return false;

        var read = new List<SkillBundleFile>(relative.Count);
        try
        {
            foreach (var path in relative)
                read.Add(new SkillBundleFile(path, File.ReadAllBytes(System.IO.Path.Combine(folder, path.Replace('/', System.IO.Path.DirectorySeparatorChar)))));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }

        files = read;
        return true;
    }

    /// <summary>The files a library skill holds besides <c>SKILL.md</c>, read into memory.</summary>
    public static bool TryReadSkillFiles(Skill skill, out IReadOnlyList<SkillBundleFile> files, out string? error)
    {
        files = [];
        if (!TryReadFolder(skill.FolderPath, out var all, out error))
            return false;

        files = all.Where(static file => !file.Path.Equals(SkillLibrary.SkillFileName, StringComparison.OrdinalIgnoreCase)).ToList();
        return true;
    }

    /// <summary>
    /// Writes <paramref name="files"/> into a new hidden folder under <paramref name="parent"/> and
    /// returns it. Paths are checked again, so nothing is written outside that folder.
    /// </summary>
    public static string Stage(string parent, IEnumerable<SkillBundleFile> files)
    {
        var staging = System.IO.Path.GetFullPath(System.IO.Path.Combine(parent, $".import-{Guid.NewGuid():N}"));
        Directory.CreateDirectory(staging);
        try
        {
            WriteFiles(staging, files);
            return staging;
        }
        catch
        {
            TryDelete(staging);
            throw;
        }
    }

    /// <summary>Writes files under <paramref name="folder"/>, refusing any path that would leave it.</summary>
    public static void WriteFiles(string folder, IEnumerable<SkillBundleFile> files)
    {
        var root = System.IO.Path.GetFullPath(folder);
        var rootWithSeparator = root.EndsWith(System.IO.Path.DirectorySeparatorChar) ? root : root + System.IO.Path.DirectorySeparatorChar;
        foreach (var file in files)
        {
            if (!TryNormalizePath(file.Path, out var path, out _))
                throw new IOException(string.Format(CultureInfo.CurrentCulture, Loc.Import_ErrorUnsafePath, file.Path));

            var destination = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, path.Replace('/', System.IO.Path.DirectorySeparatorChar)));
            if (!destination.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
                throw new IOException(string.Format(CultureInfo.CurrentCulture, Loc.Import_ErrorUnsafePath, file.Path));

            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(destination)!);
            RejectLinks(root, destination, file.Path);
            File.WriteAllBytes(destination, file.Content);
        }
    }

    /// <summary>
    /// Writing into an existing folder must not follow a link that was already there (a junction or a
    /// symlinked file) out of it.
    /// </summary>
    private static void RejectLinks(string root, string destination, string displayPath)
    {
        for (var current = destination; current.Length > root.Length; current = System.IO.Path.GetDirectoryName(current)!)
        {
            if ((File.Exists(current) || Directory.Exists(current))
                && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException(string.Format(CultureInfo.CurrentCulture, Loc.Skills_ImportLinkRejected, displayPath));
            }
        }
    }

    public static void TryDelete(string? folder)
    {
        try
        {
            if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("[Sharing] Could not delete {0}: {1}", folder, ex.Message);
        }
    }

    // ── Zip ────────────────────────────────────────────────────────────────

    /// <summary>A zip of <paramref name="files"/> in the given order, byte-for-byte the same every time.</summary>
    public static byte[] WriteZip(IEnumerable<SkillBundleFile> files)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8))
        {
            foreach (var file in files)
            {
                var entry = zip.CreateEntry(file.Path, CompressionLevel.Optimal);
                entry.LastWriteTime = ZipTimestamp;
                using var stream = entry.Open();
                stream.Write(file.Content);
            }
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// Reads every file of a zip into memory. Refuses entries that would land outside the archive
    /// (zip-slip), symbolic links, duplicate paths, and archives that hold more than
    /// <see cref="MaxFiles"/> files or expand to more than <see cref="MaxTotalBytes"/> — counted
    /// while inflating, never trusted from the headers. Hidden entries and folders are skipped.
    /// </summary>
    public static bool TryReadZip(Stream stream, out IReadOnlyList<SkillBundleFile> files, out string? error)
    {
        files = [];
        error = null;
        try
        {
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            var read = new List<SkillBundleFile>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                {
                    if (!TryNormalizePath(entry.FullName.TrimEnd('/', '\\'), out _, out _))
                    {
                        error = string.Format(CultureInfo.CurrentCulture, Loc.Import_ErrorUnsafePath, entry.FullName);
                        return false;
                    }

                    continue;
                }

                if (!TryNormalizePath(entry.FullName, out var path, out var hidden))
                {
                    error = string.Format(CultureInfo.CurrentCulture, Loc.Import_ErrorUnsafePath, entry.FullName);
                    return false;
                }

                // Unix zips keep the file mode in the high half of the external attributes.
                var unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
                if (unixMode == 0xA000)
                {
                    error = string.Format(CultureInfo.CurrentCulture, Loc.Skills_ImportLinkRejected, path);
                    return false;
                }

                if (hidden)
                    continue;

                if (!seen.Add(path))
                {
                    error = string.Format(CultureInfo.CurrentCulture, Loc.Import_ErrorUnsafePath, entry.FullName);
                    return false;
                }

                if (read.Count >= MaxFiles)
                {
                    error = TooLarge();
                    return false;
                }

                using var source = entry.Open();
                var content = ReadBounded(source, MaxTotalBytes - total);
                if (content is null)
                {
                    error = TooLarge();
                    return false;
                }

                total += content.Length;
                read.Add(new SkillBundleFile(path, content));
            }

            files = read;
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException or ArgumentException)
        {
            error = string.Format(CultureInfo.CurrentCulture, Loc.Import_ErrorZip, ex.Message);
            return false;
        }
    }

    private static byte[]? ReadBounded(Stream source, long budget)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = source.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (buffer.Length + read > budget)
                return null;
            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    // ── lumi2 bundle ───────────────────────────────────────────────────────

    /// <summary>
    /// The uncompressed bundle a <c>lumi2.</c> code carries: a version byte (1), the file count as a
    /// little-endian uint16, then for each file a uint16 path length, the UTF-8 path, a uint32 data
    /// length and the data. Files are written in the order given, so the same skill encodes the same way.
    /// </summary>
    public static byte[] EncodeBundle(IReadOnlyList<SkillBundleFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count > MaxFiles)
            throw new InvalidOperationException(TooLarge());

        using var buffer = new MemoryStream();
        buffer.WriteByte(BundleVersion);
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(number, (ushort)files.Count);
        buffer.Write(number[..2]);
        foreach (var file in files)
        {
            var path = Encoding.UTF8.GetBytes(file.Path);
            BinaryPrimitives.WriteUInt16LittleEndian(number, (ushort)path.Length);
            buffer.Write(number[..2]);
            buffer.Write(path);
            BinaryPrimitives.WriteUInt32LittleEndian(number, (uint)file.Content.Length);
            buffer.Write(number);
            buffer.Write(file.Content);
        }

        return buffer.ToArray();
    }

    /// <summary>Reads a bundle written by <see cref="EncodeBundle"/>, with the same checks as a zip.</summary>
    public static bool TryDecodeBundle(ReadOnlySpan<byte> data, out IReadOnlyList<SkillBundleFile> files)
    {
        files = [];
        if (data.Length < 3 || data[0] != BundleVersion)
            return false;

        var count = BinaryPrimitives.ReadUInt16LittleEndian(data[1..]);
        if (count > MaxFiles)
            return false;

        var offset = 3;
        long total = 0;
        var read = new List<SkillBundleFile>(count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        try
        {
            for (var i = 0; i < count; i++)
            {
                if (data.Length - offset < 2)
                    return false;
                int pathLength = BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
                offset += 2;
                if (data.Length - offset < pathLength + 4)
                    return false;
                var raw = utf8.GetString(data.Slice(offset, pathLength));
                offset += pathLength;
                var length = BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
                offset += 4;
                if (length > data.Length - offset || (total += length) > MaxTotalBytes)
                    return false;

                // The writer only ever writes canonical, visible paths.
                if (!TryNormalizePath(raw, out var path, out var hidden) || hidden || path != raw || !seen.Add(path))
                    return false;

                read.Add(new SkillBundleFile(path, data.Slice(offset, (int)length).ToArray()));
                offset += (int)length;
            }
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        if (offset != data.Length)
            return false;

        files = read;
        return true;
    }

    // ── Layout ─────────────────────────────────────────────────────────────

    /// <summary>
    /// When every file sits inside one top-level folder (a zipped skill folder, say), the files with
    /// that folder removed from their paths; otherwise the files as they are.
    /// </summary>
    public static IReadOnlyList<SkillBundleFile> StripWrapperFolder(IReadOnlyList<SkillBundleFile> files)
    {
        if (files.Count == 0 || files.Any(static file => !file.Path.Contains('/')))
            return files;

        var first = files[0].Path[..files[0].Path.IndexOf('/')];
        if (files.Any(file => !file.Path.StartsWith(first + "/", StringComparison.OrdinalIgnoreCase)))
            return files;

        return files.Select(file => file with { Path = file.Path[(first.Length + 1)..] }).ToList();
    }

    /// <summary>The bytes <paramref name="files"/> hold, all together.</summary>
    public static long TotalBytes(IEnumerable<SkillBundleFile> files) => files.Sum(static file => (long)file.Content.Length);

    /// <summary>True when a skill with <paramref name="extraFiles"/> besides SKILL.md fits the library's import limits.</summary>
    public static bool FitsLibraryLimits(IReadOnlyList<SkillBundleFile> extraFiles, int skillFileBytes)
        => extraFiles.Count + 1 <= SkillLibrary.MaxImportFiles
           && TotalBytes(extraFiles) + skillFileBytes <= SkillLibrary.MaxImportBytes;

    public static string TooLarge()
        => string.Format(CultureInfo.CurrentCulture, Loc.Skills_ImportTooLarge, SkillLibrary.MaxImportFiles, SkillLibrary.MaxImportBytes / (1024 * 1024));
}
