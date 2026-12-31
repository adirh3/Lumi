using System.ComponentModel;
using Lumi.Models;
using Lumi.Remote.Protocol;

namespace Lumi.Services.Remote;

internal sealed partial class RemoteCommandRouter
{
    private async Task<RemoteCommandResult> AskLumiAsync(RemoteCommand command, bool readOnly, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RemotePairedDevice? Caller() => _dataStore.Data.Settings.HubEnabled
            ? _dataStore.SnapshotRemotePairedDevices().FirstOrDefault(d => d.IsComputer && d.DeviceId == command.AuthenticatedDeviceId)
            : null;
        if (Caller() is not { } device)
            return Fail("Ask Lumi requires a paired computer in Devices.");

        var previous = command.Get("questionId");
        var message = command.Get("message") ?? "";
        if (!readOnly)
        {
            if (string.IsNullOrWhiteSpace(message) || message.Length > RemoteProtocol.MobileUserTextLimit
                || !Guid.TryParseExact(command.RequestId, "N", out _))
                return Fail("A message and a valid request id are required.");
            // The command cache covers retries in this process. The chat's receipt survives a restart.
            if (FindQuestion(command.RequestId) is { } accepted)
                return Success("accepted", accepted.Id);
        }

        Chat chat;
        if (previous is not null || readOnly)
        {
            if (!Guid.TryParseExact(previous, "N", out _) || FindQuestion(previous) is not { } found)
                return Fail("This question is missing or no longer the latest one from this computer.");
            chat = found;
        }
        else
        {
            // Don't publish an empty chat if this computer can't use its default model.
            var model = _dataStore.Data.Settings.NewChatModel;
            try
            {
                await _main.ChatVM.EnsureNewChatModelReadyAsync(model, ct);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException)
            {
                return Fail(ex.Message);
            }
            ct.ThrowIfCancellationRequested();
            if (Caller()?.PairedAt != device.PairedAt || model != _dataStore.Data.Settings.NewChatModel)
                return Fail("The pairing or default model changed. No question was sent.");

            var create = new RemoteCommand(RemoteProtocol.Actions.CreateChat) { KeepHostInBackground = true };
            var result = await CreateChatAsync(create.With("title",
                $"{device.DeviceName} · {PhoneNotificationText.Line(message, 48)}"));
            if (!result.Ok || _dataStore.FindChat(result.ChatId) is not { } created)
                return Fail("Lumi couldn't start a chat on the other computer.");
            chat = created;
        }

        using var lease = await ResolveChatOwnerAsync(chat, inBackground: true);
        if (lease.Surface is not { } owner || owner.CurrentChat != chat)
            return Fail("The computer or chat is no longer available.");

        if (readOnly)
            await WaitForLumiReplyAsync(chat, command.GetInt("waitSeconds") ?? 0, ct);

        // The user may have taken over the chat while we were loading it or waiting. A receipt
        // never authorizes reading a later turn, or steering it with a follow-up.
        ct.ThrowIfCancellationRequested();
        var prompt = chat.Messages.FindLastIndex(m => m.Role == "user");
        var current = previous is null ? prompt < 0
            : prompt >= 0 && chat.LastRemoteDeviceId == device.DeviceId && chat.LastRemoteRequestId == previous
              && chat.Messages[prompt].RemoteRequestId == previous && RemoteChatSender.IsFromComputer(chat.Messages[prompt].Author);
        if (!current || Caller()?.PairedAt != device.PairedAt || _dataStore.FindChat(chat.Id) != chat)
            return Fail("The pairing or conversation has changed. Do not resend automatically.");

        if (readOnly)
            return LumiReply(chat, prompt);

        using var reservation = owner.TryReserveExternalSend(chat.Id);
        if (reservation is null || owner.IsEditingMessage)
            return Fail("This conversation is busy or paused. Check the previous question instead.");
        var project = _dataStore.Data.Projects.Find(p => p.Id == chat.ProjectId);
        var started = await owner.StartExternalMessageAsync(chat, message, RemoteChatSender.AuthorForComputer(device.DeviceName),
            ct, reservationToken: reservation.Token, reservedProjectId: chat.ProjectId, reservedProjectDirectory: project?.WorkingDirectory,
            remoteDeviceId: device.DeviceId, remoteRequestId: command.RequestId);
        return started.Accepted ? Success("accepted", chat.Id)
            : Fail(started.Error ?? "Lumi couldn't start this question.");

        Chat? FindQuestion(string id) => _dataStore.Data.Chats.Find(c =>
            c.LastRemoteDeviceId == device.DeviceId && c.LastRemoteRequestId == id);
    }

    private static async Task WaitForLumiReplyAsync(Chat chat, int seconds, CancellationToken ct)
    {
        // Wait for assistant readiness, not session idle: a shell can outlive the answer.
        bool Working() => chat.IsRunning && !chat.IsPaused && !chat.IsAwaitingInput && !chat.IsAwaitingApproval;
        if (seconds <= 0 || !Working())
            return;

        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (!Working())
                changed.TrySetResult();
        }
        chat.PropertyChanged += OnChanged;
        try
        {
            await changed.Task.WaitAsync(TimeSpan.FromSeconds(Math.Min(seconds, 10)), ct);
        }
        catch (TimeoutException) { /* The caller can check the same question again. */ }
        finally { chat.PropertyChanged -= OnChanged; }
    }

    private static RemoteCommandResult LumiReply(Chat chat, int prompt)
    {
        if (chat.IsPaused)
            return Success("paused", chat.Id);
        if (chat.IsAwaitingInput || chat.IsAwaitingApproval)
            return Success("needs_input", chat.Id);
        if (chat.IsRunning)
            return Success("working", chat.Id);

        var (last, text) = AssistantProgress.AnswerAfter(chat.Messages, prompt);
        if (last is null || last.IsStreaming || chat.UnfinishedTurn != UnfinishedChatTurn.None
            || chat.Messages.FindLastIndex(m => m.ParentToolCallId is null && (m.Role == "error" || m.IsInterrupted))
                > chat.Messages.LastIndexOf(last))
            return Fail("Lumi stopped or couldn't finish this answer. Check the chat on that computer.");
        const int limit = 12_000;
        return new RemoteCommandResult
        {
            Ok = true, ChatId = chat.Id, Message = text.Length > limit ? "truncated" : "answered",
            Text = PhoneNotificationText.Truncate(text, limit)
        };
    }
}
