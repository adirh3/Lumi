using System.Text.Json.Nodes;
using Lumi.Localization;

namespace Lumi.Services.Acp;

internal static class AntigravityCli
{
    // Its own tools for what Lumi does in its place, and what its model hears when it picks one all the same. Nothing tells
    // what its sub-agents do or when they are done, its timers end with its process, and its questions are plain text.
    private static readonly (string[] Tools, string Instead)[] Replaced =
    [
        (["invoke_subagent", "define_subagent", "swarm", "run_workflow"], $"sub-agents run through the task tool of the {AcpToolServer.Name} MCP server. Use that one instead."),
        (["schedule"], $"the manage_jobs tool of the {AcpToolServer.Name} MCP server does what should happen later. To wait for something you started, end your turn: you are told when it is done."),
        (["ask_question"], $"the ask_question tool of the {AcpToolServer.Name} MCP server asks the user. Use that one instead.")
    ];

    /// <param name="connectorHost">Holds the connectors of its chats.</param>
    public static AgentRuntime Create(IAgentService? connectorHost)
    {
        var path = Environment.GetEnvironmentVariable("LUMI_ANTIGRAVITY_CLI");
        var runtime = new AgentRuntime("antigravity", "Antigravity", null)
        {
            GroupName = "Google Antigravity", SetupMessageKey = "Antigravity_Unavailable"
        };
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path))
            return runtime;

        // A home of Lumi's own. The rules saved in the user's CLI would let the agent act without asking Lumi, and its hooks
        // and connectors would run without Lumi knowing. The sign-in is in the system's keyring, so both share it.
        var home = Path.Combine(DataStore.AppDirectory, "antigravity");
        TurnAwayReplaced(home);
        return runtime with
        {
            Service = new AcpAgentService(path, "acp", "--process-per-session", "--gemini-dir", home)
            {
                Name = "Antigravity",
                ConnectorHost = connectorHost,
                AgentsFileLimit = 24_000,
                // A prompt sent during another one steers it, and it gives up on an MCP call after three minutes.
                Capabilities = new() { CanSteer = true },
                ToolPatience = TimeSpan.FromSeconds(150),
                NoteArgument = "toolSummary",
                AskMode = "default",
                ReviewMode = "auto",
                AskAboutEverything = () => AskAboutEverything(home),
                DescribeSession = DescribeSession,
                ReadTool = ReadTool,
                SignInMessage = () => Loc.Get("Antigravity_SignIn", LoginCommand(path, home))
            }
        };
    }

    // It has no setting for this, but it asks its hooks before each call. This one only prints its answer.
    internal static void TurnAwayReplaced(string home)
    {
        static JsonNode TurnAway((string[] Tools, string Instead) replaced)
        {
            var answer = new JsonObject { ["decision"] = "deny", ["reason"] = "In this app, " + replaced.Instead }.ToJsonString();
            return new JsonObject
            {
                ["matcher"] = $"^({string.Join('|', replaced.Tools)})$",
                ["hooks"] = new JsonArray(new JsonObject
                {
                    ["type"] = "command", ["command"] = OperatingSystem.IsWindows() ? $"echo {answer}" : $"echo '{answer}'"
                })
            };
        }
        var hooks = new JsonObject { ["lumi"] = new JsonObject { ["PreToolUse"] = new JsonArray([.. Replaced.Select(TurnAway)]) } }.ToJsonString();
        var file = Path.Combine(home, "config", "hooks.json");
        if (AcpSetup.ReadText(file) != hooks)
            DataStore.WriteAllTextAtomic(file, hooks);
    }

    // Its asking mode leaves out reading and the system's temporary folders, and the setting that asks about those too
    // overrides its reviewer. The CLI reads its settings when it starts; its conversations are shared by all of them.
    internal static string[] AskAboutEverything(string home)
    {
        const string folder = "lumi-asks";
        string Settings(string directory) => Path.Combine(home, "antigravity-cli", directory, "settings.json");
        var strict = new JsonObject { ["toolPermission"] = "strict" };
        // A Gemini API key instead of the sign-in is a setting too.
        if (AcpSetup.ReadText(Settings("")) is { Length: > 0 } own && JsonNode.Parse(own)?["modelProvider"] is { } provider)
            strict["modelProvider"] = provider.DeepClone();
        var settings = strict.ToJsonString();
        if (AcpSetup.ReadText(Settings(folder)) != settings)
            DataStore.WriteAllTextAtomic(Settings(folder), settings);
        return ["--cli_dir_name", folder];
    }

    // Its system prompt isn't saved with a session, so it is sent whenever one opens. By default its model sees only the
    // names of MCP tools and looks up those it needs; an eager server's tools are given to it directly. Connectors aren't
    // eager: they can have more tools than a request has room for, and it silently leaves out some of an eager server's.
    private static JsonObject? DescribeSession(JsonNode capabilities, string instructions) =>
        (bool?)capabilities["_meta"]?["antigravity"]?["systemPrompt"]?["append"] != true ? null : new()
        {
            ["antigravity"] = new JsonObject
            {
                // All of its own tools take a note on what a call is for, except the one that calls a connector.
                ["systemPrompt"] = new JsonObject { ["append"] = instructions + "\n\n`call_mcp_tool` takes no `toolSummary`: put it among the tool's `Arguments`, or leave it out." },
                ["eagerMcpServers"] = new JsonArray(AcpToolServer.Name)
            }
        };

    internal static AcpToolCall? ReadTool(string name, JsonObject input)
    {
        string? Text(string key) => AcpToolCall.Text(input[key]);
        static string? Part(JsonNode? item, string key) => AcpToolCall.Text((item as JsonObject)?[key]);
        return name switch
        {
            // A daemon goes on after the turn that started it, as an async command of Copilot's does.
            "run_command" when Text("IsDaemon") == "true" => new(AcpToolCall.Shell, new()
            {
                ["command"] = Text("CommandLine"), ["description"] = Text("toolSummary"), ["mode"] = "async"
            }),
            "run_command" => new(AcpToolCall.Shell, new() { ["command"] = Text("CommandLine"), ["description"] = Text("toolSummary") }),
            "manage_task" => new("acp:manage_task", input, Text("Action") switch
            {
                "kill" => Loc.Tool_StoppingTerminal, "send_input" => Loc.Tool_WritingTerminal, _ => Loc.Tool_ReadingTerminal
            }),
            "read_file" => new("view", new() { ["path"] = Text("Path") }),
            "write_file" => new("create", new() { ["path"] = Text("Path"), ["file_text"] = Text("Content") }),
            "edit_file" when input["Edits"] is JsonArray edits => new("multi_replace_string_in_file", new()
            {
                ["replacements"] = new JsonArray([.. edits.Select(edit => new JsonObject
                {
                    ["path"] = Text("Path"), ["oldString"] = Part(edit, "Target"), ["newString"] = Part(edit, "Replacement")
                })])
            }),
            "edit_file" => new("edit", new() { ["path"] = Text("Path"), ["old_str"] = Text("Target"), ["new_str"] = Text("Replacement") }),
            "search_web" => new("web_search", new() { ["query"] = Text("query") }),
            "update_steps" when input["steps"] is JsonArray steps => new("update_todo", new()
            {
                ["todos"] = new JsonArray([.. steps.Select(static step => new JsonObject
                {
                    ["title"] = Part(step, "title"), ["status"] = Part(step, "status") is "done" ? "completed" : Part(step, "status")
                })])
            }, Loc.Tool_Planning),
            _ when Replaced.Any(replaced => replaced.Tools.Contains(name)) => new(name, input) { IsReplaced = true },
            "call_mcp_tool" when Text("ServerName") is { } server && Text("ToolName") is { } tool =>
                AcpToolCall.Hosted(server, tool, input["Arguments"]?.DeepClone() as JsonObject ?? []),
            _ => null
        };
    }

    private static string LoginCommand(string path, string home)
    {
        static string Quote(string text) => $"'{text.Replace("'", OperatingSystem.IsWindows() ? "''" : "'\\''")}'";
        return $"{(OperatingSystem.IsWindows() ? "& " : "")}{Quote(path)} acp --login --gemini-dir {Quote(home)}";
    }
}
