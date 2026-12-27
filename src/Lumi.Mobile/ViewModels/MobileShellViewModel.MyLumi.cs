using System.Diagnostics;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Services;
using Lumi.Mobile.Views;
using Lumi.Remote.Protocol;
using Lumi.Services.MyLumi;
using MyLumiOperations = Lumi.Remote.Protocol.RemoteProtocol.MyLumiOperations;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

public sealed partial class MobileShellViewModel
{
    private RemoteMyLumiSettings? _myLumi;
    private IReadOnlyList<string> _myLumiModelChoices = [];
    private IReadOnlyList<RemoteModelOption> _myLumiModelOptions = [];
    private string? _myLumiDefaultModel;
    private Bitmap? _myLumiPhoto;

    /// <summary>My Lumi's setup: meeting it, or changing its face, name, manner and model.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack))]
    [NotifyPropertyChangedFor(nameof(CanDragDrawer))]
    [NotifyPropertyChangedFor(nameof(CanApplyWebAppUpdate))]
    [NotifyCanExecuteChangedFor(nameof(ApplyWebAppUpdateCommand))]
    [NotifyPropertyChangedFor(nameof(IsMyLumiSheetOpen))]
    private bool _isMyLumiSetupOpen;

    /// <summary>The phone's sheet has it. In a desktop's window, the window's own dialog does.</summary>
    public bool IsMyLumiSheetOpen
    {
        get => IsMyLumiSetupOpen && !IsDesktopHub;
        set => IsMyLumiSetupOpen = value;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MyLumiSetupTitle))]
    [NotifyPropertyChangedFor(nameof(MyLumiSaveLabel))]
    [NotifyPropertyChangedFor(nameof(ShowsMyLumiChatState))]
    private MyLumiSetupDraft? _myLumiDraft;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditMyLumi))]
    [NotifyPropertyChangedFor(nameof(CanChangeMyLumiDraft))]
    [NotifyPropertyChangedFor(nameof(MyLumiSaveLabel))]
    private bool _isSavingMyLumi;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditMyLumi))]
    [NotifyPropertyChangedFor(nameof(CanChangeMyLumiDraft))]
    private bool _isPickingMyLumiPhoto;

    [ObservableProperty] private string _myLumiError = "";

    public bool CanSetUpMyLumi => _myLumi is not null;
    public bool ShowMyLumiInvite => _myLumi is { IsEnabled: false, IsInviteDismissed: false };
    public bool ShowMyLumiConversation => _myLumi?.IsEnabled != false;
    public bool CanChangeMyLumiDraft => !IsSavingMyLumi && !IsPickingMyLumiPhoto;
    public bool CanEditMyLumi => CanSetUpMyLumi && IsConnected && CanChangeMyLumiDraft;
    public string MyLumiSettingsSummary => _myLumi is { IsEnabled: true } profile
        ? profile.Profile.Name : Strings.Get("MyLumi_InviteTitle");
    public string MyLumiSetupTitle => Strings.Get(MyLumiDraft?.IsEditing == true ? "MyLumi_SetupEditTitle" : "MyLumi_InviteTitle");
    public string MyLumiSaveLabel => Strings.Get(IsSavingMyLumi ? "Saving"
        : MyLumiDraft?.IsEditing == true ? "Save" : "MyLumi_SetupStart");
    public IImage MyLumiMarkOrPhoto => _myLumiPhoto ?? LumiAppIcon.Mark;

    /// <summary>The sheet was opened over My Lumi's own chat, so it also shows what the chat used and can stop its work.</summary>
    public bool ShowsMyLumiChatState => MyLumiDraft?.IsEditing == true && Chat.IsCompanion;

    // A dismissed sheet leaves no error behind for the drawer's invite to show.
    partial void OnIsMyLumiSetupOpenChanged(bool value)
    {
        if (!value && !IsSavingMyLumi)
            MyLumiError = "";
    }

    internal void ApplyMyLumiCatalog(RemoteSettings settings)
    {
        // It can also talk on the agents a new chat can start on.
        _myLumiModelChoices = [.. settings.DefaultModelChoices,
            .. settings.AvailableModels.Where(static model => MobileChatViewModel.AgentOf(model) is not null).Except(settings.DefaultModelChoices)];
        _myLumiModelOptions = settings.ModelOptions;
        _myLumiDefaultModel = settings.MyLumi?.DefaultModel ?? settings.PreferredModel;
        ApplyMyLumiSettings(Client.SupportsMyLumiSetup ? settings.MyLumi : null);
    }

    /// <summary>
    /// The chat's header: My Lumi's opens its sheet, where its face, name, manner and model change, on a PC that lets
    /// the phone change them; any other chat's (and My Lumi's on an older PC, or offline) opens its details.
    /// </summary>
    [RelayCommand]
    private void OpenHeaderDetails()
    {
        if (Chat.IsCompanion && CanEditMyLumi)
            OpenMyLumiSetup();
        else
            Chat.OpenChatDetailsCommand.Execute(null);
    }

    /// <summary>My Lumi's chat looks like itself from its first frame, before its transcript arrives.</summary>
    private void PresentKnownCompanion(Guid chatId, RemoteChat? summary = null)
    {
        if (chatId == Guid.Empty)
            return;
        summary ??= ChatList.FindLoadedChat(chatId) ?? SearchChatList.FindLoadedChat(chatId);
        var profile = _myLumi is { ChatId: { } id } settings && id == chatId ? settings.Profile
            : summary is { IsCompanion: true } chat && chat.Id == chatId
                ? chat.Companion ?? new RemoteCompanionProfile { Name = chat.Title }
                : null;
        if (profile is not null)
            Chat.ShowAsCompanion(profile);
    }

    internal void ApplyMyLumiSettings(RemoteMyLumiSettings? settings)
    {
        var previous = _myLumi;
        _myLumi = settings;
        if (!AsSpan(previous?.Photo).SequenceEqual(AsSpan(settings?.Photo)))
        {
            var old = _myLumiPhoto;
            _myLumiPhoto = DecodeMyLumiPhoto(settings?.Photo, verify: true);
            OnPropertyChanged(nameof(MyLumiMarkOrPhoto));
            old?.Dispose();
        }

        if (settings is not null)
        {
            ChatList.ApplyCompanionSetup(settings);
            // A chat restored before the PC said which chat is My Lumi becomes it as soon as the PC says so.
            if (settings.ChatId == Chat.ChatId)
                Chat.ShowAsCompanion(settings.Profile);
        }
        OnPropertyChanged(nameof(CanSetUpMyLumi));
        OnPropertyChanged(nameof(ShowMyLumiInvite));
        OnPropertyChanged(nameof(ShowMyLumiConversation));
        OnPropertyChanged(nameof(CanEditMyLumi));
        OnPropertyChanged(nameof(MyLumiSettingsSummary));

        static ReadOnlySpan<byte> AsSpan(byte[]? bytes) => bytes.AsSpan();
    }

    private static Bitmap? DecodeMyLumiPhoto(byte[]? bytes, bool verify)
    {
        if (bytes is not { Length: > 0 and <= RemoteMyLumiSettings.PhotoBytesLimit })
            return null;
        try
        {
            using var input = new MemoryStream(bytes, writable: false);
            if (verify && !MyLumiPhoto.IsThumbnail(input))
                throw new InvalidDataException("Invalid companion thumbnail.");
            input.Position = 0;
            return new Bitmap(input);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException
                                       or InvalidOperationException or NotSupportedException)
        {
            Trace.TraceWarning($"[My Lumi] Photo could not be displayed: {ex.Message}");
            return null;
        }
    }

    [RelayCommand]
    private void OpenMyLumiSetup()
    {
        if (!CanEditMyLumi || _myLumi is not { } current)
            return;
        Chat.IsCompanionCardOpen = false;
        MyLumiError = "";
        var old = MyLumiDraft;
        var models = _myLumiModelOptions.ToDictionary(option => option.Model, StringComparer.Ordinal);
        // The default model says which model that is now, so picking it is never a guess.
        var defaultModel = _myLumiDefaultModel is { Length: > 0 } preferred ? Chat.PickerModelName(preferred) : null;
        MyLumiDraft = new MyLumiSetupDraft(this, current, DecodeMyLumiPhoto(current.Photo, verify: true),
        [
            new MyLumiChoice("", Strings.Get("ChatDefaultsModel"), defaultModel),
            .. Chat.PickerModels(_myLumiModelChoices).Select(model =>
            {
                var option = models.GetValueOrDefault(model);
                var detail = string.Join(" · ", new[] { option?.ProviderName, option?.Status }.OfType<string>());
                return new MyLumiChoice(model, Chat.PickerModelName(model), detail, meta: option?.Cost);
            })
        ]);
        old?.Dispose();
        IsMyLumiSetupOpen = true;
    }

    [RelayCommand]
    private void CloseMyLumiSetup()
    {
        if (IsSavingMyLumi)
            return;
        if (MyLumiDraft is { ShowsModels: true } draft)
            draft.ShowsModels = false;
        else
        {
            IsMyLumiSetupOpen = false;
            MyLumiError = "";
        }
    }

    internal async Task PickMyLumiPhotoAsync(Func<Task<Stream?>> selectPhoto)
    {
        if (!IsMyLumiSetupOpen || !CanEditMyLumi || MyLumiDraft is not { } draft)
            return;
        using var host = CreateHostRequest();
        IsPickingMyLumiPhoto = true;
        MyLumiError = "";
        try
        {
            await using var source = await selectPhoto();
            if (source is null || !IsCurrentDraft())
                return;
            var read = await MobileAttachmentReader.ReadBoundedAsync(source, MyLumiPhoto.SourceBytesLimit, host.Token);
            using var input = read.Buffer;
            var photo = read.IsTooLarge ? null : await Task.Run(() => MyLumiPhoto.CreateThumbnail(input), host.Token);
            if (!IsCurrentDraft())
                return;
            if (photo is not null && DecodeMyLumiPhoto(photo, verify: false) is { } image)
                draft.SetPhoto(photo, image);
            else
                MyLumiError = Strings.Get("CompanionPhotoFailed");
        }
        catch (OperationCanceledException) when (host.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            // Android file providers can throw a native exception as well as ordinary IO failures.
            if (IsCurrentDraft())
                MyLumiError = Strings.Get("CompanionPhotoFailed");
            Trace.TraceWarning($"[My Lumi] Photo picker failed: {ex}");
        }
        finally
        {
            if (!host.IsCancellationRequested)
                IsPickingMyLumiPhoto = false;
        }

        bool IsCurrentDraft() => !host.IsCancellationRequested && IsMyLumiSetupOpen && ReferenceEquals(draft, MyLumiDraft);
    }

    [RelayCommand]
    private Task SaveMyLumiAsync() => IsMyLumiSetupOpen && MyLumiDraft is { } draft
        ? ConfigureMyLumiAsync(draft.BuildSave()) : Task.CompletedTask;

    [RelayCommand]
    private Task TurnOffMyLumiAsync() => IsMyLumiSetupOpen && MyLumiDraft?.IsEditing == true
        ? ConfigureMyLumiAsync(MyLumiCommand(MyLumiOperations.TurnOff)) : Task.CompletedTask;

    [RelayCommand]
    private Task DismissMyLumiInviteAsync() => ShowMyLumiInvite
        ? ConfigureMyLumiAsync(MyLumiCommand(MyLumiOperations.DismissInvite)) : Task.CompletedTask;

    private static RemoteCommand MyLumiCommand(string operation) =>
        new RemoteCommand(RemoteProtocol.Actions.ConfigureMyLumi).With("operation", operation);

    private async Task ConfigureMyLumiAsync(RemoteCommand command)
    {
        if (!CanEditMyLumi)
            return;
        using var host = CreateHostRequest();
        MyLumiError = "";
        IsSavingMyLumi = true;
        try
        {
            var result = await SendCommandAsync(command);
            if (host.IsCancellationRequested)
                return;
            if (result.MyLumi is { } settings)
                ApplyMyLumiSettings(settings);
            if (!result.Ok || result.MyLumi is not { } saved)
            {
                MyLumiError = result.Error ?? Strings.Get("LibrarySaveFailed");
                return;
            }

            var wasOpen = IsMyLumiSetupOpen;
            if (wasOpen && command.Get("operation") == MyLumiOperations.Meet && saved.ChatId is { } chatId)
                OnChatActivated(chatId, saved.Profile.Name, saved.Model);
            // Turned off from its own chat, the phone returns to the list. From Settings or another page it stays put:
            // the paused chat only refuses new messages, as a desktop window still showing it does.
            else if (Page == MobilePage.Chat && !saved.IsEnabled && saved.ChatId == Chat.ChatId && Chat.ChatId != Guid.Empty)
            {
                OnChatActivated(Guid.Empty, Strings.Get("NewChat"), null);
                ShowHome();
            }
            else
                IsMyLumiSetupOpen = false;
        }
        finally
        {
            if (!host.IsCancellationRequested)
                IsSavingMyLumi = false;
        }
    }

    private void ResetMyLumiSetup()
    {
        IsMyLumiSetupOpen = false;
        IsPickingMyLumiPhoto = false;
        IsSavingMyLumi = false;
        MyLumiError = "";
        var old = MyLumiDraft;
        MyLumiDraft = null;
        old?.Dispose();
        _myLumiModelChoices = [];
        _myLumiModelOptions = [];
        _myLumiDefaultModel = null;
        ApplyMyLumiSettings(null);
    }
}
