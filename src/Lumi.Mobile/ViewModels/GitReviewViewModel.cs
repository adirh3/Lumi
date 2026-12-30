using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.UI;
using Lumi.ViewModels;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>Narrow seam so the page can read a chat's changes without owning the transport.</summary>
public interface IRemoteGitChangesSink
{
    bool SupportsGitChanges { get; }
    Task<RemoteGitChanges?> GetGitChangesAsync(Guid chatId, Guid? newChatProject, CancellationToken cancellationToken);
    Task<RemoteGitDiff?> GetGitDiffAsync(
        Guid chatId, Guid? newChatProject, string scopeId, string path, CancellationToken cancellationToken);
}

/// <summary>
/// What changed where a chat works, on a page of its own: the desktop's list of it, and one file's diff. Each opening of
/// the page has one of these. It keeps what it read, so a pane that slides away still shows it.
/// </summary>
/// <param name="newChatProject">A new chat has no place of its own yet, only its project's.</param>
/// <param name="back">Goes back to where the page was opened from.</param>
/// <param name="close">Closes the pane it is in.</param>
public sealed partial class GitReviewViewModel(Guid chatId, Guid? newChatProject, IRemoteGitChangesSink? sink, Action back, Action close)
    : ObservableObject
{
    private CancellationTokenSource? _request;
    private string? _goesTo;
    private string? _scopeId;
    private string? _scope;
    private string? _listMessage;

    /// <summary>The overview beneath this page also learns about a refresh, including a clean checkout.</summary>
    internal Action<RemoteGitChanges>? ChangesRead { get; init; }

    /// <summary>It shows where this chat works, or where a new one in this project would.</summary>
    internal bool IsOf(Guid chat, Guid? project) => chat == chatId && project == newChatProject;

    /// <summary>The changed files. Null until the PC names any.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ListedChanges), nameof(Subtitle), nameof(ShowsList), nameof(ShowsDetail), nameof(ShowsPick), nameof(ShowsReading), nameof(ShowsNothing), nameof(ShowsNote))]
    private GitChangesViewModel? _changes;

    /// <summary>The file whose diff is open.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFileOpen), nameof(FilePath), nameof(Title), nameof(Subtitle), nameof(ShowsList), nameof(ShowsDetail),
        nameof(ShowsPick), nameof(ShowsNoDiff), nameof(ShowsNote), nameof(ShowsRefresh), nameof(ShowsSteps))]
    [NotifyCanExecuteChangedFor(nameof(PreviousFileCommand), nameof(NextFileCommand))]
    private GitFileChangeViewModel? _file;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDiff), nameof(ShowsNoDiff), nameof(ShowsNote))]
    private string _diffText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsReading), nameof(ShowsNothing), nameof(ShowsNoDiff))]
    private bool _isLoading;

    /// <summary>What the PC adds to the list or to the diff, such as that it is cut short.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsNote), nameof(NothingText), nameof(NoDiffText))]
    private string? _message;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError), nameof(ShowsNothing), nameof(ShowsNoDiff))]
    private string? _error;

    /// <summary>The list and a diff sit side by side.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsList), nameof(ShowsDetail), nameof(ShowsPick))]
    private bool _isWide;

    /// <summary>The page is still opening. The list waits until it has landed, so building it never stalls the motion.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ListedChanges), nameof(ShowsList), nameof(ShowsReading))]
    private bool _isSettling;

    public string Title => File?.FileName ?? UIText.Lookup("Workspace_GitChanges");

    /// <summary>As the desktop puts it; a PC that doesn't tell its branch says where the chat works.</summary>
    public string? Subtitle => Changes?.SubtitleFor(File) ?? _scope;

    public bool IsFileOpen => File is not null;
    public string? FilePath => File?.RelativePath;
    public bool HasDiff => !string.IsNullOrWhiteSpace(DiffText);
    public bool HasError => !string.IsNullOrWhiteSpace(Error);
    public bool ShowsRefresh => !IsFileOpen;
    public bool ShowsSteps => CanGoToPreviousFile() || CanGoToNextFile();
    public GitChangesViewModel? ListedChanges => IsSettling ? null : Changes;
    public bool ShowsList => ListedChanges is not null && (IsWide || !IsFileOpen);
    public bool ShowsDetail => IsWide && Changes is not null || IsFileOpen;
    public bool ShowsPick => IsWide && Changes is not null && !IsFileOpen;
    public bool ShowsReading => IsSettling && Changes is not null || Changes is null && IsLoading;
    public bool ShowsNothing => Changes is null && !IsLoading && !HasError;
    public bool ShowsNoDiff => IsFileOpen && !IsLoading && !HasError && !HasDiff;

    /// <summary>A word over what the page shows. Without anything to show, it stands in its place.</summary>
    public bool ShowsNote => !string.IsNullOrWhiteSpace(Message) && (IsFileOpen ? HasDiff : Changes is not null);
    public string NothingText => Message ?? Strings.Get("NothingToReview");
    public string NoDiffText => Message ?? Strings.Get("NoTextPreview");

    /// <summary>Lists the changes, again when asked.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    public Task RefreshAsync()
    {
        File = null;
        DiffText = "";
        return ReadAsync((git, token) => git.GetGitChangesAsync(chatId, newChatProject, token), Show);
    }

    /// <summary>Opens the page, at one of the changes when it is given.</summary>
    internal Task OpenAtAsync(string? path)
    {
        _goesTo = path;
        return RefreshAsync();
    }

    private void Show(RemoteGitChanges? answer)
    {
        if (answer is null || answer.ChatId != chatId)
            throw new InvalidOperationException(Strings.Get("GitLoadFailed"));

        _scopeId = answer.ScopeId;
        _scope = answer.ScopeLabel;
        Changes = answer.Files.Count > 0 ? List(answer) : null;
        ChangesRead?.Invoke(answer);
        Message = _listMessage = !string.IsNullOrWhiteSpace(answer.Message) ? answer.Message
            : Changes is not null ? null
            : Strings.Get(answer.IsRepository ? "GitWorkingTreeClean" : "GitNoRepository");
        OnPropertyChanged(nameof(Subtitle));

        var path = _goesTo;
        _goesTo = null;
        if (Changes?.FindFile(path) is { } file)
            _ = OpenAsync(file);
    }

    // A PC that doesn't tell its folder still names the checkout.
    internal static GitChangesViewModel Summarize(RemoteGitChanges answer) =>
        new(answer.Files.Select(Change), answer.Root ?? answer.ScopeLabel, answer.Branch, answer.UsesWorktree)
        {
            IsTruncated = answer.IsTruncated
        };

    private GitChangesViewModel List(RemoteGitChanges answer)
    {
        var changes = Summarize(answer);
        changes.FileActivated = file => _ = OpenAsync(file);
        changes.PropertyChanged += (_, e) =>
        {
            // A filter beside an open file changes which files come before and after it.
            if (e.PropertyName == nameof(GitChangesViewModel.Rows) && IsFileOpen)
                NotifyPlace();
        };
        return changes;
    }

    private static GitFileChange Change(RemoteGitFile file)
    {
        var isKnown = Enum.TryParse<GitChangeKind>(file.Kind, out var kind);
        return new GitFileChange
        {
            RelativePath = file.Path,
            FullPath = file.Path,
            RepoRoot = file.Submodule ?? "",
            RepoRelativePath = file.Submodule is { } submodule && file.Path.StartsWith(submodule + "/", StringComparison.Ordinal)
                ? file.Path[(submodule.Length + 1)..]
                : file.Path,
            SubmodulePath = file.Submodule,
            Kind = isKnown ? kind : GitChangeKind.Modified,
            StatusCode = file.Status,
            Note = file.Kind switch
            {
                "Conflicted" => Strings.Get("GitKindConflicted"),
                "Recreated" => Strings.Get("GitKindRecreated"),
                _ => null
            },
            LinesAdded = file.LinesAdded ?? 0,
            LinesRemoved = file.LinesRemoved ?? 0,
            HasLineStatistics = file.LinesAdded.HasValue,
            IsBinary = file.IsBinary
        };
    }

    /// <summary>Opens a file's diff.</summary>
    public Task OpenAsync(GitFileChangeViewModel file)
    {
        if (Changes is not { } changes || _scopeId is not { } scope)
            return Task.CompletedTask;

        changes.Select(file);
        DiffText = "";
        Message = null;
        File = file;
        return ReadAsync((git, token) => git.GetGitDiffAsync(chatId, newChatProject, scope, file.RelativePath, token), diff =>
        {
            if (diff is null || diff.ChatId != chatId || diff.ScopeId != scope || diff.Path != file.RelativePath)
                throw new InvalidOperationException(Strings.Get("GitWorkspaceChanged"));
            DiffText = diff.UnifiedDiff;
            Message = diff.Message
                ?? (diff.IsTruncated ? Strings.Get("GitDiffTruncated") : HasDiff ? null : Strings.Get("GitNoTextDiff"));
        });
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RetryAsync() => File is { } file ? OpenAsync(file) : RefreshAsync();

    [RelayCommand(CanExecute = nameof(CanGoToPreviousFile), AllowConcurrentExecutions = true)]
    private Task PreviousFileAsync() => StepAsync(-1);

    [RelayCommand(CanExecute = nameof(CanGoToNextFile), AllowConcurrentExecutions = true)]
    private Task NextFileAsync() => StepAsync(1);

    private bool CanGoToPreviousFile() => Adjacent(-1) is not null;
    private bool CanGoToNextFile() => Adjacent(1) is not null;
    private GitFileChangeViewModel? Adjacent(int delta) => File is { } file ? Changes?.AdjacentFile(file, delta) : null;
    private Task StepAsync(int delta) => Adjacent(delta) is { } file ? OpenAsync(file) : Task.CompletedTask;

    private void NotifyPlace()
    {
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(ShowsSteps));
        PreviousFileCommand.NotifyCanExecuteChanged();
        NextFileCommand.NotifyCanExecuteChanged();
    }

    /// <summary>From a file to the list, and from the list to where the page was opened from.</summary>
    [RelayCommand]
    public void Back()
    {
        if (!IsFileOpen)
        {
            back();
            return;
        }

        Stop();
        IsLoading = false;
        if (IsWide)
            Changes?.ClearSelection();
        File = null;
        DiffText = "";
        Error = null;
        Message = _listMessage;
    }

    [RelayCommand]
    private void Close() => close();

    /// <summary>Lets go of what is on its way. The page keeps what it has until it is gone.</summary>
    internal void Stop()
    {
        _request?.Cancel();
        _request?.Dispose();
        _request = null;
    }

    /// <summary>Asks the PC for one thing at a time: what is asked next takes its place.</summary>
    private async Task ReadAsync<T>(Func<IRemoteGitChangesSink, CancellationToken, Task<T?>> read, Action<T?> show) where T : class
    {
        Stop();
        Error = null;
        if (sink is not { SupportsGitChanges: true })
        {
            Message = Strings.Get("GitUpdateRequired");
            return;
        }

        var request = _request = new CancellationTokenSource();
        IsLoading = true;
        try
        {
            var answer = await read(sink, request.Token);
            if (ReferenceEquals(request, _request))
                show(answer);
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(request, _request))
                Error = ex is OperationCanceledException ? Strings.Get("GitCancelled") : ex.Message;
        }
        finally
        {
            if (ReferenceEquals(request, _request))
                IsLoading = false;
        }
    }
}