using System;
using System.Collections.Generic;
using System.Linq;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using Xunit;

namespace Lumi.Tests;

public sealed class ReplayPromptBudgetTests
{
    [Fact]
    public void BuildEditedReplayPrompt_KeepsSmallTranscriptVerbatim()
    {
        var retained = new List<ChatMessage>
        {
            new() { Role = "user", Content = "First question" },
            new() { Role = "assistant", Content = "First answer" },
            new() { Role = "user", Content = "Second question" },
            new() { Role = "assistant", Content = "Second answer" },
        };

        var prompt = ChatViewModel.BuildBudgetedEditedReplayPrompt(retained, "Edited latest question", maxReplayTokens: 10_000);

        Assert.Contains("Conversation so far:", prompt);
        Assert.Contains("User: First question", prompt);
        Assert.Contains("Assistant: First answer", prompt);
        Assert.Contains("User: Second question", prompt);
        Assert.Contains("Assistant: Second answer", prompt);
        Assert.EndsWith("Latest user message (edited):\nEdited latest question", prompt);
        Assert.DoesNotContain("Earlier conversation trimmed", prompt);
    }

    [Fact]
    public void BuildEditedReplayPrompt_CapsOversizedTranscriptWithinBudget_KeepingLatestAndRecentTurns()
    {
        var retained = new List<ChatMessage>();
        for (var i = 0; i < 200; i++)
        {
            retained.Add(new ChatMessage
            {
                Role = "user",
                Content = $"Turn {i}: user request with detailed context " + new string('a', 600)
            });
            retained.Add(new ChatMessage
            {
                Role = "assistant",
                Content = $"Turn {i}: assistant reply with structured notes " + new string('b', 1_200)
            });
        }

        const long maxReplayTokens = 8_000;
        const string editedPrompt = "Update the rule to use Gemini 4 Neon with high reasoning and long context.";

        var prompt = ChatViewModel.BuildBudgetedEditedReplayPrompt(retained, editedPrompt, maxReplayTokens);
        var estimatedTokens = ChatViewModel.EstimateReplayTokens(prompt);

        Assert.True(estimatedTokens <= maxReplayTokens,
            $"Expected replay prompt <= {maxReplayTokens} tokens, got {estimatedTokens} ({prompt.Length} chars).");
        Assert.EndsWith($"Latest user message (edited):\n{editedPrompt}", prompt);
        Assert.Contains("Earlier conversation trimmed to fit the model's prompt budget", prompt);
        Assert.Contains("Earlier turns (condensed):", prompt);
        // Preserves original goal from first omitted turn and newest turns verbatim.
        Assert.Contains("Turn 0: user request", prompt);
        Assert.Contains("Turn 199: user request", prompt);
        Assert.Contains("Turn 199: assistant reply", prompt);
        // Middle turns are not kept verbatim.
        Assert.DoesNotContain("User: Turn 50: user request", prompt);
    }

    [Fact]
    public void BuildSessionRecoveryReplayPrompt_CapsOversizedTranscriptWithinBudget()
    {
        var retained = Enumerable.Range(0, 120)
            .SelectMany(i => new[]
            {
                new ChatMessage { Role = "user", Content = $"Msg {i}: " + new string('x', 800) },
                new ChatMessage { Role = "assistant", Content = $"Reply {i}: " + new string('y', 1_000) }
            })
            .ToList();

        const long maxReplayTokens = 6_000;
        const string latestPrompt = "Continue with the PR summary.";

        var prompt = ChatViewModel.BuildBudgetedSessionRecoveryReplayPrompt(retained, latestPrompt, maxReplayTokens);

        Assert.True(ChatViewModel.EstimateReplayTokens(prompt) <= maxReplayTokens);
        Assert.Contains("The previous backend chat session is unavailable.", prompt);
        Assert.EndsWith($"Latest user message:\n{latestPrompt}", prompt);
        Assert.Contains("Msg 119:", prompt);
        Assert.Contains("Reply 119:", prompt);
    }

    [Fact]
    public void BuildEditedReplayPrompt_TruncatesSingleOversizedRetainedMessageCleanly()
    {
        var giantAssistantMessage = "HEAD_MARKER " + new string('z', 40_000) + " TAIL_MARKER";
        var retained = new List<ChatMessage>
        {
            new() { Role = "user", Content = "Earlier prompt" },
            new() { Role = "assistant", Content = giantAssistantMessage }
        };

        const long maxReplayTokens = 2_000;
        const string editedPrompt = "Short edited follow-up";

        var prompt = ChatViewModel.BuildBudgetedEditedReplayPrompt(retained, editedPrompt, maxReplayTokens);

        Assert.True(ChatViewModel.EstimateReplayTokens(prompt) <= maxReplayTokens);
        Assert.Contains("HEAD_MARKER", prompt);
        Assert.Contains("TAIL_MARKER", prompt);
        Assert.Contains("[... truncated for prompt budget ...]", prompt);
        Assert.EndsWith($"Latest user message (edited):\n{editedPrompt}", prompt);
    }

    [Fact]
    public void BuildEditedReplayPrompt_PreservesLatestMessage_WhenHistoryBudgetIsExhausted()
    {
        var retained = new List<ChatMessage>
        {
            new() { Role = "user", Content = "Old message that cannot fit" },
            new() { Role = "assistant", Content = "Old reply that cannot fit" }
        };
        var largeEditedPrompt = "Edited prompt body: " + new string('q', 4_000);

        var prompt = ChatViewModel.BuildBudgetedEditedReplayPrompt(retained, largeEditedPrompt, maxReplayTokens: 500);

        Assert.Contains("Earlier conversation omitted to fit the model's prompt budget", prompt);
        Assert.EndsWith($"Latest user message (edited):\n{largeEditedPrompt}", prompt);
        Assert.DoesNotContain("Old message that cannot fit", prompt);
    }

    [Fact]
    public void ComputeReplayTokenBudget_ScalesWithModelContextLimitAndSubtractsReservedOverhead()
    {
        var standard128k = ChatViewModel.ComputeReplayTokenBudget(128_000, reservedPromptTokens: 4_000);
        var standard200k = ChatViewModel.ComputeReplayTokenBudget(200_000, reservedPromptTokens: 4_000);
        var longContext1M = ChatViewModel.ComputeReplayTokenBudget(1_048_576, reservedPromptTokens: 4_000);
        var unknownFallback = ChatViewModel.ComputeReplayTokenBudget(0, reservedPromptTokens: 0);

        Assert.Equal(60_000, standard128k);
        Assert.Equal(96_000, standard200k);
        Assert.True(longContext1M > standard200k);
        Assert.True(longContext1M < 983_040);
        Assert.Equal(64_000, unknownFallback);
    }

    [Fact]
    public void ComputeTighterReplayTokenBudget_StrictlyReducesBudgetOnPromptBudgetRetry()
    {
        var fromParsedLimit = ChatViewModel.ComputeTighterReplayTokenBudget(
            previousReplayBudgetTokens: 500_000,
            errorMessage: "Execution failed: Request exceeds the model's prompt budget after reserving output (1055856 tokens; limit 983040). Reduce context or compact before continuing.");
        Assert.True(fromParsedLimit > 0 && fromParsedLimit <= 250_000);

        var fromSmallOvershoot = ChatViewModel.ComputeTighterReplayTokenBudget(
            previousReplayBudgetTokens: 64_000,
            errorMessage: "Request exceeds the model's prompt budget (140,000 tokens; limit 120,000).");
        Assert.True(fromSmallOvershoot > 0 && fromSmallOvershoot < 32_000);

        var fromUnknownError = ChatViewModel.ComputeTighterReplayTokenBudget(
            previousReplayBudgetTokens: 64_000,
            errorMessage: "context_length_exceeded");
        Assert.Equal(32_000, fromUnknownError);

        var atFloorDropsHistory = ChatViewModel.ComputeTighterReplayTokenBudget(
            previousReplayBudgetTokens: 1_024,
            errorMessage: "context_length_exceeded");
        Assert.Equal(0, atFloorDropsHistory);
    }

    [Fact]
    public void EstimateReplayTokens_AccountsConservativelyForDenseJsonAndUnicode()
    {
        var asciiText = new string('a', 1_000);
        var denseJson = string.Concat(Enumerable.Repeat("{\"k\":\"v\"},", 100)); // 1,000 chars
        var nonAscii = new string('\u05d0', 1_000);

        var asciiTokens = ChatViewModel.EstimateReplayTokens(asciiText);
        var jsonTokens = ChatViewModel.EstimateReplayTokens(denseJson);
        var nonAsciiTokens = ChatViewModel.EstimateReplayTokens(nonAscii);

        Assert.True(asciiTokens >= 400);
        Assert.True(jsonTokens > asciiTokens);
        Assert.Equal(1_000, nonAsciiTokens);
    }
}
