using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Lumi.Mobile.ViewModels;
using StrataTheme.Controls;

namespace Lumi.Mobile.Views;

// Use the desktop transcript's inline path: measure the text on the first layout,
// without an empty card first, and defer syntax colouring rather than the text.
internal sealed class TranscriptMarkdown() : StrataMarkdown(virtualizedTranscript: true)
{
    protected override Type StyleKeyOverride => typeof(StrataMarkdown);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (DataContext is AssistantItemViewModel { IsStreaming: false })
            this.FindAncestorOfType<TranscriptTurnView>()?.PrepareAnswer(this);
        base.OnAttachedToVisualTree(e);
    }
}

public sealed class AnswerViewportPanel : StackPanel
{
    private AssistantItemViewModel? _answer;
    private Rect _viewport;

    public AnswerViewportPanel()
    {
        EffectiveViewportChanged += (_, e) =>
        {
            _viewport = e.EffectiveViewport;
            UpdateDemand();
        };
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _answer?.SetInlineImageDemand(false);
        _answer = DataContext as AssistantItemViewModel;
        UpdateDemand();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _viewport = default;
        _answer?.SetInlineImageDemand(false);
        base.OnDetachedFromVisualTree(e);
    }

    private void UpdateDemand() =>
        _answer?.SetInlineImageDemand(_viewport.Width > 0 && _viewport.Height > 0
                                      && _viewport.Intersects(new Rect(Bounds.Size)));
}
