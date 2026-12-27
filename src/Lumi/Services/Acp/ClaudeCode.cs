using System.Text.Json.Nodes;

namespace Lumi.Services.Acp;

/// <summary>
/// Claude Code, through the ACP adapter its maker publishes with Zed and JetBrains. Lumi runs both as they are published, and
/// the user signs in on Anthropic's own page.
/// </summary>
internal static class ClaudeCode
{
    // Its own tools for what Lumi does in its place, so its model isn't offered them. Its sub-agents, workflows, watches and timers
    // end with its process and show no card, and its plan mode and worktrees would change the chat's mode and folder by themselves.
    private static readonly string[] Replaced =
    [
        "Agent", "Task", "Workflow", "SendMessage", "TeamCreate", "TeamDelete", "AskUserQuestion", "Skill", "CronCreate", "CronDelete",
        "CronList", "ScheduleWakeup", "Monitor", "RemoteTrigger", "EnterPlanMode", "ExitPlanMode", "EnterWorktree", "ExitWorktree"
    ];

    // claude-agent-acp's cliProbeOptions: these commands run independently of hooks and tool approvals.
    private static readonly string[] HelperCommands =
    [
        "apiKeyHelper", "customHeadersHelper", "proxyAuthHelper", "awsCredentialExport", "awsAuthRefresh", "gcpAuthRefresh", "otelHeadersHelper"
    ];

    public static AcpAgentService Create(string command, IAgentService? connectorHost) => new(command)
    {
        Name = AgentCatalog.NameOf(AgentCatalog.Claude),
        ConnectorHost = connectorHost,
        // Its home is the user's own, with the sign-in they may already have. A test profile's stays apart from it.
        Environment = DataStore.UsesIsolatedProfile
            ? new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = Path.Combine(DataStore.AppDirectory, "claude") } : null,
        Capabilities = new() { AsksBeforeReading = true, HasIsolatedHelpers = true },
        AskMode = "default",
        ReviewMode = "auto",
        AskAboutEverything = static () => [],
        // Claude reads its own user instructions. Lumi supplies the repository instructions, including AGENTS.md.
        AgentsFileLimit = 0,
        // It then tells of commands that go on in the background, and of work it starts by itself.
        ClientCapabilities = static () => new()
        {
            ["_meta"] = new JsonObject { ["jetbrains"] = new JsonObject { ["air"] = new JsonObject { ["version"] = 1, ["capabilities"] = new JsonArray("asyncTasks") } } }
        },
        PrepareLaunch = static (options, ask) => new(Metadata: DescribeSession(options.EnableConfigDiscovery == true, ask)),
        PrepareHelper = static _ => new(Metadata: DescribeSession(personal: false, asksAboutEverything: false, helper: true)),
        ReadTool = ReadTool
    };

    private static JsonObject DescribeSession(bool personal, bool asksAboutEverything, bool helper = false)
    {
        var environment = new JsonObject { ["CLAUDE_CODE_DISABLE_AUTO_MEMORY"] = "1" };
        // Lumi's instructions there are written for PowerShell, and some accounts would have only Git Bash.
        if (OperatingSystem.IsWindows()) environment["CLAUDE_CODE_USE_POWERSHELL_TOOL"] = "1";
        var options = new JsonObject
        {
            ["settingSources"] = personal ? new JsonArray("user") : new JsonArray(),
            ["strictMcpConfig"] = true,
            // Lumi suggests what to say next, and this would cost a request after every reply.
            ["promptSuggestions"] = false,
            ["env"] = environment
        };
        var settings = new JsonObject();
        if (personal)
        {
            // Keep the connection and persona the chat chose, even with a different provider or agent in settings.json.
            environment["CLAUDE_CODE_PROVIDER_MANAGED_BY_HOST"] = "1";
            settings["agent"] = "";
            settings["env"] = environment.DeepClone();
            settings["disableAllHooks"] = true;
            settings["disableSkillShellExecution"] = true;
            options["managedSettings"] = new JsonObject { ["allowManagedHooksOnly"] = true };

            foreach (var key in HelperCommands)
                settings[key] = "";
        }
        if (helper)
        {
            // No built-ins, even ones that normally run without asking. Explicit MCP tools still work.
            options["tools"] = new JsonArray();
            options["persistSession"] = false;
            options["allowDangerouslySkipPermissions"] = false;
        }
        else
            options["disallowedTools"] = new JsonArray([.. Replaced.Select(static tool => (JsonNode)tool)]);
        if (asksAboutEverything)
            // On its own it runs what it takes for reading without a word, which a rule of the user's can restrict.
            settings["permissions"] = new JsonObject
            {
                ["ask"] = new JsonArray("Bash", "PowerShell", "Read", "Glob", "Grep", "Edit", "Write", "NotebookEdit", "WebFetch", "WebSearch")
            };
        if (settings.Count > 0)
            options["settings"] = settings;
        return new() { ["claudeCode"] = new JsonObject { ["options"] = options } };
    }

    internal static AcpToolCall? ReadTool(string name, JsonObject input)
    {
        string? Text(string key) => AcpToolCall.Text(input[key]);
        return name switch
        {
            "Bash" or "PowerShell" when Text("run_in_background") == "true" => new(AcpToolCall.Shell, new()
            {
                ["command"] = Text("command"), ["description"] = Text("description"), ["mode"] = "async"
            }),
            "Bash" or "PowerShell" => new(AcpToolCall.Shell, new() { ["command"] = Text("command"), ["description"] = Text("description") }),
            "Read" => new("view", new() { ["path"] = Text("file_path") }),
            // Its other edits come as ACP's diffs, without their text here.
            "NotebookEdit" => new("edit", new() { ["path"] = Text("notebook_path"), ["old_str"] = null, ["new_str"] = Text("new_source") ?? "" }),
            "Glob" => new("glob", new() { ["pattern"] = Text("pattern"), ["path"] = Text("path") }),
            "Grep" => new("grep", new() { ["pattern"] = Text("pattern"), ["path"] = Text("path") }),
            "WebSearch" => new("web_search", new() { ["query"] = Text("query") }),
            "WebFetch" => new("web_fetch", new() { ["url"] = Text("url") }),
            _ => null
        };
    }
}
