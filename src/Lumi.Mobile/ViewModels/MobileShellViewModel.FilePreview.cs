using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

public sealed partial class MobileShellViewModel : IRemoteFilePreviewSink
{
    // ── The file preview ──────────────────────────────────────────────────────────────────────
    //
    // A file Lumi made, like the chat's Git changes, opens in a pane of its own, as in the desktop's
    // Workspace. Where two panes fit, the chat moves into the chat list's place and the preview takes the
    // rest; on a physical hinge or a half-folded crease the two meet at the fold. A desktop's window keeps
    // the list, as beside its own Workspace, and the two share the rest; its pane also has the plan and an
    // agent's work. Otherwise the preview covers the chat.

    /// <summary>The chat beside a preview keeps at least a phone's reading width.</summary>
    public const double MinimumChatBesidePreview = 360;

    /// <summary>On a wide screen the chat stops growing here and the preview takes the rest.</summary>
    public const double MaximumChatBesidePreview = 520;

    /// <summary>What the desktop's Workspace leaves the chat, and what it needs itself, at least.</summary>
    private const double MinimumChatBesideWorkspace = 220;
    private const double MinimumWorkspace = 280;

    /// <summary>The preview shares the screen with the chat, in the chat list's place.</summary>
    public bool IsFilePreviewBeside => Chat.HasPreview && Layout.CanShowTwoPanes;

    /// <summary>One pane: the preview is the whole screen, over the chat.</summary>
    public bool IsFilePreviewCoveringChat => Chat.HasPreview && !Layout.CanShowTwoPanes;

    /// <summary>A desktop's window keeps the list while a preview is open, if all three have room.</summary>
    private bool KeepsListBesidePreview => IsDesktopHub
        && Layout.Width - DrawerWidth >= MinimumChatBesideWorkspace + IslandGap + MinimumWorkspace + IslandEdges.Right;

    /// <summary>The list's width before the chat while a preview is beside it, also as the list slides.</summary>
    public double ListBesidePreview => IsDesktopHub && CanDockDrawer ? DrawerWidth * ListPresence : 0;

    /// <summary>
    /// The chat's column beside a preview: the fold where there is one, otherwise a reading column. In a desktop's window
    /// it is as wide as the preview; the column also holds the canvas on both its sides, and the preview's the window's edge.
    /// </summary>
    public double FilePreviewChatWidth => HasHingeGap
        ? Layout.HingePosition
        : Layout.FoldPosition > 0
            ? Layout.FoldPosition
            : IsDesktopHub
                ? Math.Min((Layout.Width - ListBesidePreview + ChatLeadingGap + IslandGap - IslandEdges.Right) / 2,
                    Layout.Width - ListBesidePreview - MinimumWorkspace - IslandEdges.Right)
                : Math.Clamp(Math.Round(Layout.Width * 0.42), MinimumChatBesidePreview, MaximumChatBesidePreview);

    /// <summary>A physical hinge between the chat and the preview, never painted over.</summary>
    public double FilePreviewGapWidth => HasHingeGap ? Layout.HingeSize : 0;

    /// <summary>The preview's column when it sits beside the chat.</summary>
    public double FilePreviewPaneWidth =>
        Math.Max(0, Layout.Width - ListBesidePreview - FilePreviewChatWidth - FilePreviewGapWidth);

    /// <summary>The navigation pane keeps the leading side of a hinge, except while a preview has the chat there.</summary>
    public bool ReservesHingeForNavigation => HasHingeGap && !IsFilePreviewBeside;

    /// <summary>
    /// Where the preview's island sits in its pane: clear of the bars and the screen's edge. The chat's
    /// island keeps the gap before it, except across a hinge, where each side keeps its own.
    /// </summary>
    public Thickness FilePreviewPaneMargin => new(
        HasHingeGap ? IslandGap : 0, SafeArea.Top + IslandEdges.Top, SafeArea.Right + IslandEdges.Right, IslandFootClearance + IslandEdges.Bottom);

    /// <summary>Set by the view while the preview's pane grows or shrinks beside the chat.</summary>
    [ObservableProperty] private bool _isFilePreviewMoving;

    partial void OnIsFilePreviewMovingChanged(bool value) => OnPropertyChanged(nameof(IsPaneMoving));

    /// <summary>Panes are moving: the drawer is sliding or a preview is opening beside the chat.</summary>
    public bool IsPaneMoving => IsDrawerMoving || IsFilePreviewMoving;

    private void OnFilePreviewChanged()
    {
        NotifyFilePreviewLayoutChanged();
        ReconcileSidebarWithSidePanel();
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanDragDrawer));
        NotifyWebAppUpdateSafetyChanged();
        SyncChatHiddenByPreview();
    }

    private bool _chatHiddenByPreview;

    /// <summary>
    /// The chat under a full-screen preview is not being read, so it is not marked read; it catches up
    /// as it comes back into view, when the preview closes or the phone unfolds beside it.
    /// </summary>
    private void SyncChatHiddenByPreview()
    {
        var hidden = IsFilePreviewCoveringChat;
        if (hidden == _chatHiddenByPreview)
            return;

        _chatHiddenByPreview = hidden;
        if (!hidden && CanReadChatTranscript)
            _ = ReacquireVisibleChatAsync(Chat.ChatId);
        else
            QueueSubscriptionUpdate();
    }

    private void NotifyFilePreviewLayoutChanged()
    {
        OnPropertyChanged(nameof(IsFilePreviewBeside));
        OnPropertyChanged(nameof(IsFilePreviewCoveringChat));
        OnPropertyChanged(nameof(FilePreviewChatWidth));
        OnPropertyChanged(nameof(FilePreviewGapWidth));
        OnPropertyChanged(nameof(FilePreviewPaneWidth));
        OnPropertyChanged(nameof(FilePreviewPaneMargin));
        OnPropertyChanged(nameof(ReservesHingeForNavigation));
        OnPropertyChanged(nameof(NavigationLeadingWidth));
        NotifyIslandsChanged();
    }

#if DEBUG
    /// <summary>DEBUG only: the design preview serves its own files, as there is no PC behind it.</summary>
    internal Func<Guid, string, CancellationToken, Task<string?>>? DesignPreviewFiles { get; set; }
#endif

    /// <summary>A desktop viewer can ask for a document's companions, never a path or a directory.</summary>
    public async Task<RemoteFileAssets?> ReadPreviewAssetsAsync(FilePreviewViewModel preview, CancellationToken token)
    {
        if (!IsDesktopHub || !Client.SupportsFilePreview || preview.MessageId is not { } messageId
            || !ReferenceEquals(preview, Chat.FilePreview))
            return null;

        using var request = CreateConnectionRequest();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(request.Token, token);
        try
        {
            var assets = await Client.ReadFileAssetsAsync(preview.ChatId, messageId, preview.File.AttachmentIndex, linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            if (assets?.Items is null)
                preview.ActionMessage = Client.StateMessage ?? Strings.Get("DownloadFileFailed");
            else if (assets.IsIncomplete)
                preview.ActionMessage = Strings.Get("FilePreviewMissingResources");
            return assets?.Items is null ? null : assets;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested && !token.IsCancellationRequested)
        {
            preview.ActionMessage = Strings.Get("ConnectionChangedAction");
            return null;
        }
    }

    public async Task<ProducedFileDownload> DownloadPreviewFileAsync(
        Guid chatId,
        RemoteAttachment file,
        CancellationToken cancellationToken)
    {
        if (file.MessageId is not { } messageId)
            return new ProducedFileDownload(null, Strings.Get("DownloadFileFailed"));
        var fileName = file.FileName;
#if DEBUG
        if (DesignPreviewFiles is { } designFiles)
            return new ProducedFileDownload(await designFiles(messageId, fileName, cancellationToken), null);
#endif
        // A download holds a web app's reload until it lands, as opening a file always has.
        BeginPendingRemoteAction();
        try
        {
            using var request = CreateConnectionRequest();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(request.Token, cancellationToken);
            var path = await Client.DownloadProducedFileAsync(
                chatId, messageId, fileName, linked.Token, preferLocalFile: true, attachmentIndex: file.AttachmentIndex);
            return path is null
                ? new ProducedFileDownload(null, Client.StateMessage ?? Strings.Get("DownloadFileFailed"))
                : new ProducedFileDownload(path, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested
                                                 && !_lifetime.IsCancellationRequested)
        {
            return new ProducedFileDownload(null, Strings.Get("ConnectionChangedAction"));
        }
        finally
        {
            EndPendingRemoteAction();
        }
    }
}
