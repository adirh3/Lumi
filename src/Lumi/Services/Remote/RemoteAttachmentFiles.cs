using System.Text.RegularExpressions;
using Lumi.Models;
using Lumi.Remote.Protocol;

namespace Lumi.Services.Remote;

internal static partial class RemoteAttachmentFiles
{
    internal readonly record struct Entry(string Path, string? DisplayName = null)
    {
        // Desktop attachments are recorded separately. Older and current phone sends carry upload
        // references in the message body, so only Lumi's own upload paths are eligible there.
        public bool IsMobileUpload => DisplayName is not null;

        public bool TryResolve(out string path) =>
            TryResolveLocalPath(Path, out path)
            && (!OperatingSystem.IsWindows() || !path.AsSpan(2).Contains(':'))
            && (!IsMobileUpload || IsUploadPath(path));
    }

    public static IEnumerable<Entry> Enumerate(ChatMessage message, IReadOnlyList<RemoteAttachment> mobileFiles)
    {
        foreach (var path in message.Attachments)
            yield return new Entry(path ?? "");

        foreach (var file in mobileFiles)
            if (!message.Attachments.Contains(file.Path))
                yield return new Entry(file.Path, file.FileName);
    }

    public static bool TryResolveLocalPath(string target, out string path)
    {
        path = "";
        try
        {
            if (Uri.TryCreate(target, UriKind.Absolute, out var uri))
            {
                if (!uri.IsFile || uri.IsUnc || !string.IsNullOrEmpty(uri.Host))
                    return false;
                target = uri.LocalPath;
            }

            if (!Path.IsPathFullyQualified(target))
                return false;

            var fullPath = Path.GetFullPath(target);
            if (fullPath.StartsWith("//", StringComparison.Ordinal)
                || OperatingSystem.IsWindows() && fullPath.StartsWith(@"\\", StringComparison.Ordinal))
                return false;

            path = fullPath;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsUploadPath(string path)
    {
        var deviceFolder = Path.GetDirectoryName(path);
        return deviceFolder is not null
            && string.Equals(Path.GetDirectoryName(deviceFolder), LumiRemoteServer.GetMobileUploadRoot(),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            && DeviceFolderPattern().IsMatch(Path.GetFileName(deviceFolder))
            && UploadNamePattern().IsMatch(Path.GetFileName(path));
    }

    // Inspect parents before the file so paths introduced by a junction/symlink are never read.
    public static bool IsRegularUpload(FileInfo file) =>
        file.Directory is { Parent: { } root } directory
        && IsNotLink(root) && IsNotLink(directory) && IsNotLink(file);

    private static bool IsNotLink(FileSystemInfo item) => (item.Attributes & FileAttributes.ReparsePoint) == 0;

    [GeneratedRegex(@"\Adevice-[0-9a-f]{24}\z")]
    private static partial Regex DeviceFolderPattern();

    [GeneratedRegex(@"\A[0-9]{8}-[0-9]{6}-[0-9a-f]{12}(?:\.[a-z0-9]{1,16})?\z")]
    private static partial Regex UploadNamePattern();
}
