using Microsoft.Copilot;
using Lumi.Services;
using Xunit;

namespace Lumi.Tests;

public class ToolDisplayHelperTests
{
    [Theory]
    [InlineData("code_review", "Reviewing code", "🔍")]
    [InlineData("generate_tests", "Generating tests", "🧪")]
    [InlineData("explain_code", "Explaining code", "📖")]
    [InlineData("analyze_project", "Analyzing project", "🏗")]
    public void RetiredCodingHelpers_KeepHistoricalTranscriptLabels(string toolName, string expectedName, string expectedGlyph)
    {
        var (name, _) = ToolDisplayHelper.GetFriendlyToolDisplay(toolName, null, "{}");

        Assert.Equal(expectedName, name);
        Assert.Equal(expectedName, ToolDisplayHelper.FormatToolStatusName(toolName));
        Assert.Equal(expectedGlyph, ToolDisplayHelper.GetToolGlyph(toolName));
        Assert.NotEmpty(ToolDisplayHelper.GetToolIconKey(toolName));
    }

    [Theory]
    [InlineData(ToolDisplayHelper.BrowserTabsToolName, "Managing browser tabs", "🌐", "{\"action\":\"switch\",\"tabId\":\"tab-alpha\"}", "switch: tab-alpha")]
    [InlineData(ToolDisplayHelper.BrowserTabsToolName, "Managing browser tabs", "🌐", "{\"action\":\"new\",\"url\":\"https://example.test\"}", "new: https://example.test")]
    [InlineData(ToolDisplayHelper.BrowserScreenshotToolName, "Taking browser screenshot", "📷", "{\"tabId\":\"tab-alpha\"}", "tab-alpha")]
    [InlineData(ToolDisplayHelper.BrowserScreenshotToolName, "Taking browser screenshot", "📷", "{}", null)]
    public void BrowserTools_HaveCoherentTranscriptLabelsAndGlyphs(
        string toolName, string expectedName, string expectedGlyph, string args, string? expectedInfo)
    {
        var (name, info) = ToolDisplayHelper.GetFriendlyToolDisplay(toolName, null, args);

        Assert.Equal(expectedName, name);
        Assert.Equal(expectedInfo, info);
        Assert.Equal(expectedName, ToolDisplayHelper.FormatToolStatusName(toolName, args));
        Assert.Equal(expectedGlyph, ToolDisplayHelper.GetToolGlyph(toolName));
        Assert.Equal(toolName, ToolDisplayHelper.ToRuntimeToolName(toolName));
    }

    [Theory]
    [InlineData("read_source", """{"provider":"hacker-news","operation":"search","args":{"query":"from:private@example.com"}}""", "Checking Hacker news")]
    [InlineData("read_source", """{"provider":"whatsapp","operation":"messages","args":{"chat":"private"}}""", "Checking WhatsApp")]
    [InlineData("act_on_source", """{"provider":"gmail","operation":"draft_reply","args":{"body":"private"}}""", "Gmail · Draft reply")]
    [InlineData("manage_sources", """{"action":"create"}""", "Manage sources")]
    public void SourceTools_NameTheSiteButNeverWhatWasAskedOfIt(string toolName, string args, string expected)
        => Assert.Equal((expected, null), ToolDisplayHelper.GetFriendlyToolDisplay(toolName, null, args));

    [Fact]
    public void DesktopBatch_UsesLocalizedDisplayAndKeepsDetailsExpandable()
    {
        Assert.Equal(("Automating window", "Benchmark"),
            ToolDisplayHelper.GetFriendlyToolDisplay("ui_do", null, """{"title":"Benchmark","steps":[]}"""));
        Assert.Equal("Automating window", ToolDisplayHelper.FormatToolStatusName("ui_do"));
        Assert.Equal(ToolDisplayHelper.GetToolGlyph("ui_inspect"), ToolDisplayHelper.GetToolGlyph("ui_do"));
        Assert.False(ToolDisplayHelper.IsCompactEligible("ui_do"));
    }

    [Fact]
    public void ToRuntimeToolNames_NormalizesLegacyBrowserToolsForSdk()
    {
        var normalized = ToolDisplayHelper.ToRuntimeToolNames(
        [
            "browser",
            "browser_look",
            "browser_find",
            "browser_do",
            "browser_js",
            "code_review"
        ]);

        Assert.Equal(
        [
            "lumi_browser_open",
            "lumi_browser_look",
            "lumi_browser_find",
            "lumi_browser_do",
            "lumi_browser_js",
            "code_review"
        ], normalized);
    }

    [Fact]
    public void FormatToolStatusName_Task_UsesFriendlyAgentLabel()
    {
        var status = ToolDisplayHelper.FormatToolStatusName("task", "{\"agent_type\":\"explore\"}");

        Assert.Equal("Running explore", status);
    }

    [Fact]
    public void FormatToolStatusName_AgentTool_UsesFriendlyAgentLabel()
    {
        var status = ToolDisplayHelper.FormatToolStatusName("agent:Coding Lumi");

        Assert.Equal("Running Coding Lumi", status);
    }

    [Fact]
    public void FormatProgressLabel_AppendsEllipsisWithoutDuplicatingRunningPrefix()
    {
        var status = ToolDisplayHelper.FormatProgressLabel("Running command");

        Assert.Equal("Running command…", status);
        Assert.DoesNotContain("Running Running", status);
    }

    [Fact]
    public void FormatProgressLabel_PreservesExistingEllipsis()
    {
        var status = ToolDisplayHelper.FormatProgressLabel("Thinking…");

        Assert.Equal("Thinking…", status);
    }

    [Fact]
    public void FormatProgressLabel_LeavesStandaloneActionPhraseIntact()
    {
        var baseLabel = ToolDisplayHelper.FormatToolStatusName("view", "{\"path\":\"E:\\\\repo\\\\sample.txt\"}");
        var status = ToolDisplayHelper.FormatProgressLabel(baseLabel);

        Assert.Equal("Reading sample.txt…", status);
    }

    [Fact]
    public void FormatToolStatusName_FetchSkill_UsesSkillName()
    {
        var status = ToolDisplayHelper.FormatToolStatusName("fetch_skill", "{\"name\":\"Debug Expert\"}");

        Assert.Equal("Using Debug Expert", status);
    }

    [Fact]
    public void NativeSkill_UsesSkillArgumentAndRetainsLegacyToolAlias()
    {
        const string args = "{\"skill\":\"debug-expert\"}";
        Assert.Equal("Using debug-expert", ToolDisplayHelper.FormatToolStatusName("skill", args));
        Assert.Equal(("Using debug-expert", null), ToolDisplayHelper.GetFriendlyToolDisplay("skill", null, args));
        Assert.Equal("**Skill:** debug-expert", ToolDisplayHelper.FormatToolArgsFriendly("skill", args));
        Assert.Equal(ToolDisplayHelper.GetToolGlyph("fetch_skill"), ToolDisplayHelper.GetToolGlyph("skill"));
        Assert.True(ToolDisplayHelper.IsCompactEligible("skill"));
        Assert.Equal(["skill"], ToolDisplayHelper.ToRuntimeToolNames(["fetch_skill", "skill"]));
    }

    [Fact]
    public void NativeSkill_DisplayNameOverridesSlugWithoutChangingArguments()
    {
        const string args = "{\"skill\":\"native-skill-trial\"}";
        const string displayName = "Native Skill Trial";
        Assert.Equal("Using Native Skill Trial", ToolDisplayHelper.FormatToolStatusName("skill", args, displayName));
        Assert.Equal("Using Native Skill Trial",
            ToolDisplayHelper.GetFriendlyToolDisplay("skill", null, args, displayName).Name);
        Assert.Equal("**Skill:** Native Skill Trial", ToolDisplayHelper.FormatToolArgsFriendly("skill", args, displayName));

        var original = new Lumi.Models.ChatMessage
        {
            Role = "tool",
            ToolName = "skill",
            ToolSkillName = displayName,
            Content = args,
        };
        var clone = original.Clone();
        var json = System.Text.Json.JsonSerializer.Serialize(
            new System.Collections.Generic.List<Lumi.Models.ChatMessage> { clone },
            Lumi.Models.AppDataJsonContext.Default.ListChatMessage);
        var restored = Assert.Single(System.Text.Json.JsonSerializer.Deserialize(
            json, Lumi.Models.AppDataJsonContext.Default.ListChatMessage)!);
        Assert.Equal(displayName, restored.ToolSkillName);
        Assert.Equal(args, restored.Content);
    }

    [Fact]
    public void GetFriendlyToolDisplay_FetchSkill_UsesSkillNameInLabel()
    {
        var (name, info) = ToolDisplayHelper.GetFriendlyToolDisplay("fetch_skill", null, "{\"name\":\"Debug Expert\"}");

        Assert.Equal("Using Debug Expert", name);
        Assert.Null(info);
    }

    [Fact]
    public void GetFriendlyToolDisplay_PowerShell_PosixAliasLabels_AreWindowsInvariant()
    {
        // Windows parity: the POSIX friendly-label aliases (cat/cp/rm/tar/...) added for macOS/Linux
        // must NOT change what a Windows user sees. On Windows the shell tool is PowerShell where
        // cat/cp/rm are built-in aliases and tar.exe ships in-box, but the transcript has always shown
        // those commands verbatim — so on Windows the chip must still render the raw command.
        if (!OperatingSystem.IsWindows())
            return;

        Assert.Equal("cat notes.txt",
            ToolDisplayHelper.GetFriendlyToolDisplay("powershell", null, "{\"command\":\"cat notes.txt\"}").Info);
        Assert.Equal("cp a.txt b.txt",
            ToolDisplayHelper.GetFriendlyToolDisplay("powershell", null, "{\"command\":\"cp a.txt b.txt\"}").Info);
        Assert.Equal("rm old.txt",
            ToolDisplayHelper.GetFriendlyToolDisplay("powershell", null, "{\"command\":\"rm old.txt\"}").Info);
        Assert.Equal("tar -xf a.tar",
            ToolDisplayHelper.GetFriendlyToolDisplay("powershell", null, "{\"command\":\"tar -xf a.tar\"}").Info);

        // The legacy PowerShell-cmdlet mapping still summarizes on Windows — proof the fix only gated
        // the newly-added POSIX aliases and left the existing Windows branches untouched.
        Assert.NotEqual("Get-Content notes.txt",
            ToolDisplayHelper.GetFriendlyToolDisplay("powershell", null, "{\"command\":\"Get-Content notes.txt\"}").Info);
    }

    [Fact]
    public void FormatToolArgsFriendly_FetchSkill_ShowsSkillField()
    {
        var args = ToolDisplayHelper.FormatToolArgsFriendly("fetch_skill", "{\"name\":\"Debug Expert\"}");

        Assert.Equal("**Skill:** Debug Expert", args);
    }

    [Fact]
    public void GetToolGlyph_FetchSkill_UsesSkillGlyph()
    {
        var glyph = ToolDisplayHelper.GetToolGlyph("fetch_skill");

        Assert.Equal("⚡", glyph);
    }

    [Fact]
    public void GetFriendlyToolDisplay_ManageCurrentChat_DescribesInspection()
    {
        var (name, info) = ToolDisplayHelper.GetFriendlyToolDisplay(
            "manage_current_chat",
            null,
            "{\"action\":\"get\"}");

        Assert.Equal("Inspecting current chat", name);
        Assert.Equal("get", info);
        Assert.Equal("💬", ToolDisplayHelper.GetToolGlyph("manage_current_chat"));
    }

    [Fact]
    public void GetFriendlyToolDisplay_ManageCurrentChat_DescribesWorkspaceUpdate()
    {
        var (name, info) = ToolDisplayHelper.GetFriendlyToolDisplay(
            "manage_current_chat",
            null,
            "{\"action\":\"update\",\"workspace\":\"E:\\\\repo-wt\"}");

        Assert.Equal("Updating current chat", name);
        Assert.Equal("update: E:\\repo-wt", info);
    }

    [Fact]
    public void TruncateInlineLabel_CollapsesWhitespaceAndAddsEllipsis()
    {
        var label = ToolDisplayHelper.TruncateInlineLabel("  Reading    a very long file name.txt  ", 18);

        Assert.Equal("Reading a very lo…", label);
    }

    [Theory]
    [InlineData("", 28, "")]
    [InlineData("\t \r\n\u0085\u00a0\u2003\u2028\u2029\u3000", 28, "")]
    [InlineData("  Reading\t\r\nfile.txt  ", 28, "Reading file.txt")]
    [InlineData("\u00a0Read\u0085a\u2003file\u2028now\u3000", 28, "Read a file now")]
    [InlineData("Read\u200bfile", 28, "Read\u200bfile")]
    [InlineData("abc", 3, "abc")]
    [InlineData("abc\t \r\n", 3, "abc")]
    [InlineData("ab\t\tc", 3, "ab…")]
    [InlineData("ab  c", 4, "ab c")]
    [InlineData("ab  cd", 4, "ab…")]
    [InlineData("abcd", 3, "ab…")]
    [InlineData("a", 1, "a")]
    [InlineData("ab", 1, "a…")]
    [InlineData("", 0, "")]
    [InlineData("ab", 0, "a…")]
    public void TruncateInlineLabel_PreservesWhitespaceAndLengthBoundaries(string text, int maxLength, string expected)
    {
        Assert.Equal(expected, ToolDisplayHelper.TruncateInlineLabel(text, maxLength));
    }

    [Fact]
    public void TruncateInlineLabel_LargeWhitespaceRichInput_DoesNotTimeout()
    {
        var text = string.Concat(Enumerable.Repeat("word\t", 2_000_000));

        Assert.Equal("word word word word word wo…", ToolDisplayHelper.TruncateInlineLabel(text, 28));
    }

    [Fact]
    public void IsSearchTool_RecognizesBuiltInWebSearch()
    {
        Assert.True(ToolDisplayHelper.IsSearchTool("web_search"));
        Assert.True(ToolDisplayHelper.IsSearchTool("search"));
        Assert.False(ToolDisplayHelper.IsSearchTool("lumi_fetch"));
    }

    [Fact]
    public void ExtractSearchSources_UsesResourceLinksAndDeduplicatesByUrl()
    {
        var result = new ToolExecutionCompleteResult
        {
            Content = "ok",
            Contents =
            [
                new ToolExecutionCompleteContentResourceLink
                {
                    Name = "Example",
                    Title = "Example title",
                    Description = "Example snippet",
                    Uri = "https://example.com/article"
                },
                new ToolExecutionCompleteContentResourceLink
                {
                    Name = "Fallback title",
                    Uri = "https://contoso.com/post"
                },
                new ToolExecutionCompleteContentResourceLink
                {
                    Name = "Duplicate",
                    Title = "Ignored duplicate",
                    Uri = "https://example.com/article"
                },
                new ToolExecutionCompleteContentResourceLink
                {
                    Name = "Local file",
                    Uri = "file:///C:/temp/result.txt"
                },
                new ToolExecutionCompleteContentText
                {
                    Text = "plain text"
                }
            ]
        };

        var sources = ToolDisplayHelper.ExtractSearchSources(result);

        Assert.Collection(
            sources,
            first =>
            {
                Assert.Equal("Example title", first.Title);
                Assert.Equal("Example snippet", first.Snippet);
                Assert.Equal("https://example.com/article", first.Url);
            },
            second =>
            {
                Assert.Equal("Fallback title", second.Title);
                Assert.Equal(string.Empty, second.Snippet);
                Assert.Equal("https://contoso.com/post", second.Url);
            });
    }

    [Fact]
    public void IsWebFetchTool_RecognizesFetchVariants()
    {
        Assert.True(ToolDisplayHelper.IsWebFetchTool("web_fetch"));
        Assert.True(ToolDisplayHelper.IsWebFetchTool("fetch"));
        Assert.True(ToolDisplayHelper.IsWebFetchTool("lumi_fetch"));
        Assert.False(ToolDisplayHelper.IsWebFetchTool("web_search"));
        Assert.False(ToolDisplayHelper.IsWebFetchTool(null));
    }

    [Fact]
    public void ExtractFetchSource_UsesFetchArgumentsAndReadableResult()
    {
        var source = ToolDisplayHelper.ExtractFetchSource("{\"url\":\"https://example.com/article\"}");

        Assert.NotNull(source);
        Assert.Equal("example.com", source.Title);
        Assert.Equal(string.Empty, source.Snippet);
        Assert.Equal("https://example.com/article", source.Url);
    }

    [Fact]
    public void ExtractFetchSource_IgnoresMissingOrNonWebUrl()
    {
        Assert.Null(ToolDisplayHelper.ExtractFetchSource("{}"));
        Assert.Null(ToolDisplayHelper.ExtractFetchSource("{\"url\":\"file:///C:/temp/page.html\"}"));
    }

    [Fact]
    public void CleanTerminalOutput_PreservesLongWhitespaceAfterANonTrailingMarker()
    {
        var output = "<exited with exit code 1>" + new string(' ', 16 * 1024 * 1024) + "after";

        Assert.Equal(output, ToolDisplayHelper.CleanTerminalOutput(output));
    }

    [Theory]
    [InlineData("<exited with exit code 0>", "")]
    [InlineData("output\r\n<EXITED WITH EXIT CODE 42> \r\n", "output")]
    [InlineData("output\u00a0<exited with exit code \u0661>\u00a0", "output")]
    [InlineData("<exited with exit code 1>\nmore\n<exited with exit code > \n",
        "<exited with exit code 1>\nmore\n<exited with exit code >")]
    public void CleanTerminalOutput_StripsOnlyAValidTrailingExitMarker(string input, string expected)
    {
        Assert.Equal(expected, ToolDisplayHelper.CleanTerminalOutput(input));
    }

    [Fact]
    public void ExtractTerminalOutput_PreservesLongerLiveOutputOverCompletionPreview()
    {
        var result = new ToolExecutionCompleteResult
        {
            Content = "",
            Contents = [new ToolExecutionCompleteContentShellExit { ShellId = "shell-1", ExitCode = 0, OutputPreview = "First line" }]
        };
        var liveOutput = "First line\nMore output\nFinal line";

        Assert.Equal(liveOutput, ToolDisplayHelper.ExtractTerminalOutput(result, liveOutput));
        Assert.Equal("First line", ToolDisplayHelper.ExtractTerminalOutput(result));
        Assert.Equal("First line", ToolDisplayHelper.ExtractTerminalOutput(result, "First"));
    }

    [Fact]
    public void ExtractFailedToolOutput_IncludesSdkErrorMessageAndCode()
    {
        var output = ToolDisplayHelper.ExtractFailedToolOutput(
            new ToolExecutionCompleteError
            {
                Message = "MCP server returned an example lookup failure.",
                Code = "failure"
            },
            result: null);

        Assert.Equal("MCP server returned an example lookup failure. (code: failure)", output);
    }

    [Fact]
    public void ExtractFailedToolOutput_IncludesAllResultTextFields()
    {
        var output = ToolDisplayHelper.ExtractFailedToolOutput(
            error: null,
            result: new ToolExecutionCompleteResult
            {
                Content = "summary",
                DetailedContent = "full result",
                Contents =
                [
                    new ToolExecutionCompleteContentText { Text = "stderr details" }
                ]
            });

        Assert.Contains("stderr details", output);
        Assert.Contains("full result", output);
        Assert.Contains("summary", output);
    }

    [Fact]
    public void ExtractFailedToolOutput_IncludesErrorAndDetailedResult()
    {
        var output = ToolDisplayHelper.ExtractFailedToolOutput(
            new ToolExecutionCompleteError
            {
                Message = "MCP server failed.",
                Code = "failure"
            },
            new ToolExecutionCompleteResult
            {
                Content = string.Empty,
                DetailedContent = "Underlying stack trace"
            });

        Assert.Contains("MCP server failed. (code: failure)", output);
        Assert.Contains("Underlying stack trace", output);
    }

    [Fact]
    public void ExtractFailedToolOutput_TruncatesLargeResult()
    {
        var output = ToolDisplayHelper.ExtractFailedToolOutput(
            error: null,
            result: new ToolExecutionCompleteResult
            {
                Content = string.Empty,
                DetailedContent = new string('x', 8100)
            });

        Assert.NotNull(output);
        Assert.True(output.Length <= 8000);
        Assert.Contains("[Output truncated]", output);
    }

    [Fact]
    public void ExtractFailedToolOutput_RemovesAnsiAndUnsafeControls()
    {
        var output = ToolDisplayHelper.ExtractFailedToolOutput(
            new ToolExecutionCompleteError
            {
                Message = "\u001b]8;;https://example.com\u0007\u001b[31mFailed\u001b[0m\u001b]8;;\u0007\u0001\u202E",
                Code = " bad \u0002"
            },
            result: null);

        Assert.Equal("Failed (code: bad)", output);
    }

    [Fact]
    public void ExtractFailedToolOutput_RedactsCommonSecrets()
    {
        var output = ToolDisplayHelper.ExtractFailedToolOutput(
            error: null,
            result: new ToolExecutionCompleteResult
            {
                Content = string.Empty,
                DetailedContent = "OPENAI_API_KEY=sk-secret AWS_SECRET_ACCESS_KEY='aws secret' \"access_token\": \"ghp_secret\" \"password\": \"secret password\" client_secret=\"client secret\" \"Authorization\": \"Bearer bearer-token\" Authorization: Basic basic-token"
            });

        Assert.DoesNotContain("sk-secret", output);
        Assert.DoesNotContain("aws secret", output);
        Assert.DoesNotContain("ghp_secret", output);
        Assert.DoesNotContain("secret password", output);
        Assert.DoesNotContain("client secret", output);
        Assert.DoesNotContain("bearer-token", output);
        Assert.DoesNotContain("basic-token", output);
        Assert.Contains("OPENAI_API_KEY=[REDACTED]", output);
        Assert.Contains("AWS_SECRET_ACCESS_KEY='[REDACTED]'", output);
        Assert.Contains("\"access_token\": \"[REDACTED]\"", output);
        Assert.Contains("\"password\": \"[REDACTED]\"", output);
        Assert.Contains("client_secret=\"[REDACTED]\"", output);
        Assert.Contains("\"Authorization\": \"Bearer [REDACTED]\"", output);
        Assert.Contains("Authorization: Basic [REDACTED]", output);
    }
}
