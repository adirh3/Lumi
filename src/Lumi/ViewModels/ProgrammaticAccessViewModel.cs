using System.Diagnostics;
using System.Net.Sockets;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.LocalApi;

namespace Lumi.ViewModels;

public sealed record LocalApiKeyRow(Guid Id, string Prefix, string Scope);

/// <summary>Shared by every Settings window, just like the chat sessions the keys address.</summary>
public sealed partial class ProgrammaticAccessViewModel : ObservableObject, IDisposable
{
    private readonly DataStore _store;
    private readonly LocalChatServer _server;
    private List<LocalApiKey> Keys => _store.Data.Settings.LocalApiKeys;

    internal ProgrammaticAccessViewModel(DataStore store, LocalChatServer server)
    {
        _store = store;
        _server = server;
        ApplySavedKeys();
    }

    private void ApplySavedKeys()
    {
        try { _server.SetKeys(Keys); }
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

    public IEnumerable<LocalApiKeyRow> Rows => Keys.Select(key =>
    {
        var project = _store.Data.Projects.Find(p => p.Id == key.ProjectId);
        var label = project is not null ? $"{project.Name} · {key.WorkingDirectory}"
            : key.WorkingDirectory ?? Loc.Get("LocalApi_ChatOnly");
        return new LocalApiKeyRow(key.Id, $"lumi_{key.Id.ToString("N")[..8]}_…", label);
    });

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
            _server.SetKeys([.. Keys, key]);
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
                _server.SetKeys(Keys);
                await SaveRevocationAsync();
            }
        }
        finally { RefreshKeys(); }
    }

    [RelayCommand]
    private async Task RevokeKeyAsync(LocalApiKeyRow row)
    {
        IsChanging = true;
        Notice = "";
        try
        {
            Keys.RemoveAll(key => key.Id == row.Id);
            ApplySavedKeys();
            await SaveRevocationAsync();
        }
        finally { RefreshKeys(); }
    }

    internal void Reset()
    {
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
        IsChanging = false;
        OnPropertyChanged(nameof(Address));
        OnPropertyChanged(nameof(Rows));
    }

    private void Report(Exception error)
    {
        Trace.TraceError("[Local API] {0}", error);
        Notice = Loc.Get("LocalApi_Error", error.Message);
    }

    public void Dispose() => _server.Dispose();
}
