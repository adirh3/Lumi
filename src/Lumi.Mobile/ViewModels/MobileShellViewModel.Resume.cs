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

    internal bool KeepsWebAppResume => _store is IMobileResumeStore;
    internal bool RecoverToChatList { get; init; }
    internal bool HasRestoredTranscriptOffset => _restoringViewport && !_resumeTranscriptEnd.HasValue;

    internal void ShowStartupSurface()
    {
        var saved = IsPaired ? (_store as IMobileResumeStore)?.LoadResume(_settings.Token) : null;
        _savedResume = saved;
        _recoveryDrafts = saved?.RecoveryDrafts;
        _recoveryChatReferences = saved?.DraftChatReferences is { } references ? new(references) : null;
        if (RecoverToChatList)
        {
            // Neither this checkpoint nor the desktop's active chat may select the failed transcript.
            _canAdoptDesktopActiveChat = false;
            if (saved is { Draft.Length: > 0 })
            {
                _recoveryDrafts = _recoveryDrafts is null ? [] : new(_recoveryDrafts);
                _recoveryDrafts[saved.ChatId] = saved.Draft;
            }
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
            Chat.Reset(saved.ChatId, Strings.Get(saved.ChatId == Guid.Empty ? "NewChat" : "Chat"),
                isLoading: saved.ChatId != Guid.Empty);
            Chat.PromptText = saved.Draft ?? "";
            Chat.RestoreChatReferences(TakeRecoveryChatReferences(saved.ChatId));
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

    internal void RememberTranscriptPosition(double offset, bool isPinnedToBottom)
    {
        if (!KeepsWebAppResume || !CanReadChatTranscript || _restoringViewport
            || Chat.ChatId == Guid.Empty || Chat.WindowEndMessageIndex <= 0 || !double.IsFinite(offset))
            return;

        var position = Chat.IsLatestWindow && isPinnedToBottom ? null :
            new MobileResumePosition(Chat.WindowEndMessageIndex, Chat.IsLatestWindow, Math.Round(Math.Max(0, offset)));
        if (_resumePosition == position)
            return;
        _resumePosition = position;
        QueueResumeSave();
    }

    internal double? TakeRestoredTranscriptOffset()
    {
        if (!HasRestoredTranscriptOffset || Chat.IsLoading)
            return null;
        _restoringViewport = false;
        return _resumePosition is { } position && Chat.WindowEndMessageIndex == position.EndMessageIndex
            ? position.Offset : null;
    }

    private void ResetResumedTranscript()
    {
        _resumePosition = null;
        _resumeTranscriptEnd = null;
        _restoringViewport = false;
    }

    private void QueueResumeSave()
    {
        if (KeepsWebAppResume && _resumeStarted && IsPaired && _resumeSave is null)
            _resumeSave = DispatcherTimer.RunOnce(SaveResumeState, TimeSpan.FromMilliseconds(200));
    }

    private void SaveResumeState()
    {
        _resumeSave?.Dispose();
        _resumeSave = null;
        if (!_resumeStarted || !IsPaired || _store is not IMobileResumeStore store)
            return;

        var references = _recoveryChatReferences is null ? [] : new Dictionary<Guid, RemoteChatReference[]>(_recoveryChatReferences);
        var draftReferences = Chat.CaptureChatReferences();
        if (draftReferences.Length > 0)
            references[Chat.ChatId] = draftReferences;
        var state = new MobileResumeState(
            Page == MobilePage.Search ? MobilePage.Chat : Page, Library.Scope, SettingsSection,
            Page == MobilePage.Search || IsDrawerOpen, Chat.ChatId, Chat.PromptText, _resumePosition,
            Chat.CaptureQueuedEdits(), _recoveryDrafts, references.Count > 0 ? references : null,
            Chat.CaptureSteerEdits());
        if (state != _savedResume && store.SaveResume(_settings.Token, state))
            _savedResume = state;
    }
}
