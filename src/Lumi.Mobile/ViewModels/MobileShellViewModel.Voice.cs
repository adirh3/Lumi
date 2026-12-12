using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

public sealed partial class MobileShellViewModel : IRemoteVoiceSink
{
    public bool SupportsVoice => Client.SupportsVoice;

    /// <summary>A dictation keeps going through a reconnect to the same PC, as an upload does.</summary>
    public async Task<RemoteVoiceResult> SendVoiceAsync(
        Guid session, int sequence, ReadOnlyMemory<byte> audio, bool final, CancellationToken cancellationToken)
    {
        using var request = CreateHostRequest();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(request.Token, cancellationToken);
        try
        {
            return await Client.SendVoiceAsync(session, sequence, audio, final, linked.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new RemoteVoiceResult { IsUnreachable = true, Message = Strings.Get("ConnectionChangedUpload") };
        }
    }

    public async Task CancelVoiceAsync(Guid session)
    {
        using var request = CreateHostRequest();
        await Client.CancelVoiceAsync(session, request.Token);
    }
}
