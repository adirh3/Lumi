using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Lumi.Mobile.ViewModels;

public sealed partial class MobileChatViewModel
{
    /// <summary>
    /// The chat's Git changes while they are open, in the pane a file opens in: beside the chat when there is room, over it
    /// otherwise. They belong to this chat and close with it.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGitChangesOpen), nameof(HasPreview))]
    private GitReviewViewModel? _gitReview;

    public bool IsGitChangesOpen => GitReview is not null;

    [RelayCommand]
    private Task OpenGitChangesAsync()
    {
        var newChatProject = !HasChat && Guid.TryParse(ProjectValue, out var project) ? project : (Guid?)null;
        if (!HasChat && newChatProject is null)
            return Task.CompletedTask;
        if (GitReview is { } open)
            return open.RefreshAsync();

        if (UseSidePanels)
        {
            IsPlanOpen = false;
            IsAgentSheetOpen = false;
        }
        var review = new GitReviewViewModel(ChatId, newChatProject, _sink as IRemoteGitChangesSink, CloseGitChanges);
        GitReview = review;
        CloseLiveBrowser();
        ReplaceFilePreview(null);
        return review.RefreshAsync();
    }

    [RelayCommand]
    private void CloseGitChanges()
    {
        var review = GitReview;
        GitReview = null;
        review?.Stop();
    }
}