using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Lumi.Services;

/// <summary>
/// Wraps Lumi's custom <see cref="AIFunction"/> definitions with concise descriptions and shortened
/// parameter schema hints when <see cref="Models.PromptDetailLevel.Minimal"/> is active.
/// Preserves tool names, handlers, additional properties, and all JSON schema structural constraints.
/// </summary>
internal static class CompactToolDescriptions
{
    private const int MaxFallbackToolDescriptionLength = 140;
    private const int MaxParameterDescriptionLength = 96;
    private const int MaxActionParameterDescriptionLength = 140;

    private static readonly Dictionary<string, string> ToolDescriptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["lumi_fetch"] = "Fetch a webpage URL (http/https) and return its text content. Do not retry a failed URL.",
        ["lumi_browser_open"] = "Open a URL in the active browser tab and return interactive elements and a text preview.",
        ["lumi_browser_tabs"] = "List, create, switch, or close browser tabs using stable tab IDs.",
        ["lumi_browser_screenshot"] = "Capture the visible browser tab viewport as an image for visual inspection.",
        ["lumi_browser_look"] = "Return the active browser tab's numbered interactive elements and text preview.",
        ["lumi_browser_find"] = "Find interactive elements matching a query on the active browser tab.",
        ["lumi_browser_do"] = "Interact with the active browser tab (click, type, press, select, scroll, back, wait, download, clear, fill, read_form, upload, steps).",
        ["lumi_browser_js"] = "Run JavaScript in the active browser tab and return the result.",
        ["ui_list_windows"] = "List open desktop windows with titles, process names, PIDs, and hwnd selectors.",
        ["ui_inspect"] = "Inspect a desktop window's visible controls, values, and stable element IDs.",
        ["ui_do"] = "Execute ordered desktop UI actions (click, type, select, toggle, scroll, expand, collapse, keys, read, wait) on a window.",
        ["ui_find"] = "Search a desktop window's controls by name, automation ID, value, or type.",
        ["ui_click"] = "Click one indexed desktop UI control.",
        ["ui_type"] = "Replace text in an editable desktop UI control.",
        ["ui_press_keys"] = "Send keyboard shortcuts to a desktop window (requires allowForeground=true).",
        ["ui_read"] = "Read detailed properties of an indexed desktop UI control.",
        ["ui_screenshot"] = "Capture a desktop window image and its captureId for coordinate clicks.",
        ["ui_click_at"] = "Click an (x, y) pixel coordinate from the latest ui_screenshot (requires allowForeground=true).",
        ["announce_file"] = "Show a clickable attachment chip for a final user-facing file (absolute path).",
        ["ask_question"] = "Ask the user a blocking question with predefined options.",
        ["ask_input"] = "Ask the user for structured blocking input via a native form or selectable results shortlist.",
        ["recall_memory"] = "Fetch the full content of a memory listed by title.",
        ["manage_current_chat"] = "Read or update the current chat's title or git worktree workspace.",
        ["manage_projects"] = "List, create, update, or delete Lumi projects when explicitly requested.",
        ["manage_skills"] = "List, create, update, delete, or import Lumi skills when explicitly requested.",
        ["manage_lumis"] = "List, create, update, or delete Lumi agents when explicitly requested.",
        ["manage_mcps"] = "List, create, update, or delete Lumi MCP connectors when explicitly requested.",
        ["manage_jobs"] = "List, create, update, delete, pause, resume, run, test, or report outcomes for Lumi background jobs.",
        ["manage_memories"] = "List, create, update, or delete Lumi memories when explicitly requested.",
        ["search_chats"] = "Search the user's past Lumi chats by keyword, topic, or time hint.",
        ["read_chat"] = "Read the transcript and workspace metadata of a past Lumi chat by id or title.",
        ["manage_chats"] = "Coordinate other Lumi chats (list, create, send, status, steer, stop, answer, edit, create_tag, pin, unpin).",
        ["image_generation"] = "Generate or edit one PNG image when explicitly requested by the user.",
    };

    public static List<AIFunction> Compact(List<AIFunction> tools)
        => tools.ConvertAll(Compact);

    public static AIFunction Compact(AIFunction tool)
        => tool is CompactAIFunction ? tool : new CompactAIFunction(tool);

    internal static string CompactToolDescription(string name, string? originalDescription)
    {
        if (ToolDescriptions.TryGetValue(name, out var concise))
            return concise;

        return CompactProse(originalDescription, MaxFallbackToolDescriptionLength);
    }

    internal static JsonElement CompactSchema(JsonElement originalSchema)
    {
        if (originalSchema.ValueKind != JsonValueKind.Object)
            return originalSchema;

        var root = JsonNode.Parse(originalSchema.GetRawText());
        if (root is null)
            return originalSchema;

        CompactSchemaNode(root, isRoot: true);
        using var doc = JsonDocument.Parse(root.ToJsonString());
        return doc.RootElement.Clone();
    }

    private static void CompactSchemaNode(JsonNode node, bool isRoot)
    {
        if (node is JsonObject obj)
        {
            if (!isRoot && obj.TryGetPropertyValue("description", out var descNode)
                && descNode is JsonValue val && val.TryGetValue<string>(out var desc))
            {
                var limit = desc.StartsWith("Action", StringComparison.OrdinalIgnoreCase)
                    ? MaxActionParameterDescriptionLength
                    : MaxParameterDescriptionLength;
                obj["description"] = CompactProse(desc, limit);
            }

            foreach (var kvp in obj)
            {
                if (kvp.Value is JsonObject or JsonArray)
                    CompactSchemaNode(kvp.Value, isRoot: false);
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is JsonObject or JsonArray)
                    CompactSchemaNode(item, isRoot: false);
            }
        }
    }

    internal static string CompactProse(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        // Collapse whitespace and newlines to single spaces.
        var normalized = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (normalized.Length <= maxLength)
            return normalized;

        // Prefer the first sentence when it fits reasonably.
        var sentenceEnd = FindFirstSentenceEnd(normalized);
        if (sentenceEnd >= 16 && sentenceEnd <= maxLength)
            return normalized[..sentenceEnd];

        var cut = normalized.LastIndexOf(' ', Math.Min(maxLength - 1, normalized.Length - 1));
        if (cut < 12)
            cut = maxLength - 1;
        return normalized[..cut].TrimEnd(',', ';', ':', '-') + "…";
    }

    private static int FindFirstSentenceEnd(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is '.' or '?' or '!'
                && (i + 1 == text.Length || char.IsWhiteSpace(text[i + 1])))
            {
                // Avoid splitting on common abbreviations like "e.g." or "i.e."
                if (i >= 3 && text[i] == '.' && text[i - 2] == '.')
                    continue;
                return i + 1;
            }
        }

        return -1;
    }

    private sealed class CompactAIFunction : DelegatingAIFunction
    {
        public CompactAIFunction(AIFunction innerFunction) : base(innerFunction)
        {
            Description = CompactToolDescription(innerFunction.Name, innerFunction.Description);
            JsonSchema = CompactSchema(innerFunction.JsonSchema);
        }

        public override string Description { get; }

        public override JsonElement JsonSchema { get; }
    }
}
