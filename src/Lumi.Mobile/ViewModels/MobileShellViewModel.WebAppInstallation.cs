using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Services;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

public sealed partial class MobileShellViewModel
{
    private readonly IMobileHostEnvironment _installationHost = MobilePlatformServices.HostEnvironment;

    /// <summary>This run suggested adding Lumi to the phone or keeping chats on it, and suggests nothing else.</summary>
    private bool _setupSuggested;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack))]
    [NotifyPropertyChangedFor(nameof(CanDragDrawer))]
    [NotifyPropertyChangedFor(nameof(CanApplyWebAppUpdate))]
    private bool _isWebAppInstallPromptOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WebAppInstallActionText))]
    private bool _isWebAppInstallInstructionsVisible;

    [ObservableProperty] private bool _isInstallingWebApp;
    [ObservableProperty] private string _webAppInstallError = "";

    public bool CanAddWebApp => _installationHost.WebAppInstallMode != WebAppInstallMode.Unavailable;

    public string WebAppInstallActionText => Strings.Get(
        IsWebAppInstallInstructionsVisible ? "Done"
        : _installationHost.WebAppInstallMode == WebAppInstallMode.NativePrompt ? "WebAppInstallAction"
        : "WebAppInstallHow");

    public string WebAppInstallFirstStep => Strings.Get(
        _installationHost.WebAppInstallMode == WebAppInstallMode.Apple
            ? "WebAppInstallShareStep" : "WebAppInstallMenuStep");

    public string WebAppInstallSecondStep => Strings.Get(
        _installationHost.WebAppInstallMode == WebAppInstallMode.Apple
            ? "WebAppInstallAppleStep" : "WebAppInstallBrowserStep");

    public void NotifyWebAppInstallationChanged()
    {
        OnPropertyChanged(nameof(CanAddWebApp));
        OnPropertyChanged(nameof(WebAppInstallActionText));
        OnPropertyChanged(nameof(WebAppInstallFirstStep));
        OnPropertyChanged(nameof(WebAppInstallSecondStep));
        OpenWebAppInstallCommand.NotifyCanExecuteChanged();
        if (!CanAddWebApp)
            IsWebAppInstallPromptOpen = false;
    }

    internal void OfferPhoneSetupIfUseful()
    {
        NotifyWebAppInstallationChanged();
        // One suggestion per run: a dismissed one isn't followed by another. The app is read and written in before the
        // PC answers, so nothing is suggested without the PC or to someone who is writing; a later connection asks.
        if (_setupSuggested || !IsConnected || IsKeyboardOpen || Chat.HasPendingOperation)
            return;
        if (CanAddWebApp
            && !_settings.WebAppInstallPromptAnswered
            && CanOfferSuggestion && !IsNotificationsPromptOpen)
        {
            _setupSuggested = true;
            OpenWebAppInstall();
            return;
        }

        if (IsWebAppInstallPromptOpen)
            return;
        // Asked once, and it makes every later start faster. The notifications reminder can return every run, so it
        // must not go first.
        if (CanOfferToKeepChats)
        {
            _setupSuggested = true;
            IsKeepChatsPromptOpen = true;
            return;
        }
        OfferNotificationsIfUseful();
    }

    /// <summary>Nothing else is asking for the user's attention.</summary>
    private bool CanOfferSuggestion =>
        IsPaired && _isApplicationActive
        && !IsModalSheetPresented
        && !IsMyLumiSetupOpen
        && !IsWebAppInstallPromptOpen && !IsWebAppUpdateConfirmationOpen
        && !IsProjectPickerOpen && !IsChatActionsOpen && !IsDisconnectConfirmationOpen
        && !Chat.HasOpenSheet && !Chat.HasPreview && !Library.HasOpenSurface;

    [RelayCommand(CanExecute = nameof(CanAddWebApp))]
    private void OpenWebAppInstall()
    {
        if (!CanAddWebApp)
            return;
        WebAppInstallError = "";
        IsWebAppInstallInstructionsVisible = false;
        IsWebAppInstallPromptOpen = true;
    }

    [RelayCommand]
    private async Task InstallWebAppAsync()
    {
        if (!CanAddWebApp)
        {
            NotifyWebAppInstallationChanged();
            return;
        }
        if (IsWebAppInstallInstructionsVisible)
        {
            IsWebAppInstallPromptOpen = false;
            return;
        }
        if (_installationHost.WebAppInstallMode != WebAppInstallMode.NativePrompt)
        {
            IsWebAppInstallInstructionsVisible = true;
            return;
        }

        try
        {
            // Start the browser prompt in this tap's call stack, before yielding to anything else.
            var installation = _installationHost.InstallWebAppAsync();
            IsInstallingWebApp = true;
            var result = await installation;
            if (result is WebAppInstallResult.Accepted or WebAppInstallResult.Dismissed)
                IsWebAppInstallPromptOpen = false;
            else
                IsWebAppInstallInstructionsVisible = CanAddWebApp;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Mobile] Could not open the web app installation prompt: {ex}");
            WebAppInstallError = Strings.Get("WebAppInstallFailed");
            IsWebAppInstallInstructionsVisible = true;
        }
        finally
        {
            IsInstallingWebApp = false;
            NotifyWebAppInstallationChanged();
        }
    }

    [RelayCommand]
    private void DismissWebAppInstall() => IsWebAppInstallPromptOpen = false;

    partial void OnIsWebAppInstallPromptOpenChanged(bool value)
    {
        NotifyWebAppUpdateSafetyChanged();
        if (!value && !_settings.WebAppInstallPromptAnswered)
        {
            _settings.WebAppInstallPromptAnswered = true;
            _store.Save(_settings);
        }
    }
}
