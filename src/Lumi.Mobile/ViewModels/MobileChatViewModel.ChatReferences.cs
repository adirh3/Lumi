using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.Input;
using Lumi.Remote.Protocol;
using Lumi.UI;
using StrataTheme.Controls;
using Strings = Lumi.Mobile.Localization.ChatSessionStrings;

namespace Lumi.Mobile.ViewModels;

public sealed partial class MobileChatViewModel
{
    private const int OfferedChats = 20;

    public ObservableCollection<StrataComposerChip> AvailableChatReferences { get; } = [];
    public ObservableCollection<StrataComposerChip> ChatReferenceItems { get; } = [];

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task SearchChatReferencesAsync(string? query, CancellationToken cancellationToken)
    {
        if (!_sink.SupportsChatReferences || _sink is not IRemoteChatPageSink pages)
        {
            AvailableChatReferences.Clear();
            return;
        }

        // Until something is typed, the chats the list already shows are the answer, without asking the PC.
        if (string.IsNullOrWhiteSpace(query) && pages.KnownRecentChats is { Count: > 0 } known)
        {
            OfferChatReferences(known.Select(chat => (chat.Id, (string?)chat.Title, chat.ProjectName, chat.UpdatedAt)));
            return;
        }

        var surface = CurrentSurface;
        var activation = _surfaceActivationGeneration;
        try
        {
            await Task.Delay(120, cancellationToken);
            var page = await pages.GetChatPageAsync(0, OfferedChats, query, null, cancellationToken);
            _post(() =>
            {
                if (cancellationToken.IsCancellationRequested || !IsCurrentSurfaceActivation(surface, activation))
                    return;

                OfferChatReferences((page?.Groups ?? []).SelectMany(group => group.Chats)
                    .Select(chat => (chat.Id, (string?)chat.Title, chat.ProjectName, chat.UpdatedAt)));
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[Mobile] Chat reference search failed: {ex.Message}");
            _post(() =>
            {
                if (!cancellationToken.IsCancellationRequested && IsCurrentSurfaceActivation(surface, activation))
                    AvailableChatReferences.Clear();
            });
        }
    }

    private void OfferChatReferences(
        IEnumerable<(Guid Id, string? Title, string? Project, DateTimeOffset UpdatedAt)> chats)
    {
        var chips = chats.Where(chat => chat.Id != ChatId).Take(OfferedChats)
            .Select(chat => new StrataComposerChip(
                string.IsNullOrWhiteSpace(chat.Title) ? Strings.Get("NewChat") : chat.Title.Trim(),
                "💬", SecondaryText: chat.Project, Value: chat.Id.ToString(), SourceLabel: UIText.Ago(chat.UpdatedAt)))
            .ToArray();
        if (chips.SequenceEqual(AvailableChatReferences))
            return;
        AvailableChatReferences.Clear();
        foreach (var chip in chips)
            AvailableChatReferences.Add(chip);
    }

    internal RemoteChatReference[] CaptureChatReferences() =>
        ChatReferenceItems.Where(chip => chip.IsInPrompt(PromptText))
            .Select(chip => chip.InlineText is { } marker && Guid.TryParse(chip.Value, out var id)
                ? new RemoteChatReference(id, marker) : null)
            .OfType<RemoteChatReference>()
            .ToArray();

    internal void RestoreChatReferences(IEnumerable<RemoteChatReference> references)
    {
        ChatReferenceItems.Clear();
        foreach (var reference in references)
            ChatReferenceItems.Add(new StrataComposerChip(reference.InlineText, "💬", Value: reference.ChatId.ToString())
            {
                InlineText = reference.InlineText
            });
    }

    private static (string Prompt, RemoteChatReference[] References) PrependReferenceDraft(
        string returned, RemoteChatReference[] references, string draft, RemoteChatReference[] draftReferences)
    {
        if (references.Length == 0)
            return (PrependReturnedText(returned, draft), draftReferences);

        var (text, merged) = InlineChatReferenceText.Merge(
            returned, references, draft, draftReferences,
            reference => reference.ChatId, reference => reference.InlineText,
            (reference, marker) => reference with { InlineText = marker });
        return (PrependReturnedText(text, draft), merged);
    }
}
