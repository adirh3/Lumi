using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.Acp;
using Lumi.Services.Byok;
using Lumi.Services.Discover;

namespace Lumi.ViewModels;

/// <summary>Where the setup of an agent is. <see cref="Ready"/> is also where a connected one is managed.</summary>
public enum AgentStage { Offer, Command, Working, SignIn, Ready }

/// <summary>An agent in the accounts list: the built-ins from the start, any other once it is connected.</summary>
public sealed partial class AgentRow : ObservableObject
{
    internal AgentRow(ProviderProfile profile, bool isConnected, bool isDefault, Action open)
    {
        (Name, Badge, IsConnected, IsDefault) = (profile.Name, ProviderBadge.For(profile), isConnected, isDefault);
        OpenCommand = new RelayCommand(open);
    }

    public string Name { get; }
    public string ConnectLabel => string.Format(Loc.Get("EasyConnect_ConnectTitle"), Name);
    public ProviderBadge Badge { get; }
    public bool IsConnected { get; }
    public bool IsDefault { get; }
    public IRelayCommand OpenCommand { get; }
    [ObservableProperty] private string _caption = "";
}

/// <summary>A way to sign in to an agent, as the agent names it.</summary>
public sealed class AgentSignInChoice
{
    internal AgentSignInChoice(AcpSignInMethod method, bool isFirst, Func<AcpSignInMethod, Task> signIn)
    {
        (Name, Description, IsFirst) = (method.Name, method.Description, isFirst);
        SignInCommand = new AsyncRelayCommand(() => signIn(method));
    }

    public string Name { get; }
    public string Description { get; }
    public bool IsFirst { get; }
    public IAsyncRelayCommand SignInCommand { get; }
}

/// <summary>
/// The agents chats can run on with an account of their own: Claude, Gemini, Grok Build and others that speak the Agent Client
/// Protocol. All are set up the same way, in the accounts dialog: Lumi downloads the agent, the user signs in with its
/// maker, and its models join the picker.
/// </summary>
public sealed partial class AgentConnectViewModel : ObservableObject, IDisposable
{
    private const string Own = "own", More = "more";
    private static readonly string[] BuiltIn = [AgentCatalog.Claude, AgentCatalog.Gemini, AgentCatalog.Grok];
    private readonly DataStore _store;
    private readonly AgentRuntimeRegistry _agents;
    private readonly AgentCatalog _catalog;
    private readonly Action<Uri> _openUrl;
    private IReadOnlyList<AgentOffer> _offers = [];
    private AgentOffer? _grok;
    private CancellationTokenSource? _operation;
    private CancellationTokenSource _look = new();
    private TaskCompletionSource? _signedIn;
    private AgentConnection? _connection;
    private AgentRuntime? _runtime;
    private AcpAccount? _account;
    private string _id = "";
    private bool _showsMore;
    private bool _isOpen;
    private bool _isDisposed;

    internal AgentConnectViewModel(DataStore store, AgentRuntimeRegistry agents, AgentCatalog? catalog = null, Action<Uri>? openUrl = null)
    {
        (_store, _agents, _catalog) = (store, agents, catalog ?? new());
        _openUrl = openUrl ?? (static uri => Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }));
        _agents.Changed += RefreshRows;
        RefreshRows();
    }

    /// <summary>An agent was chosen, and the dialog has to show it.</summary>
    internal event Action? Opened;
    /// <summary>The agents that can be chosen changed.</summary>
    internal event Action? OffersChanged;
    /// <summary>Has new chats start on an agent's model, or on the accounts' again.</summary>
    internal Action<string?> SetDefault { get; init; } = static _ => { };
    /// <summary>Whether a new chat has something to run on already.</summary>
    internal Func<bool> HasUsableDefault { get; set; } = static () => true;

    public ObservableCollection<AgentRow> Rows { get; } = [];
    public bool HasConnected => Rows.Any(static row => row.IsConnected);

    // ── The agent in the dialog ──
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOffer), nameof(IsCommand), nameof(IsWorkingStage), nameof(IsSignIn), nameof(IsReady), nameof(CanGoBack), nameof(CanCancel), nameof(CanRemove))]
    private AgentStage _stage;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle), nameof(CanGoBack), nameof(CanCancel), nameof(CanConnect), nameof(CanSignOut))]
    private bool _isWorking;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsMethods), nameof(CanCancel))]
    private bool _isWaiting;
    [ObservableProperty] private bool _canSaySignedIn;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private double? _progress;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string _error = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccountText), nameof(CanSignOut))]
    private string? _accountName;
    [ObservableProperty] private bool _isNew;
    [ObservableProperty] private bool _isConfirmingRemove;
    [ObservableProperty] private IReadOnlyList<AgentSignInChoice> _methods = [];
    [ObservableProperty] private string _ownName = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanConnect))]
    private string _ownCommand = "";

    public bool IsOffer => Stage == AgentStage.Offer;
    public bool IsCommand => Stage == AgentStage.Command;
    public bool IsWorkingStage => Stage == AgentStage.Working;
    public bool IsSignIn => Stage == AgentStage.SignIn;
    public bool IsReady => Stage == AgentStage.Ready;
    public bool IsIdle => !IsWorking;
    public bool ShowsMethods => !IsWaiting;
    public bool HasError => Error.Length > 0;
    public bool CanGoBack => IsIdle && Stage is AgentStage.Offer or AgentStage.Command or AgentStage.SignIn;
    /// <summary>It is connected. Someone whose sign-in ran out can let go of it as well.</summary>
    public bool CanRemove => IsReady || IsSignIn && _store.Data.Settings.Agents.Any(agent => agent.Id == _id);
    public bool CanCancel => IsWorkingStage || IsWaiting;
    public bool CanConnect => IsIdle && (IsCommand ? OwnCommand.Trim().Length > 0 : Offer?.Package is { Missing: null } || Offer is null);

    private AgentOffer? Offer => _id == AgentCatalog.Grok ? _grok : _offers.FirstOrDefault(offer => offer.Id == _id);
    private ProviderProfile Profile => ProfileOf(_id);
    public string Name => _connection?.Name ?? Profile.Name;
    public string About => Profile.Description;
    public ProviderBadge Badge => ProviderBadge.For(Profile);
    public string DialogTitle => _id == Own && _connection is null ? Loc.Get("AgentConnect_Own")
        : Loc.Get(IsConnected && !IsNew ? "EasyConnect_ManageTitle" : "EasyConnect_ConnectTitle", Name);
    private bool IsConnected => _store.Data.Settings.Agents.Any(agent => agent.Id == _id);

    public string DownloadStep => Offer?.Package is { Archive: null } package
        ? Loc.Get("AgentConnect_StepRunner", ProgramName(package.Command), Name) : Loc.Get("AgentConnect_StepDownload", AgentCatalog.ProgramOf(_id) ?? Name);
    public bool HasTerms => Offer?.Terms is not null;
    /// <summary>What stands in the way of connecting it on this computer.</summary>
    public string? Obstacle => Offer is not { } offer ? null
        : offer.Package is not { } package ? Loc.Get("AgentConnect_NoBuild", Name)
        : package.Missing is { } missing ? Loc.Get("AgentConnect_Needs", Name, ProgramName(missing)) : null;
    public string? ObstacleAction => Offer?.Package?.Missing is { } missing ? Loc.Get("AgentConnect_Get", ProgramName(missing)) : null;

    public string AccountText => AccountName is null ? Loc.Get("AgentConnect_CheckingAccount") : AccountName.Length > 0 ? AccountName : Loc.Get("AgentConnect_SignedIn");
    public bool CanSignOut => IsIdle && AccountName is not null && _account?.CanSignOut == true;
    public string SignOutNote => Loc.Get("AgentConnect_SignOutNote", Name);
    public string ModelsText => Models is { Count: > 0 } models ? Loc.Get("AgentConnect_ReadyModels", models.Count) : Loc.Get("AgentConnect_ReadyPlain");
    public string? Version => _connection?.Version;
    /// <summary>The version its maker has now, when that isn't the one here.</summary>
    public string? Update => _connection?.Version is { } version && Offer?.Version is { } latest && latest != version ? Loc.Get("AgentConnect_Update", latest) : null;
    public string ReadyTitle => Loc.Get("AgentConnect_ReadyTitle", Name);
    public string DefaultText => Loc.Get("AgentConnect_Default", Name);
    public string DefaultHint => Loc.Get(_runtime?.Capabilities.HasIsolatedHelpers == true ? "AgentConnect_DefaultHint" : "AgentConnect_OnlyAgent");
    public string RemovePrompt => Loc.Get("AgentConnect_RemovePrompt", Name);
    private IReadOnlyList<ModelInfo> Models => _runtime?.Models ?? [];

    /// <summary>New chats start on this agent.</summary>
    public bool StartsNewChats
    {
        get => AgentRuntimeRegistry.RuntimeId(_store.Data.Settings.DefaultAgentModel) == _id;
        set
        {
            if (value == StartsNewChats || _runtime is not { } runtime)
                return;
            // Agents name the model they recommend first.
            SetDefault(value ? runtime.Selection(Models.FirstOrDefault()?.Id) : null);
            OnPropertyChanged();
            RefreshRows();
        }
    }

    // ── The gallery ──

    /// <summary>The agents the gallery offers. The registry's others show once the user looks for them.</summary>
    internal IEnumerable<ProviderProfile> Profiles(bool isSearching) =>
        [.. BuiltIn.Select(ProfileOf),
         .. (_showsMore || isSearching ? _offers.Where(offer => !BuiltIn.Contains(offer.Id)).OrderBy(static offer => offer.Name, StringComparer.CurrentCultureIgnoreCase)
             .Select(offer => ProfileOf(offer.Id)) : []),
         .. (_showsMore ? [] : new[] { ProfileOf(More) }), ProfileOf(Own)];

    private ProviderProfile ProfileOf(string id)
    {
        var offer = _offers.FirstOrDefault(offer => offer.Id == id);
        var connection = _store.Data.Settings.Agents.Find(agent => agent.Id == id);
        var name = id switch
        {
            Own => Loc.Get("AgentConnect_Own"), More => Loc.Get("AgentConnect_More"), _ => connection?.Name ?? offer?.Name ?? AgentCatalog.NameOf(id)
        };
        var about = id switch
        {
            Own => Loc.Get("AgentConnect_OwnAbout"), More => Loc.Get("AgentConnect_MoreAbout"),
            AgentCatalog.Claude => Loc.Get("AgentConnect_ClaudeAbout"), AgentCatalog.Gemini => Loc.Get("AgentConnect_GeminiAbout"),
            AgentCatalog.Grok => Loc.Get("AgentConnect_GrokAbout"),
            // One of the user's own is its command. What another one is can only be told once the registry was read.
            _ => offer?.Description ?? (connection is { Version: null } own ? string.Join(' ', [Path.GetFileName(own.Command), .. own.Arguments]) : Loc.Get("AgentConnect_Method"))
        };
        return new(ProviderProfile.AgentPrefix + id, name, "", Kind: ProviderConnectionKind.Agent, Category: ProviderCategory.Agents,
            Monogram: id switch
            {
                Own => ">_", More => "•••",
                _ => string.Concat(name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(static word => char.ToUpper(word[0], CultureInfo.CurrentCulture)))
            },
            Hue: id switch { AgentCatalog.Claude => "#D97757", AgentCatalog.Gemini => "#0EA5E9", _ => null }) { About = about };
    }

    /// <summary>Reads who else there is. The built-in agents are offered even before the registry answers.</summary>
    internal Task LoadOffersAsync(bool again = false) => LoadOffersForAsync(null, again);

    private async Task LoadOffersForAsync(string? id, bool again)
    {
        if (!again && (id == AgentCatalog.Grok ? _grok is not null : _offers.Count > 0))
            return;
        try
        {
            await ReadOffersAsync(id, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("[Agents] The catalog for {0} can't be read: {1}", id ?? "ACP", ex.Message);
        }
    }

    private async Task ReadOffersAsync(string? id, CancellationToken ct)
    {
        // Only contact Grok's feed when opening its own card, independently of the public registry.
        if (id == AgentCatalog.Grok)
            _grok = await _catalog.ReadGrokAsync(ct);
        else
        {
            var offers = await _catalog.ReadAsync(ct);
            // Keep older connections and their chats on the CLI they started with, including on reconnect.
            _offers = [.. offers.Where(offer => offer.Id is not ("grok-build" or "cursor")
                || _store.Data.Settings.Agents.Any(agent => agent.Id == offer.Id)
                || _store.Data.Chats.Any(chat => chat.AgentRuntimeId == offer.Id))];
        }
        if (_isDisposed)
            return;
        NotifyAgent();
        OffersChanged?.Invoke();
    }

    internal void RefreshRows()
    {
        var settings = _store.Data.Settings;
        Rows.Clear();
        foreach (var id in BuiltIn.Union(settings.Agents.Select(static agent => agent.Id)))
            Rows.Add(new(ProfileOf(id), settings.Agents.Any(agent => agent.Id == id), AgentRuntimeRegistry.RuntimeId(settings.DefaultAgentModel) == id, () => Open(id))
            {
                Caption = IsWorking && id == _id ? Status : ProfileOf(id).Description
            });
        OnPropertyChanged(nameof(HasConnected));
    }

    // ── Setting up ──

    /// <summary>Shows an agent in the dialog. A setup under way goes on while the dialog is closed, so that one shows first.</summary>
    internal void Open(string id)
    {
        if (id == More)
        {
            _showsMore = true;
            OffersChanged?.Invoke();
            _ = LoadOffersAsync();
            return;
        }
        _isOpen = true;
        // What became of a setup while the dialog was closed is still to be told.
        if (!IsWorking && !(id == _id && (HasError || IsSignIn)))
        {
            Reset();
            _id = id;
            _connection = _store.Data.Settings.Agents.Find(agent => agent.Id == id);
            _runtime = _connection is null ? null : _agents.ForId(id);
            Stage = id == Own ? AgentStage.Command : _connection is null ? AgentStage.Offer : AgentStage.Ready;
            NotifyAgent();
            // One that is connected can have a newer version since.
            _ = LoadOffersForAsync(id, again: IsReady);
            if (IsReady)
                _ = LookAtAccountAsync(_look.Token);
        }
        Opened?.Invoke();
    }

    /// <summary>The dialog closed. What is being set up goes on, and its row tells how far it is.</summary>
    internal void Close()
    {
        _showsMore = _isOpen = false;
        if (!IsWorking)
            Reset();
    }

    private void Reset()
    {
        _look.Cancel();
        _look = new();
        CloseAccount();
        (_id, _connection, _runtime) = ("", null, null);
        (Error, Status, OwnName, OwnCommand) = ("", "", "", "");
        (AccountName, Methods, IsNew, IsConfirmingRemove, Progress) = (null, [], false, false, null);
        Stage = AgentStage.Offer;
    }

    private void CloseAccount()
    {
        if (_account is { } account)
            _ = account.DisposeAsync().AsTask();
        _account = null;
    }

    private async Task LookAtAccountAsync(CancellationToken ct)
    {
        AcpAccount? account = null;
        try
        {
            if (_runtime?.Service is not AcpAgentService service)
                throw new InvalidOperationException(Loc.Get("AgentConnect_NotFound", _connection!.Command));
            account = await Task.Run(() => AcpAccount.OpenAsync(service, ct), ct);
            var name = await account.ReadAsync(ct);
            // One that doesn't tell refuses a session once its sign-in ran out.
            if (name is { Length: 0 } && !await CanReadModelsAsync(service, again: true, ct))
                name = null;
            if (ct.IsCancellationRequested || IsWorking)
                return;
            (_account, account) = (account, null);
            if (name is null)
                ShowSignIn();
            else
                AccountName = name;
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && !IsWorking)
                Error = Explain(ex);
        }
        finally
        {
            if (account is not null)
                await account.DisposeAsync();
        }
    }

    /// <summary>Reads what the agent's chats can run on. False when it needs a sign-in for that.</summary>
    private static async Task<bool> CanReadModelsAsync(AcpAgentService service, bool again, CancellationToken ct)
    {
        try
        {
            if (again)
                await service.Catalog.ReloadAsync(ct);
            else
                await service.GetModelsAsync(ct);
            return true;
        }
        catch (Exception ex) when ((ex as AcpException ?? ex.InnerException as AcpException)?.Code == AcpException.SignInRequired)
        {
            return false;
        }
    }

    [RelayCommand]
    private Task ConnectAsync() => RunAsync(async ct =>
    {
        if (IsCommand)
        {
            var parts = SplitCommand(OwnCommand);
            if (parts.Length == 0 || CommandLocator.Find(parts[0]) is not { } executable)
                throw new InvalidOperationException(Loc.Get("AgentConnect_NotFound", parts.FirstOrDefault() ?? OwnCommand));
            // Reconnecting the same program and arguments restores its chats, even under another name.
            var path = Path.GetFullPath(executable);
            var arguments = parts[1..];
            var command = string.Join('\0', arguments.Prepend(OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path));
            var id = $"{Own}-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(command)).AsSpan(0, 16))}";
            await CheckAsync(new(id, OwnName.Trim() is { Length: > 0 } name ? name
                : Path.GetFileNameWithoutExtension(parts[0]), parts[0], arguments), ct);
            return;
        }

        Stage = AgentStage.Working;
        Status = Loc.Get("AgentConnect_Looking");
        await ReadOffersAsync(_id, ct);
        var offer = Offer ?? throw new InvalidOperationException(Loc.Get("AgentConnect_NoBuild", Name));
        await CheckAsync(await _catalog.InstallAsync(offer, new Progress<(long Done, long? Total)>(ShowDownload), ct), ct);
    });

    private void ShowDownload((long Done, long? Total) download)
    {
        if (!IsWorkingStage || !IsWorking)
            return;
        static string Megabytes(long bytes) => (bytes / 1_000_000d).ToString("N0", CultureInfo.CurrentCulture);
        Progress = download.Total is > 0 ? 100d * download.Done / download.Total : null;
        Status = download.Total is not { } total ? Loc.Get("AgentConnect_DownloadingSome", Megabytes(download.Done))
            : download.Done < total ? Loc.Get("AgentConnect_Downloading", Megabytes(download.Done), Megabytes(total)) : Loc.Get("AgentConnect_Unpacking");
    }

    /// <summary>Starts the agent, asks for a sign-in when it takes one, reads its models, and only then keeps it.</summary>
    private async Task CheckAsync(AgentConnection connection, CancellationToken ct)
    {
        Stage = AgentStage.Working;
        Progress = null;
        if (_runtime is null || !ReferenceEquals(_connection, connection))
        {
            CloseAccount();
            _connection = connection;
            _runtime = _agents.Create(connection);
            NotifyAgent();
        }
        var service = _runtime.Service as AcpAgentService ?? throw new InvalidOperationException(Loc.Get("AgentConnect_NotFound", connection.Command));
        Status = Loc.Get("AgentConnect_Starting", Name);
        _account ??= await Task.Run(() => AcpAccount.OpenAsync(service, ct), ct);
        var account = await _account.ReadAsync(ct);
        if (account is not null)
        {
            Status = Loc.Get("AgentConnect_ReadingModels");
            if (!await CanReadModelsAsync(service, again: false, ct))
                account = null;
        }
        AccountName = account;
        if (account is null)
        {
            ShowSignIn();
            return;
        }
        await SaveAsync(connection, _runtime);
        Stage = AgentStage.Ready;
        NotifyAgent();
    }

    private async Task SaveAsync(AgentConnection connection, AgentRuntime runtime)
    {
        var settings = _store.Data.Settings;
        var index = settings.Agents.FindIndex(agent => agent.Id == connection.Id);
        IsNew = index < 0;
        _id = connection.Id;
        if (IsNew)
            settings.Agents.Add(connection);
        else
            settings.Agents[index] = connection;
        // Someone who has nothing else to chat with starts on it.
        var isOnlyOne = IsNew && !HasUsableDefault();
        _agents.Connect(runtime);
        if (isOnlyOne)
            StartsNewChats = true;
        await _store.SaveAsync();
    }

    private void ShowSignIn()
    {
        Methods = [.. (_account?.Methods ?? []).Select((method, index) => new AgentSignInChoice(method, index == 0, SignInAsync))];
        if (Methods.Count == 0)
            throw new InvalidOperationException(Loc.Get("AgentConnect_NoSignIn", Name));
        Stage = AgentStage.SignIn;
    }

    private Task SignInAsync(AcpSignInMethod method) => RunAsync(async ct =>
    {
        try
        {
            _signedIn = new();
            // Only Windows tells when a terminal is done, so elsewhere the user can.
            CanSaySignedIn = method.Arguments is not null && !OperatingSystem.IsWindows();
            IsWaiting = true;
            _account ??= await Task.Run(() => AcpAccount.OpenAsync((AcpAgentService)_runtime!.Service!, ct), ct);
            await _account.SignInAsync(method, _signedIn.Task, ct);
            // Terminal authentication runs in a separate process. The agent may read the account only at startup.
            if (method.Arguments is not null)
                CloseAccount();
        }
        finally
        {
            (IsWaiting, CanSaySignedIn) = (false, false);
        }
        await CheckAsync(_connection!, ct);
    });

    [RelayCommand] private void SaySignedIn() => _signedIn?.TrySetResult();

    [RelayCommand]
    private Task SignOutAsync() => RunAsync(async ct =>
    {
        await _account!.SignOutAsync(ct);
        AccountName = null;
        ShowSignIn();
    });

    [RelayCommand] private void Cancel() => _operation?.Cancel();
    [RelayCommand] private void RequestRemove() => IsConfirmingRemove = true;
    [RelayCommand] private void CancelRemove() => IsConfirmingRemove = false;

    /// <summary>Lets go of the agent. The user stays signed in to it, and its chats stay to read.</summary>
    [RelayCommand]
    private async Task RemoveAsync()
    {
        var (settings, id) = (_store.Data.Settings, _id);
        settings.Agents.RemoveAll(agent => agent.Id == id);
        if (StartsNewChats)
            SetDefault(null);
        Reset();
        _agents.Disconnect(id);
        await _store.SaveAsync();
        Removed?.Invoke();
    }

    /// <summary>The agent in the dialog is gone, and the dialog with it.</summary>
    internal event Action? Removed;

    [RelayCommand]
    private void OpenTerms()
    {
        if (Offer?.Terms is { } terms && Uri.TryCreate(terms, UriKind.Absolute, out var uri))
            _openUrl(uri);
    }

    [RelayCommand]
    private void GetProgram() =>
        _openUrl(new(Offer?.Package?.Missing == "uvx" ? "https://docs.astral.sh/uv/getting-started/installation/" : "https://nodejs.org/en/download"));

    private async Task RunAsync(Func<CancellationToken, Task> work)
    {
        if (IsWorking)
            return;
        var before = Stage;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        (IsWorking, Error) = (true, "");
        RefreshRows();
        try
        {
            await work(operation.Token);
        }
        catch (Exception ex)
        {
            // A process that was cut short may not answer again.
            CloseAccount();
            if (!operation.IsCancellationRequested)
                Error = Explain(ex);
            Stage = before;
            // The version it had goes on.
            if (IsReady)
                (_connection, _runtime) = (_store.Data.Settings.Agents.Find(agent => agent.Id == _id), _agents.ForId(_id));
        }
        _operation = null;
        (IsWorking, Status, Progress) = (false, "", null);
        // Nobody looks at it any more, so its process needn't stay.
        if (!_isOpen || _isDisposed)
            CloseAccount();
        if (_isDisposed)
            return;
        NotifyAgent();
        RefreshRows();
    }

    private string Explain(Exception error)
    {
        Trace.TraceWarning("[Agents] Setting up {0} failed: {1}", _id, error);
        return error switch
        {
            HttpRequestException => Loc.Get("AgentConnect_NetworkFailed"),
            EndOfStreamException or AcpClosedException => Loc.Get("AgentConnect_Stopped", Name),
            _ => error.Message
        };
    }

    partial void OnStatusChanged(string value)
    {
        if (IsWorking && Rows.FirstOrDefault(row => row.Name == Name) is { } row)
            row.Caption = value;
    }

    private void NotifyAgent()
    {
        foreach (var name in new[] { nameof(Name), nameof(About), nameof(Badge), nameof(DialogTitle), nameof(DownloadStep), nameof(HasTerms), nameof(Obstacle),
                     nameof(ObstacleAction), nameof(CanConnect), nameof(CanSignOut), nameof(SignOutNote), nameof(ModelsText), nameof(Version), nameof(Update),
                     nameof(ReadyTitle), nameof(DefaultText), nameof(DefaultHint), nameof(StartsNewChats), nameof(RemovePrompt) })
            OnPropertyChanged(name);
    }

    private static string ProgramName(string command) => command switch { "npx" => "Node.js", "uvx" => "uv", _ => command };

    /// <summary>Takes a command line apart the way a terminal does: quotes keep words together.</summary>
    internal static string[] SplitCommand(string line) =>
        [.. Regex.Matches(line, """(?:"(?<part>[^"]*)"|'(?<part>[^']*)'|(?<part>[^\s"']+))+""")
            .Select(static match => string.Concat(match.Groups["part"].Captures.Select(static part => part.Value)))];

    public void Dispose()
    {
        _isDisposed = true;
        _agents.Changed -= RefreshRows;
        _operation?.Cancel();
        _look.Cancel();
        CloseAccount();
    }
}
