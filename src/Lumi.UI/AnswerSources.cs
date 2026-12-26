using CommunityToolkit.Mvvm.ComponentModel;

namespace Lumi.UI;

/// <summary>Where an answer came from: a line naming the sites, opening onto the pages.</summary>
public sealed partial class AnswerSources(IReadOnlyList<IAnswerSource> sources) : ObservableObject
{
    public IReadOnlyList<IAnswerSource> Sources { get; } = sources;

    [ObservableProperty] private bool _isExpanded;
    public Action? Opened { get; init; }

    partial void OnIsExpandedChanged(bool value)
    {
        if (value)
            Opened?.Invoke();
    }

    /// <summary>"3 sources".</summary>
    public string Label { get; } = sources.Count == 1
        ? UIText.Lookup("Sources_One")
        : UIText.Format("Sources_N", sources.Count);

    /// <summary>The first sites, beside the label.</summary>
    public string? Domains { get; } = WebSite.Summarize(sources.Select(static source => source.Domain));
}
