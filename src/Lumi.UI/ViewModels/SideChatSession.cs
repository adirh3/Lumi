using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Remote.Protocol;
using Lumi.UI;

namespace Lumi.ViewModels;

public sealed class SideQuestionBlockedException : Exception;

/// <summary>A window's temporary conversation. Only the open card owns its draft and exchanges.</summary>
public partial class SideChatSession(
    Guid chatId, bool sendWithEnter, bool areAnimationsEnabled,
    Func<SideQuestion, Action<string>, CancellationToken, Task<string>> ask) : ObservableObject
{
    private bool _closing;

    public ObservableCollection<SideChatTurn> Turns { get; } = [];
    public bool IsTouch { get; init; }
    public bool SendWithEnter => sendWithEnter;
    public bool AreAnimationsEnabled => areAnimationsEnabled;

    [ObservableProperty] private bool _isMinimized;
    [ObservableProperty] private string _draft = "";
    [ObservableProperty] private string? _error;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Placeholder))]
    private string? _selection;

    public string Placeholder => Selection is not null ? UIText.Lookup("Chat_ReplyPlaceholder")
        : Turns.Count == 0 ? UIText.Lookup("Chat_AskPlaceholder") : UIText.Lookup("Chat_AskFollowUp");

    internal void Quote(string? text)
    {
        var quote = QuotePreview.Normalize(text, SideQuestion.QuoteLimit);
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

        var history = Turns.Where(t => !t.IsStreaming && t.Answer is not null).TakeLast(SideQuestion.HistoryLimit)
            .Select(t => new SideExchange(QuotePreview.Truncate(t.Question, SideQuestion.QuestionPreview),
                t.Quote, QuotePreview.Truncate(t.Answer!, SideQuestion.AnswerPreview))).ToArray();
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
            var prompt = new SideQuestion(chatId, turn.Question, turn.Quote, history);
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
                Error = UIText.Lookup("EasyConnect_Timeout");
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("[SideChat] Could not answer a question: {0}", ex.Message);
            Error = ex is SideQuestionBlockedException ? UIText.Lookup("AiFeatures_Blocked") : UIText.Lookup("Chat_AskError");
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
}

public sealed partial class SideChatTurn(string question, string? quote) : ObservableObject
{
    public string Question { get; } = question;
    public string? Quote { get; } = quote;
    [ObservableProperty] private string? _answer;
    [ObservableProperty] private bool _isStreaming = true;
}
