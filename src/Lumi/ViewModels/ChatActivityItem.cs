using System.Diagnostics;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Lumi.Models;
using Lumi.Services;

namespace Lumi.ViewModels;

public record ChatBadge(string Letter, int Hue);

public sealed record ChatActivityLine(string Text, string? Author = null, ChatBadge? Face = null, string? IconKey = null)
{
    public string NamedText => Author is null ? Text : $"{Author}: {Text}";
    public string DisplayText => Face is null ? NamedText : Text;
}

/// <summary>Activity descriptions are registered independently of a live session, so history and forks can display them.</summary>
internal sealed record ChatActivityKind(string Id, string RowKey, string LineKey, string IconKey,
    Func<Geometry> Glyph, Func<ChatMessage, ChatRunRow?, string> Describe, Func<int, string> Earlier,
    Func<DataStore, Chat, ChatMessage, string, string> FormatPrompt,
    Func<DataStore, Chat, Guid, Guid, Task<List<ChatActivityLine>>> ReadAsync);

public sealed partial class ChatActivityItem : TranscriptItem
{
    private readonly ChatActivityReader? _reader;
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private IReadOnlyList<ChatActivityLine> _lines = [];
    [ObservableProperty] private string? _earlierText;

    internal ChatActivityItem(ChatMessage wake, ChatRunRow row, ChatActivityKind kind, ChatActivityReader? reader)
        : base($"message:{kind.RowKey}:{wake.Id}")
    {
        Kind = kind;
        FirstWakeId = row.FirstWakeId;
        LastWakeId = wake.Id;
        IsReading = row.IsPending;
        Label = kind.Describe(wake, row);
        _reader = reader;
        IsExpanded = reader?.IsOpen(this) == true;
    }

    internal ChatActivityKind Kind { get; }
    internal Guid FirstWakeId { get; }
    internal Guid LastWakeId { get; }
    public Geometry Glyph => Kind.Glyph();
    public string Label { get; }
    public bool IsReading { get; }

    partial void OnIsExpandedChanged(bool value) => _ = _reader?.ShowAsync(this, value);
}

/// <summary>A row can move to a later wake as inputs arrive. Keep expansion by the first wake across layout rebuilds.</summary>
internal sealed class ChatActivityReader(DataStore store, ChatViewModel owner)
{
    private const int MaxLines = 40;
    private readonly HashSet<Guid> _open = [];

    public bool IsOpen(ChatActivityItem row) => _open.Contains(row.FirstWakeId);

    public async Task ShowAsync(ChatActivityItem row, bool open)
    {
        if (!open)
        {
            _open.Remove(row.FirstWakeId);
            return;
        }
        _open.Add(row.FirstWakeId);
        if (owner.CurrentChat is not { } chat)
            return;
        try
        {
            var lines = await row.Kind.ReadAsync(store, chat, row.FirstWakeId, row.LastWakeId).ConfigureAwait(true);
            row.EarlierText = lines.Count > MaxLines ? row.Kind.Earlier(lines.Count - MaxLines) : null;
            row.Lines = lines.TakeLast(MaxLines).ToList();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceWarning("[Chat] Reading activity {0} failed: {1}", row.Kind.Id, ex);
        }
    }
}
