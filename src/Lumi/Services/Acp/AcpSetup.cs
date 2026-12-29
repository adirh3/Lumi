using System.ComponentModel;
using System.Text;
using System.Text.Json.Nodes;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services.Capabilities;
using Lumi.Services.Sharing;
using Microsoft.Copilot;
using Microsoft.Extensions.AI;

namespace Lumi.Services.Acp;

/// <summary>
/// The parts of a chat's session configuration that Copilot's runtime reads by itself, put into words for an ACP agent.
/// The chat builds one configuration and never knows the difference.
/// </summary>
internal static class AcpSetup
{
    /// <summary>The chat's system prompt, its agent, the repository's own instructions and its skills.</summary>
    /// <param name="canDelegate">It has Lumi's tool for sub-agents.</param>
    public static async Task<string> InstructionsAsync(SessionOptionsBase options, AcpSkills skills, AcpAgentService agent, bool canDelegate, CancellationToken ct)
    {
        var text = new StringBuilder(options.SystemMessage?.Content?.Trim());
        if (options.Agents?.Selected is { Length: > 0 } selected)
        {
            var persona = options.Agents.Definitions?.FirstOrDefault(definition => definition.Name == selected)
                ?? throw new InvalidOperationException(Loc.Get("AgentRuntime_Persona", agent.Name, selected));
            Section($"Your role: {persona.DisplayName ?? persona.Name}", persona.Prompt);
            foreach (var name in persona.Skills ?? [])
                if (await skills.ReadAsync(name, ct).ConfigureAwait(false) is { } skill)
                    Section($"Skill: {skill.Name}", skill.Content);
        }
        foreach (var (title, instructions) in RepositoryInstructions(options.WorkingDirectory, agent.AgentsFileLimit))
            Section(title, instructions);
        if (skills.Catalog.Count > 0)
            Section("Available skills", "Skills are instructions for particular kinds of work. When one fits, load it with Lumi's `skill` tool before you start.\n"
                + string.Join('\n', skills.Catalog.Select(static skill => $"- {skill.Name}: {skill.Description}")));
        if (text.Length > 0)
            Section("Your tools in this session", $"""
                Lumi's tools come from the `{AcpToolServer.Name}` MCP server, so their names may carry a prefix: `ask_question` can be `mcp_{AcpToolServer.Name}_ask_question`. For these, never use a tool of your own, which knows nothing of this app: `ask_question` or `ask_input` to ask the user something, `manage_jobs` for what should happen later{(skills.Catalog.Count > 0 ? ", `skill` to load a skill" : "")}{(canDelegate ? ", `task` for sub-agents" : "")}. {(canDelegate ? "Sub-agents use your model by themselves, so whatever is said above, don't look up its id and leave `model` out unless another one was chosen." : "You have no sub-agents.")}
                Where these instructions name a built-in tool you don't have (`powershell`, `view`, `edit`, `web_search`), use your own tool for the same work, and skip advice about parameters yours lacks.
                """);
        return text.ToString();

        void Section(string title, string body) =>
            text.Append(text.Length > 0 ? "\n\n" : "").Append("## ").Append(title).Append('\n').Append(body.Trim());
    }

    // Copilot's runtime reads all of these. Other agents only read AGENTS.md by themselves, some not to its end. Next to
    // that one, CLAUDE.md is usually a copy of it.
    private static IEnumerable<(string Title, string Text)> RepositoryInstructions(string? directory, long agentsFileLimit)
    {
        if (GitService.FindRepoRoot(directory) is not { } root)
            yield break;
        var agents = new FileInfo(Path.Combine(root, "AGENTS.md"));
        string[] whole = [".github/copilot-instructions.md", .. !agents.Exists ? ["CLAUDE.md"] : agents.Length > agentsFileLimit ? ["AGENTS.md"] : Array.Empty<string>()];
        foreach (var file in whole)
            if (ReadText(Path.Combine(root, file)) is { } text && !string.IsNullOrWhiteSpace(text))
                yield return ($"Repository instructions ({file})", text);

        var folder = Path.Combine(root, ".github", "instructions");
        if (!Directory.Exists(folder))
            yield break;
        var forSomeFiles = new StringBuilder();
        foreach (var path in Directory.EnumerateFiles(folder, "*.instructions.md", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }).Order())
        {
            if (ReadText(path) is not { } text || string.IsNullOrWhiteSpace(text))
                continue;
            var file = Path.GetRelativePath(root, path).Replace('\\', '/');
            var hasHeader = Frontmatter.TryParse(text, out var header, out var body, out _);
            if (header.GetString("applyTo") is { Length: > 0 } pattern && pattern is not ("**" or "**/*" or "*"))
                forSomeFiles.Append("- ").Append(file).Append(": for ").Append(pattern).Append('\n');
            else
                yield return ($"Repository instructions ({file})", hasHeader ? body : text);
        }
        if (forSomeFiles.Length > 0)
            yield return ("Repository instructions for some files", "Before you work on a file that matches one of these patterns, read its instructions:\n" + forSomeFiles);
    }

    public static string? ReadText(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>
/// Copilot's runtime has a skill tool of its own. An ACP agent gets the same skills through one Lumi serves: Lumi's,
/// from the session's provider, and those in the skill and plugin folders the session was given.
/// </summary>
internal sealed class AcpSkills(SessionOptionsBase options)
{
    /// <param name="Path">Its file. One of Lumi's has none.</param>
    private sealed record Skill(SkillProviderDescriptor Descriptor, string? Path);
    private volatile Skill[] _skills = [];

    public IReadOnlyList<SkillProviderDescriptor> Catalog => [.. _skills.Select(static skill => skill.Descriptor)];

    public Task LoadAsync(CancellationToken ct) => FindAsync(ct);

    private async Task<Skill[]> FindAsync(CancellationToken ct)
    {
        var own = options.Skills?.Provider is { } provider ? await provider.ListSkillsAsync(ct).ConfigureAwait(false) : [];
        // Copilot's runtime finds a project's skills by itself; the rest it is given.
        var root = GitService.FindRepoRoot(options.WorkingDirectory) ?? options.WorkingDirectory;
        IEnumerable<string> folders =
        [
            .. root is null ? [] : new[] { ".github", ".claude", ".agents" }.Select(home => Path.Combine(root, home, "skills")),
            .. options.Skills?.Directories ?? [], .. (options.Plugins?.Directories ?? []).Select(static plugin => Path.Combine(plugin, "skills"))
        ];
        return _skills = await Task.Run(() => own.Select(static skill => new Skill(skill, null)).Concat(folders.SelectMany(Find))
            .DistinctBy(static skill => skill.Descriptor.Name, StringComparer.OrdinalIgnoreCase).ToArray(), ct).ConfigureAwait(false);
    }

    private static IEnumerable<Skill> Find(string folder)
    {
        if (!Directory.Exists(folder))
            yield break;
        foreach (var directory in Directory.EnumerateDirectories(folder, "*", new EnumerationOptions { IgnoreInaccessible = true }))
        {
            var path = Path.Combine(directory, CapabilityPackWriter.SkillFileName);
            if (AcpSetup.ReadText(path) is { } text && Frontmatter.TryParse(text, out var header, out _, out _))
                yield return new(new()
                {
                    Name = header.GetString("name") ?? Path.GetFileName(directory), Description = header.GetString("description") ?? ""
                }, path);
        }
    }

    /// <summary>A skill by its name, or by the way another tool writes it ("Prepare-Pull-Request" for "Prepare Pull Request").</summary>
    public async Task<SkillInvokedData?> ReadAsync(string name, CancellationToken ct)
    {
        // Skills can be added or edited while the chat is open.
        var skills = await FindAsync(ct).ConfigureAwait(false);
        var found = skills.FirstOrDefault(skill => string.Equals(skill.Descriptor.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? skills.FirstOrDefault(skill => CapabilitySnapshot.Slugify(skill.Descriptor.Name) == CapabilitySnapshot.Slugify(name));
        if (found is not var (skill, path))
            return null;
        var content = path is null ? await options.Skills!.Provider!.ReadSkillAsync(skill.Name, ct).ConfigureAwait(false)
            : AcpSetup.ReadText(path) is { } text ? $"{text}\n\nThis skill's folder is {Path.GetDirectoryName(path)}. Relative paths in it start there." : null;
        return content is null ? null : new() { Name = skill.Name, Description = skill.Description, Content = content, Path = "" };
    }

    /// <param name="loaded">Hears of each skill the agent loads.</param>
    public AIFunction CreateTool(Action<SkillInvokedData> loaded) => AIFunctionFactory.Create(
        async ([Description("The name of the skill to load, from the list of available skills")] string skill, CancellationToken ct) =>
        {
            if (await ReadAsync(skill, ct).ConfigureAwait(false) is not { } found)
                return $"There is no skill called \"{skill}\". Available: {string.Join(", ", Catalog.Select(static item => item.Name))}.";
            loaded(found);
            return found.Content;
        },
        new AIFunctionFactoryOptions
        {
            Name = "skill",
            Description = "Load a skill's instructions into this conversation. Call it when one of the available skills fits the task, before starting on it.",
            SerializerOptions = AppDataJsonContext.Default.Options,
            AdditionalProperties = new Dictionary<string, object?> { ["skip_permission"] = true }
        });
}
