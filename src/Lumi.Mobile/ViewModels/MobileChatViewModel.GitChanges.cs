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
    private Task OpenGitChangesAsync() => OpenGitChangesAsync(path: null);

    /// <param name="path">The file to go on to. Null for the list of them.</param>
    internal Task OpenGitChangesAsync(string? path)
    {
        var newChatProject = !HasChat && Guid.TryParse(ProjectValue, out var project) ? project : (Guid?)null;
        if (!HasChat && newChatProject is null)
            return Task.CompletedTask;
        if (GitReview is { } open && open.IsOf(ChatId, newChatProject))
            return open.OpenAtAsync(path);

        var review = new GitReviewViewModel(ChatId, newChatProject, _sink as IRemoteGitChangesSink, LeavePane, CloseWorkspace)
        {
            // A draft has no chat id. Its checkout belongs to the selected project, not the shared blank Workspace.
            ChangesRead = HasChat ? git => Workspace?.ShowGit(git) : null
        };
        GitReview?.Stop();
        GitReview = review;
        CloseLiveBrowser();
        ReplaceFilePreview(null);
        LeavePages();
        return review.OpenAtAsync(path);
    }

    [RelayCommand]
    private void CloseGitChanges()
    {
        var review = GitReview;
        GitReview = null;
        review?.Stop();
    }
}