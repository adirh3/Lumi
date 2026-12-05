using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Lumi.Services;
using Xunit;

namespace Lumi.Tests;

public sealed class BrowserAutomationResultTests
{
    [Theory]
    [InlineData("Error: missing input")]
    [InlineData("error: missing input")]
    [InlineData("Timeout waiting for input")]
    [InlineData("Unknown action: submit")]
    [InlineData("Cannot go back — no previous page.")]
    [InlineData("No download detected.")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("")]
    public void LegacyFailuresAreNormalized(string text)
    {
        var result = BrowserActionResult.FromLegacy(text);
        Assert.False(result.Succeeded);
        Assert.StartsWith("Error: ", result.ToDisplayText());
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("\"clicked\"")]
    [InlineData("{\"ok\":\"true\",\"message\":\"clicked\"}")]
    [InlineData("{\"ok\":true,\"message\":null}")]
    [InlineData("{\"ok\":true}")]
    [InlineData("{bad secret-password json")]
    public void InvalidScriptResultsFailWithoutEchoingPayload(string json)
    {
        var result = BrowserActionResult.FromScript(json);
        Assert.False(result.Succeeded);
        Assert.Contains("not retried", result.Message);
        Assert.DoesNotContain("secret-password", result.Message);
    }

    [Fact]
    public void StructuredStatusDoesNotInferFailureFromPageText()
    {
        var result = BrowserActionResult.FromScript("""{"ok":true,"message":"Clicked button Error: help"}""");
        Assert.True(result.Succeeded);
        Assert.Equal("Clicked button Error: help", result.Message);
        Assert.True(BrowserActionResult.FromLegacy("Uploaded Error: help.txt").Succeeded);
    }

    [Fact]
    public void PendingIsNotSuccess()
    {
        var result = BrowserActionResult.FromScript("""{"ok":false,"message":"Waiting","pending":true}""");
        Assert.False(result.Succeeded);
        Assert.True(result.Pending);
    }

    [Fact]
    public void ExceptionDetailsCannotEchoTypedPassword()
    {
        var result = BrowserActionResult.FromException(new InvalidOperationException("secret-password"));
        Assert.False(result.Succeeded);
        Assert.Contains("InvalidOperationException", result.Message);
        Assert.DoesNotContain("secret-password", result.Message);
    }

    [Fact]
    public async Task PartialFillStopsBatchBeforeSubmitAndObservesOnce()
    {
        var executed = new List<string>();
        var observations = 0;
        var output = await BrowserAutomationBatch.ExecuteAsync(
            """[{"action":"click"},{"action":"fill","value":"secret-password"},{"action":"click","target":"Submit"}]""",
            step =>
            {
                executed.Add(step.Action);
                return Task.FromResult(step.Action == "fill"
                    ? BrowserActionResult.Failure("Fill stopped at field 2: missing. Completed fields: 1")
                    : BrowserActionResult.Success("Clicked once"));
            },
            () => { observations++; return Task.FromResult("fresh observation"); });

        Assert.Equal(new[] { "click", "fill" }, executed);
        Assert.Equal(1, observations);
        Assert.Contains("step 2 failed", output);
        Assert.Contains("Completed 1 of 3", output);
        Assert.Contains("Unexecuted steps: 3 (click)", output);
        Assert.Contains("fresh observation", output);
        Assert.DoesNotContain("secret-password", output);
    }

    [Theory]
    [InlineData("steps")]
    [InlineData("download")]
    [InlineData("unknown")]
    [InlineData("")]
    public async Task UnsupportedStepFailsInsteadOfSkipping(string action)
    {
        var calls = 0;
        var output = await BrowserAutomationBatch.ExecuteAsync(
            "[{\"action\":\"" + action + "\"},{\"action\":\"click\"}]",
            _ => { calls++; return Task.FromResult(BrowserActionResult.Success("Clicked")); },
            () => Task.FromResult("fresh observation"));
        Assert.Equal(0, calls);
        Assert.Contains("step 1 failed", output);
        Assert.Contains("Unexecuted steps: 2 (click)", output);
    }

    [Fact]
    public async Task ExceptionDoesNotRetryExecutedClickOrContinue()
    {
        var calls = 0;
        var output = await BrowserAutomationBatch.ExecuteAsync(
            """[{"action":"click"},{"action":"click"}]""",
            _ => { calls++; throw new TimeoutException("secret-password"); },
            () => Task.FromResult("fresh observation"));
        Assert.Equal(1, calls);
        Assert.Contains("timed out", output);
        Assert.Contains("not retried", output);
        Assert.DoesNotContain("secret-password", output);
    }

    [Fact]
    public async Task SuccessfulBatchObservesOnlyAtEnd()
    {
        var events = new List<string>();
        var output = await BrowserAutomationBatch.ExecuteAsync(
            """[{"action":"type","value":"secret-password"},{"action":"click"}]""",
            step => { events.Add(step.Action); return Task.FromResult(BrowserActionResult.Success("Done")); },
            () => { events.Add("observe"); return Task.FromResult("fresh observation"); });
        Assert.Equal(new[] { "type", "click", "observe" }, events);
        Assert.Contains("Completed 2 of 2", output);
        Assert.DoesNotContain("secret-password", output);
        Assert.DoesNotContain("Timing:", output);
    }

    [Fact]
    public async Task DiagnosticsReportPhaseDurationsWithoutEchoingInput()
    {
        var observations = 0;
        var output = await BrowserAutomationBatch.ExecuteAsync(
            """[{"action":"type","target":"secret-target","value":"secret-password"},{"action":"click"}]""",
            _ => Task.FromResult(new BrowserActionResult(true, "Done", TargetWaitMs: 3, ElapsedMs: 5)),
            () => { observations++; return Task.FromResult("fresh observation"); },
            diagnostics: true);
        Assert.Equal(1, observations);
        Assert.Contains("Completed 2 of 2 steps", output);
        Assert.Contains("target-ready=6 ms", output);
        Assert.Contains("actions=", output);
        Assert.Contains("observation=", output);
        Assert.DoesNotContain("secret-target", output);
        Assert.DoesNotContain("secret-password", output);
    }

    [Fact]
    public void ActionDiagnosticsAreOptionalAndKeepFailureStatus()
    {
        var result = new BrowserActionResult(false, "No action executed.", TargetWaitMs: 12, ElapsedMs: 20);
        Assert.Equal("Error: No action executed.", result.ToDisplayText());
        Assert.StartsWith("Error: No action executed.", result.ToDisplayText(diagnostics: true));
        Assert.Contains("target-ready=12 ms; action=8 ms", result.ToDisplayText(diagnostics: true));
    }

    [Fact]
    public async Task MalformedBatchDoesNotEchoInput()
    {
        var output = await BrowserAutomationBatch.ExecuteAsync(
            "[secret-password",
            _ => throw new InvalidOperationException("must not execute"),
            () => throw new InvalidOperationException("must not observe"));
        Assert.Equal("Error: invalid JSON for steps.", output);
    }

    [Fact]
    public void DocumentScopesAreUniqueAndStayWithinJavascriptSafeIntegers()
    {
        var first = BrowserDomScript.Build("look");
        var second = BrowserDomScript.Build("look");
        Assert.NotEqual(first, second);
        Assert.True(BrowserDomScript.MaxScope * BrowserDomScript.NodesPerScope +
            BrowserDomScript.NodesPerScope - 1 <= 9_007_199_254_740_991);
    }

    [Fact]
    public void DomScriptAvoidsRegexLookbehind()
    {
        // Linux runs this script in WebKitGTK, which can't parse lookbehind before 2.40: one such regex
        // would fail every DOM tool there.
        var script = BrowserDomScript.Build("look");
        Assert.DoesNotContain("(?<=", script);
        Assert.DoesNotContain("(?<!", script);
    }

    [Fact]
    public void ScriptArgumentsAreQuotedWithoutReflectionSerialization()
    {
        const string value = "quotes: \"' slash: \\ newline:\n separator:\u2028 </script>";
        var script = BrowserDomScript.Build("type", "input", value);
        var start = script.IndexOf("const value = ", StringComparison.Ordinal) + "const value = ".Length;
        var end = script.IndexOf(";\n", start, StringComparison.Ordinal);
        using var literal = JsonDocument.Parse(script[start..end]);
        Assert.Equal(value, literal.RootElement.GetString());
        Assert.DoesNotContain("</script>", script);
    }

#if WINDOWS
    [Fact]
    public async Task UnansweredPageCallFailsAsUnresponsiveTabWithinItsBound()
    {
        var neverAnswered = new TaskCompletionSource<string>();

        var error = await Assert.ThrowsAsync<BrowserPageUnresponsiveException>(() =>
            BrowserService.WithPageResponseTimeout(() => neverAnswered.Task, call => call(), "tab-7", TimeSpan.FromMilliseconds(50)));

        var shown = BrowserActionResult.FromException(error).ToDisplayText();
        Assert.StartsWith("Error: Tab tab-7 did not answer", shown);
        Assert.Contains("not retried", shown);
        Assert.Equal(
            "Error: The browser operation timed out; any executed action was not retried.",
            BrowserActionResult.FromException(new TimeoutException()).ToDisplayText());
        Assert.True(BrowserActionResult.FromException(error).PageUnresponsive);
        Assert.True(BrowserActionResult.FromException(error).ShouldSkipObservation);
        Assert.False(BrowserActionResult.FromException(new TimeoutException()).PageUnresponsive);
    }

    [Fact]
    public async Task PageCallThatReachesTheUiThreadAfterItsBoundIsNeverStarted()
    {
        Func<Task<string>>? queued = null;
        var started = false;

        await Assert.ThrowsAsync<BrowserPageUnresponsiveException>(() =>
            BrowserService.WithPageResponseTimeout(
                () => { started = true; return Task.FromResult("acted"); },
                call => { queued = call; return new TaskCompletionSource<string>().Task; },
                "tab-7", TimeSpan.FromMilliseconds(50)));

        await Assert.ThrowsAsync<BrowserPageUnresponsiveException>(queued!);
        Assert.False(started);
    }

    [Fact]
    public async Task UnresponsivePageStopsStepsWithoutAnotherObservation()
    {
        var calls = 0;
        var observations = 0;
        var output = await BrowserAutomationBatch.ExecuteAsync(
            """[{"action":"click"},{"action":"click"}]""",
            _ => { calls++; throw new BrowserPageUnresponsiveException("tab-7", TimeSpan.FromSeconds(15)); },
            () => { observations++; return Task.FromResult("fresh observation"); });
        Assert.Equal(1, calls);
        Assert.Equal(0, observations);
        Assert.Contains("did not answer", output);
        Assert.Contains("Unexecuted steps: 2 (click)", output);
    }

    [Fact]
    public async Task ExpiredWaitStopsStepsWithoutAnotherObservation()
    {
        var observations = 0;
        var output = await BrowserAutomationBatch.ExecuteAsync(
            """[{"action":"wait","target":"#never","value":"500"},{"action":"click","target":"#next"}]""",
            _ => Task.FromResult(
                BrowserActionResult.Failure("Timeout waiting for a visible, enabled target.")
                    with { SkipObservation = true }),
            () => { observations++; return Task.FromResult("fresh observation"); });
        Assert.Equal(0, observations);
        Assert.Contains("Timeout waiting for a visible, enabled target.", output);
        Assert.DoesNotContain("fresh observation", output);
        Assert.Contains("Unexecuted steps: 2 (click)", output);
    }
#endif
}
