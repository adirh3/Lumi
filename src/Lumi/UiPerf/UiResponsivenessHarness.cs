#if DEBUG
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.UI;
using Lumi.MemoryDiagnostics;
using Lumi.Models;
using Lumi.Services;
using Lumi.ViewModels;
using Lumi.Views;
using Lumi.Views.Controls;
using StrataTheme.Controls;

namespace Lumi.UiPerf;

/// <summary>
/// Drives a catalog of real UX actions through Lumi's actual ViewModels/Views on a debug instance
/// preloaded with heavy scenario chats, while a background probe samples UI-thread responsiveness.
/// Produces a report ranking UX actions/categories by how slow or non-responsive they feel to the
/// user. Supports full mode (every category) and filtered mode (an explicit subset).
/// </summary>
internal sealed class UiResponsivenessHarness
{
    private const int MaxScrollSteps = 40;
    private const int GateFailureExitCode = 3;

    private readonly MainViewModel _mainVm;
    private readonly DataStore _dataStore;
    private readonly UiHarnessOptions _options;
    private readonly Action<int> _requestShutdown;
    private readonly UiResponsivenessProbe _probe;
    private int _exitCode;
    private bool _reportedModelPickerSurface;
    private TranscriptFrameRun? _frameRun;
    private StackPanel? _settingsPagesHost;

    /// <summary>Describes one measurable UX action.</summary>
    private sealed record UiAction(
        string Id,
        string Category,
        string DisplayName,
        Func<Task> RunAsync,
        Func<Task>? Prepare = null,
        string? Note = null);

    private readonly record struct RawMeasurement(
        double RunMs,
        double PostActionMs,
        IReadOnlyList<double> Latencies,
        long UiAllocatedBytes,
        int Gen2Collections,
        double GcPauseMs,
        double DispatcherAvailableMs);

    public UiResponsivenessHarness(
        MainViewModel mainVm,
        DataStore dataStore,
        UiHarnessOptions options,
        Action<int> requestShutdown)
    {
        _mainVm = mainVm;
        _dataStore = dataStore;
        _options = options;
        _requestShutdown = requestShutdown;
        _probe = new UiResponsivenessProbe(options.SampleIntervalMs);
    }

    public async Task RunAsync()
    {
        UiStreamingLoad? load = null;
        try
        {
            Console.WriteLine();
            Console.WriteLine($"[ui-perf] Starting UI responsiveness harness — mode={_options.Mode}, " +
                              $"iterations={_options.Iterations} (warmup {_options.WarmupIterations})");
            if (!_options.IsFull)
                Console.WriteLine($"[ui-perf] Filtered categories: {string.Join(", ", _options.RequestedCategories)}");

            var scenarios = new UiWorkloadScenarios(_dataStore);
            await OnUiAsync(() =>
            {
                scenarios.Seed();
                scenarios.SeedCustomize();
                _mainVm.RefreshProjects();
                _mainVm.ProjectsVM.RefreshFromStore();
                _mainVm.SkillsVM.RefreshFromStore();
                _mainVm.AgentsVM.RefreshFromStore();
                _mainVm.McpServersVM.RefreshFromStore();
                _mainVm.MemoriesVM.RefreshFromStore();
                _mainVm.SelectedProjectFilter = null;
                _mainVm.SelectedNavIndex = 0;
                _mainVm.RefreshChatList();
            });
            Console.WriteLine($"[ui-perf] Seeded {scenarios.TotalChats} scenario chats. Warming up the probe...");
            VerifyNavIndices();

            _probe.Start();
            await SettleAsync(Math.Max(400, _options.SettleQuietMs * 3));

            var results = new List<UiActionSamples>();
            var failed = new List<string>();

            // Cold one-shot realizations must run before anything else realizes those page views.
            foreach (var action in BuildColdNavigationActions())
            {
                if (!_options.IncludesCategory(action.Category))
                    continue;
                var samples = await TryMeasureActionAsync(action, iterations: 1, warmup: 0, failed);
                if (samples is not null)
                    results.Add(samples);
            }

            // Spin up concurrent "running chats" load (if requested) AFTER the cold one-shot nav
            // realizations, so every iterated action below is measured under the same realistic load
            // a user feels when several agents are streaming at once.
            if (_options.RunningChats > 0)
            {
                await OnUiAsync(() =>
                {
                    scenarios.SeedActiveWorkChats(_options.RunningChats);
                    _mainVm.RefreshChatList();
                });
                load = new UiStreamingLoad(_mainVm);
                await load.StartAsync(scenarios.ActiveWorkChatIds);
                Console.WriteLine($"[ui-perf] Concurrent load: {load.Count} running (streaming) chat(s) active during measurement.");
                await SettleAsync(Math.Max(400, _options.SettleQuietMs * 3));
            }

            var mdBefore = StrataTheme.Controls.StrataMarkdown.CaptureDiagnostics();
            var ttcBefore = TranscriptTurnControl.CaptureDiagnostics();
            var reboundBefore = TranscriptTurnControl.ReboundCount;
            var ttxBefore = Lumi.Views.Controls.TranscriptTextContent.CaptureDiagnostics();

            foreach (var action in BuildIteratedActions(scenarios))
            {
                if (!_options.IncludesCategory(action.Category))
                    continue;
                var samples = await TryMeasureActionAsync(action, _options.Iterations, _options.WarmupIterations, failed);
                if (samples is not null)
                    results.Add(samples);
            }

            var mdDelta = StrataTheme.Controls.StrataMarkdown.CaptureDiagnostics() - mdBefore;
            var ttcAfter = TranscriptTurnControl.CaptureDiagnostics();
            var ttxDelta = Lumi.Views.Controls.TranscriptTextContent.CaptureDiagnostics() - ttxBefore;
            Console.WriteLine($"[ui-perf][diag] attached turn rebindings={TranscriptTurnControl.ReboundCount - reboundBefore}");
            Console.WriteLine($"[ui-perf][diag] StrataMarkdown instances={mdDelta.InstanceCount} rebuilds={mdDelta.RebuildCount} fullParse={mdDelta.FullParseCount} totalRebuildMs={mdDelta.TotalRebuildMilliseconds:n0} avgRebuildMs={mdDelta.AverageRebuildMilliseconds:n2} | TTX instances={ttxDelta.InstanceCount} mdBranch={ttxDelta.MarkdownBranchCount} | TTC created={ttcAfter.ControlCreateCount - ttcBefore.ControlCreateCount} itemHosts={ttcAfter.ItemHostCreateCount - ttcBefore.ItemHostCreateCount} activeHosts={ttcAfter.ActiveRealizedHostCount} peakHosts={ttcAfter.PeakActiveRealizedHostCount}");

            var report = UiResponsivenessReport.Build(_options, results, failed);
            await OnUiAsync(() =>
            {
                var window = GetWindow();
                report.Window = (window.Bounds.Width, window.Bounds.Height, window.RenderScaling);
            });
            Console.WriteLine();
            Console.WriteLine(report.ToConsole());

            if (failed.Count > 0)
                Console.WriteLine($"[ui-perf] {failed.Count} action(s) failed and were skipped: {string.Join(", ", failed)}");

            WriteJsonReport(report);

            if (!report.IsComplete)
                _exitCode = 1;
            else if (report.GateFailed)
                _exitCode = GateFailureExitCode;
        }
        catch (Exception ex)
        {
            Console.WriteLine("[ui-perf] Harness failed: " + ex);
            _exitCode = 1;
        }
        finally
        {
            if (load is not null && !_options.KeepOpen)
                await load.StopAsync();
            _probe.Dispose();
            if (_options.KeepOpen)
                Console.WriteLine("[ui-perf] --ui-perf-keep-open set; leaving the window and simulated streams active for inspection.");
            else
                _requestShutdown(_exitCode);
        }
    }

    /// <summary>Wraps a single action measurement so one failing action never aborts the whole run.</summary>
    private async Task<UiActionSamples?> TryMeasureActionAsync(UiAction action, int iterations, int warmup, List<string> failed)
    {
        try
        {
            return await MeasureActionAsync(action, iterations, warmup);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ui-perf] Action '{action.Id}' ({action.DisplayName}) failed and was skipped: {ex.Message}");
            failed.Add(action.Id);
            return null;
        }
    }

    // ---- Action catalogs -------------------------------------------------

    // Customize sections (Projects among them) are reached through the one Customize button, which
    // reopens the last section used, and Memories through the Settings gear, which reopens the
    // Settings page last used; preparing that section or page first makes each click land on the
    // page being measured.
    private static readonly (int Index, string Name, string ControlName)[] NavPages =
    {
        (2, "Projects", "NavCustomize"),
        (3, "Skills", "NavCustomize"),
        (4, "Agents", "NavCustomize"),
        (MainViewModel.MemoriesNavIndex, "Memories", "NavSettings"),
        (6, "MCP Servers", "NavCustomize"),
        (MainViewModel.DiscoverNavIndex, "Discover", "NavCustomize"),
        (1, "Jobs", "NavJobs"),
        (7, "Settings", "NavSettings"),
        (MainViewModel.LibraryNavIndex, "Library", "NavLibrary"),
    };

    private IEnumerable<UiAction> BuildColdNavigationActions()
    {
        foreach (var (index, name, controlName) in NavPages)
        {
            yield return new UiAction(
                $"nav-cold-{index}",
                "Navigation",
                $"Open {name} page (first time)",
                RunAsync: () => ClickNavigationAsync(index, controlName),
                Prepare: () => PrepareNavigationAsync(index),
                Note: "First realization of the page view — heavy XAML/template inflation happens here.");
        }

        foreach (var (index, name, gallery) in ItemPages)
        {
            yield return new UiAction(
                $"item-cold-{index}", ItemsCategory, $"Open a {name} (first time)",
                RunAsync: () => OpenItemAsync(index, gallery),
                Prepare: () => PrepareItemAsync(index, gallery, freshPage: true));
        }

        foreach (var page in SettingsPages)
        {
            yield return new UiAction(
                $"settings-cold-{page}", SettingsPagesCategory, $"Open Settings page {page} (first time)",
                RunAsync: () => OnUiAsync(() => _mainVm.SettingsVM.SelectedPageIndex = page),
                Prepare: PrepareSettingsPageAsync);
        }

        yield return new UiAction(
            "settings-search-cold", SettingsPagesCategory, "Type the first letter in Settings search (first time)",
            RunAsync: () => SearchSettingsAsync("m"),
            Prepare: PrepareSettingsPageAsync,
            Note: "Results are the pages' own rows, so the first letter needs every page.");
    }

    private const string ItemsCategory = "Page items";
    private const string SettingsPagesCategory = "Settings pages";

    // An item opens in its page's editor, so a page that saves its editor for later has to win that back here.
    private static readonly (int Index, string Name, string Gallery)[] ItemPages =
    {
        (1, "job", "JobsGallery"),
        (2, "project", "ProjectsGallery"),
        (3, "skill", "SkillsGallery"),
        (4, "agent", "LumisGallery"),
        (MainViewModel.MemoriesNavIndex, "memory", "MemoryGroupsList"),
        (6, "MCP server", "McpGallery"),
    };

    // Every page but Profile, which opens with Settings itself, and Memories, which is a page of its own.
    private static readonly int[] SettingsPages = Enumerable.Range(1, SettingsViewModel.AiFeaturesPageIndex)
        .Where(static page => page != SettingsViewModel.MemoriesPageIndex).ToArray();

    private async Task PrepareSettingsPageAsync()
    {
        await PrepareNavigationAsync(7);
        await OnUiAsync(() =>
        {
            _mainVm.SettingsVM.SelectedPageIndex = 0;
            _mainVm.SelectedNavIndex = 7;
        });
        await WaitForUiAsync(() => (_settingsPagesHost = GetWindow().GetVisualDescendants().OfType<StackPanel>()
            .FirstOrDefault(static panel => panel.Name == "SettingsPagesHost")) is not null, "Settings to open");
    }

    /// <summary>Types a query and waits until every page has been searched for it, which ends with the last page's last card.</summary>
    private async Task SearchSettingsAsync(string query)
    {
        await OnUiAsync(() => _mainVm.SettingsVM.SearchQuery = query);
        await WaitForUiAsync(() => _settingsPagesHost!.Children.Count == SettingsPages.Length + 1
            && _settingsPagesHost.Children[^1] is Panel { Children: [.., var lastCard] } && lastCard.GetVisualChildren().Any()
            && _mainVm.SettingsVM.SearchResultSummary.Length > 0, "every Settings page to be searched");
    }

    private async Task PrepareItemAsync(int index, string gallery, bool freshPage)
    {
        if (freshPage)
            await PrepareNavigationAsync(index);
        await OnUiAsync(() =>
        {
            CloseItem(index);
            _mainVm.SelectedNavIndex = index;
        });
        await WaitForUiAsync(() => FindItem(gallery) is not null, $"{gallery} to show its items");
    }

    private async Task OpenItemAsync(int index, string gallery)
    {
        await ClickButtonAsync(_ => FindItem(gallery));
        await WaitForUiAsync(() => IsItemOpen(index), $"an item of {gallery} to open");
    }

    private Button? FindItem(string gallery)
        => GetWindow().GetVisualDescendants().OfType<ItemsControl>()
            .FirstOrDefault(list => list.Name == gallery && list.IsEffectivelyVisible)?
            .GetVisualDescendants().OfType<Button>().FirstOrDefault();

    private bool IsItemOpen(int index) => index switch
    {
        1 => _mainVm.JobsVM.IsEditing,
        2 => _mainVm.ProjectsVM.IsEditing,
        3 => _mainVm.SkillsVM.IsEditing,
        4 => _mainVm.AgentsVM.IsEditing,
        MainViewModel.MemoriesNavIndex => _mainVm.MemoriesVM.IsEditing,
        6 => _mainVm.McpServersVM.IsEditing,
        _ => false,
    };

    private void CloseItem(int index)
    {
        if (!IsItemOpen(index))
            return;
        (index switch
        {
            1 => _mainVm.JobsVM.CloseDetailCommand,
            2 => _mainVm.ProjectsVM.CloseDetailCommand,
            3 => _mainVm.SkillsVM.CloseDetailCommand,
            4 => _mainVm.AgentsVM.CloseDetailCommand,
            6 => _mainVm.McpServersVM.CloseDetailCommand,
            _ => _mainVm.MemoriesVM.CloseDetailCommand,
        }).Execute(null);
    }

    /// <summary>Starts from the chat page with the route to <paramref name="index"/> set up, so the measured click lands on it.</summary>
    private async Task PrepareNavigationAsync(int index)
    {
        await OnUiAsync(() =>
        {
            _mainVm.SelectedNavIndex = 0;
            _mainVm.SettingsVM.SearchQuery = "";
            CloseItem(index);
            if (MainViewModel.IsCustomizeIndex(index))
                _mainVm.LastCustomizeNavIndex = index;
            if (index == MainViewModel.MemoriesNavIndex)
                _mainVm.SettingsVM.SelectedPageIndex = SettingsViewModel.MemoriesPageIndex;
            else if (index == 7 && _mainVm.SettingsVM.SelectedPageIndex == SettingsViewModel.MemoriesPageIndex)
                _mainVm.SettingsVM.SelectedPageIndex = 0;
        });
        await SetProjectSwitcherAsync(false);
    }

    /// <summary>
    /// Guards against silent rot: if MainViewModel's nav-index→page mapping ever changes, the harness
    /// would otherwise mislabel pages. We compare our labels against the VM's single source of truth
    /// (<see cref="MainViewModel.DescribeNavPage"/>) and warn on drift instead of failing.
    /// </summary>
    private static void VerifyNavIndices()
    {
        foreach (var (index, name, _) in NavPages)
        {
            var actual = MainViewModel.DescribeNavPage(index);
            if (actual.IndexOf(name, StringComparison.OrdinalIgnoreCase) < 0)
                Console.WriteLine(
                    $"[ui-perf][warn] Nav index {index} expected '{name}' but MainViewModel maps it to '{actual}'. " +
                    "Update UiResponsivenessHarness.NavPages to match.");
        }
    }

    private IEnumerable<UiAction> BuildIteratedActions(UiWorkloadScenarios scenarios)
    {
        // Navigation (warm switching between already-realized pages).
        yield return new UiAction(
            "nav-warm-settings", "Navigation", "Switch to Settings (warm)",
            RunAsync: () => ClickNavigationAsync(7, "NavSettings"),
            Prepare: () => PrepareNavigationAsync(7));
        yield return new UiAction(
            "nav-warm-projects", "Navigation", "Switch to Projects (warm)",
            RunAsync: () => ClickNavigationAsync(2, "NavCustomize"),
            Prepare: () => PrepareNavigationAsync(2));
        yield return new UiAction(
            "nav-warm-jobs", "Navigation", "Reopen populated Jobs",
            RunAsync: () => ClickNavigationAsync(1, "NavJobs"),
            Prepare: () => PrepareNavigationAsync(1));
        yield return new UiAction(
            "nav-warm-chat", "Navigation", "Return to Chat page (warm)",
            RunAsync: () => ClickNavigationAsync(0, "NavChat"),
            Prepare: () => OnUiAsync(() => _mainVm.SelectedNavIndex = MainViewModel.MemoriesNavIndex));
        foreach (var (index, name, controlName) in NavPages.Where(static page => page.Index is not (7 or 2 or 1)))
        {
            yield return new UiAction(
                $"nav-warm-{index}", "Navigation", $"Reopen {name} page",
                RunAsync: () => ClickNavigationAsync(index, controlName),
                Prepare: () => PrepareNavigationAsync(index));
        }

        foreach (var (index, name, gallery) in ItemPages)
        {
            yield return new UiAction(
                $"item-warm-{index}", ItemsCategory, $"Open a {name} on a fresh visit",
                RunAsync: () => OpenItemAsync(index, gallery),
                Prepare: () => PrepareItemAsync(index, gallery, freshPage: true));
            yield return new UiAction(
                $"item-again-{index}", ItemsCategory, $"Open a {name} once more",
                RunAsync: () => OpenItemAsync(index, gallery),
                Prepare: () => PrepareItemAsync(index, gallery, freshPage: false));
        }

        foreach (var page in SettingsPages)
        {
            yield return new UiAction(
                $"settings-warm-{page}", SettingsPagesCategory, $"Reopen Settings page {page}",
                RunAsync: () => OnUiAsync(() => _mainVm.SettingsVM.SelectedPageIndex = page),
                Prepare: PrepareSettingsPageAsync);
        }

        yield return new UiAction(
            "settings-search-first", SettingsPagesCategory, "Type the first letter in Settings search",
            RunAsync: () => SearchSettingsAsync("m"),
            Prepare: PrepareSettingsPageAsync);
        yield return new UiAction(
            "settings-search-next", SettingsPagesCategory, "Type another letter in Settings search",
            RunAsync: () => SearchSettingsAsync("mo"),
            Prepare: async () =>
            {
                await PrepareSettingsPageAsync();
                await SearchSettingsAsync("m");
            });

        yield return new UiAction(
            "project-switcher-open", "Project selection", "Open the chat project switcher",
            RunAsync: () => SetProjectSwitcherAsync(true),
            Prepare: PrepareProjectSelectionAsync,
            Note: "Invokes the real switcher button and measures the visible project shelf.");
        yield return new UiAction(
            "project-select-draft", "Project selection", "Select a project in a new chat",
            RunAsync: async () =>
            {
                await SelectProjectRowAsync(scenarios.ProjectId);
                if (await OnUiAsync(() => _mainVm.ChatVM.CurrentChat is { Messages.Count: > 0 }
                    || _mainVm.ChatVM.ActiveProjectFilterId != scenarios.ProjectId))
                    throw new InvalidOperationException("Project selection did not preserve the draft context.");
            },
            Prepare: async () =>
            {
                await PrepareProjectSelectionAsync();
                await SetProjectSwitcherAsync(true);
            });
        yield return new UiAction(
            "project-select-chat", "Project selection", "Select a project from an existing chat",
            RunAsync: async () =>
            {
                await SelectProjectRowAsync(scenarios.ProjectId);
                await WaitForUiAsync(() => _mainVm.ActiveChatId == scenarios.ProjectChatId,
                    "the project's most recent chat to open");
            },
            Prepare: async () =>
            {
                await PrepareProjectSelectionAsync();
                await OpenChatAsync(scenarios.LargeChatId);
                await SetProjectSwitcherAsync(true);
            },
            Note: "Includes the fire-and-forget project navigation, not just assigning the filter.");

        yield return new UiAction(
            "sidebar-chat-select", "Chat open", "Select a chat in the sidebar",
            RunAsync: () => SelectSidebarChatAsync(scenarios.MediumChatId),
            Prepare: async () =>
            {
                await OnUiAsync(() => _mainVm.SelectedProjectFilter = null);
                await NewChatAsync();
            },
            Note: "Exercises the real ListBox selection handler, command and transcript mount.");
        yield return new UiAction(
            "unread-inbox-open", "Unread inbox", "Open notifications",
            RunAsync: () => SetUnreadDrawerAsync(true),
            Prepare: () => PrepareUnreadAsync(scenarios, outsideFilter: true, openDrawer: false),
            Note: "Measures the bell and its in-window notification list.");
        foreach (var outsideFilter in new[] { false, true })
        {
            yield return new UiAction(
                outsideFilter ? "unread-select-other-project" : "unread-select-current-project",
                "Unread inbox",
                outsideFilter ? "Click an unread chat in another project" : "Click an unread chat in the current project",
                RunAsync: () => SelectUnreadChatAsync(scenarios.UnreadChatId),
                Prepare: () => PrepareUnreadAsync(scenarios, outsideFilter, openDrawer: true),
                Note: "Verifies the chosen reply is opened and marked read, with the correct project filter.");
        }

        // Chat open (cold load + transcript rebuild each time).
        yield return OpenChatAction("chat-open-tiny", "Open tiny chat", scenarios.TinyChatId,
            "Baseline: opening a near-empty chat.");
        yield return OpenChatAction("chat-open-medium", "Open medium chat (~80 msgs)", scenarios.MediumChatId,
            "Transcript rebuild for a medium history.");
        yield return OpenChatAction("chat-open-large", "Open large chat (~240 msgs)", scenarios.LargeChatId,
            "Transcript rebuild plus indexing a large history.");
        yield return OpenChatAction("chat-open-huge", "Open huge chat (~600 msgs)", scenarios.HugeChatId,
            "Heaviest transcript rebuild; first-screen mount cost dominates perceived open latency.");
        yield return OpenChatAction("chat-open-mega", "Open mega chat (~1,000 turns)", scenarios.MegaChatId,
            "Indexes 1,000 turns and realizes only the tail viewport.");
        yield return OpenChatAction("chat-open-tool-heavy", "Open tool-heavy chat", scenarios.ToolHeavyChatId,
            "Many tool-call cards and subagent groups inflate the transcript.");
        yield return OpenChatAction("chat-open-markdown", "Open markdown-heavy chat", scenarios.MarkdownHeavyChatId,
            "Large markdown documents (tables + code) per message stress the markdown renderer.");

        // Chat switch (alternate between two heavy chats).
        yield return new UiAction(
            "chat-switch-heavy", "Chat switch", "Alternate between two heavy chats",
            RunAsync: async () =>
            {
                await OpenChatAsync(scenarios.LargeChatId);
                await OpenChatAsync(scenarios.ToolHeavyChatId);
            },
            Prepare: () => OpenChatAsync(scenarios.MediumChatId),
            Note: "Switching tears down and rebuilds the transcript twice.");

        // Chat switch between two power-user "mega" chats whose mounted tail turns each carry a large
        // assistant payload (big code blocks / wide tables / long prose, ~15-25KB per turn).
        yield return new UiAction(
            "chat-switch-mega", "Chat switch", "Alternate between two large real-content chats",
            RunAsync: async () =>
            {
                await OpenChatAsync(scenarios.CodeHeavyChatId);
                await OpenChatAsync(scenarios.DocHeavyChatId);
            },
            Prepare: () => OpenChatAsync(scenarios.MediumChatId),
            Note: "Re-realizes a transcript tail of large code blocks / tables / prose on every switch.");

        // Chat switch under concurrent agent load: alternate between two chats that are themselves
        // actively streaming, while the rest of the running-chats load streams in the background. This
        // is the scenario users actually feel as slow — a static two-chat switch badly understates it.
        if (_options.RunningChats >= 2 && scenarios.ActiveWorkChatIds.Count >= 2)
        {
            var liveA = scenarios.ActiveWorkChatIds[0];
            var liveB = scenarios.ActiveWorkChatIds[1];
            yield return new UiAction(
                "chat-switch-live", "Chat switch", "Alternate between two live (streaming) chats",
                RunAsync: async () =>
                {
                    await OpenChatAsync(liveA);
                    await OpenChatAsync(liveB);
                },
                Prepare: () => OpenChatAsync(scenarios.MediumChatId),
                Note: "Switching between actively-streaming chats while other agents stream concurrently.");
        }

        // Every measured traversal starts at the tail, including consecutive iterations of the same chat.
        yield return new UiAction(
            "scroll-huge", "Transcript scroll", "Scroll up through huge chat history",
            RunAsync: DriveScrollToTopAsync,
            Prepare: () => PrepareScrollAsync(scenarios.HugeChatId),
            Note: "Rapid page steps, through rendering the stopped viewport.");
        yield return new UiAction(
            "scroll-markdown", "Transcript scroll", "Scroll up through markdown-heavy chat",
            RunAsync: DriveScrollToTopAsync,
            Prepare: () => PrepareScrollAsync(scenarios.MarkdownHeavyChatId),
            Note: "Rapid page steps over large markdown turns.");
        yield return new UiAction(
            "scroll-mega-fast", "Transcript scroll", "Fast-traverse 1,000-turn chat",
            RunAsync: DriveScrollToTopAsync,
            Prepare: () => PrepareScrollAsync(scenarios.MegaChatId),
            Note: "Travels up to 40 six-viewport steps, then waits for rendered content.");
        yield return new UiAction(
            "scroll-mega-stops", "Transcript scroll", "Pause through 1,000-turn chat",
            RunAsync: DriveScrollWithStopsAsync,
            Prepare: () => PrepareScrollAsync(scenarios.MegaChatId),
            Note: "Realizes and releases sixteen evenly-spaced viewports while preserving the native anchor.");
        yield return new UiAction(
            "scroll-mega-roundtrip", "Transcript scroll", "Repeat top/bottom jumps in 1,000-turn chat",
            RunAsync: () => DriveScrollRoundTripAsync(),
            Prepare: () => PrepareScrollAsync(scenarios.MegaChatId),
            Note: "Exercises scrollbar-style long-distance jumps without realizing skipped content.");

        // Explicit opt-in so instrumentation doesn't change the reference workload.
        if (!_options.IsFull && _options.IncludesCategory("Transcript frames"))
        {
            yield return new UiAction("frames-roundtrip", "Transcript frames", "Render-priority jump burst",
                () => TraceFramesAsync(probe => DriveScrollRoundTripAsync(probe)),
                () => PrepareScrollAsync(scenarios.MegaChatId));
            yield return new UiAction("frames-landings", "Transcript frames", "Draw each of twelve top/bottom jumps",
                () => TraceFramesAsync(probe => DriveScrollRoundTripAsync(probe, waitForEach: true)),
                () => PrepareScrollAsync(scenarios.MegaChatId));
            yield return new UiAction("frames-scrub", "Transcript frames", "120 Hz seek and reversal",
                () => TraceFramesAsync(probe => DrivePacedAsync(probe, live: false)),
                () => PrepareScrollAsync(scenarios.MegaChatId));
            yield return new UiAction("frames-live", "Transcript frames", "Read beside a streaming answer as it finishes",
                () => TraceFramesAsync(probe => DrivePacedAsync(probe, live: true)),
                () => PrepareLiveScrollAsync(scenarios.MediumChatId));
        }

        // Composer (per-keystroke latency).
        yield return new UiAction(
            "composer-type-heavy", "Composer", "Type while a large transcript is mounted",
            RunAsync: () => DriveComposerTypingAsync(
                "The quick brown fox jumps over the lazy dog while Lumi measures composer responsiveness."),
            Prepare: () => OpenChatAsync(scenarios.LargeChatId),
            Note: "Per-keystroke latency in the composer with a heavy transcript visible.");
        yield return new UiAction(
            "composer-type-newchat", "Composer", "Type into composer on a new chat",
            RunAsync: () => DriveComposerTypingAsync(
                "Hello Lumi, this is a quick composer responsiveness probe message."),
            Prepare: NewChatAsync);

        yield return new UiAction(
            "model-picker-open", "Model picker", "Open model picker with 64 rich models",
            RunAsync: () => SetModelPickerOpenAsync(true),
            Prepare: () => PrepareModelPickerAsync(warm: false),
            Note: "Real composer picker with provider groups, pins and metadata badges; includes popup layout.");
        yield return new UiAction(
            "model-picker-reopen", "Model picker", "Reopen an unchanged model catalog",
            RunAsync: () => SetModelPickerOpenAsync(true),
            Prepare: () => PrepareModelPickerAsync(warm: true),
            Note: "Opening the same catalog again should not rebuild its rows or segmented controls.");
        yield return new UiAction(
            "model-picker-search", "Model picker", "Type a model/provider search query",
            RunAsync: DriveModelPickerSearchAsync,
            Prepare: PrepareOpenModelPickerAsync,
            Note: "Types one character at a time through the real search field and verifies the exact matching model.");
        yield return new UiAction(
            "model-picker-scroll", "Model picker", "Scroll through the model catalog",
            RunAsync: DriveModelPickerScrollAsync,
            Prepare: PrepareOpenModelPickerAsync,
            Note: "Traverses eight viewports through the real virtualized list, including layout and row recycling.");

        // Chat list (sidebar).
        yield return new UiAction(
            "chatlist-refresh", "Chat list", "Rebuild the chat sidebar list",
            RunAsync: () => OnUiAsync(() => _mainVm.RefreshChatList()),
            Prepare: () => OnUiAsync(() => _mainVm.SelectedProjectFilter = null),
            Note: "Rebuilding the grouped chat sidebar with many chats.");
        yield return new UiAction(
            "chatlist-project-filter", "Chat list", "Apply a project filter to the chat list",
            RunAsync: () => OnUiAsync(() => _mainVm.SelectedProjectFilter = scenarios.ProjectId),
            Prepare: () => OnUiAsync(() => _mainVm.SelectedProjectFilter = null),
            Note: "Filtering the sidebar rebuilds the grouped list.");
        yield return new UiAction(
            "chatlist-load-more", "Chat list", "Load more chats (paging)",
            RunAsync: () => OnUiAsync(() => _mainVm.LoadMoreChats()),
            Prepare: () => OnUiAsync(() =>
            {
                _mainVm.SelectedProjectFilter = null;
                _mainVm.RefreshChatList();
            }),
            Note: "Growing the sidebar page size and re-grouping.");

        // New chat.
        yield return new UiAction(
            "new-chat", "New chat", "Start a new chat from a heavy chat",
            RunAsync: NewChatAsync,
            Prepare: () => OpenChatAsync(scenarios.LargeChatId),
            Note: "Clearing a heavy transcript and showing the welcome composer.");

        // Search.
        yield return new UiAction(
            "search-open-type", "Search", "Open global search and type a query",
            RunAsync: () => DriveSearchAsync("responsive latency dispatcher transcript"),
            Prepare: () => OnUiAsync(() => _mainVm.SearchOverlayVM.Close()),
            Note: "Global search overlay open + incremental query across indexed chats.");
    }

    private UiAction OpenChatAction(string id, string display, Guid chatId, string note) => new(
        id,
        "Chat open",
        display,
        RunAsync: () => OpenChatAsync(chatId),
        Prepare: NewChatAsync,
        Note: note);

    // ---- Action drivers --------------------------------------------------

    private async Task OpenChatAsync(Guid chatId)
    {
        await OnUiAsync(async () =>
        {
            if (!await _mainVm.OpenChatByIdAsync(chatId))
                throw new InvalidOperationException($"Chat {chatId} did not open.");
        });
        await WaitForChatContentAsync(chatId);
    }

    private async Task WaitForChatContentAsync(Guid chatId)
    {
        await WaitForUiAsync(() => _mainVm.ChatVM.CurrentChat?.Id == chatId
            && TranscriptViewportProbe.IsLoaded(FindTranscriptScrollViewer(), _mainVm.ChatVM),
            "the requested transcript to load");
        await DrainAsync(DispatcherPriority.Loaded);
        var viewport = await OnUiAsync(() => new TranscriptViewportProbe(FindTranscriptScrollViewer()
            ?? throw new InvalidOperationException("The requested chat has no transcript.")));
        await viewport.WaitForContentAsync();
    }

    private Task NewChatAsync()
        => OnUiAsync(() => _mainVm.NewChatCommand.Execute(null));

    private MainWindow GetWindow()
        => (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Windows
            .OfType<MainWindow>().SingleOrDefault(window => ReferenceEquals(window.DataContext, _mainVm))
            ?? throw new InvalidOperationException("The harness window was not found.");

    private async Task ClickButtonAsync(Func<MainWindow, Button?> find)
    {
        await OnUiAsync(() =>
        {
            var button = find(GetWindow())
                ?? throw new InvalidOperationException("The requested interaction button was not found.");
            if (!button.IsEffectivelyVisible || !button.IsEffectivelyEnabled)
                throw new InvalidOperationException($"Button '{button.Name}' is not available for interaction.");
            new ButtonAutomationPeer(button).Invoke();
        });
        await DrainAsync(DispatcherPriority.Background);
    }

    private async Task ClickNavigationAsync(int index, string controlName)
    {
        await ClickButtonAsync(window => window.FindControl<Button>(controlName));
        await WaitForUiAsync(() => _mainVm.SelectedNavIndex == index, $"navigation to {controlName}");
        if (index == MainViewModel.LibraryNavIndex)
            await OnUiAsync(() => _mainVm.LibraryVM.EnsureLoadedAsync());
    }

    private async Task PrepareProjectSelectionAsync()
    {
        await SetProjectSwitcherAsync(false);
        await OnUiAsync(() => _mainVm.SelectedProjectFilter = null);
        await NewChatAsync();
    }

    private async Task SetProjectSwitcherAsync(bool open)
    {
        var isOpen = await OnUiAsync(() =>
            GetWindow().FindControl<Panel>("ProjectSwitcherRoot")!.Classes.Contains("open"));
        if (isOpen != open)
            await ClickButtonAsync(window => window.FindControl<Button>("ProjectSwitchButton"));
        await WaitForUiAsync(() =>
        {
            var host = GetWindow().FindControl<Border>("ProjectSwitchRevealHost")!;
            return open ? host.IsVisible && host.Bounds.Height > 0 : !host.IsVisible;
        }, open ? "the project shelf to open" : "the project shelf to close");
    }

    private async Task SelectProjectRowAsync(Guid projectId)
    {
        var title = await OnUiAsync(() => _mainVm.Projects.Single(project => project.Id == projectId).Name);
        Button? FindProject(MainWindow window) =>
            window.FindControl<ChatFilterShelf>("ProjectSwitchRevealHost")!.Choices.FindControl<ItemsControl>("ProjectFilterResults")!.GetVisualDescendants().OfType<Button>()
                .SingleOrDefault(button => button.Tag is ChatFilterOption entry && entry.Id == projectId);

        if (!await OnUiAsync(() => FindProject(GetWindow()) is not null))
        {
            await OnUiAsync(() => GetWindow().FindControl<ChatFilterShelf>("ProjectSwitchRevealHost")!.Choices.FindControl<TextBox>("ProjectFilterSearchBox")!.Text = title);
            await WaitForUiAsync(() => FindProject(GetWindow()) is not null, "the requested shelf result to appear");
        }
        await ClickButtonAsync(FindProject);
        await WaitForUiAsync(() => _mainVm.SelectedProjectFilter == projectId, "the project filter to change");
        await SetProjectSwitcherAsync(false);
    }

    private async Task SelectSidebarChatAsync(Guid chatId)
    {
        await OnUiAsync(() =>
        {
            var chat = _dataStore.Data.Chats.Single(candidate => candidate.Id == chatId);
            var list = GetWindow().FindControl<ItemsControl>("ChatGroupsHost")!.GetVisualDescendants()
                .OfType<ListBox>().SingleOrDefault(list => list.Items.Contains(chat))
                ?? throw new InvalidOperationException("The requested sidebar chat row was not found.");
            list.SelectedItem = chat;
        });
        await WaitForUiAsync(() => _mainVm.ActiveChatId == chatId, "the selected sidebar chat to open");
        await OnUiAsync(async () =>
        {
            if (_mainVm.OpenChatCommand.ExecutionTask is { } task)
                await task;
        });
        await WaitForChatContentAsync(chatId);
    }

    private async Task PrepareUnreadAsync(UiWorkloadScenarios scenarios, bool outsideFilter, bool openDrawer)
    {
        await SetProjectSwitcherAsync(false);
        await SetUnreadDrawerAsync(false);
        await NewChatAsync();
        await OnUiAsync(() =>
            _mainVm.SelectedProjectFilter = outsideFilter ? scenarios.OtherProjectId : scenarios.ProjectId);
        await OpenChatAsync(outsideFilter ? scenarios.OtherProjectChatId : scenarios.ProjectChatId);
        await OnUiAsync(() => _mainVm.MarkChatUnreadCommand.Execute(
            _dataStore.Data.Chats.Single(chat => chat.Id == scenarios.UnreadChatId)));
        if (openDrawer)
            await SetUnreadDrawerAsync(true);
    }

    private async Task SetUnreadDrawerAsync(bool open)
    {
        if (await OnUiAsync(() => _mainVm.IsUnreadPanelOpen != open))
            await ClickButtonAsync(window => window.FindControl<Button>("UnreadInboxToggle"));
        await WaitForUiAsync(() =>
        {
            var host = GetWindow().FindControl<SidebarCard>("UnreadRevealHost")!;
            return open ? _mainVm.IsUnreadPanelOpen && host.IsEffectivelyVisible && host.Bounds.Height > 0 : !host.IsVisible;
        }, open ? "notifications to open" : "notifications to close");
    }

    private async Task SelectUnreadChatAsync(Guid chatId)
    {
        await ClickButtonAsync(window => window.FindControl<InboxPanel>("UnreadPanel")!.GetVisualDescendants()
            .OfType<Button>().SingleOrDefault(button =>
                button.CommandParameter is UnreadChatEntry entry && entry.Chat.Id == chatId));
        await OnUiAsync(async () =>
        {
            if (_mainVm.OpenUnreadChatCommand.ExecutionTask is { } task)
                await task;
        });
        await WaitForUiAsync(() =>
            _mainVm.ActiveChatId == chatId
            && _mainVm.SelectedProjectFilter == _mainVm.ChatVM.CurrentChat?.ProjectId
            && _mainVm.ChatVM.CurrentChat is { HasUnreadMessages: false },
            "the chosen unread chat to open and become read");
        await SetUnreadDrawerAsync(false);
    }

    private static async Task WaitForUiAsync(Func<bool> condition, string description)
    {
        var timeout = Stopwatch.StartNew();
        while (!await OnUiAsync(condition))
        {
            if (timeout.Elapsed > TimeSpan.FromSeconds(10))
                throw new TimeoutException($"Timed out waiting for {description}.");
            await Task.Delay(10);
        }
        await DrainAsync(DispatcherPriority.Background);
    }

    private async Task DriveComposerTypingAsync(string text)
    {
        await OnUiAsync(() => _mainVm.ChatVM.PromptText = string.Empty);
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            builder.Append(ch);
            var snapshot = builder.ToString();
            await OnUiAsync(() => _mainVm.ChatVM.PromptText = snapshot);
            await DrainAsync(DispatcherPriority.Render);
        }

        await OnUiAsync(() => _mainVm.ChatVM.PromptText = string.Empty);
    }

    private StrataModelPicker GetModelPicker()
        => GetWindow().GetVisualDescendants().OfType<StrataModelPicker>()
            .FirstOrDefault(picker => picker.IsEffectivelyVisible)
            ?? throw new InvalidOperationException("The composer's model picker was not found.");

    private Popup GetModelPickerPopup()
        => GetModelPicker().GetVisualDescendants().OfType<Popup>()
            .Single(popup => popup.Name == "PART_ModelPickerPopup");

    private void UpdateModelPickerLayout()
        => GetWindow().UpdateLayout();

    private async Task PrepareModelPickerAsync(bool warm)
    {
        await NewChatAsync();
        await DrainAsync(DispatcherPriority.Loaded);
        await SetModelPickerOpenAsync(false);
        await OnUiAsync(() =>
        {
            var picker = GetModelPicker();
            picker.Models = Enumerable.Range(0, 64).Select(index => new ModelOption($"lab-model-{index:00}")
            {
                DisplayName = $"Lab model {index:00}",
                ProviderName = index < 32 ? "GitHub Copilot" : "Personal provider",
                ContextTokens = 200_000,
                CostMultiplier = index % 3 == 0 ? 0 : 1,
                SupportsReasoning = true,
                SupportsVision = true,
                IsPinned = index < 4
            }).ToArray();
            picker.SelectedModel = "lab-model-00";
            picker.QualityLevels = new[] { "Low", "Medium", "High", "Extra High" };
            picker.SelectedQuality = "High";
            picker.ContextWindowTiers = new[] { "Default", "Long context" };
            picker.SelectedContextWindowTier = "Default";
        });
        if (warm)
        {
            await SetModelPickerOpenAsync(true);
            await OnUiAsync(UpdateModelPickerLayout);
            await SetModelPickerOpenAsync(false);
        }
    }

    private async Task SetModelPickerOpenAsync(bool open)
    {
        if (await OnUiAsync(() => GetModelPickerPopup().IsOpen != open))
            await ClickButtonAsync(_ => GetModelPicker().GetVisualDescendants().OfType<Button>()
                .Single(button => button.Name == "PART_ModelPickerButton"));
        await WaitForUiAsync(() => GetModelPickerPopup().IsOpen == open,
            open ? "the model picker to open" : "the model picker to close");
        if (open && !_reportedModelPickerSurface)
        {
            var surface = await OnUiAsync(() =>
            {
                var popup = GetModelPickerPopup();
                if (!popup.IsUsingOverlayLayer)
                    throw new InvalidOperationException("The model picker created a native popup instead of an in-window overlay.");
                var host = popup.Child is { } child ? TopLevel.GetTopLevel(child) : null;
                return $"host={host?.GetType().Name}, overlay={popup.IsUsingOverlayLayer}";
            });
            Console.WriteLine($"[ui-perf] Model picker surface: {surface}");
            _reportedModelPickerSurface = true;
        }
    }

    private async Task PrepareOpenModelPickerAsync()
    {
        await PrepareModelPickerAsync(warm: false);
        await SetModelPickerOpenAsync(true);
        await OnUiAsync(UpdateModelPickerLayout);
    }

    private async Task DriveModelPickerSearchAsync()
    {
        var search = await OnUiAsync(() => GetModelPickerPopup().Child!.GetSelfAndVisualDescendants()
            .OfType<TextBox>().Single(box => box.Name == "PART_ModelPickerSearch"));
        var query = new StringBuilder();
        foreach (var character in "personal 63")
        {
            query.Append(character);
            var text = query.ToString();
            // SetCurrentValue is what typing does; a plain assignment would detach the box from the
            // picker's search text, so the next opening would show a stale query.
            await OnUiAsync(() => search.SetCurrentValue(TextBox.TextProperty, text));
            await DrainAsync(DispatcherPriority.Background);
            await OnUiAsync(UpdateModelPickerLayout);
        }
        await OnUiAsync(() =>
        {
            var picker = GetModelPicker();
            if (picker.FilteredModelCount != 1)
                throw new InvalidOperationException($"Expected one model search result, got {picker.FilteredModelCount}.");
            var row = GetModelPickerPopup().Child!.GetSelfAndVisualDescendants().OfType<Control>()
                .Single(control => control.Classes.Contains("model-picker-row"));
            if (row.Tag as string != "lab-model-63")
                throw new InvalidOperationException("The model search returned the wrong canonical model id.");
        });
    }

    private async Task DriveModelPickerScrollAsync()
    {
        var scroll = await OnUiAsync(() => GetModelPickerPopup().Child!.GetSelfAndVisualDescendants()
            .OfType<ListBox>().Single(list => list.Name == "PART_ModelPickerList")
            .GetVisualDescendants().OfType<ScrollViewer>().Single());
        for (var step = 1; step <= 8; step++)
        {
            var fraction = step / 8d;
            await OnUiAsync(() =>
            {
                var maximum = scroll.Extent.Height - scroll.Viewport.Height;
                if (maximum <= 0)
                    throw new InvalidOperationException("The populated model catalog did not provide a scrollable viewport.");
                scroll.Offset = scroll.Offset.WithY(maximum * fraction);
                UpdateModelPickerLayout();
            });
            await DrainAsync(DispatcherPriority.Background);
        }
    }

    private async Task PrepareScrollAsync(Guid chatId)
    {
        await OpenChatAsync(chatId);
        var viewport = await OnUiAsync(() =>
        {
            var scroll = FindTranscriptScrollViewer() ?? throw new InvalidOperationException("No scroll viewer.");
            if (scroll.Extent.Height <= scroll.Viewport.Height)
                throw new InvalidOperationException("The measured transcript must scroll.");
            scroll.ScrollToEnd();
            return new TranscriptViewportProbe(scroll);
        });
        await viewport.WaitForContentAsync(requireEnd: true);
    }

    private async Task DriveScrollToTopAsync()
    {
        var scrollViewer = await OnUiAsync(FindTranscriptScrollViewer);
        if (scrollViewer is null)
            throw new InvalidOperationException("The active chat transcript ScrollViewer was not found.");

        for (var step = 0; step < MaxScrollSteps; step++)
        {
            var moved = await OnUiAsync(() =>
            {
                var before = scrollViewer.Offset.Y;
                var stepPixels = Math.Max(1800d, scrollViewer.Viewport.Height * 6d);
                var target = Math.Max(0d, before - stepPixels);
                return TranscriptViewportProbe.MoveTo(scrollViewer, target) > 0.5d;
            });

            await DrainAsync(DispatcherPriority.Background);
            if (!moved)
                break;
        }

        await SettleStoppedTranscriptViewportAsync(scrollViewer);
    }

    private async Task DriveScrollWithStopsAsync()
    {
        var scrollViewer = await OnUiAsync(FindTranscriptScrollViewer);
        if (scrollViewer is null)
            throw new InvalidOperationException("The active chat transcript ScrollViewer was not found.");

        var viewport = await OnUiAsync(() => new TranscriptViewportProbe(scrollViewer));
        const int stopCount = 16;
        for (var stop = 1; stop <= stopCount; stop++)
        {
            var fraction = 1d - stop / (double)stopCount;
            await OnUiAsync(() => TranscriptViewportProbe.MoveTo(scrollViewer,
                fraction * (scrollViewer.Extent.Height - scrollViewer.Viewport.Height)));
            await viewport.WaitForContentAsync();
        }
    }

    private async Task DriveScrollRoundTripAsync(TranscriptFrameProbe? frames = null, bool waitForEach = false)
    {
        var scrollViewer = await OnUiAsync(FindTranscriptScrollViewer);
        if (scrollViewer is null)
            throw new InvalidOperationException("The active chat transcript ScrollViewer was not found.");

        for (var cycle = 0; cycle < 12; cycle++)
        {
            await OnUiAsync(() =>
            {
                var maxOffset = Math.Max(0d, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
                var target = cycle % 2 == 0 ? 0d : maxOffset;
                if (frames is null) TranscriptViewportProbe.MoveTo(scrollViewer, target);
                else frames.Move(target);
            });
            if (waitForEach && frames is not null)
                await frames.WaitForLandingAsync();
            else
                await DrainAsync(DispatcherPriority.Render);
        }

        await SettleStoppedTranscriptViewportAsync(scrollViewer);
    }

    private async Task TraceFramesAsync(Func<TranscriptFrameProbe, Task> drive)
    {
        using var probe = new TranscriptFrameProbe(FindTranscriptScrollViewer()
            ?? throw new InvalidOperationException("No transcript to trace."));
        await drive(probe);
        _frameRun = await probe.FinishAsync();
    }

    private async Task PrepareLiveScrollAsync(Guid id)
    {
        await OpenChatAsync(id);
        var viewport = await OnUiAsync(() =>
        {
            var vm = _mainVm.ChatVM;
            // A display-only copy: keep the seeded conversation identical between trials.
            vm.IsBusy = true;
            vm.Messages[^1] = new(new ChatMessage { Role = "assistant", Content = "### Live report\n\n", IsStreaming = true });
            vm.RebuildTranscript();
            var viewer = FindTranscriptScrollViewer() ?? throw new InvalidOperationException("Missing live chat.");
            var shell = viewer.FindAncestorOfType<StrataChatShell>()
                ?? throw new InvalidOperationException("Missing live chat shell.");
            shell.JumpToLatest();
            return new TranscriptViewportProbe(viewer);
        });
        await viewport.WaitForContentAsync(requireEnd: true);
    }

    private async Task DrivePacedAsync(TranscriptFrameProbe probe, bool live)
    {
        var viewer = FindTranscriptScrollViewer() ?? throw new InvalidOperationException("Missing scroll viewer.");
        var shell = viewer.FindAncestorOfType<StrataChatShell>() ?? throw new InvalidOperationException("Missing chat shell.");
        var vm = _mainVm.ChatVM;
        var answer = vm.Messages[^1];
        var panel = (TranscriptViewport)viewer.Content!;
        var reply = live ? panel.GetVisualDescendants().OfType<StrataChatMessage>().Single(m => m.IsStreaming) : null;
        var neighbor = live ? panel.GetVisualDescendants().OfType<StrataChatMessage>().Last(m => m.Role == StrataChatRole.User) : null;
        var owner = neighbor?.DataContext;
        const int count = 96;
        // The producer must not wait for layout or for earlier input to be consumed.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Task.Run(async () =>
        {
            var start = probe.Now;
            var events = new Task[count];
            for (var i = 0; i < count; i++)
            {
                var step = i + 1;
                var due = start + step * (1000d / 120);
                while (probe.Now < due) Thread.Yield();
                events[i] = Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (live)
                    {
                        probe.Move(viewer.Offset.Y - 3, due);
                        if (step <= 60 && step % 6 == 0)
                        {
                            if (step == 60 && !ShowsBatch("Batch "))
                                throw new InvalidOperationException("The live Markdown never updated during the scroll.");
                            answer.Message.Content += $"- **Batch {step}**: measured `rows.Count`.\n";
                            if (step == 60)
                            {
                                answer.Message.IsStreaming = false;
                                answer.NotifyStreamingEnded();
                                vm.IsBusy = false;
                                vm.RebuildWorkspacePanel();
                            }
                            else answer.NotifyContentChanged();
                            shell.NotifyTranscriptContentChanged();
                        }
                    }
                    else
                    {
                        var fraction = Math.Abs(2d * step / count - 1);
                        probe.Move(fraction * (viewer.Extent.Height - viewer.Viewport.Height), due);
                    }
                }, DispatcherPriority.Input, deadline.Token).GetTask();
            }
            await Task.WhenAll(events);
        });
        await SettleStoppedTranscriptViewportAsync(viewer);
        probe.RequireMotion();
        if (live)
        {
            if (shell.IsFollowingTail || !shell.HasNewContent || vm.IsBusy || answer.IsStreaming
                || reply is not { IsStreaming: false, CanShare: true } || !ShowsBatch("Batch 60"))
                throw new InvalidOperationException("Completion lost the reader's position or never reached the answer.");
            if (neighbor is null || !panel.IsVisualAncestorOf(neighbor) || neighbor.DataContext != owner)
                throw new InvalidOperationException("Streaming rebuilt an unaffected message.");
        }

        bool ShowsBatch(string text) => reply is not null && panel.IsVisualAncestorOf(reply)
            && reply.GetVisualDescendants().OfType<SelectableTextBlock>().Any(t =>
                t is { IsEffectivelyVisible: true, Bounds.Height: > 0 }
                && (t.Inlines?.Text ?? t.Text)?.Contains(text, StringComparison.Ordinal) == true);
    }

    private static async Task SettleStoppedTranscriptViewportAsync(ScrollViewer scrollViewer)
    {
        var viewport = await OnUiAsync(() => new TranscriptViewportProbe(scrollViewer));
        await viewport.WaitForContentAsync();
    }

    private static ScrollViewer? FindTranscriptScrollViewer()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            return null;

        return desktop.Windows
            .Where(static window => window.IsVisible)
            .SelectMany(static window => window.GetVisualDescendants())
            .OfType<StrataChatShell>()
            .FirstOrDefault(static shell => shell.IsVisible)
            ?.TranscriptScrollViewer;
    }

    private async Task DriveSearchAsync(string query)
    {
        await OnUiAsync(() => _mainVm.SearchOverlayVM.Open());
        await DrainAsync(DispatcherPriority.Render);

        var builder = new StringBuilder(query.Length);
        foreach (var ch in query)
        {
            builder.Append(ch);
            var snapshot = builder.ToString();
            await OnUiAsync(() => _mainVm.SearchOverlayVM.SearchQuery = snapshot);
            await DrainAsync(DispatcherPriority.Render);
        }

        // Let the debounced search settle, then close.
        await SettleAsync(Math.Max(200, _options.SettleQuietMs));
        await OnUiAsync(() => _mainVm.SearchOverlayVM.Close());
    }

    // ---- Measurement core ------------------------------------------------

    private async Task<UiActionSamples> MeasureActionAsync(UiAction action, int iterations, int warmup)
    {
        Console.WriteLine($"[ui-perf] Measuring: {action.DisplayName} [{action.Category}]");

        for (var i = 0; i < warmup; i++)
        {
            try
            {
                await MeasureOnceAsync(action);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ui-perf]   warmup {i + 1} failed: {ex.Message}");
            }
        }

        var samples = new UiActionSamples
        {
            ActionId = action.Id,
            Category = action.Category,
            DisplayName = action.DisplayName,
            Note = action.Note,
        };

        var ok = 0;
        for (var i = 0; i < iterations; i++)
        {
            try
            {
                var measurement = await MeasureOnceAsync(action);
                samples.RunDurationsMs.Add(measurement.RunMs);
                samples.PostActionDurationsMs.Add(measurement.PostActionMs);
                samples.InteractionDurationsMs.Add(measurement.RunMs + measurement.PostActionMs);
                samples.LatenciesMs.AddRange(measurement.Latencies);
                samples.IterationMaxMs.Add(measurement.Latencies.Count > 0 ? measurement.Latencies.Max() : 0d);
                samples.UiAllocatedBytes.Add(measurement.UiAllocatedBytes);
                samples.Gen2CollectionsByIteration.Add(measurement.Gen2Collections);
                samples.GcPausesMs.Add(measurement.GcPauseMs);
                samples.DispatcherAvailableMs.Add(measurement.DispatcherAvailableMs);
                if (_frameRun is not null) samples.TranscriptFrames.Add(_frameRun);
                ok++;
            }
            catch (Exception ex)
            {
                samples.FailedIterations++;
                Console.WriteLine($"[ui-perf]   iteration {i + 1} failed: {ex.Message}");
            }
        }

        // A fully-failing action would otherwise masquerade as a fast/Good result. Surface it instead.
        if (ok == 0)
            throw new InvalidOperationException($"all {iterations} measured iteration(s) failed");

        samples.Iterations = ok;
        return samples;
    }

    private async Task<RawMeasurement> MeasureOnceAsync(UiAction action)
    {
        _frameRun = null;
        if (action.Prepare is not null)
        {
            await action.Prepare();
            await SettleAsync(_options.SettleQuietMs);
        }

        // Establish a quiet baseline so pre-action work isn't attributed to this measurement.
        await SettleAsync(_options.SettleQuietMs);

        var start = _probe.NowMs;
        var gen2Before = GC.CollectionCount(2);
        var pausedBefore = GC.GetTotalPauseDuration();
        var stopwatch = Stopwatch.StartNew();
        // Arm a probe on the UI thread before starting the action, so even a click shorter than
        // the periodic sampling interval produces a sample of its synchronous/deferred work.
        var execution = await OnUiAsync(() =>
        {
            var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            var probe = _probe.SampleAsync();
            return (Probe: probe, Run: action.RunAsync(), AllocatedBefore: allocatedBefore);
        });
        await execution.Run;
        var runMs = stopwatch.Elapsed.TotalMilliseconds;

        // A dispatcher drain alone can run before deferred layout's next frame is queued.
        // Flush actual layout without waiting for idle/throttled animation ticks to inflate the window.
        var postStopwatch = Stopwatch.StartNew();
        await DrainLayoutAsync();
        await DrainAsync(DispatcherPriority.Background);
        var dispatcherAvailableMs = await execution.Probe;
        var allocatedAfter = await OnUiAsync(GC.GetAllocatedBytesForCurrentThread);
        var postActionMs = postStopwatch.Elapsed.TotalMilliseconds;
        var end = _probe.NowMs;

        var latencies = _probe.LatenciesInWindow(start, end);
        if (latencies.Count == 0)
            throw new InvalidOperationException("No dispatcher samples were captured for the action.");
        return new RawMeasurement(runMs, postActionMs, latencies,
            allocatedAfter - execution.AllocatedBefore, GC.CollectionCount(2) - gen2Before,
            (GC.GetTotalPauseDuration() - pausedBefore).TotalMilliseconds, dispatcherAvailableMs);
    }

    private async Task DrainLayoutAsync()
    {
        for (var pass = 0; pass < 2; pass++)
        {
            await OnUiAsync(async () =>
            {
                var probe = _probe.SampleAsync();
                GetWindow().UpdateLayout();
                await probe;
            });
            await DrainAsync(DispatcherPriority.Loaded);
        }
    }

    /// <summary>Waits until the UI thread is quiescent (drains below render, then a quiet gap).</summary>
    private static async Task SettleAsync(int quietMs)
    {
        await DrainAsync(DispatcherPriority.Background);
        if (quietMs > 0)
            await Task.Delay(quietMs);
        await DrainAsync(DispatcherPriority.Background);
    }

    private static async Task DrainAsync(DispatcherPriority priority)
        => await Dispatcher.UIThread.InvokeAsync(() => { }, priority);

    // ---- Report output ---------------------------------------------------

    private void WriteJsonReport(UiResponsivenessReport report)
    {
        var json = report.ToJson();
        var primaryPath = ResolveOutputPath();
        Directory.CreateDirectory(Path.GetDirectoryName(primaryPath)!);
        File.WriteAllText(primaryPath, json);
        Console.WriteLine($"[ui-perf] JSON report written to: {primaryPath}");

        var latestPath = Path.Combine(Path.GetDirectoryName(primaryPath)!, "report-latest.json");
        if (!string.Equals(latestPath, primaryPath, StringComparison.OrdinalIgnoreCase))
        {
            File.WriteAllText(latestPath, json);
            Console.WriteLine($"[ui-perf] Latest report copied to: {latestPath}");
        }
    }

    private string ResolveOutputPath()
    {
        if (!string.IsNullOrWhiteSpace(_options.OutputPath))
            return Path.GetFullPath(_options.OutputPath);

        var dir = Path.Combine(Path.GetTempPath(), "Lumi-ui-perf");
        var timestamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss");
        return Path.Combine(dir, $"report-{timestamp}.json");
    }

    // ---- UI-thread marshaling --------------------------------------------

    private static async Task<T> OnUiAsync<T>(Func<T> func)
    {
        if (Dispatcher.UIThread.CheckAccess())
            return func();
        return await Dispatcher.UIThread.InvokeAsync(func);
    }

    private static async Task<T> OnUiAsync<T>(Func<Task<T>> func)
    {
        if (Dispatcher.UIThread.CheckAccess())
            return await func().ConfigureAwait(true);
        return await Dispatcher.UIThread.InvokeAsync(func);
    }

    private static Task OnUiAsync(Action action)
        => OnUiAsync(() => { action(); return true; });

    private static Task OnUiAsync(Func<Task> func)
        => OnUiAsync(async () => { await func().ConfigureAwait(true); return true; });
}
#endif
