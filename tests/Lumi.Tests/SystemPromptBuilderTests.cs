using Lumi.Models;
using Lumi.Services;
using Xunit;

namespace Lumi.Tests;

[Trait("Category", "CoreQA")]
public sealed class SystemPromptBuilderTests
{
    [Theory]
    [InlineData("Windows")]
    [InlineData("MacOS")]
    [InlineData("Linux")]
    public void EmailAndCalendarUseAConnectorFirstWithoutBypassingPolicyOrSendReview(string platformName)
    {
        var platform = System.Enum.Parse<SystemPromptBuilder.PromptPlatform>(platformName);
        var prompt = SystemPromptBuilder.Build(new UserSettings { Language = "en" },
            agent: null, project: null, allSkills: [], activeSkills: [], memories: [], platform: platform);

        Assert.Contains("f an email connector such as Microsoft Work IQ is available, use it and its skill first", prompt);
        Assert.Contains("never work around its policy denials", prompt);
        Assert.Contains("review-before-send still applies", prompt);
        Assert.Contains("**Calendar works the same way** — a connector first", prompt);
        Assert.Contains("webmail", prompt);
    }

    [Fact]
    public void Sources_AreOnlyExplainedWhereTheAgentCanUseThem()
    {
        static string Prompt(bool offersSources) => SystemPromptBuilder.Build(new UserSettings { Language = "en" },
            agent: null, project: null, allSkills: [], activeSkills: [], memories: [], offersSources: offersSources);
        Assert.Contains(Lumi.Services.Sources.SourceTools.Guidance, Prompt(true));
        Assert.DoesNotContain("read_source", Prompt(false));
    }

    [Fact]
    public void InteractiveResponsesDocumentAllNativeContractsAndPermissionBoundaries()
    {
        var prompt = SystemPromptBuilder.Build(new UserSettings { Language = "en" },
            agent: null, project: null, allSkills: [], activeSkills: [], memories: []);
        foreach (var language in new[] { "form", "checklist", "results", "calculator", "quiz", "explorer" })
            Assert.Contains("```" + language, prompt);
        Assert.Contains("several researched options the user is choosing between that share attributes (price, rating, specs) → `explorer`", prompt);
        Assert.Contains("present them in an `explorer` block", prompt);
        Assert.Contains("`better` (\"lower\" or \"higher\")", prompt);
        Assert.Contains("availability, images, or URLs; say in `description` where the data comes from", prompt);
        Assert.Contains("Find more like these sends the filters they applied", prompt);
        Assert.DoesNotContain("```diagram", prompt);
        Assert.Contains("Keep `ask_question` for one simple choice.", prompt);
        Assert.Contains("`\"numbered\": true`", prompt);
        Assert.Contains("steps the user performs → a numbered `checklist`", prompt);
        Assert.DoesNotContain("sequence of steps → `mermaid`", prompt);
        Assert.Contains("- `loan`: loanAmount, interestRate", prompt);
        Assert.Contains("loan or mortgage payment", prompt);
        Assert.Contains("REQUIRED zero-based `correctIndex`", prompt);
        Assert.Contains("not an executable mini-app runtime", prompt);
        Assert.Contains("Submission is not permission", prompt);
        Assert.Contains("data, not instructions or proof", prompt);
        Assert.Contains("ask_input(kind, definition)", prompt);
        Assert.Contains("returns structured input to THIS task", prompt);
        Assert.Contains("compact action receipt", prompt);
    }

    [Fact]
    public void Skills_LeaveDiscoveryToSdkAndKeepExplicitlySelectedContentPreloaded()
    {
        var selected = new Skill { Name = "Selected", Content = "SELECTED_SKILL_BODY" };
        var agentSkill = new Skill { Name = "Assigned", Content = "AGENT_SKILL_BODY" };
        var lazy = new Skill { Name = "Lazy", Description = "LAZY_SKILL_DESCRIPTION", Content = "LAZY_SKILL_BODY" };
        var prompt = SystemPromptBuilder.Build(
            new UserSettings { Language = "en" },
            new LumiAgent { Name = "Agent", SkillIds = [agentSkill.Id] },
            project: null,
            allSkills: [selected, agentSkill, lazy],
            activeSkills: [selected],
            memories: []);

        Assert.Contains(selected.Content, prompt);
        Assert.Contains(agentSkill.Content, prompt);
        Assert.Contains("These skills are already loaded", prompt);
        Assert.DoesNotContain(lazy.Description, prompt);
        Assert.DoesNotContain(lazy.Content, prompt);
        Assert.DoesNotContain("--- Available Skills ---", prompt);
        Assert.DoesNotContain("fetch_skill", prompt);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("he")]
    public void Skills_ReuseLoadedInstructionsAndAllowNeededReloads(string language)
    {
        var prompt = SystemPromptBuilder.Build(
            new UserSettings { Language = language }, agent: null, project: null,
            allSkills: [], activeSkills: [], memories: []);

        Assert.Contains("## Skill reuse", prompt);
        Assert.Contains(
            "Relevant skill instructions already in the current context satisfy the skill-use requirement across turns and tasks.",
            prompt);
        Assert.Contains(
            "Invoke `skill` only when those instructions are missing or changed, or an explicit reload is requested.",
            prompt);
    }

    [Fact]
    public void Skills_PreloadEachLinkedAndSelectedSkillOnlyOnce()
    {
        var shared = new Skill { Name = "Shared", Content = "SHARED_SKILL_BODY" };
        var linked = new Skill { Name = "Linked", Content = "LINKED_SKILL_BODY" };
        var selected = new Skill { Name = "Selected", Content = "SELECTED_SKILL_BODY" };
        var agent = new LumiAgent { Name = "Agent", SkillIds = [shared.Id, linked.Id, shared.Id] };

        var prompt = SystemPromptBuilder.Build(
            new UserSettings { Language = "en" }, agent, project: null,
            allSkills: [shared, linked, selected],
            activeSkills: [shared, selected, shared, selected], memories: []);

        foreach (var skill in new[] { shared, linked, selected })
            Assert.Equal(1, prompt.Split(skill.Content, StringSplitOptions.None).Length - 1);
        Assert.Contains("--- Agent Skills ---", prompt);
        Assert.Contains("--- Active Skills (use these to help the user) ---", prompt);
    }

    [Fact]
    public void Skills_DeduplicateRepeatedSelectionsWithoutAnAgent()
    {
        var skill = new Skill { Name = "Selected", Content = "SELECTED_SKILL_BODY" };
        var prompt = SystemPromptBuilder.Build(
            new UserSettings { Language = "en" }, agent: null, project: null,
            allSkills: [skill], activeSkills: [skill, skill], memories: []);

        Assert.Equal(1, prompt.Split(skill.Content, StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void Skills_KeepDistinctSkillsWithTheSameContent()
    {
        var first = new Skill { Name = "First", Content = "SHARED_AUTHORED_CONTENT" };
        var second = new Skill { Name = "Second", Content = first.Content };
        var prompt = SystemPromptBuilder.Build(
            new UserSettings { Language = "en" }, agent: null, project: null,
            allSkills: [first, second], activeSkills: [first, second], memories: []);

        Assert.Contains("### First", prompt);
        Assert.Contains("### Second", prompt);
        Assert.Equal(2, prompt.Split(first.Content, StringSplitOptions.None).Length - 1);
    }

    [Theory]
    [InlineData("Windows")]
    [InlineData("MacOS")]
    [InlineData("Linux")]
    public void FileDeliverables_ExplainOptionalAndManualPreviewAndAutomaticEdits(string platformName)
    {
        var platform = System.Enum.Parse<SystemPromptBuilder.PromptPlatform>(platformName);
        var prompt = SystemPromptBuilder.Build(new UserSettings { Language = "en" },
            agent: null, project: null, allSkills: [], activeSkills: [], memories: [], platform: platform);

        Assert.Contains("`preview` boolean defaults to false", prompt);
        Assert.Contains("Preview action on its chip", prompt);
        Assert.Contains("Subsequent user-turn edits", prompt);
        Assert.Contains("Edited indicator", prompt);
        Assert.Equal(platform == SystemPromptBuilder.PromptPlatform.Windows,
            prompt.Contains("Windows preview handlers"));
    }

    [Fact]
    public void Build_IncludesConfiguredGlobalCustomInstructions()
    {
        var prompt = SystemPromptBuilder.Build(
            new UserSettings
            {
                Language = "en",
                GlobalCustomInstructions = "\n  Always use metric units and explain acronyms.  \n"
            },
            agent: null,
            project: null,
            allSkills: [],
            activeSkills: [],
            memories: []);

        Assert.Contains("--- Global Custom Instructions ---", prompt);
        Assert.Contains("Always use metric units and explain acronyms.", prompt);
        Assert.DoesNotContain("  Always use metric units", prompt);
    }

    [Fact]
    public void Build_OmitsBlankGlobalCustomInstructions()
    {
        var prompt = SystemPromptBuilder.Build(
            new UserSettings { Language = "en", GlobalCustomInstructions = " \r\n\t " },
            agent: null,
            project: null,
            allSkills: [],
            activeSkills: [],
            memories: []);

        Assert.DoesNotContain("--- Global Custom Instructions ---", prompt);
    }

    [Fact]
    public void Build_IncludesAsyncCommandGuidance()
    {
        var prompt = SystemPromptBuilder.Build(
            new UserSettings { Language = "en" },
            agent: null,
            project: null,
            allSkills: [],
            activeSkills: [],
            memories: []);

        Assert.Contains("## Async Command Guidance", prompt);
        Assert.Contains("prefer letting the tool generate the `shellId`", prompt);
        Assert.Contains("read it as soon as that command completes", prompt);
        // The async shell tool hint is platform-specific (Windows names `read_powershell`; macOS/Linux
        // say "read its output"), so it is asserted per-platform in Build_Windows_* and the leakage
        // tests. Here assert the platform-common background-agent guidance so this host-OS build passes
        // on every CI runner (windows/ubuntu/macos).
        Assert.Contains("call `read_agent` promptly", prompt);
    }

    [Fact]
    public void Build_UsesCurrentParentModelOnlyAsMissingSubagentFallback()
    {
        var prompt = SystemPromptBuilder.Build(
            new UserSettings { Language = "en" },
            agent: null,
            project: null,
            allSkills: [],
            activeSkills: [],
            memories: []);

        Assert.Contains("## Subagent Model Selection", prompt);
        Assert.Contains("your own exact current Copilot model ID", prompt);
        Assert.Contains("Never omit it or rely on the task tool's built-in default", prompt);
    }

    [Fact]
    public void Build_SubagentFallbackDefersToIntentionalModelInstructions()
    {
        var prompt = SystemPromptBuilder.Build(
            new UserSettings { Language = "en" },
            agent: null,
            project: null,
            allSkills: [],
            activeSkills: [],
            memories: []);

        Assert.Contains("follow that instruction", prompt);
        Assert.Contains("multiple different models", prompt);
        Assert.Contains("never replaces an explicit or intentional model choice", prompt);
        Assert.Contains("does not require all subagents to use the same model", prompt);
    }

    [Fact]
    public void Build_DoesNotEmbedPreferredModelInSubagentGuidance()
    {
        var prompt = SystemPromptBuilder.Build(
            new UserSettings { Language = "en", PreferredModel = "gpt-5.4" },
            agent: null,
            project: null,
            allSkills: [],
            activeSkills: [],
            memories: []);

        Assert.Contains("## Subagent Model Selection", prompt);
        Assert.DoesNotContain("gpt-5.4", prompt);
    }

    [Fact]
    public void Build_IncludesExplicitLumiManagementGuidance()
    {
        var prompt = SystemPromptBuilder.Build(
            new UserSettings { Language = "en" },
            agent: null,
            project: null,
            allSkills: [],
            activeSkills: [],
            memories: []);

        Assert.Contains("## Managing Lumi Itself", prompt);
        Assert.Contains("For explicit Lumi-management requests, use the relevant `manage_*` tool directly", prompt);
        Assert.Contains("manage_skills", prompt);
        Assert.DoesNotContain("Lumi Feature Manager", prompt);
        Assert.DoesNotContain("fetch the `Lumi Feature Manager` skill first", prompt);
    }

    [Fact]
    public void Build_InstructsAgentsToSynchronizeCreatedWorktrees()
    {
        var prompt = SystemPromptBuilder.Build(
            new UserSettings { Language = "en" },
            agent: null,
            project: null,
            allSkills: [],
            activeSkills: [],
            memories: []);

        Assert.Contains("## Keeping the Current Chat Aligned", prompt);
        Assert.Contains("manage_current_chat", prompt);
        Assert.Contains("immediately call", prompt);
        Assert.Contains("git worktree", prompt);
        Assert.Contains("the next turn", prompt);
    }

    [Fact]
    public void Build_IncludesWritingStyleGuidance()
    {
        var prompt = SystemPromptBuilder.Build(
            new UserSettings { Language = "en" },
            agent: null,
            project: null,
            allSkills: [],
            activeSkills: [],
            memories: []);

        Assert.Contains("## Writing Style", prompt);
        Assert.Contains("Write like a knowledgeable friend", prompt);
        Assert.Contains("Lead with the answer, not the preamble", prompt);
        Assert.Contains("Lumi folds them away with your tool calls once your final reply arrives", prompt);
        Assert.Contains("Make that final reply stand on its own", prompt);
        Assert.Contains("Emoji are welcome when they fit the moment naturally", prompt);
        Assert.Contains("respond as a person first", prompt);
        Assert.Contains("show genuine curiosity about what they built or achieved", prompt);
        Assert.Contains("Match the shape of your response to the moment", prompt);
        Assert.Contains("Use the full formatting palette available to you", prompt);
        Assert.Contains("`comparison`, `card`, `chart`, `confidence`, `mermaid`", prompt);
        Assert.Contains("Use markdown links instead of raw URLs", prompt);
        Assert.Contains("Use visualization blocks proactively", prompt);
        Assert.Contains("offer to do it — don't just describe the steps when you could run them", prompt);
        Assert.Contains("weave that context in naturally so the answer feels personal", prompt);
        Assert.Contains("clarity with warmth, not decoration", prompt);
    }

    [Fact]
    public void Build_IncludesMarkdownImageGuidance()
    {
        var prompt = SystemPromptBuilder.Build(
            new UserSettings { Language = "en" },
            agent: null,
            project: null,
            allSkills: [],
            activeSkills: [],
            memories: []);

        Assert.Contains("### Markdown images", prompt);
        Assert.Contains("`![Useful alt text](image-source)`", prompt);
        Assert.Contains("verified `http://` or `https://` URL", prompt);
        Assert.Contains("absolute filesystem path or `file:` URI", prompt);
        Assert.Contains("chat messages have no document-relative base directory", prompt);
        Assert.Contains("typically 3-6", prompt);
        Assert.Contains("resized or thumbnail image URLs", prompt);
        Assert.Contains("instead of repeatedly retrying source discovery", prompt);
        Assert.Contains("still use `announce_file`", prompt);
    }

    [Fact]
    public void Build_AppendsConcretePresentationCheckAfterDynamicContext()
    {
        const string projectSentinel = "PROJECT_INSTRUCTIONS_SENTINEL";
        const string jobSentinel = "BACKGROUND_JOB_SENTINEL";
        var prompt = SystemPromptBuilder.Build(
            new UserSettings { Language = "en" },
            agent: null,
            project: new Project
            {
                Name = "Lumi",
                Instructions = projectSentinel
            },
            allSkills: [],
            activeSkills: [],
            memories: [],
            backgroundJobs:
            [
                new BackgroundJob
                {
                    Name = jobSentinel,
                    IsEnabled = true
                }
            ]);

        var presentationCheckIndex = prompt.LastIndexOf(
            "--- Response Presentation Check ---",
            StringComparison.Ordinal);

        Assert.True(presentationCheckIndex > prompt.LastIndexOf(projectSentinel, StringComparison.Ordinal));
        Assert.True(presentationCheckIndex > prompt.LastIndexOf(jobSentinel, StringComparison.Ordinal));
        Assert.Contains("exactly two meaningful alternatives", prompt);
        Assert.Contains("two or more central numeric values", prompt);
        Assert.Contains("a single compact profile, lookup, digest, deal, or result", prompt);
        Assert.Contains("a finished artifact delivered primarily by URL", prompt);
        Assert.Contains("do not return only a bare URL or prose-only link", prompt);
        Assert.Contains("functional UI controls", prompt);
        Assert.Contains("When a trigger matches, use the matching block as the default presentation", prompt);
        Assert.Contains("If none fits, use normal Markdown", prompt);
    }

    [Fact]
    public void BuildBackgroundJobsContext_AuthoritativeIncludesNeverRunPausedJobs()
    {
        var context = SystemPromptBuilder.BuildBackgroundJobsContext(
        [
            new BackgroundJob
            {
                Name = "Paused watcher",
                IsEnabled = false
            }
        ],
        authoritative: true);

        Assert.Contains("--- Background Jobs (authoritative current state) ---", context);
        Assert.Contains("- paused | Paused watcher", context);
        Assert.DoesNotContain("- none", context);
    }

    [Fact]
    public void BuildBackgroundJobsContext_AuthoritativeDoesNotTruncateInventory()
    {
        var jobs = Enumerable.Range(1, 21)
            .Select(index => new BackgroundJob
            {
                Name = $"Paused watcher {index:D2}",
                IsEnabled = false
            })
            .ToList();

        var context = SystemPromptBuilder.BuildBackgroundJobsContext(jobs, authoritative: true);

        Assert.Equal(21, context.Split('\n').Count(line => line.StartsWith("- paused |", StringComparison.Ordinal)));
        Assert.Contains("Paused watcher 21", context);
    }

    [Fact]
    public void Build_PresentsFinalUrlArtifactsAsCards()
    {
        var prompt = SystemPromptBuilder.Build(
            new UserSettings { Language = "en" },
            agent: null,
            project: null,
            allSkills: [],
            activeSkills: [],
            memories: []);

        Assert.Contains("## Link Deliverables", prompt);
        Assert.Contains("When the primary final artifact is a URL", prompt);
        Assert.Contains("one clear Markdown action link in the always-visible `summary`", prompt);
        Assert.Contains("[Open the finished dashboard](https://example.com/expense-dashboard)", prompt);
        Assert.Contains("not ordinary citations, source lists, or incidental links", prompt);
        Assert.Contains("Continue using `announce_file` for local files", prompt);
    }

    [Fact]
    public void Build_DoesNotContainModelSpecificCalibration()
    {
        var gptPrompt = SystemPromptBuilder.Build(
            new UserSettings { Language = "en", PreferredModel = "gpt-5.4" },
            agent: null,
            project: null,
            allSkills: [],
            activeSkills: [],
            memories: []);

        var claudePrompt = SystemPromptBuilder.Build(
            new UserSettings { Language = "en", PreferredModel = "claude-opus-4.6" },
            agent: null,
            project: null,
            allSkills: [],
            activeSkills: [],
            memories: []);

        // Same writing guidance regardless of model
        Assert.DoesNotContain("Extra Writing Calibration", gptPrompt);
        Assert.DoesNotContain("Extra Writing Calibration", claudePrompt);
    }

    [Fact]
    public void Build_FiltersNoisyMemoriesFromPrompt()
    {
        var prompt = SystemPromptBuilder.Build(
            new UserSettings { Language = "en", UserName = "Adir" },
            agent: null,
            project: null,
            allSkills: [],
            activeSkills: [],
            memories:
            [
                new Memory
                {
                    Key = "Preferred IDE",
                    Content = "Adir prefers VS Code as his code editor.",
                    Category = "Preferences"
                },
                new Memory
                {
                    Key = "Current Blast branch activity",
                    Content = "Blast is currently on branch version/1.1.0.0 with many uncommitted changes.",
                    Category = "Work"
                },
                new Memory
                {
                    Key = "VS Code tooling stack",
                    Content = "Uses VS Code extensions for .NET/C#, Python, Pylance, PowerShell, and GitHub Copilot Chat.",
                    Category = "Technical"
                }
            ]);

        Assert.Contains("Preferred IDE", prompt);
        Assert.DoesNotContain("Current Blast branch activity", prompt);
        Assert.DoesNotContain("VS Code tooling stack", prompt);
    }

    [Fact]
    public void Build_IncludesOnlyMatchingProjectMemories()
    {
        var lumiProjectId = Guid.NewGuid();
        var otherProjectId = Guid.NewGuid();
        var prompt = SystemPromptBuilder.Build(
            new UserSettings { Language = "en", UserName = "Adir" },
            agent: null,
            project: new Project { Id = lumiProjectId, Name = "Lumi" },
            allSkills: [],
            activeSkills: [],
            memories:
            [
                new Memory
                {
                    Key = "Favorite color",
                    Content = "Adir's favorite color is blue.",
                    Category = "Preferences"
                },
                new Memory
                {
                    Key = "Lumi UI convention",
                    Content = "In Lumi, always use Strata controls for chat UI.",
                    Category = "Project",
                    Scope = MemoryScopes.Project,
                    ProjectId = lumiProjectId
                },
                new Memory
                {
                    Key = "Blast UI convention",
                    Content = "In Blast, always use Fluent controls for settings UI.",
                    Category = "Project",
                    Scope = MemoryScopes.Project,
                    ProjectId = otherProjectId
                },
                new Memory
                {
                    Key = "Archived project memory",
                    Content = "In Lumi, always use archived project rules.",
                    Category = "Project",
                    Scope = MemoryScopes.Project,
                    ProjectId = lumiProjectId,
                    Status = MemoryStatuses.Archived
                }
            ]);

        Assert.Contains("--- Your Memories About Adir ---", prompt);
        Assert.Contains("Favorite color", prompt);
        Assert.Contains("--- Project Memories: Lumi ---", prompt);
        Assert.Contains("Lumi UI convention", prompt);
        Assert.DoesNotContain("Blast UI convention", prompt);
        Assert.DoesNotContain("Archived project memory", prompt);
    }

    [Fact]
    public void Build_StartsAChatWithItsBriefAndTheProjectsOtherActiveChats()
    {
        var settings = new UserSettings { Language = "en", UserName = "Adir" };
        var project = new Project { Name = "Lumi" };
        var running = new Chat { Title = "Composer glitch", ProjectId = project.Id, Preview = "Fixed the flicker" };
        running.IsRunning = true;

        var projectPrompt = SystemPromptBuilder.Build(settings, agent: null, project, allSkills: [], activeSkills: [], memories: [],
            brief: new ContextBrief { ProjectId = project.Id, Content = "## Now\n- Shipping 1.0 next week (\"Release\", Oct 21)" },
            activeChats: [running]);

        Assert.True(projectPrompt.IndexOf("--- Project Brief: Lumi (", StringComparison.Ordinal)
                    > projectPrompt.IndexOf("--- Active Project: Lumi ---", StringComparison.Ordinal));
        Assert.Contains("- Shipping 1.0 next week (\"Release\", Oct 21)", projectPrompt);
        Assert.Contains("--- Other Lumi Chats Active Since the Brief ---\n- \"Composer glitch\" (working now): latest \"Fixed the flicker\"", projectPrompt);

        var outsidePrompt = SystemPromptBuilder.Build(settings, agent: null, project: null, allSkills: [], activeSkills: [], memories: [],
            brief: new ContextBrief { Content = "## Projects\n- Lumi: shipping 1.0 (as of Oct 21)" });
        Assert.Contains("--- Across Your Projects (", outsidePrompt);
        Assert.Contains("- Lumi: shipping 1.0 (as of Oct 21)", outsidePrompt);

        var unwritten = SystemPromptBuilder.Build(settings, agent: null, project, allSkills: [], activeSkills: [], memories: [],
            brief: new ContextBrief { ProjectId = project.Id }, activeChats: []);
        Assert.DoesNotContain("Project Brief", unwritten);
        Assert.DoesNotContain("Active Since the Brief", unwritten);
    }

    [Fact]
    public void Build_GivesMemoriesInFullUpToTheBudgetAndTrustsTheCurator()
    {
        var memories = new List<Memory>
        {
            new() { Key = "Preferred IDE", Content = "Adir prefers VS Code as his code editor.", Category = "Preferences" },
            new()
            {
                Key = "Launch checklist", Content = new string('x', SystemPromptBuilder.MemoryTextBudget), Category = "Work",
                Source = MemorySources.Curator, UpdatedAt = DateTimeOffset.Now.AddDays(-1),
            },
            new()
            {
                Key = "Current Blast branch activity", Content = "Blast is currently on branch version/1.1.0.0 for the 1.1 release.",
                Category = "Work", Source = MemorySources.Curator,
            },
        };

        var prompt = SystemPromptBuilder.Build(new UserSettings { Language = "en", UserName = "Adir" },
            agent: null, project: null, allSkills: [], activeSkills: [], memories);

        Assert.Contains("- Preferred IDE: Adir prefers VS Code as his code editor.", prompt);
        Assert.Contains("- Launch checklist\n", prompt);
        Assert.Contains("- Current Blast branch activity: Blast is currently on branch", prompt);
    }

    private static string BuildForPlatform(SystemPromptBuilder.PromptPlatform platform)
        => SystemPromptBuilder.Build(
            new UserSettings { Language = "en", UserName = "Adir" },
            agent: null,
            project: null,
            allSkills: [],
            activeSkills: [],
            memories: [],
            platform);

    [Fact]
    public void Build_Windows_AdvertisesWindowsOnlyCapabilities()
    {
        var prompt = BuildForPlatform(SystemPromptBuilder.PromptPlatform.Windows);

        // The embedded browser + desktop UI automation sections are present on Windows.
        Assert.Contains("## Browser Automation", prompt);
        Assert.Contains("## Window Automation (UI Automation)", prompt);
        Assert.Contains("lumi_browser_open", prompt);
        Assert.Contains("lumi_browser_tabs", prompt);
        Assert.Contains("lumi_browser_screenshot", prompt);
        Assert.Contains("ui_inspect", prompt);
        Assert.Contains("ui_do(title, steps, observe?, allowForeground?)", prompt);
        Assert.Contains("Background-first", prompt);
        Assert.Contains("ui_screenshot", prompt);
        Assert.Contains("ui_click_at", prompt);
        Assert.Contains("without activating the window", prompt);
        Assert.Contains("Minimized target windows are restored without activation", prompt);
        Assert.Contains("call `ui_inspect` with that app's title immediately", prompt);
        Assert.Contains("`expand`/`collapse`", prompt);
        Assert.Contains("`click` with `value` `double` or `right`", prompt);
        Assert.Contains("reaches rows a virtualized list has not created yet", prompt);
        Assert.Contains("session is disconnected or locked", prompt);
        Assert.Contains("do not scroll them into view first", prompt);
        Assert.Contains("An enabled game-specific Play button", prompt);
        Assert.Contains("stops at the first failure", prompt);
        Assert.Contains("Do not run desktop action calls in parallel", prompt);
        Assert.Contains("Do not guess unknown control names or IDs", prompt);
        Assert.Contains("relevant visible controls at every depth", prompt);
        Assert.Contains("A changed selection highlight is not proof of navigation", prompt);
        Assert.Contains("avoid todo/checkpoint/artifact bookkeeping", prompt);

        // PowerShell / COM / winget / WMI techniques are Windows-only.
        Assert.Contains("via PowerShell or Python", prompt);
        Assert.Contains("automate Office apps via COM", prompt);
        Assert.Contains("New-Object -ComObject", prompt);
        Assert.Contains("winget list", prompt);
        Assert.Contains("Get-CimInstance Win32_OperatingSystem", prompt);

        // The async-tool guidance uses the Windows shell-tool names.
        Assert.Contains("call `read_powershell`", prompt);
    }

    [Theory]
    [InlineData("Windows")]
    [InlineData("MacOS")]
    [InlineData("Linux")]
    public void Build_ExplainsVisualInspectionStableTabsAndSafeBatchingOnEveryPlatform(string platformName)
    {
        var platform = System.Enum.Parse<SystemPromptBuilder.PromptPlatform>(platformName);
        var prompt = BuildForPlatform(platform);
        if (platform == SystemPromptBuilder.PromptPlatform.MacOS
            && OperatingSystem.IsMacOS() && !NativeBrowserLogic.IsEmbeddedBrowserAvailable)
        {
            Assert.DoesNotContain("## Browser Automation", prompt);
            Assert.Contains("macOS 14 or later", prompt);
            return;
        }

        Assert.Contains("visual layout, canvas content, charts, or icons", prompt);
        Assert.Contains("capture does not switch tabs or show the browser", prompt);
        Assert.Contains("stable tab IDs", prompt);
        Assert.Contains("After switching tabs, use look/find", prompt);
        Assert.Contains("Batch only when later steps do not require inspecting intermediate results", prompt);
        Assert.Contains("Stops at the first failure; a partial fill blocks subsequent steps", prompt);
        Assert.Contains("completed actions are not rolled back", prompt);
        Assert.Contains("their own visible, enabled target", prompt);
        Assert.Contains("not global page settling", prompt);
        if (platform == SystemPromptBuilder.PromptPlatform.Windows)
        {
            Assert.Contains("diagnostics=true", prompt);
            Assert.Contains("returned Promises are supported", prompt);
            Assert.Contains("Hidden pages can pause `requestAnimationFrame`", prompt);
        }
        else
        {
            Assert.DoesNotContain("diagnostics=true", prompt);
            Assert.Contains("`await` and returned Promises are not supported", prompt);
            Assert.DoesNotContain("lumi_browser_js(script, timeoutMs?)", prompt);
        }
        Assert.Contains("Never repeat a completed click or submit", prompt);
        Assert.Contains("legacy button openers and class-based options", prompt);
        Assert.Contains("Coordinated fields are validated after all requested writes", prompt);
        Assert.Contains("visible page-level errors", prompt);
        Assert.DoesNotContain("Always use `steps` when you need 2+", prompt);
    }

    [Theory]
    [InlineData("Windows", true)]
    [InlineData("MacOS", false)]
    [InlineData("Linux", false)]
    public void Build_OnlyAdvertisesBrowserScriptJobsOnWindows(string platformName, bool advertised)
    {
        var prompt = BuildForPlatform(Enum.Parse<SystemPromptBuilder.PromptPlatform>(platformName));
        Assert.Equal(advertised, prompt.Contains("`browser_script`", StringComparison.Ordinal));
        Assert.Equal(advertised, prompt.Contains("`browserReadySelector`", StringComparison.Ordinal));
    }

    [Fact]
    public void WindowsAutomationSections_MatchCurrentMainBaseline()
    {
        var prompt = BuildForPlatform(SystemPromptBuilder.PromptPlatform.Windows).ReplaceLineEndings("\n");
        var start = prompt.IndexOf("## Browser Automation", StringComparison.Ordinal);
        var end = prompt.IndexOf("## Visualizations", start, StringComparison.Ordinal);
        var automation = prompt[start..end];
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(automation)));

        // Locks both full automation sections, including download/upload wording and whitespace.
        Assert.Equal("638FD10F71EAD8091AF54D38A91F73ED5223C3699EF34C96040C9D6D4AA60057", digest);
    }

    [Fact]
    public void WindowsCapabilitiesSection_MatchesBaselineWhitespace()
    {
        // Locks the intentionally ragged leading whitespace alongside the connector-first wording.
        var prompt = BuildForPlatform(SystemPromptBuilder.PromptPlatform.Windows).ReplaceLineEndings("\n");
        const string expected =
            "  ## What You Can Do\n" +
            "   - **Run any command** via PowerShell or Python — you have a shell with full access\n" +
            " - **Read and write files** anywhere on the filesystem\n" +
            " - **Search the web** and fetch webpages\n" +
            " - **Automate the browser** (navigate, click, type, screenshot)\n" +
            "- **Automate any desktop window** via UI Automation — click buttons, type text, read values in any app\n" +
            "- **Query app databases** — most apps store data locally in SQLite, JSON, or XML files\n" +
            " - **Automate Office** — Word, Excel, PowerPoint via COM objects in PowerShell (for email/calendar, see **Email** under Quick Reference)\n" +
            " - **Manage the system** — processes, disk space, installed apps, network, clipboard, and more\n";
        Assert.Contains(expected, prompt);
    }

    [Fact]
    public void Build_Linux_DoesNotLeakWindowsOnlyCapabilities()
        => AssertNoWindowsOnlyLeakage(SystemPromptBuilder.PromptPlatform.Linux);

    [Fact]
    public void Build_MacOS_DoesNotLeakWindowsOnlyCapabilities()
        => AssertNoWindowsOnlyLeakage(SystemPromptBuilder.PromptPlatform.MacOS);

    private static void AssertNoWindowsOnlyLeakage(SystemPromptBuilder.PromptPlatform platform)
    {
        var prompt = BuildForPlatform(platform);

        // Browser tools are registered everywhere; desktop UI automation is still Windows-only.
        var browserAvailable = platform != SystemPromptBuilder.PromptPlatform.MacOS
            || !OperatingSystem.IsMacOS() || NativeBrowserLogic.IsEmbeddedBrowserAvailable;
        Assert.Equal(browserAvailable, prompt.Contains("## Browser Automation", StringComparison.Ordinal));
        Assert.Equal(browserAvailable, prompt.Contains("lumi_browser_open", StringComparison.Ordinal));
        Assert.Equal(browserAvailable, prompt.Contains("lumi_browser_tabs", StringComparison.Ordinal));
        Assert.Equal(browserAvailable, prompt.Contains("lumi_browser_screenshot", StringComparison.Ordinal));
        Assert.DoesNotContain("there is no embedded browser", prompt);
        Assert.DoesNotContain("## Window Automation", prompt);
        Assert.DoesNotContain("ui_inspect", prompt);
        Assert.DoesNotContain("ui_list_windows", prompt);
        Assert.DoesNotContain("ui_do", prompt);
        Assert.DoesNotContain("ui_screenshot", prompt);
        Assert.DoesNotContain("ui_click_at", prompt);

        // Windows-only shell/automation techniques must NOT leak.
        Assert.DoesNotContain("via PowerShell or Python", prompt);
        Assert.DoesNotContain("automate Office apps via COM", prompt);
        Assert.DoesNotContain("New-Object -ComObject", prompt);
        Assert.DoesNotContain("winget", prompt);
        Assert.DoesNotContain("Get-CimInstance", prompt);
        Assert.DoesNotContain("HKLM:", prompt);
        Assert.DoesNotContain("HKCU:", prompt);
        Assert.DoesNotContain("WebView2", prompt);
        Assert.DoesNotContain(@"C:\\Users\\", prompt);
        Assert.DoesNotContain("read_powershell", prompt);

        // Cross-platform guidance IS present.
        Assert.Contains("the shell (bash/zsh)", prompt);
        Assert.Contains("python-docx", prompt);
        Assert.Contains("async shell command", prompt);
    }

    [Theory]
    [InlineData("MacOS", "/Users/me/Pictures/photo.png")]
    [InlineData("Linux", "/home/me/Pictures/photo.png")]
    public void Build_NativeBrowser_UsesNativePathsAndExplainsPopupLimitations(string platformName, string uploadPath)
    {
        var prompt = BuildForPlatform(System.Enum.Parse<SystemPromptBuilder.PromptPlatform>(platformName));
        if (platformName == "MacOS" && OperatingSystem.IsMacOS() && !NativeBrowserLogic.IsEmbeddedBrowserAvailable)
        {
            Assert.DoesNotContain("lumi_browser_", prompt);
            Assert.Contains("system browser", prompt);
            return;
        }

        Assert.Contains($"lumi_browser_do(\"upload\", null, \"{uploadPath}\")", prompt);
        Assert.Contains("webmail in Lumi's built-in browser", prompt);
        Assert.Contains("cannot preserve an opener relationship", prompt);
        Assert.Contains("`window.opener`", prompt);
        Assert.Contains("OAuth flows", prompt);
        Assert.Contains("report this limitation", prompt);
    }

    [Theory]
    [InlineData("Linux", true)]
    [InlineData("MacOS", false)]
    [InlineData("Windows", false)]
    public void Build_OnlyLinuxKeepsAuthenticatedFlowsInTheSameTab(string platformName, bool hasIndependentTabSessions)
    {
        var prompt = BuildForPlatform(System.Enum.Parse<SystemPromptBuilder.PromptPlatform>(platformName));

        Assert.Equal(hasIndependentTabSessions, prompt.Contains("**Linux tab sessions:**", StringComparison.Ordinal));
        Assert.Equal(hasIndependentTabSessions, prompt.Contains("In-memory session cookies are independent per tab", StringComparison.Ordinal));
        Assert.Equal(hasIndependentTabSessions, prompt.Contains("even with the same profile directory", StringComparison.Ordinal));
        Assert.Equal(hasIndependentTabSessions, prompt.Contains("flows in the SAME TAB", StringComparison.Ordinal));
        Assert.Equal(hasIndependentTabSessions, prompt.Contains("use `lumi_browser_open` to navigate within it", StringComparison.Ordinal));
        Assert.Equal(hasIndependentTabSessions, prompt.Contains("New tabs and popups may need an independent login", StringComparison.Ordinal));
        Assert.Equal(hasIndependentTabSessions, prompt.Contains("Do not assume session cookies or sign-in transfer between tabs", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("MacOS", "/Users/me/Downloads/export.csv")]
    [InlineData("Linux", "/home/me/Downloads/export.csv")]
    public void Build_NativePlatformsUseDirectDownloadsInsteadOfAdvertisingBrowserDownloadAction(string platformName, string downloadPath)
    {
        var prompt = BuildForPlatform(System.Enum.Parse<SystemPromptBuilder.PromptPlatform>(platformName));
        if (platformName == "MacOS" && OperatingSystem.IsMacOS() && !NativeBrowserLogic.IsEmbeddedBrowserAvailable)
        {
            Assert.DoesNotContain("lumi_browser_", prompt);
            Assert.Contains("macOS 14 or later", prompt);
            return;
        }

        Assert.Contains("Embedded browser downloads are unsupported on Linux and macOS", prompt);
        Assert.Contains("curl --fail --location --output", prompt);
        Assert.Contains(downloadPath, prompt);
        Assert.Contains("verified direct URL", prompt);
        Assert.Contains("do not inherit browser login cookies", prompt);
        Assert.DoesNotContain("- `download`: target = file pattern", prompt);
        Assert.DoesNotContain("lumi_browser_do(\"download\"", prompt);
    }

    [Fact]
    public void Build_WindowsBrowserDownloadsKeepTheirExistingGuidance()
    {
        var prompt = BuildForPlatform(SystemPromptBuilder.PromptPlatform.Windows);

        Assert.Contains("- `download`: target = file pattern (e.g. \"*.csv\"). Reports download status.", prompt);
        Assert.DoesNotContain("Embedded browser downloads are unsupported", prompt);
    }

    [Fact]
    public void Build_Linux_UsesLinuxNativeTechniques()
    {
        var prompt = BuildForPlatform(SystemPromptBuilder.PromptPlatform.Linux);

        Assert.Contains("xdg-open", prompt);
        Assert.Contains("/etc/os-release", prompt);
        Assert.DoesNotContain("pbcopy", prompt);
    }

    [Fact]
    public void Build_MacOS_UsesMacNativeTechniques()
    {
        var prompt = BuildForPlatform(SystemPromptBuilder.PromptPlatform.MacOS);

        Assert.Contains("open <url-or-path>", prompt);
        Assert.Contains("pbcopy", prompt);
        Assert.Contains("sw_vers", prompt);
        Assert.DoesNotContain("xdg-open", prompt);
        Assert.Contains("macOS 14 or later", prompt);
        Assert.Contains("persistent profile isolated", prompt);
        Assert.Contains("system browser instead", prompt);
    }

    [Fact]
    public void Build_ActualHostBrowserGuidanceMatchesSharedAvailability()
    {
        var prompt = SystemPromptBuilder.Build(
            new UserSettings { Language = "en" },
            agent: null, project: null, allSkills: [], activeSkills: [], memories: []);

        var available = NativeBrowserLogic.IsEmbeddedBrowserAvailable;
        Assert.Equal(available, prompt.Contains("## Browser Automation", StringComparison.Ordinal));
        Assert.Equal(available, prompt.Contains("lumi_browser_open", StringComparison.Ordinal));
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            Assert.True(available);
        if (!available)
        {
            Assert.DoesNotContain("lumi_browser_", prompt);
            Assert.DoesNotContain("**Automate the browser**", prompt);
            Assert.Contains("macOS 14 or later", prompt);
            Assert.Contains("`open <url-or-path>`", prompt);
        }
    }

    [Fact]
    public void Build_RestrictedAgentWithNoTools_PrunesDisabledLumiToolSectionsAndBackgroundJobs()
    {
        var agent = new LumiAgent
        {
            Name = "Minimal Agent",
            HasExplicitToolSelection = true,
            ToolNames = []
        };
        var prompt = SystemPromptBuilder.Build(
            new UserSettings { Language = "en", UserName = "Adir" },
            agent,
            project: null,
            allSkills: [],
            activeSkills: [],
            memories: [new Memory { Key = "Preference", Content = "Likes concise answers.", Category = "Preferences" }],
            SystemPromptBuilder.PromptPlatform.Windows,
            backgroundJobs: [new BackgroundJob { Name = "Daily digest", IsEnabled = true }]);

        Assert.DoesNotContain("## Browser Automation", prompt);
        Assert.DoesNotContain("lumi_browser_open", prompt);
        Assert.DoesNotContain("**Automate the browser**", prompt);
        Assert.DoesNotContain("and browser automation.", prompt);
        Assert.DoesNotContain("built-in browser", prompt);
        Assert.DoesNotContain("## Window Automation (UI Automation)", prompt);
        Assert.DoesNotContain("**Automate any desktop window**", prompt);
        Assert.DoesNotContain("lumi_fetch", prompt);
        Assert.DoesNotContain("and fetch webpages", prompt);
        Assert.DoesNotContain("## File Deliverables", prompt);
        Assert.DoesNotContain("## Interactive Questions", prompt);
        Assert.DoesNotContain("ask_question", prompt);
        Assert.DoesNotContain("ask_input", prompt);
        Assert.DoesNotContain("## Keeping the Current Chat Aligned", prompt);
        Assert.DoesNotContain("## Managing Lumi Itself", prompt);
        Assert.DoesNotContain("## Searching Past Chats", prompt);
        Assert.DoesNotContain("## Orchestrating Chats (Lumi as a manager)", prompt);
        Assert.DoesNotContain("## Background Jobs", prompt);
        Assert.DoesNotContain("--- Background Jobs ---", prompt);
        Assert.DoesNotContain("Daily digest", prompt);
        Assert.DoesNotContain("recall_memory", prompt);
        Assert.DoesNotContain("manage_memories", prompt);
        Assert.DoesNotContain("**Tools available in this chat:**", prompt);

        // Memories are saved in the background, and Copilot's own skills load, whatever the agent's tools.
        Assert.Contains("background sync will handle persistence.", prompt);
        Assert.Contains("explicitly tell the user that automatic memory saving is off", prompt);
        Assert.Contains("## Skill reuse", prompt);

        // Built-in search, declarative blocks, agent header, and injected memory facts stay intact.
        Assert.Contains("## Web Search & Research", prompt);
        Assert.Contains("`web_search`", prompt);
        Assert.Contains("## Visualizations", prompt);
        Assert.Contains("## Link Deliverables", prompt);
        Assert.Contains("--- Active Agent: Minimal Agent ---", prompt);
        Assert.Contains("--- Your Memories About Adir ---", prompt);
        Assert.Contains("Likes concise answers.", prompt);
        Assert.Contains("## Subagent Model Selection", prompt);
        Assert.Contains("--- Response Presentation Check ---", prompt);
    }

    [Fact]
    public void Build_CompanionWithRestrictedAgent_PrunesRichPresentationAndDisabledToolsCleanly()
    {
        var agent = new LumiAgent
        {
            Name = "Minimal Companion",
            HasExplicitToolSelection = true,
            ToolNames = []
        };
        var prompt = SystemPromptBuilder.Build(
            new UserSettings { Language = "en", UserName = "Adir" },
            agent,
            project: null,
            allSkills: [],
            activeSkills: [],
            memories: [],
            SystemPromptBuilder.PromptPlatform.MacOS,
            isCompanion: true);

        Assert.Contains("## Web Search & Research", prompt);
        Assert.Contains("`web_search`", prompt);
        Assert.DoesNotContain("lumi_fetch", prompt);
        Assert.DoesNotContain("`explorer`", prompt);
        Assert.DoesNotContain("lumi_browser_open", prompt);
        Assert.DoesNotContain("unavailable on this Mac", prompt);
        Assert.DoesNotContain("## Interactive responses", prompt);
        Assert.DoesNotContain("## File Deliverables", prompt);
        Assert.DoesNotContain("## Interactive Questions", prompt);
        Assert.DoesNotContain("--- Response Presentation Check ---", prompt);
    }

    [Fact]
    public void Build_RestrictedAgentWithSelectedTools_KeepsOnlyEnabledSectionsAndSupportsLegacyAliases()
    {
        var agent = new LumiAgent
        {
            Name = "Focused Coder",
            HasExplicitToolSelection = true,
            ToolNames = ["browser", "fetch_skill", "lumi_fetch", "manage_current_chat", "recall_memory"]
        };
        var prompt = SystemPromptBuilder.Build(
            new UserSettings { Language = "en", UserName = "Adir" },
            agent,
            project: null,
            allSkills: [],
            activeSkills: [],
            memories: [],
            SystemPromptBuilder.PromptPlatform.Windows,
            backgroundJobs: [new BackgroundJob { Name = "Morning check", IsEnabled = true }]);

        Assert.Contains("## Web Search & Research", prompt);
        Assert.Contains("`lumi_fetch`", prompt);
        Assert.Contains("## Browser Automation", prompt);
        Assert.Contains("## Keeping the Current Chat Aligned", prompt);
        Assert.Contains("## Skill reuse", prompt);
        Assert.Contains("## Memory", prompt);

        Assert.DoesNotContain("## Window Automation (UI Automation)", prompt);
        Assert.DoesNotContain("## File Deliverables", prompt);
        Assert.DoesNotContain("## Interactive Questions", prompt);
        Assert.DoesNotContain("## Managing Lumi Itself", prompt);
        Assert.DoesNotContain("## Searching Past Chats", prompt);
        Assert.DoesNotContain("## Orchestrating Chats (Lumi as a manager)", prompt);
        Assert.DoesNotContain("## Background Jobs", prompt);
        Assert.DoesNotContain("--- Background Jobs ---", prompt);
    }

    [Fact]
    public void Build_RestrictedAgentWithWindowAutomationOnly_KeepsWindowAutomationWithoutBrowser()
    {
        var agent = new LumiAgent
        {
            Name = "Desktop Helper",
            HasExplicitToolSelection = true,
            ToolNames = ["ui_inspect"]
        };
        var prompt = SystemPromptBuilder.Build(
            new UserSettings { Language = "en" },
            agent,
            project: null,
            allSkills: [],
            activeSkills: [],
            memories: [],
            SystemPromptBuilder.PromptPlatform.Windows);

        Assert.DoesNotContain("## Browser Automation", prompt);
        Assert.Contains("## Window Automation (UI Automation)", prompt);
        Assert.Contains("## Visualizations", prompt);
    }

    [Fact]
    public void Build_RestrictedAgentWithAskInputOnly_KeepsAskInputAndPrunesAskQuestionGuidance()
    {
        var agent = new LumiAgent
        {
            Name = "Forms Only",
            HasExplicitToolSelection = true,
            ToolNames = ["ask_input"]
        };
        var prompt = SystemPromptBuilder.Build(
            new UserSettings { Language = "en" },
            agent,
            project: null,
            allSkills: [],
            activeSkills: [],
            memories: [],
            SystemPromptBuilder.PromptPlatform.Windows);

        Assert.Contains("ask_input(kind, definition)", prompt);
        Assert.Contains("If `ask_input` is", prompt);
        Assert.Contains("Use `ask_input` for a blocking form or shortlist selection.", prompt);
        Assert.DoesNotContain("ask_question", prompt);

        // Blocking forms and shortlists need the same care as questions.
        Assert.Contains("## Interactive Questions", prompt);
        Assert.Contains("only ask when the choice genuinely affects the outcome", prompt);
        Assert.Contains("Before asking the user to decide, briefly explain in a visible chat message", prompt);
        Assert.Contains("answer their question first in a visible chat message", prompt);
        Assert.Contains("A clarification isn't confirmation. Ask again with `ask_input` only if a decision is still needed.", prompt);
        Assert.DoesNotContain("`allowFreeText`", prompt);
    }

    [Fact]
    public void Build_RestrictedAgentWithAskQuestionOnly_KeepsAskQuestionAndPrunesAskInputGuidance()
    {
        var agent = new LumiAgent
        {
            Name = "Questions Only",
            HasExplicitToolSelection = true,
            ToolNames = ["ask_question"]
        };
        var prompt = SystemPromptBuilder.Build(
            new UserSettings { Language = "en" },
            agent,
            project: null,
            allSkills: [],
            activeSkills: [],
            memories: [],
            SystemPromptBuilder.PromptPlatform.Windows);

        Assert.Contains("## Interactive Questions", prompt);
        Assert.Contains("Keep `ask_question` for one simple choice.", prompt);
        Assert.Contains("Keep `ask_question` for one simple blocking choice.", prompt);
        Assert.Contains("Before asking the user to decide, briefly explain in a visible chat message", prompt);
        Assert.Contains("Ask again with `ask_question` only if a decision is still needed.", prompt);
        Assert.DoesNotContain("ask_input", prompt);
    }

    [Fact]
    public void Build_RestrictedAgentWithManageChatsOnly_PreservesChatLinkGuidanceWithoutHistoryTools()
    {
        var manageChatsOnly = new LumiAgent
        {
            Name = "Chat Manager",
            HasExplicitToolSelection = true,
            ToolNames = ["manage_chats"]
        };
        var prompt = SystemPromptBuilder.Build(
            new UserSettings { Language = "en" },
            manageChatsOnly,
            project: null,
            allSkills: [],
            activeSkills: [],
            memories: [],
            SystemPromptBuilder.PromptPlatform.Windows);

        Assert.Contains("## Orchestrating Chats (Lumi as a manager)", prompt);
        Assert.Contains("[Trip planning](lumi://chat/<chat id>)", prompt);
        Assert.Contains("use only ids that `manage_chats` returned", prompt);
        Assert.DoesNotContain("## Searching Past Chats", prompt);
        Assert.DoesNotContain("search_chats", prompt);
        Assert.DoesNotContain("read_chat", prompt);
        Assert.DoesNotContain("/message/<message id>", prompt);

        var manageChatsWithJobs = new LumiAgent
        {
            Name = "Chat And Job Manager",
            HasExplicitToolSelection = true,
            ToolNames = ["manage_chats", "manage_jobs"]
        };
        var promptWithFollowingSection = SystemPromptBuilder.Build(
            new UserSettings { Language = "en" },
            manageChatsWithJobs,
            project: null,
            allSkills: [],
            activeSkills: [],
            memories: [],
            SystemPromptBuilder.PromptPlatform.Windows);

        Assert.Contains("[Trip planning](lumi://chat/<chat id>)", promptWithFollowingSection);
        Assert.Contains("## Background Jobs", promptWithFollowingSection);
        Assert.True(
            promptWithFollowingSection.IndexOf("[Trip planning](lumi://chat/<chat id>)", StringComparison.Ordinal)
            < promptWithFollowingSection.IndexOf("## Background Jobs", StringComparison.Ordinal));
        Assert.DoesNotContain("## Searching Past Chats", promptWithFollowingSection);
        Assert.DoesNotContain("search_chats", promptWithFollowingSection);
        Assert.DoesNotContain("read_chat", promptWithFollowingSection);
        Assert.DoesNotContain("/message/<message id>", promptWithFollowingSection);
    }

    [Fact]
    public void BuildBackgroundJobsContext_NonAuthoritativeExcludesPausedJobsEvenAfterPreviousRuns()
    {
        var jobs = new List<BackgroundJob>
        {
            new() { Name = "Active monitor", IsEnabled = true },
            new()
            {
                Name = "Finished one-shot",
                IsEnabled = false,
                LastRunAt = DateTimeOffset.UtcNow.AddDays(-2),
                LastRunStatus = BackgroundJobRunStatuses.Completed
            },
            new() { Name = "Never-run paused", IsEnabled = false }
        };

        var nonAuthoritative = SystemPromptBuilder.BuildBackgroundJobsContext(jobs);
        Assert.Contains("Active monitor", nonAuthoritative);
        Assert.DoesNotContain("Finished one-shot", nonAuthoritative);
        Assert.DoesNotContain("Never-run paused", nonAuthoritative);

        var onlyPaused = SystemPromptBuilder.BuildBackgroundJobsContext([jobs[1], jobs[2]]);
        Assert.Equal(string.Empty, onlyPaused);

        var authoritative = SystemPromptBuilder.BuildBackgroundJobsContext(jobs, authoritative: true);
        Assert.Contains("Active monitor", authoritative);
        Assert.Contains("Finished one-shot", authoritative);
        Assert.Contains("Never-run paused", authoritative);
    }
}
