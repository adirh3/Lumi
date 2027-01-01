using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.MyLumi;
using Lumi.UI;

namespace Lumi.ViewModels;

/// <summary>
/// My Lumi for one window: meeting it (the setup sheet that names it, gives it a face and a manner), its
/// row above the chat list, and turning it off. The companion's conversation is an ordinary chat marked
/// <see cref="Chat.IsCompanion"/>, so it opens in the chat surface like any other.
/// </summary>
public sealed partial class MyLumiViewModel : ObservableObject, ICompanionSetup, IDisposable
{
    private readonly DataStore _dataStore;
    private readonly Func<Guid, Task<bool>> _openChat;
    private readonly Func<ChatViewModel> _currentSurface;
    private readonly Action<Action<ChatViewModel>> _applyToSurfaces;
    private readonly Action _refreshChatList;
    private readonly Action _leaveChat;
    private readonly Action _jobsChanged;
    private (string Name, string Manner, string? ImagePath, string Glyph, string ColorId) _openedProfile;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowInvite))]
    [NotifyPropertyChangedFor(nameof(ShowRow))]
    private bool _isEnabled;

    /// <summary>The companion's conversation, once the user has met it.</summary>
    [ObservableProperty]
    private Chat? _chat;

    /// <summary>The companion's chat is the one open in this window.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChatUsage))]
    private bool _isActive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChatUsage))]
    [NotifyPropertyChangedFor(nameof(SetupTitle))]
    [NotifyPropertyChangedFor(nameof(SetupConfirmLabel))]
    [NotifyPropertyChangedFor(nameof(SetupHeadline))]
    [NotifyPropertyChangedFor(nameof(SetupSubtitle))]
    [NotifyPropertyChangedFor(nameof(SetupCancelLabel))]
    private bool _isEditing;

    [ObservableProperty]
    private bool _isSetupOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowInvite))]
    private bool _isInviteDismissed;

    public MyLumiViewModel(
        DataStore dataStore,
        Func<Guid, Task<bool>> openChat,
        Func<ChatViewModel> currentSurface,
        Action<Action<ChatViewModel>> applyToSurfaces,
        Action refreshChatList,
        Action leaveChat,
        Action jobsChanged)
    {
        _dataStore = dataStore;
        _openChat = openChat;
        _currentSurface = currentSurface;
        _applyToSurfaces = applyToSurfaces;
        _refreshChatList = refreshChatList;
        _leaveChat = leaveChat;
        _jobsChanged = jobsChanged;

        var settings = dataStore.Data.Settings.MyLumi;
        Profile.Load(settings);
        Draft.PropertyChanged += OnDraftChanged;
        _isEnabled = settings.Enabled;
        _isInviteDismissed = settings.InviteDismissed;
        // Through the property, so the row follows the chat's state from the start.
        Chat = FindChat(settings.ChatId);
        _dataStore.IndexSaved += OnIndexSaved;
    }

    /// <summary>The window closed: the companion's chat outlives it, so the row lets go of it.</summary>
    public void Dispose()
    {
        _dataStore.IndexSaved -= OnIndexSaved;
        if (Chat is { } chat)
            chat.PropertyChanged -= OnChatPropertyChanged;
    }

    // Another window may have met My Lumi or turned it off: every window follows what was saved. Raised on any thread.
    private void OnIndexSaved()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(OnIndexSaved);
            return;
        }

        var settings = _dataStore.Data.Settings.MyLumi;
        IsInviteDismissed = settings.InviteDismissed;
        if (IsEnabled == settings.Enabled)
            return;

        IsEnabled = settings.Enabled;
        Refresh();
        if (!IsEnabled && IsActive)
            _leaveChat();
    }

    /// <summary>The companion as saved; the sidebar, the header and Settings show it.</summary>
    public MyLumiProfile Profile => MyLumiProfile.Current;

    /// <summary>The setup sheet's working copy, kept until the user confirms it.</summary>
    public MyLumiProfile Draft { get; } = new();

    public bool ShowRow => IsEnabled;

    /// <summary>
    /// The last bubble, as the sidebar row previews it: from the live chat when it is loaded, else as last saved. Before
    /// anything is said, it invites a hello, or says it is typing while Lumi works on its own.
    /// </summary>
    public string PreviewText
    {
        get
        {
            if (Chat is not { } chat)
                return Loc.MyLumi_RowEmpty;
            var preview = ChatPreviewHelper.FromMessages(chat.Messages, companion: true)
                ?? ChatPreviewHelper.FromContent(MessageReplyFormatter.StripMarkdown(chat.Preview ?? ""));
            if (preview is { Length: > 0 })
                return preview;
            return chat.IsRunning ? Loc.MyLumi_StatusTyping : Loc.MyLumi_RowEmpty;
        }
    }

    /// <summary>When the companion last spoke or was spoken to: a time today, else a day.</summary>
    public string TimeText
    {
        get
        {
            if (Chat is not { } chat || chat.MessageCount == 0 && chat.Messages.Count == 0)
                return "";
            var local = chat.UpdatedAt.ToLocalTime();
            return local.Date == DateTime.Today
                ? local.ToString("HH:mm", System.Globalization.CultureInfo.CurrentCulture)
                : local.Date == DateTime.Today.AddDays(-1)
                    ? Loc.MyLumi_Yesterday
                    : local.ToString("MMM d", System.Globalization.CultureInfo.CurrentCulture);
        }
    }

    public bool HasUnread => Chat?.HasUnreadMessages == true && !IsActive;

    /// <summary>The companion waits on the user: a question, a form or an approval.</summary>
    public bool NeedsYou => Chat is { } chat && (chat.IsAwaitingInput || chat.IsAwaitingApproval);

    public StrataTheme.Controls.StrataAvatarPresence Presence => Chat is { } chat && (chat.IsRunning || chat.IsSessionActive)
        ? StrataTheme.Controls.StrataAvatarPresence.Busy
        : StrataTheme.Controls.StrataAvatarPresence.Online;

    /// <summary>The chat list changed: the row shows the companion's latest.</summary>
    public void Refresh()
    {
        Chat = FindChat(_dataStore.Data.Settings.MyLumi.ChatId);
        NotifyRowChanged();
    }

    partial void OnChatChanged(Chat? oldValue, Chat? newValue)
    {
        if (oldValue is not null)
            oldValue.PropertyChanged -= OnChatPropertyChanged;
        if (newValue is not null)
            newValue.PropertyChanged += OnChatPropertyChanged;
        NotifyRowChanged();
    }

    // Opening a stored chat loads the latest bubble into the same chat object.
    partial void OnIsActiveChanged(bool value) => NotifyRowChanged();

    partial void OnIsEnabledChanged(bool value)
    {
        if (!value && IsSetupOpen && IsEditing)
            CancelSetup();
    }

    private void OnChatPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Models.Chat.HasUnreadMessages) or nameof(Models.Chat.IsRunning)
            or nameof(Models.Chat.IsSessionActive) or nameof(Models.Chat.ListState)
            or nameof(Models.Chat.Title))
            NotifyRowChanged();
    }

    private void NotifyRowChanged()
    {
        OnPropertyChanged(nameof(PreviewText));
        OnPropertyChanged(nameof(TimeText));
        OnPropertyChanged(nameof(HasUnread));
        OnPropertyChanged(nameof(NeedsYou));
        OnPropertyChanged(nameof(Presence));
    }

    /// <summary>Before the user meets My Lumi, the sidebar offers it once, until they close the offer.</summary>
    public bool ShowInvite => !IsEnabled && !IsInviteDismissed;

    public string SetupTitle => IsEditing ? Loc.MyLumi_SetupEditTitle : Loc.MyLumi_SetupTitle;
    public string SetupConfirmLabel => IsEditing ? Loc.MyLumi_SetupSave : Loc.MyLumi_SetupStart;
    public IContextWindow? ChatUsage => IsEditing && IsActive && _currentSurface() is { IsCompanionChat: true } surface
        ? surface : null;

    /// <summary>The sheet's headline: Lumi asking to be made yours, or editing the one you have.</summary>
    public string SetupHeadline => IsEditing ? Loc.MyLumi_SetupEditTitle : Loc.MyLumi_SetupHeadline;

    public string SetupSubtitle => IsEditing ? Loc.MyLumi_SetupEditSubtitle : Loc.MyLumi_SetupSubtitle;

    public string SetupCancelLabel => IsEditing ? Loc.Common_Cancel : Loc.MyLumi_SetupLater;

    /// <summary>What the companion can do, said by the name being chosen ("What Nova can do").</summary>
    public string AbilitiesTitle => Loc.Get(nameof(Loc.MyLumi_SetupAbilitiesTitle), Draft.DisplayName);

    public IReadOnlyList<MyLumiChoice> Glyphs { get; } =
        MyLumiProfile.Glyphs.Select(static glyph => new MyLumiChoice(glyph, glyph)).ToArray();

    public IReadOnlyList<MyLumiChoice> Colors { get; } =
        MyLumiProfile.Colors.Select(static color => new MyLumiChoice(color.Id, color.Id, brush: color.Brush)).ToArray();

    public IReadOnlyList<MyLumiChoice> Personalities { get; } =
        MyLumiProfile.Personalities.Select(static manner => new MyLumiChoice(manner.Id, manner.Title, manner.Description, emoji: manner.Emoji)).ToArray();

    // Saving here takes no time and can't fail.
    bool ICompanionSetup.CanChangeSetup => true;
    bool ICompanionSetup.CanConfirmSetup => true;
    string? ICompanionSetup.SetupError => null;
    ICompanionProfile ICompanionSetup.Draft => Draft;
    IReadOnlyList<ICompanionChoice> ICompanionSetup.Glyphs => Glyphs;
    IReadOnlyList<ICompanionChoice> ICompanionSetup.Colors => Colors;
    IReadOnlyList<ICompanionChoice> ICompanionSetup.Personalities => Personalities;
    ICommand ICompanionSetup.UseMarkCommand => UseMarkCommand;
    ICommand ICompanionSetup.ChooseGlyphCommand => ChooseGlyphCommand;
    ICommand ICompanionSetup.ChooseColorCommand => ChooseColorCommand;
    ICommand ICompanionSetup.ChoosePersonalityCommand => ChoosePersonalityCommand;
    ICommand ICompanionSetup.CancelSetupCommand => CancelSetupCommand;
    ICommand ICompanionSetup.ConfirmSetupCommand => ConfirmSetupCommand;

    /// <summary>Opens the companion's chat, or the setup when the user hasn't met it yet.</summary>
    [RelayCommand]
    private async Task Open()
    {
        if (!IsEnabled)
        {
            OpenSetup(editing: false);
            return;
        }

        var chat = EnsureChat(out _);
        await _openChat(chat.Id);
    }

    [RelayCommand]
    private void Meet() => OpenSetup(editing: false);

    [RelayCommand]
    private void EditProfile() => OpenSetup(editing: IsEnabled);

    [RelayCommand]
    private void CancelSetup()
    {
        IsSetupOpen = false;
        RemoveUnusedPhotos();
    }

    [RelayCommand]
    private void DismissInvite() => _ = DismissInviteAsync();

    internal Task DismissInviteAsync()
    {
        IsInviteDismissed = true;
        _dataStore.Data.Settings.MyLumi.InviteDismissed = true;
        return _dataStore.SaveAsync();
    }

    [RelayCommand]
    private void ChooseGlyph(MyLumiChoice glyph)
    {
        Draft.ImagePath = null;
        Draft.Glyph = glyph.Id;
    }

    [RelayCommand]
    private void ChooseColor(MyLumiChoice color) => Draft.ColorId = color.Id;

    [RelayCommand]
    private void UseMark()
    {
        Draft.ImagePath = null;
        Draft.Glyph = MyLumiSettings.AvatarMark;
    }

    [RelayCommand]
    private void ChoosePersonality(MyLumiChoice personality) => Draft.Personality = personality.Id;

    private void OnDraftChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        SyncChoices();
        if (e.PropertyName == nameof(MyLumiProfile.DisplayName))
            OnPropertyChanged(nameof(AbilitiesTitle));
    }

    private void SyncChoices()
    {
        foreach (var glyph in Glyphs)
            glyph.IsSelected = Draft.UsesGlyph && glyph.Id == Draft.Glyph;
        foreach (var color in Colors)
            color.IsSelected = color.Id == Draft.ColorId;
        foreach (var manner in Personalities)
            manner.IsSelected = manner.Id == Draft.Personality;
    }

    public async Task PickPhotoAsync(Func<Task<IStorageFile?>> pick)
    {
        if ((await pick())?.TryGetLocalPath() is { } path)
            SetPhoto(path);
    }

    /// <summary>Takes the photo the user picked, kept with Lumi's data so it stays when the original moves.</summary>
    public void SetPhoto(string path)
    {
        try
        {
            // Each pick gets a file of its own, so a new photo never shows as the one it replaces.
            var extension = Path.GetExtension(path);
            var target = Path.Combine(DataStore.AppDirectory,
                $"{PhotoFilePrefix}{Guid.NewGuid():N}{(string.IsNullOrEmpty(extension) ? ".png" : extension)}");
            File.Copy(path, target, overwrite: true);
            Draft.ImagePath = target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Draft.ImagePath = path;
        }
    }

    /// <summary>Saves the setup: the first time, My Lumi turns on and says hello in its new chat.</summary>
    [RelayCommand]
    private async Task ConfirmSetup()
    {
        var settings = _dataStore.Data.Settings.MyLumi;
        var wasEnabled = settings.Enabled;
        if (IsEditing != wasEnabled)
        {
            CancelSetup();
            if (wasEnabled && Chat is { } existing)
                await _openChat(existing.Id);
            return;
        }

        // Leaving a choice untouched must not undo a profile change made on another device.
        if (Draft.DisplayName == _openedProfile.Name)
            Draft.Name = settings.Name;
        if (Draft.Personality == _openedProfile.Manner)
            Draft.Personality = settings.Personality;
        if ((Draft.ImagePath, Draft.Glyph) == (_openedProfile.ImagePath, _openedProfile.Glyph))
        {
            Draft.ImagePath = settings.AvatarImagePath;
            Draft.Glyph = settings.AvatarGlyph;
        }
        if (Draft.ColorId == _openedProfile.ColorId)
            Draft.ColorId = Profile.ColorId;

        IsSetupOpen = false;
        var (chat, isNew) = await SaveProfileAsync(Draft, settings.Model);
        RemoveUnusedPhotos();
        if (!wasEnabled && await _openChat(chat.Id) && isNew)
            await GreetAsync(_currentSurface(), chat);
    }

    /// <summary>One saved profile and conversation, whichever device the user meets or edits it on.</summary>
    internal async Task<(Chat Chat, bool IsNew)> SaveProfileAsync(MyLumiProfile draft, string? model)
    {
        var settings = _dataStore.Data.Settings.MyLumi;
        var wasEnabled = settings.Enabled;
        var previousName = MyLumiPrompt.NameOf(settings);
        var previousPersonality = settings.Personality;
        var changedModel = settings.Model != model;
        draft.SaveTo(settings);
        settings.Model = model;
        Profile.Load(settings);

        var chat = EnsureChat(out var isNew);
        if (!isNew)
        {
            if (chat.Title != Profile.DisplayName)
            {
                chat.Title = Profile.DisplayName;
                _dataStore.MarkChatChanged(chat);
            }
            ChatViewModel.NoteCompanionProfileChange(chat, previousName, previousPersonality);
        }

        if (!wasEnabled)
        {
            settings.Enabled = true;
            IsEnabled = true;
            ResumeJobs(chat);
        }

        if (changedModel && !isNew)
            UpdateModel(chat);
        if (isNew)
            await _dataStore.SaveChatAsync(chat);
        await _dataStore.SaveAsync();
        if (!wasEnabled || isNew)
        {
            _jobsChanged();
            _refreshChatList();
        }
        _applyToSurfaces(surface => surface.RefreshCompanionProfile(chat));
        return (chat, isNew);
    }

    internal Task GreetAsync(ChatViewModel surface, Chat chat)
    {
        var settings = _dataStore.Data.Settings;
        var userName = string.IsNullOrWhiteSpace(settings.UserName) ? "The user" : settings.UserName;
        // Lumi speaks first: it looks like typing from the moment its hello is asked for.
        return surface.SendCompanionEventAsync(chat, MyLumiPrompt.BuildGreetingCue(settings.MyLumi, userName), expectsReply: true);
    }

    /// <summary>Turns My Lumi off: its follow-ups pause and its conversation is kept for when it comes back.</summary>
    [RelayCommand]
    private async Task TurnOff()
    {
        var settings = _dataStore.Data.Settings.MyLumi;
        settings.Enabled = false;
        IsEnabled = false;
        if (Chat is { } chat)
        {
            PauseJobs(chat);
            if (IsActive)
                _leaveChat();
        }

        await _dataStore.SaveAsync();
        _jobsChanged();
        _refreshChatList();
    }

    /// <summary>The companion's model changed in Settings: its chat talks on it from the next message.</summary>
    public void ApplyModel()
    {
        if (Chat is { } chat && UpdateModel(chat))
            _ = _dataStore.SaveAsync();
    }

    private bool UpdateModel(Chat chat)
    {
        var settings = _dataStore.Data.Settings;
        var model = string.IsNullOrWhiteSpace(settings.MyLumiModel) ? null : settings.MyLumiModel;
        if (string.Equals(chat.LastModelUsed, model, StringComparison.Ordinal))
            return false;

        chat.LastModelUsed = model;
        chat.LastReasoningEffortUsed = settings.MyLumi.ReasoningEffort;
        // Another agent hasn't heard either what the user's other chats are about.
        if (AgentRuntimeRegistry.Moves(chat))
            settings.MyLumi.LastDigestAt = null;
        _dataStore.MarkChatChanged(chat);
        _applyToSurfaces(surface => surface.ApplyCompanionModel(chat));
        return true;
    }

    private const string PhotoFilePrefix = "my-lumi-avatar";

    internal static string StoreRemotePhoto(byte[] thumbnail)
    {
        Directory.CreateDirectory(DataStore.AppDirectory);
        var path = Path.Combine(DataStore.AppDirectory, $"{PhotoFilePrefix}{Guid.NewGuid():N}.webp");
        File.WriteAllBytes(path, thumbnail);
        return path;
    }

    internal void RemoveReplacedPhoto(string? path)
    {
        if (path is null || path == Profile.ImagePath || (IsSetupOpen && path == Draft.ImagePath)
            || Path.GetDirectoryName(path) != DataStore.AppDirectory
            || !Path.GetFileName(path).StartsWith(PhotoFilePrefix, StringComparison.Ordinal))
            return;

        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning($"[My Lumi] Could not remove the replaced photo: {ex.Message}");
        }
    }

    // Photos picked and then replaced, or picked in a setup that was cancelled; the saved one stays.
    private void RemoveUnusedPhotos()
    {
        var kept = _dataStore.Data.Settings.MyLumi.AvatarImagePath;
        try
        {
            foreach (var file in Directory.EnumerateFiles(DataStore.AppDirectory, PhotoFilePrefix + "*"))
            {
                if (!string.Equals(file, kept, StringComparison.OrdinalIgnoreCase))
                    File.Delete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning($"[MyLumi] Could not remove an unused photo: {ex.Message}");
        }
    }

    /// <summary>The chat open in this window changed.</summary>
    public void NoteActiveChat(Guid? chatId) => IsActive = chatId is { } id && Chat?.Id == id;

    private void OpenSetup(bool editing)
    {
        Draft.CopyFrom(Profile);
        _openedProfile = (Draft.DisplayName, Draft.Personality, Draft.ImagePath, Draft.Glyph, Draft.ColorId);
        if (!editing && string.IsNullOrWhiteSpace(Draft.Name))
            Draft.Name = MyLumiSettings.DefaultName;
        SyncChoices();
        IsEditing = editing;
        IsSetupOpen = true;
    }

    private Chat? FindChat(Guid? chatId)
        => chatId is { } id ? _dataStore.Data.Chats.FirstOrDefault(chat => chat.Id == id && chat.IsCompanion) : null;

    /// <summary>The companion's chat: the one it had (turning it on again continues it), or a new one.</summary>
    private Chat EnsureChat(out bool isNew)
    {
        var settings = _dataStore.Data.Settings;
        var chat = FindChat(settings.MyLumi.ChatId);
        isNew = chat is null;
        if (chat is null)
        {
            chat = new Chat
            {
                IsCompanion = true,
                Title = Profile.DisplayName,
                LastModelUsed = settings.MyLumiModel,
                LastReasoningEffortUsed = settings.MyLumi.ReasoningEffort,
            };
            _dataStore.Data.Chats.Add(chat);
            _dataStore.MarkChatChanged(chat);
            settings.MyLumi.ChatId = chat.Id;
        }

        Chat = chat;
        return chat;
    }

    private void PauseJobs(Chat chat) => SetJobsEnabled(chat, enabled: false);

    private void ResumeJobs(Chat chat) => SetJobsEnabled(chat, enabled: true);

    // Turning My Lumi off pauses the follow-ups it set; turning it on again resumes the ones it paused (one the user
    // resumed meanwhile keeps its schedule). Saved as any pause is, so a restart keeps them as they were left.
    private void SetJobsEnabled(Chat chat, bool enabled)
    {
        var paused = _dataStore.Data.Settings.MyLumi.PausedJobIds;
        var now = DateTimeOffset.Now;
        var changed = false;
        foreach (var job in _dataStore.SnapshotBackgroundJobs().Where(job => job.ChatId == chat.Id))
        {
            if (enabled)
            {
                if (!paused.Remove(job.Id) || job.IsEnabled)
                    continue;
            }
            else
            {
                if (!job.IsEnabled)
                    continue;
                if (!paused.Contains(job.Id))
                    paused.Add(job.Id);
            }

            lock (job.SyncRoot)
            {
                job.IsEnabled = enabled;
                job.NextRunAt = enabled ? BackgroundJobSchedule.ComputeNextRun(job, now, afterRun: false) : null;
                job.UpdatedAt = now;
                job.MarkConfigurationChanged();
            }
            changed = true;
        }

        if (changed)
            _dataStore.MarkBackgroundJobsChanged();
    }
}
