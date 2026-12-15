using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services.Capabilities;
using Lumi.Services.Sharing;

namespace Lumi.Services;

/// <summary>
/// Lumi's skill library: one folder per skill under <see cref="Root"/>, each holding <c>SKILL.md</c>
/// and the files it uses. The folders are the source of truth; this class keeps no state of its own
/// beyond a cache of parsed front matter, and it is the only code that writes library files.
/// </summary>
public sealed class SkillLibrary
{
    public const string SkillFileName = "SKILL.md";
    public const string DefaultIcon = "⚡";
    public const int MaxNameLength = 64;

    /// <summary>Most files a skill folder may bring in through import or a copy.</summary>
    public const int MaxImportFiles = 200;
    /// <summary>Most bytes a skill folder may bring in through import or a copy.</summary>
    public const long MaxImportBytes = 10L * 1024 * 1024;

    private const string MetadataKey = "metadata";
    private const string DisplayNameKey = "lumi-name";
    private const string IconKey = "lumi-icon";
    private const string BuiltInKey = "lumi-builtin";
    private const string LegacyIdKey = "lumi-id";
    private const int MaxBackupsPerSkill = 10;
    private static readonly TimeSpan DeletedRetention = TimeSpan.FromDays(30);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly object _sync = new();
    private readonly Dictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);

    private sealed record CacheEntry(DateTime LastWriteUtc, long Length, Skill Skill);

    public SkillLibrary(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Root = root;
    }

    public string Root { get; }

    /// <summary>Rolling copies of the text a save replaced.</summary>
    public string BackupsDirectory => Path.Combine(Root, ".backups");

    /// <summary>Deleted skill folders, kept for <see cref="DeletedRetention"/>.</summary>
    public string DeletedDirectory => Path.Combine(Root, ".deleted");

    /// <summary>Raised after Lumi creates, edits or deletes a library skill.</summary>
    public event Action? Changed;

    // ── Reading ────────────────────────────────────────────────────────────

    /// <summary>
    /// Every skill folder in the library, oldest first. Only the front matter is read, and only
    /// for files that changed since the last call. Folders whose name starts with a dot are skipped,
    /// as the runtime skips them.
    /// </summary>
    public IReadOnlyList<Skill> List()
    {
        if (!Directory.Exists(Root))
            return [];

        var skills = new List<Skill>();
        lock (_sync)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var folder in SafeEnumerateDirectories(Root))
            {
                if (Path.GetFileName(folder).StartsWith('.'))
                    continue;

                var file = new FileInfo(Path.Combine(folder, SkillFileName));
                if (!file.Exists)
                    continue;

                seen.Add(folder);
                if (!_cache.TryGetValue(folder, out var entry)
                    || entry.LastWriteUtc != file.LastWriteTimeUtc
                    || entry.Length != file.Length)
                {
                    entry = new CacheEntry(file.LastWriteTimeUtc, file.Length, Load(folder, file.FullName));
                    _cache[folder] = entry;
                }

                skills.Add(entry.Skill);
            }

            foreach (var stale in _cache.Keys.Where(key => !seen.Contains(key)).ToList())
                _cache.Remove(stale);
        }

        return skills
            .OrderBy(static skill => skill.CreatedAt)
            .ThenBy(static skill => skill.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>The usable skill with this name, matched case-insensitively as the runtime does.</summary>
    public Skill? Find(string? name)
        => string.IsNullOrWhiteSpace(name)
            ? null
            : List().FirstOrDefault(skill =>
                skill.State == SkillState.Ok && string.Equals(skill.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The instructions (the body of <c>SKILL.md</c>), read from disk on every call.</summary>
    public string? ReadInstructions(string? name)
        => ReadSkillFile(name) is { } text ? ExtractBody(text) : null;

    /// <summary>The instructions of an already-listed skill.</summary>
    public static string ReadInstructions(Skill skill)
        => TryReadAllText(skill.FilePath) is { } text ? ExtractBody(text) : "";

    /// <summary>The whole <c>SKILL.md</c>, front matter included.</summary>
    public string? ReadSkillFile(string? name)
        => Find(name) is { } skill ? TryReadAllText(skill.FilePath) : null;

    /// <summary>
    /// The files a skill folder holds besides <c>SKILL.md</c>, as paths relative to the folder with
    /// <c>/</c> separators. Hidden entries are skipped.
    /// </summary>
    public static IReadOnlyList<string> ListFiles(Skill skill) => ListFiles(skill.FolderPath);

    /// <inheritdoc cref="ListFiles(Skill)"/>
    public static IReadOnlyList<string> ListFiles(string folder)
    {
        if (!Directory.Exists(folder))
            return [];

        var files = new List<string>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(folder, path);
                if (relative.Equals(SkillFileName, StringComparison.OrdinalIgnoreCase) || IsHidden(relative))
                    continue;
                files.Add(relative.Replace('\\', '/'));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("[Skills] Could not list files in {0}: {1}", folder, ex.Message);
        }

        files.Sort(StringComparer.OrdinalIgnoreCase);
        return files;
    }

    // ── Names ──────────────────────────────────────────────────────────────

    /// <summary>
    /// The skill name for a display name: lowercase letters, digits and hyphens, at most
    /// <see cref="MaxNameLength"/> characters (the Agent Skills naming rules).
    /// </summary>
    public static string ToSkillName(string? displayName)
    {
        var slug = CapabilitySnapshot.Slugify(displayName) ?? "";
        var name = new string(slug.Where(static character =>
            char.IsAsciiLetterOrDigit(character) || character == '-').ToArray()).ToLowerInvariant().Trim('-');
        if (name.Length == 0)
            return "skill";
        return name[..Math.Min(MaxNameLength, name.Length)].TrimEnd('-');
    }

    /// <summary>True when <paramref name="name"/> already follows the skill naming rules.</summary>
    public static bool IsValidName(string? name)
        => !string.IsNullOrEmpty(name)
           && name.Length <= MaxNameLength
           && name.All(static character => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '-')
           && name[0] != '-' && name[^1] != '-';

    /// <summary>
    /// A name for a new skill that no library folder and none of <paramref name="reservedNames"/>
    /// (for example, external skills) already use. Adds <c>-2</c>, <c>-3</c> and so on when needed.
    /// </summary>
    public string CreateUniqueName(string? displayName, IEnumerable<string>? reservedNames = null)
    {
        var baseName = ToSkillName(displayName);
        var taken = new HashSet<string>(reservedNames ?? [], StringComparer.OrdinalIgnoreCase);
        foreach (var skill in List())
            taken.Add(skill.Name);

        for (var suffix = 1; ; suffix++)
        {
            var tail = suffix == 1 ? "" : $"-{suffix.ToString(CultureInfo.InvariantCulture)}";
            var candidate = baseName[..Math.Min(baseName.Length, MaxNameLength - tail.Length)].TrimEnd('-') + tail;
            if (!taken.Contains(candidate) && !Directory.Exists(Path.Combine(Root, candidate)))
                return candidate;
        }
    }

    // ── Writing ────────────────────────────────────────────────────────────

    /// <summary>
    /// Creates a skill folder. The single entry point for every way a skill is added: the editor,
    /// import, Make a copy, <c>manage_skills</c>, built-in seeding and the migration.
    /// </summary>
    /// <param name="draft">What the skill says.</param>
    /// <param name="reservedNames">Names to avoid besides the library's own (external skills).</param>
    /// <param name="sourceFolder">A folder whose files (except <c>SKILL.md</c>) are copied in.</param>
    /// <param name="sourceSkillFile">
    /// An existing <c>SKILL.md</c> to keep as-is apart from the keys Lumi owns, so a copied skill
    /// keeps any front matter Lumi doesn't know. When null the file is written from the draft.
    /// </param>
    public Skill Create(
        SkillDraft draft,
        IEnumerable<string>? reservedNames = null,
        string? sourceFolder = null,
        string? sourceSkillFile = null)
    {
        ArgumentNullException.ThrowIfNull(draft);
        string folder;
        lock (_sync)
        {
            var name = draft.Name is { } requested && IsValidName(requested)
                       && !List().Any(skill => string.Equals(skill.Name, requested, StringComparison.OrdinalIgnoreCase))
                       && !(reservedNames ?? []).Contains(requested, StringComparer.OrdinalIgnoreCase)
                       && !Directory.Exists(Path.Combine(Root, requested))
                ? requested
                : CreateUniqueName(draft.Name ?? draft.DisplayName, reservedNames);

            Directory.CreateDirectory(Root);
            var staging = Path.Combine(Root, $".staging-{Guid.NewGuid():N}");
            Directory.CreateDirectory(staging);
            try
            {
                if (!string.IsNullOrEmpty(sourceFolder))
                    CopyFolderContents(sourceFolder, staging);

                var text = sourceSkillFile is null
                    ? BuildSkillFile(name, draft)
                    : PatchSkillFile(sourceSkillFile, name, draft);
                WriteAllTextAtomic(Path.Combine(staging, SkillFileName), text);

                folder = Path.Combine(Root, name);
                Directory.Move(staging, folder);
            }
            catch
            {
                TryDeleteDirectory(staging);
                throw;
            }

            if (draft.CreatedAt is { } createdAt)
                TrySetCreationTime(folder, createdAt);
            _cache.Remove(folder);
        }

        Changed?.Invoke();
        return List().First(skill => string.Equals(skill.FolderPath, folder, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Updates a skill's display name, description, icon and instructions. The name never changes.
    /// Front matter keys Lumi doesn't own are kept, and the replaced text goes to
    /// <see cref="BackupsDirectory"/> first.
    /// </summary>
    public Skill Save(string name, SkillDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var skill = Find(name) ?? throw new InvalidOperationException($"Skill '{name}' was not found.");
        lock (_sync)
        {
            var prior = TryReadAllText(skill.FilePath) ?? "";
            var text = PatchSkillFile(prior, skill.Name, draft with { IsBuiltIn = draft.IsBuiltIn || skill.IsBuiltIn });
            if (string.Equals(prior, text, StringComparison.Ordinal))
                return skill;

            BackupSkillFile(skill.Name, prior);
            WriteAllTextAtomic(skill.FilePath, text);
            _cache.Remove(skill.FolderPath);
        }

        Changed?.Invoke();
        return Find(skill.Name)!;
    }

    /// <summary>Replaces the instructions only, keeping everything else in <c>SKILL.md</c>.</summary>
    public Skill SaveInstructions(string name, string body)
    {
        var skill = Find(name) ?? throw new InvalidOperationException($"Skill '{name}' was not found.");
        return Save(name, SkillDraft.From(skill, body));
    }

    /// <summary>
    /// Replaces a listed skill's whole <c>SKILL.md</c> verbatim. This is how a skill whose file can't
    /// be parsed gets fixed, so it works for invalid skills too. The replaced text is backed up first.
    /// Returns the skill as it now lists, or null when its folder is gone.
    /// </summary>
    public Skill? SaveSkillFile(Skill skill, string text)
    {
        ArgumentNullException.ThrowIfNull(skill);
        ArgumentNullException.ThrowIfNull(text);
        var folder = Path.GetFullPath(skill.FolderPath);
        if (!string.Equals(Path.GetDirectoryName(folder), Path.TrimEndingDirectorySeparator(Path.GetFullPath(Root)), StringComparison.OrdinalIgnoreCase)
            || !Directory.Exists(folder))
            throw new InvalidOperationException($"Skill '{skill.Name}' was not found.");

        lock (_sync)
        {
            var prior = TryReadAllText(skill.FilePath);
            if (string.Equals(prior, text, StringComparison.Ordinal))
                return skill;

            if (!string.IsNullOrEmpty(prior))
                BackupSkillFile(Path.GetFileName(folder), prior);
            WriteAllTextAtomic(skill.FilePath, text);
            _cache.Remove(skill.FolderPath);
        }

        Changed?.Invoke();
        return List().FirstOrDefault(listed =>
            string.Equals(listed.FolderPath, skill.FolderPath, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Copies files into a skill's folder, keeping their file names. Existing files are replaced.</summary>
    public IReadOnlyList<string> AddFiles(string name, IEnumerable<string> paths)
    {
        var skill = Find(name) ?? throw new InvalidOperationException($"Skill '{name}' was not found.");
        var added = new List<string>();
        foreach (var path in paths)
        {
            if (Directory.Exists(path))
            {
                var target = Path.Combine(skill.FolderPath, Path.GetFileName(Path.TrimEndingDirectorySeparator(path)));
                CopyFolderContents(path, target);
                added.Add(target);
            }
            else if (File.Exists(path))
            {
                var fileName = Path.GetFileName(path);
                if (fileName.Equals(SkillFileName, StringComparison.OrdinalIgnoreCase))
                    continue;
                var target = Path.Combine(skill.FolderPath, fileName);
                File.Copy(path, target, overwrite: true);
                added.Add(target);
            }
        }

        if (added.Count > 0)
            Changed?.Invoke();
        return added;
    }

    /// <summary>
    /// Moves a skill's folder into <see cref="DeletedDirectory"/>, where it stays for 30 days.
    /// Returns false when no such skill exists.
    /// </summary>
    public bool Delete(string name)
    {
        var skill = List().FirstOrDefault(candidate =>
            string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase));
        if (skill is null)
            return false;

        lock (_sync)
        {
            Directory.CreateDirectory(DeletedDirectory);
            var target = Path.Combine(
                DeletedDirectory,
                $"{Path.GetFileName(skill.FolderPath)}-{DateTime.Now:yyyyMMdd-HHmmss}");
            var attempt = 0;
            while (Directory.Exists(target))
                target = $"{target}-{++attempt}";
            Directory.Move(skill.FolderPath, target);
            _cache.Remove(skill.FolderPath);
            PruneDeleted();
        }

        Changed?.Invoke();
        return true;
    }

    /// <summary>Tells listeners that skill files changed outside <see cref="SkillLibrary"/>.</summary>
    public void NotifyChanged() => Changed?.Invoke();

    /// <summary>Saves the text a write is about to replace, keeping the latest ten per skill.</summary>
    public string BackupSkillFile(string name, string priorText)
    {
        Directory.CreateDirectory(BackupsDirectory);
        var baseName = $"{name}-{DateTime.Now:yyyyMMdd-HHmmss}";
        var path = Path.Combine(BackupsDirectory, baseName + ".md");
        var attempt = 0;
        while (File.Exists(path))
            path = Path.Combine(BackupsDirectory, $"{baseName}-{++attempt}.md");
        WriteAllTextAtomic(path, priorText);

        var stale = new DirectoryInfo(BackupsDirectory)
            .GetFiles($"{name}-*.md")
            .Where(file => IsBackupOf(file.Name, name))
            .OrderByDescending(static file => file.LastWriteTimeUtc)
            .ThenByDescending(static file => file.Name, StringComparer.Ordinal)
            .Skip(MaxBackupsPerSkill);
        foreach (var file in stale)
        {
            try { file.Delete(); }
            catch (IOException) { /* best-effort prune */ }
        }

        return path;
    }

    // A backup of "code" must not count "code-helper" backups: the part after the name is a timestamp.
    private static bool IsBackupOf(string fileName, string name)
        => fileName.Length > name.Length + 1 && char.IsAsciiDigit(fileName[name.Length + 1]);

    // ── SKILL.md text ──────────────────────────────────────────────────────

    /// <summary>A complete <c>SKILL.md</c> for a new skill.</summary>
    public static string BuildSkillFile(string name, SkillDraft draft)
    {
        var builder = new StringBuilder();
        builder.Append("---\n");
        builder.Append("name: ").Append(EncodeScalar(name)).Append('\n');
        builder.Append("description: ").Append(EncodeScalar(draft.Description)).Append('\n');
        builder.Append(MetadataKey).Append(":\n");
        foreach (var (key, value) in OwnedMetadata(draft))
        {
            if (value is not null)
                builder.Append("  ").Append(key).Append(": ").Append(EncodeScalar(value)).Append('\n');
        }

        builder.Append("---\n\n");
        builder.Append(PackText.NormalizeNewlines(draft.Body ?? ""));
        return builder.ToString();
    }

    /// <summary>
    /// Rewrites the keys Lumi owns (<c>name</c>, <c>description</c> and the <c>lumi-*</c> metadata) in
    /// an existing <c>SKILL.md</c>, keeping every other line of the front matter as it was, and replaces
    /// the body. A file without front matter gets a new one.
    /// </summary>
    public static string PatchSkillFile(string existing, string name, SkillDraft draft)
    {
        var lines = PackText.NormalizeNewlines(existing).TrimStart('\uFEFF').Split('\n');
        var start = 0;
        while (start < lines.Length && lines[start].Trim().Length == 0)
            start++;
        var end = -1;
        if (start < lines.Length && lines[start].TrimEnd() == "---")
        {
            for (var i = start + 1; i < lines.Length; i++)
            {
                if (lines[i].TrimEnd() is "---" or "...")
                {
                    end = i;
                    break;
                }
            }
        }

        if (end < 0)
            return BuildSkillFile(name, draft);

        var blocks = SplitTopLevel(lines[(start + 1)..end]);
        var output = new List<string>();
        var wroteName = false;
        var wroteDescription = false;
        var wroteMetadata = false;
        foreach (var block in blocks)
        {
            switch (block.Key?.ToLowerInvariant())
            {
                case "name":
                    output.Add($"name: {EncodeScalar(name)}");
                    wroteName = true;
                    break;
                case "description":
                    output.Add($"description: {EncodeScalar(draft.Description)}");
                    wroteDescription = true;
                    break;
                case MetadataKey:
                    output.AddRange(PatchMetadata(block.Lines, draft));
                    wroteMetadata = true;
                    break;
                default:
                    output.AddRange(block.Lines);
                    break;
            }
        }

        if (!wroteDescription)
            output.Insert(0, $"description: {EncodeScalar(draft.Description)}");
        if (!wroteName)
            output.Insert(0, $"name: {EncodeScalar(name)}");
        if (!wroteMetadata)
            output.AddRange(PatchMetadata([$"{MetadataKey}:"], draft));

        var builder = new StringBuilder();
        builder.Append("---\n");
        foreach (var line in output)
            builder.Append(line).Append('\n');
        builder.Append("---\n\n");
        builder.Append(PackText.NormalizeNewlines(draft.Body ?? ""));
        return builder.ToString();
    }

    /// <summary>The body of a <c>SKILL.md</c>; the whole text when it has no front matter.</summary>
    public static string ExtractBody(string text)
        => Frontmatter.TryParse(text, out _, out var body, out _) ? body : PackText.NormalizeNewlines(text);

    /// <summary>A JSON-compatible YAML double-quoted scalar, which avoids YAML implicit typing.</summary>
    public static string EncodeScalar(string? value)
        => JsonSerializer.Serialize(value ?? "", AppDataJsonContext.Default.String);

    private static IEnumerable<(string Key, string? Value)> OwnedMetadata(SkillDraft draft)
    {
        yield return (DisplayNameKey, draft.DisplayName);
        yield return (IconKey, string.IsNullOrWhiteSpace(draft.IconGlyph) ? DefaultIcon : draft.IconGlyph);
        yield return (BuiltInKey, draft.IsBuiltIn ? "true" : null);
        yield return (LegacyIdKey, draft.LegacyId?.ToString());
    }

    private sealed record Block(string? Key, List<string> Lines);

    // Top-level entries, each with its indented continuation lines. Comments and blank lines between
    // entries ride along with the entry before them, so they survive a rewrite.
    private static List<Block> SplitTopLevel(string[] lines)
    {
        var blocks = new List<Block>();
        foreach (var line in lines)
        {
            var isEntry = line.Length > 0 && !char.IsWhiteSpace(line[0]) && line[0] != '#' && line.Contains(':');
            if (isEntry)
            {
                blocks.Add(new Block(line[..line.IndexOf(':')].Trim(), [line]));
            }
            else if (blocks.Count == 0)
            {
                blocks.Add(new Block(null, [line]));
            }
            else
            {
                blocks[^1].Lines.Add(line);
            }
        }

        return blocks;
    }

    private static IEnumerable<string> PatchMetadata(List<string> block, SkillDraft draft)
    {
        var owned = OwnedMetadata(draft).ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        var header = block[0];
        var inline = header[(header.IndexOf(':') + 1)..].Trim();
        var kept = new List<string>();
        var indent = "  ";

        if (inline.Length > 0 && !inline.StartsWith('#'))
        {
            // A flow map ({a: b}) is rewritten as a block map so the Lumi keys can be added to it.
            if (Frontmatter.TryParse($"---\n{string.Join('\n', block)}\n---\n", out var parsed, out _, out _)
                && parsed.GetMap(MetadataKey) is { } map)
            {
                kept.AddRange(map
                    .Where(pair => !owned.ContainsKey(pair.Key))
                    .Select(pair => $"{indent}{pair.Key}: {EncodeScalar(pair.Value)}"));
            }
        }
        else
        {
            var children = block.Skip(1).ToList();
            var firstChild = children.FirstOrDefault(static child => child.Trim().Length > 0 && !child.TrimStart().StartsWith('#'));
            if (firstChild is not null)
                indent = firstChild[..(firstChild.Length - firstChild.TrimStart().Length)];

            var skipping = false;
            foreach (var child in children)
            {
                var trimmed = child.TrimStart();
                var childIndent = child.Length - trimmed.Length;
                if (childIndent == indent.Length && trimmed.Contains(':') && !trimmed.StartsWith('#'))
                {
                    var key = trimmed[..trimmed.IndexOf(':')].Trim();
                    skipping = owned.ContainsKey(key);
                }
                else if (childIndent < indent.Length && trimmed.Length > 0)
                {
                    skipping = false;
                }

                if (!skipping)
                    kept.Add(child);
            }
        }

        while (kept.Count > 0 && kept[^1].Trim().Length == 0)
            kept.RemoveAt(kept.Count - 1);

        yield return $"{MetadataKey}:";
        foreach (var line in kept)
            yield return line;
        foreach (var (key, value) in owned)
        {
            if (value is not null)
                yield return $"{indent}{key}: {EncodeScalar(value)}";
        }
    }

    // ── Loading ────────────────────────────────────────────────────────────

    private static Skill Load(string folder, string file)
    {
        var createdAt = SafeCreationTime(folder);
        var folderName = Path.GetFileName(folder);
        var text = TryReadAllText(file);
        string? error = null;
        if (text is null || !Frontmatter.TryParse(text, out var frontmatter, out _, out error))
        {
            return new Skill
            {
                Name = folderName,
                DisplayName = folderName,
                FolderPath = folder,
                CreatedAt = createdAt,
                State = SkillState.Invalid,
                Error = text is null ? Loc.Skills_FileUnreadable : error
            };
        }

        var name = NullIfEmpty(PackText.SingleLine(frontmatter.GetString("name")));
        var metadata = frontmatter.GetMap(MetadataKey);
        var displayName = NullIfEmpty(PackText.SingleLine(metadata?.GetValueOrDefault(DisplayNameKey)));
        var icon = PackText.SingleLine(metadata?.GetValueOrDefault(IconKey));
        return new Skill
        {
            Name = name ?? folderName,
            DisplayName = displayName ?? name ?? folderName,
            Description = frontmatter.GetString("description")?.Trim() ?? "",
            IconGlyph = string.IsNullOrWhiteSpace(icon) ? DefaultIcon : icon,
            IsBuiltIn = string.Equals(metadata?.GetValueOrDefault(BuiltInKey)?.Trim(), "true", StringComparison.OrdinalIgnoreCase),
            FolderPath = folder,
            CreatedAt = createdAt,
            State = name is null ? SkillState.Invalid : SkillState.Ok,
            Error = name is null ? Loc.Skills_NameMissing : null
        };
    }

    // ── File helpers ───────────────────────────────────────────────────────

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

    /// <summary>
    /// Lists the files a folder would bring into the library, enforcing the import rules: at most
    /// <see cref="MaxImportFiles"/> files and <see cref="MaxImportBytes"/> bytes, no symbolic links
    /// or junctions, and nothing hidden (including <c>.git</c>). Paths are relative, with <c>/</c>.
    /// </summary>
    public static bool TryCollectFolder(string folder, out IReadOnlyList<string> files, out string? error)
    {
        files = [];
        error = null;
        var root = Path.GetFullPath(folder);
        var collected = new List<string>();
        long total = 0;
        var pending = new Stack<string>();
        pending.Push(root);
        try
        {
            while (pending.Count > 0)
            {
                var current = pending.Pop();
                foreach (var entry in new DirectoryInfo(current).EnumerateFileSystemInfos())
                {
                    if (entry.Name.StartsWith('.'))
                        continue;
                    if (entry.LinkTarget is not null || entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        error = string.Format(CultureInfo.CurrentCulture, Loc.Skills_ImportLinkRejected, entry.Name);
                        return false;
                    }

                    var full = Path.GetFullPath(entry.FullName);
                    if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    {
                        error = string.Format(CultureInfo.CurrentCulture, Loc.Skills_ImportLinkRejected, entry.Name);
                        return false;
                    }

                    if (entry is DirectoryInfo directory)
                    {
                        pending.Push(directory.FullName);
                        continue;
                    }

                    var relative = Path.GetRelativePath(root, full).Replace('\\', '/');
                    collected.Add(relative);
                    total += ((FileInfo)entry).Length;
                    if (collected.Count > MaxImportFiles || total > MaxImportBytes)
                    {
                        error = string.Format(
                            CultureInfo.CurrentCulture,
                            Loc.Skills_ImportTooLarge,
                            MaxImportFiles,
                            MaxImportBytes / (1024 * 1024));
                        return false;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }

        collected.Sort(StringComparer.OrdinalIgnoreCase);
        files = collected;
        return true;
    }

    private static void CopyFolderContents(string source, string target)
    {
        if (!TryCollectFolder(source, out var files, out var error))
            throw new IOException(error);

        foreach (var relative in files)
        {
            if (relative.Equals(SkillFileName, StringComparison.OrdinalIgnoreCase))
                continue;
            var destination = Path.Combine(target, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(Path.Combine(source, relative.Replace('/', Path.DirectorySeparatorChar)), destination, overwrite: true);
        }
    }

    private void PruneDeleted()
    {
        try
        {
            foreach (var folder in new DirectoryInfo(DeletedDirectory).EnumerateDirectories())
            {
                if (DateTime.UtcNow - folder.CreationTimeUtc > DeletedRetention)
                    TryDeleteDirectory(folder.FullName);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("[Skills] Could not prune deleted skills: {0}", ex.Message);
        }
    }

    private static bool IsHidden(string relativePath)
        => relativePath.Split(['/', '\\']).Any(static segment => segment.StartsWith('.'));

    private static IEnumerable<string> SafeEnumerateDirectories(string root)
    {
        try
        {
            return Directory.GetDirectories(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("[Skills] Could not list {0}: {1}", root, ex.Message);
            return [];
        }
    }

    private static DateTimeOffset SafeCreationTime(string folder)
    {
        try
        {
            return new DateTimeOffset(Directory.GetCreationTimeUtc(folder), TimeSpan.Zero).ToLocalTime();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return DateTimeOffset.Now;
        }
    }

    private static void TrySetCreationTime(string folder, DateTimeOffset createdAt)
    {
        try
        {
            Directory.SetCreationTimeUtc(folder, createdAt.UtcDateTime);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Trace.TraceWarning("[Skills] Could not set the creation time of {0}: {1}", folder, ex.Message);
        }
    }

    internal static string? TryReadAllText(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("[Skills] Could not read {0}: {1}", path, ex.Message);
            return null;
        }
    }

    internal static void WriteAllTextAtomic(string path, string contents)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var tempPath = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(tempPath, contents, Utf8NoBom);
        File.Move(tempPath, path, overwrite: true);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("[Skills] Could not delete {0}: {1}", path, ex.Message);
        }
    }
}

/// <summary>What a skill says: the parts of <c>SKILL.md</c> Lumi writes.</summary>
/// <param name="Name">The name to use when free; otherwise one is derived from <paramref name="DisplayName"/>.</param>
/// <param name="LegacyId">The id an older version gave the skill; recorded in the front matter, never read.</param>
/// <param name="CreatedAt">Set as the folder's creation time, so the library keeps its order.</param>
public sealed record SkillDraft(
    string DisplayName,
    string Description,
    string Body,
    string? IconGlyph = null,
    bool IsBuiltIn = false,
    string? Name = null,
    Guid? LegacyId = null,
    DateTimeOffset? CreatedAt = null)
{
    public static SkillDraft From(Skill skill, string body)
        => new(skill.DisplayName, skill.Description, body, skill.IconGlyph, skill.IsBuiltIn);
}
