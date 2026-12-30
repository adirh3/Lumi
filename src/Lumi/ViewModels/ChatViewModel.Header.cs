using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using Lumi.Localization;
using Lumi.Models;
using Lumi.UI;

namespace Lumi.ViewModels;

/// <summary>
/// The floating chat header: who the chat is, what Lumi is doing right now and which agents are
/// running. Everything here is derived from state the chat already owns.
/// </summary>
public partial class ChatViewModel : IChatFacts, INewChatCheckout, IRunningWork
{
    IChangeTotals? ICheckout.WorkspaceGit => WorkspaceGit;
    ICommand INewChatCheckout.ShowGitChangesCommand => ShowGitChangesCommand;
    IEnumerable IRunningWork.HeaderRunningAgents => HeaderRunningAgents;
    IEnumerable IRunningWork.RunningSessionActivities => RunningSessionActivities;
    ICommand IRunningWork.StopGenerationCommand => StopGenerationCommand;

    /// <summary>The chat's identity mark, or null when it has no project or agent.</summary>
    [ObservableProperty] private ChatMark? _headerMark;

    /// <summary>Up to three running sub-agents, for the header's avatar stack.</summary>
    [ObservableProperty] private IReadOnlyList<SubagentToolCallItem> _headerRunningAgents = [];

    /// <summary>
    /// What Lumi is doing right now, for the header pill that keeps the live step in view while the
    /// transcript is scrolled away from it. Falls back to the turn's status, then to "Working…".
    /// </summary>
    public string HeaderActivityText
    {
        get
        {
            var live = _transcriptBuilder.LiveActivityLabel;
            if (!string.IsNullOrWhiteSpace(live))
                return live;

            return string.IsNullOrWhiteSpace(StatusText) ? Loc.ToolGroup_Working : StatusText;
        }
    }

    /// <summary>"2 agents working": the header's summary of running sub-agents.</summary>
    public string HeaderAgentsText => HeaderWords.Agents(RunningSubagentCount);

    /// <summary>
    /// The header's running pill: the agents at work while Lumi replies, then everything still running
    /// once Lumi is ready (commands, agents, tasks), until the session settles.
    /// </summary>
    public bool ShowHeaderRunning => HasRunningSubagents || HasBackgroundActivity;

    /// <summary>A command still runs in the background: the running pill adds a terminal to its faces.</summary>
    public bool HasRunningCommands => RunningSessionActivities.Any(static item => item.IsCommand);

    /// <summary>"2 running" once Lumi is ready, "Background" until the session lists its tasks, else the agents.</summary>
    public string HeaderRunningText
        => HeaderWords.Running(HasBackgroundActivity, RunningSessionActivities.Count, RunningSubagentCount);

    /// <summary>What a click does: list what is still running, or open the agents in the Workspace.</summary>
    public string HeaderRunningToolTip => HasBackgroundActivity
        ? Loc.Chat_BackgroundActivityTooltip
        : Loc.Workspace_OpenAgents;

    private void NotifyHeaderRunningChanged()
    {
        OnPropertyChanged(nameof(ShowHeaderRunning));
        OnPropertyChanged(nameof(HasRunningCommands));
        OnPropertyChanged(nameof(HeaderRunningText));
        OnPropertyChanged(nameof(HeaderRunningToolTip));
    }

    /// <summary>The model chip in the title menu.</summary>
    public string? HeaderModelText => FormatModelDisplay(SelectedModel);

    /// <summary>
    /// When the chat started, how long it is and what it produced: the title menu's quiet last line.
    /// The menu asks again each time it opens, so "today" stays true.
    /// </summary>
    // The whole chat, including history that is only in storage.
    public string HeaderDetailsText => CurrentChat is { } chat
        ? HeaderWords.Details(chat.CreatedAt, CountChatMessages(chat), Workspace.Files.TotalCount, DateTimeOffset.Now)
        : "";

    internal int CountChatMessages(Chat chat)
        => _dataStore.CountUserMessages(chat, withText: true) + _dataStore.CountAnsweredAssistantMessages(chat);

    /// <summary>
    /// The header lights the one tool whose page the Workspace shows: the Browser and the Desktop have
    /// buttons of their own, and every other page belongs to the Workspace's.
    /// </summary>
    public bool IsHeaderWorkspaceActive => IsWorkspacePanelOpen
        && WorkspacePage is not (WorkspacePage.Browser or WorkspacePage.Desktop);

    /// <inheritdoc cref="IsHeaderWorkspaceActive"/>
    public bool IsHeaderDesktopActive => IsWorkspacePanelOpen && WorkspacePage == WorkspacePage.Desktop;

    internal void RefreshHeaderDetails() => OnPropertyChanged(nameof(HeaderDetailsText));

    private void RefreshHeaderMark()
    {
        var agentGlyph = SelectedSdkAgentName is not null ? ExternalAgentGlyph : ActiveAgent?.IconGlyph;
        var project = GetCurrentProject();
        HeaderMark = ChatMark.Create(project?.Id, project?.Name, AgentBadgeText, agentGlyph);
    }

    private void RefreshHeaderRunningAgents(IReadOnlyList<SubagentToolCallItem> ordered)
    {
        var running = new List<SubagentToolCallItem>(3);
        foreach (var run in ordered)
        {
            if (!run.IsInProgress)
                continue;

            running.Add(run);
            if (running.Count == 3)
                break;
        }

        if (!running.SequenceEqual(HeaderRunningAgents))
            HeaderRunningAgents = running;
    }

    private void OnTranscriptLiveActivityChanged() => OnPropertyChanged(nameof(HeaderActivityText));
}
