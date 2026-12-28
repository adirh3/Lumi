using System.Diagnostics;
using System.Text;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.MyLumi;
using Lumi.UI;
using StrataTheme.Controls;

namespace Lumi.ViewModels;

public record ChatBadge(string Letter, int Hue);

public sealed record ChatActivityLine(string Text, string? Author = null, ChatBadge? Face = null, string? IconKey = null)
{
    public string NamedText => Author is null ? Text : $"{Author}: {Text}";
    public string DisplayText => Face is null ? NamedText : Text;
}

/// <summary>How to name the inputs of an inbox turn, including in history and forks without a live session.</summary>
internal sealed record ChatActivityKind(string Id, string LineKey, string IconKey, Func<Geometry> Glyph,
    Func<ChatMessage, ChatRunRow?, string> Describe, string Preamble, Func<DataStore, Chat, ChatMessage, string> NameSender,
    Func<DataStore, Chat, Guid, Guid, Task<List<ChatActivityLine>>> ReadAsync, Func<DataStore, Chat, Guid, bool> IsSender)
{
    public string RowKey => LineKey + "s";

    public static readonly ChatActivityKind ChatUpdates = new("chat_update", "chat-update", TranscriptIcons.Chats,
        static () => StrataIcons.Chats, static (wake, row) => (row?.RunCount ?? 1 + wake.Activity!.AdditionalInputCount) switch
        {
            1 => Loc.Chat_OneUpdate,
            var count => Loc.Get(nameof(Loc.Chat_Updates), count)
        },
        $"[Updates from other chats, not the user. If there's nothing to tell the user, reply with exactly {CompanionText.SilenceMarker}.]\n",
        static (_, _, input) => RemoteChatSender.TitleOf(input.Author) is { } title
            ? $"[From chat \"{title}\" ({input.SenderChatId})]\n" : "",
        ReadChatUpdatesAsync, static (_, _, _) => true);

    public string FormatPrompt(DataStore store, Chat chat, ChatMessage wake, string text)
    {
        var prompt = new StringBuilder(Preamble).Append(NameSender(store, chat, wake)).Append(text);
        foreach (var input in wake.Activity!.AdditionalInputs ?? [])
            prompt.Append("\n\n").Append(NameSender(store, chat, input)).Append(input.Content);
        return prompt.ToString();
    }

    private static async Task<List<ChatActivityLine>> ReadChatUpdatesAsync(DataStore store, Chat chat, Guid first, Guid last)
    {
        var lines = new List<ChatActivityLine>();
        foreach (var wake in await store.ReadActivityAsync(chat, first, last, []).ConfigureAwait(true))
        {
            if (wake.Activity?.Kind != ChatUpdates.Id)
                continue;
            Add(wake);
            foreach (var input in wake.Activity.AdditionalInputs ?? [])
                Add(input);
        }
        return lines;

        void Add(ChatMessage input)
        {
            if (RemoteJobWake.IsJobWake(input.Author, input.Content))
            {
                var wake = RemoteJobWake.Parse(input.Author, input.Content);
                var words = new JobWakeWords(new JobWakeSignal(input.Content, wake.WakeSignal, wake.ExitCode,
                    wake.StartedText, wake.CompletedText, wake.OutputText));
                lines.Add(new(words.Reason, IconKey: TranscriptIcons.Chat));
            }
            else
                lines.Add(new(ManagementText.PlainPreview(input.Content, 400), RemoteChatSender.TitleOf(input.Author),
                    IconKey: TranscriptIcons.Chat));
        }
    }
}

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
            row.EarlierText = lines.Count > MaxLines ? Loc.Get(nameof(Loc.Chat_EarlierUpdates), lines.Count - MaxLines) : null;
            row.Lines = lines.TakeLast(MaxLines).ToList();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Trace.TraceWarning("[Chat] Reading activity {0} failed: {1}", row.Kind.Id, ex);
        }
    }
}
