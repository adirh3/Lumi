using System.Globalization;
using System.Text;
using Lumi.Localization;
using Lumi.Models;

namespace Lumi.Services.Sharing;

/// <summary>
/// Turns Lumi capabilities into portable, human-readable text.
///
/// <para><b>Skills</b> become a standard Agent Skills <c>SKILL.md</c> (agentskills.io): a slug
/// <c>name</c>, a <c>description</c>, and Lumi's display name and icon tucked into the spec's
/// <c>metadata</c> map, so the same file drops straight into Claude Code, Codex, Cursor or Gemini
/// CLI and still round-trips into Lumi exactly.</para>
///
/// <para><b>Lumis and MCP servers</b> become a <em>capability pack</em> (<c>*.lumi.md</c>): a markdown
/// document that is its own receipt. Front matter identifies it (<c>lumi-pack: 1</c>); the prose reads
/// as a summary anyone can review in a text editor or on GitHub; and each part lives in a tagged
/// fenced block that Lumi parses: <c>```markdown lumi:agent</c> (front matter + system prompt),
/// <c>```markdown lumi:skill</c> (a complete SKILL.md) and <c>```json lumi:mcp</c> (a standard
/// <c>mcpServers</c> config, pasteable into Claude Desktop, Cursor or VS Code). Fences are sized to
/// whatever the content contains, so no instruction text can break out of its block.</para>
///
/// <para>Secrets never leave: environment variable and header values are dropped structurally (the pack
/// model has nowhere to hold them) and credentials inlined into arguments or URLs are replaced with
/// <see cref="SecretRedactor.Placeholder"/>. Everything removed or worth a second look is reported as a
/// <see cref="ShareFinding"/> so the share sheet can say so before anything is copied.</para>
/// </summary>
public static class CapabilityPackWriter
{
    public const int FormatVersion = 2;
    public const string PackExtension = ".lumi.md";
    public const string SkillFileName = "SKILL.md";

    internal const string LumiBlockTag = "lumi:agent";
    internal const string SkillBlockTag = "lumi:skill";
    internal const string McpBlockTag = "lumi:mcp";
    internal const string PromptBlockTag = "lumi:prompt";

    private const int MaxSpecDescriptionLength = 1024;
    private static readonly string[] NodeShims = ["npx", "npm", "pnpm", "pnpx", "yarn"];

    public static CapabilityShare ForSkill(Skill skill)
    {
        ArgumentNullException.ThrowIfNull(skill);

        var findings = new List<ShareFinding>();
        var shared = ToShared(skill, SkillSlug(skill.Name), findings);
        var pack = new CapabilityPack
        {
            Kind = SharedCapabilityKind.Skill,
            Format = CapabilityPackFormat.SkillMarkdown,
            Name = shared.Name,
            Description = shared.Description,
            IconGlyph = shared.IconGlyph,
            Skills = [shared]
        };

        var text = WriteSkillMarkdown(shared);
        if (shared.Files.Count == 0)
            return new CapabilityShare(pack, text, shared.Slug + "/" + SkillFileName, findings);

        // A skill with files travels as its folder: <slug>/SKILL.md plus everything next to it.
        return new CapabilityShare(pack, text, shared.Slug + SkillArchive.ZipExtension, findings, SkillFolderFiles(shared, text, shared.Slug + "/"));
    }

    /// <summary>
    /// Packs a Lumi with every skill and MCP server it references, so the recipient gets a Lumi that
    /// works rather than one with dangling references. References that no longer resolve are dropped.
    /// When any of its skills carries files, the share is a <c>.zip</c>: the pack document at the top
    /// and each skill's folder (<c>&lt;slug&gt;/SKILL.md</c> and its files) next to it.
    /// </summary>
    public static CapabilityShare ForLumi(LumiAgent agent, DataStore store)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(store);

        var data = store.Data;
        var findings = new List<ShareFinding>();
        var usedSlugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skills = new List<SharedSkill>();
        foreach (var skillName in agent.SkillNames.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (store.SkillLibrary.Find(skillName) is not { } skill)
                continue;

            var slug = SkillSlug(skill.Name);
            var unique = slug;
            for (var suffix = 2; !usedSlugs.Add(unique); suffix++)
            {
                // Keep the suffixed name within the spec's 64 characters so it cannot collide again.
                var suffixText = "-" + suffix.ToString(CultureInfo.InvariantCulture);
                var stem = slug.Length + suffixText.Length > 64 ? slug[..(64 - suffixText.Length)].TrimEnd('-') : slug;
                unique = stem + suffixText;
            }

            skills.Add(ToShared(skill, unique, findings));
        }

        var servers = new List<SharedMcpServer>();
        var usedServerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in agent.McpServerIds.Distinct())
        {
            if (data.McpServers.FirstOrDefault(server => server.Id == id) is not { } server
                || !usedServerNames.Add(server.Name.Trim()))
                continue;
            servers.Add(ToShared(server, findings));
        }

        var name = agent.Name.Trim();
        AddTextFindings(name, agent.SystemPrompt, findings);
        var lumi = new SharedLumi(
            name,
            agent.Description.Trim(),
            agent.SystemPrompt.Trim(),
            Glyph(agent.IconGlyph, "✦"),
            agent.HasToolRestrictions
                ? agent.ToolNames.Where(static tool => !string.IsNullOrWhiteSpace(tool)).Select(static tool => tool.Trim()).Distinct(StringComparer.Ordinal).ToList()
                : null,
            skills.Select(static skill => skill.Slug).ToList(),
            servers.Select(static server => server.Name).ToList());

        var pack = new CapabilityPack
        {
            Kind = SharedCapabilityKind.Lumi,
            Format = CapabilityPackFormat.LumiPack,
            Name = lumi.Name,
            Description = lumi.Description,
            IconGlyph = lumi.IconGlyph,
            Skills = skills,
            Lumi = lumi,
            McpServers = servers
        };

        return Share(pack, PackFileName(pack.Name, "lumi"), findings);
    }

    /// <summary>
    /// A pack share. When a skill in it carries files, the share also lists what its <c>.zip</c>
    /// holds: the full pack document first, then each skill's folder.
    /// </summary>
    private static CapabilityShare Share(CapabilityPack pack, string fileName, List<ShareFinding> findings)
    {
        var text = WritePack(pack);
        if (!pack.Skills.Any(static skill => skill.Files.Count > 0))
            return new CapabilityShare(pack, text, fileName, findings);

        var files = new List<SkillBundleFile> { new(fileName, Encoding.UTF8.GetBytes(text)) };
        foreach (var skill in pack.Skills)
            files.AddRange(SkillFolderFiles(skill, WriteSkillMarkdown(skill), skill.Slug + "/"));
        return new CapabilityShare(pack, text, fileName[..^PackExtension.Length] + SkillArchive.ZipExtension, findings, files);
    }

    private static List<SkillBundleFile> SkillFolderFiles(SharedSkill skill, string skillFile, string prefix)
        => skill.Files
            .Select(file => file with { Path = prefix + file.Path })
            .Prepend(new SkillBundleFile(prefix + SkillFileName, Encoding.UTF8.GetBytes(skillFile)))
            .ToList();

    /// <summary>
    /// The chat code for a share: <c>lumi1.</c> over the compact text, exactly as before, unless a skill
    /// carries files. Then it is <c>lumi2.</c> over a bundle: the compact document first (a root
    /// <c>SKILL.md</c>, or the compact <c>*.lumi.md</c> pack), then the files — at the root for a single
    /// skill, under <c>&lt;slug&gt;/</c> for the skills of a pack.
    /// </summary>
    public static string WriteChatCode(CapabilityShare share)
    {
        ArgumentNullException.ThrowIfNull(share);
        var compact = WriteCompact(share);
        if (!share.HasFiles)
            return ShareCode.Encode(compact);

        var files = new List<SkillBundleFile>();
        if (share.Pack.Format == CapabilityPackFormat.SkillMarkdown)
        {
            files.Add(new SkillBundleFile(SkillFileName, Encoding.UTF8.GetBytes(compact)));
            files.AddRange(share.Pack.Skills[0].Files);
        }
        else
        {
            files.Add(new SkillBundleFile(PackFileName(share.Pack.Name, "lumi"), Encoding.UTF8.GetBytes(compact)));
            foreach (var skill in share.Pack.Skills)
                files.AddRange(skill.Files.Select(file => file with { Path = skill.Slug + "/" + file.Path }));
        }

        return ShareCode.EncodeBundle(files);
    }

    public static CapabilityShare ForMcpServer(McpServer server)
    {
        ArgumentNullException.ThrowIfNull(server);

        var findings = new List<ShareFinding>();
        var shared = ToShared(server, findings);
        var pack = new CapabilityPack
        {
            Kind = SharedCapabilityKind.McpServer,
            Format = CapabilityPackFormat.LumiPack,
            Name = shared.Name,
            Description = shared.Description,
            IconGlyph = "🔌",
            McpServers = [shared]
        };

        return new CapabilityShare(pack, WritePack(pack), PackFileName(pack.Name, "mcp-server"), findings);
    }

    public static CapabilityShare ForPrompt(SharedPrompt prompt)
    {
        prompt = PromptSharing.Normalize(prompt);
        var findings = new List<ShareFinding>();
        AddTextFindings(prompt.Name, PromptSharing.Write(prompt), findings);
        if (PromptDraftBuilder.HasPersonalLocation(prompt.Content))
            findings.Add(new ShareFinding(ShareFindingKind.LocalPath, prompt.Name, prompt.Content));
        var pack = new CapabilityPack
        {
            Kind = SharedCapabilityKind.Prompt,
            Format = CapabilityPackFormat.LumiPack,
            Name = prompt.Name,
            Description = prompt.Description,
            IconGlyph = "\u2728",
            Prompt = prompt
        };
        return new CapabilityShare(pack, WritePack(pack), PackFileName(pack.Name, "prompt"), findings);
    }

    /// <summary>A standard Agent Skills <c>SKILL.md</c>. Lumi's display name and icon ride in <c>metadata</c>.</summary>
    public static string WriteSkillMarkdown(SharedSkill skill)
    {
        var builder = new StringBuilder();
        builder.Append("---\n");
        builder.Append("name: ").Append(SkillSlug(skill.Slug)).Append('\n');
        builder.Append("description: ").Append(PackText.Quote(SpecDescription(skill))).Append('\n');
        builder.Append("metadata:\n");
        builder.Append("  lumi-name: ").Append(PackText.Quote(skill.Name)).Append('\n');
        if (!string.IsNullOrWhiteSpace(skill.IconGlyph))
            builder.Append("  lumi-icon: ").Append(PackText.Quote(skill.IconGlyph)).Append('\n');
        builder.Append("---\n\n");
        builder.Append(PackText.NormalizeNewlines(skill.Content).Trim()).Append('\n');
        return builder.ToString();
    }

    /// <summary>
    /// The server list as a standard <c>mcpServers</c> config. Secret-bearing entries are written with
    /// empty values, so the JSON pastes into another MCP client and shows exactly what to fill in.
    /// </summary>
    public static string WriteMcpConfig(IEnumerable<SharedMcpServer> servers)
    {
        var builder = new StringBuilder();
        builder.Append("{\n  \"mcpServers\": {");
        var first = true;
        foreach (var server in servers)
        {
            builder.Append(first ? "\n" : ",\n");
            first = false;

            var fields = new List<string>();
            if (server.IsRemote)
            {
                fields.Add("\"type\": \"http\"");
                fields.Add("\"url\": " + PackText.Quote(server.Url));
                if (server.HeaderKeys.Count > 0)
                    fields.Add("\"headers\": " + EmptyValueObject(server.HeaderKeys, "      "));
            }
            else
            {
                fields.Add("\"type\": \"stdio\"");
                fields.Add("\"command\": " + PackText.Quote(server.Command));
                if (server.Args.Count > 0)
                    fields.Add("\"args\": " + PackText.QuoteList(server.Args));
                if (server.EnvKeys.Count > 0)
                    fields.Add("\"env\": " + EmptyValueObject(server.EnvKeys, "      "));
            }

            if (!string.IsNullOrWhiteSpace(server.Description))
                fields.Add("\"description\": " + PackText.Quote(server.Description));
            if (server.Tools.Count > 0)
                fields.Add("\"tools\": " + PackText.QuoteList(server.Tools));
            if (server.Timeout is { } timeout)
                fields.Add("\"timeout\": " + timeout.ToString(CultureInfo.InvariantCulture));

            builder.Append("    ").Append(PackText.Quote(server.Name)).Append(": {\n");
            builder.Append(string.Join(",\n", fields.Select(static field => "      " + field)));
            builder.Append("\n    }");
        }

        builder.Append(first ? "}\n}\n" : "\n  }\n}\n");
        return builder.ToString();
    }

    private static string EmptyValueObject(IReadOnlyList<string> keys, string indent)
        => "{\n" + string.Join(",\n", keys.Select(key => indent + "  " + PackText.Quote(key) + ": \"\"")) + "\n" + indent + "}";

    /// <summary>
    /// The smallest text that still reads back to the same pack: a skill's SKILL.md, or a Lumi pack
    /// without the human-readable prose (front matter and tagged blocks only). This is what a chat
    /// code carries; the readers never needed the prose.
    /// </summary>
    public static string WriteCompact(CapabilityShare share)
        => share.Pack.Format == CapabilityPackFormat.SkillMarkdown ? share.Text : WritePack(share.Pack, compact: true);

    private static string WritePack(CapabilityPack pack, bool compact = false)
    {
        var builder = new StringBuilder();
        builder.Append("---\n");
        builder.Append("lumi-pack: ").Append((pack.Kind == SharedCapabilityKind.Prompt ? FormatVersion : 1).ToString(CultureInfo.InvariantCulture)).Append('\n');
        builder.Append("kind: ").Append(pack.Kind switch
        {
            SharedCapabilityKind.Lumi => "lumi",
            SharedCapabilityKind.Prompt => "prompt",
            _ => "mcp-server"
        }).Append('\n');
        builder.Append("name: ").Append(PackText.Quote(pack.Name)).Append('\n');
        if (!string.IsNullOrWhiteSpace(pack.Description))
            builder.Append("description: ").Append(PackText.Quote(pack.Description)).Append('\n');
        if (!string.IsNullOrWhiteSpace(pack.IconGlyph))
            builder.Append("icon: ").Append(PackText.Quote(pack.IconGlyph)).Append('\n');
        builder.Append("---\n\n");

        if (compact)
            return AppendBlocks(builder, pack, prose: false);

        builder.Append("# ").Append(pack.IconGlyph).Append(' ').Append(PackText.SingleLine(pack.Name)).Append("\n\n");
        if (!string.IsNullOrWhiteSpace(pack.Description))
        {
            // Escaped so a description such as "~~~ magic ~~~" cannot open a code fence that would
            // swallow the tagged blocks below it.
            var description = PackText.SingleLine(pack.Description);
            if (description[0] is '`' or '~')
                builder.Append('\\');
            builder.Append(description).Append("\n\n");
        }

        builder.Append("> **").Append(Loc.Share_PackLabel).Append("** · ").Append(DescribeContents(pack)).Append('\n');
        builder.Append(">\n");
        builder.Append(pack.Prompt is not null
            ? "> " + Loc.Share_PackPromptInstructions + "\n"
            : "> " + Loc.Share_PackImportInstructions + "\n");
        var keys = pack.McpServers.SelectMany(static server => server.RequiredKeys).Distinct(StringComparer.Ordinal).ToList();
        if (keys.Count > 0)
        {
            builder.Append(">\n");
            builder.Append("> 🔒 ").AppendFormat(Loc.Share_PackSecrets,
                string.Join(", ", keys.Select(PackText.InlineCode))).Append('\n');
        }

        builder.Append('\n');
        return AppendBlocks(builder, pack, prose: true);
    }

    private static string AppendBlocks(StringBuilder builder, CapabilityPack pack, bool prose)
    {
        if (pack.Prompt is { } prompt)
        {
            if (prose)
            {
                builder.Append("## ").Append(Loc.Share_PackReusablePrompt).Append("\n\n");
                PackText.AppendFence(builder, "text", PromptSharing.ComposeText(prompt));
                builder.Append("## ").Append(Loc.Share_PackPromptData).Append("\n\n");
            }
            PackText.AppendFence(builder, "json " + PromptBlockTag, PromptSharing.Write(prompt));
        }

        if (pack.Lumi is { } lumi)
        {
            if (prose)
                builder.Append("## ").Append(lumi.IconGlyph).Append(' ').Append(PackText.SingleLine(lumi.Name)).Append(" · ").Append(Loc.App_Name).Append("\n\n");
            PackText.AppendFence(builder, "markdown " + LumiBlockTag, WriteLumiDocument(lumi));
        }

        foreach (var skill in pack.Skills)
        {
            if (prose)
                builder.Append("## ").Append(skill.IconGlyph).Append(' ').Append(PackText.SingleLine(skill.Name)).Append(" · ").Append(Loc.FieldLabel_Skill).Append("\n\n");
            PackText.AppendFence(builder, "markdown " + SkillBlockTag, WriteSkillMarkdown(skill));
        }

        foreach (var server in pack.McpServers)
        {
            if (!prose)
            {
                PackText.AppendFence(builder, "json " + McpBlockTag, WriteMcpConfig([server]));
                continue;
            }

            builder.Append("## 🔌 ").Append(PackText.SingleLine(server.Name)).Append(" · ").Append(Loc.Share_PackMcpServer).Append("\n\n");
            builder.AppendFormat(server.IsRemote ? Loc.Share_PackConnectsTo : Loc.Share_PackRunsOnComputer,
                PackText.InlineCode(server.CommandLine)).Append("\n\n");
            if (server.RequiredKeys.Count > 0)
            {
                builder.AppendFormat(Loc.Share_PackNeeds,
                    string.Join(", ", server.RequiredKeys.Select(PackText.InlineCode))).Append("\n\n");
            }

            PackText.AppendFence(builder, "json " + McpBlockTag, WriteMcpConfig([server]));
        }

        return builder.ToString().TrimEnd('\n') + "\n";
    }

    private static string WriteLumiDocument(SharedLumi lumi)
    {
        var builder = new StringBuilder();
        builder.Append("---\n");
        builder.Append("name: ").Append(PackText.Quote(lumi.Name)).Append('\n');
        if (!string.IsNullOrWhiteSpace(lumi.Description))
            builder.Append("description: ").Append(PackText.Quote(lumi.Description)).Append('\n');
        builder.Append("icon: ").Append(PackText.Quote(lumi.IconGlyph)).Append('\n');
        builder.Append("tools: ").Append(lumi.ToolNames is null ? "all" : PackText.QuoteList(lumi.ToolNames)).Append('\n');
        builder.Append("skills: ").Append(PackText.QuoteList(lumi.SkillSlugs)).Append('\n');
        builder.Append("mcp-servers: ").Append(PackText.QuoteList(lumi.McpServerNames)).Append('\n');
        builder.Append("---\n\n");
        builder.Append(PackText.NormalizeNewlines(lumi.SystemPrompt).Trim()).Append('\n');
        return builder.ToString();
    }

    private static string DescribeContents(CapabilityPack pack)
    {
        var parts = new List<string>();
        if (pack.Prompt is not null)
            parts.Add(Loc.Share_PackOnePrompt);
        if (pack.Lumi is not null)
            parts.Add(Loc.Share_PackOneLumi);
        if (pack.Skills.Count > 0)
            parts.Add(pack.Skills.Count == 1 ? Loc.Share_PackOneSkill : string.Format(Loc.Share_PackSkills, pack.Skills.Count));
        if (pack.McpServers.Count > 0)
            parts.Add(pack.McpServers.Count == 1 ? Loc.Share_PackOneServer : string.Format(Loc.Share_PackServers, pack.McpServers.Count));
        return string.Join(" · ", parts);
    }

    private static SharedSkill ToShared(Skill skill, string slug, List<ShareFinding> findings)
    {
        var name = PackText.SingleLine(skill.DisplayName);
        var content = SkillLibrary.ReadInstructions(skill);
        AddTextFindings(name, content, findings);
        AddTextFindings(name, skill.Description, findings);
        IReadOnlyList<SkillBundleFile> files = [];
        if (SkillLibrary.ListFiles(skill).Count > 0 && !SkillArchive.TryReadSkillFiles(skill, out files, out var error))
        {
            // Share what can be shared; the instructions alone are still the skill.
            System.Diagnostics.Trace.TraceWarning("[Sharing] Could not read the files of {0}: {1}", skill.Name, error);
            files = [];
        }

        return new SharedSkill(
            slug,
            name,
            PackText.SingleLine(skill.Description),
            PackText.NormalizeNewlines(content).Trim(),
            Glyph(skill.IconGlyph, "⚡"))
        {
            Files = files
        };
    }

    private static SharedMcpServer ToShared(McpServer server, List<ShareFinding> findings)
    {
        var name = PackText.SingleLine(server.Name);
        var isRemote = string.Equals(server.ServerType, "remote", StringComparison.OrdinalIgnoreCase);
        var envKeys = new List<string>();
        var headerKeys = new List<string>();
        var args = new List<string>();
        var command = "";
        var url = "";

        if (isRemote)
        {
            url = SecretRedactor.RedactUrl(server.Url?.Trim(), out var urlChanged);
            if (urlChanged)
                findings.Add(new ShareFinding(ShareFindingKind.CredentialRemovedFromUrl, name, url));

            headerKeys = CollectKeys(server.Headers, name, findings);
        }
        else
        {
            command = PortableCommand(server.Command?.Trim() ?? "");
            args = SecretRedactor.RedactArguments(server.Args.Select(static arg => arg ?? "").ToList(), out var redacted);
            foreach (var label in redacted)
                findings.Add(new ShareFinding(ShareFindingKind.CredentialRemovedFromArgument, name, label));

            envKeys = CollectKeys(server.Env, name, findings);

            foreach (var value in args.Prepend(command).Where(SecretRedactor.LooksLikeLocalPath).Distinct(StringComparer.Ordinal))
                findings.Add(new ShareFinding(ShareFindingKind.LocalPath, name, value));
        }

        return new SharedMcpServer(
            name,
            PackText.SingleLine(server.Description),
            isRemote,
            command,
            args,
            url,
            envKeys,
            headerKeys,
            server.Tools.Where(static tool => !string.IsNullOrWhiteSpace(tool)).Select(static tool => tool.Trim()).ToList(),
            server.Timeout);
    }

    private static List<string> CollectKeys(Dictionary<string, string> values, string serverName, List<ShareFinding> findings)
    {
        var keys = new List<string>();
        foreach (var (key, value) in values)
        {
            var trimmed = key?.Trim();
            if (string.IsNullOrEmpty(trimmed) || keys.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                continue;

            keys.Add(trimmed);
            if (!string.IsNullOrEmpty(value))
                findings.Add(new ShareFinding(ShareFindingKind.SecretValueRemoved, serverName, trimmed));
        }

        return keys;
    }

    private static void AddTextFindings(string itemName, string? text, List<ShareFinding> findings)
    {
        foreach (var sample in SecretRedactor.FindTokensInText(text).Distinct(StringComparer.Ordinal))
            findings.Add(new ShareFinding(ShareFindingKind.TextLooksLikeSecret, itemName, sample));
    }

    /// <summary>
    /// An Agent Skills-compliant name: lowercase ASCII letters and digits joined by single hyphens,
    /// at most 64 characters. Accents are folded (é → e). A name with no Latin letters or digits (for
    /// example Hebrew) becomes <c>skill-</c> plus a short hash of the name, so two such skills never
    /// share a folder name.
    /// </summary>
    public static string SkillSlug(string? name)
    {
        var builder = new StringBuilder();
        var pendingHyphen = false;
        foreach (var ch in (name ?? "").Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue;

            if (char.IsAsciiLetterOrDigit(ch))
            {
                if (pendingHyphen && builder.Length > 0)
                    builder.Append('-');
                pendingHyphen = false;
                builder.Append(char.ToLowerInvariant(ch));
            }
            else
            {
                pendingHyphen = true;
            }
        }

        var slug = builder.ToString();
        if (slug.Length > 64)
            slug = slug[..64].TrimEnd('-');
        if (slug.Length > 0)
            return slug;

        var trimmed = name?.Trim() ?? "";
        if (trimmed.Length == 0)
            return "skill";

        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(trimmed.Normalize(NormalizationForm.FormC)));
        return "skill-" + Convert.ToHexString(hash, 0, 3).ToLowerInvariant();
    }

    private static string PackFileName(string name, string fallback)
    {
        var slug = SkillSlug(name);
        if (slug == "skill")
            slug = fallback;
        else if (slug.StartsWith("skill-", StringComparison.Ordinal) && !name.Any(char.IsAsciiLetterOrDigit))
            slug = fallback + slug["skill".Length..];
        return slug + PackExtension;
    }

    /// <summary>The spec requires a non-empty description; fall back to the first line of the instructions.</summary>
    private static string SpecDescription(SharedSkill skill)
    {
        var description = PackText.SingleLine(skill.Description);
        if (description.Length == 0)
        {
            description = PackText.NormalizeNewlines(skill.Content)
                .Split('\n')
                .Select(static line => line.Trim().TrimStart('#', '>', '-', '*', ' ').Trim())
                .FirstOrDefault(static line => line.Length > 0 && !line.StartsWith("```", StringComparison.Ordinal))
                ?? "";
            description = PackText.SingleLine(description, 200);
        }

        if (description.Length == 0)
            description = skill.Name;
        return description.Length > MaxSpecDescriptionLength ? description[..MaxSpecDescriptionLength].TrimEnd() : description;
    }

    private static string Glyph(string? glyph, string fallback)
    {
        var trimmed = glyph?.Trim();
        return string.IsNullOrEmpty(trimmed) || trimmed.Length > 16 ? fallback : trimmed;
    }

    /// <summary>
    /// Windows needs <c>npx.cmd</c> where every other OS runs <c>npx</c>. Packs always carry the
    /// portable name; <see cref="PlatformCommand"/> puts the suffix back when importing on Windows.
    /// </summary>
    public static string PortableCommand(string command)
    {
        foreach (var shim in NodeShims)
        {
            if (command.Equals(shim + ".cmd", StringComparison.OrdinalIgnoreCase))
                return shim;
        }

        return command;
    }

    public static string PlatformCommand(string command, bool isWindows)
    {
        var portable = PortableCommand(command);
        return isWindows && NodeShims.Contains(portable, StringComparer.OrdinalIgnoreCase)
            ? portable + ".cmd"
            : portable;
    }
}
