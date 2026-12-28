namespace Lumi.Remote.Protocol;

/// <summary>Only the temporary conversation travels. The PC supplies the chat itself.</summary>
public sealed record SideQuestion(Guid ChatId, string Question, string? Quote, SideExchange[] History)
{
    public const int MaxJsonBytes = 512 * 1024;
    public const int HistoryLimit = 4;
    public const int QuoteLimit = 4_000;
    public const int QuestionPreview = 2_000;
    public const int AnswerPreview = 4_000;

    public const string Delta = "delta";
    public const string Answer = "answer";
    public const string Error = "error";
    public const string Blocked = "blocked";

    public bool IsValid() =>
        ChatId != Guid.Empty && !string.IsNullOrWhiteSpace(Question) && Quote is not { Length: > QuoteLimit }
        && History is { Length: <= HistoryLimit }
        && History.All(turn => turn is { Question.Length: > 0 and <= QuestionPreview,
            Answer.Length: > 0 and <= AnswerPreview, Quote: not { Length: > QuoteLimit } });
}

public sealed record SideExchange(string Question, string? Quote, string Answer);
