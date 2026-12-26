using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Remote.Protocol;
using Lumi.UI;
using StrataTheme.Controls;
using static Lumi.Remote.Protocol.RemoteProtocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>
/// What Lumi wants to do on the PC and may not without the user: the PC's own card, in the conversation where the work
/// waits. The PC says what it offers and how it went; this asks it to.
/// </summary>
public sealed partial class ApprovalItemViewModel : TranscriptItemViewModel, IApprovalCard, IApprovalRequest
{
    private readonly MobileChatViewModel _owner;
    private RemoteApproval _approval;
    private string? _details;
    private string? _detailsNotice;

    internal ApprovalItemViewModel(MobileChatViewModel owner, Guid chatId, RemoteApproval approval)
        : base($"approval:{approval.Id}", "approval")
    {
        _owner = owner;
        ChatId = chatId;
        _approval = approval;
    }

    internal Guid ChatId { get; }
    internal string ApprovalId => _approval.Id;

    /// <summary>The row it stands after. Answered, it stays there for as long as that row does, as work that ends folds both.</summary>
    internal string? Follows { get; set; }

    IApprovalRequest IApprovalCard.Request => this;

    public bool IsPending => _approval.State == RemoteApprovalState.Waiting;
    public string Title => _approval.Title;
    public string? IconKey => _approval.IconKey;
    public string StatusText => _approval.StatusText ?? "";
    public string? Intention => Strings.LocalizeMobileTruncation(_approval.Intention);
    public string? Subject => _approval.Subject;
    public bool IsCommand => _approval.IsCommand;
    public string? ReviewerReason => Strings.LocalizeMobileTruncation(_approval.ReviewerReason);
    public string? CardWarning => Strings.LocalizeMobileTruncation(_approval.Warning);
    public bool IsEscalation => _approval.IsEscalation;

    public string AllowLabel => _approval.AllowLabel ?? "";
    public bool ShowAllowOnce => Offers(ApprovalAnswers.Allow);
    public bool ShowAllowForChat => Offers(ApprovalAnswers.AllowForChat);
    public bool ShowAllowForProject => Offers(ApprovalAnswers.AllowForProject);
    public string AllowForProjectShortLabel => _approval.AllowForProjectLabel ?? "";
    public bool IsSandboxGrant => _approval.IsSandboxGrant;
    public bool CanTurnOffSandbox => Offers(ApprovalAnswers.TurnOffSandbox);
    public string? RememberHint => _approval.RememberHint;
    public bool HasRememberHint => RememberHint is not null;
    internal bool CanAllowInBulk => IsPending && _approval.CanAllowInBulk;

    public StrataApprovalStatus CardStatus => _approval.State switch
    {
        RemoteApprovalState.Waiting => StrataApprovalStatus.Pending,
        RemoteApprovalState.Allowed => StrataApprovalStatus.Approved,
        RemoteApprovalState.Denied => StrataApprovalStatus.Denied,
        RemoteApprovalState.Skipped => StrataApprovalStatus.Skipped,
        _ => StrataApprovalStatus.Expired
    };
    public string? ReceiptText => _approval.Receipt;
    [ObservableProperty] private string? _error;

    /// <summary>The PC has something to read, or the subject may run past the lines that a phone's card shows of it.</summary>
    public bool HasAnyDetail => _approval.Details != RemoteApprovalDetails.None
        || !_owner.ShowsLikePc && Subject is { } subject && (subject.Length > 120 || subject.AsSpan().Count('\n') > 3);
    [ObservableProperty] private bool _areDetailsOpen;
    public bool HasDiff => _details is not null && _approval.Details == RemoteApprovalDetails.Diff;
    public string? Diff => HasDiff ? _details : null;
    public string? Detail => _approval.Details == RemoteApprovalDetails.None ? Subject : _details ?? _detailsNotice;

    /// <summary>An answer is on its way to the PC.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AllowOnceCommand), nameof(AllowForChatCommand), nameof(AllowForProjectCommand))]
    [NotifyCanExecuteChangedFor(nameof(TurnOffSandboxCommand), nameof(DenyCommand), nameof(SendFeedbackCommand))]
    private bool _isResponding;

    [ObservableProperty] private bool _isFeedbackOpen;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendFeedbackCommand))]
    private string _feedback = "";
    internal bool HasNote => IsFeedbackOpen && !string.IsNullOrWhiteSpace(Feedback);

    /// <summary>Takes what the PC says of it now.</summary>
    /// <returns>Whether that changed anything.</returns>
    internal bool Apply(RemoteApproval approval)
    {
        // Answered, it never waits again: a status sent just before the answer can still arrive after it.
        if (!IsPending && approval.State == RemoteApprovalState.Waiting
            || approval with { Answers = _approval.Answers } == _approval && approval.Answers.SequenceEqual(_approval.Answers))
            return false;

        _approval = approval;
        if (!IsPending)
        {
            Error = _details = _detailsNotice = null;
            AreDetailsOpen = IsFeedbackOpen = false;
        }
        OnPropertyChanged(string.Empty);
        RefreshActions();
        return true;
    }

    internal bool Offers(string answer) => _approval.Answers.Contains(answer);

    internal void RefreshActions()
    {
        AllowOnceCommand.NotifyCanExecuteChanged();
        AllowForChatCommand.NotifyCanExecuteChanged();
        AllowForProjectCommand.NotifyCanExecuteChanged();
        TurnOffSandboxCommand.NotifyCanExecuteChanged();
        DenyCommand.NotifyCanExecuteChanged();
        SendFeedbackCommand.NotifyCanExecuteChanged();
    }

    private bool CanAnswer(string answer) => Offers(answer) && !IsResponding && _owner.CanAnswerRequests;
    private bool CanAllowOnce() => CanAnswer(ApprovalAnswers.Allow);
    private bool CanAllowForChat() => CanAnswer(ApprovalAnswers.AllowForChat);
    private bool CanAllowForProject() => CanAnswer(ApprovalAnswers.AllowForProject);
    private bool CanTurnOffSandboxNow() => CanAnswer(ApprovalAnswers.TurnOffSandbox);
    private bool CanDeny() => CanAnswer(ApprovalAnswers.Deny);
    private bool CanSendFeedback() => CanDeny() && !string.IsNullOrWhiteSpace(Feedback);

    [RelayCommand(CanExecute = nameof(CanAllowOnce))]
    private Task AllowOnceAsync() => _owner.AnswerApprovalAsync(this, ApprovalAnswers.Allow);

    [RelayCommand(CanExecute = nameof(CanAllowForChat))]
    private Task AllowForChatAsync() => _owner.AnswerApprovalAsync(this, ApprovalAnswers.AllowForChat);

    [RelayCommand(CanExecute = nameof(CanAllowForProject))]
    private Task AllowForProjectAsync() => _owner.AnswerApprovalAsync(this, ApprovalAnswers.AllowForProject);

    [RelayCommand(CanExecute = nameof(CanTurnOffSandboxNow))]
    private Task TurnOffSandboxAsync() => _owner.AnswerApprovalAsync(this, ApprovalAnswers.TurnOffSandbox);

    [RelayCommand(CanExecute = nameof(CanDeny))]
    private Task DenyAsync() => _owner.AnswerApprovalAsync(this, ApprovalAnswers.Deny);

    [RelayCommand]
    private void OpenFeedback() => IsFeedbackOpen = IsPending;

    [RelayCommand]
    private void CancelFeedback()
    {
        IsFeedbackOpen = false;
        Feedback = "";
    }

    [RelayCommand(CanExecute = nameof(CanSendFeedback))]
    private Task SendFeedbackAsync() => _owner.AnswerApprovalAsync(this, ApprovalAnswers.Deny, Feedback.Trim());

    ICommand IApprovalRequest.AllowOnceCommand => AllowOnceCommand;
    ICommand IApprovalRequest.AllowForChatCommand => AllowForChatCommand;
    ICommand IApprovalRequest.AllowForProjectCommand => AllowForProjectCommand;
    ICommand IApprovalRequest.TurnOffSandboxCommand => TurnOffSandboxCommand;
    ICommand IApprovalRequest.DenyCommand => DenyCommand;
    ICommand IApprovalRequest.OpenFeedbackCommand => OpenFeedbackCommand;
    ICommand IApprovalRequest.CancelFeedbackCommand => CancelFeedbackCommand;
    ICommand IApprovalRequest.SendFeedbackCommand => SendFeedbackCommand;

    partial void OnAreDetailsOpenChanged(bool value)
    {
        if (value && _details is null && _approval.Details != RemoteApprovalDetails.None)
            _ = ReadDetailsAsync();
    }

    private async Task ReadDetailsAsync()
    {
        Show(null, Strings.Get("LoadingDetails"));
        var details = await _owner.ReadApprovalDetailsAsync(this);
        if (IsPending)
            Show(details, details is null ? Strings.Get("ActivityDetailsFailed") : null);

        void Show(string? text, string? notice)
        {
            (_details, _detailsNotice) = (Strings.LocalizeMobileTruncation(text), notice);
            OnPropertyChanged(nameof(HasDiff));
            OnPropertyChanged(nameof(Diff));
            OnPropertyChanged(nameof(Detail));
        }
    }
}
