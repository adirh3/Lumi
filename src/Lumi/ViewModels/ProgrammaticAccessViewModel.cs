using System.Diagnostics;
using System.Net.Sockets;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.LocalApi;
using Lumi.Services.Permissions;

namespace Lumi.ViewModels;

public sealed record LocalApiKeyRow(Guid Id, string Prefix, string Scope)
{
    public string? Executable { get; init; }
    public bool IsConnected { get; init; }
}

/// <summary>Shared by every Settings window, just like the chat sessions the keys address.</summary>
public sealed partial class ProgrammaticAccessViewModel : ObservableObject, IDisposable
{
    private readonly DataStore _store;
    private readonly LocalChatServer _server;
    private List<LocalApiKey> Keys => _store.Data.Settings.LocalApiKeys;
    private List<AcpGrant> Grants => _store.Data.Settings.AcpGrants;
    private readonly Dictionary<LocalApiKey, (string Title, Action Disconnect)> _connections = [];
    private CancellationTokenSource? _acpLifetime;
    private AcpApprovalViewModel? _pending;

    internal bool IsActive(LocalApiKey key) => Keys.Contains(key) || _connections.ContainsKey(key);
    internal bool HasAccess => Keys.Count + Grants.Count + _connections.Count > 0 || _pending is not null;

    internal ProgrammaticAccessViewModel(DataStore store, LocalChatServer server)
    {
        _store = store;
        _server = server;
        ApplySavedKeys();
    }

    private void ApplySavedKeys()
    {
        try { _server.SetKeys([.. Keys, .. _connections.Keys]); }
        catch (SocketException error) { Report(error); }
    }

    [ObservableProperty] private ApprovalChoiceOption<Guid?>? _scope;
    [ObservableProperty] private string _notice = "";
    [ObservableProperty] private bool _isChanging;

    public string Address => _server.Port == 0 ? "" : $"http://127.0.0.1:{_server.Port}";
    public IReadOnlyList<ApprovalChoiceOption<Guid?>> Scopes =>
    [
        new(null, Loc.Get("LocalApi_ChatOnly")),
        .. _store.Data.Projects.Where(p => Path.IsPathFullyQualified(p.WorkingDirectory ?? ""))
            .OrderBy(p => p.Name).Select(p => new ApprovalChoiceOption<Guid?>(p.Id, p.Name))
    ];

    public IEnumerable<LocalApiKeyRow> Rows
    {
        get
        {
            foreach (var grant in Grants)
                yield return new(grant.Id, grant.Title, Loc.Get("Acp_Remembered", ScopeLabel(grant.ProjectId, grant.WorkingDirectory)))
                {
                    Executable = grant.Executable,
                    IsConnected = _connections.Keys.Any(key => key.Id == grant.Id)
                };
            foreach (var (key, connection) in _connections)
                if (!Grants.Exists(g => g.Id == key.Id))
                    yield return new(key.Id, connection.Title, Loc.Get("Acp_Once", ScopeLabel(key.ProjectId, key.WorkingDirectory)));
            foreach (var key in Keys)
                yield return new(key.Id, $"lumi_{key.Id.ToString("N")[..8]}_…",
                    ScopeLabel(key.ProjectId, key.WorkingDirectory, includeFolder: true));
        }
    }

    private string ScopeLabel(Guid? projectId, string? folder, bool includeFolder = false)
    {
        if (_store.Data.Projects.Find(p => p.Id == projectId) is not { } project)
            return folder ?? Loc.Get("LocalApi_ChatOnly");
        return includeFolder || !SandboxPolicy.SamePath(project.WorkingDirectory, folder)
            ? $"{project.Name} · {folder}" : project.Name;
    }

    internal void RefreshProjects()
    {
        var selected = Scope?.Value;
        OnPropertyChanged(nameof(Scopes));
        OnPropertyChanged(nameof(Rows));
        var choices = Scopes;
        Scope = choices.FirstOrDefault(scope => scope.Value == selected) ?? choices[0];
    }

    [RelayCommand]
    private async Task CreateKeyAsync()
    {
        var project = _store.Data.Projects.Find(p => p.Id == Scope?.Value);
        if (Scope?.Value is not null && (project is null || !Path.IsPathFullyQualified(project.WorkingDirectory ?? "")
            || !Directory.Exists(project.WorkingDirectory)))
        {
            Notice = Loc.Get("LocalApi_FolderMissing");
            return;
        }

        IsChanging = true;
        var (key, token) = LocalChatServer.IssueKey(project);
        try
        {
            _server.SetKeys([.. Keys, .. _connections.Keys, key]);
            Keys.Add(key);
            await _store.SaveAsync();
            await ClipboardHelper.CopyTextAsync(token, throwOnFailure: true);
            Notice = Loc.Get("LocalApi_Copied");
        }
        catch (Exception error) when (error is SocketException or IOException or UnauthorizedAccessException
                                      or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Report(error);
            if (Keys.Remove(key))
            {
                ApplySavedKeys();
                await SaveRevocationAsync();
            }
        }
        finally { IsChanging = false; RefreshKeys(); }
    }

    [RelayCommand]
    private async Task RevokeKeyAsync(LocalApiKeyRow row)
    {
        IsChanging = true;
        Notice = "";
        try
        {
            Keys.RemoveAll(key => key.Id == row.Id);
            Grants.RemoveAll(grant => grant.Id == row.Id);
            Disconnect(row.Id);
            ApplySavedKeys();
            await SaveRevocationAsync();
        }
        finally { IsChanging = false; RefreshKeys(); }
    }

    internal void Reset()
    {
        _pending?.DenyCommand.Execute(null);
        Disconnect();
        Grants.Clear();
        Keys.Clear();
        _server.SetKeys(Keys);
        Notice = "";
        RefreshKeys();
    }

    private async Task SaveRevocationAsync()
    {
        try { await _store.SaveAsync(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Report(error);
        }
    }

    private void RefreshKeys()
    {
        OnPropertyChanged(nameof(Address));
        OnPropertyChanged(nameof(Rows));
    }

    internal async Task ListenForAcpAsync(Func<AcpApprovalViewModel, CancellationToken, Task<AcpAccessChoice>> ask)
    {
        _acpLifetime = new();
        var ct = _acpLifetime.Token;
        try
        {
            await AcpAccessPipe.ListenAsync((request, launcher, disconnect, lifetime) =>
                ConnectAsync(request, launcher, disconnect, ask, lifetime), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Report(error); }
    }

    internal async Task<AcpAccessReply> ConnectAsync(AcpAccessRequest request, AcpLauncher? launcher,
        Action disconnect, Func<AcpApprovalViewModel, CancellationToken, Task<AcpAccessChoice>> ask, CancellationToken lifetime)
    {
        lifetime.ThrowIfCancellationRequested();
        var saved = launcher is null ? null : Grants.Find(g =>
            g.Executable == launcher.Executable && g.Fingerprint == launcher.Fingerprint);
        string title;
        var projectId = saved?.ProjectId;
        var folder = saved?.WorkingDirectory;
        var choice = AcpAccessChoice.Once;
        if (saved is not null)
            title = saved.Title;
        else
        {
            if (!request.Interactive)
                return new(0, null);
            if (_pending is not null || IsChanging)
                return new(0, null, "Finish the pending access request in Lumi first.");

            var approval = _pending = new AcpApprovalViewModel(request.Title ?? request.Name,
                launcher?.Executable, Scopes, _store.Data.Projects);
            title = approval.ClientTitle;
            try
            {
                choice = await ask(approval, lifetime);
                if (choice == AcpAccessChoice.Deny || approval.Scope is null)
                    return new(0, null, "Access was not approved in Lumi.");
                projectId = approval.Scope.Value;
                folder = approval.Folder;
            }
            catch (TimeoutException) { return new(0, null, "The access request in Lumi expired."); }
            finally { _pending = null; }
        }

        lifetime.ThrowIfCancellationRequested();
        var project = _store.Data.Projects.Find(p => p.Id == projectId);
        if (projectId is not null && (project is null || !Directory.Exists(folder)
            || !SandboxPolicy.SamePath(project.WorkingDirectory, folder)))
            return new(0, null, "The approved project folder changed. Revoke access in Lumi and connect again.");

        // A remembered app owns the same chats across launches, but each pipe gets
        // a different, in-memory bearer that expires when the adapter exits.
        var (key, token) = LocalChatServer.IssueKey(project, saved?.Id);
        AcpGrant? newGrant = null;
        if (choice == AcpAccessChoice.Remember)
        {
            if (launcher is null)
                return new(0, null, "Lumi could not identify the launching app.");
            newGrant = new(key.Id, title, launcher.Executable, launcher.Fingerprint, projectId, folder);
        }
        try
        {
            _server.SetKeys([.. Keys, .. _connections.Keys, key]);
            _connections.Add(key, (title, disconnect));
            lifetime.Register(() => Dispatcher.UIThread.Post(() => ReleaseConnection(key)));
            if (newGrant is not null)
            {
                IsChanging = true;
                Grants.Add(newGrant);
                await _store.SaveAsync();
            }
            return new(_server.Port, token);
        }
        catch (Exception error) when (error is SocketException or IOException or UnauthorizedAccessException)
        {
            if (newGrant is not null)
                Grants.Remove(newGrant);
            ReleaseConnection(key);
            Report(error);
            return new(0, null, "Lumi could not grant access. Check Settings > Permissions.");
        }
        finally
        {
            if (newGrant is not null)
                IsChanging = false;
            RefreshKeys();
        }
    }

    private void ReleaseConnection(LocalApiKey key)
    {
        if (!_connections.Remove(key))
            return;
        ApplySavedKeys();
        RefreshKeys();
    }

    private void Disconnect(Guid? id = null)
    {
        foreach (var (key, connection) in _connections.ToArray())
        {
            if (id is not null && key.Id != id)
                continue;
            _connections.Remove(key);
            connection.Disconnect();
        }
    }

    private void Report(Exception error)
    {
        Trace.TraceError("[Local API] {0}", error);
        Notice = Loc.Get("LocalApi_Error", error.Message);
    }

    public void Dispose()
    {
        _acpLifetime?.Cancel();
        _acpLifetime?.Dispose();
        Disconnect();
        _server.Dispose();
    }
}
