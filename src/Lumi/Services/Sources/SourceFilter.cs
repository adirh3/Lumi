using System.Text.Json;

namespace Lumi.Services.Sources;

/// <summary>Answers a yes/no question about an item's fields.</summary>
internal delegate Task<bool> DecideAsync(Dictionary<string, JsonElement> fields, string question, CancellationToken ct);

/// <summary>
/// Which items a lookup or a job wants: one comparison, a combination of filters (all, any, not), or a yes/no question
/// about what an item means, which Copilot's decision model answers.
/// </summary>
internal sealed record SourceFilter(string? Field = null, string? Operator = null, JsonElement? Value = null,
    SourceFilter[]? All = null, SourceFilter[]? Any = null, SourceFilter? Not = null, string? Semantic = null)
{
    private IEnumerable<SourceFilter> Parts => All ?? Any ?? (Not is null ? [] : new[] { Not });
    private bool NeedsDecision => Semantic is not null || Parts.Any(part => part.NeedsDecision);

    /// <summary>changedTo only makes sense to a job, which knows what the value was at its last check.</summary>
    internal static string[] Operators(string type, bool watch) =>
    [
        "equals", "notEquals",
        .. type switch
        {
            "string" => ["contains", "startsWith"],
            "number" or "integer" or "datetime" => ["lessThan", "greaterThan"],
            _ => Array.Empty<string>()
        },
        .. watch ? ["changedTo"] : Array.Empty<string>()
    ];

    internal static SourceFilter? Parse(string? json, SourceOperation operation, bool watch = false)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            // Models also say "no filter" with null or {}.
            var filter = JsonSerializer.Deserialize(json, SourceJson.Default.SourceFilter);
            if (filter is null || filter == new SourceFilter()) return null;
            filter.Validate(operation, watch);
            return filter;
        }
        catch (JsonException ex)
        {
            throw new SourceException("Invalid filter: " + ex.Message);
        }
    }

    private void Validate(SourceOperation operation, bool watch)
    {
        var kinds = new object?[] { Field, All, Any, Not, Semantic }.Count(kind => kind is not null);
        SourceException.Require(kinds == 1 && (All ?? Any) is not { Length: 0 },
            "Each filter is one of {field, operator, value}, {all: […]}, {any: […]}, {not: {…}} or {semantic: \"yes/no question\"}");
        foreach (var part in Parts) part.Validate(operation, watch);
        if (Field is null) return;
        var field = operation.Fields.GetValueOrDefault(Field)
            ?? throw new SourceException($"There is no field {Field}. Fields: {string.Join(", ", operation.Fields.Keys)}.");
        var operators = Operators(field.Type, watch);
        SourceException.Require(operators.Contains(Operator), $"{Field} supports {string.Join(", ", operators)}");
        SourceException.Require(Value is { } value && field.Accepts(value), $"Compare {Field} with a {field.Type}");
    }

    /// <summary>Equal filters give equal text, so saving a job again doesn't change what it watches.</summary>
    internal string ToJson() => JsonSerializer.Serialize(this, SourceJson.Readable.SourceFilter);

    /// <summary>The fields whose change the filter waits for.</summary>
    internal IEnumerable<string> AwaitedFields => Operator == "changedTo" ? [Field!] : Parts.SelectMany(part => part.AwaitedFields);

    internal async Task<bool> MatchesAsync(SourceOperation operation, SourceItem item, Func<string, bool> changed,
        DecideAsync decide, CancellationToken ct)
    {
        if (Semantic is not null) return await decide(item.Fields, Semantic, ct).ConfigureAwait(false);
        if (Field is not null) return Compare(operation.Fields[Field].Type, item.Fields.TryGetValue(Field, out var found) ? found : null, changed(Field));
        // Comparisons are free, so they run first and a question is only asked when they leave it open.
        foreach (var part in Parts.OrderBy(part => part.NeedsDecision))
        {
            var matches = await part.MatchesAsync(operation, item, changed, decide, ct).ConfigureAwait(false);
            if (Not is not null) return !matches;
            if (matches == (Any is not null)) return matches;
        }
        return All is not null;
    }

    private bool Compare(string type, JsonElement? found, bool changed)
    {
        if (found is not { } actual) return Operator == "notEquals";
        var wanted = Value!.Value;
        if (type is "number" or "integer" or "datetime")
        {
            var order = Quantity(actual).CompareTo(Quantity(wanted));
            return Operator switch
            {
                "lessThan" => order < 0,
                "greaterThan" => order > 0,
                "notEquals" => order != 0,
                "changedTo" => changed && order == 0,
                _ => order == 0
            };
        }
        string text = actual.ToString(), other = wanted.ToString();
        var equal = text.Equals(other, StringComparison.OrdinalIgnoreCase);
        return Operator switch
        {
            "contains" => text.Contains(other, StringComparison.OrdinalIgnoreCase),
            "startsWith" => text.StartsWith(other, StringComparison.OrdinalIgnoreCase),
            "notEquals" => !equal,
            "changedTo" => changed && equal,
            _ => equal
        };

        decimal Quantity(JsonElement value) => type == "datetime" ? value.GetDateTimeOffset().UtcTicks : value.GetDecimal();
    }
}
