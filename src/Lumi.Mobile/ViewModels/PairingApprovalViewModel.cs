using System.Diagnostics;
using System.Security.Cryptography;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>The same first-use approval for phone setup and the Devices picker.</summary>
public sealed partial class PairingApprovalViewModel : ObservableObject
{
    private CancellationTokenSource? _request;

    [ObservableProperty] private bool _isWaiting;
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private string _matchNumber = "";

    [RelayCommand]
    internal void UseCode() => _request?.Cancel();

    internal async Task<RemotePairResponse?> RequestAsync(
        LumiRemoteClient client, string address, string host, CancellationToken cancellationToken = default)
    {
        using var timeout = new CancellationTokenSource(RemoteProtocol.PairingRequestLifetime);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        _request = request;
        Message = Strings.Get("PairWaiting", host);
        IsWaiting = true;
        var ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        try
        {
            var response = await client.ExchangePairingAsync(address, RemotePairMethod.Request, ticket, request.Token);
            while (response.MatchNumber is { Length: > 0 } number)
            {
                MatchNumber = number;
                response = await client.ExchangePairingAsync(address, RemotePairMethod.Wait, ticket, request.Token);
            }
            return response;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                await client.ExchangePairingAsync(address, RemotePairMethod.Cancel, ticket, cancel.Token);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                Trace.TraceInformation("[Devices] The PC could not be reached to cancel. Its request will expire.");
            }
            return timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested
                ? new RemotePairResponse { Error = Strings.Get("PairingTimeout") }
                : null;
        }
        finally
        {
            if (_request == request)
            {
                _request = null;
                MatchNumber = "";
                IsWaiting = false;
            }
        }
    }
}
