using Lumi.Models;
using Lumi.Services;

namespace Lumi.Tests;

/// <summary>A throwaway skills folder for tests that need library skills, deleted on dispose.</summary>
internal sealed class TempSkillLibrary : IDisposable
{
    public TempSkillLibrary()
    {
        Root = Path.Combine(TestProfile.Root, "skills-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public DataStore CreateStore(AppData? data = null) => new(data ?? new AppData(), Root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

internal static class SkillTestExtensions
{
    /// <summary>
    /// A library under a fixed temp folder holding the given skills, for tests that build a
    /// <see cref="DataStore"/> without its constructor.
    /// </summary>
    public static SkillLibrary FixedLibrary(string folderName, params string[] displayNames)
    {
        var library = new SkillLibrary(Path.Combine(TestProfile.Root, folderName));
        foreach (var displayName in displayNames)
        {
            if (library.Find(SkillLibrary.ToSkillName(displayName)) is null)
                library.Create(new SkillDraft(displayName, "", ""));
        }
        return library;
    }

    /// <summary>Gives a constructor-less <see cref="DataStore"/> a skill library.</summary>
    public static void SetSkillLibrary(this DataStore store, SkillLibrary library)
        => typeof(DataStore)
            .GetField("<SkillLibrary>k__BackingField", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(store, library);

    /// <summary>Creates a library skill the way every Lumi write does.</summary>
    public static Skill AddSkill(
        this DataStore store,
        string displayName,
        string body = "",
        string description = "",
        bool isBuiltIn = false,
        string? iconGlyph = null)
        => store.SkillLibrary.Create(new SkillDraft(displayName, description, body, iconGlyph, isBuiltIn));

    public static string Instructions(this DataStore store, Skill skill)
        => store.SkillLibrary.ReadInstructions(skill.Name) ?? "";
}
