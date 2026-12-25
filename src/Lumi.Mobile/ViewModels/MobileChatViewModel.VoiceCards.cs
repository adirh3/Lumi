using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using Lumi.UI;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>
/// Voice typing in a desktop's window: what a phone's sheet asks and its notice says show there in the desktop's cards,
/// inside the composer, and a problem stays until it is answered.
/// </summary>
public sealed partial class MobileChatViewModel : IVoiceCards
{
    /// <summary>What stopped dictation, as the desktop's card tells it.</summary>
    private sealed record VoiceCard(
        string Title, string Message, string Detail = "", bool IsMicrophone = false, bool IsNoSpeech = false);

    private VoiceCard? _voiceProblem;

    /// <summary>The sheet, which only a phone shows.</summary>
    public bool IsVoiceSheetShown
    {
        get => IsVoiceSheetOpen && !ShowsLikePc;
        set => IsVoiceSheetOpen = value;
    }

    private bool ShowsVoiceSetupCards => ShowsLikePc && IsVoiceSheetOpen;

    private VoiceCard? ShownVoiceProblem => _voiceProblem ?? (ShowsVoiceSetupCards ? VoiceSheetMode : (VoiceSheetMode?)null) switch
    {
        VoiceSheetMode.DownloadFailed => new(Strings.Get("Voice_DownloadFailedTitle"), Strings.Get("VoiceDownloadFailedBody")),
        VoiceSheetMode.Microphone => new(Strings.Get("Voice_MicrophoneTitle"), Strings.Get("VoiceMicrophoneBody"), IsMicrophone: true),
        _ => null
    };

    bool IVoiceCards.IsVoiceSetupVisible => ShowsVoiceSetupCards && IsVoiceSetUpOffered;
    string IVoiceCards.VoiceSetupMessage => VoiceSetupText;
    string IVoiceCards.VoicePrivacyNote => Strings.Get("VoiceSetupLocal");
    string IVoiceCards.VoiceLanguagesNote => Strings.Get("VoiceSetupLanguages");
    ICommand IVoiceCards.DownloadVoiceModelCommand => InstallVoiceModelCommand;

    bool IVoiceCards.IsVoiceDownloadVisible => ShowsVoiceSetupCards && IsVoiceDownloading;

    bool IVoiceCards.IsVoiceProblemVisible => ShownVoiceProblem is not null;
    string IVoiceCards.VoiceProblemTitle => ShownVoiceProblem?.Title ?? "";
    string IVoiceCards.VoiceProblemMessage => ShownVoiceProblem?.Message ?? "";
    string IVoiceCards.VoiceProblemDetail => ShownVoiceProblem?.Detail ?? "";
    bool IVoiceCards.IsVoiceMicrophoneProblem => ShownVoiceProblem?.IsMicrophone == true;
    bool IVoiceCards.IsVoiceNoSpeech => ShownVoiceProblem?.IsNoSpeech == true;
    ICommand IVoiceCards.RetryVoiceCommand => RetryVoiceCommand;
    bool IVoiceCards.CanOpenMicrophoneSettings => CanOpenMicrophoneSettings && ShownVoiceProblem?.IsMicrophone == true;
    ICommand IVoiceCards.OpenMicrophoneSettingsCommand => OpenMicrophoneSettingsCommand;
    ICommand IVoiceCards.DismissVoiceCommand => DismissVoiceCardCommand;

    /// <summary>What a phone says in a notice, in the desktop's words where it has them.</summary>
    private static VoiceCard DescribeVoiceProblem(string notice, string? problem) => notice switch
    {
        "VoiceNoSpeech" => new(Strings.Get("Voice_NoSpeechTitle"), Strings.Get("Voice_NoSpeechBody"), IsNoSpeech: true),
        "VoiceSilent" => new(Strings.Get("Voice_SilentTitle"), Strings.Get("Voice_SilentBody"), IsMicrophone: true),
        "VoiceNoMicrophone" or "VoiceMicrophoneFailed" =>
            new(Strings.Get("Voice_MicrophoneTitle"), Strings.Get(notice), problem ?? "", IsMicrophone: true),
        "VoiceFailed" or "VoiceFailedWith" => new(Strings.Get("Voice_FailedTitle"), Strings.Get("Voice_FailedBody"), problem ?? ""),
        _ => new(Strings.Get("Voice_FailedTitle"), Strings.Get(notice))
    };

    /// <summary>"Not now", "Cancel" or ✕ on a card. On the download's it stops the download.</summary>
    [RelayCommand]
    private Task DismissVoiceCardAsync()
    {
        DismissVoiceNotice();
        if (IsVoiceSheetOpen && IsVoiceDownloading)
            return CancelVoiceDownloadAsync();
        IsVoiceSheetOpen = false;
        return Task.CompletedTask;
    }

    /// <summary>The microphone, or typing instead, answers whatever a card asks or tells. A download carries on without its card.</summary>
    /// <returns>Whether a card about setting up was put away.</returns>
    private bool PutVoiceCardAway()
    {
        if (!ShowsLikePc)
            return false;
        ShowVoiceProblemCard(null);
        var asked = IsVoiceSheetOpen && (IsVoiceSetUpOffered || IsVoiceDownloading);
        IsVoiceSheetOpen = false;
        return asked;
    }

    private void ShowVoiceProblemCard(VoiceCard? problem)
    {
        if (_voiceProblem == problem)
            return;
        _voiceProblem = problem;
        NotifyVoiceCards();
    }

    private void NotifyVoiceCards()
    {
        if (!ShowsLikePc)
            return;
        OnPropertyChanged(nameof(IVoiceCards.IsVoiceSetupVisible));
        OnPropertyChanged(nameof(IVoiceCards.VoiceSetupMessage));
        OnPropertyChanged(nameof(IVoiceCards.IsVoiceDownloadVisible));
        OnPropertyChanged(nameof(IVoiceCards.IsVoiceProblemVisible));
        OnPropertyChanged(nameof(IVoiceCards.VoiceProblemTitle));
        OnPropertyChanged(nameof(IVoiceCards.VoiceProblemMessage));
        OnPropertyChanged(nameof(IVoiceCards.VoiceProblemDetail));
        OnPropertyChanged(nameof(IVoiceCards.IsVoiceMicrophoneProblem));
        OnPropertyChanged(nameof(IVoiceCards.IsVoiceNoSpeech));
        OnPropertyChanged(nameof(IVoiceCards.CanOpenMicrophoneSettings));
    }
}
