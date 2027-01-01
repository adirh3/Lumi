using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Lumi.Localization;
using Lumi.Models;

namespace Lumi.Services;

/// <summary>
/// Static helpers for formatting tool call display names, arguments, and metadata.
/// Extracted from ChatView code-behind for reuse in ViewModels.
/// </summary>
public static partial class ToolDisplayHelper
{
    public const string WorkspaceFileChangedToolName = "workspace_file_changed";
    public const string BrowserOpenToolName = "lumi_browser_open";
    public const string BrowserLookToolName = "lumi_browser_look";
    public const string BrowserFindToolName = "lumi_browser_find";
    public const string BrowserDoToolName = "lumi_browser_do";
    public const string BrowserJsToolName = "lumi_browser_js";
    public const string BrowserTabsToolName = "lumi_browser_tabs";
    public const string BrowserScreenshotToolName = "lumi_browser_screenshot";
    public const string ImageGenerationToolName = "image_generation";

    public static string ToRuntimeToolName(string toolName) => toolName switch
    {
        "browser" => BrowserOpenToolName,
        "browser_look" => BrowserLookToolName,
        "browser_find" => BrowserFindToolName,
        "browser_do" => BrowserDoToolName,
        "browser_js" => BrowserJsToolName,
        "fetch_skill" => "skill",
        _ => toolName
    };

    public static IReadOnlyList<string> ToRuntimeToolNames(IEnumerable<string> toolNames)
        => [.. toolNames.Select(ToRuntimeToolName).Distinct(StringComparer.Ordinal)];

    /// <summary>Whether the agent allows a Lumi tool. Decides both what a chat registers and what its prompt describes.</summary>
    internal static bool IsAllowed(LumiAgent? agent, string tool)
        => agent is not { HasToolRestrictions: true } || agent.ToolNames.Any(name => ToRuntimeToolName(name) == tool);

    public static bool IsSubagentTool(string? toolName)
        => string.Equals(toolName, "task", StringComparison.Ordinal)
           || toolName?.StartsWith("agent:", StringComparison.Ordinal) == true;

    /// <summary>
    /// A step an agent took. It is part of the agent's run. A file it edits or announces, and what it asks the user, joins
    /// the turn's own.
    /// </summary>
    internal static bool IsAgentStep(ChatMessage message) =>
        message is { Role: "tool", ParentToolCallId.Length: > 0, ToolName: { } tool }
        && tool is not ("announce_file" or "ask_question" or "ask_input" or WorkspaceFileChangedToolName)
        && !IsFileEditTool(tool);

    /// <summary>An agent that isn't done yet. What it writes and thinks grows in its message until then.</summary>
    internal static bool IsAgentAtWork(ChatMessage message) =>
        message.ToolStatus == "InProgress" && IsSubagentTool(message.ToolName);

    public static string GetToolGlyph(string toolName) => toolName switch
    {
        "powershell" or "run_in_terminal" or "bash" or "shell" => "⌨",
        "create" or "write_file" or "create_file" or "edit" or "edit_file" or "str_replace" or "insert"
            or "replace_string_in_file" or "multi_replace_string_in_file" or "str_replace_editor" or "apply_patch" => "📝",
        "view" or "read_file" or "read" => "📄",
        "browser" or "browser_navigate" or "browser_do" or "browser_look" or "browser_find" or "browser_js"
            or BrowserOpenToolName or BrowserLookToolName or BrowserFindToolName or BrowserDoToolName or BrowserJsToolName
            or BrowserTabsToolName or "read_source" or "act_on_source" or "manage_sources" => "🌐",
        BrowserScreenshotToolName => "📷",
        ImageGenerationToolName => "🎨",
        "web_search" or "search" => "🔎",
        "web_fetch" or "lumi_fetch" => "📚",
        "ui_inspect" or "ui_do" or "ui_find" or "ui_click" or "ui_type" or "ui_read" or "ui_screenshot" or "ui_click_at" or "ask_lumi" => "🖥",
        "save_memory" or "update_memory" or "recall_memory" or "delete_memory" => "🧠",
        "fetch_skill" or "skill" => "⚡",
        "manage_projects" => "📁",
        "manage_skills" => "⚡",
        "manage_lumis" => "✦",
        "manage_mcps" => "🔌",
        "manage_plugins" => "🧩",
        "manage_settings" => "⚙",
        "manage_memories" => "🧠",
        "manage_current_chat" => "💬",
        "manage_chats" => "🗂",
        "search_chats" or "read_chat" => "💬",
        "code_review" => "🔍",
        "generate_tests" => "🧪",
        "explain_code" => "📖",
        "analyze_project" => "🏗",
        "update_todo" or "manage_todo_list" => "✅",
        "sql" => "🗃",
        _ when IsSubagentTool(toolName) => "🤖",
        _ => ChatStrategies.Tool(toolName)?.Glyph ?? "⚙"
    };

    /// <summary>
    /// The kind of work a tool does, as a <see cref="TranscriptIcons"/> key: the transcript draws it as the
    /// step's line icon, so a reader can tell reading from editing from running a command at a glance.
    /// </summary>
    public static string GetToolIconKey(string toolName) => toolName switch
    {
        _ when IsTerminalStreamingTool(toolName) || toolName is "run_in_terminal" or "list_powershell" => TranscriptIcons.Terminal,
        "create" or "write_file" or "create_file" or "write" or "save_file" or "create_and_write_file" => TranscriptIcons.Create,
        "edit" or "edit_file" or "str_replace" or "insert" or "replace_string_in_file" or "multi_replace_string_in_file"
            or "str_replace_editor" or "apply_patch" => TranscriptIcons.Edit,
        "view" or "read_file" or "read" or "announce_file" => TranscriptIcons.Read,
        "grep" or "glob" or "rg" or "search" or "web_search" or "code_review" or "search_code" => TranscriptIcons.Search,
        BrowserScreenshotToolName or "ui_screenshot" => TranscriptIcons.Screenshot,
        ImageGenerationToolName => TranscriptIcons.Image,
        "browser" or "browser_navigate" or "browser_do" or "browser_look" or "browser_find" or "browser_js"
            or BrowserOpenToolName or BrowserLookToolName or BrowserFindToolName or BrowserDoToolName or BrowserJsToolName
            or BrowserTabsToolName or "read_source" or "act_on_source" or "manage_sources" => TranscriptIcons.Web,
        "web_fetch" or "lumi_fetch" or "explain_code" => TranscriptIcons.Page,
        "ui_inspect" or "ui_do" or "ui_find" or "ui_click" or "ui_type" or "ui_read" or "ui_click_at" or "ui_list_windows"
            or "ui_press_keys" or "ask_lumi" => TranscriptIcons.Desktop,
        "save_memory" or "update_memory" or "recall_memory" or "delete_memory" or "manage_memories" => TranscriptIcons.Memory,
        "fetch_skill" or "skill" or "manage_skills" => TranscriptIcons.Skill,
        "manage_projects" => TranscriptIcons.Project,
        "manage_lumis" => TranscriptIcons.Agent,
        "manage_mcps" or "manage_plugins" => TranscriptIcons.Connector,
        "manage_settings" => TranscriptIcons.Edit,
        "manage_current_chat" or "search_chats" or "read_chat" => TranscriptIcons.Chat,
        "manage_chats" => TranscriptIcons.Chats,
        "generate_tests" => TranscriptIcons.Test,
        "analyze_project" => TranscriptIcons.Mixed,
        "update_todo" or "manage_todo_list" => TranscriptIcons.Plan,
        "sql" => TranscriptIcons.Data,
        "ask_question" or "ask_input" => TranscriptIcons.Question,
        _ when IsSubagentTool(toolName) => TranscriptIcons.Agent,
        _ => ChatStrategies.Tool(toolName)?.Icon ?? TranscriptIcons.Tool
    };

    public static bool IsFileEditTool(string toolName)
        => toolName is "edit" or "edit_file" or "str_replace" or "str_replace_editor"
            or "replace_string_in_file" or "insert" or "create" or "write_file"
            or "create_file" or "create_and_write_file" or "write" or "save_file"
            or "multi_replace_string_in_file" or "apply_patch";

    public static bool IsFileCreateTool(string toolName)
        => toolName is "create" or "write_file" or "create_file" or "write"
            or "save_file" or "create_and_write_file";

    /// <summary>Tools that produce no meaningful expandable detail and can be rendered as compact pills.</summary>
    public static bool IsCompactEligible(string toolName)
        => toolName is "view" or "read_file" or "read"
            or "grep" or "glob"
            or "recall_memory"
            or "search_chats" or "read_chat"
            or "report_intent"
            or "announce_file" or "fetch_skill" or "skill"
            or "ui_list_windows" or "ui_read"
            || toolName.StartsWith("DotSight-", StringComparison.Ordinal)
            || toolName.StartsWith("Avalonia-MCP-", StringComparison.Ordinal)
            || toolName.StartsWith("avalonia-mcp-", StringComparison.Ordinal);

    /// <summary>
    /// Maps a tool call to a user-friendly display name and summary line.
    /// </summary>
    public static (string Name, string? Info) GetFriendlyToolDisplay(
        string toolName, string? author, string? argsJson, string? displaySkillName = null)
    {
        switch (toolName)
        {
            case "web_fetch":
            case "lumi_fetch":
            {
                var url = ExtractJsonField(argsJson, "url");
                string? domain = null;
                if (url is not null && Uri.TryCreate(url, UriKind.Absolute, out var uri))
                    domain = uri.Host;
                return (Loc.Tool_ReadingWebsite, domain ?? url);
            }
            case "web_search":
            {
                var query = ExtractJsonField(argsJson, "query");
                return (Loc.Tool_SearchingWeb, query);
            }
            case "read_source" or "act_on_source" or "manage_sources":
                return (FormatToolStatusName(toolName, argsJson), null);
            case "view":
            {
                var path = ExtractJsonField(argsJson, "path");
                if (path is null) return (Loc.Tool_ReadingFile, null);
                var ext = Path.GetExtension(path);
                var fileName = GetDisplayFileName(path);
                return string.IsNullOrEmpty(ext)
                    ? (Loc.Tool_ListingDirectory, fileName)
                    : (Loc.Tool_ReadingFile, fileName);
            }
            case "create" or "write_file" or "create_file" or "write" or "save_file" or "create_and_write_file":
                return (Loc.Tool_CreatingFile, ExtractShortFileName(argsJson));
            case "edit" or "edit_file" or "str_replace" or "str_replace_editor"
                or "replace_string_in_file" or "insert":
                return (Loc.Tool_EditingFile, ExtractShortFileName(argsJson));
            case "apply_patch":
                return (Loc.Tool_EditingFiles, null);
            case "multi_replace_string_in_file":
                return (Loc.Tool_EditingFiles, ExtractShortFileName(argsJson));
            case "powershell" or "run_in_terminal" or "bash" or "shell":
            {
                var cmd = ExtractJsonField(argsJson, "command");
                var summary = SummarizeCommand(cmd);
                return (GetCommandTitle(argsJson) ?? Loc.Tool_RunningCommand, summary ?? TruncateCommand(cmd));
            }
            case "grep" or "grep_search" or "search_files":
                return (Loc.Tool_SearchingFiles, ExtractJsonField(argsJson, "query"));
            case "file_search" or "find":
                return (Loc.Tool_FindingFiles, ExtractJsonField(argsJson, "query"));
            case "semantic_search":
                return (Loc.Tool_SearchingCodebase, ExtractJsonField(argsJson, "query"));
            case "delete_file" or "delete" or "rm":
                return (Loc.Tool_DeletingFile, ExtractShortFileName(argsJson));
            case "browser":
            case BrowserOpenToolName:
                return (Loc.Tool_OpeningPage, ExtractJsonField(argsJson, "url"));
            case "browser_look":
            case BrowserLookToolName:
                return (Loc.Tool_BrowserSnapshot, null);
            case "browser_find":
            case BrowserFindToolName:
                return (Loc.Tool_FindingElement, ExtractJsonField(argsJson, "query"));
            case "browser_do":
            case BrowserDoToolName:
                return (Loc.Tool_Action, ExtractJsonField(argsJson, "action"));
            case "browser_js":
            case BrowserJsToolName:
                return (Loc.Tool_BrowserEvaluate, null);
            case BrowserTabsToolName:
            {
                var action = ExtractJsonField(argsJson, "action");
                var target = ExtractJsonField(argsJson, "tabId") ?? ExtractJsonField(argsJson, "url");
                return (Loc.Tool_ManagingBrowserTabs, target is null ? action : $"{action}: {target}");
            }
            case BrowserScreenshotToolName:
                return (Loc.Tool_BrowserScreenshot, ExtractJsonField(argsJson, "tabId"));
            case ImageGenerationToolName:
                return (GetImageGenerationName(argsJson), SummarizeImagePrompt(ExtractJsonField(argsJson, "prompt")));
            case "save_memory":
                return (Loc.Tool_Remembering, ExtractJsonField(argsJson, "key"));
            case "update_memory":
                return (Loc.Tool_UpdatingMemory, ExtractJsonField(argsJson, "key"));
            case "delete_memory":
                return (Loc.Tool_Forgetting, ExtractJsonField(argsJson, "key"));
            case "recall_memory":
                return (Loc.Tool_Recalling, ExtractJsonField(argsJson, "key"));
            case "announce_file":
                return (Loc.Tool_SharingFile, ExtractShortFileName(argsJson));
            case "fetch_skill":
            case "skill":
            {
                var skillName = displaySkillName
                    ?? ExtractJsonField(argsJson, toolName == "skill" ? "skill" : "name");
                return !string.IsNullOrWhiteSpace(skillName)
                    ? (string.Format(Loc.Tool_UsingNamedSkill, skillName), null)
                    : (Loc.Tool_FetchingSkill, null);
            }
            case "manage_projects":
                return (Loc.Tool_ManagingProjects, ExtractJsonField(argsJson, "action"));
            case "manage_skills":
                return (Loc.Tool_ManagingSkills, ExtractJsonField(argsJson, "action"));
            case "manage_lumis":
                return (Loc.Tool_ManagingAgents, ExtractJsonField(argsJson, "action"));
            case "manage_mcps":
                return (Loc.Tool_ManagingConnectors, ExtractJsonField(argsJson, "action"));
            case "manage_plugins":
            case "manage_settings":
            {
                var settings = toolName == "manage_settings";
                var action = ExtractJsonField(argsJson, "action");
                var target = settings ? ExtractJsonField(argsJson, "key")
                    : ExtractJsonField(argsJson, "identifier") ?? ExtractJsonField(argsJson, "query");
                if (settings && string.Equals(action?.Trim(), "set", StringComparison.OrdinalIgnoreCase)
                    && ExtractJsonField(argsJson, "value") is { } value)
                    target = $"{target} = {value}";
                var info = string.IsNullOrWhiteSpace(target) ? action
                    : string.IsNullOrWhiteSpace(action) ? target : $"{action}: {target}";
                return (settings ? Loc.Tool_ManagingSettings : Loc.Tool_ManagingPlugins, info);
            }
            case "manage_memories":
                return (Loc.Tool_ManagingMemories, ExtractJsonField(argsJson, "action"));
            case "manage_current_chat":
            {
                var action = ExtractJsonField(argsJson, "action");
                var target = ExtractJsonField(argsJson, "title")
                    ?? ExtractJsonField(argsJson, "workspace");
                var info = string.IsNullOrWhiteSpace(target)
                    ? action
                    : string.IsNullOrWhiteSpace(action) ? target : $"{action}: {target}";
                var label = string.Equals(action, "get", StringComparison.OrdinalIgnoreCase)
                    ? Loc.Tool_InspectingCurrentChat
                    : Loc.Tool_UpdatingCurrentChat;
                return (label, string.IsNullOrWhiteSpace(info) ? null : info);
            }
            case var _ when ChatStrategies.Tool(toolName) is { } info:
                return (info.Label(), info.Detail?.Invoke(argsJson));
            case "manage_chats":
            {
                var action = ExtractJsonField(argsJson, "action");
                var target = ExtractJsonField(argsJson, "title")
                    ?? ExtractJsonField(argsJson, "identifier")
                    ?? ExtractJsonField(argsJson, "query");
                var info = string.IsNullOrWhiteSpace(target)
                    ? action
                    : string.IsNullOrWhiteSpace(action) ? target : $"{action}: {target}";
                return (Loc.Tool_OrchestratingChats, string.IsNullOrWhiteSpace(info) ? null : info);
            }
            case "search_chats":
            {
                var query = ExtractJsonField(argsJson, "query");
                return (Loc.Tool_SearchingChats, string.IsNullOrWhiteSpace(query) ? Loc.Tool_RecentChats : query);
            }
            case "read_chat":
                return (Loc.Tool_ReadingChat, ExtractJsonField(argsJson, "chat"));
            case "ask_lumi":
                return (FormatToolStatusName(toolName, argsJson), ExtractJsonField(argsJson, "device"));
            case "ask_question":
            case "ask_input":
                return (Loc.Tool_AskingQuestion, null);
            case "ui_inspect":
                return (Loc.Tool_InspectingWindow, ExtractJsonField(argsJson, "title"));
            case "ui_do":
                return (Loc.Tool_AutomatingWindow, ExtractJsonField(argsJson, "title"));
            case "ui_screenshot":
                return (Loc.Tool_TakingScreenshot, ExtractJsonField(argsJson, "title"));
            case "ui_click_at":
                return (Loc.Tool_ClickingControl, ExtractJsonField(argsJson, "captureId"));
            case "ui_find":
                return (Loc.Tool_FindingElement, ExtractJsonField(argsJson, "query"));
            case "ui_click":
                return (Loc.Tool_ClickingControl, ExtractJsonField(argsJson, "elementId"));
            case "ui_type":
                return (Loc.Tool_TypingInControl, ExtractJsonField(argsJson, "elementId"));
            case "ui_press_keys":
                return (Loc.Tool_PressingKeys, ExtractJsonField(argsJson, "keys"));
            case "ui_read":
                return (Loc.Tool_ReadingControl, ExtractJsonField(argsJson, "elementId"));
            case "code_review":
                return (Loc.Tool_ReviewingCode, ExtractJsonField(argsJson, "language"));
            case "generate_tests":
            {
                var lang = ExtractJsonField(argsJson, "language");
                var fw = ExtractJsonField(argsJson, "framework");
                return (Loc.Tool_GeneratingTests, fw is not null ? $"{lang} ({fw})" : lang);
            }
            case "explain_code":
                return (Loc.Tool_ExplainingCode, ExtractJsonField(argsJson, "language"));
            case "analyze_project":
                return (Loc.Tool_AnalyzingProject, null);
            case "sql":
                return (GetCommandTitle(argsJson) ?? Loc.Tool_RunningQuery,
                    SummarizeQuery(ExtractJsonField(argsJson, "query")));
            case "task":
            {
                var agentType = FormatAgentName(ExtractJsonField(argsJson, "agent_type")) ?? Loc.FieldLabel_Agent;
                var desc = ExtractJsonField(argsJson, "description");
                return (string.Format(Loc.Tool_RunningAgent, agentType), desc);
            }
            default:
            {
                // agent:explore, agent:task, agent:Coding Lumi, etc.
                if (toolName.StartsWith("agent:", StringComparison.Ordinal))
                {
                    var agentName = GetSubagentDisplayName(toolName, argsJson, author);
                    var desc = GetSubagentTaskDescription(toolName, argsJson)
                        ?? GetSubagentDescription(argsJson);
                    return (string.Format(Loc.Tool_RunningAgent, agentName), desc);
                }
                var displayName = author ?? FormatToolNameFriendly(toolName);
                var info = ExtractToolSummary(argsJson);
                return (displayName, info);
            }
        }
    }

    /// <summary>
    /// Formats tool arguments into a human-readable summary.
    /// </summary>
    public static string? FormatToolArgsFriendly(string toolName, string? argsJson, string? displaySkillName = null)
    {
        if (string.IsNullOrWhiteSpace(argsJson)) return null;

        if (toolName.StartsWith("agent:", StringComparison.Ordinal))
        {
            var taskDescription = GetSubagentTaskDescription(toolName, argsJson);
            var agentDescription = GetSubagentDescription(argsJson);
            var mode = GetSubagentModeLabel(argsJson);
            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(taskDescription))
                sb.AppendLine($"**{Loc.Subagent_Task}:** {taskDescription}");
            if (!string.IsNullOrWhiteSpace(agentDescription))
                sb.AppendLine($"**{Loc.FieldLabel_Agent}:** {agentDescription}");
            if (!string.IsNullOrWhiteSpace(mode))
                sb.AppendLine($"**{Loc.FieldLabel_Mode}:** {mode}");
            return sb.Length > 0 ? sb.ToString().TrimEnd() : null;
        }

        if (toolName == "apply_patch")
            return null;

        try
        {
            using var doc = JsonDocument.Parse(argsJson);
            var root = doc.RootElement;

            switch (toolName)
            {
                case "web_fetch":
                {
                    var url = GetString(root, "url");
                    return url is not null ? $"**{Loc.FieldLabel_URL}:** {url}" : null;
                }
                case "view":
                {
                    var path = GetString(root, "path");
                    if (path is null) break;
                    var fileName = GetDisplayFileName(path);
                    var dir = Path.GetDirectoryName(path);
                    if (string.IsNullOrEmpty(Path.GetExtension(path)))
                        return $"**{Loc.FieldLabel_Path}:** `{path}`";
                    var sb = new StringBuilder();
                    sb.AppendLine($"**{Loc.FieldLabel_File}:** `{fileName}`");
                    if (!string.IsNullOrEmpty(dir))
                        sb.AppendLine($"**{Loc.FieldLabel_Location}:** `{dir}`");
                    return sb.ToString().TrimEnd();
                }
                case "powershell":
                case "bash":
                case "shell":
                {
                    var cmd = GetString(root, "command");
                    if (string.IsNullOrEmpty(cmd)) return null;
                    var lang = toolName == "powershell" ? "powershell" : "bash";
                    return $"```{lang}\n{cmd.Trim()}\n```";
                }
                case "sql":
                {
                    var query = GetString(root, "query");
                    return !string.IsNullOrEmpty(query) ? $"```sql\n{query.Trim()}\n```" : null;
                }
                case "task":
                {
                    var prompt = GetString(root, "prompt");
                    if (prompt is null) break;
                    var truncated = prompt.Length > 200 ? prompt[..197] + "..." : prompt;
                    return $"**{Loc.FieldLabel_Prompt}:** {truncated}";
                }
                case "fetch_skill":
                    return GetString(root, "name") is { } skillName ? $"**{Loc.FieldLabel_Skill}:** {skillName}" : null;
                case ImageGenerationToolName:
                    return FormatImageGenerationArgs(root);
                case "skill":
                    return (displaySkillName ?? GetString(root, "skill")) is { } nativeSkillName
                        ? $"**{Loc.FieldLabel_Skill}:** {nativeSkillName}" : null;
                case "report_intent":
                    return GetString(root, "intent") is { } intent ? $"{Loc.FieldLabel_Intent}: {intent}" : null;
                case "read_powershell":
                case "stop_powershell":
                    return null;
                case "create":
                case "write_file":
                case "create_file":
                case "edit":
                case "edit_file":
                case "str_replace":
                case "str_replace_editor":
                case "replace_string_in_file":
                case "insert":
                {
                    var path = GetString(root, "filePath") ?? GetString(root, "path");
                    if (path is null) break;
                    var fn = GetDisplayFileName(path);
                    var dir = Path.GetDirectoryName(path);
                    var sb = new StringBuilder();
                    sb.AppendLine($"**{Loc.FieldLabel_File}:** `{fn}`");
                    if (!string.IsNullOrEmpty(dir))
                        sb.AppendLine($"**{Loc.FieldLabel_Location}:** `{dir}`");
                    return sb.ToString().TrimEnd();
                }
                case "multi_replace_string_in_file":
                {
                    if (root.TryGetProperty("replacements", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        var count = arr.GetArrayLength();
                        string? firstFile = null;
                        foreach (var item in arr.EnumerateArray())
                        {
                            if (item.TryGetProperty("filePath", out var fpVal))
                            { firstFile = GetDisplayFileName(fpVal.GetString()); break; }
                        }
                        if (firstFile is not null)
                            return count > 1
                                ? string.Format(Loc.Tool_FileAndMore, firstFile, count - 1)
                                : $"**{Loc.FieldLabel_File}:** `{firstFile}`";
                    }
                    break;
                }
                case "save_memory":
                {
                    var key = GetString(root, "key");
                    var content = GetString(root, "content");
                    if (key is null) break;
                    var result = $"**{Loc.FieldLabel_Key}:** {key}";
                    if (content is not null)
                        result += $"\n**{Loc.FieldLabel_Content}:** {(content.Length > 120 ? content[..120] + "\u2026" : content)}";
                    return result;
                }
                case "update_memory":
                {
                    var key = GetString(root, "key");
                    var content = GetString(root, "content");
                    var newKey = GetString(root, "newKey");
                    if (key is null) break;
                    var result = $"**{Loc.FieldLabel_Key}:** {key}";
                    if (newKey is not null) result += $"\n**{Loc.FieldLabel_NewKey}:** {newKey}";
                    if (content is not null)
                        result += $"\n**{Loc.FieldLabel_Content}:** {(content.Length > 120 ? content[..120] + "\u2026" : content)}";
                    return result;
                }
                case "delete_memory":
                case "recall_memory":
                    return GetString(root, "key") is { } k ? $"**{Loc.FieldLabel_Key}:** {k}" : null;
            }

            return FormatGenericArgs(root);
        }
        catch
        {
            return argsJson;
        }
    }

    public static string? ExtractJsonField(string? json, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty(fieldName, out var val) ? val.GetString() : null;
        }
        catch { return null; }
    }

    public static string GetSubagentDisplayName(string toolName, string? argsJson, string? author)
        => GetSubagentDisplayName(toolName, SubagentPayload.Parse(argsJson), author);

    /// <summary>Single-parse overload — see <see cref="SubagentPayload"/>.</summary>
    public static string GetSubagentDisplayName(string toolName, in SubagentPayload payload, string? author)
    {
        if (!string.IsNullOrWhiteSpace(payload.AgentDisplayName))
            return payload.AgentDisplayName;

        if (toolName == "task")
        {
            var agentType = FormatAgentName(payload.AgentType);
            if (!string.IsNullOrWhiteSpace(agentType))
                return agentType;
        }

        if (toolName.StartsWith("agent:", StringComparison.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(payload.AgentName))
                return FormatAgentName(payload.AgentName) ?? payload.AgentName;

            var suffix = toolName["agent:".Length..];
            if (!string.IsNullOrWhiteSpace(suffix))
                return FormatAgentName(suffix) ?? suffix;
        }

        return !string.IsNullOrWhiteSpace(author) ? author : Loc.FieldLabel_Agent;
    }

    public static string? GetSubagentTaskDescription(string toolName, string? argsJson)
        => string.IsNullOrWhiteSpace(argsJson)
            ? null
            : GetSubagentTaskDescription(toolName, SubagentPayload.Parse(argsJson));

    /// <summary>Single-parse overload — see <see cref="SubagentPayload"/>.</summary>
    public static string? GetSubagentTaskDescription(string toolName, in SubagentPayload payload)
        => toolName == "task" || toolName.StartsWith("agent:", StringComparison.Ordinal)
            ? payload.Description
            : null;

    public static string? GetSubagentDescription(string? argsJson)
        => ExtractJsonField(argsJson, "agentDescription");

    public static string? GetSubagentModeLabel(string? argsJson)
        => GetSubagentModeLabel(SubagentPayload.Parse(argsJson));

    /// <summary>Single-parse overload — see <see cref="SubagentPayload"/>.</summary>
    public static string? GetSubagentModeLabel(in SubagentPayload payload)
        => payload.Mode?.Trim().ToLowerInvariant() switch
        {
            null or "" => null,
            "background" => Loc.Tool_ModeBackground,
            "sync" => Loc.Tool_ModeSync,
            "async" => Loc.Tool_ModeAsync,
            _ => FormatAgentName(payload.Mode)
        };

    public static string? GetSubagentModelName(string? argsJson)
        => ExtractJsonField(argsJson, "model");

    /// <summary>
    /// The instruction the sub-agent received. Reads the sub-agent payload's <c>prompt</c> field,
    /// which is seeded from the raw task-tool arguments before they are replaced.
    /// </summary>
    public static string? GetSubagentPrompt(string? argsJson)
        => GetSubagentPrompt(SubagentPayload.Parse(argsJson));

    /// <summary>Single-parse overload — see <see cref="SubagentPayload"/>.</summary>
    public static string? GetSubagentPrompt(in SubagentPayload payload)
        => string.IsNullOrWhiteSpace(payload.Prompt) ? null : payload.Prompt;

    /// <summary>Raw <c>entries</c> array of a sub-agent's ordered run log, or null when absent.</summary>
    public static string? GetSubagentRunEntriesJson(string? argsJson)
    {
        if (string.IsNullOrWhiteSpace(argsJson))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(argsJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("entries", out var entries)
                && entries.ValueKind == JsonValueKind.Array
                    ? entries.GetRawText()
                    : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Parsed, ordered run log of a sub-agent's finalized assistant/reasoning messages.</summary>
    public static IReadOnlyList<SubagentRunEntry> GetSubagentRunEntries(string? argsJson)
        => SubagentRunLog.Parse(GetSubagentRunEntriesJson(argsJson));

    /// <summary>Extracts all file diffs from tool call args JSON.</summary>
    public static List<(string FilePath, string? OldText, string? NewText)> ExtractAllDiffs(string toolName, string? argsJson)
    {
        var results = new List<(string FilePath, string? OldText, string? NewText)>();
        if (string.IsNullOrWhiteSpace(argsJson)) return results;

        if (toolName == "apply_patch")
            return ExtractApplyPatchDiffs(argsJson);

        try
        {
            using var doc = JsonDocument.Parse(argsJson);
            var root = doc.RootElement;

            if (toolName is "multi_replace_string_in_file")
            {
                if (root.TryGetProperty("replacements", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in arr.EnumerateArray())
                    {
                        var fp = item.TryGetProperty("filePath", out var fpVal) ? fpVal.GetString()
                            : item.TryGetProperty("path", out var pVal) ? pVal.GetString() : null;
                        if (fp is null) continue;
                        var old = item.TryGetProperty("oldString", out var osVal) ? osVal.GetString() : null;
                        var nw = item.TryGetProperty("newString", out var nsVal) ? nsVal.GetString() : null;
                        results.Add((fp, old, nw));
                    }
                }
                return results;
            }

            var filePath = root.TryGetProperty("filePath", out var f) ? f.GetString()
                : root.TryGetProperty("path", out var p) ? p.GetString()
                : root.TryGetProperty("file", out var fi) ? fi.GetString() : null;
            if (filePath is null) return results;

            var oldText = root.TryGetProperty("oldString", out var o) ? o.GetString()
                : root.TryGetProperty("old_str", out var os) ? os.GetString() : null;
            var newText = root.TryGetProperty("newString", out var n) ? n.GetString()
                : root.TryGetProperty("new_str", out var ns) ? ns.GetString()
                : root.TryGetProperty("content", out var c) ? c.GetString()
                : root.TryGetProperty("file_text", out var ft) ? ft.GetString()
                : root.TryGetProperty("insert_text", out var it) ? it.GetString() : null;

            results.Add((filePath, oldText, newText));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
        }
        return results;
    }

    private static List<(string FilePath, string? OldText, string? NewText)> ExtractApplyPatchDiffs(string? args)
    {
        var results = new List<(string FilePath, string? OldText, string? NewText)>();
        var patch = ExtractPatchText(args);
        if (string.IsNullOrWhiteSpace(patch))
            return results;

        var lines = patch.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.StartsWith("*** Add File: ", StringComparison.Ordinal))
            {
                var filePath = line["*** Add File: ".Length..].Trim();
                var added = new List<string>();
                while (++i < lines.Length && !IsPatchBoundary(lines[i]))
                {
                    if (lines[i].StartsWith('+') && !lines[i].StartsWith("+++", StringComparison.Ordinal))
                        added.Add(lines[i][1..]);
                }
                i--;
                if (!string.IsNullOrWhiteSpace(filePath))
                    results.Add((filePath, null, string.Join('\n', added)));
                continue;
            }

            if (line.StartsWith("*** Update File: ", StringComparison.Ordinal))
            {
                var filePath = line["*** Update File: ".Length..].Trim();
                var oldLines = new List<string>();
                var newLines = new List<string>();
                while (++i < lines.Length && !IsPatchBoundary(lines[i]))
                {
                    if (lines[i].StartsWith('+') && !lines[i].StartsWith("+++", StringComparison.Ordinal))
                        newLines.Add(lines[i][1..]);
                    else if (lines[i].StartsWith('-') && !lines[i].StartsWith("---", StringComparison.Ordinal))
                        oldLines.Add(lines[i][1..]);
                }
                i--;
                if (!string.IsNullOrWhiteSpace(filePath))
                    results.Add((filePath, string.Join('\n', oldLines), string.Join('\n', newLines)));
                continue;
            }

            if (line.StartsWith("*** Delete File: ", StringComparison.Ordinal))
            {
                var filePath = line["*** Delete File: ".Length..].Trim();
                if (!string.IsNullOrWhiteSpace(filePath))
                    results.Add((filePath, string.Empty, null));
            }
        }

        return results;
    }

    private static bool IsPatchBoundary(string line)
        => line.StartsWith("*** Add File: ", StringComparison.Ordinal)
           || line.StartsWith("*** Update File: ", StringComparison.Ordinal)
           || line.StartsWith("*** Delete File: ", StringComparison.Ordinal)
           || line.StartsWith("*** End Patch", StringComparison.Ordinal);

    private static string? ExtractPatchText(string? args)
    {
        if (string.IsNullOrWhiteSpace(args))
            return null;

        var trimmed = args.Trim();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('"'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.String)
                    return doc.RootElement.GetString();

                foreach (var fieldName in new[] { "patch", "input", "text", "content" })
                {
                    if (doc.RootElement.TryGetProperty(fieldName, out var value)
                        && value.ValueKind == JsonValueKind.String)
                    {
                        return value.GetString();
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // Fall through and treat the tool input as the raw patch text.
            }
        }

        return args;
    }

    public sealed class TodoStepSnapshot
    {
        public int Id { get; init; }
        public string Title { get; init; } = string.Empty;
        public string Status { get; init; } = "not-started";
    }

    public static List<TodoStepSnapshot> ParseTodoSteps(string? argsJson)
    {
        var result = new List<TodoStepSnapshot>();
        if (string.IsNullOrWhiteSpace(argsJson)) return result;

        try
        {
            using var doc = JsonDocument.Parse(argsJson);
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("todos", out var todosText)
                && todosText.ValueKind == JsonValueKind.String)
            {
                var parsed = ParseTodoChecklist(todosText.GetString());
                if (parsed.Count > 0) return parsed;
            }

            JsonElement list = default;
            var hasList = (root.ValueKind == JsonValueKind.Object
                           && (root.TryGetProperty("todoList", out list)
                               || root.TryGetProperty("todo", out list)
                               || root.TryGetProperty("items", out list)
                               || root.TryGetProperty("tasks", out list)
                               || root.TryGetProperty("todos", out list)))
                          || root.ValueKind == JsonValueKind.Array;

            if (!hasList) return result;
            if (root.ValueKind == JsonValueKind.Array) list = root;
            if (list.ValueKind != JsonValueKind.Array) return result;

            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;

                var title = GetString(item, "title")
                            ?? GetString(item, "step")
                            ?? GetString(item, "name")
                            ?? GetString(item, "label")
                            ?? string.Empty;
                if (string.IsNullOrWhiteSpace(title)) continue;

                var status = GetString(item, "status") ?? GetString(item, "state") ?? "not-started";
                var id = 0;
                if (item.TryGetProperty("id", out var idEl))
                {
                    if (idEl.ValueKind == JsonValueKind.Number) id = idEl.GetInt32();
                    else if (idEl.ValueKind == JsonValueKind.String) _ = int.TryParse(idEl.GetString(), out id);
                }

                result.Add(new TodoStepSnapshot { Id = id, Title = title, Status = status });
            }
        }
        catch { }
        return result;
    }

    public static string FormatFileSize(long bytes) => bytes switch
    {
        < 1024 => string.Format(Loc.FileSize_B, bytes),
        < 1024 * 1024 => string.Format(Loc.FileSize_KB, $"{bytes / 1024.0:F1}"),
        < 1024 * 1024 * 1024 => string.Format(Loc.FileSize_MB, $"{bytes / (1024.0 * 1024):F1}"),
        _ => string.Format(Loc.FileSize_GB, $"{bytes / (1024.0 * 1024 * 1024):F2}")
    };

    // ── Private helpers ──────────────────────────────────

    private static string? GetString(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string? FormatGenericArgs(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return root.ToString();
        var sb = new StringBuilder();
        foreach (var prop in root.EnumerateObject())
        {
            var label = FriendlyFieldName(prop.Name);
            var value = prop.Value.ValueKind switch
            {
                JsonValueKind.String => prop.Value.GetString() ?? "",
                JsonValueKind.True => Loc.Bool_Yes,
                JsonValueKind.False => Loc.Bool_No,
                JsonValueKind.Number => prop.Value.ToString(),
                _ => prop.Value.ToString()
            };
            if (value.Length > 200) value = value[..197] + "...";
            sb.AppendLine($"**{label}:** {value}");
        }
        return sb.Length > 0 ? sb.ToString().TrimEnd() : null;
    }

    private static string FriendlyFieldName(string fieldName) => fieldName switch
    {
        "url" => Loc.FieldLabel_URL,
        "filePath" or "file_path" => Loc.FieldLabel_File,
        "path" => Loc.FieldLabel_Path,
        "query" => Loc.FieldLabel_SearchQuery,
        "command" => Loc.FieldLabel_Command,
        "description" => Loc.FieldLabel_Description,
        "initial_wait" => Loc.FieldLabel_Timeout,
        "intent" => Loc.FieldLabel_Intent,
        "content" => Loc.FieldLabel_Content,
        "text" => Loc.FieldLabel_Text,
        "language" => Loc.FieldLabel_Language,
        "timeout" => Loc.FieldLabel_Timeout,
        "args" or "arguments" => Loc.FieldLabel_Arguments,
        "input" => Loc.FieldLabel_Input,
        "output" => Loc.FieldLabel_Output,
        "name" => Loc.FieldLabel_Name,
        "type" => Loc.FieldLabel_Type,
        "format" => Loc.FieldLabel_Format,
        "limit" => Loc.FieldLabel_Limit,
        "offset" => Loc.FieldLabel_StartAt,
        "count" => Loc.FieldLabel_Count,
        _ => CapitalizeFirst(fieldName.Replace('_', ' '))
    };

    private static string CapitalizeFirst(string s)
        => string.IsNullOrEmpty(s) ? s : char.ToUpper(s[0]) + s[1..];

    private static string? ExtractShortFileName(string? argsJson)
    {
        if (string.IsNullOrWhiteSpace(argsJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(argsJson);
            var root = doc.RootElement;
            string? fullPath = null;
            if (root.TryGetProperty("filePath", out var fp)) fullPath = fp.GetString();
            else if (root.TryGetProperty("path", out var p)) fullPath = p.GetString();
            else if (root.TryGetProperty("file", out var f)) fullPath = f.GetString();
            else if (root.TryGetProperty("filename", out var fn)) fullPath = fn.GetString();
            else if (root.TryGetProperty("file_path", out var fp2)) fullPath = fp2.GetString();
            else if (root.TryGetProperty("replacements", out var repl) && repl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in repl.EnumerateArray())
                {
                    if (item.TryGetProperty("filePath", out var rfp)) { fullPath = rfp.GetString(); break; }
                    if (item.TryGetProperty("path", out var rp)) { fullPath = rp.GetString(); break; }
                }
            }
            return fullPath is not null ? GetDisplayFileName(fullPath) : null;
        }
        catch { return null; }
    }

    private static string? SummarizeCommand(string? cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return null;
        var firstLine = cmd.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(l => !l.TrimStart().StartsWith('#'))?.Trim();
        if (firstLine is null) return null;

        // POSIX command aliases (cat/cp/rm/tar/which/...) are recognized only off Windows. On Windows
        // the shell tool is PowerShell where these are built-in aliases (cat->Get-Content, cp->Copy-Item,
        // rm->Remove-Item) that the transcript has always shown verbatim — labeling them here would
        // silently change Windows behavior. dir/ls were already in the legacy mapping, so they stay
        // unconditional to preserve exact Windows parity.
        var posix = !OperatingSystem.IsWindows();

        if (firstLine.StartsWith("Get-Content", StringComparison.OrdinalIgnoreCase)
            || (posix && (firstLine.StartsWith("cat ", StringComparison.OrdinalIgnoreCase)
                || firstLine.StartsWith("head ", StringComparison.OrdinalIgnoreCase)
                || firstLine.StartsWith("tail ", StringComparison.OrdinalIgnoreCase)))) return Loc.Cmd_ReadingFileContents;
        if (firstLine.StartsWith("Get-ChildItem", StringComparison.OrdinalIgnoreCase)
            || firstLine.StartsWith("dir ", StringComparison.OrdinalIgnoreCase)
            || firstLine.StartsWith("ls ", StringComparison.OrdinalIgnoreCase)) return Loc.Cmd_ListingFiles;
        if (firstLine.StartsWith("Copy-Item", StringComparison.OrdinalIgnoreCase)
            || (posix && firstLine.StartsWith("cp ", StringComparison.OrdinalIgnoreCase))) return Loc.Cmd_CopyingFiles;
        if (firstLine.StartsWith("Remove-Item", StringComparison.OrdinalIgnoreCase)
            || (posix && firstLine.StartsWith("rm ", StringComparison.OrdinalIgnoreCase))) return Loc.Cmd_CleaningUp;
        if (firstLine.StartsWith("Expand-Archive", StringComparison.OrdinalIgnoreCase)
            || (posix && (firstLine.StartsWith("tar ", StringComparison.OrdinalIgnoreCase)
                || firstLine.StartsWith("unzip ", StringComparison.OrdinalIgnoreCase)))) return Loc.Cmd_ExtractingArchive;
        if (firstLine.StartsWith("Get-Command", StringComparison.OrdinalIgnoreCase)
            || (posix && (firstLine.StartsWith("which ", StringComparison.OrdinalIgnoreCase)
                || firstLine.StartsWith("command -v", StringComparison.OrdinalIgnoreCase)))) return Loc.Cmd_CheckingTools;
        if (firstLine.StartsWith("Install-", StringComparison.OrdinalIgnoreCase)
            || (posix && firstLine.StartsWith("brew install", StringComparison.OrdinalIgnoreCase))) return Loc.Cmd_InstallingPackage;
        if (firstLine.StartsWith("pip install", StringComparison.OrdinalIgnoreCase)) return Loc.Cmd_InstallingPython;
        if (firstLine.StartsWith("npm install", StringComparison.OrdinalIgnoreCase)) return Loc.Cmd_InstallingNpm;
        if (firstLine.StartsWith("cd ", StringComparison.OrdinalIgnoreCase)) return Loc.Cmd_NavigatingDirs;
        if (firstLine.Contains("New-Object -ComObject Word", StringComparison.OrdinalIgnoreCase)) return Loc.Cmd_OpeningWord;
        if (firstLine.Contains("New-Object -ComObject PowerPoint", StringComparison.OrdinalIgnoreCase)) return Loc.Cmd_OpeningPowerPoint;
        if (firstLine.Contains("New-Object -ComObject Excel", StringComparison.OrdinalIgnoreCase)) return Loc.Cmd_OpeningExcel;
        return null;
    }

    private static string? TruncateCommand(string? cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return null;
        var firstLine = cmd.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        if (firstLine is null) return null;
        return firstLine.Length > 60 ? firstLine[..57] + "..." : firstLine;
    }

    private static string FormatToolNameFriendly(string toolName)
    {
        if (string.IsNullOrEmpty(toolName)) return Loc.Tool_Action;
        var cleaned = toolName.Replace('_', ' ').Replace('.', ' ').Trim();
        return cleaned.Length == 0 ? Loc.Tool_Action : char.ToUpper(cleaned[0]) + cleaned[1..];
    }

    private static string? FormatAgentName(string? agentName)
    {
        if (string.IsNullOrWhiteSpace(agentName))
            return null;

        var normalized = agentName.Replace('-', '_');
        return FormatSnakeCaseToTitle(normalized);
    }

    private static string? ExtractToolSummary(string? argsJson)
    {
        if (string.IsNullOrWhiteSpace(argsJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(argsJson);
            var root = doc.RootElement;
            if (root.TryGetProperty("url", out var url)) return url.GetString();
            if (root.TryGetProperty("path", out var path)) return path.GetString();
            if (root.TryGetProperty("filePath", out var filePath)) return filePath.GetString();
            if (root.TryGetProperty("query", out var query)) return query.GetString();
            if (root.TryGetProperty("command", out var cmd)) return cmd.GetString();
            return null;
        }
        catch { return null; }
    }

    private static List<TodoStepSnapshot> ParseTodoChecklist(string? checklist)
    {
        var result = new List<TodoStepSnapshot>();
        if (string.IsNullOrWhiteSpace(checklist)) return result;

        var lines = checklist.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var index = 1;
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;

            bool isDone;
            string title;
            if (line.StartsWith("- [x]", StringComparison.OrdinalIgnoreCase))
            { isDone = true; title = line[5..].Trim(); }
            else if (line.StartsWith("- [ ]", StringComparison.OrdinalIgnoreCase))
            { isDone = false; title = line[5..].Trim(); }
            else
            { isDone = false; title = line.TrimStart('-', '*', ' ').Trim(); }

            if (string.IsNullOrWhiteSpace(title)) continue;
            result.Add(new TodoStepSnapshot { Id = index++, Title = title, Status = isDone ? "completed" : "in-progress" });
        }
        return result;
    }
}
