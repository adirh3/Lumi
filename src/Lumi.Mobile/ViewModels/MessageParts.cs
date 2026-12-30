using System.Windows.Input;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lumi.Mobile.Features;
using Lumi.Mobile.Services;
using Lumi.Mobile.Views;
using Lumi.Remote.Protocol;
using Lumi.Services;
using Lumi.UI;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

/// <summary>What the messages of a chat ask of it. What it can't do is null, and a message then doesn't offer it.</summary>
public sealed record MessageSource
{
    public static MessageSource None { get; } = new();
    public bool ShowsLikePc { get; init; }

    /// <summary>A model's name as the user knows it, and what stands for one nobody noted.</summary>
    public Func<string?, string?>? DisplayModel { get; init; }
    public Action<TranscriptItemViewModel>? OpenActions { get; init; }
    /// <summary>A message can be changed now, by those that offer it on the message itself.</summary>
    public Func<UserTurnItemViewModel, bool>? CanEdit { get; init; }
    public Action<UserTurnItemViewModel>? Edit { get; init; }
    public Action<UserTurnItemViewModel>? Resend { get; init; }
    /// <summary>Sends the message an error answered again.</summary>
    public Action<ErrorItemViewModel>? Retry { get; init; }
    public Action<UserTurnItemViewModel>? SendNow { get; init; }
    /// <summary>Take a message still on its way into the reply back: into the composer, into the queue, or away.</summary>
    public Action<UserTurnItemViewModel>? EditSteer { get; init; }
    public Action<UserTurnItemViewModel>? QueueSteer { get; init; }
    public Action<UserTurnItemViewModel>? CancelSteer { get; init; }
    public Action<string>? OpenPage { get; init; }
    public Func<Guid, CancellationToken, Task<List<RemoteSource>?>>? ReadSourcesAsync { get; init; }
    /// <summary>Opens a chat, by its id and the title it goes by.</summary>
    public Action<Guid, string>? OpenChat { get; init; }
    /// <summary>Opens a job, by the name its wake gives it.</summary>
    public Action<string>? OpenJob { get; init; }
    /// <summary>Brings a message of this chat into view.</summary>
    public Action<Guid>? ShowMessage { get; init; }

    internal static ICommand? CommandFor<T>(Action<T>? action, T value) =>
        action is null ? null : new RelayCommand(() => action(value));
}

// The parts of a message, as the shared templates (Lumi.UI) draw them.

/// <summary>A file the user attached, or one Lumi made.</summary>
/// <param name="open">What its row in the Workspace does. The chat opens the chips under its messages itself.</param>
public sealed class FileChipViewModel(RemoteAttachment file, Action<RemoteAttachment>? open = null) : ObservableObject, IWorkspaceFile
{
    private IImage? _icon;

    public RemoteAttachment File { get; } = file;
    public string FileName => File.FileName;

    public string? FileSize { get; } = file.SizeText
        ?? (file.Extension?.TrimStart('.') is { Length: > 0 } kind ? kind.ToUpperInvariant() : null);

    /// <summary>This computer's icon for the kind of file, where it has one.</summary>
    public IImage? IconImage =>
        _icon ??= MobilePlatformServices.FileIcon?.Invoke(FileName) ?? FileTypeIconConverter.Create(FileName);

    /// <summary>As on the PC, what Lumi made says that it opens here.</summary>
    public bool IsPreviewable => File is { MessageId: not null, AttachmentIndex: null };
    public bool IsEdited => false;

    // Where it is on the PC stays there.
    string IWorkspaceFile.FilePath => FileName;
    public ICommand OpenCommand { get; } = MessageSource.CommandFor(open, file) ?? NoCommand.Instance;
    ICommand? IWorkspaceFile.PreviewCommand => null;

    internal static IReadOnlyList<FileChipViewModel> From(IEnumerable<RemoteAttachment> files) =>
        files.Select(static file => new FileChipViewModel(file)).ToList();
}

public sealed class SkillChipViewModel(string name, string? description, Action<string>? open = null) : ISkillChip
{
    public string Name => name;
    public string? Description => description;
    public ICommand? OpenCommand { get; } = MessageSource.CommandFor(open, name);
}

public sealed class ChatChipViewModel(Guid chatId, string? title, Action<Guid, string>? open) : IChatChip
{
    public Guid ChatId => chatId;
    public string Title { get; } = string.IsNullOrWhiteSpace(title) ? Strings.Get("OpenChat") : title;
    public ICommand? OpenCommand { get; } = open is null ? null : new RelayCommand(() => open(chatId, title ?? ""));
}

public sealed class MessageSenderViewModel(Guid? chatId, string sentAs, Action<Guid, string>? open) : IMessageSender
{
    public Guid? ChatId => chatId;
    public string SentAs => sentAs;
    public string Title => sentAs.Length > 0 ? sentAs : Strings.Get("Chat_SentFromAnotherChat");
    public string? Caption => sentAs.Length > 0 ? Strings.Get("Chat_SentFromAnotherChat") : null;
    public bool CanOpen => OpenCommand is not null;
    public ICommand? OpenCommand { get; } = chatId is { } id && open is not null ? new RelayCommand(() => open(id, sentAs)) : null;
}

public sealed record RunOptionBadge(string Id, string Label, string IconKey) : IRunOptionChip
{
    public bool IsAutopilot => Id == RemoteProtocol.RunOptions.Autopilot;
    public bool IsParallel => Id == RemoteProtocol.RunOptions.Parallel;
    public bool IsResearch => Id == RemoteProtocol.RunOptions.Research;
    public bool IsChatStrategy => Id == MobileStrategies.Id;

    public static RunOptionBadge? FromId(string? raw) => RemoteProtocol.RunOptions.Canonicalize(raw) switch
    {
        RemoteProtocol.RunOptions.Autopilot => new(RemoteProtocol.RunOptions.Autopilot, Strings.Get("Autopilot"), TranscriptIcons.Bolt),
        RemoteProtocol.RunOptions.Parallel => new(RemoteProtocol.RunOptions.Parallel, Strings.Get("Parallel"), TranscriptIcons.Branch),
        RemoteProtocol.RunOptions.Research => new(RemoteProtocol.RunOptions.Research, Strings.Get("Research"), TranscriptIcons.Search),
        MobileStrategies.Id => MobileStrategies.Badge,
        _ => null
    };
}

public sealed class ReplyQuoteViewModel(string? author, string text, ICommand? open) : IReplyQuote
{
    public string ReplyAuthor { get; } = string.IsNullOrWhiteSpace(author) ? Strings.Get("AuthorLumi") : author;
    public string ReplyPreview => text;
    public ICommand? OpenReplySourceCommand => open;
}

/// <summary>A comment a message was sent with: its excerpt on one line and what the user wrote.</summary>
public sealed class SentCommentViewModel(RemoteMessageComment comment, Action<Guid>? show) : ISentComment
{
    public string QuotePreview { get; } = Remote.Protocol.QuotePreview.Build(
        comment.Quote, isSelection: true, Remote.Protocol.QuotePreview.CommentLength);
    public string Text => comment.Text;
    public bool HasText => Text.Length > 0;
    // A comment on a page of the PC's browser is on none of this chat's messages.
    public ICommand? OpenCommand { get; } = comment.MessageId == Guid.Empty ? null : MessageSource.CommandFor(show, comment.MessageId);
}

/// <summary>A page an answer came from.</summary>
public sealed class AnswerSourceViewModel : IAnswerSource
{
    public AnswerSourceViewModel(RemoteSource source, Action<string>? open)
    {
        Url = source.Url ?? "";
        Domain = WebSite.DomainOf(Url);
        Title = string.IsNullOrWhiteSpace(source.Title) ? Domain : source.Title.Trim();
        Snippet = Strings.LocalizeMobileTruncation(source.Snippet);
        InitialLetter = WebSite.InitialOf(Domain, Title);
        AccentBrush = WebSite.AccentOf(Domain);
        OpenCommand = Url.Length == 0 || Url.EndsWith(RemoteProtocol.MobileTruncationMarker, StringComparison.Ordinal)
            ? NoCommand.Instance : MessageSource.CommandFor(open, Url) ?? NoCommand.Instance;
    }

    public string Title { get; }
    public string? Snippet { get; }
    public string Domain { get; }
    public string Url { get; }
    public string InitialLetter { get; }
    public IBrush AccentBrush { get; }
    public ICommand OpenCommand { get; }
}
