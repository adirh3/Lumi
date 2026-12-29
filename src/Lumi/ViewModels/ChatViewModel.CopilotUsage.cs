using System.Diagnostics;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace Lumi.ViewModels;

public partial class ChatViewModel
{
    public bool ShowsCopilotCreditUsage => CurrentChat is { AgentRuntimeId: null } chat
        && CopilotChatUsage.IsVisibleFor(
            chat,
            !_dataStore.Data.Settings.UseBYOKOnly
            && !ByokConfigHelper.IsByokModel(ResolveSelectedModelForChat(chat)));

    public string? CopilotCreditsDisplay => CurrentChat?.CopilotCreditUsage?.ReportedNanoAiu is { } amount
        ? amount is > 0 and < 1_000_000
            ? "<" + 0.001.ToString("N3", Loc.Culture)
            : (amount / 1e9).ToString("#,0.###", Loc.Culture)
        : null;

    public string CopilotCreditUsageDetail => CurrentChat?.CopilotCreditUsage switch
    {
        { ReportedNanoAiu: not null, IsPartial: true } => Loc.Chat_CopilotUsagePartial,
        { ReportedNanoAiu: not null } => Loc.Chat_CopilotUsageCaption,
        _ => Loc.Chat_CopilotUsageUnavailable,
    };

    private void NotifyCopilotCreditUsageChanged()
    {
        OnPropertyChanged(nameof(ShowsCopilotCreditUsage));
        OnPropertyChanged(nameof(CopilotCreditsDisplay));
        OnPropertyChanged(nameof(CopilotCreditUsageDetail));
    }

    private void BeginCopilotUsageSession(Chat chat, string sessionId, bool isCopilot, bool replacedExistingSession = false)
    {
        if (isCopilot)
        {
            SetChatCopilotUsage(chat, CopilotChatUsage.BeginSession(
                chat.CopilotCreditUsage, sessionId, replacedExistingSession && chat.CopilotCreditUsage is null),
                persist: false);
        }
    }

    internal void MarkChatCopilotUsagePending(Chat chat, string sessionId, ChatRuntimeState runtime)
    {
        var activeModel = runtime.ActiveModelId ?? ResolveSelectedModelForChat(chat);
        if (_dataStore.Data.Settings.UseBYOKOnly
            || ByokConfigHelper.IsByokModel(activeModel)
            || chat.CopilotSessionId != sessionId)
            return;

        // Older reads may finish after another model call or compaction starts.
        runtime.CopilotUsageReadVersion++;
        var usage = UsageForSession(chat, sessionId);
        if (chat.CopilotCreditUsage != usage || !usage.SessionPartial)
            SetChatCopilotUsage(chat, usage with { SessionPartial = true });
    }

    private static CopilotChatUsage UsageForSession(Chat chat, string sessionId)
        => chat.CopilotCreditUsage is { } usage && usage.SessionId == sessionId
            ? usage : CopilotChatUsage.BeginSession(chat.CopilotCreditUsage, sessionId);

    private void SetChatCopilotUsage(Chat chat, CopilotChatUsage usage, bool persist = true)
    {
        if (chat.CopilotCreditUsage == usage)
            return;

        chat.CopilotCreditUsage = usage;
        if (CurrentChat?.Id == chat.Id)
            NotifyCopilotCreditUsageChanged();
        _chatEvents.PublishCopilotUsageChanged(chat.Id);
        if (persist)
            QueueSaveChatIndex(chat);
    }

    internal async Task RefreshChatCopilotUsageAsync(
        Chat chat, IAgentSession session, CancellationToken cancellationToken = default, bool beforeForkWork = false)
    {
        if (chat.CopilotSessionId != session.SessionId)
            return;

        var runtime = GetOrCreateRuntimeState(chat.Id);
        if (runtime.SessionDisableGitHubCapi && chat.CopilotCreditUsage is null)
            return;

        var readVersion = ++runtime.CopilotUsageReadVersion;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
#pragma warning disable GHCP001, MCPSDK001 // The pinned runtime exposes session-scoped usage snapshots.
            var result = await session.GetUsageAsync(timeout.Token);
#pragma warning restore GHCP001, MCPSDK001
            if (timeout.IsCancellationRequested || runtime.CopilotUsageReadVersion != readVersion
                || (_runtimeStates.TryGetValue(chat.Id, out var owner) && !ReferenceEquals(owner, runtime)))
                return;

            ApplyChatCopilotUsageSnapshot(chat, session.SessionId, result, beforeForkWork);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Lumi] Could not read chat Copilot credits ({ex.GetType().Name}).");
        }
    }

    internal void ApplyChatCopilotUsageSnapshot(Chat chat, string sessionId, UsageGetMetricsResult result, bool beforeForkWork = false)
    {
        // A replaced session's final read can arrive late. Accept it only while that session
        // still owns the stored subtotal.
        if ((chat.CopilotSessionId != sessionId && chat.CopilotCreditUsage?.SessionId != sessionId)
            || !_dataStore.Data.Chats.Contains(chat))
            return;

        if (chat.CopilotCreditUsage is null
            && result.ProviderModelMetrics?.Any(model => model.Provider?.Kind == ModelProviderKind.Copilot) != true)
            return;

        SetChatCopilotUsage(chat, UsageForSession(chat, sessionId).Apply(result, beforeForkWork));
    }

    internal Task SaveIdleChatAsync(Chat chat, Task usageRefresh)
    {
        _dataStore.MarkChatChanged(chat);
        return SaveChatAsync(chat, saveIndex: false, releaseIfInactive: CurrentChat?.Id != chat.Id, beforeRelease: usageRefresh);
    }
}
