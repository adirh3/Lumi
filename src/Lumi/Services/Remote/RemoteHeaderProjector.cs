using System;
using System.Collections.Generic;
using System.Linq;
using Lumi.Models;
using Lumi.Remote.Protocol;
using Lumi.ViewModels;

namespace Lumi.Services.Remote;

/// <summary>What a chat's header shows on another device, from the surface that has the chat on this PC.</summary>
internal static class RemoteHeaderProjector
{
    /// <summary>Null while nothing runs, as this PC's own pill is hidden then.</summary>
    public static RemoteRunningSummary? Summarize(ChatViewModel surface) => !surface.ShowHeaderRunning ? null : new(
        surface.HasBackgroundActivity ? surface.RunningSessionActivities.Count : 0,
        surface.RunningSubagentCount,
        surface.HasRunningCommands,
        surface.HeaderRunningAgents is { Count: > 0 } agents
            ? agents.Select(static agent => new RemoteAgentFace(agent.Initial, agent.AccentIndex)).ToList()
            : null);

    public static List<RemoteRunningTask> ListRunning(ChatViewModel surface, IReadOnlyCollection<string> open) =>
        surface.RunningSessionActivities.Take(RemoteProtocol.MobileStatusCollectionCountLimit).Select(task => new RemoteRunningTask
        {
            Id = task.Id,
            Kind = task.Kind switch
            {
                SessionActivityKind.Command => RemoteRunningKind.Command,
                SessionActivityKind.Agent => RemoteRunningKind.Agent,
                _ => RemoteRunningKind.Task
            },
            Title = Clip(task.Title) ?? "",
            Owner = Clip(task.Owner) ?? "",
            Initial = task.Initial,
            Accent = task.AccentIndex,
            Detail = Clip(task.Run is { } run ? run.ModelDisplayName : task.Detail),
            Activity = Clip(task.Run is { } live ? live.LatestActivityText : task.Activity),
            StartedAt = task.StartedAt,
            Progress = (task.Run?.ProgressValue ?? task.ProgressValue) is var progress and >= 0 ? progress : null,
            HasOutput = task.CanExpand,
            // What a phone doesn't show doesn't travel.
            Output = task.CanExpand && open.Contains(task.Id) ? task.Output : null,
            Agent = task.Run is { } agent ? RemoteWorkCards.ToRun(agent) : null
        }).ToList();

    /// <summary>The details, or without a surface what the chat itself keeps.</summary>
    public static RemoteContextWindow DescribeContext(ChatViewModel? surface, Chat chat)
    {
        if (surface is null)
            return new() { CurrentTokens = StoredTokens(chat), TokenLimit = chat.ContextTokenLimit };

        var shares = surface.ContextBreakdownItems.ToDictionary(static share => share.LabelKey, static share => share.Tokens);
        return new()
        {
            CurrentTokens = surface.ContextCurrentTokens,
            TokenLimit = surface.ContextTokenLimit,
            CompactionThreshold = surface.ContextCompactionThreshold,
            ConversationTokens = shares.GetValueOrDefault(UI.ContextWindowWords.Conversation),
            InstructionTokens = shares.GetValueOrDefault(UI.ContextWindowWords.Instructions),
            ToolTokens = shares.GetValueOrDefault(UI.ContextWindowWords.Tools),
            Model = Clip(surface.ContextModelDisplay),
            IsBusy = surface.IsContextPanelBusy,
            CanRefresh = surface.CanRefreshContextDetails,
            CanCompact = surface.CanCompactContext,
            Error = Clip(surface.ContextDetailsError),
            LastCompaction = Clip(surface.ContextLastCompactionDisplay)
        };
    }

    /// <summary>A count that was only an estimate isn't shown, here either.</summary>
    public static long StoredTokens(Chat chat) => chat.HasExactContextUsage ? chat.ContextCurrentTokens : 0;

    private static string? Clip(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : RemoteProtocol.TruncateForMobile(text, RemoteProtocol.MobileStatusValueLimit);
}