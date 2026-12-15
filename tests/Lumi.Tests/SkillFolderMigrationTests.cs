using System.Text.Json;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.Sharing;
using Xunit;

namespace Lumi.Tests;

/// <summary>Moving skills from <c>data.json</c> into library folders (design §5.9).</summary>
public sealed class SkillFolderMigrationTests : IDisposable
{
    private static readonly Guid BuiltInId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid ToneId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid FirstNotesId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid SecondNotesId = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid SluggedId = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly Guid UnicodeId = Guid.Parse("66666666-6666-6666-6666-666666666666");
    private static readonly Guid DeletedId = Guid.Parse("77777777-7777-7777-7777-777777777777");

    private readonly TempSkillLibrary _skills = new();

    public void Dispose() => _skills.Dispose();

    [Fact]
    public void LegacySkills_BecomeFoldersWithTheirMetadata_AndTheIdMapIsWritten()
    {
        var data = LegacyData();

        var store = new DataStore(data, _skills.Root);

        var skills = store.SkillLibrary.List();
        Assert.Equal(6, skills.Count);
        Assert.All(skills, skill => Assert.Equal(SkillState.Ok, skill.State));

        var builtIn = ReadSkill("code-helper");
        Assert.Equal("code-helper", builtIn.Frontmatter.GetString("name"));
        Assert.Equal("Writes code", builtIn.Frontmatter.GetString("description"));
        Assert.Equal("Code Helper", builtIn.Metadata["lumi-name"]);
        Assert.Equal("🧩", builtIn.Metadata["lumi-icon"]);
        Assert.Equal("true", builtIn.Metadata["lumi-builtin"]);
        Assert.Equal(BuiltInId.ToString(), builtIn.Metadata["lumi-id"]);
        Assert.Equal("BUILTIN_BODY", builtIn.Body.Trim());

        var tone = ReadSkill("tone");
        Assert.Equal("Friendly: \"warm\" # not a comment", tone.Frontmatter.GetString("description"));
        Assert.Equal("Tone", tone.Metadata["lumi-name"]);
        Assert.False(tone.Metadata.ContainsKey("lumi-builtin"));
        Assert.Equal(ToneId.ToString(), tone.Metadata["lumi-id"]);
        Assert.Equal("Be kind.\nAlways.", tone.Body.Trim());

        // Two skills with one display name keep both, in data.json order.
        Assert.Equal("FIRST_NOTES", ReadSkill("notes").Body.Trim());
        Assert.Equal("SECOND_NOTES", ReadSkill("notes-2").Body.Trim());
        Assert.Equal("Notes", ReadSkill("notes-2").Metadata["lumi-name"]);

        Assert.Equal("Code Reviewer Pro!", ReadSkill("code-reviewer-pro").Metadata["lumi-name"]);

        var unicode = Assert.Single(skills, skill => skill.DisplayName == "Résumé ✍ Writer");
        Assert.True(SkillLibrary.IsValidName(unicode.Name));
        Assert.Equal(Path.Combine(_skills.Root, unicode.Name), unicode.FolderPath);

        Assert.Equal(
            new Dictionary<Guid, string>
            {
                [BuiltInId] = "code-helper",
                [ToneId] = "tone",
                [FirstNotesId] = "notes",
                [SecondNotesId] = "notes-2",
                [SluggedId] = "code-reviewer-pro",
                [UnicodeId] = unicode.Name,
            },
            ReadMap());

        // data.json keeps its skills for a downgrade.
        Assert.Equal(6, store.Data.LegacySkills.Count);
    }

    [Fact]
    public void RunningAgain_CreatesNothingNew_AndDoesNotBringBackADeletedSkill()
    {
        var data = LegacyData();
        var first = new DataStore(data, _skills.Root);
        Assert.True(first.SkillLibrary.Delete("tone"));

        var second = new DataStore(data, _skills.Root);

        Assert.Equal(5, second.SkillLibrary.List().Count);
        Assert.Null(second.SkillLibrary.Find("tone"));
        Assert.Null(second.SkillLibrary.Find("tone-2"));
        Assert.Equal(6, ReadMap().Count);
    }

    [Fact]
    public void APartialRun_IsResumedWithoutDuplicatingTheSkillsItAlreadyMoved()
    {
        new SkillLibrary(_skills.Root).Create(new SkillDraft("Tone", "Friendly", "MOVED_EARLIER", LegacyId: ToneId));
        File.WriteAllText(
            Path.Combine(_skills.Root, ".migration.json"),
            JsonSerializer.Serialize(new Dictionary<Guid, string> { [ToneId] = "tone" }, AppDataJsonContext.Default.DictionaryGuidString));

        var store = new DataStore(LegacyData(), _skills.Root);

        var names = store.SkillLibrary.List().Select(static skill => skill.Name).ToList();
        Assert.Equal(6, names.Count);
        Assert.DoesNotContain("tone-2", names);
        Assert.Equal("MOVED_EARLIER", store.SkillLibrary.ReadInstructions("tone")!.Trim());
        Assert.Equal(6, ReadMap().Count);
    }

    [Fact]
    public void AnEditedMirrorWins_ItsOriginalIsBackedUp_AndAllMirrorsAreMovedAside()
    {
        var data = new AppData
        {
            LegacySkills =
            [
                new LegacySkill { Id = ToneId, Name = "Tone", Description = "Friendly", Content = "Be kind." },
                new LegacySkill { Id = FirstNotesId, Name = "Brief", Description = "Short", Content = "Keep it short." },
            ]
        };
        File.WriteAllText(Path.Combine(_skills.Root, "Tone.md"),
            "---\nname: Tone\ndescription: Edited in the mirror\n---\n\nBe very kind.\n");
        File.WriteAllText(Path.Combine(_skills.Root, "Brief.md"),
            "---\nname: Brief\ndescription: Short\n---\n\nKeep it short.\n");

        var store = new DataStore(data, _skills.Root);

        var tone = Assert.IsType<Skill>(store.SkillLibrary.Find("tone"));
        Assert.Equal("Be very kind.", store.SkillLibrary.ReadInstructions("tone")!.Trim());
        Assert.Equal("Edited in the mirror", tone.Description);
        var backups = Directory.GetFiles(store.SkillLibrary.BackupsDirectory);
        var backup = Assert.Single(backups);
        Assert.StartsWith("tone-", Path.GetFileName(backup));
        Assert.Equal("Be kind.", File.ReadAllText(backup));

        Assert.Equal("Keep it short.", store.SkillLibrary.ReadInstructions("brief")!.Trim());
        Assert.Empty(Directory.GetFiles(_skills.Root, "*.md"));
        Assert.Equal(
            ["Brief.md", "Tone.md"],
            Directory.GetFiles(Path.Combine(_skills.Root, ".legacy")).Select(Path.GetFileName).Order().ToArray());
    }

    [Fact]
    public void LegacyLinks_OnLumisAndChats_BecomeSkillNames()
    {
        var data = JsonSerializer.Deserialize(
            $$"""
            {
              "skills": [ { "id": "{{ToneId}}", "name": "Tone", "content": "Be kind." } ],
              "agents": [
                { "name": "Old", "skillIds": [ "{{ToneId}}", "{{DeletedId}}" ] },
                { "name": "Current", "skillIds": [ "{{ToneId}}" ], "skillNames": [ "external-skill" ] }
              ]
            }
            """,
            AppDataJsonContext.Default.AppData)!;
        var legacyChat = new Chat
        {
            ActiveSkillNames = ["already-there"],
            LegacyActiveSkillIds = [ToneId, DeletedId],
            LegacyActiveExternalSkillNames = ["external-skill", "Already-There"],
        };
        var currentChat = new Chat { ActiveSkillNames = ["kept"] };
        data.Chats = [legacyChat, currentChat];

        var store = new DataStore(data, _skills.Root);

        Assert.Equal(["tone"], store.Data.Agents.Single(agent => agent.Name == "Old").SkillNames);
        Assert.Equal(["external-skill"], store.Data.Agents.Single(agent => agent.Name == "Current").SkillNames);
        Assert.Equal(["already-there", "tone", "external-skill"], legacyChat.ActiveSkillNames);
        Assert.Empty(legacyChat.LegacyActiveSkillIds);
        Assert.Empty(legacyChat.LegacyActiveExternalSkillNames);
        Assert.Equal(["kept"], currentChat.ActiveSkillNames);
    }

    [Fact]
    public void AFailedMigration_DoesNotStopStartup_AndLeavesLumiLinksToRetry()
    {
        File.WriteAllText(Path.Combine(_skills.Root, ".migration.json"), "{ not json");
        var data = JsonSerializer.Deserialize(
            $$"""
            {
              "skills": [ { "id": "{{ToneId}}", "name": "Tone", "content": "Be kind." } ],
              "agents": [ { "name": "Old", "skillIds": [ "{{ToneId}}" ] } ]
            }
            """,
            AppDataJsonContext.Default.AppData)!;

        var store = new DataStore(data, _skills.Root);

        var agent = Assert.Single(store.Data.Agents);
        Assert.True(agent.NeedsSkillNameMigration);
        var saved = JsonSerializer.Serialize(store.Data, AppDataJsonContext.Default.AppData);
        Assert.DoesNotContain("\"skillNames\"", saved);
        Assert.Contains(ToneId.ToString(), saved);
    }

    [Fact]
    public void TheDataFileBackup_IsTakenOnlyOnce()
    {
        var dataFile = Path.Combine(_skills.Root, "data.json");
        var backup = Path.Combine(_skills.Root, "data.json.pre-skill-folders.bak");
        File.WriteAllText(dataFile, "BEFORE_MIGRATION");

        DataStore.BackupDataFileOnce(dataFile, backup);
        File.WriteAllText(dataFile, "AFTER_MIGRATION");
        DataStore.BackupDataFileOnce(dataFile, backup);

        Assert.Equal("BEFORE_MIGRATION", File.ReadAllText(backup));
    }

    private static AppData LegacyData() => new()
    {
        LegacySkills =
        [
            new LegacySkill
            {
                Id = BuiltInId, Name = "Code Helper", Description = "Writes code", Content = "BUILTIN_BODY",
                IconGlyph = "🧩", IsBuiltIn = true
            },
            new LegacySkill
            {
                Id = ToneId, Name = "Tone", Description = "Friendly: \"warm\" # not a comment",
                Content = "Be kind.\r\nAlways.", IconGlyph = "😊"
            },
            new LegacySkill { Id = FirstNotesId, Name = "Notes", Content = "FIRST_NOTES" },
            new LegacySkill { Id = SecondNotesId, Name = "Notes", Content = "SECOND_NOTES" },
            new LegacySkill { Id = SluggedId, Name = "Code Reviewer Pro!", Content = "SLUGGED" },
            new LegacySkill { Id = UnicodeId, Name = "Résumé ✍ Writer", Content = "UNICODE" },
        ]
    };

    private (Frontmatter Frontmatter, IReadOnlyDictionary<string, string> Metadata, string Body) ReadSkill(string name)
    {
        var text = File.ReadAllText(Path.Combine(_skills.Root, name, SkillLibrary.SkillFileName));
        Assert.True(Frontmatter.TryParse(text, out var frontmatter, out var body, out var error), error);
        return (frontmatter, frontmatter.GetMap("metadata") ?? new Dictionary<string, string>(), body);
    }

    private Dictionary<Guid, string> ReadMap()
        => JsonSerializer.Deserialize(
            File.ReadAllText(Path.Combine(_skills.Root, ".migration.json")),
            AppDataJsonContext.Default.DictionaryGuidString)!;
}
