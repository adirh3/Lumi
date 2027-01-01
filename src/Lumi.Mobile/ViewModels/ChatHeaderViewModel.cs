using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Remote.Protocol;
using Lumi.UI;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>Tells what a chat's header and its Workspace open.</summary>
public interface IRemoteChatDetailsSink
{
    /// <summary>The PC sums up what runs in a chat, and tells what its header opens.</summary>
    bool SupportsChatHeader { get; }

    /// <summary>One part of <see cref="RemoteChatDetails"/>. Null when it can't be read.</summary>
    Task<RemoteChatDetails?> GetChatDetailsAsync(
        Guid chatId, string part, bool refresh, IReadOnlyCollection<string> openTasks, CancellationToken cancellationToken);

    /// <summary>Where a new chat in a project would work. Null when it can't be read.</summary>
    Task<RemoteCheckout?> GetProjectCheckoutAsync(Guid projectId, CancellationToken cancellationToken) =>
        Task.FromResult<RemoteCheckout?>(null);

    /// <summary>The PC lists a chat's Workspace.</summary>
    bool SupportsWorkspace => false;

    /// <summary>
    /// A chat's Workspace (<see cref="RemoteChatDetails.WorkspacePart"/>), of which this device has the version
    /// <paramref name="known"/>, or what one of its rows opens, by the <paramref name="item"/> the PC knows it as. Null when it
    /// can't be read.
    /// </summary>
    Task<RemoteChatDetails?> GetWorkspaceAsync(
        Guid chatId, string part, string? item, string? known, CancellationToken cancellationToken) =>
        Task.FromResult<RemoteChatDetails?>(null);
}

/// <summary>
/// The open chat's header, as the desktop's: who the chat is, how full its context window is, what runs in it and where
/// it works. The pills show what the chat's status brings; what a card adds is read while the card is open, and no longer.
/// </summary>
public sealed partial class ChatHeaderViewModel : ObservableObject, IChatFacts, IContextWindow, IRunningWork, INewChatCheckout
{
    private readonly MobileChatViewModel _chat;
    private readonly IRemoteChatDetailsSink? _source;

    internal ChatHeaderViewModel(MobileChatViewModel chat, IRemoteChatDetailsSink? source)
    {
        _chat = chat;
        _source = source;
        _contextCard = new(ReadContextAsync);
        _runningCard = new(ReadRunningAsync);
        chat.PropertyChanged += OnChatChanged;
        chat.StopCommand.CanExecuteChanged += (_, _) => OnPropertyChanged(nameof(StopGenerationCommand));
    }

    /// <summary>How long a card waits before it asks again.</summary>
    internal static TimeSpan AskAgainAfter { get; set; } = TimeSpan.FromSeconds(2);

    private bool CanAsk => _source?.SupportsChatHeader == true && _chat.HasChat;

    private Task<RemoteChatDetails?> AskAsync(
        string part, CancellationToken cancellationToken, bool refresh = false, IReadOnlyCollection<string>? open = null) =>
        _source!.GetChatDetailsAsync(_chat.ChatId, part, refresh, open ?? [], cancellationToken);

    /// <summary>The app left the screen, or is back on it. A card asks only while it can be seen.</summary>
    internal void SetAppActive(bool isActive)
    {
        foreach (var card in new[] { _contextCard, _runningCard })
        {
            if (isActive)
                card.Resume();
            else
                card.Suspend();
        }
    }

    /// <summary>Another chat is open: nothing read for the one before is shown for it.</summary>
    internal void Reset()
    {
        _contextCard.Close();
        _runningCard.Close();
        _facts = null;
        _context = null;
        ContextDetailsError = null;
        _running = null;
        RunningSessionActivities.Clear();
        BackgroundActivityNotice = null;
        ResetCheckout();
        OnPropertyChanged(string.Empty);
    }

    private void OnChatChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MobileChatViewModel.Title):
                OnPropertyChanged(nameof(CurrentChatTitle));
                break;
            case nameof(MobileChatViewModel.ProjectName) or nameof(MobileChatViewModel.ProjectValue):
                if (e.PropertyName == nameof(MobileChatViewModel.ProjectValue) && _chat.HasChat)
                    ResetCheckout();
                OnPropertyChanged(nameof(ProjectBadgeText));
                OnPropertyChanged(nameof(HeaderMark));
                break;
            case nameof(MobileChatViewModel.IsConnected):
                AskForCheckoutAgain();
                break;
            case nameof(MobileChatViewModel.HasChat) when _newChatProject is not null:
                // It started where it said it would. A new worktree has a branch of its own, which isn't known yet.
                if (_chat.UseWorktree)
                    ResetCheckout();
                _newChatProject = null;
                NotifyCheckout();
                break;
            case nameof(MobileChatViewModel.UseWorktree):
                NotifyCheckout();
                break;
            case nameof(MobileChatViewModel.CanChooseWorktree):
                OnPropertyChanged(nameof(ShowComposerCheckout));
                FollowNewChatCheckout();
                break;
            case nameof(MobileChatViewModel.AgentName) or nameof(MobileChatViewModel.AgentGlyph):
                OnPropertyChanged(nameof(AgentBadgeText));
                OnPropertyChanged(nameof(SelectedAgentGlyph));
                OnPropertyChanged(nameof(HeaderMark));
                break;
            case nameof(MobileChatViewModel.ModelDisplayName):
                OnPropertyChanged(nameof(HeaderModelText));
                OnPropertyChanged(nameof(ContextModelDisplay));
                break;
            case nameof(MobileChatViewModel.IsWorking):
                OnPropertyChanged(nameof(IsBusy));
                NotifyContextActions();
                // A reply may have changed files.
                if (!_chat.IsWorking && _followsCheckout)
                    _ = RefreshGitStatusAsync();
                break;
            case nameof(MobileChatViewModel.HasBackgroundActivity):
                if (!_chat.HasBackgroundActivity)
                    RunningListClosing?.Invoke();
                NotifyRunning();
                NotifyContextActions();
                break;
            case nameof(MobileChatViewModel.StatusText):
                OnPropertyChanged(nameof(HeaderActivityText));
                break;
            case nameof(MobileChatViewModel.ContextCurrentTokens) or nameof(MobileChatViewModel.ContextTokenLimit)
                or nameof(MobileChatViewModel.TotalRawMessageCount):
                NotifyContext();
                break;
            case nameof(MobileChatViewModel.ContextWindowTier):
                OnPropertyChanged(nameof(ContextDetailsTierDisplay));
                break;
            case nameof(MobileChatViewModel.SessionCost):
                OnPropertyChanged(nameof(SessionCostDisplay));
                break;
            case nameof(MobileChatViewModel.CopilotUsage):
                OnPropertyChanged(nameof(ShowsCopilotCreditUsage));
                OnPropertyChanged(nameof(CopilotCreditsDisplay));
                OnPropertyChanged(nameof(CopilotCreditUsageDetail));
                break;
        }
    }

    // ── Who the chat is ─────────────────────────────────────────────────────

    private RemoteChatFacts? _facts;

    public string? CurrentChatTitle => _chat.HasChat && !string.IsNullOrWhiteSpace(_chat.Title) ? _chat.Title : Strings.Get("NewChat");
    public ChatMark? HeaderMark => ChatMark.Create(
        Guid.TryParse(_chat.ProjectValue, out var projectId) ? projectId : null,
        _chat.ProjectName,
        _chat.AgentName,
        // The glyph the phone gives an agent without one of its own.
        _chat.AgentGlyph == "◉" ? null : _chat.AgentGlyph);
    public string? ProjectBadgeText => _chat.ProjectName;
    public bool IsBusy => _chat.IsWorking;
    public string? AgentBadgeText => _chat.AgentName;
    public string? SelectedAgentGlyph => _chat.AgentGlyph;
    public string? HeaderModelText => _chat.Model is { Length: > 0 } ? _chat.ModelDisplayName : null;
    public string? HeaderDetailsText => _facts is { } facts
        ? HeaderWords.Details(facts.CreatedAt, facts.MessageCount, facts.FileCount, DateTimeOffset.Now)
        : null;

    /// <summary>What Lumi is doing right now, while the live step is scrolled out of view.</summary>
    public string HeaderActivityText =>
        _chat.LiveActivityLabel ?? (string.IsNullOrWhiteSpace(_chat.StatusText) ? Strings.Get("WorkingEllipsis") : _chat.StatusText);

    internal void NotifyLiveActivity() => OnPropertyChanged(nameof(HeaderActivityText));

    /// <summary>The chat's menu opened: asks what it says about the chat.</summary>
    internal async Task ReadFactsAsync()
    {
        OnPropertyChanged(nameof(HeaderDetailsText));
        var chatId = _chat.ChatId;
        if (!CanAsk || await AskAsync(RemoteChatDetails.FactsPart, CancellationToken.None) is not { Facts: { } facts } || _chat.ChatId != chatId)
            return;
        _facts = facts;
        OnPropertyChanged(nameof(HeaderDetailsText));
    }

    // ── How full its context window is ──────────────────────────────────────

    private readonly OpenCard _contextCard;
    private RemoteContextWindow? _context;
    private bool _refreshesContext;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsContextPanelBusy), nameof(CanRefreshContextDetails), nameof(CanCompactContext))]
    private bool _isReadingContext;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasContextDetailsError))]
    private string? _contextDetailsError;

    /// <summary>The chat has said something, so its ring has a place, even before its first count.</summary>
    public bool HasTokenUsage => _chat.HasContextUsage || _chat is { HasChat: true, TotalRawMessageCount: > 0 };
    public string ContextRingToolTip => ContextWindowWords.RingTip(_chat.ContextCurrentTokens, _chat.ContextTokenLimit);
    public int ContextUsagePercent => ContextWindowWords.Percent(_chat.ContextCurrentTokens, _chat.ContextTokenLimit);
    public double ContextUsageSweep => ContextWindowWords.Sweep(_chat.ContextCurrentTokens, _chat.ContextTokenLimit);
    public bool IsContextUsageHigh => ContextWindowWords.IsHigh(_chat.ContextCurrentTokens, _chat.ContextTokenLimit);
    public string? ContextModelDisplay => _context?.Model ?? HeaderModelText;
    // The PC names the tier in its own language.
    public string ContextDetailsTierDisplay => _chat.ContextWindowTier is { Length: > 0 } tier
        ? MobileChatViewModel.ContextDisplay(tier) : ContextWindowWords.Tier(isLong: false);
    public string ContextHealthDisplay =>
        ContextWindowWords.Health(_chat.ContextCurrentTokens, _chat.ContextTokenLimit, _context?.CompactionThreshold ?? 0);
    public string TokenUsageSummary => _chat.HasContextUsage ? $"{ContextUsagePercent}%" : Strings.Get("ContextWindow");
    public string ContextUsageDetailDisplay => ContextWindowWords.Used(_chat.ContextCurrentTokens, _chat.ContextTokenLimit);
    public string ContextRemainingDisplay => ContextWindowWords.Remaining(_chat.ContextCurrentTokens, _chat.ContextTokenLimit);
    public bool HasContextCompactionThreshold => _context is { CompactionThreshold: > 0 };
    public string ContextCompactionHeadroomDisplay =>
        ContextWindowWords.Headroom(_chat.ContextCurrentTokens, _context?.CompactionThreshold ?? 0);

    public IEnumerable ContextBreakdownItems => HasContextBreakdown
        ? ContextWindowWords.Breakdown(_context!.InstructionTokens, _context.ConversationTokens, _context.ToolTokens)
        : [];
    public bool HasContextBreakdown => _context is { } context && context.InstructionTokens + context.ConversationTokens + context.ToolTokens > 0;
    public bool IsContextPanelBusy => IsReadingContext || _context?.IsBusy == true;
    public bool HasContextDetailsError => !string.IsNullOrWhiteSpace(ContextDetailsError);
    public bool HasContextLastCompactionDisplay => !string.IsNullOrWhiteSpace(ContextLastCompactionDisplay);
    public string? ContextLastCompactionDisplay => _context?.LastCompaction;

    public string? SessionCostDisplay => ContextWindowWords.Cost(_chat.SessionCost);
    public bool ShowsCopilotCreditUsage => _chat.ShowsCopilotUsage;
    public string? CopilotCreditsDisplay => _chat.CopilotCreditsDisplay;
    public string CopilotCreditUsageDetail => _chat.CopilotUsageDetail;

    public bool CanRefreshContextDetails => _context?.CanRefresh == true && !IsContextPanelBusy && !_chat.IsWorking;
    public bool CanCompactContext =>
        _context?.CanCompact == true && !IsContextPanelBusy && !_chat.IsWorking && !_chat.HasBackgroundActivity;
    ICommand IContextWindow.RefreshContextDetailsCommand => RefreshContextDetailsCommand;
    ICommand IContextWindow.CompactContextCommand => CompactContextCommand;

    /// <summary>The context card is in view, or no longer.</summary>
    internal void SetContextOpen(bool isOpen)
    {
        if (isOpen && CanAsk)
            _contextCard.Open();
        else
            _contextCard.Close();
    }

    [RelayCommand]
    private void RefreshContextDetails()
    {
        _refreshesContext = true;
        _contextCard.Open();
    }

    [RelayCommand]
    private async Task CompactContextAsync()
    {
        if (!CanCompactContext || _context is not { } context)
            return;

        ContextDetailsError = null;
        context.IsBusy = true;
        NotifyContextActions();
        var error = await _chat.CompactContextAsync();
        if (!_contextCard.IsOpen || !ReferenceEquals(_context, context))
            return;
        if (error is null)
        {
            _contextCard.Open(askFirst: false);
            return;
        }

        context.IsBusy = false;
        ContextDetailsError = error;
        NotifyContextActions();
    }

    /// <summary>Asks the PC, and again while its session still answers or the chat is being compacted.</summary>
    private async Task<bool> ReadContextAsync(CancellationToken cancellationToken)
    {
        var refresh = _refreshesContext;
        _refreshesContext = false;
        IsReadingContext = true;
        try
        {
            var details = await AskAsync(RemoteChatDetails.ContextPart, cancellationToken, refresh);
            if (cancellationToken.IsCancellationRequested)
                return false;
            if (details?.Context is not { } context)
            {
                if (_context is { } known)
                    known.IsBusy = false;
                ContextDetailsError = Strings.Get("ActivityDetailsFailed");
                return false;
            }

            _context = context;
            ContextDetailsError = context.Error;
            if (context is { CurrentTokens: > 0, TokenLimit: > 0 })
            {
                _chat.ContextCurrentTokens = context.CurrentTokens;
                _chat.ContextTokenLimit = context.TokenLimit;
            }
            return context.IsBusy;
        }
        finally
        {
            IsReadingContext = false;
            NotifyContext();
        }
    }

    private void NotifyContext()
    {
        OnPropertyChanged(nameof(HasTokenUsage));
        OnPropertyChanged(nameof(ContextRingToolTip));
        OnPropertyChanged(nameof(ContextUsagePercent));
        OnPropertyChanged(nameof(ContextUsageSweep));
        OnPropertyChanged(nameof(IsContextUsageHigh));
        OnPropertyChanged(nameof(ContextModelDisplay));
        OnPropertyChanged(nameof(ContextHealthDisplay));
        OnPropertyChanged(nameof(TokenUsageSummary));
        OnPropertyChanged(nameof(ContextUsageDetailDisplay));
        OnPropertyChanged(nameof(ContextRemainingDisplay));
        OnPropertyChanged(nameof(HasContextCompactionThreshold));
        OnPropertyChanged(nameof(ContextCompactionHeadroomDisplay));
        OnPropertyChanged(nameof(ContextBreakdownItems));
        OnPropertyChanged(nameof(HasContextBreakdown));
        OnPropertyChanged(nameof(HasContextLastCompactionDisplay));
        OnPropertyChanged(nameof(ContextLastCompactionDisplay));
        NotifyContextActions();
    }

    private void NotifyContextActions()
    {
        OnPropertyChanged(nameof(IsContextPanelBusy));
        OnPropertyChanged(nameof(CanRefreshContextDetails));
        OnPropertyChanged(nameof(CanCompactContext));
    }
}

/// <summary>Asks for what a card shows while it is open, again after a pause for as long as the answer says so.</summary>
internal sealed class OpenCard(Func<CancellationToken, Task<bool>> read, Func<TimeSpan>? pause = null)
{
    private CancellationTokenSource? _open;
    private bool _isSuspended;

    private TimeSpan Pause => pause?.Invoke() ?? ChatHeaderViewModel.AskAgainAfter;

    // A card can still be on screen after the PC has finished answering it.
    public bool IsOpen { get; private set; }

    /// <summary>Asks at once, also when it was open already. <paramref name="askFirst"/> false waits first.</summary>
    public async void Open(bool askFirst = true)
    {
        Close();
        IsOpen = true;
        using var open = _open = new CancellationTokenSource();
        try
        {
            if (!askFirst)
                await Task.Delay(ChatHeaderViewModel.AskAgainAfter, open.Token);
            // The delay may already have completed when the card closes, before its continuation runs.
            while (!open.IsCancellationRequested && await TryReadAsync(open.Token))
                await Task.Delay(Pause, open.Token);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_open, open))
                _open = null;
        }
    }

    /// <summary>What it shows may have changed: asks at once, if it is open.</summary>
    public void AskAgain()
    {
        if (IsOpen)
            Open();
    }

    // A read lost along with its connection is made again: the card is still open.
    private async Task<bool> TryReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await read(cancellationToken);
        }
        catch (ObjectDisposedException)
        {
            // The app is closing.
            return false;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Trace.TraceWarning($"[Mobile] What a card shows couldn't be read: {ex.Message}");
            return true;
        }
    }

    public void Close()
    {
        IsOpen = false;
        _isSuspended = false;
        _open?.Cancel();
        _open = null;
    }

    /// <summary>Asks no more until <see cref="Resume"/>.</summary>
    public void Suspend()
    {
        var wasOpen = IsOpen || _isSuspended;
        Close();
        _isSuspended = wasOpen;
    }

    /// <summary>Goes on as before, after the pause, since the connection may only just be coming back.</summary>
    public void Resume()
    {
        if (_isSuspended)
            Open(askFirst: false);
    }
}
