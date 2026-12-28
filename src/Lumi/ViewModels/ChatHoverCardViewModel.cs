using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;

namespace Lumi.ViewModels;

/// <summary>
/// What the sidebar's hover card says about one chat: its state, the words that matter in that state
/// (the ask, the work, the reply) and what can be done about it from right there.
/// </summary>
public sealed partial class ChatHoverCardViewModel : ObservableObject
{
    private readonly MainViewModel _main;

    public Chat Chat { get; }

    /// <summary>An action took the user to the chat, so the card has done its job.</summary>
    public event Action? Dismissed;

    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string? _contextLine;
    [ObservableProperty] private ChatListState _state;
    [ObservableProperty] private string _stateLabel = "";
    [ObservableProperty] private string? _callout;
    [ObservableProperty] private string? _sectionLabel;
    [ObservableProperty] private string? _sectionTime;
    [ObservableProperty] private string? _bodyText;
    [ObservableProperty] private bool _bodyIsMuted;
    [ObservableProperty] private string? _activityText;
    [ObservableProperty] private string? _primaryLabel;
    [ObservableProperty] private bool _isApprovalAsk;
    [ObservableProperty] private IReadOnlyList<string> _quickAnswers = [];
    [ObservableProperty] private bool _allowsOtherAnswer;
    private string? _questionId;

    internal ChatHoverCardViewModel(MainViewModel main, Chat chat)
    {
        _main = main;
        Chat = chat;
    }

    public bool IsNeedsYouNow => State == ChatListState.NeedsYouNow;
    public bool IsQuestionAsk => IsNeedsYouNow && !IsApprovalAsk;
    public bool IsReplyNeedsInput => State == ChatListState.ReplyNeedsInput;
    public bool IsWorking => State == ChatListState.Working;
    public bool IsUnread => State == ChatListState.Unread;
    public bool IsBackground => State == ChatListState.Background;
    public bool IsPaused => State == ChatListState.Paused;
    public bool IsIdle => State == ChatListState.Idle;
    public bool NeedsYou => State is ChatListState.NeedsYouNow or ChatListState.ReplyNeedsInput;
    public bool IsAccentState => State is ChatListState.Working or ChatListState.Unread;

    public bool HasCallout => !string.IsNullOrWhiteSpace(Callout);
    public bool HasSection => !string.IsNullOrWhiteSpace(BodyText);
    public bool HasSectionLabel => !string.IsNullOrWhiteSpace(SectionLabel);
    public bool HasActivity => !string.IsNullOrWhiteSpace(ActivityText);
    public bool HasContextLine => !string.IsNullOrWhiteSpace(ContextLine);
    public bool HasPrimary => PrimaryLabel is not null;
    public bool HasQuickAnswers => QuickAnswers.Count > 0;

    /// <summary>A question answered from the card is shown whole; any other ask is a glance.</summary>
    public int CalloutMaxLines => HasQuickAnswers ? 0 : 3;

    public bool ShowsPause => State is ChatListState.Working or ChatListState.Background;
    public bool ShowsResume => State == ChatListState.Paused && _main.CanToggleChatPause(Chat);
    public bool ShowsMarkRead => State is ChatListState.Unread or ChatListState.ReplyNeedsInput;
    public bool ShowsMarkUnread => State == ChatListState.Idle;
    public bool ShowsNewWindow => State != ChatListState.ReplyNeedsInput;

    partial void OnStateChanged(ChatListState value)
    {
        foreach (var name in new[]
                 {
                     nameof(IsNeedsYouNow), nameof(IsQuestionAsk), nameof(IsReplyNeedsInput), nameof(IsWorking), nameof(IsUnread),
                     nameof(IsBackground), nameof(IsPaused), nameof(IsIdle), nameof(NeedsYou), nameof(IsAccentState), nameof(ShowsPause),
                     nameof(ShowsResume), nameof(ShowsMarkRead), nameof(ShowsMarkUnread), nameof(ShowsNewWindow)
                 })
            OnPropertyChanged(name);
    }

    partial void OnCalloutChanged(string? value) => OnPropertyChanged(nameof(HasCallout));
    partial void OnBodyTextChanged(string? value) => OnPropertyChanged(nameof(HasSection));
    partial void OnSectionLabelChanged(string? value) => OnPropertyChanged(nameof(HasSectionLabel));
    partial void OnActivityTextChanged(string? value) => OnPropertyChanged(nameof(HasActivity));
    partial void OnContextLineChanged(string? value) => OnPropertyChanged(nameof(HasContextLine));
    partial void OnPrimaryLabelChanged(string? value) => OnPropertyChanged(nameof(HasPrimary));
    partial void OnIsApprovalAskChanged(bool value) => OnPropertyChanged(nameof(IsQuestionAsk));
    partial void OnQuickAnswersChanged(IReadOnlyList<string> value)
    {
        OnPropertyChanged(nameof(HasQuickAnswers));
        OnPropertyChanged(nameof(CalloutMaxLines));
    }

    /// <summary>
    /// Describes the chat as it stands now. <paramref name="reply"/> is its latest finished reply and
    /// <paramref name="prompt"/> the user's latest message, both read from storage by the caller.
    /// </summary>
    internal void Refresh(ChatMessage? reply, bool replyUnavailable, ChatMessage? prompt)
    {
        var chat = Chat;
        Title = string.IsNullOrWhiteSpace(chat.Title) ? Loc.Sidebar_NewChat : chat.Title;
        var project = chat.ProjectId is { } projectId ? _main.GetProjectName(projectId) : null;
        var activityTime = chat.UpdatedAt;

        State = chat.ListState;
        Callout = null;
        ActivityText = null;
        PrimaryLabel = null;
        IsApprovalAsk = false;
        _questionId = null;
        AllowsOtherAnswer = false;
        IReadOnlyList<string> answers = [];
        SectionLabel = Loc.Get("Sidebar_ChatHoverLatestReply");
        SectionTime = reply?.Timestamp is { } replyTime ? LibraryViewModel.FormatRelativeTime(replyTime) : null;
        var excerpt = ManagementText.PlainPreview(reply?.Content, 240);
        BodyText = excerpt.Length > 0
            ? excerpt
            : Loc.Get(reply is not null || replyUnavailable ? "Sidebar_ChatHoverUnavailable" : "Sidebar_ChatHoverNoReply");
        BodyIsMuted = excerpt.Length == 0;

        switch (State)
        {
            case ChatListState.NeedsYouNow:
            {
                var request = _main.AttentionInbox.Requests.FirstOrDefault(entry => entry.Chat.Id == chat.Id);
                var kind = request?.Kind ?? (chat.IsAwaitingApproval ? ChatAttentionKind.Approval : ChatAttentionKind.Question);
                IsApprovalAsk = kind == ChatAttentionKind.Approval;
                StateLabel = Loc.Get(kind switch
                {
                    ChatAttentionKind.Approval => "ChatHover_StateApproval",
                    ChatAttentionKind.Input => "ChatHover_StateInput",
                    _ => "ChatHover_StateQuestion"
                });
                Callout = request is { Ask: { Length: > 0 } ask } ? LaunchpadPlanner.CleanPreview(ask) : null;
                PrimaryLabel = Loc.Get(kind == ChatAttentionKind.Approval ? "ChatHover_Review" : "ChatHover_Answer");
                if (kind == ChatAttentionKind.Question && request is not null)
                    answers = OfferQuickAnswers(chat, request.RequestId);
                if (request is not null)
                    activityTime = request.RequestedAt;
                // A question answered here is the card's whole story; otherwise say what led to it.
                if (answers.Count == 0)
                    ShowWorkingOn(prompt);
                else
                    BodyText = null;
                break;
            }
            case ChatListState.ReplyNeedsInput:
                StateLabel = Loc.Get("ChatHover_StateReplyInput");
                Callout = InteractiveResponseState.FindInputTitle(reply?.Content);
                PrimaryLabel = Loc.Get("ChatHover_Respond");
                break;
            case ChatListState.Working:
                StateLabel = Loc.Get("ChatHover_StateWorking");
                ShowWorkingOn(prompt);
                ActivityText = CurrentActivity(chat);
                break;
            case ChatListState.Paused:
                StateLabel = Loc.Get("Chat_Paused");
                break;
            case ChatListState.Background:
                StateLabel = Loc.Get("ChatHover_StateBackground");
                ActivityText = CurrentActivity(chat);
                break;
            case ChatListState.Unread:
                StateLabel = Loc.Get("ChatHover_StateUnread");
                break;
            default:
                StateLabel = Loc.Get("ChatHover_StateIdle");
                break;
        }

        ContextLine = string.Join(" · ", new[] { project, chat.TagName, LibraryViewModel.FormatRelativeTime(activityTime) }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
        if (!answers.SequenceEqual(QuickAnswers))
            QuickAnswers = answers;
    }

    /// <summary>Most questions offer a handful of choices, so the card offers them too.</summary>
    private const int MaxQuickAnswers = 6;

    /// <summary>
    /// A question answered from the card is shown whole, never shortened: one longer than this, or a
    /// choice longer than <see cref="MaxQuickAnswerLength"/>, is read and answered in its chat.
    /// </summary>
    internal const int MaxQuickQuestionLength = 400;
    internal const int MaxQuickAnswerLength = 120;

    /// <summary>
    /// The choices of a waiting single-choice question, answerable right from the card. A question that
    /// takes several picks, has more than a handful of choices, or is too long to show whole is answered
    /// in its chat.
    /// </summary>
    private IReadOnlyList<string> OfferQuickAnswers(Chat chat, string questionId)
    {
        var message = chat.Messages.LastOrDefault(candidate => candidate.QuestionId == questionId);
        if (message is null || message.QuestionAllowMultiSelect == true || string.IsNullOrWhiteSpace(message.QuestionOptions))
            return [];
        // Code and tables don't survive a glance's plain text, so a question holding them is read in its chat.
        if (message.QuestionText is { } text && (text.Contains("```", StringComparison.Ordinal) || text.Contains("\n|", StringComparison.Ordinal)))
            return [];
        var question = ManagementText.PlainPreview(message.QuestionText, MaxQuickQuestionLength + 1);
        if (question.Length is 0 or > MaxQuickQuestionLength)
            return [];
        List<string>? options;
        try
        {
            options = JsonSerializer.Deserialize(message.QuestionOptions, AppDataJsonContext.Default.ListString);
        }
        catch (JsonException)
        {
            return [];
        }
        options = options?.Select(option => option.Trim()).Where(option => option.Length > 0)
            .Distinct(StringComparer.Ordinal).ToList();
        if (options is not { Count: > 0 and <= MaxQuickAnswers }
            || options.Any(option => option.Length > MaxQuickAnswerLength))
            return [];

        _questionId = questionId;
        Callout = question;
        AllowsOtherAnswer = message.QuestionAllowFreeText ?? true;
        PrimaryLabel = null;
        return options;
    }

    [RelayCommand]
    private void Answer(string? option)
    {
        if (_questionId is not { } questionId || string.IsNullOrEmpty(option))
            return;
        // The chat moves on (its dot and this card follow its new state); a question that stopped
        // waiting meanwhile is answered in its chat instead.
        if (!_main.AnswerPendingQuestion(questionId, option))
        {
            _questionId = null;
            QuickAnswers = [];
            AllowsOtherAnswer = false;
            PrimaryLabel = Loc.Get("ChatHover_Answer");
        }
    }

    private void ShowWorkingOn(ChatMessage? prompt)
    {
        var text = prompt?.Activity is { } activity
            ? ChatStrategies.Activity(activity.Kind)?.Describe(prompt, null) ?? Loc.Status_Thinking
            : ManagementText.PlainPreview(prompt?.Content, 200);
        if (text.Length == 0)
            return;
        SectionLabel = Loc.Get("ChatHover_WorkingOn");
        SectionTime = prompt is not null ? LibraryViewModel.FormatRelativeTime(prompt.Timestamp) : null;
        BodyText = text;
        BodyIsMuted = false;
    }

    /// <summary>The step the assistant is taking right now, as the transcript's live status words it.</summary>
    internal static string? CurrentActivity(Chat chat)
    {
        var messages = chat.Messages;
        for (var index = messages.Count - 1; index >= 0; index--)
        {
            var message = messages[index];
            if (message.Role == "user")
                break;
            if (message is { Role: "tool", ToolStatus: "InProgress", ParentToolCallId: null, ToolName: { Length: > 0 } tool })
                return ToolDisplayHelper.FormatToolStatusName(tool, message.Content, message.ToolSkillName);
        }
        return null;
    }

    [RelayCommand]
    private async Task Open()
    {
        Dismissed?.Invoke();
        await _main.RevealChatAsync(Chat);
    }

    [RelayCommand]
    private void OpenInNewWindow()
    {
        Dismissed?.Invoke();
        _main.OpenChatInNewWindowCommand.Execute(Chat);
    }

    [RelayCommand]
    private void TogglePause() => _main.ToggleChatPauseCommand.Execute(Chat);

    [RelayCommand]
    private void MarkRead() => _main.MarkChatReadCommand.Execute(Chat);

    [RelayCommand]
    private void MarkUnread() => _main.MarkChatUnreadCommand.Execute(Chat);
}
