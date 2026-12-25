using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

public sealed partial class MobileShellViewModel : IRemoteGitChangesSink
{
    public bool SupportsGitChanges => Client.SupportsGitChanges;

    public async Task<RemoteGitChanges?> GetGitChangesAsync(Guid chatId, Guid? newChatProject, CancellationToken cancellationToken)
    {
        using var request = CreateConnectionRequest();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(request.Token, cancellationToken);
        return await Client.GetGitChangesAsync(chatId, newChatProject, linked.Token)
            ?? throw new InvalidOperationException(Client.StateMessage ?? Strings.Get("GitLoadFailed"));
    }

    public async Task<RemoteGitDiff?> GetGitDiffAsync(
        Guid chatId, Guid? newChatProject, string scopeId, string path, CancellationToken cancellationToken)
    {
        using var request = CreateConnectionRequest();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(request.Token, cancellationToken);
        return await Client.GetGitDiffAsync(chatId, newChatProject, scopeId, path, linked.Token)
            ?? throw new InvalidOperationException(Client.StateMessage ?? Strings.Get("GitDiffLoadFailed"));
    }
}
