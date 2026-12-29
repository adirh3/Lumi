using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;

namespace Lumi.Mobile.ViewModels;

internal interface ILiveBrowserSink
{
    bool SupportsLiveBrowser { get; }
    bool IsApplicationActive { get; }
    LumiRemoteClient Client { get; }
    Task RunBrowserAsync(Guid chatId, BrowserConnection connection, CancellationToken cancellationToken);
}

public sealed partial class MobileShellViewModel : ILiveBrowserSink
{
    bool ILiveBrowserSink.SupportsLiveBrowser => Client.SupportsLiveBrowser;
    bool ILiveBrowserSink.IsApplicationActive => _isApplicationActive;

    async Task ILiveBrowserSink.RunBrowserAsync(Guid chatId, BrowserConnection connection, CancellationToken cancellationToken)
    {
        using var request = CreateConnectionRequest();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(request.Token, cancellationToken);
        await Client.RunBrowserAsync(chatId, connection, linked.Token);
    }
}

public sealed partial class MobileChatViewModel
{
    [ObservableProperty] private bool _hasBrowser;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreview))]
    private LiveBrowserViewModel? _liveBrowser;

    public bool HasPreview => IsFilePreviewOpen || IsGitChangesOpen || LiveBrowser is not null || Page is not null;

    [RelayCommand]
    private void OpenLiveBrowser()
    {
        if (LiveBrowser is not null)
        {
            CloseLiveBrowser();
            return;
        }
        if (!HasBrowser || ChatId == Guid.Empty || _sink is not ILiveBrowserSink { SupportsLiveBrowser: true } host)
            return;
        IsRunSettingsSheetOpen = false;
        FinishVoiceForLeaving();
        var browser = new LiveBrowserViewModel(ChatId, host, CloseLiveBrowser,
            CanReplyToAnswers && PendingComments.Count < RemoteProtocol.MobileCommentCountLimit
                ? CommentOnPage : null);
        LiveBrowser = browser;
        ReplaceFilePreview(null);
        CloseGitChanges();
        IsPlanOpen = IsAgentOpen = false;
        browser.Start();
    }

    private void CommentOnPage(RemoteBrowserSelection selection)
    {
        if (!CanReplyToAnswers || PendingComments.Count >= RemoteProtocol.MobileCommentCountLimit || ReturnToEdit())
            return;
        CloseLiveBrowser();
        OpenCommentEditor(new CommentEditorViewModel(new RemoteMessageComment
        {
            BrowserSelectionId = selection.Id, Quote = selection.Quote
        }, existing: null));
    }

    internal void CloseLiveBrowser()
    {
        var previous = LiveBrowser;
        LiveBrowser = null;
        previous?.Dispose();
    }
}
