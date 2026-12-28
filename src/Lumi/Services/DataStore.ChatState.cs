using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Lumi.Models;
using Lumi.Services.Storage;

namespace Lumi.Services;

/// <summary>A chat-owned document. Only its small index is read at startup. The owner supplies both codecs.</summary>
internal sealed class ChatStateKey<TIndex, TValue>(string name, JsonTypeInfo<TIndex> indexType, JsonTypeInfo<TValue> valueType,
    Func<DataStore, Chat, TIndex, TValue, TValue>? restore = null)
    where TIndex : class where TValue : class
{
    public TIndex? Index(DataStore store, Guid id) => store.ChatState(id, name)?.Index(indexType);
    public TValue? Read(DataStore store, Chat owner)
    {
        if (store.ChatState(owner.Id, name) is not { } document)
            return null;
        return document.Value(valueType, restore is null ? null : value => restore(store, owner, document.Index(indexType), value));
    }

    // As with chat messages, the writer receives a snapshot, never a live object being edited.
    public void Set(DataStore store, Chat owner, TIndex index, TValue value) =>
        store.SetChatState(owner.Id, new ChatDocument(name, () => JsonSerializer.Serialize(index, indexType),
            () => JsonSerializer.Serialize(value, valueType), index, value));
}

public partial class DataStore
{
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<string, ChatDocument>> _chatDocuments = new();

    private void LoadChatState()
    {
        foreach (var (id, document) in _chatStore!.LoadChatStateIndex())
            _chatDocuments.GetOrAdd(id, static _ => new(StringComparer.Ordinal)).TryAdd(document.Name, document);
    }

    internal ChatDocument? ChatState(Guid id, string name) =>
        _chatDocuments.TryGetValue(id, out var documents) ? documents.GetValueOrDefault(name) : null;

    internal void SetChatState(Guid id, ChatDocument document) =>
        _chatDocuments.GetOrAdd(id, static _ => new(StringComparer.Ordinal))[document.Name] = document;

    private ChatDocument[]? ChangedState(Guid id) =>
        _data.Settings.AutoSaveChats && _chatDocuments.TryGetValue(id, out var documents)
            ? documents.Values.Where(static document => document.Changed).ToArray() : null;
}
