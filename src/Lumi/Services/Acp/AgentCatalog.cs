using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services.Discover;

namespace Lumi.Services.Acp;

/// <summary>An agent people can connect.</summary>
/// <param name="Package">What to run on this computer; null when its maker has nothing for it.</param>
internal sealed record AgentOffer(string Id, string Name, string Description, string? Version, string? Website, string? Terms, AgentPackage? Package);

/// <summary>Files to download, or a package that another program, such as Node.js, downloads and runs.</summary>
/// <param name="Command">A file among them, or else that program.</param>
internal sealed record AgentPackage(
    string Command, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string>? Environment, Uri? Archive, string? Checksum)
{
    /// <summary>The program it needs, when that isn't on this computer.</summary>
    public string? Missing => Archive is null && !CommandLocator.IsAvailable(Command) ? Command : null;
}

/// <summary>
/// The agents people can connect, from the public ACP registry or their maker's release feed.
/// Lumi keeps what it downloads among its own data.
/// </summary>
internal sealed class AgentCatalog(HttpClient? http = null)
{
    public const string Claude = "claude", Gemini = "antigravity", Grok = "grok";
    private const string Registry = "https://cdn.agentclientprotocol.com/registry/v1/latest/registry.json";
    private static readonly HttpClient SharedHttp = CreateHttp();
    private readonly HttpClient _http = http ?? SharedHttp;

    private static string Home => Path.Combine(DataStore.AppDirectory, "agents");

    // As the registry names them. The others can run what is for the last one.
    private static string[] Platforms
    {
        get
        {
            var system = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "darwin" : "linux";
            var isArm = RuntimeInformation.OSArchitecture == Architecture.Arm64;
            return isArm && system != "linux" ? [system + "-aarch64", system + "-x86_64"] : [system + (isArm ? "-aarch64" : "-x86_64")];
        }
    }

    /// <summary>What an agent is called in Lumi. Its maker's name for the program says less to most people.</summary>
    public static string NameOf(string id) => id switch { Claude => "Claude", Gemini => "Gemini", Grok => "Grok Build (Cursor)", _ => id };

    /// <summary>The program that is downloaded for it, or null when that has the agent's name.</summary>
    public static string? ProgramOf(string id) => id switch { Claude => "Claude Code", Gemini => "Google Antigravity", Grok => "Grok Build", _ => null };

    public async Task<IReadOnlyList<AgentOffer>> ReadAsync(CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var registry = JsonNode.Parse(await _http.GetStringAsync(Registry, limit.Token).ConfigureAwait(false));
        // Copilot is what Lumi runs on already.
        return [.. (registry?["agents"] as JsonArray ?? []).Where(static agent => (string?)agent?["id"] is { Length: > 0 } id
            && !id.Contains(':') && id is not ("github-copilot-cli" or Grok)).Select(static agent => Read(agent!))];
    }

    // The registry's grok-build and cursor are the two legacy CLIs. The unified release has its own
    // version pointer (Windows waits for signing) and publishes the digest of the executable itself.
    public async Task<AgentOffer> ReadGrokAsync(CancellationToken ct)
    {
        const string feed = "https://x.ai/cli/unified/";
        const string terms = "https://x.ai/legal/terms-of-service";
        var platform = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : OperatingSystem.IsLinux() ? "linux" : null;
        var arch = RuntimeInformation.OSArchitecture switch { Architecture.Arm64 => "aarch64", Architecture.X64 => "x86_64", _ => null };
        if (platform is null || arch is null)
            return new(Grok, NameOf(Grok), "", null, null, terms, null);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        var version = (await _http.GetStringAsync(feed + (OperatingSystem.IsWindows() ? "latest-windows" : "latest"), limit.Token)
            .ConfigureAwait(false)).Trim();
        if (!Version.TryParse(version, out var release) || release is not { Major: >= 2, Build: >= 0, Revision: -1 } || release.ToString() != version)
            throw new InvalidDataException(Loc.Get("AgentConnect_BadDownload", NameOf(Grok)));
        var suffix = OperatingSystem.IsWindows() ? ".exe" : "";
        var url = $"{feed}agent-host-{version}-{platform}-{arch}{suffix}";
        var checksum = (await _http.GetStringAsync(url + ".sha256", limit.Token).ConfigureAwait(false)).Trim().Split((char[]?)null, 2)[0];
        if (checksum.Length != 64 || !checksum.All(char.IsAsciiHexDigit))
            throw new InvalidDataException(Loc.Get("AgentConnect_BadDownload", NameOf(Grok)));
        return new(Grok, NameOf(Grok), "", version, "https://docs.grok.com/build/whats-new", terms,
            new("grok" + suffix, GrokBuild.Arguments, null, new(url), checksum));
    }

    internal static AgentOffer Read(JsonNode agent)
    {
        var id = (string)agent["id"]! switch { "claude-acp" => Claude, "antigravity-acp" => Gemini, var other => other };
        var files = agent["distribution"]?["binary"];
        var package = Platforms.Select(platform => ReadFiles(files?[platform])).FirstOrDefault(static found => found is not null)
            ?? (id == Claude && OperatingSystem.IsWindows() ? ClaudeOnWindows(files) : null)
            ?? ReadPackage(agent["distribution"]?["npx"], "npx", "-y") ?? ReadPackage(agent["distribution"]?["uvx"], "uvx");
        return new(id, id is Claude or Gemini ? NameOf(id) : (string?)agent["name"] ?? id, (string?)agent["description"] ?? "", (string?)agent["version"],
            (string?)agent["website"] ?? (string?)agent["repository"], (string?)agent["license_url"], package);
    }

    private static AgentPackage? ReadFiles(JsonNode? files) =>
        (string?)files?["cmd"] is { Length: > 0 } command && Uri.TryCreate((string?)files["archive"], UriKind.Absolute, out var archive)
        && archive.Scheme == Uri.UriSchemeHttps
            ? new(command, ReadList(files["args"]), ReadMap(files["env"]), archive, (string?)files["sha256"]) : null;

    private static AgentPackage? ReadPackage(JsonNode? package, string runner, params string[] arguments) =>
        (string?)package?["package"] is { Length: > 0 } name
            ? new(runner, [.. arguments, name, .. ReadList(package["args"])], ReadMap(package["env"]), null, null) : null;

    // Its maker publishes a Windows build with the others, but the registry leaves it out.
    private static AgentPackage? ClaudeOnWindows(JsonNode? files)
    {
        if ((string?)files?["darwin-x86_64"]?["archive"] is not { } other)
            return null;
        var name = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "windows-arm64" : "windows-x64";
        return new("claude-agent-acp.exe", [], null, new(other.Replace("darwin-x64", name)), null);
    }

    private static string[] ReadList(JsonNode? list) => [.. (list as JsonArray ?? []).Select(static item => (string?)item).OfType<string>()];
    internal static Dictionary<string, string>? ReadMap(JsonNode? map) =>
        (map as JsonObject)?.ToDictionary(static item => item.Key, static item => (string?)item.Value ?? "");

    /// <summary>Puts an agent on this computer, and says how to run it.</summary>
    /// <param name="progress">How much of the download is there, of how much, in bytes.</param>
    public async Task<AgentConnection> InstallAsync(AgentOffer offer, IProgress<(long Done, long? Total)>? progress, CancellationToken ct)
    {
        var package = offer.Package ?? throw new PlatformNotSupportedException(Loc.Get("AgentConnect_NoBuild", offer.Name));
        var connection = new AgentConnection(offer.Id, offer.Name, package.Command, package.Arguments, offer.Version, package.Environment);
        if (package.Archive is not { } archive)
            return connection;

        var folder = Path.Combine(Home, offer.Id, offer.Version ?? "latest");
        var command = Path.GetFullPath(package.Command, folder);
        connection = connection with { Command = command };
        // It only gets there whole.
        if (File.Exists(command))
            return connection;
        var draft = Directory.CreateDirectory(Path.Combine(Home, ".new-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var name = Uri.UnescapeDataString(Path.GetFileName(archive.AbsolutePath));
            var file = Path.Combine(Directory.CreateDirectory(Path.Combine(draft, "download")).FullName, "archive");
            await DownloadAsync(archive, file, package.Checksum ?? await ReadReleaseChecksumAsync(archive, name, ct).ConfigureAwait(false), progress, ct)
                .ConfigureAwait(false);
            var files = Directory.CreateDirectory(Path.Combine(draft, "files")).FullName;
            var isWhole = await UnpackAsync(file, name, files, package.Command, ct).ConfigureAwait(false);
            var unpacked = Path.GetFullPath(package.Command, files);
            if (!isWhole || !unpacked.StartsWith(files + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !File.Exists(unpacked))
                throw new InvalidDataException(Loc.Get("AgentConnect_BadDownload", offer.Name));
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(unpacked, File.GetUnixFileMode(unpacked) | UnixFileMode.UserExecute);
            Directory.CreateDirectory(Path.GetDirectoryName(folder)!);
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
            Directory.Move(files, folder);
            return connection;
        }
        finally
        {
            Delete(draft);
        }
    }

    private async Task DownloadAsync(Uri source, string file, string? checksum, IProgress<(long, long?)>? progress, CancellationToken ct)
    {
        using var response = await _http.GetAsync(source, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var output = File.Create(file))
        {
            var buffer = new byte[1 << 17];
            var (done, told) = (0L, 0L);
            for (int read; (read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0;)
            {
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                done += read;
                // A bar has to have reached what it was told before.
                if (done != total && Environment.TickCount64 - told < 500)
                    continue;
                told = Environment.TickCount64;
                progress?.Report((done, total));
            }
        }
        if (checksum is not null && !string.Equals(checksum, Convert.ToHexString(hash.GetHashAndReset()), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(Loc.Get("AgentConnect_WrongChecksum"));
    }

    // GitHub has a checksum of every file in a release.
    private async Task<string?> ReadReleaseChecksumAsync(Uri archive, string name, CancellationToken ct)
    {
        if (archive is not { Host: "github.com", Segments: [_, var owner, var repository, "releases/", "download/", var tag, _] })
            return null;
        var release = JsonNode.Parse(await _http.GetStringAsync($"https://api.github.com/repos/{owner}{repository}releases/tags/{tag.TrimEnd('/')}", ct).ConfigureAwait(false));
        var digest = (string?)(release?["assets"] as JsonArray)?.FirstOrDefault(asset => (string?)asset?["name"] == name)?["digest"];
        return digest?.StartsWith("sha256:", StringComparison.Ordinal) == true ? digest["sha256:".Length..] : null;
    }

    private static async Task<bool> UnpackAsync(string file, string name, string folder, string command, CancellationToken ct)
    {
        if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            await ZipFile.ExtractToDirectoryAsync(file, folder, ct).ConfigureAwait(false);
        else if (name.Contains(".tar.", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)
                 || name.EndsWith(".tbz2", StringComparison.OrdinalIgnoreCase))
        {
            // Every system has this, and it reads each kind of compression. On Windows another one on the PATH takes "C:" for a computer.
            using var tar = Process.Start(new ProcessStartInfo(OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "tar.exe") : "tar")
            {
                UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "-xf", file, "-C", folder }
            })!;
            await tar.WaitForExitAsync(ct).ConfigureAwait(false);
            // On Windows it also fails at a link, which most users may not make there, after it unpacked the rest.
            return tar.ExitCode == 0 || OperatingSystem.IsWindows();
        }
        else
        {
            // The program itself.
            var target = Path.GetFullPath(command, folder);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Move(file, target);
        }
        return true;
    }

    /// <summary>
    /// Deletes the versions that were replaced or disconnected, and downloads cut short. Only as Lumi starts, when no chat
    /// still finishes on one of them.
    /// </summary>
    public static void DeleteUnused(IEnumerable<AgentConnection> connections)
    {
        if (!Directory.Exists(Home))
            return;
        var used = connections.Select(static connection => Path.Combine(Home, connection.Id, connection.Version ?? "latest"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var agent in Directory.GetDirectories(Home))
            foreach (var folder in Path.GetFileName(agent).StartsWith('.') ? [agent] : Directory.GetDirectories(agent))
                if (!used.Contains(folder))
                    Delete(folder);
    }

    private static void Delete(string folder)
    {
        try
        {
            // Out of the way in one go: half of one that something still uses would look like a download that is there.
            var gone = Path.Combine(Home, ".old-" + Guid.NewGuid().ToString("N"));
            Directory.Move(folder, gone);
            Directory.Delete(gone, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("[Agents] Couldn't delete {0}: {1}", folder, ex.Message);
        }
    }

    private static HttpClient CreateHttp()
    {
        // A download takes as long as it takes, and can be cancelled.
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Lumi", "1"));
        return client;
    }
}
