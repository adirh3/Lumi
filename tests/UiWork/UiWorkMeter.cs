using System.Diagnostics;
using Avalonia;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.Diagnostics;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace Lumi.Tests.UiWork;

/// <summary>Counts completed Avalonia operations on this UI thread, not their instrumented durations.</summary>
internal sealed class UiWorkMeter : IDisposable
{
    private readonly int _thread = Environment.CurrentManagedThreadId;
    private readonly ActivityListener _listener;
    private readonly Dictionary<Layoutable, int> _attachedMeasures = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Style, Rule> _rules = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Selector> _evaluated = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Selector> _active = new(ReferenceEqualityComparer.Instance);
    private int _resources;
    private int _arranges;
    private int _detachedMeasures;

    public UiWorkMeter()
    {
        if (!AppContext.TryGetSwitch("Avalonia.Diagnostics.Diagnostic.IsEnabled", out var enabled) || !enabled)
            throw new InvalidOperationException("Enable Avalonia diagnostics before starting the UI work test host.");

        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Avalonia.Diagnostic.Source",
            Sample = (ref ActivityCreationOptions<ActivityContext> options) => Sample(options.Name),
            SampleUsingParentId = (ref ActivityCreationOptions<string> options) => Sample(options.Name),
            ActivityStopped = Record
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public int Checks => _rules.Values.Sum(r => r.Checks);

    public (int Checks, int Rejected, int Conditional) CountsFor(Style style)
    {
        var rule = _rules[style];
        return (rule.Checks, rule.Rejected, rule.Conditional);
    }

    public bool ObservedInactiveOnly(Style style) =>
        style.Selector is { } selector && _evaluated.Contains(selector) && !_active.Contains(selector);

    public void Dispose() => _listener.Dispose();

    private ActivitySamplingResult Sample(string name) =>
        Environment.CurrentManagedThreadId == _thread &&
        name is "Avalonia.AttachingStyle" or "Avalonia.EvaluatingStyle" or "Avalonia.MeasuringLayoutable" or
            "Avalonia.ArrangingLayoutable" or "Avalonia.FindingResource"
            ? ActivitySamplingResult.AllData
            : ActivitySamplingResult.None;

    private void Record(Activity activity)
    {
        if (Environment.CurrentManagedThreadId != _thread)
            return;
        switch (activity.OperationName)
        {
            case "Avalonia.AttachingStyle":
                // ControlTheme attachment and styles without selectors aren't selector checks.
                var source = activity.GetTagItem("Style") ?? throw new InvalidOperationException("Missing Avalonia style.");
                if (source is not Style { Selector: not null } style)
                    return;
                if (!_rules.TryGetValue(style, out var rule))
                    _rules.Add(style, rule = new Rule());
                rule.Checks++;
                // The tagged selector result is an internal Avalonia enum.
                switch (activity.GetTagItem("SelectorResult")?.ToString())
                {
                    case "NeverThisType":
                    case "NeverThisInstance":
                        rule.Rejected++;
                        break;
                    case "Sometimes":
                        rule.Conditional++;
                        break;
                    case "AlwaysThisInstance":
                    case "AlwaysThisType":
                        break;
                    default:
                        throw new InvalidOperationException("Missing or unknown Avalonia selector result.");
                }
                break;
            case "Avalonia.EvaluatingStyle":
                if (activity.GetTagItem("Selector") is Selector selector)
                {
                    if (activity.GetTagItem("IsActive") is not bool active)
                        throw new InvalidOperationException("Missing Avalonia style activation result.");
                    _evaluated.Add(selector);
                    if (active)
                        _active.Add(selector);
                }
                break;
            case "Avalonia.MeasuringLayoutable":
                var control = activity.GetTagItem("Control") as Layoutable
                    ?? throw new InvalidOperationException("Missing Avalonia measure target.");
                // A detached text sizing probe can be reused for many strings. Count that work,
                // but don't let it mask a layout loop on a control in the window.
                if (control.IsAttachedToVisualTree())
                    _attachedMeasures[control] = _attachedMeasures.GetValueOrDefault(control) + 1;
                else
                    _detachedMeasures++;
                break;
            case "Avalonia.ArrangingLayoutable":
                _arranges++;
                break;
            case "Avalonia.FindingResource":
                _resources++;
                break;
        }
    }

    // Resolve source locations only after measurement. Walking the application sheets is not part of the action.
    public UiWorkSample Snapshot(string scenario, bool retained = false)
    {
        var application = new HashSet<IStyle>(ReferenceEqualityComparer.Instance);
        Visit(Application.Current!.Styles);
        var rules = _rules.Select(pair =>
        {
            var source = XamlSourceInfo.GetXamlSourceInfo(pair.Key);
            return new
            {
                Style = pair.Key, Counts = pair.Value, Global = application.Contains(pair.Key),
                File = SourceFile(source?.SourceUri), Line = source?.LineNumber
            };
        }).ToArray();
        var globals = rules.Where(r => r.Global).ToArray();
        if (_attachedMeasures.Count == 0 || _arranges == 0 ||
            (!retained && (_resources == 0 || globals.Length == 0 || !rules.Any(r => r.File != null))))
            throw new InvalidOperationException($"{scenario}: incomplete UI work trace. Check Avalonia diagnostics and XAML source info.");

        var hottest = _attachedMeasures.MaxBy(p => p.Value);
        var counts = new Dictionary<string, int>
        {
            ["appSelectors"] = globals.Length,
            ["checks"] = Checks,
            ["conditional"] = _rules.Values.Sum(r => r.Conditional),
            ["resources"] = _resources,
            ["measures"] = _attachedMeasures.Values.Sum() + _detachedMeasures,
            ["arranges"] = _arranges,
            ["maxAttachedMeasures"] = hottest.Value
        };
        var sheets = rules.GroupBy(r => r.File ?? "(no source)").Select(group => new
        {
            File = group.Key,
            Checks = group.Sum(r => r.Counts.Checks),
            AppChecks = group.Where(r => r.Global).Sum(r => r.Counts.Checks),
            Rejected = group.Sum(r => r.Counts.Rejected),
            Conditional = group.Sum(r => r.Counts.Conditional),
            Example = group.OrderByDescending(r => r.Counts.Checks).ThenBy(r => r.Line)
                .Select(r => new { r.Line, Selector = r.Style.ToString() }).First()
        }).OrderByDescending(s => s.Checks).ThenBy(s => s.File, StringComparer.Ordinal).ToArray();
        var inactive = rules.Where(r => r.Counts.Conditional > 0 && ObservedInactiveOnly(r.Style))
            .Select(r => new { r.File, r.Line, Selector = r.Style.ToString(), r.Counts.Conditional })
            .OrderByDescending(r => r.Conditional).ThenBy(r => r.Selector, StringComparer.Ordinal).Take(5).ToArray();
        return new UiWorkSample(scenario, counts, new
        {
            AppChecks = globals.Sum(r => r.Counts.Checks),
            DetachedMeasures = _detachedMeasures,
            MostMeasured = hottest.Key.GetType().Name + (hottest.Key.Name is { } name ? "#" + name : ""),
            Sheets = sheets, Inactive = inactive
        });

        void Visit(IStyle style)
        {
            if (application.Add(style))
                foreach (var child in style.Children)
                    Visit(child);
        }
    }

    private static string? SourceFile(Uri? uri)
    {
        if (uri is null)
            return null;
        // XamlSourceInfo contains the build machine's absolute path. Keep the project, not the machine.
        var path = uri.LocalPath.Replace('\\', '/');
        var index = path.LastIndexOf("/src/", StringComparison.OrdinalIgnoreCase);
        return index >= 0 ? path[(index + 5)..] : Path.GetFileName(path);
    }

    private sealed class Rule
    {
        public int Checks;
        public int Rejected;
        public int Conditional;
    }
}
