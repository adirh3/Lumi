using System.Collections;
using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Platform.Storage;
using StrataTheme.Controls;

namespace Lumi.UI;

// What My Lumi's chat shows, as the shared templates bind to it. Each app's own items implement these.

/// <summary>A row of My Lumi's chat. After a pause the first one has the time over it, as messaging apps show it.</summary>
public interface ICompanionItem : INotifyPropertyChanged
{
    string? TimeHeader { get; }
    bool HasTimeHeader { get; }
}

/// <summary>A message, on the side of whoever wrote it.</summary>
public interface ICompanionBubble : ICompanionItem
{
    bool IsOutgoing { get; }

    /// <summary>It follows another of the same side, and tucks up to it.</summary>
    bool IsContinuation { get; }

    /// <summary>A file, a picture or a block, framed closely.</summary>
    bool IsMedia { get; }

    string? Text { get; }
    bool HasText { get; }

    /// <summary>What it shares, each drawn by its own template: a file as its chip.</summary>
    IEnumerable? DisplayAttachments { get; }
    bool HasAttachments { get; }

    string? QuoteAuthor { get; }
    string? QuoteText { get; }

    /// <summary>When it was sent, beside the bubble under the pointer.</summary>
    string? TimestampText { get; }

    /// <summary>How far the user's message got, and whether it was edited.</summary>
    string? Receipt { get; }
    StrataBubbleDelivery Delivery { get; }
    string? Reaction { get; }
    bool PlaysEntrance { get; }

    // What it offers under the pointer. Null for what this message can't do.
    ICommand? ReactCommand { get; }
    ICommand? ReplyCommand { get; }
    ICommand? EditCommand { get; }
    ICommand? CopyCommand { get; }
}

/// <summary>A chat Lumi started or handed work to: what it is called and how it stands, live, and a way into it.</summary>
public interface ICompanionChatCard : ICompanionItem
{
    /// <summary>The chat as it stands now. Null when it is gone, or this app doesn't know it.</summary>
    IChatState? LinkedChat { get; }

    /// <summary>What the chat was called when the card was made.</summary>
    string FallbackTitle { get; }
    bool IsContinuation { get; }
    bool CanOpen { get; }
    ICommand OpenCommand { get; }
}

/// <summary>What woke Lumi without the user typing: a job, or word from another chat.</summary>
public interface ICompanionEvent : ICompanionItem
{
    string Text { get; }
    bool IsChatEvent { get; }
    bool CanOpen { get; }
    ICommand OpenCommand { get; }
}

// My Lumi's setup, where it is met and changed: the desktop's dialog, on this computer and on another, and the phone's sheet.

/// <summary>A face, a colour or a manner to choose, lit while it is the chosen one.</summary>
public interface ICompanionChoice : INotifyPropertyChanged
{
    string Label { get; }
    string? Detail { get; }
    string? Emoji { get; }
    IBrush? Brush { get; }
    bool IsSelected { get; }
}

/// <summary>Who My Lumi is: its name, its face (Lumi's mark, an emoji on a colour, or a photo) and its manner.</summary>
public interface ICompanionProfile : INotifyPropertyChanged
{
    string Name { get; set; }

    /// <summary>The name, or Lumi's while there is none.</summary>
    string DisplayName { get; }

    bool UsesMark { get; }
    bool UsesGlyph { get; }
    bool HasImage { get; }
    string? Glyph { get; }
    IImage? Image { get; }

    /// <summary>The colour an emoji face sits on.</summary>
    CompanionColor AvatarColor { get; }
    IBrush AvatarBackground { get; }

    string PersonalityTitle { get; }
    string PersonalityEmoji { get; }

    /// <summary>Its hello, in its manner.</summary>
    string Sample { get; }
}

/// <summary>Meeting My Lumi, or changing it. What is chosen stays a draft until it is confirmed.</summary>
public interface ICompanionSetup : INotifyPropertyChanged
{
    bool IsSetupOpen { get; }
    bool IsEditing { get; }
    ICompanionProfile Draft { get; }
    /// <summary>Only when editing My Lumi over its own conversation.</summary>
    IContextWindow? ChatUsage => null;

    string SetupHeadline { get; }
    string SetupSubtitle { get; }
    string AbilitiesTitle { get; }
    string SetupCancelLabel { get; }
    string SetupConfirmLabel { get; }

    IReadOnlyList<ICompanionChoice> Glyphs { get; }
    IReadOnlyList<ICompanionChoice> Colors { get; }
    IReadOnlyList<ICompanionChoice> Personalities { get; }

    /// <summary>False while a photo is read or the choices are being saved.</summary>
    bool CanChangeSetup { get; }

    /// <summary>False also while there is no way to save them, as when another computer can't be reached.</summary>
    bool CanConfirmSetup { get; }

    /// <summary>Why the last photo or save failed.</summary>
    string? SetupError { get; }

    ICommand UseMarkCommand { get; }
    ICommand ChooseGlyphCommand { get; }
    ICommand ChooseColorCommand { get; }
    ICommand ChoosePersonalityCommand { get; }
    ICommand CancelSetupCommand { get; }
    ICommand ConfirmSetupCommand { get; }

    /// <summary>Makes a photo its face. Only a view reaches the file picker, so it picks the file.</summary>
    Task PickPhotoAsync(Func<Task<IStorageFile?>> pick);
}

/// <summary>A colour an emoji face can sit on.</summary>
public sealed record CompanionColor(string Id, Color From, Color To)
{
    /// <summary>Immutable, so every window and thread can share it.</summary>
    public IBrush Brush { get; } = new ImmutableLinearGradientBrush(
        [new ImmutableGradientStop(0, From), new ImmutableGradientStop(1, To)],
        startPoint: new RelativePoint(0, 0, RelativeUnit.Relative),
        endPoint: new RelativePoint(1, 1, RelativeUnit.Relative));
}
