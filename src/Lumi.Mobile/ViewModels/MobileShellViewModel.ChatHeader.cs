using Lumi.Remote.Protocol;

namespace Lumi.Mobile.ViewModels;

public sealed partial class MobileShellViewModel : IRemoteChatDetailsSink
{
    public bool SupportsChatHeader => Client.SupportsChatHeader;

    /// <summary>
    /// This session in a desktop window, for what only shows there: a chat's own header, and the desktop's launchpad.
    /// Null elsewhere.
    /// </summary>
    public MobileShellViewModel? DesktopShell => IsDesktopHub ? this : null;

    /// <summary>The open chat in a desktop window, for what only its composer there has. Null elsewhere.</summary>
    public MobileChatViewModel? DesktopChat => IsDesktopHub ? Chat : null;

    /// <summary>On a phone what still runs has a pill under the bar; a desktop's header has it among its own.</summary>
    public bool ShowRunningPill => Chat.HasBackgroundActivity && !IsDesktopHub;

    /// <summary>The chat a sub-chat belongs to, at the top of its transcript in a desktop window. A phone's header names it.</summary>
    public ChatChipViewModel? SubChatOrigin => IsDesktopHub && !Chat.HasEarlierMessages && OpenChatParentId is { } parentId
        ? new ChatChipViewModel(parentId, OpenChatParentLabel, (_, _) => OpenParentChat())
        : null;

    public async Task<RemoteChatDetails?> GetChatDetailsAsync(
        Guid chatId, string part, bool refresh, IReadOnlyCollection<string> openTasks, CancellationToken cancellationToken)
    {
        if (!IsConnected)
            return null;
        using var request = CreateConnectionRequest();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(request.Token, cancellationToken);
        return await Client.GetChatDetailsAsync(chatId, part, refresh, openTasks, linked.Token);
    }

    public bool SupportsWorkspace => Client.SupportsWorkspace;

#if DEBUG
    /// <summary>DEBUG only: the design preview's Workspace and what its rows open, by part, as there is no PC behind it.</summary>
    internal Func<string, RemoteChatDetails>? DesignPreviewWorkspace { get; set; }
#endif

    public async Task<RemoteChatDetails?> GetWorkspaceAsync(
        Guid chatId, string part, string? item, string? known, CancellationToken cancellationToken)
    {
#if DEBUG
        if (DesignPreviewWorkspace is { } preview)
            return preview(part);
#endif
        if (!IsConnected)
            return null;
        using var request = CreateConnectionRequest();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(request.Token, cancellationToken);
        return await Client.GetWorkspaceAsync(chatId, part, item, known, linked.Token);
    }

    public async Task<RemoteCheckout?> GetProjectCheckoutAsync(Guid projectId, CancellationToken cancellationToken)
    {
        if (!IsConnected)
            return null;
        using var request = CreateConnectionRequest();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(request.Token, cancellationToken);
        return await Client.GetProjectCheckoutAsync(projectId, linked.Token);
    }
}