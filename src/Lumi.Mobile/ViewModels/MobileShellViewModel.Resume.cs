using Avalonia.Threading;
using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

public sealed partial class MobileShellViewModel
{
    private IDisposable? _resumeSave;
    private MobileResumeState? _savedResume;
    private Dictionary<Guid, string>? _recoveryDrafts;
    private Dictionary<Guid, RemoteChatReference[]>? _recoveryChatReferences;
    private MobileResumePosition? _resumePosition;
    private bool _restoringViewport;
    private int? _resumeTranscriptEnd;
    private bool _resumeStarted;

    /// <summary>The app reopens where it was left, with its drafts.</summary>
    internal bool KeepsResume => _store.ResumeStore is not null;
    /// <summary>The user can return to this session, in a restarted app or from another computer, so it tracks what they are reading.</summary>
    internal bool KeepsReadingPosition => KeepsResume || Hub is not null;
    internal bool RecoverToChatList { get; init; }
    internal bool HasRestoredTranscriptOffset => _restoringViewport && !_resumeTranscriptEnd.HasValue;

    /// <summary>
    /// The first screen: where the user left off, filled from the phone's copy, before the PC is even asked.
    /// </summary>
    public void ShowStartupSurface() =>
        ShowStartupSurface(IsPaired ? _store.ResumeStore?.LoadResume(_settings.Token) : null);

    private void ShowStartupSurface(MobileResumeState? saved)
    {
        FollowConnection();
        Chat.IsBeforeFirstConnection = IsPaired;
        ShowPhoneCopy();
        _savedResume = saved;
        _recoveryDrafts = saved?.RecoveryDrafts;
        _recoveryChatReferences = saved?.DraftChatReferences is { } references ? new(references) : null;
        // On a phone the picker sits over the list. Opening New chat from that list creates a new
        // blank surface, so restore the previous blank's text when it is revealed, not behind the list.
        var holdDraft = RecoverToChatList || (HasComputerPicker
            && saved is { Page: MobilePage.Chat, IsChatListOpen: true } && saved.ChatId == Guid.Empty && !CanDockDrawer);
        if (holdDraft && saved is { Draft.Length: > 0 })
        {
            _recoveryDrafts = _recoveryDrafts is null ? [] : new(_recoveryDrafts);
            _recoveryDrafts[saved.ChatId] = saved.Draft;
        }
        if (RecoverToChatList)
        {
            // Neither this checkpoint nor the desktop's active chat may select the failed transcript.
            _canAdoptDesktopActiveChat = false;
            if (IsPaired && IsSidebarCollapsed)
                YieldSidebar(collapsed: false);
            ShowLaunchHome();
        }
        else if (saved is null)
        {
            ShowLaunchHome();
        }
        else
        {
            _canAdoptDesktopActiveChat = false;
            var known = FindKnownChat(saved.ChatId);
            Chat.Reset(saved.ChatId, known?.Title ?? Strings.Get(saved.ChatId == Guid.Empty ? "NewChat" : "Chat"),
                known?.LastModelUsed, isLoading: saved.ChatId != Guid.Empty);
            PresentKnownCompanion(saved.ChatId);
            if (!holdDraft)
            {
                Chat.PromptText = saved.Draft ?? "";
                Chat.RestoreChatReferences(TakeRecoveryChatReferences(saved.ChatId));
            }
            ChatList.SelectedChatId = saved.ChatId;
            SearchChatList.SelectedChatId = saved.ChatId;
            if (saved.ChatId != Guid.Empty && saved.Position is { EndMessageIndex: > 0, Offset: >= 0 } position
                && double.IsFinite(position.Offset))
            {
                _resumePosition = position;
                _resumeTranscriptEnd = position.EndMessageIndex;
                _restoringViewport = true;
            }

            _isOpeningAtLaunch = true;
            try
            {
                if (saved.Page == MobilePage.Settings)
                {
                    SettingsSection = Enum.IsDefined(saved.SettingsSection)
                        ? saved.SettingsSection : SettingsSection.None;
                    Page = MobilePage.Settings;
                }
                else if (saved.Page == MobilePage.Library && Enum.IsDefined(saved.LibraryScope))
                {
                    Library.RequestScope(saved.LibraryScope);
                    Page = MobilePage.Library;
                }
                IsDrawerOpen = Page == MobilePage.Chat && saved.IsChatListOpen && !CanDockDrawer;
                FollowChatListVisibility();
            }
            finally
            {
                _isOpeningAtLaunch = false;
            }
            if (saved.ChatId != Guid.Empty)
                _ = ShowChatFromCopyAsync(saved.ChatId);
        }
        Chat.RestoreQueuedEdits(saved?.QueuedEdits);
        Chat.RestoreSteerEdits(saved?.SteerEdits);
        _resumeStarted = true;
        if (RecoverToChatList)
            SaveResumeState();
    }

    private (string Prompt, RemoteChatReference[] References)? TakeRecoveryDraft(Guid chatId)
    {
        if (_recoveryDrafts is not { } drafts || !drafts.TryGetValue(chatId, out var draft))
            return null;

        var remaining = new Dictionary<Guid, string>(drafts);
        remaining.Remove(chatId);
        _recoveryDrafts = remaining.Count == 0 ? null : remaining;
        return (draft, TakeRecoveryChatReferences(chatId));
    }

    private RemoteChatReference[] TakeRecoveryChatReferences(Guid chatId) =>
        _recoveryChatReferences?.Remove(chatId, out var references) == true ? references : [];

    internal void RememberTranscriptPosition(double offset, string? messageId, double pastMessage, bool isPinnedToBottom)
    {
        if (!KeepsReadingPosition || !CanReadChatTranscript || _restoringViewport
            || Chat.ChatId == Guid.Empty || Chat.WindowEndMessageIndex <= 0 || !double.IsFinite(offset))
            return;

        var position = Chat.IsLatestWindow && isPinnedToBottom ? null :
            new MobileResumePosition(Chat.WindowEndMessageIndex, Chat.IsLatestWindow, Math.Round(Math.Max(0, offset)),
                messageId, Math.Round(pastMessage));
        if (_resumePosition == position)
            return;
        _resumePosition = position;
        QueueResumeSave();
    }

    internal MobileResumePosition? TakeRestoredTranscriptPosition()
    {
        if (!HasRestoredTranscriptOffset || Chat.IsLoading)
            return null;
        _restoringViewport = false;
        return Chat.WindowEndMessageIndex == _resumePosition?.EndMessageIndex ? _resumePosition : null;
    }

    private void ResetResumedTranscript()
    {
        _resumePosition = null;
        _resumeTranscriptEnd = null;
        _restoringViewport = false;
    }

    private void QueueResumeSave()
    {
        if (KeepsResume && _resumeStarted && IsPaired && _resumeSave is null)
            _resumeSave = DispatcherTimer.RunOnce(SaveResumeState, TimeSpan.FromMilliseconds(200));
    }

    private void SaveResumeState() => TrySaveResumeState();

    private bool TrySaveResumeState()
    {
        _resumeSave?.Dispose();
        _resumeSave = null;
        if (!_resumeStarted || !IsPaired || _store.ResumeStore is not { } store)
            return false;

        var state = CaptureResume();
        if (state != _savedResume && !store.SaveResume(_settings.Token, state))
            return false;
        _savedResume = state;
        return true;
    }

    private MobileResumeState CaptureResume()
    {
        // What was written in other chats comes back with them, whether or not they were opened since the last start.
        var drafts = _recoveryDrafts is null ? [] : new Dictionary<Guid, string>(_recoveryDrafts);
        var references = _recoveryChatReferences is null ? [] : new Dictionary<Guid, RemoteChatReference[]>(_recoveryChatReferences);
        foreach (var parked in Chat.CaptureParkedDrafts())
        {
            drafts[parked.ChatId] = parked.Text;
            if (parked.References.Length > 0)
                references[parked.ChatId] = parked.References;
        }
        var draftReferences = Chat.CaptureChatReferences();
        if (draftReferences.Length > 0)
            references[Chat.ChatId] = draftReferences;
        return new MobileResumeState(
            Page == MobilePage.Search ? MobilePage.Chat : Page, Library.Scope, SettingsSection,
            Page == MobilePage.Search || IsDrawerOpen, Chat.ChatId, Chat.PromptText, _resumePosition,
            Chat.CaptureQueuedEdits(), drafts.Count > 0 ? drafts : null, references.Count > 0 ? references : null,
            Chat.CaptureSteerEdits());
    }
}
