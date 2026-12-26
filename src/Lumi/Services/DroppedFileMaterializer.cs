using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Input;
using Avalonia.Platform.Storage;

namespace Lumi.Services;

/// <summary>
/// Resolves dropped or pasted <see cref="IStorageItem"/> entries to local file paths, materializing
/// virtual files (such as Outlook emails/attachments, ZIP archive entries, or async shell drops)
/// into a per-drop directory under Lumi's app-data folder so they remain readable by the chat and
/// Copilot SDK.
/// </summary>
internal static partial class DroppedFileMaterializer
{
    private const int MaxFileNameStemLength = 120;
    private const int StreamCopyBufferSize = 81920;

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>Persistent per-profile folder for files materialized from virtual drags or pastes.</summary>
    internal static string DroppedFilesDirectory => Path.Combine(DataStore.AppDirectory, "dropped-files");

    internal sealed record CollectedDrop(
        List<string> LocalPaths,
        List<IStorageFile> VirtualFiles,
        Func<Task<List<string>>>? AsyncFallback = null)
    {
        public bool HasAnyWork => LocalPaths.Count > 0 || VirtualFiles.Count > 0 || AsyncFallback is not null;
    }

    /// <summary>
    /// Returns true when <paramref name="dataTransfer"/> advertises file data that Lumi can drop
    /// onto a chat (including Windows legacy ANSI <c>FileGroupDescriptor</c> + <c>FileContents</c>).
    /// </summary>
    internal static bool HasDroppableFiles(IDataTransfer dataTransfer)
    {
        if (dataTransfer.Formats.Contains(DataFormat.File))
            return true;

#if WINDOWS
        if (OperatingSystem.IsWindows())
            return HasAnsiVirtualFileFormats(dataTransfer);
#endif

        return false;
    }

    /// <summary>
    /// Synchronously inspects <paramref name="dataTransfer"/> during a drop event. On Windows, native
    /// OLE wrappers are inspected directly before enumerating <see cref="IDataTransfer.Items"/> so
    /// Avalonia's <c>OleVirtualFileData</c> cannot prematurely start/end
    /// <c>IDataObjectAsyncCapability</c> or mutate <c>SetAsyncMode</c> on sources it cannot read
    /// (such as Classic Outlook <c>TYMED_ISTORAGE</c> or New Outlook async <c>CF_HDROP</c>).
    /// </summary>
    internal static CollectedDrop CollectDrop(IDataTransfer dataTransfer, string? baseDirectory = null)
    {
#if WINDOWS
        if (OperatingSystem.IsWindows() && HasDroppableFiles(dataTransfer))
        {
            var nativeDataObject = TryUnwrapNativeDataObject(dataTransfer);
            if (nativeDataObject != IntPtr.Zero)
                return TryCollectFromNativeDataObject(nativeDataObject, baseDirectory ?? DroppedFilesDirectory);
        }
#endif

        var localPaths = new List<string>();
        var virtualFiles = new List<IStorageFile>();

        foreach (var item in dataTransfer.Items)
        {
            if (item.TryGetRaw(DataFormat.File) is not IStorageItem storageItem)
                continue;

            var localPath = storageItem.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(localPath) && (File.Exists(localPath) || Directory.Exists(localPath)))
            {
                localPaths.Add(localPath);
            }
            else if (storageItem is IStorageFile storageFile)
            {
                virtualFiles.Add(storageFile);
            }
            else
            {
                storageItem.Dispose();
            }
        }

        return new CollectedDrop(localPaths, virtualFiles);
    }

    /// <summary>The files a paste brings, as paths on this computer. None when it holds something else.</summary>
    internal static async Task<List<string>> CollectPasteAsync(IAsyncDataTransfer dataTransfer)
    {
        var paths = new List<string>();
        var virtualFiles = new List<IStorageFile>();
        foreach (var file in await dataTransfer.TryGetFilesAsync() ?? [])
        {
            var path = file.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path) && (File.Exists(path) || Directory.Exists(path)))
                paths.Add(path);
            else if (file is IStorageFile storageFile)
                virtualFiles.Add(storageFile);
            else
                file.Dispose();
        }

        if (virtualFiles.Count > 0)
            paths.AddRange(await MaterializeStorageFilesAsync(virtualFiles));
        return paths;
    }

    /// <summary>
    /// Materializes a batch of virtual <see cref="IStorageFile"/> instances into a unique drop
    /// directory on a background thread and disposes every file (including on cancellation or setup
    /// errors) so asynchronous shell operations always complete cleanly.
    /// </summary>
    internal static Task<List<string>> MaterializeStorageFilesAsync(
        IReadOnlyList<IStorageFile> files,
        string? baseDirectory = null,
        CancellationToken cancellationToken = default)
    {
        if (files.Count == 0)
            return Task.FromResult(new List<string>());

        var targetBase = baseDirectory ?? DroppedFilesDirectory;
        // Do not pass cancellationToken to Task.Run: if already cancelled, the body must still run
        // its finally block so every virtual IStorageFile is disposed cleanly.
        return Task.Run(() => MaterializeStorageFilesCoreAsync(files, targetBase, cancellationToken));
    }

    private static async Task<List<string>> MaterializeStorageFilesCoreAsync(
        IReadOnlyList<IStorageFile> files,
        string baseDirectory,
        CancellationToken cancellationToken)
    {
        string? dropDirectory = null;
        var writtenPaths = new List<string>(files.Count);
        var nextIndexToDispose = 0;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            dropDirectory = CreateDropDirectory(baseDirectory);

            for (var i = 0; i < files.Count; i++)
            {
                var file = files[i];
                string? destinationPath = null;
                var fileCompleted = false;

                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    destinationPath = GetUniqueDestinationPath(dropDirectory, file.Name);
                    await using var sourceStream = await file.OpenReadAsync().ConfigureAwait(false);
                    await using (var destinationStream = new FileStream(
                        destinationPath,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None,
                        StreamCopyBufferSize,
                        useAsync: true))
                    {
                        await sourceStream.CopyToAsync(destinationStream, StreamCopyBufferSize, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    writtenPaths.Add(destinationPath);
                    fileCompleted = true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Debug.WriteLine($"[Drop] Failed to materialize virtual file '{file.Name}': {ex.Message}");
                }
                finally
                {
                    if (!fileCompleted && destinationPath is not null)
                        TryDeleteFile(destinationPath);

                    file.Dispose();
                    nextIndexToDispose = i + 1;
                }
            }
        }
        finally
        {
            for (var i = nextIndexToDispose; i < files.Count; i++)
                files[i].Dispose();

            if (dropDirectory is not null && writtenPaths.Count == 0)
                TryDeleteDirectory(dropDirectory);
        }

        return writtenPaths;
    }

    /// <summary>
    /// Produces a safe, cross-platform leaf file name from an untrusted descriptor or storage item name.
    /// </summary>
    internal static string SanitizeFileName(string? rawName, string fallbackName = "attachment")
    {
        var name = rawName ?? string.Empty;
        var nulIndex = name.IndexOf('\0');
        if (nulIndex >= 0)
            name = name[..nulIndex];

        name = name.Trim();

        // Replace path separators and invalid filename characters rather than splitting on '/',
        // because email subjects routinely contain slashes (e.g. "Q4/Q5", "11/30 sync") while
        // traversal inputs like "..\..\evil.msg" become a harmless flat leaf name.
        Span<char> buffer = name.Length <= 512 ? stackalloc char[name.Length] : new char[name.Length];
        var invalidChars = Path.GetInvalidFileNameChars();
        for (var i = 0; i < name.Length; i++)
        {
            var ch = name[i];
            var isInvalid = ch < 0x20
                || ch is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*'
                || Array.IndexOf(invalidChars, ch) >= 0;
            buffer[i] = isInvalid ? '_' : ch;
        }

        var sanitized = new string(buffer).Trim().TrimEnd('.', ' ');
        if (string.IsNullOrWhiteSpace(sanitized) || sanitized is "." or "..")
            return fallbackName;

        var extension = Path.GetExtension(sanitized);
        var stem = Path.GetFileNameWithoutExtension(sanitized).TrimEnd('.', ' ');

        // Guard against extensions that are unreasonably long or just a trailing dot.
        if (extension.Length > 20 || extension == ".")
        {
            stem = sanitized;
            extension = string.Empty;
        }

        if (string.IsNullOrWhiteSpace(stem) || stem is "." or "..")
            stem = fallbackName;

        if (stem.Length > MaxFileNameStemLength)
            stem = stem[..MaxFileNameStemLength].TrimEnd('.', ' ');

        if (string.IsNullOrWhiteSpace(stem))
            stem = fallbackName;

        if (WindowsReservedNames.Contains(stem))
            stem = "_" + stem;

        return stem + extension;
    }

    internal static string CreateDropDirectory(string baseDirectory)
    {
        var folderName = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"[..24];
        var directory = Path.Combine(baseDirectory, folderName);
        Directory.CreateDirectory(directory);
        return directory;
    }

    internal static string GetUniqueDestinationPath(string directory, string? rawFileName)
    {
        var safeName = SanitizeFileName(rawFileName);
        var candidate = Path.Combine(directory, safeName);
        if (!File.Exists(candidate))
            return candidate;

        var stem = Path.GetFileNameWithoutExtension(safeName);
        var extension = Path.GetExtension(safeName);
        for (var counter = 2; counter < 10_000; counter++)
        {
            var numbered = Path.Combine(directory, $"{stem} ({counter}){extension}");
            if (!File.Exists(numbered))
                return numbered;
        }

        return Path.Combine(directory, $"{stem}-{Guid.NewGuid():N}{extension}");
    }

    internal static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch
        {
            // Ignore best-effort cleanup failures.
        }
    }

    internal static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Ignore best-effort cleanup failures.
        }
    }
}
