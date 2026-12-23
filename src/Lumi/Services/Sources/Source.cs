using System.Diagnostics.CodeAnalysis;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Lumi.Services.Sources;

/// <summary>
/// A reusable integration with a website: a manifest that describes its operations and the JavaScript that implements
/// them. Lumi runs the operations and checks what they return; only the script knows how the website works.
/// </summary>
public sealed record Source(SourceManifest Manifest, string Script)
{
    private const string Assets = "Lumi.Assets.Sources.";

    /// <summary>The sources that come with Lumi: a manifest and a script of the same name each, in Assets/Sources.</summary>
    internal static readonly Source[] BuiltIn = [.. typeof(Source).Assembly.GetManifestResourceNames()
        .Where(name => name.StartsWith(Assets, StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.Ordinal))
        .Select(name => name[Assets.Length..^".json".Length])
        .Select(id => Parse(Asset(id + ".json"), Asset(id + ".js"))).OrderBy(source => source.Name, StringComparer.Ordinal)];

    [JsonIgnore] public string Id => Manifest.Id;
    [JsonIgnore] public string Name => Manifest.Name;
    [JsonIgnore] public string Host => StartPage().IdnHost;
    /// <summary>The site as a page reports it in <c>location.origin</c>.</summary>
    internal string Origin => $"{StartPage().Scheme}://{Host}{(StartPage().IsDefaultPort ? "" : ":" + StartPage().Port)}";
    internal IEnumerable<KeyValuePair<string, SourceOperation>> Watchable => Manifest.Operations.Where(o => o.Value.Watch is not null);
    internal bool IsBuiltIn => BuiltIn.Contains(this);
    /// <summary>The script of a private site exports account(), which says who is signed in.</summary>
    internal bool HasAccounts { get; } = Regex.IsMatch(Script, @"\bexport\s+((async\s+)?function|const|let|var)\s+account\b|\bexport\s*\{[^}]*\baccount\b");

    internal SourceOperation Operation(string name) => Manifest.Operations.GetValueOrDefault(name)
        ?? throw new SourceException($"{Id} has no operation {name}. It has {string.Join(", ", Manifest.Operations.Keys)}.");

    /// <summary>The page an account starts on. Sites such as Gmail number the signed-in accounts in the address.</summary>
    internal Uri StartPage(string? accountPath = null) => new(new Uri(Manifest.Origin), accountPath ?? Manifest.Path);

    /// <summary>The page a call starts on: its operation's own, with the inputs filled in, or else the account's.</summary>
    internal Uri PageOf(SourceConnection connection, SourceCall call)
    {
        var start = StartPage(connection.Path);
        if (Operation(call.Operation).Path is not { } path) return start;
        var args = JsonNode.Parse(call.Args ?? "{}")!;
        return new(start, SourceOperation.Placeholder().Replace(path, input => Uri.EscapeDataString(args[input.Groups[1].Value]?.ToString() ?? "")));
    }

    /// <summary>The part of an address that says which of the signed-in accounts it belongs to.</summary>
    internal string? AccountPathOf(string path) => Manifest.AccountPath is { } prefix
        && Regex.Match(path.TrimEnd('/') + "/", "^" + Regex.Escape(prefix) + @"\d+/") is { Success: true } match ? match.Value : null;

    internal static Source Parse(string manifest, string script)
    {
        try
        {
            var parsed = JsonSerializer.Deserialize(manifest, SourceJson.Default.SourceManifest)
                ?? throw new SourceException("The manifest must be a JSON object.");
            parsed.Validate(script);
            return new(parsed, script);
        }
        catch (JsonException ex)
        {
            throw new SourceException($"Invalid manifest: {ex.Message.TrimEnd('.')}. It is {{version, id, name, origin, path?, accountPath?, icon?, restricted?, operations}}, "
                + "and each operation is {type, description, path?, input?, output: {type, fields?}, watch?}");
        }
    }

    internal static string Asset(string file)
    {
        using var stream = typeof(Source).Assembly.GetManifestResourceStream(Assets + file)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

/// <summary>
/// What a source is called, where it lives and what it can do. AccountPath starts the addresses of a site that numbers its
/// signed-in accounts, such as /mail/u/. Icon is one of Lumi's line icons. Restricted says that the site's terms don't allow
/// automation, which can cost the user the account and is theirs to accept before connecting.
/// </summary>
public sealed record SourceManifest(int Version, string Id, string Name, string Origin,
    Dictionary<string, SourceOperation> Operations, string Path = "/", string? AccountPath = null, string? Icon = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Restricted = false)
{
    internal void Validate(string script)
    {
        SourceException.Require(Version == 1, "version must be 1");
        SourceException.Require(Regex.IsMatch(Id, @"^[a-z][a-z0-9_-]{0,47}\z"), "id must be a short lowercase name such as my-site");
        SourceException.Require(!string.IsNullOrWhiteSpace(Name) && Name.Length <= 64, "name must be a short display name");
        SourceException.Require(BrowserScriptProbe.TryGetUrl(Origin, out var site) && site.PathAndQuery == "/" && site.Fragment.Length == 0,
            "origin must be only the site, such as https://example.com. Put the starting page in path");
        SourceException.Require(Path.StartsWith('/') && !Path.StartsWith("//", StringComparison.Ordinal), "path must start with a single /");
        SourceException.Require(Operations.Count > 0, "declare at least one operation");
        foreach (var (name, operation) in Operations)
        {
            operation.Validate(name, script);
            SourceException.Require(operation.Path is null || Uri.TryCreate(site, operation.Path, out var page) && page.Authority == site.Authority,
                $"{name}: path must be a page of the same site");
        }
    }
}

/// <summary>A value an operation takes or returns.</summary>
public sealed record SourceField(string Type, string? Description = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Required = false)
{
    internal static bool IsType(string type) => type is "string" or "number" or "integer" or "boolean" or "datetime";

    internal bool Accepts(JsonElement value) => Type switch
    {
        "string" => value.ValueKind == JsonValueKind.String,
        "number" => value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out _),
        "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        _ => value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out _)
    };

    /// <summary>Reads a value the user typed.</summary>
    internal JsonElement Parse(string text)
    {
        text = text.Trim();
        try
        {
            var value = Type is "string" or "datetime" ? JsonSerializer.SerializeToElement(text, SourceJson.Default.String)
                : JsonElement.Parse(text.ToLowerInvariant());
            if (Accepts(value)) return value;
        }
        catch (JsonException)
        {
            // Not even JSON, so not a number or a boolean.
        }
        throw new SourceException($"\"{text}\" is not a {Type}.");
    }
}

public sealed record SourceOutput(string Type, Dictionary<string, SourceField>? Fields = null);

/// <summary>
/// A function of the script, described for the agents and jobs that call it. Watch makes it a list jobs can follow, and
/// says which of its changes they hear about: created, updated or both. Path is the page it starts on when that isn't the
/// source's, with inputs as {name}.
/// </summary>
public sealed partial record SourceOperation(string Type, string Description, SourceOutput Output,
    Dictionary<string, SourceField>? Input = null, string[]? Watch = null, string? Path = null)
{
    [GeneratedRegex(@"\{(\w+)\}")]
    internal static partial Regex Placeholder();

    /// <summary>What a job can wait for: one kind of change, or any when the list reports both.</summary>
    internal string[] Events => Watch is [_] ? Watch : ["any", .. Watch ?? []];
    internal bool IsAction => Type == "action";
    internal bool IsCollection => Output.Type == "collection";
    internal Dictionary<string, SourceField> Fields => Output.Fields ?? [];

    internal void Validate(string name, string script)
    {
        void Require(bool valid, string rule) => SourceException.Require(valid, $"{name}: {rule}");
        Require(name != "account", "account is the function that says who is signed in. Choose another name");
        Require(Regex.IsMatch(name, @"^[A-Za-z_$][\w$]*\z")
            && Regex.IsMatch(script, $@"\b(function\s+{Regex.Escape(name)}\s*\(|(const|let|var)\s+{Regex.Escape(name)}\s*=)"),
            "the script must export a function of the same name");
        Require(Type is "query" or "action", "type must be query or action");
        Require(!string.IsNullOrWhiteSpace(Description), "describe what it does");
        Require((Input ?? []).Values.Concat(Fields.Values).All(field => SourceField.IsType(field.Type)),
            "inputs and fields are string, number, integer, boolean or datetime");
        Require(IsCollection || Output.Type == "object" ? Fields.Count > 0 : SourceField.IsType(Output.Type) && Fields.Count == 0,
            "output must be a collection or object with fields, or a single value type");
        Require(!IsAction || !IsCollection, "an action returns an object or a single value");
        Require(Placeholder().Matches(Path ?? "").All(input => Input?.ContainsKey(input.Groups[1].Value) == true), "path can only fill in its own inputs");
        Require(Watch is null || IsCollection && Watch.Length > 0 && Watch.All(change => change is "created" or "updated"),
            "watch needs a collection and lists created, updated or both");
    }

    /// <summary>Checks inputs against the manifest. Equal inputs give equal text, so saving a job again doesn't change what it watches.</summary>
    internal string? Bind(IReadOnlyDictionary<string, JsonElement>? args)
    {
        if (args?.Keys.FirstOrDefault(name => Input?.ContainsKey(name) != true) is { } unknown)
            throw new SourceException($"There is no input {unknown}. Inputs: {string.Join(", ", Input?.Keys.AsEnumerable() ?? ["none"])}.");
        var bound = new JsonObject();
        foreach (var (name, field) in Input ?? [])
        {
            if (args?.TryGetValue(name, out var value) == true && value.ValueKind != JsonValueKind.Null)
            {
                // Models like to give several, such as guests, as a list.
                if (field.Type == "string" && value.ValueKind == JsonValueKind.Array)
                    value = JsonSerializer.SerializeToElement(string.Join(", ", value.EnumerateArray()), SourceJson.Default.String);
                SourceException.Require(field.Accepts(value), $"{name} must be a {field.Type}");
                bound[name] = JsonNode.Parse(value.GetRawText());
            }
            else
                SourceException.Require(!field.Required, $"{name} is required ({field.Type})");
        }
        return bound.Count == 0 ? null : bound.ToJsonString();
    }

    /// <summary>Reads what a query or action returned, holding it to the declared output.</summary>
    internal JsonElement ReadValue(JsonElement result)
    {
        if (Output.Type == "object")
            return JsonSerializer.SerializeToElement(ReadFields(result, "the result"), SourceJson.Readable.DictionaryStringJsonElement);
        SourceException.Require(new SourceField(Output.Type).Accepts(result), $"Expected a {Output.Type} result");
        return result;
    }

    internal SourcePage ReadPage(JsonElement result)
    {
        SourceException.Require(result.ValueKind == JsonValueKind.Object && result.TryGetProperty("items", out var list)
            && list.ValueKind == JsonValueKind.Array, "Return {items: [{key, fields, revision?, url?}], complete, nextCursor?}");
        var items = result.GetProperty("items").EnumerateArray().Select(ReadItem).ToArray();
        if (items.GroupBy(item => item.Key).FirstOrDefault(same => same.Count() > 1) is { } repeated)
            throw new SourceException($"Two items have the key {repeated.Key}. Use an id that is unique in the list.");
        var cursor = Token("nextCursor");
        return new(items, cursor is null && result.TryGetProperty("complete", out var complete) && complete.ValueKind == JsonValueKind.True,
            cursor, Token("nextCheckpoint"), result.TryGetProperty("total", out var total) && total.ValueKind == JsonValueKind.Number ? total.GetInt32() : null);

        string? Token(string name) => result.TryGetProperty(name, out var token) && token.ValueKind != JsonValueKind.Null ? token.GetRawText() : null;
    }

    private SourceItem ReadItem(JsonElement item)
    {
        string? Text(string name) => item.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Number
            ? value.ToString() : null;
        var key = item.ValueKind == JsonValueKind.Object ? Text("key") : null;
        SourceException.Require(!string.IsNullOrWhiteSpace(key), "Every item needs a key: an id that stays with it");
        SourceException.Require(item.TryGetProperty("fields", out var fields), $"Item {key} has no fields");
        return new(key!, ReadFields(fields, "item " + key), Text("url"), Text("revision"));
    }

    // A declared field can be missing or null: the site may not have the value. Anything undeclared is left out.
    private Dictionary<string, JsonElement> ReadFields(JsonElement value, string owner)
    {
        SourceException.Require(value.ValueKind == JsonValueKind.Object, $"The fields of {owner} must be an object");
        var fields = new Dictionary<string, JsonElement>();
        foreach (var (name, field) in Fields)
        {
            if (!value.TryGetProperty(name, out var found) || found.ValueKind == JsonValueKind.Null) continue;
            SourceException.Require(field.Accepts(found), $"{name} of {owner} must be a {field.Type}");
            fields[name] = found;
        }
        return fields;
    }
}

/// <summary>One record of a collection. The key identifies it for as long as it exists; the revision tells its versions apart.</summary>
internal sealed record SourceItem(string Key, Dictionary<string, JsonElement> Fields, string? Url = null, string? Revision = null);

/// <summary>One page of a list. Total is how many items the whole list has, when the site says so.</summary>
internal sealed record SourcePage(SourceItem[] Items, bool Complete, string? Cursor = null, string? Checkpoint = null, int? Total = null);

/// <summary>An operation could not run. The message is written for whoever called or wrote it.</summary>
internal sealed class SourceException(string message, bool needsSignIn = false) : Exception(message)
{
    public bool NeedsSignIn => needsSignIn;

    internal static SourceException SignIn(string source) => new($"{source} needs the user to sign in.", needsSignIn: true);

    internal static void Require([DoesNotReturnIf(false)] bool valid, string rule)
    {
        if (!valid) throw new SourceException(rule + ".");
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(SourceManifest))]
[JsonSerializable(typeof(SourceFilter))]
[JsonSerializable(typeof(SourceItem))]
[JsonSerializable(typeof(SourceMatch))]
[JsonSerializable(typeof(SourceSubscription[]))]
[JsonSerializable(typeof(SourceProgress))]
[JsonSerializable(typeof(SourcePosition))]
[JsonSerializable(typeof(SourceBrowser.Request))]
[JsonSerializable(typeof(SourceBrowser.Reply))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
internal sealed partial class SourceJson : JsonSerializerContext
{
    /// <summary>For text that models and people read: Hebrew, quotes and symbols stay as they are.</summary>
    internal static SourceJson Readable => field ??= new(new(Default.Options) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
}
