#if DEBUG
using Avalonia.Platform;
using Avalonia.Threading;
using Lumi.Mobile.ViewModels;
using Lumi.Remote.Protocol;

namespace Lumi.Mobile;

/// <summary>
/// DEBUG only: the design preview the form-factor simulator and an Android Debug build open, so the
/// phone's design is judged on every renderer against the same realistic content.
/// </summary>
public static class DesignPreview
{
    // The simulator has no paired PC. Its small fixture has no sub-chats and fits in one page.
    internal static RemoteChatPage Page(IReadOnlyList<RemoteChatGroup> groups, string? query, Guid? project, RemoteChatFilter filter)
    {
        var page = LocalChatPages.Page(new RemoteChatPage { Groups = [.. groups] }, query, project, filter);
        if (project is null && string.IsNullOrWhiteSpace(query) && !filter.HasFilters)
        {
            var inbox = groups.SelectMany(group => group.Chats)
                .Where(chat => chat.IsAwaitingInput || chat.HasUnreadMessages)
                .OrderByDescending(chat => chat.IsAwaitingInput).ThenByDescending(chat => chat.UpdatedAt)
                .Select(chat => new RemoteLaunchpadChat
                {
                    ChatId = chat.Id, Title = chat.Title, IsWaiting = chat.IsAwaitingInput,
                    StateLabel = Localization.ChatSessionStrings.Get(chat.IsAwaitingInput ? "FilterNeedsYou" : "FilterUnread"),
                    Meta = chat.IsAwaitingInput ? "Which build should I check?" : chat.ProjectName ?? chat.Preview ?? "",
                    TimeLabel = chat.UpdatedAt.ToLocalTime().ToString("t")
                }).ToList();
            page.Inbox = new(inbox.Count(entry => entry.IsWaiting), inbox.Count, inbox)
            {
                RunningCount = groups.Sum(group => group.Chats.Count(c => (c.IsRunning || c.IsSessionActive) && !c.IsPaused)),
                PausedCount = groups.Sum(group => group.Chats.Count(c => c.IsPaused))
            };
        }
        return page;
    }

    /// <summary>
    /// Opens one of the design chat's files in its preview pane, as a tap on its chip does, so each
    /// kind of file can be judged at every size (simulator <c>--open-file</c>, Android <c>lumi.open_file</c>).
    /// </summary>
    public static void OpenFile(MobileShellViewModel shell, string fileName)
    {
        shell.IsDrawerOpen = false;
        foreach (var item in shell.Chat.Turns.SelectMany(turn => turn.Items))
        {
            var files = item switch
            {
                UserTurnItemViewModel user => user.Attachments,
                AssistantItemViewModel answer => answer.Files,
                FileItemViewModel attachmentRow => attachmentRow.Files,
                _ => null
            };
            if (files?.FirstOrDefault(file => file.FileName == fileName) is { } selected)
            {
                shell.Chat.OpenAttachmentPreview(selected.File, files.Select(static file => file.File));
                return;
            }
        }

        shell.Chat.OpenFilePreviewCommand.Execute(new RemoteAttachment
        {
            FileName = fileName,
            Extension = Path.GetExtension(fileName),
            MessageId = Guid.NewGuid()
        });
    }

    /// <summary>
    /// A paired, populated app on local fixture data: chats across projects in every state, a
    /// conversation, and each place's items. Nothing touches a PC; commands simply go nowhere.
    /// </summary>
    public static void Apply(MobileShellViewModel shell)
    {
        shell.IsPaired = shell.IsConnected = shell.IsHostReady = true;
        shell.HostName = "Preview PC";
        shell.UserName = "Adir";

        RemoteProject Project(string name, bool coding = false) =>
            new() { Id = Guid.NewGuid(), Name = name, IsCodingProject = coding, Instructions = $"Work on {name}." };
        var lumi = Project("Lumi", coding: true);
        var fluent = Project("Fluent Search", coding: true);
        var travel = Project("Travel");
        var home = Project("Home");
        var projects = new List<RemoteProject> { lumi, fluent, travel, home };
        foreach (var project in projects)
            shell.Projects.Add(new ProjectPickViewModel { Id = project.Id, Name = project.Name });

        var codingLumi = new RemoteLumi { Id = Guid.NewGuid(), Name = "Coding Lumi", Description = "Writes, reviews, debugs and tests software", IconGlyph = "⚡", IsBuiltIn = true, SkillCount = 3, ToolCount = 16 };
        var dailyPlanner = new RemoteLumi { Id = Guid.NewGuid(), Name = "Daily Planner", Description = "Plans your day and keeps you on track", IconGlyph = "📋", IsBuiltIn = true };
        var releaseManager = new RemoteLumi { Id = Guid.NewGuid(), Name = "Release manager", Description = "Ships Lumi builds and checks the store listing", IconGlyph = "🚀", SkillCount = 2, ToolCount = 6 };
        var creativeWriter = new RemoteLumi { Id = Guid.NewGuid(), Name = "Creative Writer", Description = "Writing, storytelling and creative content", IconGlyph = "✍", IsBuiltIn = true };
        var library = new RemoteLibrary
        {
            Sources = [new("gmail", "Gmail", "mail.google.com", Accounts: 1, NeedsSignIn: false)],
            Projects = projects,
            // As a real PC sends them: Lumi's own agents and skills are built in, and connectors
            // and jobs can't be edited from the phone, so every kind of row is represented.
            Lumis = [releaseManager, codingLumi, dailyPlanner, creativeWriter],
            Skills =
            [
                new() { Id = Guid.NewGuid(), Name = "Fold layout check", Description = "Screenshots every Fold posture in the simulator", IconGlyph = "📱" },
                new() { Id = Guid.NewGuid(), Name = "Document Creator", Description = "Word, Excel and PowerPoint from a description", IconGlyph = "📄", IsBuiltIn = true },
                new() { Id = Guid.NewGuid(), Name = "Web Researcher", Description = "Searches the web and summarizes", IconGlyph = "🔎", IsBuiltIn = true },
                new() { Id = Guid.NewGuid(), Name = "Debug Expert", Description = "Isolate, reproduce, diagnose and fix", IconGlyph = "🐞", IsBuiltIn = true }
            ],
            McpServers =
            [
                new() { Id = Guid.NewGuid(), Name = "Avalonia MCP", Description = "Inspect a running Avalonia app", ServerType = "local", IsEnabled = true, ToolCount = 19 },
                new() { Id = Guid.NewGuid(), Name = "DotSight", Description = "C# solution intelligence", ServerType = "local", IsEnabled = true, ToolCount = 14 },
                new() { Id = Guid.NewGuid(), Name = "lumi-mcp", Description = "Drive a Debug Lumi", ServerType = "local", IsEnabled = true, ToolCount = 15 },
                new() { Id = Guid.NewGuid(), Name = "GitHub", Description = "Issues, pull requests and code", ServerType = "remote", IsEnabled = false, ToolCount = 24 }
            ],
            Jobs =
            [
                new() { Id = Guid.NewGuid(), Name = "Fluent Search feedback watcher", Description = "New feedback for Fluent Search", ScheduleSummary = "Every day at 09:15", LastRunStatus = "Completed", IsEnabled = true, TriggerType = "time", ChatId = Guid.NewGuid() },
                new() { Id = Guid.NewGuid(), Name = "Daily Lumi manager status report", Description = "PRs, releases and crashes", ScheduleSummary = "Every day at 10:15", LastRunStatus = "Completed", IsEnabled = true, TriggerType = "time", ChatId = Guid.NewGuid() },
                new() { Id = Guid.NewGuid(), Name = "Weekly AI agent UX research", Description = "Trends for Lumi's design", ScheduleSummary = "Mondays at 08:30", LastRunStatus = "Completed", IsEnabled = true, TriggerType = "time", ChatId = Guid.NewGuid() },
                new() { Id = Guid.NewGuid(), Name = "Avalonia text-fix PR owner", Description = "Wakes when the PR changes", ScheduleSummary = "Runs once", LastRunStatus = "Completed", IsEnabled = false, TriggerType = "script", ChatId = Guid.NewGuid() }
            ],
            Memories =
            [
                new() { Id = Guid.NewGuid(), Key = "Preferred theme", Content = "Dark, calm graphite", Category = "Preferences", UpdatedAt = DateTimeOffset.Now },
                new() { Id = Guid.NewGuid(), Key = "Phone", Content = "Galaxy Z Fold 7", Category = "Personal", UpdatedAt = DateTimeOffset.Now },
                new() { Id = Guid.NewGuid(), Key = "Favorite language", Content = "C#", Category = "Preferences", UpdatedAt = DateTimeOffset.Now }
            ]
        };
        var now = DateTimeOffset.Now;
        var review = new RemoteChatTag(Guid.NewGuid(), "Review", "#A78BFA");
        var bug = new RemoteChatTag(Guid.NewGuid(), "Bug", "#FB7185");
        var idea = new RemoteChatTag(Guid.NewGuid(), "Idea", "#35C2A8");
        RemoteChat Chat(string title, RemoteProject? project, string? preview, TimeSpan age,
            bool running = false, bool unread = false, bool pinned = false,
            RemoteChatTag? tag = null, bool waiting = false) => new()
        {
            Id = Guid.NewGuid(), Title = title, ProjectId = project?.Id, ProjectName = project?.Name,
            Tag = tag, IsAwaitingInput = waiting,
            Preview = preview, UpdatedAt = now - age, IsRunning = running, IsSessionActive = running,
            HasUnreadMessages = unread, IsPinned = pinned, MessageCount = 12, LastModelUsed = "gpt-6.1-sol"
        };
        var open = Chat("Fix keyboard gap on resume", lumi, "Fixed — clears cached insets", TimeSpan.FromMinutes(24), tag: bug);
        var job = new RemoteJob
        {
            Id = Guid.NewGuid(), ChatId = open.Id, Name = "Watch the mobile CI run", Description = "Tells you when the Android build is green",
            ScheduleSummary = "Next run 14:30 · Every 30 minutes", IsEnabled = true, TriggerType = "time"
        };
        library.Jobs.Add(job);
        shell.Library.Apply(library);
        // The composer's pickers offer what the PC has, as a real snapshot's library gives them.
        shell.Chat.ApplyLibraryCatalogs(library, reconcileProjectSelection: false);

        var companion = Chat("Mika", null, "I found a new anime for your list ✨", TimeSpan.FromMinutes(8), unread: true);
        companion.IsCompanion = true;
        companion.Companion = new() { Name = "Mika", Glyph = "🌙", ColorId = "violet" };
        shell.PreviewChatGroups =
        [
            new RemoteChatGroup { Label = "Pinned", Chats = [companion, Chat("Daily plan", null, "3 meetings, gym at 19:00", TimeSpan.FromHours(9), pinned: true)] },
            new RemoteChatGroup
            {
                Label = "Today",
                Chats =
                [
                    Chat("Mobile glass redesign", lumi, null, TimeSpan.FromSeconds(20), running: true, tag: review),
                    open,
                    Chat("Crash triage: indexer timeout", fluent, "3 crashes share one stack", TimeSpan.FromHours(2), unread: true, tag: bug),
                    Chat("Lisbon weekend itinerary", travel, "Day 1: Alfama walk", TimeSpan.FromHours(5), tag: idea)
                ]
            },
            new RemoteChatGroup
            {
                Label = "Yesterday",
                Chats =
                [
                    Chat("Expense dashboard from CSV", home, "Dashboard ready", TimeSpan.FromHours(28)),
                    Chat("PR review: composer focus", lumi, "2 suggestions", TimeSpan.FromHours(30), tag: review, waiting: true),
                    Chat("Anime night picks", null, "Frieren, Dandadan", TimeSpan.FromHours(31))
                ]
            },
            // A real list runs well past one screen, so the header and the places always float over rows.
            new RemoteChatGroup
            {
                Label = "Earlier this week",
                Chats =
                [
                    Chat("Strata blur on Android", lumi, null, TimeSpan.FromDays(3)),
                    Chat("Indexer settings import", fluent, null, TimeSpan.FromDays(3.2)),
                    Chat("Weekly AI agent UX research", null, null, TimeSpan.FromDays(3.5)),
                    Chat("Release notes 1.1.74", lumi, null, TimeSpan.FromDays(4)),
                    Chat("Flight options to Lisbon", travel, null, TimeSpan.FromDays(4.2)),
                    Chat("Fluent Search crash on startup", fluent, null, TimeSpan.FromDays(4.5)),
                    Chat("Grocery list for the weekend", home, null, TimeSpan.FromDays(5)),
                    Chat("Tailscale pairing on the Fold", lumi, null, TimeSpan.FromDays(5.3)),
                    Chat("Mom's birthday gift ideas", null, null, TimeSpan.FromDays(5.6)),
                    Chat("Avalonia text layout PR", lumi, null, TimeSpan.FromDays(6))
                ]
            }
        ];

        // A PC whose picker has pins, costs, context sizes, a model that still has to be enabled and
        // one on a connected account.
        shell.Client.UsePreviewCapabilities(
            RemoteProtocol.Capabilities.ChatFiltersV1,
            RemoteProtocol.Capabilities.BulkChatPauseV1,
            RemoteProtocol.Capabilities.ModelPinsV1,
            RemoteProtocol.Capabilities.MessageEditingV1,
            RemoteProtocol.Capabilities.CompanionSetupV1,
            RemoteProtocol.Capabilities.RunOptionsV1,
            RemoteProtocol.Capabilities.RepliesCommentsV1,
            RemoteProtocol.Capabilities.SideQuestionsV1,
            RemoteProtocol.Capabilities.WorkspaceV1);
        shell.RestoreFilterPreference();
        shell.ChatList.Apply(Page(shell.PreviewChatGroups, null, null, shell.ChatList.Filter));
        shell.Chat.RefreshReplyCapabilities();
        var chatSettings = new RemoteSettings
        {
            PreferredModel = "gpt-6.1-sol",
            MyLumi = new RemoteMyLumiSettings { IsEnabled = true, ChatId = companion.Id, Profile = companion.Companion },
            AvailableModels = ["auto", "claude-opus-5.5", "claude-sonnet-5.5", "gpt-6.1-sol", "gpt-6-luna", "gemini-3.8-flash", "byok:chatgpt-sol"],
            DefaultModelChoices = ["auto", "claude-opus-5.5", "claude-sonnet-5.5", "gpt-6.1-sol", "gpt-6-luna", "gemini-3.8-flash", "byok:chatgpt-sol"],
            ModelDisplayNames =
            [
                "auto=Auto", "claude-opus-5.5=Claude Opus 5.5", "claude-sonnet-5.5=Claude Sonnet 5.5",
                "gpt-6.1-sol=GPT-6.1 Sol", "gpt-6-luna=GPT-6 Luna", "gemini-3.8-flash=Gemini 3.8 Flash",
                "byok:chatgpt-sol=GPT-6.1 Sol"
            ],
            ModelReasoningEfforts = ["gpt-6.1-sol=low,medium,high,xhigh", "claude-opus-5.5=low,medium,high"],
            ModelContextWindowTiers = ["gpt-6.1-sol=Default,Long"],
            ModelDefaults = [new() { Model = "gpt-6.1-sol", Quality = "high", ContextWindowTier = "Default" }],
            ModelOptions =
            [
                new() { Model = "gpt-6.1-sol", DisplayName = "GPT-6.1 Sol", ProviderName = "GitHub Copilot", IsPinned = true, Cost = "1×", ContextSize = "400K" },
                new() { Model = "claude-opus-5.5", DisplayName = "Claude Opus 5.5", ProviderName = "GitHub Copilot", IsPinned = true, Cost = "3×", ContextSize = "200K" },
                new() { Model = "byok:chatgpt-sol", DisplayName = "GPT-6.1 Sol", ProviderName = "ChatGPT", Account = "ChatGPT", IsPinned = true, ContextSize = "400K" },
                new() { Model = "auto", DisplayName = "Auto", ProviderName = "GitHub Copilot", Cost = "Included" },
                new() { Model = "claude-sonnet-5.5", DisplayName = "Claude Sonnet 5.5", ProviderName = "GitHub Copilot", Cost = "1×", ContextSize = "1M" },
                new() { Model = "gpt-6-luna", DisplayName = "GPT-6 Luna", ProviderName = "GitHub Copilot", Cost = "0.33×", ContextSize = "400K" },
                new() { Model = "gemini-3.8-flash", DisplayName = "Gemini 3.8 Flash", ProviderName = "GitHub Copilot", Cost = "0.33×", ContextSize = "1M", Status = "Needs enabling" }
            ]
        };
        shell.Chat.ApplyCatalogs(chatSettings);
        shell.ApplyMyLumiCatalog(chatSettings);
        // A new chat as a paired PC with the launchpad describes it: its greeting, For you and the line under the
        // greeting per project, a tab per kind of task, the starters (two the user kept, then the places Lumi learned,
        // more than a phone's row holds), the new starter sheet's places, and what waits on the user.
        RemoteChatSetup Setup(string title, RemoteProject? project, RemoteLumi? agent, bool worktree = false,
            string? model = null, string? effort = null, string? icon = null, bool kept = false, string? note = null)
        {
            var place = project?.Name ?? agent?.Name ?? "Just chat";
            var isDefault = model is null;
            return new RemoteChatSetup
            {
                Id = $"{project?.Id:N}:{agent?.Id:N}:{worktree}:{model}:{effort}",
                Title = title,
                PlaceTitle = place,
                Description = string.Join(" · ", new[] { place, worktree ? "Worktree" : null,
                    isDefault ? "Default model" : model == "claude-opus-5.5" ? "Claude Opus 5.5" : model }.OfType<string>()),
                Glyph = project?.Name[..1] ?? agent?.IconGlyph ?? "✦",
                ProjectId = project?.Id, ProjectName = project?.Name,
                AgentId = agent?.Id, AgentName = agent?.Name, AgentGlyph = agent?.IconGlyph,
                UseWorktree = worktree,
                // A starter on the default model starts with what the default is now.
                Model = model ?? "gpt-6.1-sol",
                Effort = isDefault ? "high" : effort,
                Quality = isDefault ? "High" : effort is null ? null : char.ToUpperInvariant(effort[0]) + effort[1..],
                IsDefaultModel = isDefault,
                Icon = icon,
                IsKept = kept,
                CanHide = !kept && (project is not null || agent is not null),
                Note = note,
                CanUseWorktree = project?.IsCodingProject == true
            };
        }
        static RemoteLaunchpadStarter Starter(string id, string icon, string label, string? reason = null) =>
            new() { Id = id, Icon = icon, Label = label, Prompt = label, Reason = reason };
        static RemoteLaunchpadTab Tab(string id, string title, params RemoteLaunchpadStarter[] starters) =>
            new() { Id = id, Title = title, Starters = [.. starters] };
        RemoteLaunchpadPlace Place(RemoteProject? project, RemoteLumi? agent, string hint, bool worktree = false) => new()
        {
            Id = project?.Id ?? agent!.Id, IsProject = project is not null, Title = project?.Name ?? agent!.Name, Hint = hint,
            Setup = Setup(project?.Name ?? agent!.Name, project, agent, worktree)
        };
        shell.ApplyNewChatExperience(new RemoteNewChatExperience
        {
            Greeting = DateTime.Now.Hour switch
            {
                >= 5 and < 12 => "Good morning, Adir",
                >= 12 and < 17 => "Good afternoon, Adir",
                >= 17 and < 22 => "Good evening, Adir",
                _ => "Working late, Adir?"
            },
            Brief = "1 chat needs your answer · 1 new reply",
            SetupsTitle = "Start with",
            DefaultModel = "GPT-6.1 Sol",
            StarterIcons = ["layers", "bug", "lightbulb", "search", "book", "pencil", "beaker", "cube", "target", "chat"],
            Setups =
            [
                Setup("UI dev", lumi, null, worktree: true, model: "claude-opus-5.5", effort: "high", icon: "layers", kept: true),
                Setup("Fixes", lumi, null, worktree: true, icon: "bug", kept: true),
                Setup(lumi.Name, lumi, null, note: "28 of your chats in the last 30 days."),
                Setup("Just chat", null, null, note: "21 of your chats in the last 30 days."),
                Setup(fluent.Name, fluent, null, worktree: true, note: "10 of your chats in the last 30 days."),
                Setup(dailyPlanner.Name, null, dailyPlanner, note: "6 of your chats in the last 30 days."),
                Setup(creativeWriter.Name, null, creativeWriter, note: "4 of your chats in the last 30 days."),
                Setup(releaseManager.Name, null, releaseManager, note: "3 of your chats in the last 30 days."),
                Setup(travel.Name, travel, null, note: "2 of your chats in the last 30 days.")
            ],
            Starters =
            [
                new() { Glyph = "🌙", Label = "Recap my day", Prompt = "Recap my day: what did I work on today across my Lumi chats, what got done, and what's still open?" },
                new() { Glyph = "🗓️", Label = "Plan tomorrow", Prompt = "Help me plan tomorrow: what should I focus on, and in what order?" },
                new() { Glyph = "🔍", Label = "Research a topic", Prompt = "Research a topic" }
            ],
            Tabs =
            [
                Tab("plan", "Plan",
                    Starter("plan.trip", "globe", "Plan a trip to [where?]"), Starter("plan.week", "calendar", "Plan my week around [priorities]"),
                    Starter("plan.event", "people", "Plan [an event] for [how many] people"), Starter("plan.meals", "checklist", "Plan meals for the week"),
                    Starter("plan.goal", "target", "Make a plan to reach [goal]"), Starter("plan.prepare", "person", "Help me prepare for [an interview]")),
                Tab("shop", "Shop",
                    Starter("shop.choose", "tag", "Help me choose a [product] under [budget]"), Starter("shop.compare", "overlap", "Compare [this] and [that]"),
                    Starter("shop.deal", "search", "Find the best deal on [product]"), Starter("shop.worth-it", "question", "Is [product] worth it?"),
                    Starter("shop.gift", "gift", "Find a gift for [who] under [budget]"), Starter("shop.reviews", "chat", "Summarize reviews of [product]")),
                Tab("learn", "Learn",
                    Starter("learn.research", "search", "Research [topic]"), Starter("learn.explain", "lightbulb", "Explain [topic] simply"),
                    Starter("learn.quiz", "check-circle", "Quiz me on [topic]"), Starter("learn.news", "globe", "What's new in [topic]?"),
                    Starter("learn.fact-check", "shield-check", "Fact-check [claim]"), Starter("learn.skill", "book", "Teach me [a skill] step by step")),
                Tab("write", "Write",
                    Starter("write.email", "mail", "Write an email to [who] about [what]"), Starter("write.reply", "reply", "Help me reply to [message]"),
                    Starter("write.rewrite", "wand", "Rewrite [text] to sound [tone]"), Starter("write.post", "share", "Write a [post] about [topic]"),
                    Starter("write.translate", "globe", "Translate [text] into [language]"), Starter("write.proofread", "pencil", "Proofread [text]")),
                Tab("documents", "Documents",
                    Starter("docs.summarize", "document", "Summarize [file or link]"), Starter("docs.word", "document-plus", "Turn [notes] into a Word document"),
                    Starter("docs.slides", "layers", "Make a presentation about [topic]"), Starter("docs.sheet", "database", "Build a spreadsheet to track [what]"),
                    Starter("docs.organize", "folder", "Organize the files in [folder]"), Starter("docs.convert", "files", "Convert [file] to [format]")),
                Tab("money", "Money",
                    Starter("money.spending", "wallet", "Make sense of my spending in [bank export]"), Starter("money.budget", "checklist", "Build me a monthly budget"),
                    Starter("money.save", "target", "Help me save [amount] by [when]"), Starter("money.loan", "calendar", "Work out the monthly payment on [loan]"),
                    Starter("money.split", "people", "Split [bill] between [people]"), Starter("money.subscriptions", "retry", "Find subscriptions I could cancel")),
                Tab("computer", "Computer",
                    Starter("computer.slow", "bolt", "Why is my computer slow?"), Starter("computer.space", "database", "Free up space on my computer"),
                    Starter("computer.fix", "sliders", "Fix [what's not working] on my computer"), Starter("computer.setup", "plug", "Help me set up [device or app]"),
                    Starter("computer.security", "shield", "Check my computer's security"), Starter("computer.backup", "copy", "Back up [what] to [where]")),
                Tab("code", "Code",
                    Starter("code.explain", "book", "Explain how [repo or file] works"), Starter("code.fix", "bug", "Find and fix [bug]"),
                    Starter("code.tests", "beaker", "Add tests for [area]"), Starter("code.review", "diff", "Review my changes"),
                    Starter("code.changes", "branch", "What changed since [when]?"), Starter("code.feature", "cube", "Build [a feature]"))
            ],
            Scopes =
            [
                new()
                {
                    Subtitle = "What would you like to start?",
                    ForYou =
                    [
                        Starter("day.plan", "checklist", "Plan my day", "This morning"), Starter("plan.trip", "globe", "Plan a trip to [where?]", "You start these often"),
                        Starter("shop.choose", "tag", "Help me choose a [product] under [budget]"), Starter("write.email", "mail", "Write an email to [who] about [what]"),
                        Starter("learn.explain", "lightbulb", "Explain [topic] simply"), Starter("docs.summarize", "document", "Summarize [file or link]")
                    ]
                },
                new()
                {
                    ProjectId = lumi.Id,
                    Subtitle = "Lumi 1.0.1 is live; 1.0.2 is prepared but unpublished.",
                    ForYou =
                    [
                        new() { Icon = "bookmark", Label = "Finish the phone launchpad and test it on Android", Prompt = "Finish the phone launchpad and test it on Android", Reason = "From Lumi's brief" },
                        new() { Icon = "bookmark", Label = "Publish Lumi 1.0.2", Prompt = "Publish Lumi 1.0.2", Reason = "From Lumi's brief" },
                        Starter("code.review", "diff", "Review my changes"), Starter("code.fix", "bug", "Find and fix [bug]"),
                        Starter("code.changes", "branch", "What changed since [when]?"), Starter("code.tests", "beaker", "Add tests for [area]")
                    ]
                }
            ],
            Places =
            [
                Place(lumi, null, "now"), Place(fluent, null, "2h ago", worktree: true), Place(travel, null, "5h ago"),
                Place(home, null, "yesterday"), Place(null, codingLumi, "40m ago"), Place(null, dailyPlanner, "yesterday")
            ],
            Labels = new()
            {
                ForYou = "For you", NewStarter = "New starter", AddStarter = "Add starter",
                Search = "Search projects and agents", Projects = "Projects", Agents = "Agents",
                NoMatch = "No project or agent matches", DraftSetup = "This chat's setup", Keep = "Keep", Rename = "Rename",
                DontSuggest = "Don't suggest this", Remove = "Remove starter", StartInWorktree = "Start in a worktree",
                StartsIn = "Starts in", Name = "Starter name", Icon = "Change icon", Model = "Model", DefaultModel = "Default model",
                DefaultModelNote = "Starts with your default model, so it moves when your default does.",
                Customize = "Customize this starter", MoreStarters = "{0} more starters", MoreStarter = "1 more starter"
            },
            NeedsYouCount = 2,
            NeedsYou = "2 chats need you",
            NeedsYouChats =
            [
                new() { ChatId = Guid.NewGuid(), Title = "Crash triage: indexer timeout", IsWaiting = true, StateLabel = "Asked you something", Meta = "Fluent Search · Which build should I bisect from?", TimeLabel = "2h ago" },
                new() { ChatId = Guid.NewGuid(), Title = "Lisbon weekend itinerary", StateLabel = "Replied", Meta = "Travel · Day 1: Alfama walk, then dinner by the river", TimeLabel = "5h ago" }
            ]
        });
        shell.Chat.Reset(open.Id, open.Title, "gpt-6.1-sol");
        shell.Chat.ProjectValue = lumi.Id.ToString();
        shell.Chat.ProjectName = lumi.Name;
        var viewerImage = CreateViewerImage();
        var turns = TranscriptTurns(now, viewerImage, Guid.NewGuid());
        shell.Chat.ApplyTranscript(new RemoteTranscript
        {
            ChatId = open.Id, Title = open.Title, Revision = 1,
            // The open chat carries what a real one on this PC does: its project, a skill, and the six
            // connectors most chats here run with (which the composer leaves behind +, as the desktop does).
            Status = new RemoteChatStatus
            {
                ChatId = open.Id,
                ProjectId = lumi.Id,
                ProjectName = lumi.Name,
                ContextCurrentTokens = 48_000,
                ContextTokenLimit = 128_000,
                CopilotUsage = new(12.435, IsPartial: true),
                Suggestions = ["Check the unfolded layout", "Show me what changed", "Explain how the keyboard insets work when I switch between apps"],
                SkillNames = ["Fold layout check"],
                McpNames = ["Avalonia MCP", "DotSight", "avalonia-mcp", "memory", "lumi-mcp", "workiq"]
            },
            Turns = turns
        });
        // The preview has no PC to read what a card holds from, so it carries that.
        shell.DesignPreviewWork = static (cardId, step) => Task.FromResult<RemoteActivityDetails?>(
            step?.StartsWith("agent-", StringComparison.Ordinal) == true ? HeldAgent(step) : HeldWork(cardId));
        shell.DesignPreviewWorkspace = part => part switch
        {
            RemoteChatDetails.WorkspacePart => new() { ChatId = shell.Chat.ChatId, Workspace = Workspace(turns, job) },
            RemoteChatDetails.EditPart => new() { Edit = new() { Path = "src/Lumi.Mobile/Views/MobileShellView.axaml.cs", UnifiedDiff = "@@ -41,4 +41,5 @@\n private void OnDeactivated()\n {\n-    SaveInsets();\n+    _cachedInsets = default;\n+    SaveInsets();\n }" } },
            _ => new() { Skill = "# Fold layout check\n\nOpen the simulator in every Fold posture and take a screenshot of each.\n\n1. Cover screen\n2. Half folded\n3. Unfolded" }
        };
        shell.ChatList.SelectedChatId = open.Id;
        shell.Chat.ProjectValue = lumi.Id.ToString();
        shell.Chat.ProjectName = lumi.Name;
        // Files in this chat open in the preview from local fixtures, as a PC would send them.
        shell.DesignPreviewFiles = DesignPreviewFiles.DownloadAsync;
        shell.Chat.PlanContent = "## Fix the keyboard gap\n\n- [x] Reproduce on the Fold cover screen\n- [x] Clear cached insets on deactivate\n- [x] Read fresh IME insets on resume\n- [ ] Verify on the unfolded screen";
        shell.Chat.PlanContent += "\n\n## Touch viewers\n\nOpen either visual full screen to try pinch-to-zoom, panning and Back.\n\n"
            + "```mermaid\nflowchart LR\n    Phone[Phone or Fold] --> Viewer[Full-screen viewer]\n    Viewer --> Zoom[Pinch and pan]\n    Zoom --> Back[Back to the same screen]\n```\n\n"
            + $"![Lumi artwork](<{viewerImage}>)\n\n![Lumi artwork again](<{viewerImage}>)";
        shell.ShowLaunchHome();

        // Mika has no PC to load from either: once its chat opens, it shows a conversation as a PC would send it.
        shell.Chat.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(MobileChatViewModel.ChatId) || shell.Chat.ChatId != companion.Id)
                return;
            Dispatcher.UIThread.Post(() =>
            {
                if (shell.Chat.ChatId == companion.Id && shell.Chat.Turns.Count == 0)
                    shell.Chat.ApplyTranscript(CompanionTranscript(companion, now));
            }, DispatcherPriority.Background);
        };

        // The fixture has no PC behind it, so the refreshes the app starts fail; a preview of the
        // design should not carry those offline notices.
        DispatcherTimer.Run(() =>
        {
            shell.ChatList.LoadErrorText = null;
            shell.Chat.TranscriptErrorText = null;
            shell.Chat.ErrorText = null;
            shell.Library.ViewStatus = null;
            return true;
        }, TimeSpan.FromMilliseconds(200));
    }

    private static RemoteTranscript CompanionTranscript(RemoteChat companion, DateTimeOffset now)
    {
        RemoteTranscriptTurn Turn(string id, string kind, string text, TimeSpan ago, string? reaction = null) => new()
        {
            Id = id,
            Items =
            [
                new RemoteTranscriptItem
                {
                    Id = id, MessageId = id, Kind = kind, Text = text, Reaction = reaction, Timestamp = now - ago,
                    IsProgress = kind == RemoteProtocol.ItemKinds.Assistant ? false : null
                }
            ]
        };
        return new RemoteTranscript
        {
            ChatId = companion.Id, Title = companion.Title, Revision = 1, IsCompanion = true,
            Companion = companion.Companion, Status = new RemoteChatStatus { ChatId = companion.Id },
            Turns =
            [
                Turn("u0", RemoteProtocol.ItemKinds.User, "Anything good to watch tonight?", TimeSpan.FromMinutes(14)),
                Turn("a0", RemoteProtocol.ItemKinds.Assistant, "Frieren's new arc just dropped 🍿 It's rated 9.1, right in your 8+ zone.", TimeSpan.FromMinutes(13)),
                Turn("u1", RemoteProtocol.ItemKinds.User, "Perfect, Noy will love it", TimeSpan.FromMinutes(10), reaction: "❤️"),
                Turn("a1", RemoteProtocol.ItemKinds.Assistant, "I found a new anime for your list ✨ Want me to remind you at 9?", TimeSpan.FromMinutes(8))
            ]
        };
    }

    private static string CreateViewerImage()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"Lumi-mobile-preview-{Environment.ProcessId}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "viewer.png");
        using var asset = AssetLoader.Open(new Uri("avares://Lumi.Mobile/Assets/lumi-icon.png"));
        using (var output = File.Create(path))
            asset.CopyTo(output);
        return new Uri(path).AbsoluteUri;
    }

    /// <summary>
    /// A conversation that shows every kind of item the phone's transcript draws: an attachment, finished
    /// work folded behind its summary with the files it changed, a multi-part answer, sources and the
    /// files Lumi made, an answered question, an answer of native blocks, a table wider than a phone, and work
    /// still under way.
    /// </summary>
    private static List<RemoteTranscriptTurn> TranscriptTurns(DateTimeOffset now, string viewerImage, Guid attachmentMessageId)
    {
        // Answers carry ids as a PC's do, so they can be replied to and commented on.
        var answer1 = Guid.NewGuid().ToString("N");
        var answer2 = Guid.NewGuid().ToString("N");
        var answerBlocks = Guid.NewGuid().ToString("N");
        var answerTable = Guid.NewGuid().ToString("N");
        return
        [
            new()
            {
                Id = "turn-1",
                FinalAnswerId = answer1,
                HasWorkCards = true,
                FileChangeCount = 2,
                FileChanges =
                [
                    new() { Id = "edit-1", Path = "src/Lumi.Mobile/Views/MobileShellView.axaml.cs", FileName = "MobileShellView.axaml.cs", Operation = "Modified", LinesAdded = 14, LinesRemoved = 5 },
                    new() { Id = "edit-2", Path = "tests/Lumi.Mobile.Tests/ComposerInsetTests.cs", FileName = "ComposerInsetTests.cs", Operation = "Created", LinesAdded = 42 }
                ],
                Items =
                [
                    new()
                    {
                        Id = attachmentMessageId.ToString("N"), Kind = RemoteProtocol.ItemKinds.User, Timestamp = now.AddMinutes(-26),
                        Text = "The composer jumps to the top when I come back from the file picker with the keyboard open. Fix it and run the mobile tests.",
                        Attachments =
                        [
                            new() { FileName = "fold-resume-before.png", Extension = ".png", MessageId = attachmentMessageId, AttachmentIndex = 0 },
                            new() { FileName = "fold-resume-notes.md", Extension = ".md", MessageId = attachmentMessageId, AttachmentIndex = 1 }
                        ]
                    },
                    Work(new RemoteWorkCard { Id = "fold-1", Kind = RemoteProtocol.WorkCardKinds.Fold, Label = "Worked for 2m 14s" }),
                    new()
                    {
                        Id = answer1, Kind = RemoteProtocol.ItemKinds.Assistant, Author = "Lumi", Model = "gpt-6.1-sol", Timestamp = now.AddMinutes(-24),
                        IsProgress = false,
                        Text = "**Fixed — stale keyboard insets on resume.**\n\nAndroid kept the keyboard's last height while Lumi was in the background, so the composer came back lifted by a keyboard that was no longer there.\n\n- Clear cached input-pane geometry on deactivate\n- Read fresh IME insets on resume, already in DIPs\n\nAll 699 mobile tests pass.",
                        Sources =
                        [
                            new() { Title = "WindowInsets and the soft keyboard", Url = "https://developer.android.com/develop/ui/views/layout/sw-keyboard" },
                            new() { Title = "Input on mobile", Url = "https://docs.avaloniaui.net/docs/concepts/input" },
                            new() { Title = "The activity lifecycle", Url = "https://developer.android.com/guide/components/activities/activity-lifecycle" }
                        ]
                    },
                    new()
                    {
                        Id = "file-1", Kind = RemoteProtocol.ItemKinds.File, Timestamp = now.AddMinutes(-24),
                        Attachments =
                        [
                            new() { FileName = "fold-resume-after.png", Extension = ".png", MessageId = Guid.NewGuid() },
                            new() { FileName = "keyboard-gap-report.md", Extension = ".md", MessageId = Guid.NewGuid() },
                            new() { FileName = "ComposerInsetTests.cs", Extension = ".cs", MessageId = Guid.NewGuid() }
                        ]
                    }
                ]
            },
            new()
            {
                Id = "turn-2",
                FinalAnswerId = answer2,
                HasWorkCards = true,
                Items =
                [
                    new() { Id = Guid.NewGuid().ToString("N"), Kind = RemoteProtocol.ItemKinds.User, Timestamp = now.AddMinutes(-12), Text = "Also check the unfolded screen at large display size." },
                    Work(new RemoteWorkCard { Id = "fold-2", Kind = RemoteProtocol.WorkCardKinds.Fold, Label = "Worked for 21s" }),
                    new()
                    {
                        Id = "question-1", Kind = RemoteProtocol.ItemKinds.Question, Timestamp = now.AddMinutes(-11),
                        Question = new()
                        {
                            QuestionId = "question-1", Text = "The unfolded layout passes. Run the Android device tests too?",
                            Options = ["Yes, on my Fold", "Not now"], IsAnswered = true, Answer = "Yes, on my Fold"
                        }
                    },
                    new()
                    {
                        Id = Guid.NewGuid().ToString("N"), Kind = RemoteProtocol.ItemKinds.Assistant, IsProgress = false,
                        Text = "The unfolded screen keeps the composer in place too."
                    },
                    new()
                    {
                        Id = answer2, Kind = RemoteProtocol.ItemKinds.Assistant, Author = "Lumi", Model = "claude-opus-5.5", Timestamp = now.AddMinutes(-10),
                        Text = $"The layout checks pass at large display size, with no stale keyboard gap.\n\n"
                            + "> Hi team,\n>\n> The updated preview is ready for review. Thanks for taking a look!\n\n"
                            + $"![Phone preview]({viewerImage})\n\n![Fold preview]({viewerImage})",
                        IsProgress = false
                    },
                    new()
                    {
                        Id = "file-2", Kind = RemoteProtocol.ItemKinds.File, Timestamp = now.AddMinutes(-10),
                        Attachments =
                        [
                            new() { FileName = "phone-preview.png", Extension = ".png", MessageId = Guid.NewGuid() },
                            new() { FileName = "fold-preview.png", Extension = ".png", MessageId = Guid.NewGuid() },
                            new() { FileName = "fold-layout-report.pdf", Extension = ".pdf", MessageId = Guid.NewGuid() },
                            new() { FileName = "fold-layout-metrics.csv", Extension = ".csv", MessageId = Guid.NewGuid() },
                            new() { FileName = "interactive-report.html", Extension = ".html", MessageId = Guid.NewGuid() },
                            new() { FileName = "Lumi-1.0-release-notes.docx", Extension = ".docx", MessageId = Guid.NewGuid() },
                            new() { FileName = "Budget.xlsx", Extension = ".xlsx", MessageId = Guid.NewGuid() },
                            new() { FileName = "Trip.pptx", Extension = ".pptx", MessageId = Guid.NewGuid() },
                            new() { FileName = "Notes.zip", Extension = ".zip", MessageId = Guid.NewGuid() },
                            new() { FileName = "Sketch.svg", Extension = ".svg", MessageId = Guid.NewGuid() },
                            new() { FileName = "Recording.wav", Extension = ".wav", MessageId = Guid.NewGuid() }
                        ]
                    }
                ]
            },
            // An answer made of the blocks a phone draws natively: a chart, a diagram, a checklist and a table.
            new()
            {
                Id = "turn-blocks",
                FinalAnswerId = answerBlocks,
                Items =
                [
                    new() { Id = Guid.NewGuid().ToString("N"), Kind = RemoteProtocol.ItemKinds.User, Timestamp = now.AddMinutes(-8), Text = "How did this week's test runs go?" },
                    new()
                    {
                        Id = answerBlocks, Kind = RemoteProtocol.ItemKinds.Assistant, Author = "Lumi", Model = "gpt-6.1-sol", Timestamp = now.AddMinutes(-7),
                        IsProgress = false,
                        Text = "**Steady week** — only Wednesday's Fold run had failures, all from the stale keyboard gap.\n\n"
                            + "```chart\n{\"type\":\"bar\",\"labels\":[\"Mon\",\"Tue\",\"Wed\",\"Thu\",\"Fri\"],\"series\":[{\"name\":\"Passed\",\"values\":[684,691,652,699,699]},{\"name\":\"Failed\",\"values\":[15,8,47,0,0]}]}\n```\n\n"
                            + "Each build goes through the same gate before it reaches your Fold:\n\n"
                            + "```mermaid\nflowchart LR\n    Build[Build APK] --> Tests{Tests pass?}\n    Tests -->|Yes| Fold[Install on Fold]\n    Tests -->|No| Fix[Fix and rerun]\n    Fix --> Build\n```\n\n"
                            + "**Next**\n\n- [x] Rerun the Fold layout tests\n- [x] Clear cached insets on resume\n- [ ] Check the tablet layout\n- [ ] Ship the test APK\n\n"
                            + "| Run | Device | Passed | Failed | Duration |\n|---|---|---:|---:|---:|\n"
                            + "| Mon | Pixel 8 Pro | 684 | 15 | 6m 12s |\n| Wed | Galaxy Z Fold 7 | 652 | 47 | 7m 40s |\n| Fri | Galaxy Z Fold 7 | 699 | 0 | 6m 05s |"
                    }
                ]
            },
            // A table wider than a phone: short columns, a column of sentences, and a first column that names each row.
            new()
            {
                Id = "turn-table",
                FinalAnswerId = answerTable,
                Items =
                [
                    new() { Id = Guid.NewGuid().ToString("N"), Kind = RemoteProtocol.ItemKinds.User, Timestamp = now.AddMinutes(-5), Text = "Which devices should the beta cover?" },
                    new()
                    {
                        Id = answerTable, Kind = RemoteProtocol.ItemKinds.Assistant, Author = "Lumi", Model = "gpt-6.1-sol", Timestamp = now.AddMinutes(-4),
                        IsProgress = false,
                        Text = "The Fold 7 covers the most layouts, so it leads; the tablets catch the side sheets.\n\n"
                            + "| Device | Screen | Postures | Android | Last run | Notes |\n|---|---|---|---|---|---|\n"
                            + "| Pixel 8 Pro | 6.7\" | Phone | 16 | Passed | Baseline for phone layouts and gesture navigation. |\n"
                            + "| Galaxy Z Fold 7 | 8.0\" / 6.5\" | Cover, unfolded, tabletop | 16 | 47 failures | The cover screen kept a stale keyboard gap after resume. |\n"
                            + "| Galaxy Tab S10 | 11\" | Tablet, split screen | 15 | Passed | Three panes in landscape; check the side sheets. |\n"
                            + "| Pixel Tablet | 10.95\" | Tablet, dock | 15 | Not run | Needs the hub mode check before the beta. |"
                    }
                ]
            },
            // Another chat's instructions: they open with that chat and fold.
            new()
            {
                Id = "turn-relayed",
                FinalAnswerId = "answer-relayed",
                Items =
                [
                    new()
                    {
                        Id = Guid.NewGuid().ToString("N"), Kind = RemoteProtocol.ItemKinds.User, Timestamp = now.AddMinutes(-3),
                        Author = RemoteChatSender.AuthorFor("Release manager"), LinkedChatId = Guid.NewGuid(),
                        Text = "Get the device checks ready for the 1.0.2 beta. You own this one end to end.\n\n"
                            + "1. Run the whole suite on the Fold, folded and unfolded, and keep the logs.\n"
                            + "2. Repeat it on the Tab S10 in split screen; the side sheets broke there last time.\n"
                            + "3. Compare the keyboard gap with last week's screenshots.\n\n"
                            + "Don't publish anything and don't change the build number. If a device is missing, say so instead of "
                            + "skipping it. When you're done, report what passed, what failed and anything you decided not to check."
                    },
                    new()
                    {
                        Id = "answer-relayed", Kind = RemoteProtocol.ItemKinds.Assistant, Author = "Lumi", Model = "gpt-6.1-sol",
                        Timestamp = now.AddMinutes(-2), IsProgress = false,
                        Text = "Ready: the Fold and the Tab S10 are connected, and last week's screenshots are at hand."
                    }
                ]
            },
            new()
            {
                Id = "turn-3",
                HasWorkCards = true,
                Items =
                [
                    new() { Id = Guid.NewGuid().ToString("N"), Kind = RemoteProtocol.ItemKinds.User, Timestamp = now.AddMinutes(-1), Text = "Run them on my Fold now." },
                    Work(
                        new() { Id = "step-1", Kind = RemoteProtocol.WorkCardKinds.Step, Label = "Build the test APK", Meta = "34s", Icon = "terminal" },
                        new()
                        {
                            Id = "work-4", Label = "Working on 3 actions", Meta = "1/3 done", Icon = "mixed", IsActive = true, Progress = 33, DetailVersion = 1,
                            Steps =
                            [
                                new() { Id = "at-work-0", Name = "Run the Android device tests", Detail = "adb shell am instrument -w com.lumi.mobile", Icon = "terminal", Status = "InProgress", StartedAt = now.AddSeconds(-9) },
                                new() { Id = "at-work-1", Name = "Reading file", Detail = "ComposerInsetTests.cs", Icon = "read", Status = "InProgress", StartedAt = now.AddSeconds(-2) }
                            ]
                        }),
                    // A question still waiting for its answer: the options and the reply field a thumb answers.
                    new()
                    {
                        Id = "question-2", Kind = RemoteProtocol.ItemKinds.Question, Timestamp = now,
                        Question = new()
                        {
                            QuestionId = "question-2", Text = "The test build is ready. Where should I install it?",
                            Options = ["On my Fold", "On the emulator first"]
                        }
                    }
                ]
            }
        ];
    }

    /// <summary>What a PC would list of the open chat.</summary>
    private static RemoteWorkspace Workspace(List<RemoteTranscriptTurn> turns, RemoteJob job)
    {
        var rows = turns.SelectMany(static turn => turn.Items).Reverse().ToList();
        var asked = rows.Where(static row => row.Kind == RemoteProtocol.ItemKinds.User).ToList();
        RemoteWorkspaceActivity Step(int question, string kind, string title) => new(Guid.Parse(asked[question].Id), kind, title);
        static RemoteAgentRun Agent(string id, string name, string title, int accent, string? status, string statusText, string? activity = null, double? progress = null) => new()
        {
            Id = id, Name = name, Title = title, Initial = name[..1], Accent = accent, Status = status, StatusText = statusText,
            Activity = activity, Progress = progress, Model = "GPT 6.1 Sol", DurationMs = status is null ? 74_000 : null,
            StartedAt = status is null ? null : DateTimeOffset.Now.AddSeconds(-41), MessageId = Guid.NewGuid()
        };
        static RemoteGitFile Changed(string path, string kind, string status, int added, int removed) =>
            new() { Path = path, Kind = kind, Status = status, LinesAdded = added, LinesRemoved = removed };

        return new RemoteWorkspace
        {
            Version = "preview",
            IsLive = true,
            Agents =
            [
                Agent("agent-1", "Code review", "Review the inset fix for regressions", 2, "InProgress", "Running", "Reading ComposerInsetTests.cs", 60),
                Agent("agent-2", "Explorer", "Find every reader of the cached insets", 1, null, "Completed"),
                Agent("agent-3", "Web researcher", "How Android restores IME insets on resume", 4, null, "Completed")
            ],
            AgentsSummary = "1 of 3 running",
            Jobs = [new(job.Id, job.Name, job.Description, job.ScheduleSummary, IsRunning: false, IsFailed: false, IsActive: true)],
            Git = new()
            {
                IsRepository = true, UsesWorktree = true, Branch = "lumi/keyboard-gap", Root = "E:\\Git\\Lumi-wt-keyboard-gap",
                Files =
                [
                    Changed("src/Lumi.Mobile/Views/MobileShellView.axaml.cs", "Modified", "M", 14, 5),
                    Changed("src/Lumi.Mobile/Views/ChatDetailView.axaml.cs", "Modified", "M", 6, 2),
                    Changed("tests/Lumi.Mobile.Tests/ComposerInsetTests.cs", "Untracked", "?", 42, 0),
                    Changed("docs/testing.md", "Modified", "M", 3, 0)
                ]
            },
            Files = rows.Where(static row => row.Kind == RemoteProtocol.ItemKinds.File).SelectMany(static row => row.Attachments ?? []).ToList(),
            Edits = turns.SelectMany(static turn => turn.FileChanges ?? []).ToList(),
            Skills = [new("Fold layout check", "Screenshots every Fold posture in the simulator")],
            Links = [new() { Title = "Input on mobile", Url = "https://docs.avaloniaui.net/docs/concepts/input" }],
            Sources = rows.SelectMany(static row => row.Sources ?? []).ToList(),
            Messages = asked.Select((row, index) => new RemoteWorkspaceMessage(
                Guid.Parse(row.Id), asked.Count - index, row.Text, row.Timestamp, row.Attachments?.Count ?? 0)).ToList(),
            Activity =
            [
                Step(0, "Intent", "Checking the unfolded screen"),
                Step(asked.Count - 1, "Subagent", "Review the inset fix for regressions"),
                Step(asked.Count - 1, "Search", "android ime insets after resume"),
                Step(asked.Count - 1, "Intent", "Fixing the keyboard gap")
            ]
        };
    }

    private static RemoteTranscriptItem Work(params List<RemoteWorkCard> cards) =>
        new() { Id = $"row-{cards[0].Id}", Kind = RemoteProtocol.ItemKinds.Activity, Cards = cards };

    private static RemoteTranscriptItem Progress(string id, string text) =>
        new() { Id = id, Kind = RemoteProtocol.ItemKinds.Assistant, Text = text, IsProgress = true };

    private static RemoteActivityDetails HeldAgent(string id) => new()
    {
        Steps =
        [
            new()
            {
                Id = id, Name = "Agent", Status = id == "agent-1" ? "InProgress" : null,
                Parameters = "Read every place that keeps the keyboard's last inset and say which of them can hold a stale one after Lumi comes back from the background.\n\nLook at the shell first, then at the composer and at the native editor. For each reader, name the file, what it keeps, and when it lets go of it.\n\nDon't change anything: the fix is being written meanwhile.",
                Result = id == "agent-1" ? null : "Three places keep an inset, and only one can go stale:\n\n1. **MobileShellView** keeps the last input pane height and never clears it.\n2. **ChatDetailView** reads it again on every layout.\n3. The native editor asks Android each time.",
                Agent = null
            }
        ]
    };

    private static RemoteActivityDetails HeldWork(string cardId)
    {
        static RemoteWorkStep Step(string name, string? detail, string icon, double seconds, string? parameters = null, string? result = null) =>
            new() { Id = $"{name}-{detail}", Name = name, Detail = detail, Icon = icon, DurationMs = seconds * 1000, Parameters = parameters, Result = result };
        static RemoteWorkStep Command(string name, string command, string output, double seconds) =>
            new() { Id = command, Name = name, Icon = "terminal", DurationMs = seconds * 1000, Command = command, Output = output };

        return cardId switch
        {
            "fold-1" => new()
            {
                Rows =
                [
                    Work(
                        new() { Id = "thought-1", Kind = RemoteProtocol.WorkCardKinds.Reasoning, Meta = "The gap is as tall as the keyboard, so something keeps its last inset." },
                        new() { Id = "work-1", Label = "Finished 6 actions", Meta = "6/6 done", Icon = "mixed" }),
                    Progress("progress-1", "Fixed: Android kept the keyboard's last inset while Lumi was in the background. Now checking it."),
                    Work(new RemoteWorkCard { Id = "work-2", Label = "Finished 4 actions", Meta = "4/4 done", Icon = "mixed" })
                ]
            },
            "fold-2" => new()
            {
                Rows =
                [
                    Progress("progress-2", "Checking the unfolded layout at large display size."),
                    Work(new RemoteWorkCard { Id = "work-3", Label = "Finished 3 actions", Meta = "3/3 done", Icon = "mixed" })
                ]
            },
            "thought-1" => new() { Text = "The gap is as tall as the keyboard, so something keeps its last inset.\n\nAndroid reports insets while the app is in front. Coming back from the file picker, the **last value** is still cached, so the composer stays lifted." },
            _ => new()
            {
                Steps = cardId switch
                {
                    "work-1" =>
                    [
                        Step("Searching code", "InputPane|SafeAreaBottom", "search", 2, "**Pattern:** InputPane|SafeAreaBottom", "14 matches in 5 files"),
                        Step("Reading file", "MobileShellView.axaml.cs", "read", 1, "**Path:** src/Lumi.Mobile/Views/MobileShellView.axaml.cs"),
                        Step("Searching the web", "android ime insets after resume", "web", 6, "**Query:** android ime insets after resume"),
                        Step("Reading file", "ChatDetailView.axaml.cs", "read", 1),
                        Step("Editing file", "MobileShellView.axaml.cs", "edit", 3),
                        Step("Creating file", "ComposerInsetTests.cs", "create", 2)
                    ],
                    "work-2" =>
                    [
                        Command("Build the mobile app", "dotnet build src\\Lumi.Mobile", "Build succeeded.\n    0 Warning(s)\n    0 Error(s)", 21),
                        Command("Run the mobile tests", "dotnet test tests\\Lumi.Mobile.Tests", "Passed!  - Failed: 0, Passed: 699", 52),
                        Step("Reading file", "results.trx", "read", 1),
                        Step("Taking a screenshot", "Galaxy Fold, cover screen", "screenshot", 4)
                    ],
                    "work-3" =>
                    [
                        Step("Using the desktop", "Unfold the simulator", "desktop", 3),
                        Step("Taking a screenshot", "Galaxy Fold, unfolded", "screenshot", 2),
                        Command("Run the layout tests", "dotnet test --filter Layout", "Passed!  - Failed: 0, Passed: 48", 16)
                    ],
                    "step-1" => [Command("Build the test APK", "dotnet publish -f net11.0-android", "Lumi-mobile.apk", 34)],
                    _ =>
                    [
                        Step("Reading file", "device-matrix.md", "read", 1),
                        new() { Id = "at-work-0", Name = "Run the Android device tests", Icon = "terminal", Status = "InProgress", StartedAt = DateTimeOffset.Now.AddSeconds(-9), Command = "adb shell am instrument -w com.lumi.mobile", Output = "INSTRUMENTATION_STATUS: current=12\nINSTRUMENTATION_STATUS: numtests=48" },
                        new() { Id = "at-work-1", Name = "Reading file", Detail = "ComposerInsetTests.cs", Icon = "read", Status = "InProgress", StartedAt = DateTimeOffset.Now.AddSeconds(-2) }
                    ]
                }
            }
        };
    }
}
#endif
