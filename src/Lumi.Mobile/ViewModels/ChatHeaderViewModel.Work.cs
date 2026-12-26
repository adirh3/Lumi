using System.Collections;
using System.Collections.ObjectModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Remote.Protocol;
using Lumi.UI;
using StrataTheme.Controls;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

// What runs in the chat, and where it works.
public sealed partial class ChatHeaderViewModel
{
    private readonly OpenCard _runningCard;
    private RemoteRunningSummary? _running;

    /// <summary>The agents at work while Lumi replies, then everything still running once it is ready.</summary>
    public bool ShowHeaderRunning => HasRunningSubagents || _chat.HasBackgroundActivity;
    public string HeaderRunningText => HeaderWords.Running(_chat.HasBackgroundActivity, _running?.TaskCount ?? 0, _running?.AgentCount ?? 0);
    public string HeaderRunningToolTip => Strings.Get(_chat.HasBackgroundActivity ? "Chat_BackgroundActivityTooltip" : "ChatHeader_JumpToLive");
    public IEnumerable HeaderRunningAgents { get; private set; } = Array.Empty<AgentFace>();
    public bool HasRunningSubagents => _running is { AgentCount: > 0 };
    public bool HasRunningCommands => _running?.HasCommands == true;

    public string BackgroundActivityText => HeaderWords.RunningSince(
        RunningSessionActivities.Count == 0 ? null : RunningSessionActivities.Min(static task => task.StartedAt), DateTimeOffset.UtcNow);
    public ObservableCollection<RunningTaskViewModel> RunningSessionActivities { get; } = [];
    IEnumerable IRunningWork.RunningSessionActivities => RunningSessionActivities;
    public bool HasRunningSessionActivities => RunningSessionActivities.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBackgroundActivityNotice))]
    private string? _backgroundActivityNotice;
    public bool HasBackgroundActivityNotice => !string.IsNullOrEmpty(BackgroundActivityNotice);
    public ICommand StopGenerationCommand => _chat.StopCommand;

    internal void ApplyRunning(RemoteRunningSummary? running)
    {
        var faces = running?.Faces?.Select(static face => new AgentFace(face.Initial, face.Accent)).ToList() ?? [];
        if (_running?.TaskCount == running?.TaskCount && _running?.AgentCount == running?.AgentCount
            && _running?.HasCommands == running?.HasCommands && HeaderRunningAgents.Cast<AgentFace>().SequenceEqual(faces))
            return;

        _running = running;
        HeaderRunningAgents = faces;
        OnPropertyChanged(nameof(HeaderRunningAgents));
        NotifyRunning();
    }

    private void NotifyRunning()
    {
        OnPropertyChanged(nameof(ShowHeaderRunning));
        OnPropertyChanged(nameof(HeaderRunningText));
        OnPropertyChanged(nameof(HeaderRunningToolTip));
        OnPropertyChanged(nameof(HasRunningSubagents));
        OnPropertyChanged(nameof(HasRunningCommands));
    }

    /// <summary>The card that lists what runs is in view, or no longer.</summary>
    internal void SetRunningOpen(bool isOpen)
    {
        if (!isOpen || !CanAsk)
        {
            _runningCard.Close();
            return;
        }

        if (RunningSessionActivities.Count == 0)
            BackgroundActivityNotice = Strings.Get("Chat_BackgroundActivityLoading");
        _runningCard.Open();
    }

    /// <summary>A task was opened: its output is asked for at once instead of with the next look.</summary>
    internal void ReadOpenedTask()
    {
        if (_runningCard.IsOpen)
            _runningCard.Open();
    }

    private async Task<bool> ReadRunningAsync(CancellationToken cancellationToken)
    {
        var open = RunningSessionActivities.Where(static task => task.IsExpanded).Select(static task => task.Id).ToList();
        var details = await AskAsync(RemoteChatDetails.RunningPart, cancellationToken, open: open);
        if (cancellationToken.IsCancellationRequested)
            return false;
        // A look that failed leaves what is listed, and the next one may not.
        if (details?.Running is not { } tasks)
            return true;

        for (var i = RunningSessionActivities.Count - 1; i >= 0; i--)
        {
            if (tasks.All(task => task.Id != RunningSessionActivities[i].Id))
                RunningSessionActivities.RemoveAt(i);
        }

        for (var i = 0; i < tasks.Count; i++)
        {
            var known = RunningSessionActivities.FirstOrDefault(task => task.Id == tasks[i].Id);
            if (known is null)
                RunningSessionActivities.Insert(i, new RunningTaskViewModel(this, tasks[i]));
            else
            {
                known.Update(tasks[i]);
                if (RunningSessionActivities.IndexOf(known) is var at && at != i)
                    RunningSessionActivities.Move(at, i);
            }
        }

        BackgroundActivityNotice = details.RunningNotice;
        OnPropertyChanged(nameof(HasRunningSessionActivities));
        OnPropertyChanged(nameof(BackgroundActivityText));
        return true;
    }

    /// <summary>Opens what the first agent at work is doing.</summary>
    internal void OpenAgentAtWork() =>
        _chat.Agents.FirstOrDefault(static agent => agent.Status == StrataAiToolCallStatus.InProgress)?.OpenRunCommand?.Execute(null);

    internal bool CanOpenAgent(string? id) => id is not null && _chat.FindAgent(id) is not null;

    internal void OpenAgent(string id)
    {
        if (_chat.FindAgent(id) is not { } agent)
            return;
        RunningListClosing?.Invoke();
        agent.OpenRunCommand?.Execute(null);
    }

    /// <summary>The list of what runs gets out of the way: an agent's own work opens, or nothing runs any more.</summary>
    internal event Action? RunningListClosing;

    // ── Where it works ──────────────────────────────────────────────────────

    private RemoteCheckout? _checkout;
    private CancellationTokenSource? _checkoutRead;
    private bool _followsCheckout;
    private Guid? _newChatProject;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GitChangesLabel))]
    private bool _isRefreshingGitStatus;

    /// <summary>The chat works in a repository on the PC.</summary>
    public bool ShowHeaderCheckout => _checkout is not null && _chat.HasChat;
    public string GitBranchLabel => string.IsNullOrWhiteSpace(_checkout?.Branch) ? "Git" : _checkout.Branch;
    public string? GitFolderName => _checkout?.Folder;
    public bool IsWorktreeMode => _checkout?.IsWorktree == true || IsWorktreePending;
    public string GitCheckoutModeLabel => HeaderWords.Checkout(IsWorktreeMode);
    public bool IsChatVisible => _chat.HasChat;

    /// <summary>A new chat in a repository chooses its checkout on the composer in a desktop's window. A phone has a sheet for it.</summary>
    public bool ShowComposerCheckout => _chat.ShowsLikePc && !_chat.HasChat && _chat.CanChooseWorktree;
    public bool IsWorktreePending => !_chat.HasChat && _chat.UseWorktree;
    public string GitLocalChoiceDescription => _checkout is { ChangedFiles: > 0 and var files }
        ? Strings.Get("Git_LocalChoiceChanges", HeaderWords.Changes(files))
        : Strings.Get("Git_LocalChoice");
    ICommand INewChatCheckout.ShowGitChangesCommand => _chat.OpenGitChangesCommand;
    public ICommand UseLocalCheckoutCommand => _chat.SelectLocalWorkspaceCommand;
    public ICommand UseNewWorktreeCommand => _chat.SelectNewWorktreeCommand;
    public string GitChangesLabel => IsRefreshingGitStatus ? Strings.Get("Git_Refreshing") : HeaderWords.Changes(_checkout?.ChangedFiles ?? 0);
    public IChangeTotals? WorkspaceGit => _checkout is { ChangedFiles: > 0 } changed
        ? new ChangeTotals(changed.ChangedFiles, changed.LinesAdded, changed.LinesRemoved)
        : null;
    public bool ShowCheckoutChanges => _checkout is { ChangedFiles: > 0 } && !IsWorktreePending;
    public string? CheckoutPath => _checkout?.Path;

    /// <summary>
    /// A desktop's window shows the checkout as soon as the chat is open, and again after each reply. A phone asks when
    /// it is looked at.
    /// </summary>
    internal void FollowCheckout()
    {
        if (_followsCheckout || !_chat.ShowsLikePc || !_chat.IsConnected || !CanAsk
            || _chat.HasPendingProjectSelection || !_chat.WorksInRepository)
            return;
        _followsCheckout = true;
        _ = RefreshGitStatusAsync();
    }

    // The PC can be asked again, and what it was asked before the connection went may never have come. An open chat's
    // status, which arrives next, leads to its checkout.
    private void AskForCheckoutAgain()
    {
        _followsCheckout = false;
        if (_chat.IsConnected && _newChatProject is not null)
            _ = RefreshGitStatusAsync();
    }

    // A new chat has nothing to ask about yet but its project's folder.
    private void FollowNewChatCheckout()
    {
        var project = ShowComposerCheckout && Guid.TryParse(_chat.ProjectValue, out var id) ? id : (Guid?)null;
        if (_newChatProject == project)
            return;
        _newChatProject = project;
        if (project is not null)
            _ = RefreshGitStatusAsync();
        else if (!_chat.HasChat)
            ResetCheckout();
    }

    /// <summary>Asks where the chat works and what changed there. A chat that isn't a coding project's works nowhere.</summary>
    [RelayCommand]
    internal async Task RefreshGitStatusAsync()
    {
        _checkoutRead?.Cancel();
        var newChatProject = _chat.HasChat ? null : _newChatProject;
        if (_source is null || newChatProject is null && (!CanAsk || !_chat.WorksInRepository))
        {
            ResetCheckout();
            return;
        }

        using var read = _checkoutRead = new CancellationTokenSource();
        IsRefreshingGitStatus = _checkout is not null;
        try
        {
            var checkout = newChatProject is { } project
                ? await _source.GetProjectCheckoutAsync(project, read.Token)
                : await AskAsync(RemoteChatDetails.CheckoutPart, read.Token) is { } details ? details.Checkout : _checkout;
            if (read.IsCancellationRequested)
                return;
            _checkout = checkout;
            NotifyCheckout();
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_checkoutRead, read))
            {
                _checkoutRead = null;
                IsRefreshingGitStatus = false;
            }
        }
    }

    private void ResetCheckout()
    {
        _followsCheckout = false;
        _newChatProject = null;
        _checkoutRead?.Cancel();
        _checkoutRead = null;
        IsRefreshingGitStatus = false;
        if (_checkout is null)
            return;
        _checkout = null;
        NotifyCheckout();
    }

    private void NotifyCheckout()
    {
        OnPropertyChanged(nameof(ShowHeaderCheckout));
        OnPropertyChanged(nameof(IsWorktreePending));
        OnPropertyChanged(nameof(GitLocalChoiceDescription));
        OnPropertyChanged(nameof(GitBranchLabel));
        OnPropertyChanged(nameof(GitFolderName));
        OnPropertyChanged(nameof(IsWorktreeMode));
        OnPropertyChanged(nameof(GitCheckoutModeLabel));
        OnPropertyChanged(nameof(GitChangesLabel));
        OnPropertyChanged(nameof(WorkspaceGit));
        OnPropertyChanged(nameof(ShowCheckoutChanges));
    }
}

/// <summary>A command, an agent or another task that still runs on the PC, as its row shows it.</summary>
public sealed partial class RunningTaskViewModel : ObservableObject, IRunningTask
{
    private readonly ChatHeaderViewModel _header;
    private RemoteRunningTask _task;
    private RunningAgentViewModel? _agent;

    internal RunningTaskViewModel(ChatHeaderViewModel header, RemoteRunningTask task)
    {
        _header = header;
        _task = task;
        Update(task);
    }

    public string Id => _task.Id;
    public object Presented => (object?)_agent ?? this;
    public string Title => _task.Title;
    public string Owner => _task.Owner;
    public string Initial => _task.Initial;
    public int AccentIndex => _task.Accent;
    public bool IsCommand => _task.Kind == RemoteRunningKind.Command;
    public string Detail => _task.Detail ?? "";
    public string? Activity => _task.Activity;
    public DateTimeOffset StartedAt => _task.StartedAt;
    public double ProgressValue => _task.Progress ?? -1;
    public bool CanExpand => _agent is null && _task.HasOutput;
    public string? Output => _task.Output;
    ICommand IRunningTask.ActivateCommand => ActivateCommand;

    [ObservableProperty] private bool _isExpanded;

    internal void Update(RemoteRunningTask task)
    {
        // Only a task that is open brings its output.
        task.Output ??= _task.Output;
        _task = task;
        if (task.Agent is not { } line || !_header.CanOpenAgent(line.Id))
            _agent = null;
        else if (_agent is null)
            _agent = new RunningAgentViewModel(task);
        else
            _agent.Update(task);
        if (!CanExpand)
            IsExpanded = false;
        OnPropertyChanged(string.Empty);
        ActivateCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Opens the agent's own work, or shows and hides the newest output.</summary>
    [RelayCommand(CanExecute = nameof(CanActivate))]
    private void Activate()
    {
        if (_task.Agent is { } line && _agent is not null)
        {
            _header.OpenAgent(line.Id);
            return;
        }

        IsExpanded = !IsExpanded;
        if (IsExpanded)
            _header.ReadOpenedTask();
    }

    private bool CanActivate() => _agent is not null || CanExpand;
}

/// <summary>An agent at work that has its own line in the chat.</summary>
public sealed class RunningAgentViewModel : ObservableObject, IRunningAgent
{
    private RemoteRunningTask _task;

    internal RunningAgentViewModel(RemoteRunningTask task) => _task = task;

    private RemoteAgentRun Line => _task.Agent!;

    public string DisplayName => Line.Name;
    public string Title => Line.Title;
    public string Initial => Line.Initial;
    public int AccentIndex => Line.Accent;
    public StrataAiToolCallStatus Status =>
        Enum.TryParse<StrataAiToolCallStatus>(Line.Status, out var status) ? status : StrataAiToolCallStatus.Completed;
    public string StatusText => Line.StatusText;
    public double DurationMs => Line.DurationMs ?? 0;
    public DateTimeOffset? StartedAt => Line.StartedAt;
    public string? ModelDisplayName => _task.Detail;
    public string? LatestActivityText => _task.Activity;
    public double ProgressValue => _task.Progress ?? -1;
    public ICommand? OpenRunCommand => null;

    internal void Update(RemoteRunningTask task)
    {
        _task = task;
        OnPropertyChanged(string.Empty);
    }
}

/// <summary>An agent on a pill: the letter and the colour that stand for its kind.</summary>
public sealed record AgentFace(string Initial, int AccentIndex) : IAgentFace;

/// <summary>How much changed in a checkout on the PC.</summary>
public sealed record ChangeTotals(int Files, int Added, int Removed) : IChangeTotals
{
    public string TotalFilesLabel => HeaderWords.FilesChanged(Files);
    public bool HasTotalStats => Added > 0 || Removed > 0;
    public string TotalAddedLabel => FormattableString.Invariant($"+{Added}");
    public string TotalRemovedLabel => FormattableString.Invariant($"−{Removed}");
}
