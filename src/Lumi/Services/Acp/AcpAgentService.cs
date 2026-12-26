using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Lumi.Localization;
using Lumi.Models;
using Microsoft.Copilot;

namespace Lumi.Services.Acp;

/// <summary>
/// Runs an agent CLI that speaks the Agent Client Protocol. Each session is a process of its own, started in the
/// chat's folder. What the protocol leaves to vendors is described by the properties a vendor's profile sets.
/// </summary>
internal sealed class AcpAgentService : IAgentService
{
    private readonly string _executable;
    private readonly string[] _arguments;
    private readonly Lock _modelGate = new();
    private Task<ModelCatalogSnapshot>? _modelRead;
    private string? _modelSession;

    public AcpAgentService(string executable, params string[] arguments)
    {
        (_executable, _arguments) = (executable, arguments);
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
    public Func<string>? SignInMessage { get; init; }
    public ModelCatalogCache Catalog { get; init; }
    public IReadOnlyDictionary<string, string>? Environment { get; init; }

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
    /// a chat that leaves routine work to the agent's reviewer runs without them.
    /// </summary>
    public Func<string[]>? AskAboutEverything { get; init; }

    /// <summary>
    /// The <c>_meta</c> that gives a session its instructions and tools natively, from the agent's capabilities and the
    /// instructions. Without one the instructions go ahead of the first message.
    /// </summary>
    public Func<JsonNode, string, JsonObject?>? DescribeSession { get; init; }

    /// <summary>Reads the agent's own tools, by name and arguments; null for one it doesn't know.</summary>
    public Func<string, JsonObject, AcpToolCall?>? ReadTool { get; init; }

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
        IsConnected = File.Exists(_executable);
        if (!IsConnected)
            throw new FileNotFoundException(Loc.Status_ConnectionFailedShort, _executable);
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
    /// again the next time, since an agent may keep even an empty conversation.
    /// </summary>
    private async Task<ModelCatalogSnapshot> ReadModelsAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var known = _modelSession;
        _modelSession = null;
        await using var session = await OpenAsync(known, new CreateSessionOptions { WorkingDirectory = Path.GetTempPath() }, limit.Token).ConfigureAwait(false);
        var start = session.ModelOptions;
        Task StartOverAsync() => session.SetModelAsync(start?.CurrentModel, new() { ReasoningEffort = start?.Efforts.Current }, limit.Token);
        List<ModelInfo> models = [];
        foreach (var (id, name) in start?.Models ?? new Dictionary<string, string>())
        {
            // A model can keep the effort of the one before it, which in a new chat is the one the agent starts on.
            if (session.ModelOptions!.Efforts.Current != start!.Efforts.Current)
                await StartOverAsync().ConfigureAwait(false);
            await session.SetModelAsync(id, new(), limit.Token).ConfigureAwait(false);
            var efforts = session.ModelOptions.Efforts;
            models.Add(new() { Id = id, Name = name, SupportedReasoningEfforts = [.. efforts.Available], DefaultReasoningEffort = efforts.Current });
        }
        // The next read may find the session as this one leaves it.
        await StartOverAsync().ConfigureAwait(false);
        if (session.Capabilities.CanResume)
            _modelSession = session.SessionId;
        return new(models, ModelCatalogCache.Empty);
    }

    public Task<Microsoft.Copilot.Rpc.AccountGetQuotaResult?> GetAccountQuotaAsync(CancellationToken ct = default) =>
        Task.FromResult<Microsoft.Copilot.Rpc.AccountGetQuotaResult?>(null);

    // ACP has no receipt log, so only what never reached the agent is safe to send again.
    public SendRecovery GetSendRecovery(Exception error) => error is AcpClosedException ? SendRecovery.Resume : SendRecovery.None;

    public SendFailureClassification ClassifySendFailure(int? statusCode, string? errorType, string? message, bool hasTerminalOverride)
        => ClassifyPersistedSendFailure(hasTerminalOverride ? SessionFailureDisposition.Fatal : SessionFailureDisposition.RetrySameSession, message);

    public SendFailureClassification ClassifyPersistedSendFailure(SessionFailureDisposition? disposition, string? message)
        => new(disposition ?? SessionFailureDisposition.Fatal, IsImageError: false) { RetryOriginalMessage = true };

    // The agent's own list was cleared, or the chat came from another computer. Lumi still has the conversation.
    public bool CanReplaceMissingSession(Exception error) => error is AcpException { Code: AcpException.NotFound };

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

    public Process Start(string? folder, bool asksAboutEverything)
    {
        var start = new ProcessStartInfo(_executable)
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
        foreach (var arg in asksAboutEverything ? [.. _arguments, .. AskAboutEverything!()] : _arguments)
            start.ArgumentList.Add(arg);
        if (Environment is not null)
        {
            start.Environment.Clear();
            foreach (var (key, value) in Environment)
                start.Environment[key] = value;
        }
        UnixShellPath.ApplyTo(start);
        return Process.Start(start) ?? throw new InvalidOperationException(Loc.Status_ConnectionFailedShort);
    }
}
