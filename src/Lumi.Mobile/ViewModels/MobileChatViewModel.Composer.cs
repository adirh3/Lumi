using System.Windows.Input;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Views;
using Lumi.Mobile.Services;
using Lumi.Remote.Protocol;
using Lumi.UI;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

// The composer as a desktop's window has it, with its own pickers, lists and editor where a phone opens sheets.
public sealed partial class MobileChatViewModel : IFollowUps, IMessageEdit, ICompanionEdit
{
    /// <summary>The model, as the composer's picker holds it, which only a click there changes.</summary>
    public object? PickedModel
    {
        get => Model;
        set
        {
            if (!_isListingModels && value is string { Length: > 0 } model && model != Model)
                PickModel(model);
        }
    }

    public object? PickedQuality
    {
        get => Quality;
        set
        {
            if (value is string { Length: > 0 } quality && quality != Quality)
                PickQuality(quality);
        }
    }

    public object? PickedContextTier
    {
        get => ContextWindowTier;
        set
        {
            if (value is string { Length: > 0 } tier && tier != ContextWindowTier)
                PickContextTier(tier);
        }
    }

    /// <summary>What the model leaves to choose. Null when nothing is, and the picker then has no place for it.</summary>
    public IReadOnlyList<string>? ComposerQualityLevels { get; private set; }

    /// <inheritdoc cref="ComposerQualityLevels"/>
    public IReadOnlyList<string>? ComposerContextTiers { get; private set; }

    /// <summary>The composer's + lists the latest chats as it opens. A phone's sheet doesn't.</summary>
    public ICommand? RecentChatsCommand => ShowsLikePc ? SearchChatReferencesCommand : null;

    /// <summary>The picker opened: models may have come or gone since the PC last listed them.</summary>
    [RelayCommand]
    private Task RefreshModelsAsync() => (_sink as IRemoteCatalogRefreshSink)?.RefreshCatalogsAsync() ?? Task.CompletedTask;

    public bool CanPauseChat => HasChat && !AwaitsPc && (RuntimeCanPause ?? AgentOf(Model) is null)
        && (_sink as IRemoteChatDetailsSink)?.SupportsChatHeader == true
        && (IsWorking || IsSessionActive) && !ShowContinuationStatus && ModelSwitch != RemoteModelSwitchState.Switching;
    ICommand IContinuation.PauseChatCommand => PauseChatCommand;

    /// <summary>A file, or comments, are a message on their own.</summary>
    public bool CanSendWithoutWords => (HasAttachments || HasPendingComments) && !IsComposerEditing;

    // ── Editing an earlier message ──

    /// <summary>An earlier message is being edited in the composer. A phone edits it in a sheet.</summary>
    public bool IsComposerEditing => ShowsLikePc && IsMessageActionsOpen && IsEditingMessage;

    /// <summary>What the composer holds: the next message, or the one being edited there, over which the next one waits as it was.</summary>
    public string ComposerText
    {
        get => IsComposerEditing ? EditedMessageText : PromptText;
        set
        {
            if (IsComposerEditing)
                EditedMessageText = value ?? "";
            else
                PromptText = value ?? "";
        }
    }

    public ICommand ComposerSendCommand => IsComposerEditing ? SaveMessageEditCommand : SendCommand;

    /// <summary>What sending an edit does: resend from there, or just change the bubble in My Lumi.</summary>
    public string ComposerEditSubmitLabel => Strings.Get(IsCompanion ? "MyLumi_EditSubmit" : "Chat_EditSubmit");

    bool IMessageEdit.IsEditingMessage => IsComposerEditing && !IsCompanion;
    string IMessageEdit.EditingMessageStatusText => Strings.Get("Chat_EditStatus");
    ICommand IMessageEdit.CancelComposerEditCommand => CancelMessageEditCommand;
    object? IMessageEdit.EditFileRewind => null;
    bool IMessageEdit.IsCheckingEditFiles => false;
    string? IMessageEdit.EditRewindNote => null;
    bool IMessageEdit.HasEditRewindNote => false;

    bool ICompanionEdit.IsCompanionEditing => IsComposerEditing && IsCompanion;
    string ICompanionEdit.CompanionEditingPreview => SelectedUserMessage is { } edited
        ? QuotePreview.Build(edited.Text, isSelection: false, QuotePreview.ReplyLength)
        : "";
    ICommand ICompanionEdit.CancelCompanionEditCommand => CancelMessageEditCommand;

    /// <summary>The message being edited stands out, and what sending the edit replaces fades back.</summary>
    private void MarkEditedTurns()
    {
        var edited = IsComposerEditing ? SelectedMessage?.Id : null;
        var isReplaced = false;
        foreach (var turn in Turns)
        {
            turn.IsReplacedByEdit = isReplaced;
            foreach (var message in turn.Items.OfType<UserTurnItemViewModel>())
            {
                message.IsBeingEdited = edited is not null && message.Id == edited;
                isReplaced |= message.IsBeingEdited;
            }
        }
    }

    // ── What to say next ──

    /// <summary>The PC writes what could be said next.</summary>
    [ObservableProperty] private bool _isWritingSuggestions;

    bool IFollowUps.IsSuggestionsGenerating =>
        IsWritingSuggestions && _showFollowUpSuggestions && HasChat && !IsWorking && IsLatestWindow && !IsComposerEditing;
    bool IFollowUps.HasSuggestions => HasFollowUps && !IsWritingSuggestions && !IsComposerEditing;
    string? IFollowUps.SuggestionA => Suggestions.ElementAtOrDefault(0);
    string? IFollowUps.SuggestionB => Suggestions.ElementAtOrDefault(1);
    string? IFollowUps.SuggestionC => Suggestions.ElementAtOrDefault(2);
    ICommand IFollowUps.SelectSuggestionCommand => SendFollowUpCommand;

    // ── Files ──

    /// <summary>Files are being dragged over the chat, which takes them.</summary>
    [ObservableProperty] private bool _isFileOver;

    /// <summary>The files the next message carries.</summary>
    public IReadOnlyList<DraftFileViewModel> PendingAttachmentItems { get; private set; } = [];

    private void NotifyComposer(string? changed)
    {
        switch (changed)
        {
            case nameof(IsWorking) or nameof(IsSessionActive) or nameof(AwaitsPc) or nameof(ModelSwitch):
                OnPropertyChanged(nameof(CanPauseChat));
                break;
            case nameof(Continuation):
                OnPropertyChanged(nameof(CanPauseChat));
                OnPropertyChanged(nameof(ComposerPlaceholder));
                break;
            case nameof(Model):
                OnPropertyChanged(nameof(PickedModel));
                OnPropertyChanged(nameof(CanPauseChat));
                break;
            case nameof(Quality):
                OnPropertyChanged(nameof(PickedQuality));
                break;
            case nameof(ContextWindowTier):
                OnPropertyChanged(nameof(PickedContextTier));
                break;
            case nameof(HasQualityLevels) when ShowsLikePc && !Same(ComposerQualityLevels, QualityLevels, HasQualityLevels):
                ComposerQualityLevels = HasQualityLevels ? [.. QualityLevels] : null;
                OnPropertyChanged(nameof(ComposerQualityLevels));
                break;
            case nameof(HasContextWindowTiers) when ShowsLikePc && !Same(ComposerContextTiers, ContextWindowTiers, HasContextWindowTiers):
                ComposerContextTiers = HasContextWindowTiers ? [.. ContextWindowTiers] : null;
                OnPropertyChanged(nameof(ComposerContextTiers));
                break;
            case nameof(PromptText) or nameof(EditedMessageText):
                OnPropertyChanged(nameof(ComposerText));
                break;
            case nameof(IsComposerEditing) when ShowsLikePc:
                MarkEditedTurns();
                RefreshMessageActions();
                OnPropertyChanged(nameof(IMessageEdit.IsEditingMessage));
                OnPropertyChanged(nameof(ICompanionEdit.IsCompanionEditing));
                OnPropertyChanged(nameof(ICompanionEdit.CompanionEditingPreview));
                OnPropertyChanged(nameof(ComposerText));
                OnPropertyChanged(nameof(ComposerSendCommand));
                OnPropertyChanged(nameof(ComposerEditSubmitLabel));
                OnPropertyChanged(nameof(ComposerPlaceholder));
                OnPropertyChanged(nameof(CanDictate));
                OnPropertyChanged(nameof(CanSendWithoutWords));
                NotifyFollowUps();
                break;
            case nameof(ShowFollowUpSuggestions) or nameof(IsWritingSuggestions) when ShowsLikePc:
                NotifyFollowUps();
                break;
            case nameof(HasPendingComments):
                OnPropertyChanged(nameof(CanSendWithoutWords));
                break;
            case nameof(HasAttachments):
                OnPropertyChanged(nameof(CanSendWithoutWords));
                if (!ShowsLikePc)
                    break;
                PendingAttachmentItems = [.. Attachments.Select(file => new DraftFileViewModel(file, RemoveAttachmentCommand))];
                OnPropertyChanged(nameof(PendingAttachmentItems));
                break;
        }

        static bool Same(IReadOnlyList<string>? shown, IEnumerable<string> known, bool hasAny) =>
            hasAny ? shown?.SequenceEqual(known) == true : shown is null;
    }

    private void NotifyFollowUps()
    {
        OnPropertyChanged(nameof(IFollowUps.SuggestionA));
        OnPropertyChanged(nameof(IFollowUps.SuggestionB));
        OnPropertyChanged(nameof(IFollowUps.SuggestionC));
        OnPropertyChanged(nameof(IFollowUps.IsSuggestionsGenerating));
        OnPropertyChanged(nameof(IFollowUps.HasSuggestions));
    }
}

/// <summary>A file on the PC that the next message carries.</summary>
public sealed class DraftFileViewModel(PendingAttachment file, IRelayCommand<PendingAttachment?> remove) : ObservableObject, IDraftFile
{
    public string FileName => file.FileName;
    public string? FileSize => null;
    public IImage? IconImage { get; } = MobilePlatformServices.FileIcon?.Invoke(file.FileName) ?? FileTypeIconConverter.Create(file.FileName);
    public bool IsPreviewable => false;
    public bool IsEdited => false;
    public bool IsRemovable => true;
    public ICommand RemoveCommand { get; } = new RelayCommand(() => remove.Execute(file));
}