using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.Services.MyLumi;

namespace Lumi.ViewModels;

public partial class ChatViewModel
{
    internal SideChatViewModel CreateSideChat(Chat chat) =>
        new(chat, _dataStore, GetStreamingAssistantMessage, CopilotIntegration.AnswerSideQuestionAsync);
}

/// <summary>A window's temporary conversation. Only the open card owns its draft and exchanges.</summary>
internal sealed partial class SideChatViewModel(
    Chat chat, DataStore store, Func<Guid, ChatMessage?> getStreamingReply,
    Func<string, Action<string>, CancellationToken, Task<string>> ask) : ObservableObject
{
    private bool _closing;

    public ObservableCollection<SideChatTurn> Turns { get; } = [];
    public bool SendWithEnter => store.Data.Settings.SendWithEnter;
    public bool AreAnimationsEnabled => store.Data.Settings.ShowAnimations;

    [ObservableProperty] private bool _isMinimized;
    [ObservableProperty] private string _draft = "";
    [ObservableProperty] private string? _error;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Placeholder))]
    private string? _selection;

    public string Placeholder => Selection is not null ? Loc.Chat_ReplyPlaceholder
        : Turns.Count == 0 ? Loc.Chat_AskPlaceholder : Loc.Chat_AskFollowUp;

    internal void Quote(string? text)
    {
        var quote = MessageReplyFormatter.NormalizeQuote(text, MessageReplyFormatter.MaxSelectionQuoteLength);
        Selection = quote.Length == 0 ? null : quote;
    }

    [RelayCommand]
    private void ClearSelection() => Selection = null;

    // Stop immediately, but unlike Stop don't move the question back into the input as the card fades.
    internal void BeginClose()
    {
        _closing = true;
        SendCommand.Cancel();
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task SendAsync(CancellationToken cancellationToken)
    {
        if (_closing || SendCommand.IsRunning || string.IsNullOrWhiteSpace(Draft))
            return;

        var turn = new SideChatTurn(Draft.Trim(), Selection);
        Turns.Add(turn);
        Draft = "";
        Selection = null;
        Error = null;
        OnPropertyChanged(nameof(Placeholder));

        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        request.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            // Capture before the storage read: the reply can finish while we await it, or a queued
            // send may already have put that same unfinished message in the transcript.
            var streaming = getStreamingReply(chat.Id);
            var recent = await store.ReadRecentChatMessagesAsync(chat, 40, conversationOnly: !chat.IsCompanion,
                cancellationToken: request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (streaming is not null && recent.All(message => message.Id != streaming.Id))
                recent = [.. recent, streaming];
            var prompt = BuildQuestion(recent);
            StreamingTextAccumulator? stream = null;
            using (stream = new(1024, TimeSpan.FromMilliseconds(50), () => turn.Answer = stream?.SnapshotOrNull()))
            {
                var answer = await ask(prompt, stream.Append, request.Token).WaitAsync(request.Token);
                request.Token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(answer))
                    throw new InvalidOperationException("The side question returned no answer.");
                turn.Answer = answer.Trim();
                turn.IsStreaming = false;
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            if (!cancellationToken.IsCancellationRequested)
                Error = Loc.EasyConnect_Timeout;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("[SideChat] Could not answer a question: {0}", ex.Message);
            Error = ex is ByokOnlyRequestBlockedException ? Loc.AiFeatures_Blocked : Loc.Chat_AskError;
        }
        finally
        {
            if (turn.IsStreaming && !_closing)
            {
                Turns.Remove(turn);
                Draft = turn.Question;
                Selection ??= turn.Quote;
                OnPropertyChanged(nameof(Placeholder));
            }
        }
    }

    private string BuildQuestion(IReadOnlyList<ChatMessage> recent)
    {
        var prompt = new StringBuilder("Recent chat:\n");
        // Keep the most recent visible words, not tool arguments, reasoning or the main composer's queued work.
        var lines = new Stack<string>();
        var remaining = 32_000;
        for (var i = recent.Count - 1; i >= 0 && remaining > 0; i--)
        {
            var message = recent[i];
            if (message.ParentToolCallId is not null || message.IsPendingPausedSend
                || message.SteerDelivery is MessageSteerState.Queued or MessageSteerState.Failed)
                continue;

            var text = chat.IsCompanion ? CompanionText.ShownText(message)
                : message.Role is "user" or "assistant" ? MessageCommentFormatter.TextWithComments(message) : null;
            if (string.IsNullOrWhiteSpace(text))
                continue;

            var line = QuotePreview.Truncate(MessageReplyFormatter.DescribeForTranscript(message.ReplyTo) + text,
                Math.Min(remaining, 8_000));
            lines.Push((message.Role == "user" ? "User: " : "Lumi: ") + line);
            remaining -= line.Length;
        }
        foreach (var line in lines)
            prompt.AppendLine(line);

        prompt.AppendLine("\nSide conversation:");
        foreach (var turn in Turns.TakeLast(5))
        {
            if (turn.Quote is not null)
                prompt.Append("Selected text: ").AppendLine(turn.Quote);
            if (turn.Answer is not { } answer)
                prompt.Append("Latest question: ").AppendLine(turn.Question);
            else
            {
                prompt.Append("Question: ").AppendLine(QuotePreview.Truncate(turn.Question, 2_000));
                prompt.Append("Answer: ").AppendLine(QuotePreview.Truncate(answer, 4_000));
            }
        }
        return prompt.ToString();
    }
}

internal sealed partial class SideChatTurn(string question, string? quote) : ObservableObject
{
    public string Question { get; } = question;
    public string? Quote { get; } = quote;
    [ObservableProperty] private string? _answer;
    [ObservableProperty] private bool _isStreaming = true;
}
