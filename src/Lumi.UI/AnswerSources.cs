namespace Lumi.UI;

/// <summary>Where an answer came from: a line naming the sites, opening onto the pages.</summary>
public sealed class AnswerSources(IReadOnlyList<IAnswerSource> sources)
{
    public IReadOnlyList<IAnswerSource> Sources { get; } = sources;

    /// <summary>"3 sources".</summary>
    public string Label { get; } = sources.Count == 1
        ? UIText.Lookup("Sources_One")
        : string.Format(UIText.Lookup("Sources_N"), sources.Count);

    /// <summary>The first sites, beside the label.</summary>
    public string? Domains { get; } = WebSite.Summarize(sources.Select(static source => source.Domain));
}
