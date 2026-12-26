namespace Lumi.Services.Sources;

/// <summary>A sign-in on a source's own website, open until the user confirms the account or gives up.</summary>
internal sealed class SourceLogin(SourceCatalog catalog, Source source, SourceConnection? expected = null)
{
    private readonly TaskCompletionSource<SourceConnection?> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Source Source => source;

    /// <summary>The connected account, or null when the user gave up.</summary>
    internal Task<SourceConnection?> Completion => _completion.Task;

    internal void Cancel() => _completion.TrySetResult(null);

    /// <summary>Connects the account the page shows as signed in. Reconnecting one needs that same account.</summary>
    internal async Task ConfirmAsync(string account, string? path)
    {
        if (expected is not null && account != expected.Account) throw SourceException.SignIn(source.Name);
        if (!_completion.Task.IsCompleted) _completion.TrySetResult(await catalog.ConnectAsync(source, account, path));
    }
}
