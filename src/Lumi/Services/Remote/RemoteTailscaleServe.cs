using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json;
using Lumi.Localization;

namespace Lumi.Services.Remote;

internal sealed record RemoteTailscaleHttpsState(
    bool IsBusy = false,
    string? Origin = null,
    bool IsManagedByLumi = false,
    bool NeedsAdminEnable = false,
    string? Error = null);

internal sealed class RemoteTailscaleServe(
    Func<IReadOnlyList<string>, CancellationToken, Task<string>>? readCli = null,
    Func<IReadOnlyList<string>, Action, CancellationToken, Task>? hostCli = null,
    Func<bool>? isLinux = null,
    Func<int, bool>? isPortInUse = null) : IAsyncDisposable
{
    internal const string AdminDnsUrl = "https://login.tailscale.com/admin/dns";
    private static readonly Version MinimumLinuxPrivateServeVersion = new(1, 104, 0);
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(15);
    private readonly Func<bool> _isLinux = isLinux ?? OperatingSystem.IsLinux;
    private readonly Func<int, bool> _isPortInUse = isPortInUse ?? IsLocalTcpPortInUse;
    private readonly object _gate = new();
    private CancellationTokenSource? _operation;
    private bool _operationIsEnable;
    private int _managedPort;
    private int _drainingPort;
    private Task _worker = Task.CompletedTask;
    private bool _disposed;
    private RemoteTailscaleHttpsState _state = new();

    public RemoteTailscaleHttpsState State => Volatile.Read(ref _state);
    public event Action? StateChanged;

    public Task CheckAsync(int httpPort, bool enable = false)
    {
        Task worker;
        lock (_gate)
        {
            if (_disposed)
                return Task.CompletedTask;
            if (_operation is not null)
            {
                if (!enable || _operationIsEnable)
                    return Task.CompletedTask;
                // Supersede an in-flight passive discovery check when an explicit enable is requested.
                _operation.Cancel();
            }

            var previous = _worker;
            var operation = new CancellationTokenSource();
            _operation = operation;
            _operationIsEnable = enable;
            Volatile.Write(ref _state, State with { IsBusy = true, Error = null });
            worker = _worker = RunAsync(httpPort, enable, operation, previous);
        }
        StateChanged?.Invoke();
        return worker;
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_operation is null && State == new RemoteTailscaleHttpsState())
                return;
            var operation = _operation;
            _operation = null;
            _operationIsEnable = false;
            if (_managedPort > 0)
            {
                _drainingPort = _managedPort;
                _managedPort = 0;
            }
            operation?.Cancel();
            Volatile.Write(ref _state, new RemoteTailscaleHttpsState());
        }
        StateChanged?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        Task worker;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            var operation = _operation;
            _operation = null;
            _operationIsEnable = false;
            _managedPort = 0;
            operation?.Cancel();
            Volatile.Write(ref _state, new RemoteTailscaleHttpsState());
            worker = _worker;
        }

        try
        {
            await worker.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task RunAsync(int httpPort, bool enable, CancellationTokenSource operation, Task previous)
    {
        var ct = operation.Token;
        try
        {
            try
            {
                await previous.ConfigureAwait(false);
            }
            catch
            {
                // The superseded or stopped worker already handled its own outcome.
            }
            ct.ThrowIfCancellationRequested();

            var read = readCli ?? ReadCliAsync;
            using var node = JsonDocument.Parse(await read(["status", "--json", "--peers=false"], ct).ConfigureAwait(false));
            if (!TryReadNode(node.RootElement, out var host, out var certificatesEnabled, out var daemonVersion))
                throw new InvalidOperationException(Loc.Get("Remote_TailscaleHttpsStartFailed"));
            if (_isLinux() && !IsLinuxServeVersionSafe(daemonVersion))
                throw new InvalidOperationException(Loc.Get("Remote_TailscaleHttpsUpdateRequired"));
            if (!certificatesEnabled)
            {
                Publish(operation, new(NeedsAdminEnable: true));
                return;
            }

            var drainingPort = Interlocked.Exchange(ref _drainingPort, 0);
            JsonDocument? serve = null;
            try
            {
                JsonElement[] routes = [];
                var maxAttempts = drainingPort > 0 ? 10 : 1;
                for (var attempt = 0; attempt < maxAttempts; attempt++)
                {
                    serve?.Dispose();
                    serve = JsonDocument.Parse(await read(["serve", "status", "--json"], ct).ConfigureAwait(false));
                    routes = ReadServeConfigs(serve.RootElement).ToArray();
                    if (drainingPort <= 0)
                        break;
                    var drainingPortText = drainingPort.ToString(CultureInfo.InvariantCulture);
                    var stillClosing = ObjectProperty(serve.RootElement, "Foreground").Values
                        .Any(fg => ObjectProperty(fg, "TCP").ContainsKey(drainingPortText))
                        || _isPortInUse(drainingPort);
                    if (!stillClosing || attempt == maxAttempts - 1)
                        break;
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }

                var existing = FindPrivateOrigin(routes, host, httpPort);
                if (existing is not null || !enable)
                {
                    Publish(operation, new(Origin: existing));
                    return;
                }

                // Serve must not intercept the native Android and browser HTTP endpoint on the tailnet.
                var httpsPort = httpPort == 8443 ? 9443 : 8443;
                var portText = httpsPort.ToString(CultureInfo.InvariantCulture);
                if (routes.Any(route => ObjectProperty(route, "TCP").TryGetValue(portText, out _)
                                        || IsPublic(route, host, httpsPort))
                    || _isPortInUse(httpsPort))
                    throw new InvalidOperationException(Loc.Get("Remote_TailscaleHttpsPortInUse", httpsPort));

                var origin = new UriBuilder(Uri.UriSchemeHttps, host, httpsPort).Uri.GetLeftPart(UriPartial.Authority);
                var hostRoute = hostCli ?? HostCliAsync;
                // A foreground session is scoped by Tailscale to this CLI's connection. Ending it
                // needs no global Serve edits, even if somebody changes their own routes meanwhile.
                await hostRoute(["serve", $"--https={portText}", "--yes", $"http://127.0.0.1:{httpPort}"],
                    () => Publish(operation, new(Origin: origin, IsManagedByLumi: true), httpsPort), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                throw new InvalidOperationException(Loc.Get("Remote_TailscaleHttpsStopped"));
            }
            finally
            {
                serve?.Dispose();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException
                                       or JsonException or OperationCanceledException or NetworkInformationException
                                       or PlatformNotSupportedException)
        {
            Trace.TraceWarning($"[Remote] Tailscale HTTPS: {ex.Message}");
            var error = ex switch
            {
                OperationCanceledException => Loc.Get("Remote_TailscaleHttpsTimeout"),
                Win32Exception => Loc.Get("Remote_TailscaleHttpsStartFailed"),
                JsonException => Loc.Get("Remote_TailscaleHttpsVerifyFailed"),
                _ => ex.Message
            };
            Publish(operation, new(Error: error));
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_operation, operation))
                {
                    _operation = null;
                    _operationIsEnable = false;
                    _managedPort = 0;
                }
                operation.Dispose();
            }
        }
    }

    private void Publish(CancellationTokenSource operation, RemoteTailscaleHttpsState state, int managedPort = 0)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(operation, _operation))
                return;
            if (state.IsManagedByLumi)
            {
                _managedPort = managedPort;
            }
            else
            {
                _operation = null;
                _operationIsEnable = false;
                _managedPort = 0;
            }
            Volatile.Write(ref _state, state);
        }
        StateChanged?.Invoke();
    }

    private static bool TryReadNode(
        JsonElement root,
        out string host,
        out bool certificatesEnabled,
        out string? version)
    {
        host = "";
        certificatesEnabled = false;
        version = StringProperty(root, "Version");
        if (StringProperty(root, "BackendState") != "Running")
            return false;
        if (StringProperty(Property(root, "Self"), "DNSName") is not { } dnsName)
            return true;
        host = dnsName.TrimEnd('.').ToLowerInvariant();
        if (Uri.CheckHostName(host) != UriHostNameType.Dns || !host.EndsWith(".ts.net", StringComparison.Ordinal))
            return true;
        var certDomains = Property(root, "CertDomains");
        certificatesEnabled = certDomains.ValueKind == JsonValueKind.Array
            && certDomains.EnumerateArray().Any(domain => domain.ValueKind == JsonValueKind.String
                && string.Equals(domain.GetString()?.TrimEnd('.'), dnsName.TrimEnd('.'), StringComparison.OrdinalIgnoreCase));
        return true;
    }

    internal static bool IsLinuxServeVersionSafe(string? versionText)
    {
        if (string.IsNullOrWhiteSpace(versionText))
            return false;
        var numeric = versionText.Split('-', 2)[0].Trim();
        return Version.TryParse(numeric, out var parsed) && parsed >= MinimumLinuxPrivateServeVersion;
    }

    internal static string? FindPrivateOrigin(JsonElement[] routes, string host, int httpPort)
    {
        foreach (var route in routes)
        foreach (var entry in ObjectProperty(route, "TCP"))
        {
            if (!int.TryParse(entry.Key, NumberStyles.None, CultureInfo.InvariantCulture, out var port)
                || port is <= 0 or > 65535
                || Property(entry.Value, "HTTPS").ValueKind != JsonValueKind.True
                || routes.Any(other => IsPublic(other, host, port)))
                continue;

            var site = Property(Property(route, "Web"), $"{host}:{port}");
            var handlers = ObjectProperty(site, "Handlers");
            // Lumi owns /app/ and /lumi/. Don't adopt a site with overriding paths.
            if (handlers.Count != 1 || !handlers.TryGetValue("/", out var root)
                || !Uri.TryCreate(StringProperty(root, "Proxy"), UriKind.Absolute, out var proxy)
                || proxy.Scheme != Uri.UriSchemeHttp || !proxy.IsLoopback || proxy.Port != httpPort
                || proxy.PathAndQuery != "/" || proxy.UserInfo.Length != 0 || proxy.Fragment.Length != 0)
                continue;
            return new UriBuilder(Uri.UriSchemeHttps, host, port).Uri.GetLeftPart(UriPartial.Authority);
        }
        return null;
    }

    internal static IEnumerable<JsonElement> ReadServeConfigs(JsonElement config)
    {
        if (config.ValueKind != JsonValueKind.Object)
            throw new JsonException("Invalid Tailscale Serve status.");
        yield return config;
        foreach (var (_, foreground) in ObjectProperty(config, "Foreground"))
            yield return foreground;
    }

    private static bool IsPublic(JsonElement route, string host, int port) =>
        Property(Property(route, "AllowFunnel"), $"{host}:{port}").ValueKind == JsonValueKind.True;

    private static JsonElement Property(JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var value) ? value : default;

    private static string? StringProperty(JsonElement json, string name) =>
        Property(json, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static Dictionary<string, JsonElement> ObjectProperty(JsonElement json, string name) =>
        Property(json, name) is { ValueKind: JsonValueKind.Object } value
            ? value.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase)
            : [];

    private static bool IsLocalTcpPortInUse(int port) =>
        IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(listener => listener.Port == port);

    private static Process StartCli(IReadOnlyList<string> args)
    {
        var info = new ProcessStartInfo
        {
            FileName = "tailscale",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        UnixShellPath.ApplyTo(info);
        info.FileName = LumiRemoteServer.ResolveTailscaleExecutable(
            info.FileName,
            OperatingSystem.IsMacOS(),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            File.Exists);
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new InvalidOperationException(Loc.Get("Remote_TailscaleHttpsStartFailed"));
    }

    internal static async Task<string> ReadCliAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CommandTimeout);
        using var process = StartCli(args);
        using var stop = timeout.Token.Register(() => RemoteDevTunnelCli.StopProcess(process));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        await Task.WhenAll(output, error, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
        timeout.Token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
            throw CliFailure(await error.ConfigureAwait(false));
        return await output.ConfigureAwait(false);
    }

    private static async Task HostCliAsync(IReadOnlyList<string> args, Action ready, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CommandTimeout);
        using var process = StartCli(args);
        BindChildToParentLifetime(process);
        EventHandler onProcessExit = (_, _) => RemoteDevTunnelCli.StopProcess(process, entireProcessTree: false);
        AppDomain.CurrentDomain.ProcessExit += onProcessExit;
        using var stop = timeout.Token.Register(() => RemoteDevTunnelCli.StopProcess(process));
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            while (await process.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false) is { } line)
            {
                if (!line.StartsWith("Press Ctrl+C to exit", StringComparison.Ordinal))
                    continue;
                timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                ready();
            }
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                throw CliFailure(await errors.ConfigureAwait(false));
        }
        finally
        {
            AppDomain.CurrentDomain.ProcessExit -= onProcessExit;
            RemoteDevTunnelCli.StopProcess(process, entireProcessTree: false);
            try
            {
                using var exitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(exitTimeout.Token).ConfigureAwait(false);
            }
            catch
            {
            }
            try
            {
                await errors.ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private static InvalidOperationException CliFailure(string detail) =>
        new(Loc.Get("Remote_TailscaleHttpsCliFailed", detail.Trim()));

    internal static bool BindChildToParentLifetime(Process process)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            var job = WindowsKillOnCloseJob.Value;
            if (job == IntPtr.Zero)
                return false;
            return AssignProcessToJobObject(job, process.Handle);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or ObjectDisposedException)
        {
            Trace.TraceWarning($"[Remote] Could not bind Tailscale Serve process lifetime: {ex.Message}");
            return false;
        }
    }

    private static readonly Lazy<IntPtr> WindowsKillOnCloseJob = new(CreateKillOnCloseJob);

    private static IntPtr CreateKillOnCloseJob()
    {
        if (!OperatingSystem.IsWindows())
            return IntPtr.Zero;

        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
            return IntPtr.Zero;

        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            }
        };
        var length = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var buffer = Marshal.AllocHGlobal(length);
        try
        {
            Marshal.StructureToPtr(info, buffer, false);
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, buffer, (uint)length))
            {
                CloseHandle(job);
                return IntPtr.Zero;
            }
            return job;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        IntPtr hJob, int infoType, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
