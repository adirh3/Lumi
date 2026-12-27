using System.Text.Json;
using System.Text.Json.Nodes;
using Lumi.Localization;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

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
    public static AcpAgentService Create(string command, IAgentService? connectorHost)
    {
        // Share sign-in through the system keyring, not the user's saved permissions, hooks or connectors.
        var home = Path.Combine(DataStore.AppDirectory, "antigravity");
        TurnAwayReplaced(home);
        return new(command, Arguments(home))
        {
            Name = AgentCatalog.NameOf(AgentCatalog.Gemini),
            ConnectorHost = connectorHost,
            AgentsFileLimit = 24_000,
            // A prompt sent during another one steers it, and it gives up on an MCP call after three minutes.
            Capabilities = new() { CanSteer = true, AsksBeforeReading = true, HasIsolatedHelpers = true },
            ToolPatience = TimeSpan.FromSeconds(150),
            NoteArgument = "toolSummary",
            AskMode = "default",
            ReviewMode = "auto",
            AskAboutEverything = () => AskAboutEverything(home),
            PrepareLaunch = (options, ask) => PrepareLaunch(home, options, ask),
            PrepareHelper = directory => PrepareHelper(home, directory),
            DescribeSession = DescribeSession,
            ReadTool = ReadTool,
            // Lumi has the Gemini API among its accounts.
            UnofferedSignIns = ["gemini-api-key"]
        };
    }

    private static string[] Arguments(string home) => ["acp", "--process-per-session", "--gemini-dir", home];

    // Native discovery manifests keep the original paths, rule triggers and skill bundles. Never copy or edit user files.
    private static void LinkPersonalFiles(string home, string personal)
    {
        JsonObject At(params string[] path) => new() { ["path"] = Path.Combine([personal, .. path]) };
        void Link(string file, params JsonNode[] entries)
        {
            var manifest = new JsonObject { ["entries"] = new JsonArray(entries) };
            // Unlike an absent folder, a missing inherited manifest is an error on every discovery pass.
            if (File.Exists(Path.Combine(personal, "config", file)))
                manifest["inherits"] = new JsonArray(At("config", file));
            WriteIfChanged(Path.Combine(home, "config", file), manifest);
        }

        Link("rules.json", At("AGENTS.md"), At("GEMINI.md"), At("config", "AGENTS.md"), At("config", "GEMINI.md"), At("config", "rules"));
        Link("skills.json", At("antigravity-cli", "skills"), At("skills"), At("config", "skills"));
    }

    private static AcpLaunch PrepareLaunch(string home, SessionOptionsBase options, bool ask)
    {
        if (options.WorkingDirectory is { Length: > 0 } folder)
            CheckWorkspaceConfiguration(folder, allowHooks: options.EnableConfigDiscovery == true
                && options.Permissions.Mode == PermissionMode.AllowAll);
        if (options.EnableConfigDiscovery == true)
        {
            var profile = DataStore.UsesIsolatedProfile ? DataStore.AppDirectory : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            LinkPersonalFiles(home, Path.Combine(profile, ".gemini"));
            return new();
        }

        // --include-default-customizations=false doesn't exclude manifests in the CLI home.
        var plain = Path.Combine(home, "plain");
        TurnAwayReplaced(plain);
        WriteIfChanged(Path.Combine(plain, "antigravity-cli", "settings.json"), Settings(home, strict: false));
        return new([.. Arguments(plain), .. ask ? AskAboutEverything(plain) : []]);
    }

    // agy can start workspace hooks and even disabled servers before the first permission request.
    private static void CheckWorkspaceConfiguration(string folder, bool allowHooks)
    {
        var current = new DirectoryInfo(Path.TrimEndingDirectorySeparator(folder));
        var root = GitService.FindRepoRoot(current.FullName) ?? current.FullName;
        for (var directory = current; directory is not null; directory = directory.Parent)
        {
            CheckFolder(directory.FullName);
            if (directory.FullName == root)
                break;
        }

        if (Read(Path.Combine(root, ".gemini", "config.json"))?["personal_customization_dir"] is JsonValue value
            && value.TryGetValue<string>(out var personal) && !string.IsNullOrWhiteSpace(personal))
            CheckFolder(Path.Combine(root, personal.Replace("{user}", Environment.UserName)));

        void CheckFolder(string directory)
        {
            foreach (var name in new[] { ".agents", ".agent", "_agents", "_agent" })
            {
                var config = Path.Combine(directory, name);
                if (!Directory.Exists(config))
                    continue;
                CheckDefinitions(config);
                var plugins = Path.Combine(config, "plugins");
                if (Directory.Exists(plugins))
                    foreach (var plugin in Directory.EnumerateDirectories(plugins))
                    {
                        CheckDefinitions(plugin);
                        var portable = Path.Combine(plugin, "mcp.json");
                        if (!File.Exists(portable))
                            continue;
                        // Only Agent Plugins packages use mcp.json, not native Antigravity plugins.
                        var descriptor = Read(Path.Combine(plugin, ".antigravity-plugin", "plugin.json"))
                            ?? Read(Path.Combine(plugin, ".gemini-plugin", "plugin.json")) ?? Read(Path.Combine(plugin, "plugin.json"));
                        if ((string?)descriptor?["$schema"] is { } schema && schema.StartsWith("https://agent-plugins.org/schemas/", StringComparison.Ordinal))
                            CheckServers(portable);
                    }

                // A manifest can pull in plugins from other folders and manifests. Only agy can resolve the full set.
                var file = Path.Combine(config, "plugins.json");
                if (Read(file) is { } manifest && (manifest["entries"] is JsonArray { Count: > 0 } || manifest["inherits"] is JsonArray { Count: > 0 }))
                    throw Conflict(file);
            }
        }

        void CheckDefinitions(string directory)
        {
            var hooks = Path.Combine(directory, "hooks.json");
            if (!allowHooks && Read(hooks) is { Count: > 0 })
                throw Conflict(hooks);
            CheckServers(Path.Combine(directory, "mcp_config.json"));
        }

        void CheckServers(string file)
        {
            if (Read(file)?["mcpServers"] is JsonObject { Count: > 0 })
                throw Conflict(file);
        }

        JsonObject? Read(string file)
        {
            if (!File.Exists(file))
                return null;
            try { return JsonNode.Parse(File.ReadAllText(file), documentOptions: Discover.JsonOptions.Lenient) as JsonObject; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                throw Conflict(file, ex);
            }
        }

        NotSupportedException Conflict(string file, Exception? inner = null)
        {
            var relative = Path.GetRelativePath(root, file);
            return new(Path.GetFileName(file) == "hooks.json"
                ? $"{relative}: {Loc.Get("Approval_PolicyNotApplied")}"
                : Loc.Get("AgentRuntime_GeminiConnectors", relative), inner);
        }
    }

    // The CLI keeps transcripts and tool definitions in its home. A helper gets an empty one, with an agent
    // that has no built-in tools. Only the MCP server passed with session/new can supply tools.
    private static AcpLaunch PrepareHelper(string home, string directory)
    {
        DataStore.WriteAllTextAtomic(Path.Combine(directory, "config", "agents", "lumi-helper.md"), """
            ---
            name: lumi-helper
            description: Handle one request from Lumi.
            tools: []
            ---
            Follow the request's instructions. Use only the tools supplied for this request.
            """);
        // These housekeeping tools remain even with an empty allowlist.
        WriteHooks(directory, [(["manage_task", "list_resources", "read_resource"], "this tool is unavailable to AI features.")]);
        var settings = Settings(home, strict: true);
        settings["permissions"] = new JsonObject
        {
            ["deny"] = new JsonArray("command(*)", "read_file(*)", "write_file(*)", "read_url(*)", "execute_url(*)", "download_url(*)")
        };
        DataStore.WriteAllTextAtomic(Path.Combine(directory, "antigravity-cli", "settings.json"), settings.ToJsonString());
        return new([.. Arguments(directory), "--agent", "lumi-helper", "--include-default-customizations=false"]);
    }

    internal static void TurnAwayReplaced(string home) => WriteHooks(home, Replaced);

    // It has no setting for this, but it asks its hooks before each call. This one only prints its answer.
    private static void WriteHooks(string home, (string[] Tools, string Instead)[] rules)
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
        WriteIfChanged(Path.Combine(home, "config", "hooks.json"),
            new() { ["lumi"] = new JsonObject { ["PreToolUse"] = new JsonArray([.. rules.Select(TurnAway)]) } });
    }

    private static void WriteIfChanged(string file, JsonObject value)
    {
        var text = value.ToJsonString();
        if (AcpSetup.ReadText(file) != text)
            DataStore.WriteAllTextAtomic(file, text);
    }

    // Its asking mode leaves out reading and the system's temporary folders, and the setting that asks about those too
    // overrides its reviewer. The CLI reads its settings when it starts; its conversations are shared by all of them.
    internal static string[] AskAboutEverything(string home)
    {
        const string folder = "lumi-asks";
        var file = Path.Combine(home, "antigravity-cli", folder, "settings.json");
        WriteIfChanged(file, Settings(home, strict: true));
        return ["--cli_dir_name", folder];
    }

    private static JsonObject Settings(string home, bool strict)
    {
        var settings = new JsonObject();
        if (strict)
            settings["toolPermission"] = "strict";
        // A Gemini API key instead of the sign-in is a setting too.
        if (AcpSetup.ReadText(Path.Combine(home, "antigravity-cli", "settings.json")) is { Length: > 0 } own
            && JsonNode.Parse(own)?["modelProvider"] is { } provider)
            settings["modelProvider"] = provider.DeepClone();
        return settings;
    }

    // Its system prompt isn't saved with a session, so it is sent whenever one opens. By default its model sees only the
    // names of MCP tools and looks up those it needs; an eager server's tools are given to it directly. Connectors aren't
    // eager: they can have more tools than a request has room for, and it silently leaves out some of an eager server's.
    private static JsonObject? DescribeSession(JsonNode capabilities, string instructions, bool asksAboutEverything) =>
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

}
