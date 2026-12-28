using System.Diagnostics;
using System.Text.Json;
using Avalonia.Threading;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.ViewModels;

namespace Lumi.Services.Remote;

public sealed partial class LumiRemoteServer
{
    // A question owns its response stream. Never broadcast its words to other windows or devices.
    private async Task HandleSideQuestionAsync(RemoteHttpContext context, RemotePairedDevice device, CancellationToken token)
    {
        var question = context.Request.Method == "POST"
            ? Deserialize(context.Request.Body, RemoteJsonContext.Default.SideQuestion) : null;
        if (question is null || !question.IsValid())
        {
            await WriteErrorAsync(context, 400, Loc.Get("Remote_ArgumentInvalid", "question"), token);
            return;
        }

        var stream = await context.BeginEventStreamAsync(token);
        RemoteEventClient? client = null;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _cts.Token);
        lifetime.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            client = await TryRegisterPrivateStreamAsync(stream, device, context.RemoteEndPoint, context.LocalEndPoint, lifetime.Token);
            if (client is null)
                return;

            _ = CloseWhenPhoneLeavesAsync(context.Stream, client, lifetime.Token);
            var writing = client.RunAsync(lifetime.Token);
            var answering = AnswerAsync(client, question, lifetime.Token);
            await writing;
            lifetime.Cancel();
            await answering;
        }
        finally
        {
            lifetime.Cancel();
            if (client is not null)
            {
                _streams.TryRemove(client.Id, out _);
                client.Dispose();
            }
            await context.CompleteEventStreamAsync(stream);
        }
    }

    private async Task AnswerAsync(RemoteEventClient client, SideQuestion question, CancellationToken token)
    {
        void Send(string kind, string value)
        {
            if (!client.Enqueue(new RemoteEventFrame(kind, JsonSerializer.Serialize(value, RemoteJsonContext.Default.String))))
                client.Dispose();
        }

        try
        {
            var answer = await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                token.ThrowIfCancellationRequested();
                var chat = _dataStore.Data.Chats.FirstOrDefault(c => c.Id == question.ChatId)
                    ?? throw new InvalidOperationException(Loc.Remote_ChatNotFound);
                var owner = RemoteProjector.ResolveChatOwner(_main, chat.Id) ?? _main.ChatVM;
                return await owner.AnswerSideQuestionAsync(chat, question, text => Send(SideQuestion.Delta, text), token);
            });
            Send(SideQuestion.Answer, answer);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (SideQuestionBlockedException)
        {
            Send(SideQuestion.Blocked, "");
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("[Remote] Side question failed: {0}", ex.Message);
            Send(SideQuestion.Error, "");
        }
        finally
        {
            client.Complete();
        }
    }
}
