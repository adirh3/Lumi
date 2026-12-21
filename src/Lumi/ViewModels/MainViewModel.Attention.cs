using System.Collections.ObjectModel;
using Lumi.Localization;

namespace Lumi.ViewModels;

public partial class MainViewModel
{
    private readonly AttentionInboxViewModel _attentionInbox;
    internal AttentionInboxViewModel AttentionInbox => _attentionInbox;
    public ObservableCollection<UnreadChatEntry> NotificationChats { get; } = [];
    public bool HasPendingNotifications => _attentionInbox.Requests.Count > 0;
    public bool HasNotifications => HasPendingNotifications || HasUnreadChats;
    public bool IsNotificationInboxEmpty => !HasNotifications && !HasChatActivity;
    public string NotificationButtonText { get; private set; } = Loc.Get("NeedsYou_Inbox");
    public string NotificationSummaryText => !HasUnreadChats ? NotificationButtonText
        : HasPendingNotifications ? NotificationButtonText + " · " + Loc.Get("NeedsYou_Unread", UnreadChatCount)
        : UnreadSummaryText;
    public string NotificationTooltipText => HasChatActivity ? $"{ChatActivitySummary}\n{InboxTooltip}" : InboxTooltip;
    private string InboxTooltip => HasPendingNotifications || !HasUnreadChats
        ? $"{Loc.Get("NeedsYou_Description")} ({Loc.AdaptKeyboardHint("Ctrl+Shift+I")})"
        : UnreadTooltipText;

    /// <summary>Answers a waiting question from outside its chat (the sidebar's hover card), as its card would.</summary>
    internal bool AnswerPendingQuestion(string questionId, string answer) =>
        _chatSurfaceRegistry.SnapshotSurfaces().Any(surface => surface.TryAnswerPendingQuestion(questionId, answer));

    private void RefreshNotifications()
    {
        if (_isDisposed)
            return;

        var pendingChats = _attentionInbox.Requests.DistinctBy(entry => entry.Chat.Id).ToList();
        HashSet<string> ambiguousTitles = pendingChats.Count == 0 ? [] : _dataStore.Data.Chats
            .GroupBy(chat => chat.Title, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Select(chat => chat.ProjectId).Distinct().Skip(1).Any())
            .Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var desired = new List<UnreadChatEntry>();
        foreach (var request in pendingChats)
        {
            var title = string.IsNullOrWhiteSpace(request.Chat.Title) ? Loc.Library_UntitledChat : request.Chat.Title;
            var project = GetProjectName(request.Chat.ProjectId);
            var time = LibraryViewModel.FormatRelativeTime(request.RequestedAt);
            var isOutsideFilter = SelectedProjectFilter.HasValue && request.Chat.ProjectId != SelectedProjectFilter.Value;
            var ambiguous = ambiguousTitles.Contains(request.Chat.Title);
            var previous = NotificationChats.FirstOrDefault(entry => entry.PendingRequest == request
                && entry.Title == title && entry.ProjectName == project && entry.TimeLabel == time
                && entry.IsOutsideActiveFilter == isOutsideFilter && entry.HasAmbiguousTitle == ambiguous);
            desired.Add(previous ?? new UnreadChatEntry
            {
                Chat = request.Chat, Title = title, ProjectName = project, HasAmbiguousTitle = ambiguous,
                TimeLabel = time, PendingRequest = request, IsOutsideActiveFilter = isOutsideFilter
            });
        }
        desired.AddRange(UnreadChats);
        // An intentionally opened empty inbox stays open; a list that just emptied closes.
        if (NotificationChats.Count > 0 && desired.Count == 0 && !HasChatActivity)
            IsUnreadPanelOpen = false;
        SynchronizeCollection(NotificationChats, desired);
        NotificationButtonText = pendingChats.Count switch
        {
            0 => HasUnreadChats ? Loc.Get("NeedsYou_Unread", UnreadChatCount) : Loc.Get("NeedsYou_Inbox"),
            1 => Loc.Get("NeedsYou_CountOne"),
            _ => Loc.Get("NeedsYou_Count", pendingChats.Count)
        };
        OnPropertyChanged(nameof(HasPendingNotifications));
        OnPropertyChanged(nameof(HasNotifications));
        OnPropertyChanged(nameof(IsNotificationInboxEmpty));
        OnPropertyChanged(nameof(NotificationButtonText));
        OnPropertyChanged(nameof(NotificationSummaryText));
        OnPropertyChanged(nameof(NotificationTooltipText));
    }
}
