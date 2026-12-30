using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.ViewModels;

namespace Lumi.Services.Remote;

// What a chat's header and its Workspace open on another device, and what its cards and bars do.
internal sealed partial class RemoteCommandRouter
{
    /// <summary>What takes longer to answer goes on here, and the phone asks again.</summary>
    private static readonly TimeSpan DetailsWait = TimeSpan.FromSeconds(8);

    /// <summary>A Workspace shows what it has by then, as here. Git takes longer in a large repository.</summary>
    private static readonly TimeSpan WorkspaceWait = TimeSpan.FromSeconds(1);

    /// <summary>Reads one part of what a chat's header or its Workspace opens. Null when there is no such chat.</summary>
    /// <param name="item">What a row of the Workspace opens, by the id or name it was listed with.</param>
    /// <param name="known">The version of the Workspace the device has.</param>
    public async Task<RemoteChatDetails?> ReadChatDetailsAsync(
        Guid chatId,
        string? part,
        bool refresh,
        IReadOnlyCollection<string> openTasks,
        CancellationToken cancellationToken,
        string? item = null,
        string? known = null)
    {
        if (_dataStore.FindChat(chatId) is not { } chat)
            return null;

        var details = new RemoteChatDetails { ChatId = chatId };
        var owner = TryResolveRegisteredOwner(chatId) is { } registered && registered.CurrentChat?.Id == chatId ? registered : null;
        switch (part)
        {
            case RemoteChatDetails.FactsPart:
                // Only a chat this PC has open has counted its files.
                details.Facts = new RemoteChatFacts(
                    chat.CreatedAt, _main.ChatVM.CountChatMessages(chat), owner?.Workspace.Files.TotalCount ?? 0);
                break;
            case RemoteChatDetails.ContextPart:
                details.Context = await ReadContextAsync(chat, refresh, cancellationToken);
                break;
            case RemoteChatDetails.RunningPart when owner is not null:
                await owner.RefreshBackgroundActivityAsync();
                details.Running = RemoteHeaderProjector.ListRunning(owner, openTasks);
                details.RunningNotice = owner.BackgroundActivityNotice;
                break;
            case RemoteChatDetails.RunningPart:
                details.Running = [];
                break;
            case RemoteChatDetails.StrategyPart:
                // A team's page doesn't need a participant's transcript, history or checkout.
                details.Strategy = RemoteWorkspaceProjector.PageFor(_main.ChatVM, chat)?.ReadPage(known);
                break;
            case RemoteChatDetails.WorkspacePart or RemoteChatDetails.EditPart or RemoteChatDetails.SkillPart:
                await ReadWorkspaceAsync(details, chat, part, item, known, cancellationToken);
                break;
        }

        return details;
    }

    private async Task ReadWorkspaceAsync(
        RemoteChatDetails details, Chat chat, string part, string? item, string? known, CancellationToken cancellationToken)
    {
        var lease = await ResolveChatOwnerAsync(chat, inBackground: true);
        if (lease.Surface is not { } surface || surface.CurrentChat?.Id != chat.Id)
        {
            lease.Dispose();
            return;
        }

        try
        {
            await surface.FillWorkspaceAsync(part == RemoteChatDetails.WorkspacePart ? WorkspaceWait : DetailsWait, cancellationToken);
            if (surface.CurrentChat?.Id != chat.Id)
                return;

            var scope = RemoteGitChangesService.CaptureScope(_dataStore, chat);
            switch (part)
            {
                case RemoteChatDetails.WorkspacePart:
                    var workspace = RemoteWorkspaceProjector.Describe(surface, scope);
                    details.Workspace = await Task.Run(() => RemoteWorkspaceProjector.Since(known, workspace), cancellationToken);
                    break;
                case RemoteChatDetails.EditPart:
                    details.Edit = await RemoteWorkspaceProjector.ReadEditAsync(surface, scope.Directory, item, cancellationToken);
                    break;
                case RemoteChatDetails.SkillPart:
                    details.Skill = RemoteWorkspaceProjector.ReadSkill(surface, item);
                    break;
            }
        }
        finally
        {
            // Releasing the surface mid-read would make the next refresh start the history load over.
            ReleaseWhenDone(lease, surface.WorkspaceHistoryReading);
        }
    }

    private async Task<RemoteContextWindow> ReadContextAsync(Chat chat, bool refresh, CancellationToken cancellationToken)
    {
        // The chat's own Copilot session tells the details, resumed if need be, as when the card opens on this PC.
        var lease = await ResolveChatOwnerAsync(chat, inBackground: true);
        if (lease.Surface is not { } surface || surface.CurrentChat?.Id != chat.Id)
        {
            lease.Dispose();
            return RemoteHeaderProjector.DescribeContext(null, chat);
        }

        // One already under way answers this one too.
        var reading = surface.IsContextPanelBusy ? Task.CompletedTask
            : (refresh ? surface.RefreshContextDetailsCommand : surface.OpenContextDetailsCommand).ExecuteAsync(null);
        try
        {
            await reading.WaitAsync(DetailsWait, cancellationToken);
        }
        catch (TimeoutException)
        {
        }
        finally
        {
            ReleaseWhenDone(lease, reading);
        }

        return RemoteHeaderProjector.DescribeContext(surface, chat);
    }

    private async Task<RemoteCommandResult> CompactContextAsync(RemoteCommand command)
    {
        if (ResolveExplicitChat(command) is not { } chat)
            return Fail(Loc.Remote_ChatNotFound);

        var lease = await ResolveChatOwnerAsync(chat, command);
        if (lease.Surface is not { } surface || surface.CurrentChat?.Id != chat.Id || !surface.CanCompactContext)
        {
            lease.Dispose();
            return Fail(Loc.Get("Chat_ContextWindow_Busy"), chat.Id);
        }

        ReleaseWhenDone(lease, surface.CompactContextCommand.ExecuteAsync(null));
        return Success(Loc.Get("Chat_ContextWindow_Compacting"), chat.Id);
    }

    /// <summary>Keeps a chat's surface for work that outlasts the request that started it. The chat shows how it ended.</summary>
    private static async void ReleaseWhenDone(ChatOwner lease, Task work)
    {
        using (lease)
            await work.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
    }

    private async Task<RemoteCommandResult> SetChatPausedAsync(RemoteCommand command)
    {
        if (ResolveExplicitChat(command) is not { } chat)
            return Fail(Loc.Remote_ChatNotFound);
        if (command.GetBool("paused") is not { } paused)
            return Fail(Loc.Get("Remote_ArgumentInvalid", "paused"), chat.Id);

        // The page controls the whole group, even when this participant has nothing running.
        // A chat's own pause button still controls just what it does on the PC.
        if (command.Arguments.ContainsKey("workspace"))
        {
            if (command.GetGuid("workspace") is not { } key
                || _main.ChatVM.Strategies?.Configuration(chat)?.Workspace?.Invoke() is not IChatPauseTarget target
                || target is not ChatWorkspacePage page || page.Key != key)
                return Fail(Loc.Get("Remote_ChatActionExpired"), chat.Id);

            var error = await target.SetPausedAsync(paused);
            return error is null ? Success("", chat.Id) : Fail(error, chat.Id);
        }

        // The reply can end while the tap is on its way. As on the desktop, there is then nothing left to pause.
        if (paused && !chat.CanPause)
            return Success("", chat.Id);

        if (paused || chat.IsPaused)
        {
            var error = await _main.SetChatPausedAsync(chat, paused);
            return error is null ? Success("", chat.Id) : Fail(error, chat.Id);
        }

        // An unfinished reply goes on in the chat's own surface, as its Resume does on this PC.
        using var lease = await ResolveChatOwnerAsync(chat, command);
        if (lease.Surface is not { } surface || surface.CurrentChat?.Id != chat.Id)
            return Fail(Loc.Remote_ChatLiveSurfaceActivationFailed, chat.Id);
        await surface.ResumeChatCommand.ExecuteAsync(null);
        return surface.PauseError is { } failed ? Fail(failed, chat.Id) : Success("", chat.Id);
    }
}
