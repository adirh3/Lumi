using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Copilot;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.UI;

namespace Lumi.ViewModels;

/// <summary>
/// Going back to an earlier message. An edit discards the conversation from the edited message on;
/// it can also put back the files the agent changed since, which the session captured as it worked.
/// The edit bar offers them, with the list of files, before anything changes; the message sent in
/// place of the edited one then says what happened to them.
/// </summary>
public partial class ChatViewModel : IMessageEdit
{
    /// <summary>The files the edit can put back, or null when it can't put back any.</summary>
    [ObservableProperty] private FileRewindOffer? _editFileRewind;
    object? IMessageEdit.EditFileRewind => EditFileRewind;
    ICommand IMessageEdit.CancelComposerEditCommand => CancelComposerEditCommand;

    /// <summary>Why the edit can't offer to put files back right now, when that is worth saying.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEditRewindNote))]
    private string? _editRewindNote;

    public bool HasEditRewindNote => EditRewindNote is not null;

    /// <summary>True while the edit is still finding out which files it can put back, once that takes long enough to say so.</summary>
    [ObservableProperty] private bool _isCheckingEditFiles;

    /// <summary>
    /// How long the edit bar waits to learn which files it can put back before going without. A live
    /// session answers at once and a bare resume in a fraction of a second; this only bounds a runtime
    /// that has stopped answering.
    /// </summary>
    private static readonly TimeSpan EditRewindReadBudget = TimeSpan.FromSeconds(10);

    /// <summary>How long the read runs before the bar says it's looking, so a quick one never flashes the line.</summary>
    private static readonly TimeSpan EditRewindCheckingDelay = TimeSpan.FromMilliseconds(400);

    private CancellationTokenSource? _editRewindCts;

    /// <summary>Reads, for the edit bar, which files going back to before <paramref name="message"/> would put back.</summary>
    private void OfferEditFileRewind(Chat chat, ChatMessage message)
    {
        ClearEditFileRewind();
        // The edit is sent with the model the composer has for it: the edited message's own, unless another is
        // picked while editing (see OnSelectedModelChanged).
        if (chat.RuntimeSessionId is not { Length: > 0 } sessionId || !CapabilitiesFor(chat).CanRewind
            || !EditResumesSession(chat, SelectedModel))
        {
            return;
        }

        var cts = new CancellationTokenSource(EditRewindReadBudget);
        _editRewindCts = cts;
        _ = ReadAsync(cts.Token);

        async Task ReadAsync(CancellationToken ct)
        {
            try
            {
                var userMessagesBefore = await _dataStore.CountUserMessagesBeforeAsync(chat, message);
                var read = ReadFilesToPutBackAsync(chat, sessionId, userMessagesBefore, ct);
                if (await Task.WhenAny(read, Task.Delay(EditRewindCheckingDelay, ct)) != read
                    && ReferenceEquals(_editRewindCts, cts))
                {
                    IsCheckingEditFiles = true;
                }

                // The token ends the read at its budget, but a runtime that has stopped answering can ignore it (see
                // ForkSessionAtTurnAsync): the wait is bounded too, so the bar never stays checking.
                var preview = await read.WaitAsync(EditRewindReadBudget);
                if (preview is null || !ReferenceEquals(_editRewindCts, cts))
                    return;

                EditFileRewind = FileRewindOffer.From(preview);
                EditRewindNote = preview.IsBusy ? Loc.Rewind_FilesBusy : null;
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                // The edit still works; it just leaves the files as they are.
                Trace.TraceWarning("[Rewind] Could not read which files an edit can put back: {0}", ex.Message);
            }
            finally
            {
                if (ReferenceEquals(_editRewindCts, cts))
                {
                    _editRewindCts = null;
                    IsCheckingEditFiles = false;
                }

                cts.Dispose();
            }
        }
    }

    /// <summary>
    /// Which files going back to the turn after <paramref name="userMessagesBefore"/> user messages would
    /// put back, or null when the session can't say.
    /// </summary>
    /// <remarks>
    /// A session that isn't live is read through a bare handle, as a fork reads it: a full resume
    /// would also build the prompt, run capability discovery and wait for connectors, seconds the
    /// bar shouldn't spend on a read. The edit resumes the session properly when it is sent.
    /// </remarks>
    private async Task<RewindFilesPreview?> ReadFilesToPutBackAsync(
        Chat chat,
        string sessionId,
        int userMessagesBefore,
        CancellationToken ct)
    {
        // A release of the chat's session still in flight is waited out, as a resume would wait for it.
        await AwaitPendingSessionReleaseAsync(chat.Id, ct);
        ct.ThrowIfCancellationRequested();
        var service = _agentRuntimes.ForChat(chat).RequireService();
        switch (GetForkSessionHold(service, sessionId, out var live))
        {
            case ForkSessionHold.Live:
                return await PreviewAsync(live!, ct);
            case ForkSessionHold.Recovering:
                return null;
        }

        var read = service.UseResumedSessionReadOnlyAsync(sessionId, PreviewAsync, ct);
        // The bare handle is released when the read ends. Tracked as a pending release, it keeps this
        // surface from resuming the chat's own session (a send, say) while the handle is still out.
        TrackPendingSessionRelease(chat.Id, read.ContinueWith(
            static _ => { },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default));
        return await read;

        async Task<RewindFilesPreview?> PreviewAsync(IAgentSession session, CancellationToken token)
            => await FindSessionTurnAsync(session, userMessagesBefore, token) is { } turn
                ? await session.PreviewRewindAsync(turn, token)
                : null;
    }

    /// <summary>
    /// Whether an edit sent with <paramref name="model"/> goes back in the chat's saved session.
    /// Any valid model allowed by the current account policy resumes the same session unless a full
    /// session rebuild is already pending.
    /// </summary>
    private bool EditResumesSession(Chat chat, string? model)
        => !_pendingSessionInvalidations.Contains(chat.Id)
            && !ResolveModelRouteForChat(model).IsInvalidByok
            && !IsModelBlockedByByokOnlyFlag(model);

    /// <summary>
    /// A model picked while editing is the one the edit is sent with. When it moves the edit into or out
    /// of the chat's session, the bar's offer follows.
    /// </summary>
    partial void OnSelectedModelChanged(string? oldValue, string? newValue)
    {
        OnPropertyChanged(nameof(ComposerRunOptions));
        if (IsEditingMessage
            && !_suppressModelSelectionSideEffects
            && CurrentChat is { } chat
            && _editingUserMessage is { } message
            && EditResumesSession(chat, oldValue) != EditResumesSession(chat, newValue))
        {
            OfferEditFileRewind(chat, message);
        }
    }

    /// <summary>Withdraws the edit bar's offer, stopping a read still running.</summary>
    private void ClearEditFileRewind()
    {
        _editRewindCts?.Cancel();
        _editRewindCts = null;
        EditFileRewind = null;
        EditRewindNote = null;
        IsCheckingEditFiles = false;
    }

    /// <summary>
    /// The session's <c>user.message</c> event that starts the turn of the chat's user message with
    /// <paramref name="userMessagesBefore"/> user messages before it, or null when the chat and its
    /// session don't line up (a session rebuilt from a replayed transcript, say).
    /// </summary>
    private static async Task<string?> FindSessionTurnAsync(
        IAgentSession session, int userMessagesBefore, CancellationToken ct)
    {
        var events = await session.GetEventsAsync(ct);
        return PendingTurnRecoveryAnalyzer.SelectEditTruncationTarget(events, userMessagesBefore)?.Id.ToString();
    }

    /// <summary>How long an edit of a stopped message waits for its session to settle before keeping the edit unsent.</summary>
    private static readonly TimeSpan StoppedTurnSettleBudget = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Each chat's newest message sent to start a turn, while its turn can still be found in the session by the ID
    /// the message carries. Kept apart from the chat's runtime state, which leaving an idle chat releases, so an
    /// edit after Stop still finds the turn once the person comes back. UI-thread only.
    /// </summary>
    private readonly Dictionary<Guid, SentTurn> _sentTurns = new();

    /// <summary>Starts tracking <paramref name="message"/>'s turn in <paramref name="chat"/>; with none, a turn its edit can't find by an ID.</summary>
    private void TrackSentTurn(Chat chat, ChatMessage? message)
    {
        if (message is null)
            _sentTurns.Remove(chat.Id);
        else
            _sentTurns[chat.Id] = new SentTurn(message.Id, chat.RuntimeSessionId);
    }

    /// <summary>
    /// Notes that the chat's newest message goes to Copilot in <paramref name="session"/>: from here the session may
    /// record it. A message that goes without its ID can't be found by it, so its turn is no longer tracked.
    /// </summary>
    private void NoteHandOff(Chat chat, IAgentSession session, string? clientTurnId)
    {
        if (!_sentTurns.TryGetValue(chat.Id, out var turn))
            return;
        if (string.Equals(turn.ClientTurnId, clientTurnId, StringComparison.Ordinal))
            turn.HandOff(session.SessionId);
        else
            _sentTurns.Remove(chat.Id);
    }

    /// <summary>
    /// Settles an edit of the message whose turn Stop interrupted, before the chat cuts anything. Its turn is
    /// found by the ID the message carried (<see cref="SentTurn"/>), not by counting turns, which a stopped
    /// turn or a session rebuilt from a replayed transcript throws off: a message Lumi never handed to Copilot
    /// isn't in the session, and one it handed off is rewound by its own event once the session settles. The
    /// edit goes to the same session, so the session is resumed first either way. Null when the edit isn't of
    /// that message, or the chat's session is no longer the one the turn started in (one set up in its place
    /// holds none of the chat's earlier turns), or it runs on an agent that doesn't rewind: the edit then goes back
    /// as any other does.
    /// </summary>
    private async Task<(StoppedTurnRewind Outcome, RewindFilesOutcome? Files)?> SettleStoppedTurnEditAsync(
        Chat chat, ChatMessage message, string? model, RewindFilesPreview? restoreFiles, CancellationToken ct)
    {
        if (!_sentTurns.TryGetValue(chat.Id, out var turn)
            || !turn.IsStopped
            || turn.MessageId != message.Id
            || turn.SessionId is not { } sessionId
            || !string.Equals(sessionId, chat.RuntimeSessionId, StringComparison.Ordinal)
            || !CapabilitiesFor(chat).CanRewind
            || !EditResumesSession(chat, model))
        {
            return null;
        }

        try
        {
            if (await GetOrResumeSessionAsync(chat, ct) is not { } session
                || !string.Equals(session.SessionId, sessionId, StringComparison.Ordinal))
            {
                return (StoppedTurnRewind.Unconfirmed, null);
            }
            if (!turn.IsHandedOff)
                return (StoppedTurnRewind.Unrecorded, null);

            var (confirmed, eventId) = await session.FindRecordedTurnAsync(turn.ClientTurnId, StoppedTurnSettleBudget, ct);
            if (!confirmed)
                return (StoppedTurnRewind.Unconfirmed, null);
            if (eventId is null)
                return (StoppedTurnRewind.Unrecorded, null);
            // The edit cuts the chat to match the rewound session, which it does only in the chat on screen.
            if (CurrentChat?.Id != chat.Id)
                return (StoppedTurnRewind.Unconfirmed, null);

            // Once asked, the rewind runs to its answer: whether it happened decides what the chat keeps. Copilot may cut
            // the history and lose its answer, so a failed request is settled by what the session still records.
            var rewind = await session.RewindStoppedTurnAsync(
                eventId, turn.ClientTurnId, restoreFiles, OwningSessionAsync, StoppedTurnSettleBudget);
            return rewind.HistoryRewound
                ? (StoppedTurnRewind.Rewound, rewind.Files)
                : (StoppedTurnRewind.Unconfirmed, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("[Rewind] Could not confirm the stopped turn an edit replaces: {0}", ex.Message);
            return (StoppedTurnRewind.Unconfirmed, null);
        }

        // The chat's session while it is still the one the turn started in.
        async Task<IAgentSession?> OwningSessionAsync()
            => await GetOrResumeSessionAsync(chat, CancellationToken.None) is { } live
               && string.Equals(live.SessionId, sessionId, StringComparison.Ordinal)
                ? live
                : null;
    }

    /// <summary>Shows what going back did to the files under <paramref name="message"/>, wherever it is shown.</summary>
    private void ShowFileRewind(ChatMessage message, RewindFilesOutcome outcome)
    {
        message.FileRewind = outcome;
        foreach (var shown in Messages)
        {
            if (ReferenceEquals(shown.Message, message))
                shown.ShowFileRewind(outcome);
        }
    }
}

/// <summary>
/// A message sent to start a turn, with the ID it carries to Copilot (<c>ClientTurnId</c>). Copilot keeps the ID on
/// the message's <c>user.message</c> event, so an edit after Stop finds the turn by it instead of by counting turns.
/// </summary>
internal sealed class SentTurn(Guid messageId, string? sessionId)
{
    public Guid MessageId { get; } = messageId;

    public string ClientTurnId { get; } = IdOf(messageId);

    /// <summary>The chat's session when the turn started, and from the hand-off the session the message went to.</summary>
    public string? SessionId { get; private set; } = sessionId;

    /// <summary>True once Lumi handed the message to Copilot: from then on the session may record it.</summary>
    public bool IsHandedOff { get; private set; }

    /// <summary>True once Stop interrupted the turn.</summary>
    public bool IsStopped { get; set; }

    public void HandOff(string sessionId)
    {
        SessionId = sessionId;
        IsHandedOff = true;
    }

    public static string IdOf(Guid messageId) => messageId.ToString("D");
}
