using System.Reflection;
using System.Text.Json;
using Xunit;
using Xunit.Abstractions;

namespace Lumi.Tests.UiWork;

internal sealed record UiWorkSample(string Scenario, Dictionary<string, int> Counts, object? Details = null)
{
    // Changing the build flag need not recompile an already-built dependency. Check the loaded assemblies.
    public static void RequireSourceInfo(Assembly app)
    {
        foreach (var assembly in new[] { app, typeof(UI.UIText).Assembly, typeof(StrataTheme.Controls.StrataMarkdown).Assembly })
        {
            if (!assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Any(a =>
                    a.Key == "AvaloniaXamlCreateSourceInfo" && bool.TryParse(a.Value, out var enabled) && enabled))
                throw new InvalidOperationException($"{assembly.GetName().Name} lacks XAML locations. " +
                    "Build all dependencies with AvaloniaXamlCreateSourceInfo=true in a separate artifacts directory.");
        }
    }

    public static void Verify(ITestOutputHelper output, params UiWorkSample[] samples)
    {
        using var stream = typeof(UiWorkSample).Assembly.GetManifestResourceStream("UiWork.budgets.json")
            ?? throw new InvalidOperationException("The UI work budgets were not embedded in the test host.");
        var budgets = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, int?>>>(stream,
            new JsonSerializerOptions { AllowDuplicateProperties = false })
            ?? throw new InvalidOperationException("Missing UI work budgets.");

        // Report the whole interaction even when its first step is over budget.
        var failures = new List<string>();
        foreach (var sample in samples)
        {
            output.WriteLine("UIWORK " + JsonSerializer.Serialize(sample));
            var limits = budgets[sample.Scenario];
            Assert.NotEmpty(limits);
            Assert.Equal(limits.Keys.Order(StringComparer.Ordinal), sample.Counts.Keys.Order(StringComparer.Ordinal));
            foreach (var (name, value) in sample.Counts)
            {
                Assert.True(value >= 0, $"Invalid {sample.Scenario}.{name}: {value}.");
                if (limits[name] is int limit && value > limit)
                    failures.Add($"{sample.Scenario}.{name}: {value} (limit {limit})");
            }
        }
        Assert.True(failures.Count == 0, "UI work budget exceeded: " + string.Join("; ", failures));
    }
}
