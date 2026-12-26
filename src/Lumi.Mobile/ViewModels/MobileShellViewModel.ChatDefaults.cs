using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Remote.Protocol;
using Defaults = Lumi.Remote.Protocol.RemoteProtocol.ChatDefaults;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

public sealed record ChatDefaultChoice(string Setting, string Value, string Label, bool IsSelected,
    string? Hint = null, string? Model = null)
{
    public bool HasHint => !string.IsNullOrEmpty(Hint);
}

public sealed partial class MobileShellViewModel
{
    private RemoteSettings? _chatDefaults;
    private IReadOnlyList<ChatDefaultChoice> _chatDefaultChoices = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack))]
    [NotifyPropertyChangedFor(nameof(CanApplyWebAppUpdate))]
    [NotifyCanExecuteChangedFor(nameof(ApplyWebAppUpdateCommand))]
    private bool _isChatDefaultSheetOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditChatDefaults))]
    private bool _isSavingChatDefault;

    [ObservableProperty] private string _chatDefaultPickerTitle = "";
    [ObservableProperty] private bool _isChatDefaultModelPicker;
    [ObservableProperty] private string _chatDefaultError = "";
    [ObservableProperty] private string _chatDefaultSearch = "";

    public bool HasChatDefaults => _chatDefaults is not null;
    public bool CanEditChatDefaults => IsConnected && !IsSavingChatDefault;
    public bool HasChatDefaultModels => _chatDefaults?.DefaultModelChoices.Count > 0;
    public string ChatDefaultModel => Chat.DisplayModelName(_chatDefaults?.PreferredModel) ?? Strings.Get("ChatDefaultsUnavailable");
    // The PC keeps no default effort for an agent, which starts each chat on its own.
    public bool HasChatDefaultQuality => MobileChatViewModel.AgentOf(_chatDefaults?.PreferredModel) is null
        && Chat.QualityLevelsOf(_chatDefaults?.PreferredModel).Count > 0;
    public string? ChatDefaultQuality => Chat.DefaultQualityOf(_chatDefaults?.PreferredModel) is { } quality
        ? MobileChatViewModel.EffortDisplay(quality)
        : null;
    public string ChatDefaultResponseDetail => ResponseDetailLabel(_chatDefaults?.ResponseDetail);
    public string ChatDefaultFollowUps => Strings.Get(_chatDefaults?.SuggestFollowUps == true ? "On" : "Off");

    public IReadOnlyList<ChatDefaultChoice> ChatDefaultChoices =>
        string.IsNullOrWhiteSpace(ChatDefaultSearch) ? _chatDefaultChoices :
        _chatDefaultChoices.Where(choice =>
            choice.Label.Contains(ChatDefaultSearch.Trim(), StringComparison.CurrentCultureIgnoreCase)
            || choice.Hint?.Contains(ChatDefaultSearch.Trim(), StringComparison.CurrentCultureIgnoreCase) == true).ToArray();

    public bool HasNoChatDefaultChoices => ChatDefaultChoices.Count == 0;
    public string ChatDefaultModelSearchLabel => Strings.Get("LibrarySearch", Strings.Get("Models"));

    partial void OnChatDefaultSearchChanged(string value) => NotifyChatDefaultChoices();

    internal void ApplyChatDefaults(RemoteSettings? settings)
    {
        var hadDefaults = HasChatDefaults;
        _chatDefaults = settings;
        if (settings is null)
        {
            if (SettingsSection == SettingsSection.ChatDefaults)
                SettingsSection = SettingsSection.None;
            IsChatDefaultSheetOpen = false;
            IsSavingChatDefault = false;
            ChatDefaultError = "";
            _chatDefaultChoices = [];
            NotifyChatDefaultChoices();
        }
        else if (IsChatDefaultSheetOpen && IsChatDefaultModelPicker)
        {
            _chatDefaultChoices = DefaultModelChoices(settings);
            NotifyChatDefaultChoices();
        }

        OnPropertyChanged(nameof(HasChatDefaults));
        if (IsDesktopHub && hadDefaults != HasChatDefaults)
            NotifySettingsSectionChanged();
        OnPropertyChanged(nameof(HasChatDefaultModels));
        OnPropertyChanged(nameof(ChatDefaultModel));
        OnPropertyChanged(nameof(HasChatDefaultQuality));
        OnPropertyChanged(nameof(ChatDefaultQuality));
        OnPropertyChanged(nameof(ChatDefaultResponseDetail));
        OnPropertyChanged(nameof(ChatDefaultFollowUps));
    }

    private ChatDefaultChoice[] DefaultModelChoices(RemoteSettings settings)
    {
        var models = settings.ModelOptions.ToDictionary(option => option.Model, StringComparer.OrdinalIgnoreCase);
        return Chat.PickerModels(settings.DefaultModelChoices).Select(model =>
        {
            var option = models.GetValueOrDefault(model);
            var hint = string.Join(" · ", new[] { option?.ProviderName, option?.Status }.OfType<string>());
            return new ChatDefaultChoice(Defaults.Model, model, Chat.PickerModelName(model),
                Chat.IsPickerModel(model, settings.PreferredModel), hint);
        }).ToArray();
    }

    [RelayCommand]
    private void OpenChatDefaultPicker(string? setting)
    {
        if (!CanEditChatDefaults || _chatDefaults is not { } current)
            return;

        var defaultModel = current.PreferredModel;
        var currentQuality = Chat.DefaultQualityOf(defaultModel);
        switch (setting)
        {
            case Defaults.Model:
                ChatDefaultPickerTitle = Strings.Get("ChatDefaultsModel");
                _chatDefaultChoices = DefaultModelChoices(current);
                break;
            case Defaults.Quality:
                ChatDefaultPickerTitle = Strings.Get("ChatDefaultsModelEffort");
                _chatDefaultChoices = Chat.QualityLevelsOf(defaultModel).Select(quality =>
                    new ChatDefaultChoice(Defaults.Quality, quality, MobileChatViewModel.EffortDisplay(quality),
                        string.Equals(quality, currentQuality, StringComparison.OrdinalIgnoreCase), Model: defaultModel)).ToArray();
                break;
            case Defaults.ResponseDetail:
                ChatDefaultPickerTitle = Strings.Get("ChatDefaultsResponseDetail");
                _chatDefaultChoices = new[] { "Concise", "Balanced", "Detailed" }.Select(detail =>
                    new ChatDefaultChoice(Defaults.ResponseDetail, detail, ResponseDetailLabel(detail), current.ResponseDetail == detail)).ToArray();
                break;
            case Defaults.SuggestFollowUps:
                ChatDefaultPickerTitle = Strings.Get("ChatDefaultsFollowUps");
                _chatDefaultChoices =
                [
                    new(Defaults.SuggestFollowUps, "true", Strings.Get("On"), current.SuggestFollowUps == true),
                    new(Defaults.SuggestFollowUps, "false", Strings.Get("Off"), current.SuggestFollowUps == false)
                ];
                break;
            default:
                return;
        }

        if (_chatDefaultChoices.Count == 0)
            return;

        IsChatDefaultModelPicker = setting == Defaults.Model;
        ChatDefaultSearch = "";
        ChatDefaultError = "";
        NotifyChatDefaultChoices();
        IsChatDefaultSheetOpen = true;
        if (IsChatDefaultModelPicker && current.DefaultModelChoices.Any(static model => MobileChatViewModel.AgentOf(model) is not null))
            _ = RefreshSnapshotAsync(catalogsOnly: true, refreshAgentModels: true);
    }

    private static string ResponseDetailLabel(string? detail) => detail switch
    {
        "Concise" => Strings.Get("ChatDefaultsConcise"),
        "Balanced" => Strings.Get("GlowBalanced"),
        "Detailed" => Strings.Get("ChatDefaultsDetailed"),
        _ => Strings.Get("ChatDefaultsUnavailable")
    };

    private void NotifyChatDefaultChoices()
    {
        OnPropertyChanged(nameof(ChatDefaultChoices));
        OnPropertyChanged(nameof(HasNoChatDefaultChoices));
    }

    [RelayCommand]
    private async Task PickChatDefaultAsync(ChatDefaultChoice? choice)
    {
        if (choice is null || !IsChatDefaultSheetOpen || !CanEditChatDefaults ||
            _chatDefaults is null || !_chatDefaultChoices.Contains(choice))
            return;
        if (choice.IsSelected)
        {
            IsChatDefaultSheetOpen = false;
            return;
        }

        using var host = CreateHostRequest();
        ChatDefaultError = "";
        IsSavingChatDefault = true;
        try
        {
            var command = new RemoteCommand(RemoteProtocol.Actions.SetChatDefault)
                .With("setting", choice.Setting).With("value", choice.Value);
            if (choice.Model is not null)
                command.With("model", choice.Model);

            var result = await SendCommandAsync(command);
            if (host.IsCancellationRequested)
                return;
            if (result.Ok)
                IsChatDefaultSheetOpen = false;
            else
                ChatDefaultError = result.Error ?? Strings.Get("ChatDefaultsSaveFailed");

            await RefreshSnapshotAsync(catalogsOnly: true);
        }
        finally
        {
            if (!host.IsCancellationRequested)
                IsSavingChatDefault = false;
        }
    }
}
