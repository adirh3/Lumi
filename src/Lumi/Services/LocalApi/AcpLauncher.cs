using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using Lumi.Services.Discover;

namespace Lumi.Services.LocalApi;

/// <summary>Only the OS can tell us what launched our adapter. ACP clientInfo is a display hint, not proof.</summary>
internal sealed record AcpLauncher(string Executable, string Fingerprint)
{
    public static async Task<AcpLauncher?> IdentifyAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        if (Environment.ProcessPath is not { } self
            || !string.Equals(Path.GetFileNameWithoutExtension(self), "Lumi", StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            var pid = PeerProcessId(pipe.SafePipeHandle);
            if (pid <= 0)
                return null;
            using var adapter = Process.GetProcessById(pid);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(adapter.MainModule?.FileName, self, comparison))
                return null;

            // Zed can launch an agent through a single non-interactive system shell. Never
            // remember the shell itself or search arbitrary ancestors for a matching name.
            var started = adapter.StartTime;
            for (var depth = 0; depth < 2; depth++)
            {
                if (await ParentAsync(pid, ct) is not int parentId || parentId <= 1)
                    return null;
                pid = parentId;
                using var parent = Process.GetProcessById(pid);
                if (parent.StartTime > started || parent.MainModule?.FileName is not { } path || !Path.IsPathFullyQualified(path))
                    return null;
                var name = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
                if (name is "cmd" or "powershell" or "pwsh" or "bash" or "dash" or "sh" or "zsh" or "fish" or "nu")
                {
                    started = parent.StartTime;
                    continue;
                }

                // A shared interpreter or terminal identifies no particular client.
                if (name is "node" or "nodejs" or "dotnet" or "java" or "javaw" or "ruby" or "deno" or "bun" or "electron"
                    or "explorer" or "windowsterminal" or "openconsole" or "conhost" or "terminal" or "iterm2"
                    or "gnome-terminal-server" or "konsole" or "xterm"
                    || name.StartsWith("python", StringComparison.Ordinal))
                    return null;

                await using var image = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var hash = await SHA256.HashDataAsync(image, ct);
                return parent.HasExited || adapter.HasExited ? null : new(path, Convert.ToHexString(hash));
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception
                                    or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Trace.TraceWarning("[ACP] Could not identify the launching application: {0}", ex.Message);
        }
        return null;
    }

    private static int PeerProcessId(SafePipeHandle handle)
    {
        if (OperatingSystem.IsWindows())
            return GetNamedPipeClientProcessId(handle, out var pid) ? pid : 0;

        // Unix named pipes are domain sockets. Linux SO_PEERCRED returns pid/uid/gid;
        // macOS LOCAL_PEERPID returns just the pid.
        var linux = OperatingSystem.IsLinux();
        var credentials = new int[linux ? 3 : 1];
        var size = credentials.Length * sizeof(int);
        return getsockopt(handle, linux ? 1 : 0, linux ? 17 : 2, credentials, ref size) == 0 && size >= sizeof(int)
            ? credentials[0] : 0;
    }

    private static async Task<int?> ParentAsync(int pid, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
            return GitProcesses.ReadWindowsParent(pid);

        using var ps = Process.Start(new ProcessStartInfo("/bin/ps")
        {
            ArgumentList = { "-p", pid.ToString(System.Globalization.CultureInfo.InvariantCulture), "-o", "ppid=" },
            UseShellExecute = false,
            RedirectStandardOutput = true,
        });
        if (ps is null)
            return null;
        var output = await ps.StandardOutput.ReadToEndAsync(ct);
        await ps.WaitForExitAsync(ct);
        return ps.ExitCode == 0 && int.TryParse(output, out var parent) ? parent : null;
    }

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle handle, out int processId);

    [DllImport("libc")]
    private static extern int getsockopt(SafePipeHandle socket, int level, int option, [Out] int[] value, ref int length);
}
