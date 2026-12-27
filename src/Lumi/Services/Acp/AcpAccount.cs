using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Lumi.Localization;

namespace Lumi.Services.Acp;

/// <summary>A way to sign in to an agent, in the agent's words.</summary>
/// <param name="Arguments">What its command takes to do it in a terminal; null when the agent only has to be asked, and opens a page itself.</param>
internal sealed record AcpSignInMethod(string Id, string Name, string Description, string[]? Arguments, IReadOnlyDictionary<string, string>? Environment);

/// <summary>The account an agent works with, asked for outside any chat. The agent has it: Lumi sees no password or token.</summary>
internal sealed class AcpAccount : IAsyncDisposable
{
    private readonly AcpAgentService _agent;
    private readonly AcpConnection _connection;
    private bool _tells;

    private AcpAccount(AcpAgentService agent)
    {
        _agent = agent;
        _connection = new(agent.Start(Path.GetTempPath(), asksAboutEverything: false), static (_, _) => { }, static (_, _) => Task.FromResult<JsonNode?>(null), static () => { });
    }

    public IReadOnlyList<AcpSignInMethod> Methods { get; private set; } = [];
    public bool CanSignOut { get; private set; }

    public static async Task<AcpAccount> OpenAsync(AcpAgentService agent, CancellationToken ct)
    {
        await agent.ConnectAsync(ct).ConfigureAwait(false);
        var account = new AcpAccount(agent);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromMinutes(2)); // The first start of a package downloads it.
            var capabilities = agent.ClientCapabilities();
            capabilities["auth"] = new JsonObject { ["terminal"] = true };
            var answer = await account._connection.RequestAsync("initialize", new()
            {
                ["protocolVersion"] = 1, ["clientCapabilities"] = capabilities, ["clientInfo"] = new JsonObject { ["name"] = "lumi", ["version"] = "1" }
            }, limit.Token).ConfigureAwait(false);
            if ((int?)answer["protocolVersion"] != 1 || (bool?)answer["agentCapabilities"]?["mcpCapabilities"]?["http"] != true)
                throw new InvalidDataException(Loc.Get("AgentConnect_Unsupported"));
            var auth = answer["agentCapabilities"]!["auth"];
            account._tells = auth?["status"] is JsonObject;
            account.CanSignOut = auth?["logout"] is JsonObject;
            // The other kind takes a key from the environment Lumi runs in, which is there or isn't.
            account.Methods = [.. (answer["authMethods"] as JsonArray ?? []).Where(method => (string?)method?["type"] is null or "agent" or "terminal"
                    && (string?)method?["id"] is { } id && !agent.UnofferedSignIns.Contains(id))
                .Select(static method => new AcpSignInMethod((string)method!["id"]!, (string?)method["name"] ?? (string)method["id"]!,
                    ((string?)method["description"])?.Trim() ?? "",
                    (string?)method["type"] == "terminal" ? [.. (method["args"] as JsonArray ?? []).Select(static item => (string)item!)] : null,
                    (string?)method["type"] == "terminal" ? AgentCatalog.ReadMap(method["env"]) : null))
                .Where(static method => method.Environment?.Keys.All(IsLoginVariable) != false)];
            return account;
        }
        catch (Exception ex)
        {
            // Its end also tells what it said last, which is all there is about a program that isn't an agent.
            await account.DisposeAsync().ConfigureAwait(false);
            throw ex switch
            {
                OperationCanceledException when !ct.IsCancellationRequested => new TimeoutException(Loc.Get("Discover_TimedOut"), ex),
                _ when account._connection.WasUnreadable => new InvalidDataException(Loc.Get("AgentConnect_Unsupported"), ex),
                IOException => new InvalidOperationException($"{Loc.Get("AgentConnect_Stopped", agent.Name)}\n{account._connection.Complaints}".TrimEnd(), ex),
                _ => ex
            };
        }
    }

    /// <summary>Who is signed in. Null when nobody is, and empty when the agent doesn't tell: it may still ask for it when a session opens.</summary>
    public async Task<string?> ReadAsync(CancellationToken ct)
    {
        if (!_tells)
            return "";
        var status = await _connection.RequestAsync("auth/status", [], ct).ConfigureAwait(false);
        if ((string?)status["state"] == "unauthenticated")
            return null;
        var account = (status["accounts"] as JsonArray)?.FirstOrDefault();
        return string.Join(" · ", new[] { (string?)account?["email"], (string?)account?["label"] }.Where(static part => !string.IsNullOrWhiteSpace(part)));
    }

    // A terminal method can configure the login, not program lookup, runtimes or network trust.
    private static bool IsLoginVariable(string key)
    {
        var name = key.ToUpperInvariant();
        return Regex.IsMatch(name, @"\A[A-Z_][A-Z0-9_]*\z")
            && !name.StartsWith("LD_", StringComparison.Ordinal) && !name.StartsWith("DYLD_", StringComparison.Ordinal)
            && !name.EndsWith("_PROXY", StringComparison.Ordinal)
            && name is not ("PATH" or "PATHEXT" or "COMSPEC" or "SHELL" or "ENV" or "BASH_ENV" or "NODE_OPTIONS"
                or "NODE_PATH" or "NODE_EXTRA_CA_CERTS" or "PYTHONPATH" or "PYTHONHOME" or "DOTNET_STARTUP_HOOKS"
                or "SSL_CERT_FILE" or "SSL_CERT_DIR");
    }

    /// <summary>Signs in on the agent's own page or in its own terminal.</summary>
    public async Task SignInAsync(AcpSignInMethod method, Task confirmed, CancellationToken ct)
    {
        if (method.Arguments is not { } arguments)
        {
            await _connection.RequestAsync("authenticate", new() { ["methodId"] = method.Id }, ct).ConfigureAwait(false);
            return;
        }
        using var terminal = _agent.OpenTerminal(arguments, method.Environment);
        if (terminal is not null)
        {
            await terminal.WaitForExitAsync(ct).ConfigureAwait(false);
            if (terminal.ExitCode != 0)
                throw new InvalidOperationException($"{Loc.Get("AgentConnect_Stopped", _agent.Name)} {Loc.Get("Jobs_ResultExitCodeValue", terminal.ExitCode)}");
            return;
        }

        // Desktop terminal emulators can detach. The user can confirm even if this process cached the old account.
        while (await Task.WhenAny(confirmed, Task.Delay(TimeSpan.FromSeconds(1.5), ct)).ConfigureAwait(false) != confirmed)
        {
            ct.ThrowIfCancellationRequested();
            if (_tells && await ReadAsync(ct).ConfigureAwait(false) is not null)
                return;
        }
    }

    public Task SignOutAsync(CancellationToken ct) => _connection.RequestAsync("logout", [], ct);

    public ValueTask DisposeAsync() => _connection.DisposeAsync();
}
