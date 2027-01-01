using System.ComponentModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Remote.Protocol;
using Lumi.UI;
using Lumi.ViewModels;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>
/// A chat's Workspace away from its PC: the desktop's own overview, filled with what the PC lists. It asks while it is open,
/// also beneath a page it led to, and gets only the lists that changed. What it showed stays for the next time.
/// </summary>
public sealed partial class ChatWorkspaceViewModel : ObservableObject
{
    private readonly MobileChatViewModel _chat;
    private readonly IRemoteChatDetailsSink _source;
    private readonly OpenCard _card;
    private readonly Dictionary<WorkspaceCategory, Dictionary<object, object>> _rows = [];
    private int _rowLimit;
    private string? _version;
    private string? _pageVersion;
    private bool _isLive;

    /// <summary>The shared page in place of this chat's overview. Both use the same one open read.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(IsOverview))]
    private ChatWorkspacePage? _page;
    public bool IsOverview => Page is null;
    public string Title => Page?.Title ?? Strings.Get("Workspace_Title");

    [ObservableProperty] private string? _truncation;

    /// <summary>The PC has told what is in it. A new chat has nothing to ask for.</summary>
    [ObservableProperty] private bool _isRead;

    [ObservableProperty] private bool _isReading;

    /// <summary>In place of the overview: that it couldn't be read. It asks again by itself.</summary>
    [ObservableProperty] private string? _note;

    internal ChatWorkspaceViewModel(MobileChatViewModel chat, Guid chatId, IRemoteChatDetailsSink source)
    {
        _chat = chat;
        _source = source;
        ChatId = chatId;
        // Little changes in a quiet chat: a job may start in it, or its files change on the PC.
        _card = new(ReadAsync, () => ChatHeaderViewModel.AskAgainAfter * (_isLive ? 1 : 8));
        _isRead = chatId == Guid.Empty;
        Overview = new WorkspaceOverviewViewModel(OpenPage, hasAgentsPage: false) { Chat = chatId, StrategyPage = chat.StrategyPage };
    }

    public Guid ChatId { get; }
    public WorkspaceOverviewViewModel Overview { get; }

    public ICommand BackCommand => _chat.LeavePaneCommand;
    public ICommand CloseCommand => _chat.CloseWorkspaceCommand;
    public ICommand OpenStrategyCommand => _chat.OpenStrategyCommand;
    public ICommand OpenChatCommand => _chat.OpenParticipantCommand;
    public ICommand OpenFileCommand => _chat.OpenFilePreviewCommand;

    /// <summary>A finger uses it, rather than a mouse in a desktop window.</summary>
    public bool IsTouch => !_chat.ShowsLikePc;

    internal void SetOpen(bool isOpen)
    {
        _chat.PropertyChanged -= OnChatChanged;
        if (!isOpen)
        {
            _card.Close();
            return;
        }

        _chat.PropertyChanged += OnChatChanged;
        Overview.StrategyPage = _chat.StrategyPage;
        if (Page is not null && Page != _chat.StrategyPage)
            ShowPage(_chat.StrategyPage);
        ShowPlan();
        ShowBrowserFromChat();
        if (ChatId != Guid.Empty)
            _card.Open();
    }

    /// <summary>It can be seen, or no longer: the app left the screen, or another place covers the chat.</summary>
    internal void SetVisible(bool isVisible)
    {
        if (isVisible)
            _card.Resume();
        else
            _card.Suspend();
    }

    internal void ShowPage(ChatWorkspacePage? page)
    {
        if (Page == page)
            return;

        Page = page;
        _pageVersion = null;
        Truncation = Note = null;
        IsRead = page is null && _version is not null;
        _chat.WorkspacePageChanged();
        Refresh();
    }

    internal void Refresh() => _card.AskAgain();

    internal bool CanStepBack => Page is not null || Overview.HasSearch || Overview.Category != WorkspaceCategory.All;

    /// <summary>Back from a search, then from one kind to everything. False when it shows everything already.</summary>
    internal bool StepBack()
    {
        if (Page is not null)
        {
            ShowPage(null);
            return true;
        }
        if (!Overview.HasSearch)
            return Overview.ShowEverything();
        Overview.SearchText = "";
        return true;
    }

    private void OnChatChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MobileChatViewModel.PlanContent):
                ShowPlan();
                break;
            case nameof(MobileChatViewModel.HasBrowser) or nameof(MobileChatViewModel.AwaitsPc):
                ShowBrowserFromChat();
                break;
            case nameof(MobileChatViewModel.IsWorking) or nameof(MobileChatViewModel.IsConnected):
                if (!_chat.IsConnected)
                    ShowBrowserFromChat();
                _card.AskAgain();
                break;
        }
    }

    private void ShowPlan() => Overview.SetPlan(_chat.HasPlan ? Strings.LocalizeMobileTruncation(_chat.PlanContent) : null);

    private void ShowBrowserFromChat() => Overview.HasBrowser = _chat.HasBrowser && !_chat.AwaitsPc;

    private void OpenPage(WorkspaceCategory page, GitFileChangeViewModel? file)
    {
        switch (page)
        {
            case WorkspaceCategory.Plan:
                _chat.OpenPlanCommand.Execute(null);
                break;
            case WorkspaceCategory.Changes:
                _ = _chat.OpenGitChangesAsync(file?.RelativePath);
                break;
            case WorkspaceCategory.Browser when _chat.Workspace == this && Overview.HasBrowser:
                _chat.ShowLiveBrowser();
                break;
        }
    }

    // ── What the PC lists ──

    private async Task<bool> ReadAsync(CancellationToken cancellationToken)
    {
        IsReading = !IsRead && Note is null;
        try
        {
            var part = IsOverview ? RemoteChatDetails.WorkspacePart : RemoteChatDetails.StrategyPart;
            var details = await _source.GetWorkspaceAsync(ChatId, part, item: null, IsOverview ? _version : _pageVersion, cancellationToken);
            if (cancellationToken.IsCancellationRequested || details is null || details.ChatId != ChatId)
                return true;
            if (Page is not null)
            {
                // A participant can leave while this page covers the chat, which is not getting status frames.
                _chat.ApplyStrategy(details.Strategy?.Header, details.Strategy);
                if (details.Strategy is { } snapshot)
                {
                    _pageVersion = snapshot.Version;
                    _isLive = snapshot.Team?.ShowPauseControl ?? _isLive;
                    Truncation = snapshot.IsTruncated ? Strings.Get("MobileTruncationNotice") : null;
                    IsRead = true;
                }
            }
            else if (details.Workspace is { } listed)
                Show(listed);
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                IsReading = false;
                Note = IsRead ? null : Strings.Get("LibraryFullDetailsFailed");
            }
        }
        return true;
    }

    private void Show(RemoteWorkspace listed)
    {
        _version = listed.Version;
        _isLive = listed.IsLive;
        _rowLimit = Math.Min(listed.RowLimit, RemoteProtocol.WorkspaceRowLimit);

        // Beneath a Workspace that covers it, the chat gets no status that would tell it.
        if (listed.Plan is { } plan)
            _chat.PlanContent = plan;
        _chat.SetHasBrowser(listed.HasBrowser);
        // A full-screen Workspace gets its own live answer while the transcript underneath stays unconfirmed.
        Overview.HasBrowser = _chat.HasBrowser;
        _chat.ApplyStrategy(listed.Strategy);

        if (listed.Agents is not null)
            Overview.AgentsSummary = listed.AgentsSummary;
        Fill(Overview.Agents, listed.Agents, static run => run.Id, (run, shown) =>
        {
            (shown as AgentRunViewModel)?.Update(run);
            return shown ?? new AgentRunViewModel(run, run.MessageId?.ToString("N") ?? "", _chat.Work);
        });
        Fill(Overview.Jobs, listed.Jobs, static job => job,
            (job, shown) => shown ?? new WorkspaceJobViewModel(job, _chat.OpenWorkspaceJob));
        Fill(Overview.Files, listed.Files, static file => (file.MessageId, file.FileName, file.SizeText),
            (file, shown) => shown ?? new FileChipViewModel(file, OpenFile));
        Fill(Overview.Edits, listed.Edits, static edit => (edit.Id, edit.Operation, edit.LinesAdded, edit.LinesRemoved),
            (edit, shown) => shown ?? new FileChangeViewModel(edit, MessageSource.CommandFor(_chat.Work.OpenDiff, FileDiffSource.OfEdit(edit))));
        Fill(Overview.Skills, listed.Skills, static skill => skill,
            (skill, shown) => shown ?? new SkillChipViewModel(skill.Name, skill.Description, name => _ = OpenSkillAsync(name)));
        Fill(Overview.Links, listed.Links, static link => (link.Url, link.Title), SourceOf);
        Fill(Overview.Sources, listed.Sources, static source => (source.Url, source.Title), SourceOf);
        Fill(Overview.Messages, listed.Messages, static message => message,
            (message, shown) => shown ?? new(message with { SentAt = message.SentAt?.ToLocalTime() }, JumpTo(message.Id)));
        Fill(Overview.Activity, listed.Activity, static step => step,
            (step, shown) => shown ?? new(step.MessageId, KindOf(step), step.Title, JumpTo(step.MessageId)));

        if (listed.Git is { } git)
            ShowGit(git);

        Overview.Refresh();
        IsRead = true;

        IAnswerSource SourceOf(RemoteSource source, IAnswerSource? shown) => shown ?? new AnswerSourceViewModel(source, _chat.Messages.OpenPage);
        Action JumpTo(Guid messageId) => () => _chat.Messages.ShowMessage?.Invoke(messageId);
        static WorkspaceActivityKind KindOf(RemoteWorkspaceActivity step) =>
            Enum.TryParse<WorkspaceActivityKind>(step.Kind, out var kind) ? kind : WorkspaceActivityKind.Intent;
    }

    internal void ShowGit(RemoteGitChanges git) =>
        Overview.SetGit(git.Files.Count > 0 ? GitReviewViewModel.Summarize(git) : null);

    /// <summary>
    /// Fills a list the PC sent. A row that says what it said before stays the one it was, since it may be under a finger.
    /// </summary>
    /// <param name="listed">Null for a list that didn't change.</param>
    /// <param name="says">What tells a row from the others.</param>
    /// <param name="row">Makes one, given the one already shown for it, if any.</param>
    private void Fill<TListed, TRow>(
        WorkspaceSection<TRow> section, List<TListed>? listed, Func<TListed, object> says, Func<TListed, TRow?, TRow> row) where TRow : class
    {
        if (listed is null)
            return;

        var shown = _rows.GetValueOrDefault(section.Category) ?? [];
        var kept = _rows[section.Category] = [];
        var rows = new List<TRow>();
        foreach (var item in listed.Take(_rowLimit))
        {
            var key = says(item);
            shown.Remove(key, out var known);
            rows.Add(row(item, known as TRow));
            kept.TryAdd(key, rows[^1]);
        }
        section.SetItems(rows, isCut: listed.Count > _rowLimit);
    }

    // ── What its rows open ──

    private void OpenFile(RemoteAttachment file) =>
        _chat.OpenAttachmentPreview(file, Overview.Files.All.OfType<FileChipViewModel>().Select(static chip => chip.File));

    private async Task OpenSkillAsync(string name)
    {
        var page = _chat.OpenSkillPage(name);
        RemoteChatDetails? details = null;
        try
        {
            details = await _source.GetWorkspaceAsync(ChatId, RemoteChatDetails.SkillPart, name, known: null, CancellationToken.None);
        }
        finally
        {
            page.ShowSkill(details?.Skill);
        }
    }
}

/// <summary>A job attached to the chat, as the PC says it stands.</summary>
public sealed class WorkspaceJobViewModel(RemoteWorkspaceJob job, Action<RemoteWorkspaceJob> open) : ObservableObject, IWorkspaceJob
{
    public string Name => job.Name;
    public string Description => job.Description ?? "";
    public string MetaText => job.Meta ?? "";
    public bool IsRunning => job.IsRunning;
    public bool IsFailed => job.IsFailed;
    public bool IsActiveTile => job.IsActive;
    public ICommand OpenCommand { get; } = new RelayCommand(() => open(job));
}
