using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Data.Sqlite;

namespace Lumi.Services.Storage;

/// <summary>Loaded documents decode once on demand. Replacing one leaves any in-flight write unchanged.</summary>
internal sealed class ChatDocument(string name, Func<string> indexJson, Func<string> valueJson,
    object? index = null, object? value = null)
{
    public string Name { get; } = name;
    public Func<string> IndexJson { get; } = indexJson;
    public Func<string> ValueJson { get; } = valueJson;
    public volatile bool Changed = value is not null;

    public T Index<T>(JsonTypeInfo<T> type) where T : class => Read(ref index, IndexJson, type);
    public T Value<T>(JsonTypeInfo<T> type, Func<T, T>? restore) where T : class => Read(ref value, ValueJson, type, restore);

    private T Read<T>(ref object? cache, Func<string> json, JsonTypeInfo<T> type, Func<T, T>? restore = null) where T : class
    {
        if (Volatile.Read(ref cache) is T loaded)
            return loaded;
        lock (this)
        {
            if (cache is null)
            {
                var data = JsonSerializer.Deserialize(json(), type) ?? throw new JsonException($"Empty chat state for '{Name}'.");
                Volatile.Write(ref cache, restore is null ? data : restore(data));
            }
            return cache as T ?? throw new JsonException($"Invalid chat state for '{Name}'.");
        }
    }
}

internal sealed partial class ChatStore
{
    internal List<(Guid, ChatDocument)> LoadChatStateIndex() => Read(connection =>
    {
        var index = new List<(Guid, ChatDocument)>();
        using var command = CreateCommand(connection, null, "SELECT chat_id, name, header FROM chat_state;");
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var id = ReadGuid(reader, 0);
            var name = reader.GetString(1);
            var header = reader.GetString(2);
            index.Add((id, new ChatDocument(name, () => header, () => ReadChatState(id, name))));
        }
        return index;
    });

    private string ReadChatState(Guid id, string name) => Read(connection =>
    {
        using var command = CreateCommand(connection, null, "SELECT body FROM chat_state WHERE chat_id = $id AND name = $name;");
        command.Parameters.AddWithValue("$id", id.ToByteArray());
        command.Parameters.AddWithValue("$name", name);
        return command.ExecuteScalar() as string ?? throw new InvalidOperationException($"Missing chat state '{name}' for {id}.");
    });

    private static void WriteState(SqliteConnection connection, SqliteTransaction transaction, Guid id, ChatDocument document)
    {
        using var save = CreateCommand(connection, transaction, """
            INSERT INTO chat_state(chat_id, name, header, body) VALUES ($id, $name, $header, $body)
            ON CONFLICT(chat_id, name) DO UPDATE SET header = excluded.header, body = excluded.body;
            """);
        save.Parameters.AddWithValue("$id", id.ToByteArray());
        save.Parameters.AddWithValue("$name", document.Name);
        save.Parameters.AddWithValue("$header", document.IndexJson());
        save.Parameters.AddWithValue("$body", document.ValueJson());
        save.ExecuteNonQuery();
    }
}
