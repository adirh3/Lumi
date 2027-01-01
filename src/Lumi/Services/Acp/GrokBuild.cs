using System.Text.Json.Nodes;
using Microsoft.Copilot;

namespace Lumi.Services.Acp;

/// <summary>The unified Grok Build and Cursor CLI. Each chat has its own process; the CLI owns the sign-in.</summary>
internal static class GrokBuild
{
    internal static string[] Arguments =>
        ["--no-auto-update", "--no-memory", "--no-subagents", "--permission-mode", "default", "agent", "--no-leader", "stdio"];

    public static AcpAgentService Create(string command, IAgentService? connectorHost)
    {
        var home = Path.Combine(DataStore.AppDirectory, "grok-build");
        var environment = new Dictionary<string, string>
        {
            ["GROK_HOME"] = home, ["CURSOR_CONFIG_DIR"] = Path.Combine(home, "cursor"),
            ["GROK_AUTH_PATH"] = Path.Combine(home, "auth.json"), ["GROK_AUTH"] = "",
            ["GROK_FOLDER_TRUST"] = "1",
            // Never fall through from a plan to a separately billed key in the desktop's environment.
            ["GROK_DISABLE_API_KEY_AUTH"] = "1", ["XAI_API_KEY"] = "", ["GROK_CODE_XAI_API_KEY"] = "",
            ["CURSOR_API_KEY"] = "", ["GROK_BUILD_API_KEY"] = ""
        };
        if (DataStore.UsesIsolatedProfile)
            environment["HOME"] = environment["USERPROFILE"] = DataStore.AppDirectory;
        return new(command, Arguments)
        {
            Name = AgentCatalog.NameOf(AgentCatalog.Grok),
            ConnectorHost = connectorHost,
            Environment = environment,
            UnofferedSignIns = ["cached_token", "xai.api_key"],
            // ACP can wait for login without showing a link. The CLI opens the page or prints it in the terminal.
            TerminalLogin = ("grok.com", ["--no-auto-update", "login", "--oauth"]),
            Capabilities = new() { AsksBeforeReading = true },
            // "ask" is a read-only agent, not an approval mode. The normal agent asks Lumi.
            AskMode = "default",
            AskAboutEverything = () => Configure(home),
            AgentsFileLimit = 0,
            // Grok keeps the original _meta.rules on resume. Use ACP's first-message path
            // for instructions so a reopened chat gets its current configuration.
            PrepareLaunch = static (_, _) => new(Metadata: new() { ["yoloMode"] = false, ["autoMode"] = false }),
            ReadTool = ReadTool,
            ReadUsageMetadata = ReadUsageMetadata
        };
    }

    // Grok's ACP prompt totals already include cache reads and writes in input, and reasoning in output.
    internal static AssistantUsageData? ReadUsageMetadata(JsonObject meta, string model) =>
        meta["usage"] is not JsonObject usage ? null : new()
        {
            Model = (string?)meta["modelId"] ?? model,
            InputTokens = (long?)usage["inputTokens"],
            OutputTokens = (long?)usage["outputTokens"],
            CacheReadTokens = (long?)usage["cachedReadTokens"],
            CacheWriteTokens = (long?)usage["cacheCreationTokens"],
            ReasoningTokens = (long?)usage["reasoningTokens"]
        };

    // The CLI ignores permission rules in its environment overlay. Keep them in Lumi's private
    // Grok home, never in the user's CLI settings. Lumi supplies questions, delegation and connectors.
    private static string[] Configure(string home)
    {
        const string settings = """
            [permission]
            ask = ["Bash", "Read", "Edit", "Grep", "MCPTool"]
            [features]
            ask_user_question = false
            turn_summary = false
            [ui]
            prompt_suggestions = false
            [claude_compat]
            imported = true
            [compat.claude]
            hooks = false
            mcps = false
            [compat.cursor]
            hooks = false
            mcps = false
            [compat.codex]
            hooks = false
            """;
        var file = Path.Combine(home, "config.toml");
        if (AcpSetup.ReadText(file) != settings)
            DataStore.WriteAllTextAtomic(file, settings);
        return [];
    }

    // The first ACP update has the native arguments but no name or kind. In particular, an MCP
    // call first says only "use_tool": identify it before the bridge reports the actual execution.
    internal static AcpToolCall? ReadTool(string name, JsonObject input)
    {
        if (name.Length > 0)
            return null;
        string? Text(string key) => AcpToolCall.Text(input[key]);
        if (Text("tool_name") is { } tool && tool.IndexOf("__", StringComparison.Ordinal) is > 0 and var separator
            && input["tool_input"] is JsonObject arguments)
            return AcpToolCall.Hosted(tool[..separator], tool[(separator + 2)..], arguments);
        if (Text("command") is { } command)
            return new(AcpToolCall.Shell, new() { ["command"] = command, ["description"] = Text("description") });
        if (Text("target_file") is { } target)
            // Grok asks about a search as a ReadFile of the folder, with no pattern.
            return new("view", new() { ["path"] = target }) { MayReadFolder = true };
        if (Text("target_directory") is { } pattern)
            return new("glob", new() { ["pattern"] = pattern });
        if (Text("pattern") is { } search)
            return new("grep", new() { ["pattern"] = search, ["path"] = Text("path") });
        if (Text("file_path") is { } path)
        {
            if (Text("content") is { } content)
                return new("create", new() { ["path"] = path, ["file_text"] = content });
            if (Text("old_string") is { } before && Text("new_string") is { } after)
                return new("edit", new() { ["path"] = path, ["old_str"] = before, ["new_str"] = after });
        }
        return null;
    }
}
