#if DEBUG || MEMORY_CHECK
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Services;
using Lumi.UiPerf;
using Lumi.ViewModels;
using Lumi.Views;
using Lumi.Views.Controls;
using StrataTheme.Controls;

namespace Lumi.MemoryDiagnostics;

/// <summary>
/// Drives deterministic real-app workloads, forces full collections between cycles, and fails on
/// expected-dead objects or sustained post-GC managed growth.
/// </summary>
internal sealed partial class MemoryStressHarness
{
    private const int GateFailureExitCode = 3;
    private const int MinimumSurfaceChurnActions = 10;
    private const int MinimumGlassRepaints = 10;
    // Far below what a chat keeps on the GPU, so every frost texture released during the glass scenario is
    // freed at once instead of being kept in Skia's cache.
    private const long GlassScenarioGpuCacheBytes = 1024 * 1024;
    private static readonly TimeSpan GlassRepaintRenderTimeout = TimeSpan.FromSeconds(10);

    private readonly MainViewModel _mainVm;
    private readonly DataStore _dataStore;
    private readonly ChatSessionStore _sessionStore;
    private readonly CopilotService _copilotService;
    private readonly MemoryHarnessOptions _options;
    private readonly Func<IReadOnlyList<ChatWindow>> _snapshotDetachedWindows;
    private readonly Func<ChatWindow, bool> _isDetachedWindowTracked;
    private readonly Action<int> _requestShutdown;
    private readonly string _thumbnailDirectory;
    private int _surfaceCursor;
    private int _exitCode;

    private sealed record TrackedReference(string Kind, WeakReference Reference);

    private sealed record SurfaceReferenceBatch(
        WeakReference<ChatViewModel> Owner,
        IReadOnlyList<TrackedReference> References,
        WeakReference? Host);

    private sealed record MemoryScenario(
        string Id,
        string DisplayName,
        int AllowedRetainedCount,
        Func<int, Task<IReadOnlyList<TrackedReference>>> RunCycleAsync,
        Func<Task>? PrepareAsync = null,
        string? Note = null,
        long? AllowedPrivateGrowthBytes = null);

    private sealed class DetachedChatWindowHost
    {
        public ChatWindow? Window { get; set; }
        public ChatWindowViewModel? ViewModel { get; set; }
        public ChatWorkspaceView? Workspace { get; set; }
    }

    public MemoryStressHarness(
        MainViewModel mainVm,
        DataStore dataStore,
        ChatSessionStore sessionStore,
        CopilotService copilotService,
        MemoryHarnessOptions options,
        Func<IReadOnlyList<ChatWindow>> snapshotDetachedWindows,
        Func<ChatWindow, bool> isDetachedWindowTracked,
        Action<int> requestShutdown)
    {
        _mainVm = mainVm;
        _dataStore = dataStore;
        _sessionStore = sessionStore;
        _copilotService = copilotService;
        _options = options;
        _snapshotDetachedWindows = snapshotDetachedWindows;
        _isDetachedWindowTracked = isDetachedWindowTracked;
        _requestShutdown = requestShutdown;
        _thumbnailDirectory = Path.Combine(
            Path.GetTempPath(),
            "Lumi-memory-stress-thumbnails",
            Environment.ProcessId.ToString());
    }

    public async Task RunAsync()
    {
        if (_options.Check.Enabled)
        {
            await RunCheckAsync();
            return;
        }
        var reportWriteAttempted = false;

        try
        {
            Console.WriteLine();
            Console.WriteLine(
                $"[memory] Starting memory stress harness - mode={_options.Mode}, " +
                $"cycles={_options.Cycles} (warmup {_options.WarmupCycles}), " +
                $"actions/cycle={_options.ActionsPerCycle}");

            var workloads = new UiWorkloadScenarios(_dataStore);
            await OnUiAsync(() =>
            {
                _dataStore.Data.Settings.AutoSaveChats = false;
                _dataStore.Data.Settings.EnableMemoryAutoSave = false;
                workloads.Seed(fillerChatCount: Math.Clamp(_options.ActionsPerCycle * 3, 48, 180));
                _mainVm.SelectedProjectFilter = null;
                _mainVm.SelectedNavIndex = 0;
                _mainVm.RefreshChatList();
            });

            await SettleAsync(Math.Max(600, _options.SettleMilliseconds * 4));

            var churnChatIds = _dataStore.Data.Chats
                .Where(static chat => chat.Title.StartsWith("Workload chat #", StringComparison.Ordinal))
                .Select(static chat => chat.Id)
                .ToArray();

            var availableScenarios = BuildScenarios(workloads, churnChatIds);
            var availableScenarioIds = availableScenarios
                .Select(static scenario => MemoryHarnessOptions.NormalizeScenario(scenario.Id))
                .ToHashSet(StringComparer.Ordinal);
            var unavailableScenarios = _options.RequestedScenarios
                .Where(requested => !availableScenarioIds.Contains(
                    MemoryHarnessOptions.NormalizeScenario(requested)))
                .ToArray();
            if (unavailableScenarios.Length > 0)
            {
                throw new InvalidOperationException(
                    "Unknown or unavailable memory scenario(s): " +
                    string.Join(", ", unavailableScenarios));
            }

            var scenarios = availableScenarios
                .Where(scenario => _options.IncludesScenario(scenario.Id))
                .ToList();

            if (scenarios.Count == 0)
                throw new InvalidOperationException("The memory scenario filter did not match any available scenario.");

            var samples = new List<MemoryScenarioSamples>(scenarios.Count);
            foreach (var scenario in scenarios)
                samples.Add(await RunScenarioAsync(scenario));

            var report = MemoryStressReport.Build(_options, samples);
            Console.WriteLine();
            Console.WriteLine(report.ToConsole());
            reportWriteAttempted = true;
            WriteJsonReport(report);

            if (report.HasHarnessErrors)
                _exitCode = 1;
            else if (report.GateFailed)
                _exitCode = GateFailureExitCode;
        }
        catch (Exception ex)
        {
            Console.WriteLine("[memory] Harness failed: " + ex);
            _exitCode = 1;

            var failureReport = MemoryStressReport.BuildHarnessFailure(_options, ex);
            Console.WriteLine();
            Console.WriteLine(failureReport.ToConsole());

            if (!reportWriteAttempted)
            {
                try
                {
                    reportWriteAttempted = true;
                    WriteJsonReport(failureReport);
                }
                catch (Exception reportError)
                {
                    Console.WriteLine("[memory] Could not write harness failure report: " + reportError);
                }
            }
        }
        finally
        {
            TryDeleteThumbnailDirectory();
            Environment.ExitCode = _exitCode;
            if (_options.KeepOpen)
            {
                Console.WriteLine("[memory] --memory-keep-open set; leaving the debug window open for inspection.");
            }
            else
            {
                _requestShutdown(_exitCode);
            }
        }
    }

    private IReadOnlyList<MemoryScenario> BuildScenarios(
        UiWorkloadScenarios workloads,
        IReadOnlyList<Guid> churnChatIds)
    {
        var scenarios = new List<MemoryScenario>();

        if (OperatingSystem.IsWindows())
        {
            scenarios.Add(new MemoryScenario(
                "attachment-thumbnails",
                "Unique attachment thumbnail churn",
                AllowedRetainedCount: 0,
                RunCycleAsync: RunThumbnailChurnCycleAsync,
                Note: "Unique image paths must not remain rooted by a process-lifetime thumbnail cache.",
                // Decoding unique bitmaps every cycle drives real GPU texture churn, so this scenario's
                // private-byte total swings far more between runs than the others (measured -68.0,
                // -28.4 and +41.5 MiB on an unchanged build). Retention, not the byte total, is what
                // this scenario actually asserts, so give it a budget above its observed noise instead
                // of relaxing the global gate that guards the transcript-scroll leak.
                AllowedPrivateGrowthBytes: 192L * 1024 * 1024));
        }

        scenarios.Add(new MemoryScenario(
            "chat-surfaces",
            "Chat surface eviction and transcript graph churn",
            AllowedRetainedCount: 0,
            RunCycleAsync: cycle => RunSurfaceChurnCycleAsync(churnChatIds, cycle),
            PrepareAsync: () => OpenChatAsync(workloads.MediumChatId),
            Note: "Evicted ChatViewModel surfaces, message VMs, turns, and realized hosts must collect."));

        scenarios.Add(new MemoryScenario(
            "draft-surfaces",
            "New-chat draft surface replacement",
            AllowedRetainedCount: 0,
            RunCycleAsync: RunDraftChurnCycleAsync,
            PrepareAsync: () => OpenChatAsync(workloads.SmallChatId),
            Note: "Replaced unhosted draft surfaces cannot remain pinned by app-lifetime events or bindings."));

        scenarios.Add(new MemoryScenario(
            "transcript-rebuild",
            "Heavy transcript rebuild replacement",
            AllowedRetainedCount: 0,
            RunCycleAsync: RunTranscriptRebuildCycleAsync,
            PrepareAsync: () => OpenChatAsync(workloads.ToolHeavyChatId),
            Note: "Old transcript turns, items, and realized hosts must collect after a rebuild."));

        scenarios.Add(new MemoryScenario(
            "stable-transcript-scroll",
            "1,000-turn stable transcript scroll churn",
            AllowedRetainedCount: 0,
            RunCycleAsync: RunStableTranscriptScrollCycleAsync,
            PrepareAsync: () => OpenChatAsync(workloads.MegaChatId),
            Note: "Repeated long-distance scrolls must keep realized hosts bounded and post-GC memory flat."));

        scenarios.Add(new MemoryScenario(
            "detached-chat-window",
            "Detached chat window open/close churn",
            AllowedRetainedCount: 8,
            RunCycleAsync: cycle => RunDetachedWindowChurnCycleAsync(workloads.CodeHeavyChatId, cycle),
            PrepareAsync: () => OpenChatAsync(workloads.CodeHeavyChatId),
            Note: "Production-managed closed window graphs must stay bounded; Avalonia may transiently retain up to two recent TopLevels."));

#if DEBUG
        scenarios.Add(new MemoryScenario(
            "glass-frost",
            "Glass frost repaint churn",
            AllowedRetainedCount: 0,
            RunCycleAsync: RunGlassRepaintCycleAsync,
            // The debug transcript fixture shows every kind of glass, over animated content.
            PrepareAsync: () => OnUiAsync(() => _mainVm.OpenAgentDebugHarnessCommand.Execute(null)),
            Note: "Every repaint replaces each glass's draw operation; the replaced frost's GPU textures must be freed, not orphaned in the driver."));
#endif

        return scenarios;
    }

    private async Task<MemoryScenarioSamples> RunScenarioAsync(MemoryScenario scenario)
    {
        Console.WriteLine($"[memory] Scenario: {scenario.DisplayName}");
        var samples = new MemoryScenarioSamples
        {
            ScenarioId = scenario.Id,
            DisplayName = scenario.DisplayName,
            AllowedRetainedCount = scenario.AllowedRetainedCount,
            AllowedPrivateGrowthBytes = scenario.AllowedPrivateGrowthBytes,
            Note = scenario.Note,
        };
        var references = new List<TrackedReference>();

        try
        {
            if (scenario.PrepareAsync is not null)
            {
                await scenario.PrepareAsync();
                await SettleAsync(_options.SettleMilliseconds);
            }

            for (var warmup = 0; warmup < _options.WarmupCycles; warmup++)
            {
                references.AddRange(await scenario.RunCycleAsync(-(warmup + 1)));
                await CollectGarbageAsync();
            }

            for (var cycle = 1; cycle <= _options.Cycles; cycle++)
            {
                var previousCount = references.Count;
                references.AddRange(await scenario.RunCycleAsync(cycle));
                var sample = await CaptureAfterGcAsync(cycle, references);
                samples.Cycles.Add(sample);
                if (scenario.Id == "detached-chat-window" && references.Take(previousCount).Any(r => r.Reference.IsAlive))
                    throw new InvalidOperationException("A closed window graph survived a subsequent full cycle of new windows.");
                Console.WriteLine(
                    $"[memory]   cycle {cycle,2}: managed={ToMiB(sample.ManagedBytes),7:n1} MiB " +
                    $"heap={ToMiB(sample.HeapSizeBytes),7:n1} MiB " +
                    $"private={ToMiB(sample.PrivateBytes),7:n1} MiB " +
                    $"retained={sample.RetainedCount}/{sample.TrackedCount}");
            }
        }
        catch (Exception ex)
        {
            samples.Errors.Add(ex.ToString());
            Console.WriteLine($"[memory]   scenario failed: {ex.Message}");
        }

        return samples;
    }

    private async Task<IReadOnlyList<TrackedReference>> RunThumbnailChurnCycleAsync(int cycle)
    {
        Directory.CreateDirectory(_thumbnailDirectory);
        var source = ResolveThumbnailSource();
        var references = new List<TrackedReference>(_options.ActionsPerCycle);

        for (var action = 0; action < _options.ActionsPerCycle; action++)
        {
            var path = Path.Combine(
                _thumbnailDirectory,
                $"cycle-{cycle}-action-{action}-{Guid.NewGuid():N}.png");
            File.Copy(source, path, overwrite: false);
            references.Add(await OnUiAsync(() => CreateThumbnailReference(path)));
            File.Delete(path);
        }

        var cache = FileIconHelper.CaptureCacheDiagnostics();
        if (cache.ThumbnailEntries > FileIconHelper.ThumbnailCacheCapacity)
        {
            throw new InvalidOperationException(
                $"Thumbnail cache grew to {cache.ThumbnailEntries} entries " +
                $"(capacity {FileIconHelper.ThumbnailCacheCapacity}).");
        }

        return references;
    }

    private async Task<IReadOnlyList<TrackedReference>> RunSurfaceChurnCycleAsync(
        IReadOnlyList<Guid> chatIds,
        int cycle)
    {
        if (chatIds.Count == 0)
            throw new InvalidOperationException("No filler chats were seeded for surface churn.");

        var actions = Math.Max(MinimumSurfaceChurnActions, _options.ActionsPerCycle);
        var candidates = new List<SurfaceReferenceBatch>(actions);
        for (var action = 0; action < actions; action++)
        {
            var chatId = chatIds[_surfaceCursor++ % chatIds.Count];
            await OpenChatAsync(chatId);
            await EnsureTranscriptHostsRealizedAsync(_mainVm.ChatVM);
            candidates.Add(await OnUiAsync(() => CaptureSurfaceBatch(_mainVm.ChatVM)));
            await DrainAsync(DispatcherPriority.Render);
        }

        var references = await OnUiAsync(() => SelectExpectedDeadSurfaceReferences(candidates));
        return RequireTrackedReferences("chat surface eviction", references);
    }

    private async Task<IReadOnlyList<TrackedReference>> RunDraftChurnCycleAsync(int cycle)
    {
        var actions = Math.Max(2, _options.ActionsPerCycle);
        var candidates = new List<SurfaceReferenceBatch>(actions);
        for (var action = 0; action < actions; action++)
        {
            await OnUiAsync(() => _mainVm.NewChatCommand.Execute(null));
            candidates.Add(await OnUiAsync(() => CaptureSurfaceBatch(_mainVm.ChatVM)));
            await DrainAsync(DispatcherPriority.Render);
        }

        var references = await OnUiAsync(() => SelectExpectedDeadSurfaceReferences(candidates));
        return RequireTrackedReferences("draft surface replacement", references);
    }

    private async Task<IReadOnlyList<TrackedReference>> RunTranscriptRebuildCycleAsync(int cycle)
    {
        var actions = Math.Max(2, _options.ActionsPerCycle / 4);
        var references = new List<TrackedReference>();

        for (var action = 0; action < actions; action++)
        {
            await EnsureTranscriptHostsRealizedAsync(_mainVm.ChatVM);
            references.AddRange(await OnUiAsync(() => CaptureAndRebuildTranscript(_mainVm.ChatVM)));
            await EnsureTranscriptHostsRealizedAsync(_mainVm.ChatVM);
        }

        return references;
    }

    private async Task<IReadOnlyList<TrackedReference>> RunStableTranscriptScrollCycleAsync(int cycle)
    {
        var scrollViewer = await OnUiAsync(FindTranscriptScrollViewer)
            ?? throw new InvalidOperationException("The active chat transcript ScrollViewer was not found.");
        // Replay the same viewport sequence each cycle. Varying the seed would keep discovering new
        // markdown/code regions and measure renderer high-water growth rather than repeated-work leaks.
        var random = new Random(9100);
        var beforeDiagnostics = TranscriptTurnControl.CaptureDiagnostics();
        var references = new List<TrackedReference>();
        var viewport = await OnUiAsync(() => new TranscriptViewportProbe(scrollViewer));
        var actions = Math.Max(2, _options.ActionsPerCycle);

        for (var action = 0; action < actions; action++)
        {
            await OnUiAsync(() =>
            {
                var maxOffset = Math.Max(0d, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
                TranscriptViewportProbe.MoveTo(scrollViewer, maxOffset * random.NextDouble());
            });
            await DrainAsync(DispatcherPriority.Render);

            if (action != 0 && action % 4 != 3 && action != actions - 1) continue;
            await viewport.WaitForContentAsync();
            await SettleStoppedTranscriptViewportAsync();
            await OnUiAsync(() => CheckStableBand((TranscriptViewport)scrollViewer.Content!, references));
        }

        // A shell transferred to the last stop is intentionally live. Everything
        // else we saw at the earlier stops, including discarded payloads, must die.
        await OnUiAsync(() => references.RemoveAll(reference =>
            reference.Reference.Target is Visual owner && scrollViewer.IsVisualAncestorOf(owner)));
        var diagnostics = TranscriptTurnControl.CaptureDiagnostics();
        var createdControls = diagnostics.ControlCreateCount - beforeDiagnostics.ControlCreateCount;
        var createdItemHosts = diagnostics.ItemHostCreateCount - beforeDiagnostics.ItemHostCreateCount;
        Console.WriteLine(
            $"[memory][transcript] cycle={cycle} controls+={createdControls} " +
            $"itemHosts+={createdItemHosts} " +
            $"activeHosts={diagnostics.ActiveRealizedHostCount} peakHosts={diagnostics.PeakActiveRealizedHostCount}");
        return RequireTrackedReferences("stable transcript eviction", references);
    }

    private static void CheckStableBand(TranscriptViewport panel, List<TrackedReference> references)
    {
        // Re-entering a previously evicted band requires new views. Re-measuring
        // the very same band must create none, even for heterogeneous templates.
        var before = TranscriptTurnControl.CaptureDiagnostics();
        panel.InvalidateMeasure();
        panel.UpdateLayout();
        var after = TranscriptTurnControl.CaptureDiagnostics();
        if (before.ControlCreateCount != after.ControlCreateCount || before.ItemHostCreateCount != after.ItemHostCreateCount)
            throw new InvalidOperationException("A stationary transcript rebuilt turn controls or item hosts.");
        if (after.ActiveRealizedHostCount > 160 || panel.Children.Count is 0 or > 160)
            throw new InvalidOperationException($"Expected 1-160 hosts, got {panel.Children.Count} here, {after.ActiveRealizedHostCount} active.");

        foreach (var row in panel.Realized)
        {
            if (row.Turn is not { } turn || panel.Find(turn) != row || !row.ShowsContent
                || row.Children.Count != turn.Items.Count || row.Bounds.Bottom < -panel.Bounds.Height
                || row.Bounds.Top > 2 * panel.Bounds.Height)
                throw new InvalidOperationException("A settled turn has no matching owner or is outside the viewport and runway.");
            references.Add(new("scroll-control", new(row)));
            for (var i = 0; i < row.Children.Count; i++)
            {
                var child = row.Children[i];
                if (TranscriptTurnControl.GetHostedItem(child) != turn.Items[i] || child.DataContext != turn.Items[i])
                    throw new InvalidOperationException($"Incorrect item host for {turn.Items[i].StableId}.");
                references.Add(new($"scroll-item:{child.GetType().Name}", new(child)));
            }
            foreach (var markdown in row.GetVisualDescendants().OfType<StrataMarkdown>())
                references.Add(new("scroll-markdown", new(markdown)));
        }
    }

    private async Task<IReadOnlyList<TrackedReference>> RunDetachedWindowChurnCycleAsync(
        Guid chatId,
        int cycle)
    {
        var actions = Math.Max(1, _options.ActionsPerCycle / 4);
        var references = new List<TrackedReference>(actions * 4);

        for (var action = 0; action < actions; action++)
        {
            DetachedChatWindowHost? host = await OpenProductionChatWindowAsync(chatId);
            await WaitForDetachedContentAsync(host);
            references.AddRange(await CloseProductionChatWindowAsync(host));
            host = null;
            await DrainAsync(DispatcherPriority.Background);
        }

        // Check every window we opened, including the last. Wait for a real frame on
        // the surviving window rather than opening an unobserved replacement.
        await WaitCheckRenderAsync();

        return references;
    }

    private static async Task WaitForDetachedContentAsync(DetachedChatWindowHost host)
    {
        await DrainAsync(DispatcherPriority.Loaded);
        var probe = await OnUiAsync(() => new TranscriptViewportProbe(
            host.Workspace?.ChatView?.FindControl<StrataChatShell>("ChatShell")?.TranscriptScrollViewer
            ?? throw new InvalidOperationException("The detached transcript has no viewer.")));
        await probe.WaitForContentAsync(requireEnd: true);
    }

    private async Task<IReadOnlyList<TrackedReference>> RunGlassRepaintCycleAsync(int cycle)
    {
        var glasses = await OnUiAsync(FindVisibleGlasses);
        if (glasses.Count == 0)
            throw new InvalidOperationException("No visible StrataBackdropBlur was found to repaint.");

        var (compositor, adorners) = await OnUiAsync(() => (
            ElementComposition.GetElementVisual(glasses[0])?.Compositor,
            AdornerLayer.GetAdornerLayer(glasses[0])));
        if (compositor is null || adorners is null)
            throw new InvalidOperationException("The glass is not attached to a compositor and adorner layer.");

        var budget = await OnUiAsync(() =>
        {
            var control = new GpuCacheBudget(GlassScenarioGpuCacheBytes);
            adorners.Children.Add(control);
            return control;
        });
        try
        {
            // A repaint gives every glass a new draw operation, so the compositor disposes the previous one,
            // which has rendered and holds GPU textures.
            var repaints = Math.Max(MinimumGlassRepaints, _options.ActionsPerCycle);
            for (var repaint = 0; repaint < repaints; repaint++)
                await RenderAsync(compositor, [.. glasses, budget], $"Glass repaint {repaint} of cycle {cycle}");

            // A rendered batch does not prove the window drew: a minimized or unready target draws nothing.
            if (budget.GpuFrames < repaints)
            {
                throw new InvalidOperationException(
                    $"Only {budget.GpuFrames} of {repaints} glass repaints were drawn on the GPU in cycle {cycle}.");
            }

            await OnUiAsync(() => budget.Limit = null);
            await RenderAsync(compositor, [budget], $"Restoring the GPU cache budget in cycle {cycle}");
        }
        finally
        {
            await OnUiAsync(() => adorners.Children.Remove(budget));
        }

        return Array.Empty<TrackedReference>();
    }

    private static async Task RenderAsync(Compositor compositor, IReadOnlyList<Visual> visuals, string description)
    {
        var rendered = await OnUiAsync<Task>(() =>
        {
            foreach (var visual in visuals)
                visual.InvalidateVisual();
            return compositor.RequestCompositionBatchCommitAsync().Rendered;
        });
        if (await Task.WhenAny(rendered, Task.Delay(GlassRepaintRenderTimeout)) != rendered)
        {
            throw new InvalidOperationException(
                $"{description} was not rendered within {GlassRepaintRenderTimeout.TotalSeconds:0} s.");
        }
        await rendered;
    }

    /// <summary>
    /// Holds Skia's GPU cache to <see cref="Limit"/> and counts the frames it is drawn on the GPU. Heavy real use
    /// keeps the cache over budget, which is when a texture released without a current context was lost rather
    /// than cached, so the glass scenario sets that state instead of depending on what a window happens to draw.
    /// </summary>
    private sealed class GpuCacheBudget : Control
    {
        private long? _appLimit;
        private int _gpuFrames;

        public GpuCacheBudget(long limit)
        {
            Limit = limit;
            Width = 1;
            Height = 1;
            IsHitTestVisible = false;
        }

        /// <summary>The budget to hold, or null to give the app its own budget back.</summary>
        public long? Limit { get; set; }

        public int GpuFrames => Volatile.Read(ref _gpuFrames);

        public override void Render(DrawingContext context) => context.Custom(new Operation(this, Limit));

        private sealed class Operation(GpuCacheBudget owner, long? limit) : ICustomDrawOperation
        {
            public Rect Bounds => new(0, 0, 1, 1);

            public bool HitTest(Point p) => false;

            public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);

            public void Render(ImmediateDrawingContext context)
            {
                if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature)
                    return;

                using var lease = feature.Lease();
                if (lease.GrContext is not { } gpu)
                    return;

                owner._appLimit ??= gpu.GetResourceCacheLimit();
                gpu.SetResourceCacheLimit(limit ?? owner._appLimit.Value);
                Interlocked.Increment(ref owner._gpuFrames);
            }

            public void Dispose()
            {
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static TrackedReference CreateThumbnailReference(string path)
    {
        var item = new FileAttachmentItem(path);
        var bitmap = item.IconImage
            ?? throw new InvalidOperationException($"Could not load an attachment thumbnail for '{path}'.");
        return new TrackedReference("attachment-thumbnail", new WeakReference(bitmap));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static SurfaceReferenceBatch CaptureSurfaceBatch(ChatViewModel surface)
    {
        var references = new List<TrackedReference>
        {
            new("chat-surface", new WeakReference(surface)),
        };

        if (surface.Messages.FirstOrDefault() is { } message)
            references.Add(new TrackedReference("message-view-model", new WeakReference(message)));

        var host = FindViewport(surface)?.Realized.LastOrDefault(static control => control.ShowsContent);
        if (host?.Turn is { } turn)
            references.Add(new TrackedReference("transcript-turn", new WeakReference(turn)));

        return new SurfaceReferenceBatch(new WeakReference<ChatViewModel>(surface), references,
            host is null ? null : new WeakReference(host));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private IReadOnlyList<TrackedReference> SelectExpectedDeadSurfaceReferences(
        IReadOnlyList<SurfaceReferenceBatch> candidates)
    {
        var liveSurfaces = new HashSet<ChatViewModel>(
            _sessionStore.SnapshotSurfaces(),
            ReferenceEqualityComparer.Instance);
        var references = new List<TrackedReference>();

        foreach (var candidate in candidates)
        {
            var evicted = !candidate.Owner.TryGetTarget(out var surface) || !liveSurfaces.Contains(surface);
            if (evicted)
                references.AddRange(candidate.References);
            // The cache owns data, not the controls that showed it.
            if (candidate.Host is { } host && (evicted || host.Target is not TranscriptTurnControl control
                || !control.IsAttachedToVisualTree()))
                references.Add(new TrackedReference("transcript-host", host));
        }

        return references;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IReadOnlyList<TrackedReference> CaptureAndRebuildTranscript(ChatViewModel surface)
    {
        var references = new List<TrackedReference>();
        var realizedHostCount = 0;
        var viewport = FindViewport(surface);
        foreach (var turn in surface.TranscriptTurns.Where(static turn => turn.HistorySegment is null).TakeLast(16))
        {
            references.Add(new TrackedReference("replaced-transcript-turn", new WeakReference(turn)));
            foreach (var item in turn.Items.Take(4))
                references.Add(new TrackedReference("replaced-transcript-item", new WeakReference(item)));
            if (viewport?.Find(turn) is { ShowsContent: true } host)
            {
                references.Add(new TrackedReference("replaced-transcript-host", new WeakReference(host)));
                realizedHostCount++;
            }
        }

        if (realizedHostCount == 0)
            throw new InvalidOperationException("Transcript rebuild scenario did not find a realized transcript host.");

        surface.RebuildTranscript();
        return references;
    }

    private async Task EnsureTranscriptHostsRealizedAsync(ChatViewModel surface)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            await DrainAsync(DispatcherPriority.Loaded);
            await DrainAsync(DispatcherPriority.Render);

            var hasRealizedHost = await OnUiAsync(() =>
                FindViewport(surface)?.Realized.Any(static control => control.ShowsContent && control.Children.Count > 0) == true);
            if (hasRealizedHost)
                return;

            await Task.Delay(25);
        }

        throw new InvalidOperationException("Transcript controls did not realize within the harness timeout.");
    }

    private static IReadOnlyList<TrackedReference> RequireTrackedReferences(
        string scenario,
        IReadOnlyList<TrackedReference> references)
    {
        if (references.Count == 0)
            throw new InvalidOperationException($"{scenario} did not produce any expected-dead references.");

        return references;
    }

    private async Task<DetachedChatWindowHost> OpenProductionChatWindowAsync(Guid chatId)
    {
        var chat = _dataStore.Data.Chats.FirstOrDefault(candidate => candidate.Id == chatId)
            ?? throw new InvalidOperationException($"Could not find detached-window workload chat '{chatId}'.");
        var existingWindows = await OnUiAsync(() =>
            _snapshotDetachedWindows().ToHashSet(ReferenceEqualityComparer.Instance));

        await OnUiAsync(() => _mainVm.OpenChatInNewWindowCommand.ExecuteAsync(chat));

        for (var attempt = 0; attempt < 120; attempt++)
        {
            var host = await OnUiAsync(() =>
            {
                var window = _snapshotDetachedWindows()
                    .FirstOrDefault(candidate => !existingWindows.Contains(candidate));
                if (window?.DataContext is not ChatWindowViewModel viewModel
                    || viewModel.ChatVM.CurrentChat?.Id != chatId)
                {
                    return null;
                }

                var workspace = window.FindControl<ChatWorkspaceView>("DetachedChatView");
                if (workspace is null)
                    return null;

                window.ShowActivated = false;
                window.ShowInTaskbar = false;
                window.Opacity = 0.01;
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Position = new PixelPoint(-20000, -20000);

                return new DetachedChatWindowHost
                {
                    Window = window,
                    ViewModel = viewModel,
                    Workspace = workspace,
                };
            });

            if (host is not null)
                return host;

            await DrainAsync(DispatcherPriority.Loaded);
            await Task.Delay(25);
        }

        throw new InvalidOperationException("The production detached chat window did not open within the harness timeout.");
    }

    private async Task<IReadOnlyList<TrackedReference>> CloseProductionChatWindowAsync(
        DetachedChatWindowHost host)
    {
        ChatWindow? window = host.Window
            ?? throw new InvalidOperationException("Detached chat window was already released.");
        var references = await OnUiAsync(() => CaptureAndCloseProductionChatWindow(host));

        for (var attempt = 0; attempt < 40; attempt++)
        {
            if (!await OnUiAsync(() => _isDetachedWindowTracked(window)))
            {
                window = null;
                return references;
            }

            await DrainAsync(DispatcherPriority.Background);
            await Task.Delay(25);
        }

        throw new InvalidOperationException("The closed detached chat window remained in App window registries.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IReadOnlyList<TrackedReference> CaptureAndCloseProductionChatWindow(
        DetachedChatWindowHost host)
    {
        var window = host.Window
            ?? throw new InvalidOperationException("Detached chat window was already released.");
        var viewModel = host.ViewModel
            ?? throw new InvalidOperationException("Detached chat window VM was already released.");
        var workspace = host.Workspace
            ?? throw new InvalidOperationException("Detached chat workspace was already released.");

        var references = new List<TrackedReference>
        {
            new("closed-chat-window", new WeakReference(window)),
            new("closed-window-view-model", new WeakReference(viewModel)),
            new("closed-chat-workspace", new WeakReference(workspace)),
        };
        if (workspace.ChatView is { } chatView)
            references.Add(new TrackedReference("closed-chat-view", new WeakReference(chatView)));

        var viewport = workspace.ChatView?.FindControl<TranscriptViewport>("Transcript");
        var start = Stopwatch.GetTimestamp();
        window.Close();
        Console.WriteLine($"[memory][window] close={Stopwatch.GetElapsedTime(start).TotalMilliseconds:0.00} ms");
        if (viewport is { Surface: not null } or { Children.Count: > 0 } or { HasPendingWork: true })
            throw new InvalidOperationException("Closing a chat window did not release its transcript surface, views and pending layout.");
        host.Window = null;
        host.ViewModel = null;
        host.Workspace = null;
        return references;
    }

    private Task OpenChatAsync(Guid chatId)
        => OnUiAsync(async () => await _mainVm.OpenChatByIdAsync(chatId));

    private static TranscriptViewport? FindViewport(ChatViewModel surface)
        => Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            ? desktop.Windows.Where(static window => window.IsVisible)
                .SelectMany(static window => window.GetVisualDescendants()).OfType<TranscriptViewport>()
                .FirstOrDefault(view => ReferenceEquals(view.DataContext, surface))
            : null;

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

    private static IReadOnlyList<StrataBackdropBlur> FindVisibleGlasses()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            return Array.Empty<StrataBackdropBlur>();

        return desktop.Windows
            .Where(static window => window.IsVisible)
            .SelectMany(static window => window.GetVisualDescendants())
            .OfType<StrataBackdropBlur>()
            .Where(static glass => glass.IsEffectivelyVisible && glass.BlurRadius > 0
                && glass.Bounds.Width > 0 && glass.Bounds.Height > 0)
            .ToList();
    }

    private static async Task SettleStoppedTranscriptViewportAsync()
    {
        await DrainAsync(DispatcherPriority.Loaded);
        var deadline = Environment.TickCount64 + 5000;
        while (await OnUiAsync(() => FindTranscriptScrollViewer()?.Content is TranscriptViewport { HasPendingWork: true }))
        {
            if (Environment.TickCount64 >= deadline) throw new TimeoutException("Transcript did not settle.");
            await Task.Delay(8);
        }

        await DrainAsync(DispatcherPriority.Render);
        await DrainAsync(DispatcherPriority.Loaded);
        await DrainAsync(DispatcherPriority.Background);
    }

    private async Task<MemoryCycleSample> CaptureAfterGcAsync(
        int cycle,
        IReadOnlyList<TrackedReference> references)
    {
        await CollectGarbageAsync();
        if (_options.Check.Enabled)
            await WaitCheckRenderAsync();

        var retainedByKind = references
            .Where(static reference => reference.Reference.IsAlive)
            .GroupBy(static reference => reference.Kind, StringComparer.Ordinal)
            .ToDictionary(
                static group => group.Key,
                static group => group.Count(),
                StringComparer.Ordinal);
        var gcInfo = GC.GetGCMemoryInfo();

        using var process = Process.GetCurrentProcess();
        process.Refresh();

        return new MemoryCycleSample
        {
            Cycle = cycle,
            ManagedBytes = GC.GetTotalMemory(forceFullCollection: false),
            HeapSizeBytes = gcInfo.HeapSizeBytes,
            CommittedBytes = gcInfo.TotalCommittedBytes,
            FragmentedBytes = gcInfo.FragmentedBytes,
            WorkingSetBytes = process.WorkingSet64,
            PrivateBytes = process.PrivateMemorySize64,
            Gen0Collections = GC.CollectionCount(0),
            Gen1Collections = GC.CollectionCount(1),
            Gen2Collections = GC.CollectionCount(2),
            ThreadCount = process.Threads.Count,
            HandleCount = TryGetHandleCount(process),
            TrackedCount = references.Count,
            RetainedCount = retainedByKind.Values.Sum(),
            RetainedByKind = retainedByKind,
        };
    }

    private async Task CollectGarbageAsync()
    {
        await SettleAsync(_options.SettleMilliseconds);
        for (var pass = 0; pass < _options.GcPasses; pass++)
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            await Task.Delay(25);
            await DrainAsync(DispatcherPriority.Background);
        }
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
    }

    private string ResolveThumbnailSource()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.CurrentDirectory, "src", "Lumi", "Assets", "lumi-icon.png"),
            Path.Combine(AppContext.BaseDirectory, "Assets", "lumi-icon.png"),
        };
        return candidates.FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException("Could not find Lumi's PNG asset for thumbnail churn.");
    }

    private void WriteJsonReport(MemoryStressReport report)
    {
        var primaryPath = ResolveOutputPath();
        var directory = Path.GetDirectoryName(primaryPath)
            ?? throw new InvalidOperationException($"The report path '{primaryPath}' has no directory.");
        Directory.CreateDirectory(directory);
        File.WriteAllText(primaryPath, report.ToJson());
        Console.WriteLine($"[memory] JSON report written to: {primaryPath}");

        var latestPath = Path.Combine(directory, "memory-report-latest.json");
        if (!string.Equals(primaryPath, latestPath, StringComparison.OrdinalIgnoreCase))
        {
            File.WriteAllText(latestPath, report.ToJson());
            Console.WriteLine($"[memory] Latest report copied to: {latestPath}");
        }
    }

    private string ResolveOutputPath()
    {
        if (!string.IsNullOrWhiteSpace(_options.OutputPath))
            return Path.GetFullPath(_options.OutputPath);

        var root = FindRepositoryRoot(Environment.CurrentDirectory)
            ?? FindRepositoryRoot(AppContext.BaseDirectory);
        var directory = root is null
            ? Path.Combine(Path.GetTempPath(), "Lumi-memory-stress")
            : Path.Combine(root, "diagnostics", "memory");
        var timestamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss");
        return Path.Combine(directory, $"memory-report-{timestamp}.json");
    }

    private static string? FindRepositoryRoot(string startPath)
    {
        var directory = new DirectoryInfo(startPath);
        while (directory is not null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, ".git"))
                || File.Exists(Path.Combine(directory.FullName, ".git")))
                return directory.FullName;
            directory = directory.Parent;
        }

        return null;
    }

    private void TryDeleteThumbnailDirectory()
    {
        try
        {
            if (Directory.Exists(_thumbnailDirectory))
                Directory.Delete(_thumbnailDirectory, recursive: true);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[memory] Could not remove temporary thumbnail directory: {ex.Message}");
        }
    }

    private static int TryGetHandleCount(Process process)
    {
        try
        {
            return process.HandleCount;
        }
        catch (PlatformNotSupportedException)
        {
            return 0;
        }
    }

    private static async Task SettleAsync(int quietMilliseconds)
    {
        await DrainAsync(DispatcherPriority.Background);
        if (quietMilliseconds > 0)
            await Task.Delay(quietMilliseconds);
        await DrainAsync(DispatcherPriority.Background);
    }

    private static async Task DrainAsync(DispatcherPriority priority)
        => await Dispatcher.UIThread.InvokeAsync(() => { }, priority);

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
        => OnUiAsync(() =>
        {
            action();
            return true;
        });

    private static Task OnUiAsync(Func<Task> func)
        => OnUiAsync(async () =>
        {
            await func().ConfigureAwait(true);
            return true;
        });

    private static double ToMiB(long bytes) => bytes / (1024d * 1024d);
}
#endif
