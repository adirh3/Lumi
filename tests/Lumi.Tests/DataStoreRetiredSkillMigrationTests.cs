using Lumi.Models;
using Lumi.Services;
using Xunit;

namespace Lumi.Tests;

public sealed class DataStoreRetiredSkillMigrationTests
{
    [Fact]
    public void RemoveRetiredFeatureManagerSkill_RemovesOnlyBuiltInCopies()
    {
        var customSkill = new LegacySkill
        {
            Name = "Lumi Feature Manager",
            IsBuiltIn = false
        };
        var data = new AppData
        {
            LegacySkills =
            [
                new LegacySkill
                {
                    Name = "Lumi Feature Manager",
                    IsBuiltIn = true
                },
                customSkill,
                new LegacySkill
                {
                    Name = "Document Creator",
                    IsBuiltIn = true
                }
            ]
        };

        Assert.True(DataStore.RemoveRetiredFeatureManagerSkill(data));
        Assert.DoesNotContain(data.LegacySkills, skill =>
            skill.IsBuiltIn
            && skill.Name.Equals("Lumi Feature Manager", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(customSkill, data.LegacySkills);
        Assert.Contains(data.LegacySkills, skill => skill.Name == "Document Creator");
        Assert.False(DataStore.RemoveRetiredFeatureManagerSkill(data));
    }
}
