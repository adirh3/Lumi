using Lumi.Models;
using Lumi.Services;
using Xunit;

namespace Lumi.Tests;

public sealed class SkillLibraryTests : IDisposable
{
    private readonly TempSkillLibrary _temp = new();

    public void Dispose() => _temp.Dispose();

    private SkillLibrary Library => new(_temp.Root);

    private void WriteSkillFile(string folder, string text)
    {
        Directory.CreateDirectory(Path.Combine(_temp.Root, folder));
        File.WriteAllText(Path.Combine(_temp.Root, folder, SkillLibrary.SkillFileName), text);
    }

    [Fact]
    public void ANameYamlWouldReadAsANumber_IsWrittenQuoted()
    {
        var library = Library;

        var created = library.Create(new SkillDraft("2048", "", "Play."));
        var saved = library.Save(created.Name, new SkillDraft("2048", "Puzzle", "Play well.", null, IsBuiltIn: false));

        Assert.Equal("2048", saved.Name);
        Assert.Equal(SkillState.Ok, saved.State);
        Assert.Contains("name: \"2048\"\n", File.ReadAllText(saved.FilePath));
    }

    [Fact]
    public void SavingAHandWrittenSkill_KeepsItsFolderAndTheFrontMatterLumiDoesNotOwn()
    {
        WriteSkillFile("pdf-tools",
            """
            ---
            name: pdf-tools
            description: Old description
            license: MIT
            # keep this comment
            allowed-tools:
              - bash
              - view
            metadata:
              author: someone
              lumi-name: PDF Tools
            ---

            Old body.
            """);
        var library = Library;

        var saved = library.Save("pdf-tools", new SkillDraft("Document Tools", "New description", "New body.", "📄", IsBuiltIn: false));

        Assert.Equal("pdf-tools", saved.Name);
        Assert.Equal("Document Tools", saved.DisplayName);
        Assert.Equal(Path.Combine(_temp.Root, "pdf-tools"), saved.FolderPath);
        Assert.Single(Directory.GetDirectories(_temp.Root), folder => !Path.GetFileName(folder).StartsWith('.'));

        var text = File.ReadAllText(saved.FilePath);
        Assert.Contains("license: MIT\n", text);
        Assert.Contains("# keep this comment\n", text);
        Assert.Contains("allowed-tools:\n  - bash\n  - view\n", text);
        Assert.Contains("  author: someone\n", text);
        Assert.Contains("lumi-name: \"Document Tools\"", text);
        Assert.DoesNotContain("PDF Tools", text);
        Assert.Equal("New body.", library.ReadInstructions("pdf-tools"));
        Assert.Equal("New description", saved.Description);

        Assert.Contains("Old body.", File.ReadAllText(Assert.Single(Directory.GetFiles(library.BackupsDirectory))));
    }

    [Fact]
    public void FoldersTheRuntimeWouldSkip_AreInvalidOrIgnored()
    {
        WriteSkillFile("no-front-matter", "Just some instructions.");
        WriteSkillFile("no-name", "---\ndescription: Has no name\n---\n\nBody");
        WriteSkillFile(".hidden", "---\nname: hidden\ndescription: Hidden\n---\n\nBody");
        WriteSkillFile("good", "---\nname: good\ndescription: Fine\n---\n\nBody");
        Directory.CreateDirectory(Path.Combine(_temp.Root, "no-skill-file"));
        var library = Library;

        var skills = library.List();

        Assert.Equal(["good", "no-front-matter", "no-name"], skills.Select(static skill => skill.Name).Order().ToArray());
        Assert.Equal(SkillState.Ok, skills.Single(skill => skill.Name == "good").State);
        Assert.All(skills.Where(skill => skill.Name != "good"), skill =>
        {
            Assert.Equal(SkillState.Invalid, skill.State);
            Assert.False(string.IsNullOrEmpty(skill.Error));
        });
        Assert.Null(library.Find("no-name"));
        Assert.Null(library.Find("hidden"));
    }

    [Fact]
    public void Delete_MovesTheFolderToDeleted_AndNamesAreNotReusedUntilItIsGone()
    {
        var library = Library;
        var first = library.Create(new SkillDraft("Tone", "", "one", null, false));
        var second = library.Create(new SkillDraft("Tone", "", "two", null, false));
        var third = library.Create(new SkillDraft("tone!", "", "three", null, false));
        Assert.Equal(["tone", "tone-2", "tone-3"], new[] { first.Name, second.Name, third.Name });
        Assert.Equal("tone-4", library.CreateUniqueName("Tone"));
        Assert.Equal("tone-5", library.CreateUniqueName("Tone", ["TONE-4"]));

        Assert.True(library.Delete("tone-2"));

        Assert.False(Directory.Exists(second.FolderPath));
        var deleted = Assert.Single(Directory.GetDirectories(library.DeletedDirectory));
        Assert.StartsWith("tone-2-", Path.GetFileName(deleted));
        Assert.Equal("two", SkillLibrary.ExtractBody(File.ReadAllText(Path.Combine(deleted, SkillLibrary.SkillFileName))));
        Assert.Equal(["tone", "tone-3"], library.List().Select(static skill => skill.Name).ToArray());
        Assert.Equal("tone-2", library.CreateUniqueName("Tone"));
        Assert.False(library.Delete("tone-2"));
    }
}
