using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;

namespace Lumi.Mobile.ViewModels;

internal interface ILiveBrowserSink
{
    bool SupportsLiveBrowser { get; }
    bool IsApplicationActive { get; }
    string HostDisplayName { get; }
    LumiRemoteClient Client { get; }
    Task RunBrowserAsync(Guid chatId, BrowserConnection connection, CancellationToken cancellationToken);
}

public sealed partial class MobileShellViewModel : ILiveBrowserSink
{
    bool ILiveBrowserSink.SupportsLiveBrowser => Client.SupportsLiveBrowser;
    bool ILiveBrowserSink.IsApplicationActive => _isApplicationActive;
    string ILiveBrowserSink.HostDisplayName => HostDisplayName;

    async Task ILiveBrowserSink.RunBrowserAsync(Guid chatId, BrowserConnection connection, CancellationToken cancellationToken)
    {
        using var request = CreateConnectionRequest();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(request.Token, cancellationToken);
        await Client.RunBrowserAsync(chatId, connection, linked.Token);
    }
}

public sealed partial class MobileChatViewModel
{
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenLiveBrowserCommand))]
    private bool _hasBrowser;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreview))]
    [NotifyCanExecuteChangedFor(nameof(OpenLiveBrowserCommand))]
    private LiveBrowserViewModel? _liveBrowser;

    /// <summary>The pane beside the chat, or over it, shows something: a page or the Workspace.</summary>
    public bool HasPreview => HasPage || Workspace is not null;

    /// <summary>The PC tells whether the chat has a browser. Not every device can show it.</summary>
    internal void SetHasBrowser(bool hasBrowser) =>
        HasBrowser = hasBrowser && ChatId != Guid.Empty && _sink is ILiveBrowserSink { SupportsLiveBrowser: true };

    [RelayCommand(CanExecute = nameof(CanToggleLiveBrowser))]
    private void OpenLiveBrowser()
    {
        if (LiveBrowser is not null)
            CloseLiveBrowser();
        else if (!AwaitsPc)
            ShowLiveBrowser();
    }

    internal void ShowLiveBrowser()
    {
        if (LiveBrowser is not null || !HasBrowser || ChatId == Guid.Empty || _sink is not ILiveBrowserSink { SupportsLiveBrowser: true } host)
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
        LeavePages();
        browser.Start();
    }

    private bool CanToggleLiveBrowser() => LiveBrowser is not null || HasBrowser && !AwaitsPc;

    private void CommentOnPage(RemoteBrowserSelection selection)
    {
        if (!CanReplyToAnswers || PendingComments.Count >= RemoteProtocol.MobileCommentCountLimit || ReturnToEdit())
            return;
        CloseFilePreview();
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
