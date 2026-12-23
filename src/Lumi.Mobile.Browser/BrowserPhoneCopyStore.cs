using System.Runtime.InteropServices.JavaScript;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lumi.Mobile.Services;

namespace Lumi.Mobile.Browser;

/// <summary>The web app's storage for the phone's copy: IndexedDB, through <c>phoneCopyStore.js</c>.</summary>
internal sealed partial class BrowserPhoneCopyStore : IPhoneCopyStore
{
    internal const string Module = "./phoneCopyStore.js";

    public async Task<IReadOnlyList<PhoneCopyEntry>> OpenAsync(string scope) =>
        JsonSerializer.Deserialize(await Open(scope), PhoneCopyStoreJsonContext.Default.PhoneCopyEntryArray) ?? [];

    public async Task<PhoneCopyContent?> ReadAsync(string scope, string name)
    {
        using var entry = await Read(scope, name);
        return entry.GetPropertyAsByteArray("bytes") is { } bytes
            ? new PhoneCopyContent(entry.GetPropertyAsString("tag") ?? "", bytes)
            : null;
    }

    public async Task WriteAsync(string scope, string name, string tag, byte[] content)
    {
        // Refused once another tab ended the pairing or stopped keeping chats.
        if (!await Write(scope, name, tag, content))
            throw new InvalidOperationException("The phone's copy is no longer kept in this browser.");
    }

    public Task DeleteAsync(string scope, IReadOnlyCollection<string> names) => Delete(scope, [.. names]);

    // The web app of each PC has storage of its own, so it never keeps more than one.
    public Task KeepOnlyAsync(IReadOnlyCollection<string> scopes) => KeepOnly(scopes.SingleOrDefault() ?? "");

    [JSImport("openPhoneCopy", Module)]
    [return: JSMarshalAs<JSType.Promise<JSType.String>>]
    private static partial Task<string> Open(string scope);

    [JSImport("readPhoneCopy", Module)]
    [return: JSMarshalAs<JSType.Promise<JSType.Object>>]
    private static partial Task<JSObject> Read(string scope, string name);

    [JSImport("writePhoneCopy", Module)]
    [return: JSMarshalAs<JSType.Promise<JSType.Boolean>>]
    private static partial Task<bool> Write(string scope, string name, string tag, byte[] bytes);

    [JSImport("deletePhoneCopy", Module)]
    private static partial Task Delete(string scope, string[] names);

    [JSImport("keepOnlyPhoneCopy", Module)]
    private static partial Task KeepOnly(string scope);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PhoneCopyEntry[]))]
internal sealed partial class PhoneCopyStoreJsonContext : JsonSerializerContext;
