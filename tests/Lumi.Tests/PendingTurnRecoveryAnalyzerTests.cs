using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Copilot;
using Lumi.ViewModels;
using Xunit;

namespace Lumi.Tests;

public sealed class PendingTurnRecoveryAnalyzerTests
{
    [Fact]
    public void Analyze_ReturnsUserMessageNotObserved_WhenTurnWasNeverRecorded()
    {
        var events = new SessionEvent[]
        {
            UserMessage("first"),
            AssistantMessage("done")
        };

        var analysis = PendingTurnRecoveryAnalyzer.Analyze(events, expectedSessionUserMessageCount: 2);

        Assert.False(analysis.UserMessageObserved);
        Assert.Equal(PendingTurnTerminalState.None, analysis.TerminalState);
        Assert.Empty(analysis.AssistantMessages);
    }

    [Fact]
    public void Analyze_TracksRunningAndCompletedToolsAcrossEventTypes()
    {
        var events = new SessionEvent[]
        {
            UserMessage("continue"),
            ToolStart("tool-a", "powershell"),
            ExternalToolRequested("req-1", "tool-b", "browser"),
            ToolComplete("tool-a", success: true),
            ExternalToolCompleted("req-1"),
            ToolStart("tool-c", "read_powershell")
        };

        var analysis = PendingTurnRecoveryAnalyzer.Analyze(events, expectedSessionUserMessageCount: 1);

        Assert.True(analysis.UserMessageObserved);
        Assert.Equal(1, analysis.ActiveToolCount);
        Assert.Contains("tool-a", analysis.CompletedToolCallIds);
        Assert.Contains("tool-b", analysis.CompletedToolCallIds);
        Assert.DoesNotContain("tool-c", analysis.CompletedToolCallIds);
    }

    [Fact]
    public void Analyze_CapturesAssistantMessagesAndTerminalErrors()
    {
        var events = new SessionEvent[]
        {
            UserMessage("continue"),
            AssistantMessage(""),
            AssistantMessage("Final answer"),
            SessionError("backend died")
        };

        var analysis = PendingTurnRecoveryAnalyzer.Analyze(events, expectedSessionUserMessageCount: 1);

        Assert.True(analysis.UserMessageObserved);
        Assert.Single(analysis.AssistantMessages);
        Assert.Equal("Final answer", analysis.AssistantMessages[0].Content);
        Assert.Equal(PendingTurnTerminalState.Error, analysis.TerminalState);
        Assert.Equal("backend died", analysis.ErrorMessage);
    }

    [Fact]
    public void Analyze_RecognizesIdleTerminalState()
    {
        var events = new SessionEvent[]
        {
            UserMessage("continue"),
            AssistantMessage("All done"),
            new SessionIdleEvent { Data = new SessionIdleData() }
        };

        var analysis = PendingTurnRecoveryAnalyzer.Analyze(events, expectedSessionUserMessageCount: 1);

        Assert.True(analysis.UserMessageObserved);
        Assert.Equal(PendingTurnTerminalState.Idle, analysis.TerminalState);
        Assert.Equal(0, analysis.ActiveToolCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Analyze_AutopilotIdleBoundaryIsNotCompletion(bool aborted)
    {
        var expected = aborted ? PendingTurnTerminalState.Abort : PendingTurnTerminalState.None;
        var events = new SessionEvent[]
        {
            UserMessage("continue"),
            new SessionIdleEvent { Data = new SessionIdleData { Mode = SessionMode.Autopilot, Aborted = aborted } }
        };
        var lines = new[]
        {
            """{"type":"user.message","data":{"content":"continue"}}""",
            aborted
                ? """{"type":"session.idle","data":{"mode":"autopilot","aborted":true}}"""
                : """{"type":"session.idle","data":{"mode":"autopilot"}}"""
        };

        Assert.Equal(expected,
            PendingTurnRecoveryAnalyzer.Analyze(events, expectedSessionUserMessageCount: 1).TerminalState);
        Assert.Equal(expected,
            PendingTurnRecoveryAnalyzer.AnalyzePersistedLog(lines, expectedSessionUserMessageCount: 1).TerminalState);
    }

    [Fact]
    public void AnalyzePersistedLog_CapturesShutdownMissingFromLiveStream()
    {
        var lines = new[]
        {
            "{\"type\":\"user.message\",\"data\":{\"content\":\"continue\"}}",
            "{\"type\":\"assistant.message\",\"data\":{\"content\":\"\",\"toolRequests\":[{\"toolCallId\":\"tool-1\"}]}}",
            "{\"type\":\"tool.execution_start\",\"data\":{\"toolCallId\":\"tool-1\",\"toolName\":\"view\"}}",
            "{\"type\":\"tool.execution_complete\",\"data\":{\"toolCallId\":\"tool-1\",\"success\":false}}",
            "{\"type\":\"assistant.turn_end\",\"data\":{\"turnId\":\"0\"}}",
            "{\"type\":\"assistant.turn_start\",\"data\":{\"turnId\":\"1\"}}",
            "{\"type\":\"session.shutdown\",\"data\":{\"shutdownType\":\"routine\"}}"
        };

        var analysis = PendingTurnRecoveryAnalyzer.AnalyzePersistedLog(lines, expectedSessionUserMessageCount: 1);

        Assert.True(analysis.UserMessageObserved);
        Assert.Equal(PendingTurnTerminalState.Shutdown, analysis.TerminalState);
        Assert.Equal(0, analysis.ActiveToolCount);
        Assert.Contains("tool-1", analysis.FailedToolCallIds);
    }

    [Fact]
    public void AnalyzePersistedLog_OnlyRecoversMainAssistantTextAcrossProtocolVersions()
    {
        string[] lines =
        [
            """{"type":"user.message","data":{"content":"continue"}}""",
            """{"type":"assistant.message","agentId":"subagent-v4","data":{"content":"v4 sub-agent answer"}}""",
            """{"type":"assistant.message","data":{"parentToolCallId":"subagent-v3","content":"v3 sub-agent answer"}}""",
            """{"type":"assistant.message","data":{"content":"Main answer"}}""",
            """{"type":"assistant.turn_end","data":{"turnId":"0"}}"""
        ];

        var analysis = PendingTurnRecoveryAnalyzer.AnalyzePersistedLog(lines, expectedSessionUserMessageCount: 1);

        Assert.True(analysis.AssistantTurnEnded);
        Assert.Equal("Main answer", Assert.Single(analysis.AssistantMessages).Content);
    }

    [Fact]
    public void AnalyzePersistedLog_TerminalStateStopsActiveTools()
    {
        var lines = new[]
        {
            "{\"type\":\"user.message\",\"data\":{\"content\":\"continue\"}}",
            "{\"type\":\"tool.execution_start\",\"data\":{\"toolCallId\":\"tool-1\",\"toolName\":\"powershell\"}}",
            "{\"type\":\"session.shutdown\",\"data\":{\"shutdownType\":\"routine\"}}"
        };

        var analysis = PendingTurnRecoveryAnalyzer.AnalyzePersistedLog(lines, expectedSessionUserMessageCount: 1);

        Assert.Equal(PendingTurnTerminalState.Shutdown, analysis.TerminalState);
        Assert.Equal(0, analysis.ActiveToolCount);
        Assert.Contains("tool-1", analysis.StoppedToolCallIds);
    }

    [Fact]
    public void Analyze_ClearsStaleShutdownWhenTurnEndArrives()
    {
        var events = new SessionEvent[]
        {
            UserMessage("continue"),
            SessionShutdown(),
            AssistantTurnEnd()
        };

        var analysis = PendingTurnRecoveryAnalyzer.Analyze(events, expectedSessionUserMessageCount: 1);

        Assert.Equal(PendingTurnTerminalState.None, analysis.TerminalState);
        Assert.True(analysis.AssistantTurnEnded);
    }

    [Fact]
    public void AnalyzePersistedLog_ClearsStaleShutdownWhenTurnEndArrives()
    {
        var lines = new[]
        {
            "{\"type\":\"user.message\",\"data\":{\"content\":\"continue\"}}",
            "{\"type\":\"session.shutdown\",\"data\":{\"shutdownType\":\"routine\"}}",
            "{\"type\":\"assistant.turn_end\",\"data\":{\"turnId\":\"0\"}}"
        };

        var analysis = PendingTurnRecoveryAnalyzer.AnalyzePersistedLog(lines, expectedSessionUserMessageCount: 1);

        Assert.Equal(PendingTurnTerminalState.None, analysis.TerminalState);
        Assert.True(analysis.AssistantTurnEnded);
    }

    [Fact]
    public void AnalyzePersistedLog_DoesNotRecoverTerminalFromSupersededUserTurn()
    {
        var lines = new[]
        {
            "{\"type\":\"user.message\",\"data\":{\"content\":\"first\"}}",
            "{\"type\":\"session.shutdown\",\"data\":{\"shutdownType\":\"routine\"}}",
            "{\"type\":\"user.message\",\"data\":{\"content\":\"second\"}}",
            "{\"type\":\"assistant.message_start\",\"data\":{\"messageId\":\"message-2\"}}"
        };

        var analysis = PendingTurnRecoveryAnalyzer.AnalyzePersistedLog(lines, expectedSessionUserMessageCount: 1);

        Assert.True(analysis.UserMessageObserved);
        Assert.Equal(PendingTurnTerminalState.None, analysis.TerminalState);
        Assert.False(analysis.AssistantTurnEnded);
    }

    [Fact]
    public void Analyze_ClearsStaleShutdownWhenAssistantActivityResumes()
    {
        var events = new SessionEvent[]
        {
            UserMessage("continue"),
            ToolStart("orphaned-tool", "powershell"),
            SessionShutdown(),
            AssistantMessage("Recovered answer"),
            AssistantTurnEnd()
        };

        var analysis = PendingTurnRecoveryAnalyzer.Analyze(events, expectedSessionUserMessageCount: 1);

        Assert.True(analysis.UserMessageObserved);
        Assert.Equal(PendingTurnTerminalState.None, analysis.TerminalState);
        Assert.True(analysis.AssistantTurnEnded);
        Assert.Equal("Recovered answer", Assert.Single(analysis.AssistantMessages).Content);
        Assert.Equal(0, analysis.ActiveToolCount);
        Assert.Contains("orphaned-tool", analysis.StoppedToolCallIds);
    }

    [Fact]
    public void AnalyzePersistedLog_ClearsStaleShutdownWhenAssistantActivityResumes()
    {
        var lines = new[]
        {
            "{\"type\":\"user.message\",\"data\":{\"content\":\"continue\"}}",
            "{\"type\":\"tool.execution_start\",\"data\":{\"toolCallId\":\"orphaned-tool\",\"toolName\":\"powershell\"}}",
            "{\"type\":\"session.shutdown\",\"data\":{\"shutdownType\":\"routine\"}}",
            "{\"type\":\"assistant.message\",\"data\":{\"content\":\"Recovered answer\"}}",
            "{\"type\":\"assistant.turn_end\",\"data\":{\"turnId\":\"0\"}}"
        };

        var analysis = PendingTurnRecoveryAnalyzer.AnalyzePersistedLog(lines, expectedSessionUserMessageCount: 1);

        Assert.True(analysis.UserMessageObserved);
        Assert.Equal(PendingTurnTerminalState.None, analysis.TerminalState);
        Assert.True(analysis.AssistantTurnEnded);
        Assert.Equal("Recovered answer", Assert.Single(analysis.AssistantMessages).Content);
        Assert.Equal(0, analysis.ActiveToolCount);
        Assert.Contains("orphaned-tool", analysis.StoppedToolCallIds);
    }

    [Fact]
    public void AnalyzePersistedLog_LaterToolCompletionOverridesOrphanedStatus()
    {
        var lines = new[]
        {
            "{\"type\":\"user.message\",\"data\":{\"content\":\"continue\"}}",
            "{\"type\":\"tool.execution_start\",\"data\":{\"toolCallId\":\"tool-1\",\"toolName\":\"powershell\"}}",
            "{\"type\":\"session.shutdown\",\"data\":{\"shutdownType\":\"routine\"}}",
            "{\"type\":\"assistant.message_start\",\"data\":{\"messageId\":\"message-1\"}}",
            "{\"type\":\"tool.execution_complete\",\"data\":{\"toolCallId\":\"tool-1\",\"success\":true}}",
            "{\"type\":\"assistant.turn_end\",\"data\":{\"turnId\":\"0\"}}"
        };

        var analysis = PendingTurnRecoveryAnalyzer.AnalyzePersistedLog(lines, expectedSessionUserMessageCount: 1);

        Assert.Contains("tool-1", analysis.CompletedToolCallIds);
        Assert.DoesNotContain("tool-1", analysis.StoppedToolCallIds);
    }

    [Fact]
    public void AnalyzePersistedLog_ProgressReactivatesToolAfterStaleTerminal()
    {
        var lines = new[]
        {
            "{\"type\":\"user.message\",\"data\":{\"content\":\"continue\"}}",
            "{\"type\":\"tool.execution_start\",\"data\":{\"toolCallId\":\"tool-1\",\"toolName\":\"powershell\"}}",
            "{\"type\":\"session.shutdown\",\"data\":{\"shutdownType\":\"routine\"}}",
            "{\"type\":\"tool.execution_progress\",\"data\":{\"toolCallId\":\"tool-1\",\"progressMessage\":\"working\"}}"
        };

        var analysis = PendingTurnRecoveryAnalyzer.AnalyzePersistedLog(lines, expectedSessionUserMessageCount: 1);

        Assert.Equal(PendingTurnTerminalState.None, analysis.TerminalState);
        Assert.Equal(1, analysis.ActiveToolCount);
        Assert.DoesNotContain("tool-1", analysis.StoppedToolCallIds);
    }

    [Fact]
    public void AnalyzePersistedLog_SubagentFailureOverridesWrapperCompletion()
    {
        var lines = new[]
        {
            "{\"type\":\"user.message\",\"data\":{\"content\":\"continue\"}}",
            "{\"type\":\"tool.execution_start\",\"data\":{\"toolCallId\":\"agent-1\",\"toolName\":\"task\"}}",
            "{\"type\":\"tool.execution_complete\",\"data\":{\"toolCallId\":\"agent-1\",\"success\":true}}",
            "{\"type\":\"subagent.started\",\"data\":{\"toolCallId\":\"agent-1\"}}",
            "{\"type\":\"subagent.failed\",\"data\":{\"toolCallId\":\"agent-1\",\"error\":\"failed\"}}",
            "{\"type\":\"assistant.turn_end\",\"data\":{\"turnId\":\"0\"}}"
        };

        var analysis = PendingTurnRecoveryAnalyzer.AnalyzePersistedLog(lines, expectedSessionUserMessageCount: 1);

        Assert.Contains("agent-1", analysis.FailedToolCallIds);
        Assert.DoesNotContain("agent-1", analysis.CompletedToolCallIds);
        Assert.DoesNotContain("agent-1", analysis.StoppedToolCallIds);
        Assert.Equal(0, analysis.ActiveToolCount);
    }

    [Fact]
    public void Analyze_FlagsAssistantTurnEnded_WhenTurnEndsWithoutIdle()
    {
        var events = new SessionEvent[]
        {
            UserMessage("continue"),
            AssistantMessage("Done"),
            AssistantTurnEnd()
        };

        var analysis = PendingTurnRecoveryAnalyzer.Analyze(events, expectedSessionUserMessageCount: 1);

        Assert.True(analysis.UserMessageObserved);
        Assert.True(analysis.AssistantTurnEnded);
        Assert.Equal(PendingTurnTerminalState.None, analysis.TerminalState);
        Assert.Equal(0, analysis.ActiveToolCount);
    }

    [Fact]
    public void Analyze_DoesNotFlagTurnEnded_WhenActivityFollowsTurnEnd()
    {
        var events = new SessionEvent[]
        {
            UserMessage("continue"),
            AssistantTurnEnd(),
            ToolStart("tool-1", "powershell")
        };

        var analysis = PendingTurnRecoveryAnalyzer.Analyze(events, expectedSessionUserMessageCount: 1);

        Assert.True(analysis.UserMessageObserved);
        Assert.False(analysis.AssistantTurnEnded);
        Assert.Equal(1, analysis.ActiveToolCount);
    }

    [Theory]
    [InlineData("assistant.message_start")]
    [InlineData("assistant.streaming_delta")]
    public void Analyze_DoesNotFlagTurnEnded_WhenNewAssistantActivityFollowsTurnEnd(string eventType)
    {
        var events = new List<SessionEvent>
        {
            UserMessage("continue"),
            AssistantTurnEnd()
        };
        events.Add(eventType == "assistant.message_start"
            ? AssistantMessageStart()
            : AssistantStreamingDelta());

        var analysis = PendingTurnRecoveryAnalyzer.Analyze(events, expectedSessionUserMessageCount: 1);

        Assert.True(analysis.UserMessageObserved);
        Assert.False(analysis.AssistantTurnEnded);
        Assert.Equal(0, analysis.ActiveToolCount);
    }

    [Fact]
    public void AnalyzePersistedLog_FlagsAssistantTurnEnded_WhenTurnEndsWithoutIdle()
    {
        var lines = new[]
        {
            "{\"type\":\"user.message\",\"data\":{\"content\":\"continue\"}}",
            "{\"type\":\"assistant.message\",\"data\":{\"content\":\"Done\"}}",
            "{\"type\":\"assistant.turn_end\",\"data\":{\"turnId\":\"0\"}}"
        };

        var analysis = PendingTurnRecoveryAnalyzer.AnalyzePersistedLog(lines, expectedSessionUserMessageCount: 1);

        Assert.True(analysis.UserMessageObserved);
        Assert.True(analysis.AssistantTurnEnded);
        Assert.Equal(PendingTurnTerminalState.None, analysis.TerminalState);
        Assert.Equal(0, analysis.ActiveToolCount);
    }

    [Theory]
    [InlineData("assistant.turn_start")]
    [InlineData("assistant.message_start")]
    [InlineData("assistant.message_delta")]
    [InlineData("assistant.streaming_delta")]
    [InlineData("assistant.reasoning_delta")]
    [InlineData("assistant.reasoning")]
    [InlineData("tool.execution_partial_result")]
    [InlineData("tool.execution_progress")]
    [InlineData("session.background_tasks_changed")]
    [InlineData("subagent.selected")]
    [InlineData("subagent.deselected")]
    [InlineData("subagent.started")]
    [InlineData("subagent.completed")]
    [InlineData("subagent.failed")]
    public void AnalyzePersistedLog_DoesNotFlagTurnEnded_WhenActivityFollowsTurnEnd(string eventType)
    {
        var lines = new[]
        {
            "{\"type\":\"user.message\",\"data\":{\"content\":\"continue\"}}",
            "{\"type\":\"assistant.turn_end\",\"data\":{\"turnId\":\"0\"}}",
            $@"{{""type"":""{eventType}"",""data"":{{}}}}"
        };

        var analysis = PendingTurnRecoveryAnalyzer.AnalyzePersistedLog(lines, expectedSessionUserMessageCount: 1);

        Assert.True(analysis.UserMessageObserved);
        Assert.False(analysis.AssistantTurnEnded);
        Assert.Equal(0, analysis.ActiveToolCount);
    }

    [Fact]
    public void AnalyzePersistedLog_DoesNotFlagTurnEnded_WhenToolActivityFollowsTurnEnd()
    {
        var lines = new[]
        {
            "{\"type\":\"user.message\",\"data\":{\"content\":\"continue\"}}",
            "{\"type\":\"assistant.turn_end\",\"data\":{\"turnId\":\"0\"}}",
            "{\"type\":\"tool.execution_start\",\"data\":{\"toolCallId\":\"tool-1\",\"toolName\":\"powershell\"}}"
        };

        var analysis = PendingTurnRecoveryAnalyzer.AnalyzePersistedLog(lines, expectedSessionUserMessageCount: 1);

        Assert.True(analysis.UserMessageObserved);
        Assert.False(analysis.AssistantTurnEnded);
        Assert.Equal(1, analysis.ActiveToolCount);
    }

    [Fact]
    public void Merge_PrefersPersistedTerminalState()
    {
        var liveAnalysis = new PendingTurnRecoveryAnalysis
        {
            UserMessageObserved = true,
            AssistantMessages = [new RecoveredAssistantMessage("Recovered answer")],
            AssistantTurnEnded = true
        };
        var persistedAnalysis = new PendingTurnRecoveryAnalysis
        {
            UserMessageObserved = true,
            TerminalState = PendingTurnTerminalState.Shutdown
        };

        var analysis = PendingTurnRecoveryAnalyzer.Merge(liveAnalysis, persistedAnalysis);

        Assert.True(analysis.UserMessageObserved);
        Assert.Equal(PendingTurnTerminalState.Shutdown, analysis.TerminalState);
        Assert.False(analysis.AssistantTurnEnded);
        Assert.Equal("Recovered answer", Assert.Single(analysis.AssistantMessages).Content);
    }

    [Fact]
    public void Merge_FlagsAssistantTurnEnded_FromLiveWhenNoTerminalState()
    {
        var liveAnalysis = new PendingTurnRecoveryAnalysis
        {
            UserMessageObserved = true,
            AssistantTurnEnded = true
        };
        var persistedAnalysis = new PendingTurnRecoveryAnalysis
        {
            UserMessageObserved = true
        };

        var analysis = PendingTurnRecoveryAnalyzer.Merge(liveAnalysis, persistedAnalysis);

        Assert.True(analysis.UserMessageObserved);
        Assert.True(analysis.AssistantTurnEnded);
    }

    [Fact]
    public void Merge_FlagsAssistantTurnEnded_FromPersistedWhenLiveMissedIt()
    {
        var liveAnalysis = new PendingTurnRecoveryAnalysis
        {
            UserMessageObserved = true
        };
        var persistedAnalysis = new PendingTurnRecoveryAnalysis
        {
            UserMessageObserved = true,
            AssistantTurnEnded = true
        };

        var analysis = PendingTurnRecoveryAnalyzer.Merge(liveAnalysis, persistedAnalysis);

        Assert.True(analysis.UserMessageObserved);
        Assert.True(analysis.AssistantTurnEnded);
    }

    [Fact]
    public void SelectEditTruncationTarget_MapsNthGenuineUserTurn()
    {
        var first = UserMessage("ping1");
        var second = UserMessage("ping2");
        var third = UserMessage("ping3");
        var events = new SessionEvent[]
        {
            first, AssistantMessage("a1"),
            second, AssistantMessage("a2"),
            third, AssistantMessage("a3")
        };

        Assert.Same(first, PendingTurnRecoveryAnalyzer.SelectEditTruncationTarget(events, 0));
        Assert.Same(second, PendingTurnRecoveryAnalyzer.SelectEditTruncationTarget(events, 1));
        Assert.Same(third, PendingTurnRecoveryAnalyzer.SelectEditTruncationTarget(events, 2));
    }

    [Fact]
    public void SelectEditTruncationTarget_SkipsInjectedUserMessage_WhenEditingLaterTurn()
    {
        // Regression: the SDK/CLI injects a system-sourced user.message (empty content) inside
        // the first turn. Editing the 3rd genuine turn must still target the 3rd genuine turn —
        // not the 2nd — otherwise the injected event shifts the ordinal and truncation silently
        // drops a real earlier message (ping2).
        var ping1 = UserMessage("ping1");
        var injected = InjectedUserMessage();
        var ping2 = UserMessage("ping2");
        var ping3 = UserMessage("ping3");
        var events = new SessionEvent[]
        {
            ping1, injected, AssistantMessage("Pong!"),
            ping2, AssistantMessage("Pong again!"),
            ping3, AssistantMessage("Three for three")
        };

        Assert.Same(ping1, PendingTurnRecoveryAnalyzer.SelectEditTruncationTarget(events, 0));
        Assert.Same(ping2, PendingTurnRecoveryAnalyzer.SelectEditTruncationTarget(events, 1));
        Assert.Same(ping3, PendingTurnRecoveryAnalyzer.SelectEditTruncationTarget(events, 2));
    }

    [Fact]
    public void SelectEditTruncationTarget_ReturnsNull_WhenTurnsDoNotLineUp()
    {
        var events = new SessionEvent[]
        {
            UserMessage("only"),
            InjectedUserMessage(),
            AssistantMessage("a")
        };

        // Only one genuine user turn exists, so there is no 2nd (index 1) turn to truncate at.
        Assert.Null(PendingTurnRecoveryAnalyzer.SelectEditTruncationTarget(events, 1));
        Assert.Null(PendingTurnRecoveryAnalyzer.SelectEditTruncationTarget(events, -1));
    }

    [Fact]
    public void SelectEditRewindTarget_FindsStoppedTurnFromTail_InPreviouslyReplayedSession()
    {
        // Mirrors the Dec 3 Proactive Nimva incidents: the session was recreated earlier with a
        // replay prompt (so it has only 3 server user turns while local chat has 301 user turns).
        // The user stopped the latest turn and edited it — rewind must target that tail turn
        // rather than failing and triggering another full replay.
        var replayTurn = UserMessage(
            "The user edited an earlier message. Use ONLY the corrected conversation context below.\n"
            + "Ignore any previous conversation state not included here.\n\n"
            + "Conversation so far:\nUser: older\nAssistant: older reply\n\n"
            + "Latest user message (edited):\nTurn 298");
        var previousTurn = UserMessage(
            "I now own MSIQ build track.\n\n--- User-edited interactive state ---\n{}");
        var stoppedTurn = UserMessage(
            "change the rule to say that sub-conversation will not use Gemini 4 Neon.\n\n--- User-edited interactive state ---\n{}");

        var events = new SessionEvent[]
        {
            replayTurn, AssistantMessage("Reply 298"),
            previousTurn, AssistantMessage("Recorded build track ownership."),
            stoppedTurn,
            new AbortEvent { Data = new AbortData { Reason = AbortReason.UserInitiated } },
            new AssistantTurnEndEvent { Data = new AssistantTurnEndData { TurnId = "0" } }
        };

        var selection = PendingTurnRecoveryAnalyzer.SelectEditRewindTarget(
            events,
            retainedUserCount: 300,
            removedUserCount: 1,
            originalEditedPrompt: "change the rule to say that sub-conversation will not use Gemini 4 Neon.",
            lastRetainedUserPrompt: "I now own MSIQ build track.");

        Assert.Equal(EditRewindResolutionKind.TruncateAtEvent, selection.Kind);
        Assert.Same(stoppedTurn, selection.TargetEvent);
    }

    [Fact]
    public void SelectEditRewindTarget_FindsEarlierTurnAfterReplay_WhenPrecedingTurnWasTheReplayPrompt()
    {
        var replayTurn = UserMessage(
            "The previous backend chat session is unavailable. Continue using ONLY the conversation context below.\n"
            + "Treat the transcript as the complete conversation history so far.\n\n"
            + "Conversation so far:\nUser: old\nAssistant: old reply\n\n"
            + "Latest user message:\nTurn 100");
        var turn101 = UserMessage("Use skill directive\nFollow up 101");
        var turn102 = UserMessage("Follow up 102");
        var events = new SessionEvent[]
        {
            replayTurn, AssistantMessage("Reply 100"),
            turn101, AssistantMessage("Reply 101"),
            turn102, AssistantMessage("Reply 102")
        };

        var selection = PendingTurnRecoveryAnalyzer.SelectEditRewindTarget(
            events,
            retainedUserCount: 101,
            removedUserCount: 2,
            originalEditedPrompt: "Follow up 101",
            lastRetainedUserPrompt: "Turn 100");

        Assert.Equal(EditRewindResolutionKind.TruncateAtEvent, selection.Kind);
        Assert.Same(turn101, selection.TargetEvent);
    }

    [Fact]
    public void SelectEditRewindTarget_RefusesToTruncateReplayRootEvent()
    {
        var replayTurn = UserMessage(
            "The user edited an earlier message. Use ONLY the corrected conversation context below.\n"
            + "Ignore any previous conversation state not included here.\n\n"
            + "Conversation so far:\nUser: old\n\nLatest user message (edited):\nTurn 254");
        var events = new SessionEvent[] { replayTurn, AssistantMessage("Reply 254") };

        var selection = PendingTurnRecoveryAnalyzer.SelectEditRewindTarget(
            events,
            retainedUserCount: 254,
            removedUserCount: 1,
            originalEditedPrompt: "Turn 254",
            lastRetainedUserPrompt: "Turn 253");

        Assert.Equal(EditRewindResolutionKind.Unresolved, selection.Kind);
        Assert.Null(selection.TargetEvent);
    }

    [Fact]
    public void SelectEditRewindTarget_ReturnsAlreadyAtTarget_WhenStoppedLastTurnNeverReachedServer()
    {
        // Mirrors the Nov 30 incident: server has turns 0..1 (2 genuine turns) and local chat has
        // 2 retained turns + 1 unrecorded last turn that was stopped before the server logged it.
        var turn0 = UserMessage("First turn");
        var turn1 = UserMessage("Background job triggered: Nimva");
        var events = new SessionEvent[]
        {
            turn0, AssistantMessage("First reply"),
            turn1, AssistantMessage("Digest updated")
        };

        var selection = PendingTurnRecoveryAnalyzer.SelectEditRewindTarget(
            events,
            retainedUserCount: 2,
            removedUserCount: 1,
            originalEditedPrompt: "Message stopped before reaching server",
            lastRetainedUserPrompt: "Background job triggered: Nimva");

        Assert.Equal(EditRewindResolutionKind.AlreadyAtTarget, selection.Kind);
        Assert.Null(selection.TargetEvent);
    }

    [Fact]
    public void SelectEditRewindTarget_ReturnsUnresolved_WhenTailContentDoesNotMatch()
    {
        var replayTurn = UserMessage(
            "The user edited an earlier message. Use ONLY the corrected conversation context below.\n\n"
            + "Conversation so far:\nUser: old\n\nLatest user message (edited):\nTurn 50");
        var turn51 = UserMessage("Actual server turn 51");
        var events = new SessionEvent[] { replayTurn, AssistantMessage("a"), turn51, AssistantMessage("b") };

        var selection = PendingTurnRecoveryAnalyzer.SelectEditRewindTarget(
            events,
            retainedUserCount: 51,
            removedUserCount: 1,
            originalEditedPrompt: "Completely unrelated prompt",
            lastRetainedUserPrompt: "Turn 50");

        Assert.Equal(EditRewindResolutionKind.Unresolved, selection.Kind);
    }

    [Fact]
    public void SelectEditRewindTarget_RefusesToTruncateSkillPrefixedReplayRoot()
    {
        var skillPrefixedReplay = UserMessage(
            "Activate skill /nimva-work\n\n"
            + "The user edited an earlier message. Use ONLY the corrected conversation context below.\n"
            + "Ignore any previous conversation state not included here.\n\n"
            + "Conversation so far:\nUser: old\n\nLatest user message (edited):\nTurn 254");
        var events = new SessionEvent[] { skillPrefixedReplay, AssistantMessage("Reply 254") };

        Assert.True(PendingTurnRecoveryAnalyzer.IsReplayPromptContent(skillPrefixedReplay.Data!.Content));

        var selection = PendingTurnRecoveryAnalyzer.SelectEditRewindTarget(
            events,
            retainedUserCount: 254,
            removedUserCount: 1,
            originalEditedPrompt: "Turn 254",
            lastRetainedUserPrompt: "Turn 253");

        Assert.Equal(EditRewindResolutionKind.Unresolved, selection.Kind);
        Assert.Null(selection.TargetEvent);
    }

    [Fact]
    public void SelectEditRewindTarget_DoesNotUseOrdinalMatch_WhenEditingBeforeReplayRoot()
    {
        // Server session started at local turn 5 (replay root) and now has 5 turns (indices 0..4).
        // Editing local turn 1 (before the replay point) must not match server index 1 even when
        // the prompt text happens to match ("continue").
        var replayRoot = UserMessage(
            "The user edited an earlier message. Use ONLY the corrected conversation context below.\n\n"
            + "Conversation so far:\nUser: turn 0\nUser: continue\n\nLatest user message (edited):\nTurn 5");
        var postReplay1 = UserMessage("continue");
        var postReplay2 = UserMessage("Turn 7");
        var events = new SessionEvent[]
        {
            replayRoot, AssistantMessage("Reply 5"),
            postReplay1, AssistantMessage("Reply 6"),
            postReplay2, AssistantMessage("Reply 7"),
        };

        var selection = PendingTurnRecoveryAnalyzer.SelectEditRewindTarget(
            events,
            retainedUserCount: 1,
            removedUserCount: 7,
            originalEditedPrompt: "continue",
            lastRetainedUserPrompt: "turn 0");

        Assert.Equal(EditRewindResolutionKind.Unresolved, selection.Kind);
        Assert.Null(selection.TargetEvent);
    }

    [Fact]
    public void SelectEditRewindTarget_ReturnsAlreadyAtTarget_NotTruncate_ForUnrecordedDuplicatePrompt()
    {
        // Normal (non-replayed) session has turn 0 ("hi"). The user sent "hi" again as turn 1,
        // stopped it before the server logged it, and edits turn 1. Rewind must return
        // AlreadyAtTarget instead of truncating turn 0.
        var turn0 = UserMessage("hi");
        var events = new SessionEvent[] { turn0, AssistantMessage("hello") };

        var selection = PendingTurnRecoveryAnalyzer.SelectEditRewindTarget(
            events,
            retainedUserCount: 1,
            removedUserCount: 1,
            originalEditedPrompt: "hi",
            lastRetainedUserPrompt: "hi");

        Assert.Equal(EditRewindResolutionKind.AlreadyAtTarget, selection.Kind);
        Assert.Null(selection.TargetEvent);
    }

    // ── Fork cut selection ────────────────────────────────────────────────

    [Fact]
    public void SelectForkCutEvent_CutsImmediatelyBeforeTheFirstExcludedTurn()
    {
        var a1 = AssistantMessage("a1");
        var a2 = AssistantMessage("a2");
        var second = UserMessage("ping2");
        var third = UserMessage("ping3");
        var events = new SessionEvent[]
        {
            UserMessage("ping1"), a1,
            second, a2,
            third, AssistantMessage("a3")
        };

        // Keeping 1 user turn means turn 2 is the first excluded one, so the cut is the event
        // right before it — turn 1's answer. Keeping 2 turns cuts before turn 3.
        var keepOne = PendingTurnRecoveryAnalyzer.SelectForkCutEvent(events, 1);
        Assert.True(keepOne.Resolved);
        Assert.Same(a1, keepOne.Event);

        var keepTwo = PendingTurnRecoveryAnalyzer.SelectForkCutEvent(events, 2);
        Assert.True(keepTwo.Resolved);
        Assert.Same(a2, keepTwo.Event);
    }

    [Fact]
    public void SelectForkCutEvent_ForksEverything_WhenCutIsAtTheEnd()
    {
        var events = new SessionEvent[]
        {
            UserMessage("ping1"), AssistantMessage("a1"),
            UserMessage("ping2"), AssistantMessage("a2")
        };

        // Both user turns are retained, so nothing is excluded: fork the whole conversation.
        var selection = PendingTurnRecoveryAnalyzer.SelectForkCutEvent(events, 2);
        Assert.True(selection.Resolved);
        Assert.Null(selection.Event);
    }

    [Fact]
    public void SelectForkCutEvent_SkipsInjectedUserMessages()
    {
        var a1 = AssistantMessage("a1");
        var events = new SessionEvent[]
        {
            UserMessage("ping1"), InjectedUserMessage(), a1,
            UserMessage("ping2"), AssistantMessage("a2")
        };

        // The injected message must not shift the ordinal, otherwise the fork would be cut a
        // whole turn early and silently lose history the transcript still shows.
        var selection = PendingTurnRecoveryAnalyzer.SelectForkCutEvent(events, 1);
        Assert.True(selection.Resolved);
        Assert.Same(a1, selection.Event);
    }

    [Fact]
    public void SelectForkCutEvent_Unresolved_WhenForkWouldHaveNoHistory()
    {
        var first = UserMessage("ping1");
        var events = new SessionEvent[] { first, AssistantMessage("a1") };

        // Retaining zero turns would cut before the very first event, leaving nothing to fork —
        // the caller must fall back to replay instead of creating an empty branch.
        var selection = PendingTurnRecoveryAnalyzer.SelectForkCutEvent(events, 0);
        Assert.False(selection.Resolved);
        Assert.Null(selection.Event);

        Assert.False(PendingTurnRecoveryAnalyzer.SelectForkCutEvent(events, -1).Resolved);
    }

    [Fact]
    public void CountPersistedLogUserMessages_UsesSessionLocalHistory()
    {
        var lines = new[]
        {
            "{\"type\":\"user.message\",\"data\":{\"content\":\"first\"}}",
            "{\"type\":\"assistant.message\",\"data\":{\"content\":\"reply\"}}",
            "{\"type\":\"user.message\",\"data\":{\"content\":\"second\"}}"
        };

        var count = PendingTurnRecoveryAnalyzer.CountPersistedLogUserMessages(lines);

        Assert.Equal(2, count);
    }

    [Fact]
    public void CountPersistedLogUserMessages_FastPathPreservesLegacyAndMalformedSemantics()
    {
        var lines = new[]
        {
            "{\"type\":\"user.message\",\"data\":{\"content\":\"canonical\"}}",
            "{\"type\":\"assistant.message\",\"data\":{\"content\":\"reply\"}}",
            "  {\"data\":{\"content\":\"legacy\"},\"type\":\"user.message\"}",
            "{\"type\":\"user.message_edited\",\"data\":{}}",
            "{\"type\":\"user.message\""
        };

        var count = PendingTurnRecoveryAnalyzer.CountPersistedLogUserMessages(lines);

        Assert.Equal(2, count);
    }

    [Fact]
    public void AnalyzePersistedLog_RequiresSessionLocalOrdinal_NotLocalChatOrdinal()
    {
        var lines = new List<string>();
        for (var i = 0; i < 8; i++)
        {
            lines.Add($@"{{""type"":""user.message"",""data"":{{""content"":""turn-{i}""}}}}");
            lines.Add(@"{""type"":""assistant.turn_start"",""data"":{}}");
        }

        lines.Add(@"{""type"":""session.shutdown"",""data"":{""shutdownType"":""routine""}}");

        var sessionLocalAnalysis = PendingTurnRecoveryAnalyzer.AnalyzePersistedLog(
            lines,
            expectedSessionUserMessageCount: 8);
        var localChatCountAnalysis = PendingTurnRecoveryAnalyzer.AnalyzePersistedLog(
            lines,
            expectedSessionUserMessageCount: 27);

        Assert.True(sessionLocalAnalysis.UserMessageObserved);
        Assert.Equal(PendingTurnTerminalState.Shutdown, sessionLocalAnalysis.TerminalState);
        Assert.False(localChatCountAnalysis.UserMessageObserved);
    }

    [Fact]
    public void ResolveSessionLogPath_PrefersCurrentConfigDir()
    {
        using var temp = new TemporaryDirectory();
        var currentConfigDir = Path.Combine(temp.Path, "current");
        var legacyConfigDir = Path.Combine(temp.Path, "legacy");
        var sessionId = Guid.NewGuid().ToString("N");
        var currentLog = CreateSessionLog(currentConfigDir, sessionId);
        CreateSessionLog(legacyConfigDir, sessionId);

        var resolved = PendingTurnRecoveryAnalyzer.ResolveSessionLogPath(sessionId, currentConfigDir, legacyConfigDir);

        Assert.Equal(currentLog, resolved);
    }

    [Fact]
    public void ResolveSessionLogPath_FallsBackToLegacyConfigDir()
    {
        using var temp = new TemporaryDirectory();
        var currentConfigDir = Path.Combine(temp.Path, "current");
        var legacyConfigDir = Path.Combine(temp.Path, "legacy");
        var sessionId = Guid.NewGuid().ToString("N");
        var legacyLog = CreateSessionLog(legacyConfigDir, sessionId);

        var resolved = PendingTurnRecoveryAnalyzer.ResolveSessionLogPath(sessionId, currentConfigDir, legacyConfigDir);

        Assert.Equal(legacyLog, resolved);
    }

    // ── SelectForkCutEvent — recovery-replay and invalid input ─────────────────────────────

    [Fact]
    public void SelectForkCutEvent_FewerServerTurnsThanRetained_IsUnresolved()
    {
        // A recovered session replays its whole transcript as ONE prompt, so the log holds far
        // fewer genuine user turns than the transcript shows. Forking everything here would hand
        // the fork more history than it displays, including the answers the user branched away
        // from — so it must fall back to replay instead.
        var events = new List<SessionEvent> { UserMessage("replayed transcript"), AssistantMessage("a1") };

        var selection = PendingTurnRecoveryAnalyzer.SelectForkCutEvent(events, retainedUserCount: 4);

        Assert.False(selection.Resolved);
    }

    [Fact]
    public void SelectForkCutEvent_InvalidInput_IsUnresolved()
    {
        Assert.False(PendingTurnRecoveryAnalyzer.SelectForkCutEvent(null!, 1).Resolved);
        Assert.False(PendingTurnRecoveryAnalyzer
            .SelectForkCutEvent(new List<SessionEvent> { UserMessage("one") }, -1).Resolved);
    }

    [Fact]
    public async Task IsLogSnapshotStableAsync_ReturnsTrueWhenTailStaysUnchanged()
    {
        using var temp = new TemporaryDirectory();
        var logPath = Path.Combine(temp.Path, "events.jsonl");
        await File.WriteAllLinesAsync(logPath,
        [
            "{\"type\":\"user.message\",\"data\":{\"content\":\"continue\"}}",
            "{\"type\":\"assistant.turn_end\",\"data\":{\"turnId\":\"0\"}}"
        ]);
        var snapshot = await PendingTurnRecoveryAnalyzer.TryAnalyzeLogFileSnapshotAsync(
            logPath,
            expectedSessionUserMessageCount: 1);

        Assert.NotNull(snapshot);
        Assert.True(await PendingTurnRecoveryAnalyzer.IsLogSnapshotStableAsync(
            snapshot,
            TimeSpan.FromMilliseconds(25)));
    }

    [Fact]
    public async Task IsLogSnapshotStableAsync_ReturnsFalseWhenTailGrowsDuringQuietPeriod()
    {
        using var temp = new TemporaryDirectory();
        var logPath = Path.Combine(temp.Path, "events.jsonl");
        await File.WriteAllLinesAsync(logPath,
        [
            "{\"type\":\"user.message\",\"data\":{\"content\":\"continue\"}}",
            "{\"type\":\"session.shutdown\",\"data\":{\"shutdownType\":\"routine\"}}"
        ]);
        var snapshot = await PendingTurnRecoveryAnalyzer.TryAnalyzeLogFileSnapshotAsync(
            logPath,
            expectedSessionUserMessageCount: 1);

        Assert.NotNull(snapshot);
        var stabilityCheck = PendingTurnRecoveryAnalyzer.IsLogSnapshotStableAsync(
            snapshot,
            TimeSpan.FromMilliseconds(200));
        await Task.Delay(25);
        await File.AppendAllTextAsync(
            logPath,
            Environment.NewLine + "{\"type\":\"assistant.message_start\",\"data\":{\"messageId\":\"message-1\"}}");
        Assert.False(await stabilityCheck);
        Assert.False(await stabilityCheck);
    }

    private static string CreateSessionLog(string configDir, string sessionId)
    {
        var sessionDir = Path.Combine(configDir, "session-state", sessionId);
        Directory.CreateDirectory(sessionDir);
        var logPath = Path.Combine(sessionDir, "events.jsonl");
        File.WriteAllText(logPath, "");
        return logPath;
    }

    private static UserMessageEvent UserMessage(string content)
        => new()
        {
            Data = new UserMessageData
            {
                Content = content
            }
        };

    private static UserMessageEvent InjectedUserMessage(string source = "system")
        => new()
        {
            Data = new UserMessageData
            {
                Content = "",
                Source = source
            }
        };

    private static AssistantMessageEvent AssistantMessage(string content)
        => new()
        {
            Data = new AssistantMessageData
            {
                MessageId = Guid.NewGuid().ToString("N"),
                Content = content
            }
        };

    private static AssistantMessageStartEvent AssistantMessageStart()
        => new()
        {
            Data = new AssistantMessageStartData
            {
                MessageId = Guid.NewGuid().ToString("N"),
                Phase = "answer"
            }
        };

    private static AssistantStreamingDeltaEvent AssistantStreamingDelta()
        => new()
        {
            Data = new AssistantStreamingDeltaData
            {
                TotalResponseSizeBytes = 1
            }
        };

    private static AssistantTurnEndEvent AssistantTurnEnd()
        => new()
        {
            Data = new AssistantTurnEndData { TurnId = "turn" }
        };

    private static ToolExecutionStartEvent ToolStart(string toolCallId, string toolName)
        => new()
        {
            Data = new ToolExecutionStartData
            {
                ToolCallId = toolCallId,
                ToolName = toolName
            }
        };

    private static ToolExecutionCompleteEvent ToolComplete(string toolCallId, bool success)
        => new()
        {
            Data = new ToolExecutionCompleteData
            {
                ToolCallId = toolCallId,
                Success = success
            }
        };

    private static ExternalToolRequestedEvent ExternalToolRequested(string requestId, string toolCallId, string toolName)
        => new()
        {
            Data = new ExternalToolRequestedData
            {
                RequestId = requestId,
                SessionId = Guid.NewGuid().ToString("N"),
                ToolCallId = toolCallId,
                ToolName = toolName
            }
        };

    private static ExternalToolCompletedEvent ExternalToolCompleted(string requestId)
        => new()
        {
            Data = new ExternalToolCompletedData
            {
                RequestId = requestId
            }
        };

    private static SessionErrorEvent SessionError(string message)
        => new()
        {
            Data = new SessionErrorData
            {
                ErrorType = "fatal",
                Message = message
            }
        };

    private static SessionShutdownEvent SessionShutdown()
        => new()
        {
            Data = new SessionShutdownData
            {
                CodeChanges = new ShutdownCodeChanges
                {
                    FilesModified = [],
                    LinesAdded = 0,
                    LinesRemoved = 0
                },
                ModelMetrics = new Dictionary<string, ShutdownModelMetric>(),
                SessionStartTime = 0,
                ShutdownType = ShutdownType.Routine,
                TotalApiDuration = TimeSpan.Zero
            }
        };

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"Lumi.Tests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                    Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup for temporary test files.
            }
            catch (UnauthorizedAccessException)
            {
                // Best-effort cleanup for temporary test files.
            }
        }
    }
}
