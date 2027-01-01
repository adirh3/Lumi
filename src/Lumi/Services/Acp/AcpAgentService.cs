using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services.Discover;
using Microsoft.Copilot;

namespace Lumi.Services.Acp;

/// <summary>Per-session CLI arguments or ACP metadata. Null keeps the agent's usual choice.</summary>
internal sealed record AcpLaunch(string[]? Arguments = null, JsonObject? Metadata = null);

internal sealed class AcpResumeUnsupportedException() : NotSupportedException(Loc.Get("AgentRuntime_Incompatible"));

/// <summary>
/// Runs an agent CLI that speaks the Agent Client Protocol. Each session is a process of its own, started in the
/// chat's folder. What the protocol leaves to vendors is described by the properties a vendor's profile sets.
/// </summary>
internal sealed class AcpAgentService : IAgentService
{
    private readonly string _command;
    private readonly string[] _arguments;
    private string _executable;
    private readonly Lock _modelGate = new();
    // A helper is a whole CLI process. Several chats can finish together and each ask for memories and suggestions.
    private readonly SemaphoreSlim _helperSlots = new(2, 2);
    private Task<ModelCatalogSnapshot>? _modelRead;
    private string? _modelSession;

    /// <param name="command">A file, or the name of a program on the PATH.</param>
    public AcpAgentService(string command, params string[] arguments)
    {
        (_command, _executable, _arguments) = (command, command, arguments);
        Catalog = new(ct =>
        {
            // Whoever asks during a read gets what it finds.
            lock (_modelGate)
                return (_modelRead is { IsCompleted: false } ? _modelRead : _modelRead = Task.Run(ReadModelsAsync)).WaitAsync(ct);
        });
    }

    public string Name { get; init; } = "ACP";
    public AgentCapabilities Capabilities { get; init; } = new();

    /// <summary>Holds the chats' connectors, which only borrow their tools to the agent.</summary>
    public IAgentService? ConnectorHost { get; init; }
    public ModelCatalogCache Catalog { get; init; }

    /// <summary>What the agent's process gets on top of Lumi's own environment.</summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }

    /// <summary>Ways to sign in that the agent names, but that take what Lumi has no place for.</summary>
    public string[] UnofferedSignIns { get; init; } = [];

    /// <summary>A sign-in that needs the CLI's own login command instead of its ACP subcommand.</summary>
    public (string Method, string[] Arguments)? TerminalLogin { get; init; }

    /// <summary>The agent's mode that asks before every command, edit and connector call.</summary>
    public string? AskMode { get; init; }

    /// <summary>
    /// The agent's mode that reviews its own actions and asks only about what it won't approve. It knows nothing of the
    /// chat's rules, so it is for chats without any that restrict.
    /// </summary>
    public string? ReviewMode { get; init; }

    /// <summary>The last session came without that mode, as an account or a model may. Chats in Auto-review ask instead.</summary>
    public bool LacksReviewer { get; set; }

    /// <summary>
    /// Arguments that have the agent ask about everything it does, reading included. They hold for the whole process, and
    /// a chat that leaves routine work to the agent's reviewer runs without them. None are needed when
    /// <see cref="PrepareLaunch"/> says it.
    /// </summary>
    public Func<string[]>? AskAboutEverything { get; init; }

    /// <summary>Extensions of ACP that Lumi understands, as the agent is told of them.</summary>
    public Func<JsonObject> ClientCapabilities { get; init; } = static () => [];

    /// <summary>
    /// What the vendor's <c>_meta</c> tells a session, from the agent's capabilities, the instructions, and whether it is to
    /// ask about everything. Without one, and without ACP's own field for them, the instructions go ahead of the first message.
    /// </summary>
    public Func<JsonNode, string, bool, JsonObject?>? DescribeSession { get; init; }

    /// <summary>Before each start: the session's configuration and whether to ask about everything.</summary>
    public Func<SessionOptionsBase, bool, AcpLaunch>? PrepareLaunch { get; init; }

    /// <summary>Given an empty directory, restricts a fresh session. Not standard ACP.</summary>
    public Func<string, AcpLaunch>? PrepareHelper { get; init; }

    /// <summary>Reads the agent's own tools, by name and arguments; null for one it doesn't know.</summary>
    public Func<string, JsonObject, AcpToolCall?>? ReadTool { get; init; }

    /// <summary>Reads prompt usage from the agent's metadata when the standard ACP usage field is absent.</summary>
    public Func<JsonObject, string, AssistantUsageData?>? ReadUsageMetadata { get; init; }

    /// <summary>
    /// An argument the agent has its model add to a call, to say what it is for. The agent refuses it when a connector's tool
    /// has no such argument, so Lumi lends the tools with it, and takes it out of the calls.
    /// </summary>
    public string? NoteArgument { get; init; }

    /// <summary>How long a Lumi tool may hold the agent up. It must end before the agent gives up on the call.</summary>
    public TimeSpan ToolPatience { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>How long a silence tells that work the agent started by itself is over.</summary>
    public TimeSpan Quiet { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How much of the repository's AGENTS.md the agent reads by itself, in bytes. A longer one is given to it whole.</summary>
    public long AgentsFileLimit { get; init; } = long.MaxValue;

    // There is no shared process to start: this only checks that the CLI is there.
    public bool IsConnected { get; private set; }

    public Task ConnectAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var file = CommandLocator.Find(_command);
        IsConnected = file is not null;
        _executable = file ?? throw new FileNotFoundException(Loc.Status_ConnectionFailedShort, _command);
        return Task.CompletedTask;
    }

    public Task ForceReconnectAsync(CancellationToken ct = default)
    {
        Catalog.Invalidate();
        return ConnectAsync(ct);
    }

    public Task<bool> IsHealthyAsync(TimeSpan? timeout = null) => Task.FromResult(IsConnected && File.Exists(_executable));

    public Task<List<ModelInfo>> GetModelsAsync(CancellationToken ct = default) => Catalog.GetModelsAsync(ct);
    public ModelCatalogSnapshot? CachedModelCatalog => Catalog.Cached;
    public Task<bool> RefreshModelCatalogAsync(bool force = false, CancellationToken ct = default) => Catalog.RefreshAsync(force, ct);

    /// <summary>
    /// ACP tells an agent's models, and each one's efforts, only in a session. This one is never prompted, and is opened
    /// again the next time from an agent that keeps even an empty conversation.
    /// </summary>
    private async Task<ModelCatalogSnapshot> ReadModelsAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var known = _modelSession;
        _modelSession = null;
        var options = new CreateSessionOptions { WorkingDirectory = Path.GetTempPath(), EnableConfigDiscovery = false };
        IAgentSession opened;
        try
        {
            opened = await OpenAsync(known, options, limit.Token).ConfigureAwait(false);
        }
        catch (AcpException) when (known is not null)
        {
            opened = await OpenAsync(null, options, limit.Token).ConfigureAwait(false);
        }
        await using var session = opened;
        var start = session.ModelOptions;
        Task StartOverAsync() => session.SetModelAsync(start?.CurrentModel, new() { ReasoningEffort = start?.Efforts.Current }, limit.Token);
        List<ModelInfo> models = [];
        foreach (var (id, name) in start?.Models ?? new Dictionary<string, string>())
        {
            // A model can keep the effort of the one before it, which in a new chat is the one the agent starts on.
            if (session.ModelOptions!.Efforts.Current != start!.Efforts.Current)
                await TryAsync(StartOverAsync()).ConfigureAwait(false);
            if (!await TryAsync(session.SetModelAsync(id, new(), limit.Token)).ConfigureAwait(false))
                continue;
            var efforts = session.ModelOptions.Efforts;
            models.Add(new() { Id = id, Name = name, SupportedReasoningEfforts = [.. efforts.Available], DefaultReasoningEffort = efforts.Current });
        }
        // The next read may find the session as this one leaves it.
        if (await TryAsync(StartOverAsync()).ConfigureAwait(false) && session.Capabilities.CanResume)
            _modelSession = session.SessionId;
        return new(models, ModelCatalogCache.Empty);

        // An agent can list a model it won't run, or fetch a newer list meanwhile.
        async Task<bool> TryAsync(Task choice)
        {
            try
            {
                await choice.ConfigureAwait(false);
                return true;
            }
            catch (InvalidOperationException ex) when (ex is not AcpClosedException)
            {
                Trace.TraceInformation("[ACP] {0} doesn't take a model it lists: {1}", Name, ex.Message);
                return false;
            }
        }
    }

    public Task<Microsoft.Copilot.Rpc.AccountGetQuotaResult?> GetAccountQuotaAsync(CancellationToken ct = default) =>
        Task.FromResult<Microsoft.Copilot.Rpc.AccountGetQuotaResult?>(null);

    // ACP has no receipt log, so only what never reached the agent is safe to send again.
    public SendRecovery GetSendRecovery(Exception error) => error is AcpClosedException ? SendRecovery.Resume : SendRecovery.None;

    public SendFailureClassification ClassifySendFailure(int? statusCode, string? errorType, string? message, bool hasTerminalOverride)
        => ClassifyPersistedSendFailure(hasTerminalOverride ? SessionFailureDisposition.Fatal : SessionFailureDisposition.RetrySameSession, message);

    public SendFailureClassification ClassifyPersistedSendFailure(SessionFailureDisposition? disposition, string? message)
        => new(disposition ?? SessionFailureDisposition.Fatal, IsImageError: false) { RetryOriginalMessage = true };

    // Only a missing session or an agent that keeps no sessions can start over from Lumi's transcript.
    public bool CanReplaceMissingSession(Exception error) =>
        error is AcpException { Code: AcpException.NotFound } or AcpResumeUnsupportedException;

    public Task<IAgentSession> CreateSessionAsync(CreateSessionOptions config, CancellationToken ct = default)
        => OpenAsync(null, config, ct);

    public Task<IAgentSession> ResumeSessionAsync(string sessionId, ResumeSessionOptions config, CancellationToken ct = default)
        => OpenAsync(sessionId, config, ct);

    private async Task<IAgentSession> OpenAsync(string? id, SessionOptionsBase options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsConnected)
            await ConnectAsync(ct).ConfigureAwait(false);
        var session = new AcpAgentSession(this, options);
        try
        {
            await session.OpenAsync(id, ct).ConfigureAwait(false);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<string?> RunHelperAsync(LightweightSessionOptions options, string prompt, TimeSpan timeout, CancellationToken ct)
    {
        if (PrepareHelper is null || !Capabilities.HasIsolatedHelpers)
            throw new NotSupportedException(Loc.Get("AgentRuntime_Incompatible"));

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        // Even when a slot is free, keep the folder setup and process launch off the UI thread.
        await _helperSlots.WaitAsync(limit.Token).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        DirectoryInfo? directory = null;
        try
        {
            if (!IsConnected)
                await ConnectAsync(limit.Token).ConfigureAwait(false);
            limit.Token.ThrowIfCancellationRequested();
            directory = Directory.CreateTempSubdirectory("lumi-helper-");
            var helper = PrepareHelper(directory.FullName);
            var config = new CreateSessionOptions
            {
                Model = options.Model,
                WorkingDirectory = directory.CreateSubdirectory("work").FullName,
                SystemMessage = new() { Content = options.SystemPrompt, Mode = SystemMessageMode.Replace },
                Skills = new() { Enabled = false },
                Tools = new() { Definitions = [.. options.Tools ?? []] }
            };
            await using var session = new AcpAgentSession(this, config, helper: helper);
            await session.OpenAsync(null, limit.Token).ConfigureAwait(false);
            return await session.AskAsync(prompt, options, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && limit.IsCancellationRequested)
        {
            throw new TimeoutException(Loc.Get("Discover_TimedOut"), ex);
        }
        finally
        {
            _helperSlots.Release();
            try { directory?.Delete(recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("[ACP] Could not remove the helper's temporary folder: {0}", ex.Message);
            }
        }
    }

    public Process Start(string? folder, bool asksAboutEverything, string[]? arguments = null)
    {
        var start = new ProcessStartInfo(_executable, arguments ?? (asksAboutEverything ? [.. _arguments, .. AskAboutEverything!()] : _arguments))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = folder,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8
        };
        foreach (var (key, value) in Environment ?? new Dictionary<string, string>())
            start.Environment[key] = value;
        UnixShellPath.ApplyTo(start);
        return Process.Start(start) ?? throw new InvalidOperationException(Loc.Status_ConnectionFailedShort);
    }

    internal string[]? SignInArguments(JsonNode method)
    {
        if (TerminalLogin is { } login && login.Method == (string?)method["id"])
            return login.Arguments;
        return (string?)method["type"] == "terminal"
            ? [.. _arguments, .. (method["args"] as JsonArray ?? []).Select(static item => (string)item!)] : null;
    }

    /// <summary>Runs the agent's command in a terminal the user sees. Null when that doesn't tell when the command is over.</summary>
    public Process? OpenTerminal(IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? overrides)
    {
        var variables = (Environment?.AsEnumerable() ?? []).Concat(overrides?.AsEnumerable() ?? []);
        if (OperatingSystem.IsWindows())
        {
            // A console program that an app without a console starts has a window of its own.
            var start = new ProcessStartInfo(_executable, arguments) { UseShellExecute = false };
            foreach (var (key, value) in variables)
                start.Environment[key] = value;
            return Process.Start(start) ?? throw new InvalidOperationException(Loc.Status_ConnectionFailedShort);
        }

        static string Quote(string text) => $"'{text.Replace("'", "'\\''")}'";
        var script = Path.Combine(Path.GetTempPath(), $"lumi-sign-in-{Guid.NewGuid():N}.command");
        File.WriteAllText(script, string.Join('\n', ["#!/bin/sh", "rm -- \"$0\"",
            .. variables.Select(static item => $"export {Quote(item.Key + "=" + item.Value)}"),
            $"exec {string.Join(' ', arguments.Prepend(_executable).Select(Quote))}", ""]));
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string[][] terminals = OperatingSystem.IsMacOS() ? [["open", "-a", "Terminal"]]
            : [["x-terminal-emulator", "-e"], ["gnome-terminal", "--"], ["konsole", "-e"], ["xfce4-terminal", "-x"], ["xterm", "-e"]];
        if (terminals.FirstOrDefault(static terminal => CommandLocator.IsAvailable(terminal[0])) is not { } terminal)
            throw new InvalidOperationException(Loc.Get("AgentConnect_NoTerminal", Quote(script)));
        using var opened = Process.Start(terminal[0], [.. terminal[1..], script]);
        return null;
    }
}
