using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using StrataTheme.Controls;

namespace Lumi.Views.Controls;

public readonly record struct TranscriptTextContentDiagnosticsSnapshot(
    long InstanceCount,
    long MarkdownBranchCount,
    long PlainTextCount,
    long PlainTextCharacterCount)
{
    public double AveragePlainTextLength => PlainTextCount == 0
        ? 0
        : PlainTextCharacterCount / (double)PlainTextCount;

    public static TranscriptTextContentDiagnosticsSnapshot operator -(
        TranscriptTextContentDiagnosticsSnapshot after,
        TranscriptTextContentDiagnosticsSnapshot before) => new(
            after.InstanceCount - before.InstanceCount,
            after.MarkdownBranchCount - before.MarkdownBranchCount,
            after.PlainTextCount - before.PlainTextCount,
            after.PlainTextCharacterCount - before.PlainTextCharacterCount);
}

public sealed class TranscriptTextContent : ContentControl
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<TranscriptTextContent, string?>(nameof(Text));

    public static readonly StyledProperty<bool> PreferPlainTextProperty =
        AvaloniaProperty.Register<TranscriptTextContent, bool>(nameof(PreferPlainText));

    public static readonly StyledProperty<bool> RenderMarkdownWhileStreamingProperty =
        AvaloniaProperty.Register<TranscriptTextContent, bool>(nameof(RenderMarkdownWhileStreaming));
    public static readonly StyledProperty<IReadOnlyDictionary<string, string>?> InteractionStatesProperty =
        AvaloniaProperty.Register<TranscriptTextContent, IReadOnlyDictionary<string, string>?>(nameof(InteractionStates));
    public static readonly StyledProperty<bool> CanSubmitInteractionsProperty =
        AvaloniaProperty.Register<TranscriptTextContent, bool>(nameof(CanSubmitInteractions));

    private static long _diagnosticInstanceCount;
    private static long _diagnosticMarkdownBranchCount;
    private static long _diagnosticPlainTextCount;
    private static long _diagnosticPlainTextCharacterCount;

    static TranscriptTextContent()
    {
        TextProperty.Changed.AddClassHandler<TranscriptTextContent>((control, _) => control.UpdateContent());
        PreferPlainTextProperty.Changed.AddClassHandler<TranscriptTextContent>((control, _) => control.UpdateContent());
        RenderMarkdownWhileStreamingProperty.Changed.AddClassHandler<TranscriptTextContent>((control, _) => control.UpdateContent());
        InteractionStatesProperty.Changed.AddClassHandler<TranscriptTextContent>((control, _) => control.UpdateInteractions());
        CanSubmitInteractionsProperty.Changed.AddClassHandler<TranscriptTextContent>((control, _) => control.UpdateInteractions());
    }

    public TranscriptTextContent()
    {
        System.Threading.Interlocked.Increment(ref _diagnosticInstanceCount);
    }

    // A compiled Text binding may first produce its renderer as the view attaches.
    internal bool PrepareFirstGroupOnly
    {
        get;
        set
        {
            field = value;
            if (Content is StrataMarkdown markdown) markdown.PrepareFirstGroupOnly = value;
        }
    }

    // A markdown tree owns its links, interactions, local scroll positions and images.
    // Keep the surrounding message template, never that state, for another message.
    internal void ReleaseMessageContent()
    {
        if (Content is StrataMarkdown) Content = null;
    }

    internal void EnsureMessageContent()
    {
        // Identical text in the next message doesn't produce a property change.
        if (Content is null && !string.IsNullOrEmpty(Text)) UpdateContent();
    }

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public bool PreferPlainText
    {
        get => GetValue(PreferPlainTextProperty);
        set => SetValue(PreferPlainTextProperty, value);
    }

    public bool RenderMarkdownWhileStreaming
    {
        get => GetValue(RenderMarkdownWhileStreamingProperty);
        set => SetValue(RenderMarkdownWhileStreamingProperty, value);
    }

    public IReadOnlyDictionary<string, string>? InteractionStates { get => GetValue(InteractionStatesProperty); set => SetValue(InteractionStatesProperty, value); }
    public bool CanSubmitInteractions { get => GetValue(CanSubmitInteractionsProperty); set => SetValue(CanSubmitInteractionsProperty, value); }

    private void UpdateInteractions()
    {
        if (Content is not StrataMarkdown markdown) return;
        // Only an assistant answer owns live interactions. A fence in the user's own message or in
        // reasoning stays a local preview that never saves or submits.
        markdown.InteractionsHosted = DataContext is Lumi.ViewModels.AssistantMessageItem;
        markdown.InteractionStates = InteractionStates;
        markdown.CanSubmitInteractions = CanSubmitInteractions;
        markdown.InteractionLanguage = Lumi.Localization.Loc.Culture.Name;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        UpdateInteractions();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (DataContext is Lumi.ViewModels.AssistantMessageItem item)
            SetCurrentValue(InteractionStatesProperty, item.InteractionStates);
        UpdateInteractions();
    }

    public static TranscriptTextContentDiagnosticsSnapshot CaptureDiagnostics() => new(
        System.Threading.Interlocked.Read(ref _diagnosticInstanceCount),
        System.Threading.Interlocked.Read(ref _diagnosticMarkdownBranchCount),
        System.Threading.Interlocked.Read(ref _diagnosticPlainTextCount),
        System.Threading.Interlocked.Read(ref _diagnosticPlainTextCharacterCount));

    private void UpdateContent()
    {
        var text = Text ?? string.Empty;
        var direction = StrataTextDirectionDetector.DetectLeading(text)
                        ?? StrataTextDirectionDetector.Detect(text);

        if (Lumi.Services.TranscriptMarkdown.ShouldRender(text) && (!PreferPlainText || RenderMarkdownWhileStreaming))
        {
            System.Threading.Interlocked.Increment(ref _diagnosticMarkdownBranchCount);
            var markdown = Content as StrataMarkdown ?? new StrataMarkdown(virtualizedTranscript: true)
            {
                PrepareFirstGroupOnly = PrepareFirstGroupOnly,
                InteractionLanguage = Lumi.Localization.Loc.Culture.Name,
            };
            markdown.Markdown = text;
            // Set as a local value even when it matches: before the control is attached the inherited value
            // still reads LeftToRight, and an RTL window would otherwise flip English text once it attaches.
            markdown.FlowDirection = direction ?? FlowDirection.LeftToRight;
            if (!ReferenceEquals(Content, markdown))
            {
                Content = markdown;
                UpdateInteractions();
            }

            return;
        }

        var textDirection = direction ?? FlowDirection.LeftToRight;
        var targetAlignment = textDirection == FlowDirection.RightToLeft
            ? TextAlignment.Right
            : TextAlignment.Left;

        System.Threading.Interlocked.Add(ref _diagnosticPlainTextCharacterCount, text.Length);
        System.Threading.Interlocked.Increment(ref _diagnosticPlainTextCount);
        var block = Content as SelectableTextBlock ?? new SelectableTextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FontSize = 14,
            LineHeight = 21.3,
        };
        block.Text = text;
        block.FlowDirection = textDirection;
        if (block.TextAlignment != targetAlignment)
            block.TextAlignment = targetAlignment;
        if (!ReferenceEquals(Content, block))
        {
            ReleaseMessageContent();
            Content = block;
        }
    }
}
