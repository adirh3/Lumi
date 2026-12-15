using System.Text;
using System.Text.Json;
using Lumi.Localization;

namespace Lumi.Services.Sharing;

public enum PackReadError
{
    None,
    Empty,
    TooLarge,
    NotRecognized,
    MalformedFrontmatter,
    SkillWithoutName,
    SkillWithoutInstructions,
    InvalidJson,
    NoMcpServers,
    NewerVersion,
    EmptyPack,

    /// <summary>A Lumi chat code that was cut short or altered on the way.</summary>
    DamagedCode,
    InvalidPrompt,

    /// <summary>A folder, <c>.zip</c> or <c>lumi2.</c> bundle Lumi refuses to unpack; <see cref="PackReadResult.Detail"/> says why.</summary>
    ArchiveRejected
}

public sealed record PackReadResult(CapabilityPack? Pack, PackReadError Error, string? Detail = null)
{
    public bool Success => Pack is not null;

    public static PackReadResult Ok(CapabilityPack pack) => new(pack, PackReadError.None);
    public static PackReadResult Fail(PackReadError error, string? detail = null) => new(null, error, detail);
}

/// <summary>
/// Reads anything a person is likely to hand Lumi: a Lumi capability pack, any Agent Skills
/// <c>SKILL.md</c> (Lumi's or another tool's), or an MCP client config — <c>mcpServers</c> (Claude
/// Desktop, Cursor, Claude Code, Copilot CLI), <c>servers</c> (VS Code), a bare server map or a single
/// server object — with or without the code fence it was copied out of. Reading never touches the
/// data store; it only describes what a pack contains.
/// </summary>
public static class CapabilityPackReader
{
    /// <summary>Anything larger is not a capability someone wrote by hand; refuse it before parsing.</summary>
    public const int MaxTextLength = 2 * 1024 * 1024;

    private const int MaxCompanionFiles = 200;

    /// <summary>
    /// Skills plus MCP servers in one pack or config. Real ones hold a handful; the bound keeps a
    /// crafted one (tens of thousands of entries) from tying up the UI while it is read and planned.
    /// </summary>
    internal const int MaxItems = 200;

    public static PackReadResult Read(string? text, string? sourcePath = null)
    {
        if (string.IsNullOrWhiteSpace(text))
            return PackReadResult.Fail(PackReadError.Empty);
        if (text.Length > MaxTextLength)
            return PackReadResult.Fail(PackReadError.TooLarge);

        // Input comes from files, drops and the clipboard: malformed text of any kind must surface
        // as a readable error, never as an exception on the UI thread.
        try
        {
            return ReadCore(text, sourcePath);
        }
        catch (JsonException ex)
        {
            return PackReadResult.Fail(PackReadError.InvalidJson, ex.Message);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException or DecoderFallbackException)
        {
            return PackReadResult.Fail(PackReadError.NotRecognized, ex.Message);
        }
    }

    /// <summary>A skill folder on disk: its <c>SKILL.md</c> and every file next to it, within the import limits.</summary>
    public static PackReadResult ReadFolder(string folder)
        => SkillArchive.TryReadFolder(folder, out var files, out var error)
            ? ReadArchive(files)
            : PackReadResult.Fail(PackReadError.ArchiveRejected, error);

    /// <summary>A <c>.zip</c> of a skill folder, or of a pack with the folders of its skills.</summary>
    public static PackReadResult ReadZip(Stream stream)
        => SkillArchive.TryReadZip(stream, out var files, out var error)
            ? ReadArchive(files)
            : PackReadResult.Fail(PackReadError.ArchiveRejected, error);

    /// <summary>
    /// Reads a set of files: a skill folder (<c>SKILL.md</c> at the top, its files around it) or a pack
    /// (a <c>*.lumi.md</c> at the top and a <c>&lt;slug&gt;/</c> folder for each skill that has files).
    /// A single folder wrapping everything, as when a skill folder is zipped, is looked inside. Each
    /// skill must fit the library's import limits.
    /// </summary>
    public static PackReadResult ReadArchive(IReadOnlyList<SkillBundleFile> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count == 0)
            return PackReadResult.Fail(PackReadError.Empty);

        files = SkillArchive.StripWrapperFolder(files);
        var skillFile = files.FirstOrDefault(static file => file.Path.Equals(CapabilityPackWriter.SkillFileName, StringComparison.OrdinalIgnoreCase));
        var packFiles = files.Where(static file => !file.Path.Contains('/')
                                                   && file.Path.EndsWith(CapabilityPackWriter.PackExtension, StringComparison.OrdinalIgnoreCase)).ToList();
        try
        {
            if (skillFile is not null)
                return ReadSkillFolder(skillFile, files.Where(file => !ReferenceEquals(file, skillFile)).ToList());
            if (packFiles.Count == 1)
                return ReadPackFolder(packFiles[0], files);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or FormatException or DecoderFallbackException)
        {
            return PackReadResult.Fail(PackReadError.NotRecognized, ex.Message);
        }

        return PackReadResult.Fail(PackReadError.NotRecognized);
    }

    private static PackReadResult ReadSkillFolder(SkillBundleFile skillFile, IReadOnlyList<SkillBundleFile> extra)
    {
        if (skillFile.Content.Length > MaxTextLength)
            return PackReadResult.Fail(PackReadError.TooLarge);
        if (!SkillArchive.FitsLibraryLimits(extra, skillFile.Content.Length))
            return PackReadResult.Fail(PackReadError.ArchiveRejected, SkillArchive.TooLarge());

        var result = ReadCore(DecodeText(skillFile.Content), sourcePath: null, allowCode: false);
        if (!result.Success)
            return result;
        if (result.Pack!.Format != CapabilityPackFormat.SkillMarkdown)
            return PackReadResult.Fail(PackReadError.NotRecognized);

        var pack = result.Pack;
        return PackReadResult.Ok(new CapabilityPack
        {
            Kind = pack.Kind,
            Format = pack.Format,
            Name = pack.Name,
            Description = pack.Description,
            IconGlyph = pack.IconGlyph,
            Skills = [pack.Skills[0] with { Files = extra }],
            Notes = pack.Notes
        });
    }

    private static PackReadResult ReadPackFolder(SkillBundleFile packFile, IReadOnlyList<SkillBundleFile> files)
    {
        if (packFile.Content.Length > MaxTextLength)
            return PackReadResult.Fail(PackReadError.TooLarge);

        var result = ReadCore(DecodeText(packFile.Content), sourcePath: null, allowCode: false);
        if (!result.Success)
            return result;
        if (result.Pack!.Format != CapabilityPackFormat.LumiPack)
            return PackReadResult.Fail(PackReadError.NotRecognized);

        var pack = result.Pack;
        var skills = new List<SharedSkill>(pack.Skills.Count);
        foreach (var skill in pack.Skills)
        {
            var prefix = skill.Slug + "/";
            var own = files
                .Where(file => file.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Select(file => file with { Path = file.Path[prefix.Length..] })
                .Where(static file => !file.Path.Equals(CapabilityPackWriter.SkillFileName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var skillFileBytes = Encoding.UTF8.GetByteCount(skill.SkillFile ?? skill.Content);
            if (!SkillArchive.FitsLibraryLimits(own, skillFileBytes))
                return PackReadResult.Fail(PackReadError.ArchiveRejected, SkillArchive.TooLarge());
            skills.Add(skill with { Files = own });
        }

        return PackReadResult.Ok(new CapabilityPack
        {
            Kind = pack.Kind,
            Format = pack.Format,
            Name = pack.Name,
            Description = pack.Description,
            IconGlyph = pack.IconGlyph,
            Skills = skills,
            Lumi = pack.Lumi,
            Prompt = pack.Prompt,
            McpServers = pack.McpServers,
            Notes = pack.Notes
        });
    }

    private static string DecodeText(byte[] bytes)
        => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);

    private static PackReadResult ReadCore(string text, string? sourcePath, bool allowCode = true)
    {
        var normalized = PackText.NormalizeNewlines(text).Trim().TrimStart('\uFEFF').Trim();
        if (PackText.TryUnwrapSingleFence(normalized, out var inner))
            normalized = inner.Trim();

        // A chat code wraps the same text in a compact, chat-proof form and may arrive with the
        // message around it (title line, code fence). A document that merely mentions a code — a
        // SKILL.md about Lumi, say — is read as the document it is.
        var isDocument = normalized.StartsWith('{') || normalized.StartsWith("---", StringComparison.Ordinal);
        if (!isDocument && allowCode && ShareCode.Contains(normalized))
        {
            var code = ShareCode.Decode(normalized);
            return code.Status switch
            {
                ShareCodeStatus.Decoded when code.Files is { } files => ReadArchive(files),
                ShareCodeStatus.Decoded when code.Text!.Length > MaxTextLength => PackReadResult.Fail(PackReadError.TooLarge),
                ShareCodeStatus.Decoded => ReadCore(code.Text!, sourcePath: null, allowCode: false),
                ShareCodeStatus.NewerVersion => PackReadResult.Fail(PackReadError.NewerVersion),
                ShareCodeStatus.Damaged => PackReadResult.Fail(PackReadError.DamagedCode),
                _ => PackReadResult.Fail(PackReadError.NotRecognized)
            };
        }

        if (normalized.StartsWith('{'))
            return ReadMcpConfig(normalized);

        if (!normalized.StartsWith("---", StringComparison.Ordinal))
            return PackReadResult.Fail(PackReadError.NotRecognized);

        if (!Frontmatter.TryParse(normalized, out var frontmatter, out var body, out var error))
            return PackReadResult.Fail(PackReadError.MalformedFrontmatter, error);

        return frontmatter.Has("lumi-pack")
            ? ReadLumiPack(frontmatter, body)
            : ReadSkill(frontmatter, body, sourcePath, normalized);
    }

    private static PackReadResult ReadSkill(Frontmatter frontmatter, string body, string? sourcePath, string text)
    {
        var skill = ReadSkillDocument(frontmatter, body, out var error);
        if (skill is null)
            return PackReadResult.Fail(error);

        skill = skill with { CompanionFiles = FindCompanionFiles(sourcePath), SkillFile = text };
        return PackReadResult.Ok(new CapabilityPack
        {
            Kind = SharedCapabilityKind.Skill,
            Format = CapabilityPackFormat.SkillMarkdown,
            Name = skill.Name,
            Description = skill.Description,
            IconGlyph = skill.IconGlyph,
            Skills = [skill]
        });
    }

    private static SharedSkill? ReadSkillDocument(Frontmatter frontmatter, string body, out PackReadError error)
    {
        error = PackReadError.None;
        var slug = PackText.SingleLine(frontmatter.GetString("name"));
        if (slug.Length == 0)
        {
            error = PackReadError.SkillWithoutName;
            return null;
        }

        var content = PackText.NormalizeNewlines(body).Trim();
        if (content.Length == 0)
        {
            error = PackReadError.SkillWithoutInstructions;
            return null;
        }

        var metadata = frontmatter.GetMap("metadata");
        var displayName = PackText.SingleLine(metadata?.GetValueOrDefault("lumi-name"));
        if (displayName.Length == 0)
            displayName = TitleFromHeading(content, slug) ?? PackText.HumanizeName(slug);
        var icon = PackText.SingleLine(metadata?.GetValueOrDefault("lumi-icon"));
        var license = PackText.SingleLine(frontmatter.GetString("license"));
        return new SharedSkill(
            slug,
            displayName,
            PackText.SingleLine(frontmatter.GetString("description")),
            content,
            icon.Length > 0 ? icon : "⚡")
        {
            License = license.Length > 0 ? license : null
        };
    }

    /// <summary>
    /// Foreign skills often open with a title that is the readable form of their slug
    /// (<c>name: pdf-processing</c> + <c># PDF Processing</c>); that title is the better display name.
    /// </summary>
    private static string? TitleFromHeading(string content, string slug)
    {
        var firstLine = content.Split('\n', 2)[0].Trim();
        if (!firstLine.StartsWith("# ", StringComparison.Ordinal))
            return null;

        var title = PackText.SingleLine(firstLine[2..].Trim().TrimEnd('#').Trim(), 120);
        return title.Length > 0 && CapabilityPackWriter.SkillSlug(title) == CapabilityPackWriter.SkillSlug(slug)
            ? title
            : null;
    }

    private static PackReadResult ReadLumiPack(Frontmatter frontmatter, string body)
    {
        var versionText = frontmatter.GetString("lumi-pack")?.Trim();
        if (!int.TryParse(versionText, out var version) || version < 1)
            return PackReadResult.Fail(PackReadError.MalformedFrontmatter, Loc.Import_PackVersionInvalid);
        if (version > CapabilityPackWriter.FormatVersion)
            return PackReadResult.Fail(PackReadError.NewerVersion);

        var notes = new List<PackNote>();
        var skills = new List<SharedSkill>();
        var servers = new List<SharedMcpServer>();
        SharedLumi? lumi = null;
        SharedPrompt? prompt = null;

        foreach (var block in PackText.FindFencedBlocks(body))
        {
            switch (block.Tag)
            {
                case CapabilityPackWriter.PromptBlockTag:
                    if (prompt is not null)
                        return PackReadResult.Fail(PackReadError.InvalidPrompt, Loc.Import_OnePromptOnly);
                    try
                    {
                        prompt = PromptSharing.Parse(block.Content);
                    }
                    catch (Exception ex) when (ex is JsonException or ArgumentException)
                    {
                        return PackReadResult.Fail(PackReadError.InvalidPrompt, ex.Message);
                    }
                    break;

                case CapabilityPackWriter.SkillBlockTag:
                    if (Frontmatter.TryParse(block.Content, out var skillFrontmatter, out var skillBody, out _)
                        && ReadSkillDocument(skillFrontmatter, skillBody, out _) is { } skill
                        && !skills.Any(existing => existing.Slug.Equals(skill.Slug, StringComparison.OrdinalIgnoreCase)))
                    {
                        skills.Add(skill with { SkillFile = block.Content });
                    }

                    break;

                case CapabilityPackWriter.McpBlockTag:
                    var blockServers = ParseMcpServers(block.Content, notes, out var blockError, out _);
                    if (blockError == PackReadError.TooLarge)
                        return PackReadResult.Fail(PackReadError.TooLarge);

                    foreach (var server in blockServers)
                    {
                        if (!servers.Any(existing => existing.Name.Equals(server.Name, StringComparison.OrdinalIgnoreCase)))
                            servers.Add(server);
                    }

                    break;

                case CapabilityPackWriter.LumiBlockTag:
                    lumi ??= ReadLumiDocument(block.Content);
                    break;
            }

            if (skills.Count + servers.Count > MaxItems)
                return PackReadResult.Fail(PackReadError.TooLarge);
        }

        if (string.Equals(frontmatter.GetString("kind"), "prompt", StringComparison.OrdinalIgnoreCase) || prompt is not null)
        {
            if (prompt is null || lumi is not null || skills.Count > 0 || servers.Count > 0
                || !string.Equals(frontmatter.GetString("kind"), "prompt", StringComparison.OrdinalIgnoreCase))
                return PackReadResult.Fail(PackReadError.InvalidPrompt, Loc.Import_PromptOnly);
            return PackReadResult.Ok(new CapabilityPack
            {
                Kind = SharedCapabilityKind.Prompt,
                Format = CapabilityPackFormat.LumiPack,
                Name = prompt.Name,
                Description = prompt.Description,
                IconGlyph = "\u2728",
                Prompt = prompt
            });
        }

        if (lumi is null && skills.Count == 0 && servers.Count == 0)
            return PackReadResult.Fail(PackReadError.EmptyPack);

        if (lumi is not null)
        {
            var skillSlugs = skills.Select(static skill => skill.Slug).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var serverNames = servers.Select(static server => server.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var missing in lumi.SkillSlugs.Where(slug => !skillSlugs.Contains(slug))
                         .Concat(lumi.McpServerNames.Where(name => !serverNames.Contains(name))))
            {
                notes.Add(new PackNote(PackNoteKind.MissingReference, missing));
            }

            lumi = lumi with
            {
                SkillSlugs = lumi.SkillSlugs.Where(skillSlugs.Contains).ToList(),
                McpServerNames = lumi.McpServerNames.Where(serverNames.Contains).ToList()
            };
        }

        var kind = lumi is not null
            ? SharedCapabilityKind.Lumi
            : servers.Count > 0 && skills.Count == 0 ? SharedCapabilityKind.McpServer : SharedCapabilityKind.Skill;
        var primaryName = lumi?.Name ?? (kind == SharedCapabilityKind.McpServer ? servers[0].Name : skills[0].Name);
        var name = PackText.SingleLine(frontmatter.GetString("name"));
        var icon = PackText.SingleLine(frontmatter.GetString("icon"));

        return PackReadResult.Ok(new CapabilityPack
        {
            Kind = kind,
            Format = CapabilityPackFormat.LumiPack,
            Name = name.Length > 0 ? name : primaryName,
            Description = PackText.SingleLine(frontmatter.GetString("description")),
            IconGlyph = icon.Length > 0
                ? icon
                : lumi?.IconGlyph ?? (kind == SharedCapabilityKind.McpServer ? "🔌" : skills[0].IconGlyph),
            Skills = skills,
            Lumi = lumi,
            McpServers = servers,
            Notes = notes
        });
    }

    private static SharedLumi? ReadLumiDocument(string content)
    {
        if (!Frontmatter.TryParse(content, out var frontmatter, out var prompt, out _))
            return null;

        var name = PackText.SingleLine(frontmatter.GetString("name"));
        if (name.Length == 0)
            return null;

        // "tools: all" (or no tools key) means unrestricted; a list, even an empty one, restricts.
        var tools = frontmatter.GetList("tools");
        var icon = PackText.SingleLine(frontmatter.GetString("icon"));
        return new SharedLumi(
            name,
            PackText.SingleLine(frontmatter.GetString("description")),
            PackText.NormalizeNewlines(prompt).Trim(),
            icon.Length > 0 ? icon : "✦",
            tools?.Select(static tool => tool.Trim()).Where(static tool => tool.Length > 0).Distinct(StringComparer.Ordinal).ToList(),
            (frontmatter.GetList("skills") ?? []).Select(static slug => slug.Trim()).Where(static slug => slug.Length > 0).ToList(),
            (frontmatter.GetList("mcp-servers") ?? []).Select(static server => server.Trim()).Where(static server => server.Length > 0).ToList());
    }

    private static PackReadResult ReadMcpConfig(string json)
    {
        var notes = new List<PackNote>();
        var servers = ParseMcpServers(json, notes, out var error, out var detail);
        if (error != PackReadError.None)
            return PackReadResult.Fail(error, detail);
        if (servers.Count == 0)
            return PackReadResult.Fail(PackReadError.NoMcpServers);

        return PackReadResult.Ok(new CapabilityPack
        {
            Kind = SharedCapabilityKind.McpServer,
            Format = CapabilityPackFormat.McpConfig,
            Name = servers.Count == 1
                ? servers[0].Name
                : string.Join(", ", servers.Take(3).Select(static server => server.Name))
                  + (servers.Count > 3 ? " +" + (servers.Count - 3).ToString(System.Globalization.CultureInfo.InvariantCulture) : ""),
            Description = servers.Count == 1 ? servers[0].Description : "",
            IconGlyph = "🔌",
            McpServers = servers,
            Notes = notes
        });
    }

    internal static List<SharedMcpServer> ParseMcpServers(
        string json,
        List<PackNote> notes,
        out PackReadError error,
        out string? errorDetail)
    {
        error = PackReadError.None;
        errorDetail = null;
        var servers = new List<SharedMcpServer>();
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, PackText.LenientJson);
        }
        catch (JsonException ex)
        {
            error = PackReadError.InvalidJson;
            errorDetail = ex.Message;
            return servers;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = PackReadError.NoMcpServers;
                return servers;
            }

            if (TryGetObject(root, "mcpServers", out var map)
                || TryGetObject(root, "servers", out map)
                || (TryGetObject(root, "mcp", out var mcp) && TryGetObject(mcp, "servers", out map)))
            {
                if (map.GetPropertyCount() > MaxItems)
                    error = PackReadError.TooLarge;
                else
                    AddServers(map, servers, notes);
            }
            else if (LooksLikeServer(root))
            {
                var name = GetString(root, "name") ?? DeriveServerName(root);
                if (ReadServer(name, root, notes) is { } server)
                    servers.Add(server);
            }
            else if (root.EnumerateObject().Any()
                     && root.EnumerateObject().All(static property => property.Value.ValueKind == JsonValueKind.Object && LooksLikeServer(property.Value)))
            {
                if (root.GetPropertyCount() > MaxItems)
                    error = PackReadError.TooLarge;
                else
                    AddServers(root, servers, notes);
            }
            else
            {
                error = PackReadError.NoMcpServers;
            }
        }

        return servers;
    }

    private static void AddServers(JsonElement map, List<SharedMcpServer> servers, List<PackNote> notes)
    {
        foreach (var property in map.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Object)
                continue;
            if (ReadServer(property.Name, property.Value, notes) is { } server
                && !servers.Any(existing => existing.Name.Equals(server.Name, StringComparison.OrdinalIgnoreCase)))
            {
                servers.Add(server);
            }
        }
    }

    private static SharedMcpServer? ReadServer(string name, JsonElement element, List<PackNote> notes)
    {
        var displayName = PackText.SingleLine(name, 120);
        if (displayName.Length == 0)
            displayName = DeriveServerName(element);

        var type = (GetString(element, "type") ?? GetString(element, "transport") ?? "").Trim().ToLowerInvariant();
        var command = GetString(element, "command")?.Trim() ?? "";
        var url = (GetString(element, "url") ?? GetString(element, "serverUrl") ?? "").Trim();
        var isRemote = type switch
        {
            "http" or "sse" or "remote" or "streamable-http" or "streamablehttp" or "streamable_http" or "ws" or "websocket" => true,
            "stdio" or "local" => false,
            _ => command.Length == 0 && url.Length > 0
        };

        if ((isRemote && url.Length == 0) || (!isRemote && command.Length == 0))
        {
            notes.Add(new PackNote(PackNoteKind.SkippedServer, displayName));
            return null;
        }

        var tools = GetStringArray(element, "tools");
        if (tools.Count == 1 && tools[0] == "*")
            tools = [];

        int? timeout = element.TryGetProperty("timeout", out var timeoutElement)
                       && timeoutElement.ValueKind == JsonValueKind.Number
                       && timeoutElement.TryGetInt32(out var parsedTimeout)
                       && parsedTimeout > 0
            ? parsedTimeout
            : null;

        return new SharedMcpServer(
            displayName,
            PackText.SingleLine(GetString(element, "description")),
            isRemote,
            isRemote ? "" : command,
            isRemote ? [] : GetStringArray(element, "args"),
            isRemote ? url : "",
            isRemote ? [] : GetObjectKeys(element, "env"),
            isRemote ? GetObjectKeys(element, "headers") : [],
            tools,
            timeout);
    }

    private static bool LooksLikeServer(JsonElement element)
        => element.ValueKind == JsonValueKind.Object
           && (element.TryGetProperty("command", out _) || element.TryGetProperty("url", out _) || element.TryGetProperty("serverUrl", out _));

    private static string DeriveServerName(JsonElement element)
    {
        foreach (var arg in GetStringArray(element, "args"))
        {
            if (arg.StartsWith('-'))
                continue;

            var name = arg;
            var at = name.LastIndexOf('@');
            if (at > 0)
                name = name[..at];
            name = name[(name.LastIndexOf('/') + 1)..];
            foreach (var noise in new[] { "server-", "-server", "mcp-", "-mcp" })
                name = name.Replace(noise, "", StringComparison.OrdinalIgnoreCase);
            if (name.Trim('-').Length > 0)
                return PackText.HumanizeName(name.Trim('-'));
        }

        var url = GetString(element, "url") ?? GetString(element, "serverUrl");
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Length > 0)
            return uri.Host;

        return GetString(element, "command") is { Length: > 0 } command ? PackText.HumanizeName(Path.GetFileNameWithoutExtension(command)) : Loc.Share_PackMcpServer;
    }

    private static bool TryGetObject(JsonElement element, string name, out JsonElement value)
        => element.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Object;

    private static string? GetString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static List<string> GetStringArray(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
            return [];

        return value.EnumerateArray()
            .Select(static item => item.ValueKind switch
            {
                JsonValueKind.String => item.GetString() ?? "",
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => item.GetRawText(),
                _ => null
            })
            .OfType<string>()
            .ToList();
    }

    private static List<string> GetObjectKeys(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Object)
            return [];

        return value.EnumerateObject()
            .Select(static property => property.Name.Trim())
            .Where(static key => key.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Agent Skills are folders; a Lumi skill is one document. When the source is a <c>SKILL.md</c>
    /// inside a skill folder, name what else lives there so the receipt can say it was left behind.
    /// </summary>
    private static IReadOnlyList<string> FindCompanionFiles(string? sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath)
            || !string.Equals(Path.GetFileName(sourcePath), CapabilityPackWriter.SkillFileName, StringComparison.OrdinalIgnoreCase))
            return [];

        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(sourcePath));
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                return [];

            return Directory.EnumerateFileSystemEntries(directory)
                .Where(entry => !string.Equals(Path.GetFileName(entry), CapabilityPackWriter.SkillFileName, StringComparison.OrdinalIgnoreCase)
                                && !Path.GetFileName(entry).StartsWith('.'))
                .Take(MaxCompanionFiles)
                .OrderBy(static entry => entry, StringComparer.OrdinalIgnoreCase)
                .Select(static entry => Directory.Exists(entry) ? Path.GetFileName(entry) + "/" : Path.GetFileName(entry))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return [];
        }
    }
}
