using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Avalonia.Media;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.Sources;
using StrataTheme.Controls;

namespace Lumi.ViewModels;

/// <summary>A source on the Sources overview.</summary>
public sealed record SourceCard(string Id, string Name, string Host, string Summary, string Status, string IconKey, IRelayCommand<string> OpenCommand)
{
    // A geometry is parsed for each use: Strata's icons are never shared between renderers. It has none for videos.
    public Geometry Icon => IconKey == "video"
        ? StreamGeometry.Parse("M6 6h12a2.5 2.5 0 0 1 2.5 2.5v7A2.5 2.5 0 0 1 18 18H6a2.5 2.5 0 0 1-2.5-2.5v-7A2.5 2.5 0 0 1 6 6z M10.25 9.25v5.5l4.5-2.75z")
        : LaunchpadStarterCatalog.IconOfKey(IconKey);
}

/// <summary>Something a source can do, in words for the user.</summary>
public sealed record SourceAbility(string Title, string? Description, bool IsAction, bool IsWatchable)
{
    public Geometry Icon => IsAction ? StrataIcons.Pencil : IsWatchable ? StrataIcons.Bolt : StrataIcons.Globe;

    /// <summary>The built-in sources share the names of what they do, in the user's language. Others are named by their author.</summary>
    internal static string TitleOf(Source source, string operation) => source.IsBuiltIn
        ? Loc.Get("Sources_Can_" + operation) : ToolDisplayHelper.FormatSnakeCaseToTitle(operation);
}

/// <summary>Customize → Sources: the websites and accounts Lumi can work with, how each is connected, and what it can do.</summary>
public sealed partial class SourcesViewModel : ObservableObject
{
    private static readonly SourceJson Indented = new(new JsonSerializerOptions(SourceJson.Readable.Options) { WriteIndented = true });

    private readonly DataStore _store;
    private readonly SourceEngine _engine;

    internal SourcesViewModel(DataStore store, SourceEngine engine)
    {
        _store = store;
        _engine = engine;
        Refresh();
    }

    internal event Action<string>? DraftRequested;
    internal event Action<SourceConnection>? NewJobRequested;
    internal event Action<Guid>? JobRequested;
    internal event Action<SourceLogin>? LoginRequested;

    internal DataStore Store => _store;
    private SourceCatalog Catalog => _engine.Catalog;
    private Source? Open => Catalog.Sources.FirstOrDefault(source => source.Id == OpenId);

    [ObservableProperty] private SourceCard[] _cards = [];
    [ObservableProperty] private SourceAbility[] _abilities = [];
    [ObservableProperty] private SourceConnection[] _accounts = [];
    [ObservableProperty] private BackgroundJob[] _jobs = [];
    /// <summary>The open source's id, or null on the overview and while a new one is written.</summary>
    [ObservableProperty] private string? _openId;
    [ObservableProperty] private bool _isEditing;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AccountState), nameof(ConnectLabel), nameof(DisconnectQuestion))] private SourceConnection? _account;
    [ObservableProperty] private bool _isConfirmingDisconnect;
    [ObservableProperty] private bool _isConfirmingDelete;
    [ObservableProperty] private string _website = "";
    [ObservableProperty] private string _request = "";
    [ObservableProperty] private string _manifest = "";
    [ObservableProperty] private string _script = "";
    [ObservableProperty] private string _notice = "";

    public bool Supported => NativeBrowserLogic.IsBrowserScriptAvailable;
    public bool ShowOverview => OpenId is null && !IsEditing;
    public bool ShowDetail => OpenId is not null && !IsEditing;
    public SourceCard? Card => Cards.FirstOrDefault(card => card.Id == OpenId);
    public string Heading => Card?.Name ?? Loc.Get(IsEditing ? "Sources_New" : "Workspace_Sources");
    public string Lede => Card is null ? Loc.Get("Sources_Intro") : Card.Host;
    public Geometry Icon => Card?.Icon ?? (IsEditing ? StrataIcons.Plus : StrataIcons.Globe);
    public bool CanEdit => ShowDetail && Open?.IsBuiltIn == false;

    /// <summary>Only a site that shows who is signed in has accounts. Any other site is simply there.</summary>
    public bool HasAccounts => ShowDetail && Open?.HasAccounts == true;

    public bool IsConnected => Accounts.Length > 0;
    public string AccountState => Loc.Get(Account is { NeedsSignIn: true } ? "Sources_SignInNeeded" : "Status_Connected");
    public string ConnectLabel => Loc.Get(!IsConnected ? "EasyConnect_Connect" : Account is { NeedsSignIn: true } ? "EasyConnect_FoundryReconnect" : "Sources_AddAccount");
    public string DisconnectQuestion => Loc.Get("Sources_Disconnect", Account?.Account ?? "");
    public string DeleteQuestion => Loc.Get("Mg_DeleteConfirm", Card?.Name ?? "");

    public bool CanWatch => ShowDetail && Open?.Watchable.Any() == true;

    partial void OnAccountChanged(SourceConnection? value) => IsConfirmingDisconnect = false;

    internal SourceNavigationState CaptureNavigationState() => new(OpenId, IsEditing);

    internal bool CanRestore(SourceNavigationState state) => Supported && (state.Id is null || Catalog.Sources.Any(source => source.Id == state.Id));

    internal void RestoreNavigation(SourceNavigationState state)
    {
        if (state == CaptureNavigationState()) return;
        Show(state.Id);
        if (!state.IsEditing) return;
        if (state.Id is null) New();
        else Edit();
    }

    /// <summary>Shows what the catalog and the jobs hold now, keeping what is open.</summary>
    internal void Refresh()
    {
        Cards = Keep(Cards, Catalog.Sources.Select(CardOf));
        if (Card is null) OpenId = null;
        Abilities = Keep(Abilities, (Open?.Manifest.Operations ?? []).Select(operation => new SourceAbility(
            SourceAbility.TitleOf(Open!, operation.Key), Open!.IsBuiltIn ? null : operation.Value.Description,
            operation.Value.IsAction, operation.Value.Watch is not null)));

        var chosen = Account;
        Accounts = Keep(Accounts, Catalog.Connections.Where(connection => connection.Source == OpenId));
        Account = Accounts.FirstOrDefault(account => account.Id == chosen?.Id) ?? Accounts.FirstOrDefault();
        Jobs = Keep(Jobs, _store.SnapshotBackgroundJobs().Where(job => job.IsSourceTriggered
            && job.Watch?.Feeds.Any(feed => Accounts.Any(account => account.Id == feed.ConnectionId)) == true));
        OnPropertyChanged(string.Empty);
    }

    private SourceCard CardOf(Source source)
    {
        var accounts = Catalog.Connections.Where(connection => connection.Source == source.Id).ToArray();
        return new(source.Id, source.Name, source.Host,
            source.IsBuiltIn ? string.Join(" · ", source.Manifest.Operations.Keys.Select(operation => SourceAbility.TitleOf(source, operation)))
                : source.Manifest.Operations.First().Value.Description,
            !source.HasAccounts ? Loc.Get("EasyConnect_StepReady")
                : accounts.Any(account => account.NeedsSignIn) ? Loc.Get("EasyConnect_FoundryReconnect")
                : accounts.Length == 0 ? Loc.Get("EasyConnect_Connect") : $"{Loc.Get("Sources_Accounts")} · {accounts.Length}",
            source.Manifest.Icon ?? "globe", ShowCommand);
    }

    // The page refreshes whenever a job runs. Lists that didn't change stay as they are, and so do the controls showing them.
    private static T[] Keep<T>(T[] shown, IEnumerable<T> current) => current.ToArray() is var next && next.SequenceEqual(shown) ? shown : next;

    private void Navigate(string? id, bool editing)
    {
        (OpenId, IsEditing) = (id, editing);
        (Notice, IsConfirmingDelete) = ("", false);
        Refresh();
    }

    [RelayCommand]
    private void Show(string? id) => Navigate(id, editing: false);

    [RelayCommand]
    internal void Back() => Navigate(null, editing: false);

    [RelayCommand]
    private void New()
    {
        (Website, Request, Manifest, Script) = ("", "", "", "");
        Navigate(null, editing: true);
    }

    [RelayCommand]
    private void Edit()
    {
        if (!CanEdit || Open is not { } source) return;
        (Website, Request) = (source.StartPage().AbsoluteUri, "");
        (Manifest, Script) = (JsonSerializer.Serialize(source.Manifest, Indented.SourceManifest), source.Script);
        Navigate(OpenId, editing: true);
    }

    /// <summary>Hands the wish to a new chat, where Lumi learns the site and writes the source.</summary>
    [RelayCommand]
    private void CreateWithLumi()
    {
        if (!BrowserScriptProbe.TryGetUrl(Website, out var page) || string.IsNullOrWhiteSpace(Request))
            Notice = Loc.Get("Sources_Describe");
        else
            DraftRequested?.Invoke(OpenId is null ? Loc.Get("Sources_CreateRequest", page, Request.Trim())
                : Loc.Get("Sources_UpdateRequest", OpenId, page, Request.Trim()));
    }

    [RelayCommand]
    private async Task Save()
    {
        try
        {
            var source = Source.Parse(Manifest, Script);
            await Catalog.SaveAsync(source, replace: OpenId is not null);
            Navigate(source.Id, editing: false);
        }
        catch (SourceException ex)
        {
            Notice = ex.Message;
        }
    }

    [RelayCommand]
    private void RequestDelete() => IsConfirmingDelete = true;

    [RelayCommand]
    private void CancelDelete() => IsConfirmingDelete = false;

    [RelayCommand]
    private async Task Delete()
    {
        if (OpenId is not { } id) return;
        await Catalog.DeleteAsync(id);
        Back();
    }

    [RelayCommand]
    private async Task Connect()
    {
        if (Open is not { } source) return;
        Notice = "";
        try
        {
            if (IsConnected || await _engine.TryConnectAsync(source, CancellationToken.None) is null)
            {
                if (LoginRequested is not { } show) return;
                var login = new SourceLogin(Catalog, source, Account is { NeedsSignIn: true } ? Account : null);
                show(login);
                if (await login.Completion is { } connected) Account = connected;
            }
            Refresh();
        }
        catch (SourceException ex)
        {
            Notice = $"{Loc.Get("Sources_Failed")} {ex.Message}";
        }
    }

    [RelayCommand]
    private void RequestDisconnect() => IsConfirmingDisconnect = true;

    [RelayCommand]
    private void CancelDisconnect() => IsConfirmingDisconnect = false;

    [RelayCommand]
    private async Task Disconnect()
    {
        if (Account is { } account) await Catalog.DisconnectAsync(account.Id);
        Refresh();
    }

    [RelayCommand]
    private async Task CreateJob()
    {
        if (Account is null) await Connect();
        if (Account is { } account) NewJobRequested?.Invoke(account);
    }

    [RelayCommand]
    private void OpenJob(BackgroundJob job) => JobRequested?.Invoke(job.Id);
}
