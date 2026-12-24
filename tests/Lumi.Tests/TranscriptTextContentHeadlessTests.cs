using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Models;
using Lumi.ViewModels;
using Lumi.Views;
using Lumi.Views.Controls;
using StrataTheme.Animation;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class TranscriptTextContentHeadlessTests
{
    [Fact]
    public async Task OpeningRichTurn_KeepsItsPreparedPrefixAcrossACompletionAndPublishesOnlyTheWholeTurn()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            var answer = new AssistantMessageItem(new(new ChatMessage
            {
                Role = "assistant",
                Content = "**Summary**\n\n| Count |\n| --- |\n| 42 |\n\n```csharp\nreturn 42;\n```"
            }), false);
            var turn = new TranscriptTurn("report") { Items = { answer } };
            var row = new TranscriptTurnControl { IsPreparing = true, Turn = turn, DataContext = turn };
            foreach (var template in new ChatView().DataTemplates) row.DataTemplates.Add(template);
            var window = new Window { Width = 700, Height = 600, Content = new StackPanel { Children = { row } } };
            var constraint = new Avalonia.Size(window.Width, double.PositiveInfinity);
            window.Show();
            try
            {
                row.PrepareNext(constraint);
                var bubble = Assert.Single(row.GetVisualDescendants().OfType<StrataChatMessage>());
                var summary = Assert.Single(bubble.GetVisualDescendants().OfType<SelectableTextBlock>());
                Assert.Contains("Summary", summary.Inlines?.Text);
                Assert.False(row.ShowsContent);
                turn.Items.Add(new TurnModelItem("Model"));
                row.PrepareNext(constraint);
                Assert.Contains(row.GetVisualDescendants().OfType<Border>(), b => b.Classes.Contains("strata-md-table"));
                Assert.Empty(row.GetVisualDescendants().OfType<StrataCodeBlock>());
                Assert.False(row.ShowsContent);
                row.PrepareNext(constraint);
                Assert.Equal("return 42;", Assert.Single(row.GetVisualDescendants().OfType<StrataCodeBlock>()).Text);
                Assert.False(row.ShowsContent);
                row.PrepareNext(constraint);
                Assert.True(row.ShowsContent);
                Assert.Same(bubble, Assert.Single(row.GetVisualDescendants().OfType<StrataChatMessage>()));
                Assert.True(summary.IsAttachedToVisualTree());
                var height = row.DesiredSize.Height;
                window.UpdateLayout();
                Assert.Equal(height, row.DesiredSize.Height);

                var updated = new AssistantMessageItem(new(new ChatMessage
                {
                    Role = "assistant", Content = "## Other\n\n```csharp\nreturn 17;\n```"
                }), false);
                var next = new TranscriptTurn("next") { Items = { updated } };
                Assert.True(row.TryRebind(next, prepare: true));
                row.PrepareNext(constraint);
                Assert.False(row.ShowsContent);
                Assert.False(row.TryRebind(turn));
                Assert.False(summary.IsAttachedToVisualTree());
                row.PrepareNext(constraint);
                Assert.True(row.ShowsContent);
                Assert.Equal("return 17;", Assert.Single(row.GetVisualDescendants().OfType<StrataCodeBlock>()).Text);
                Assert.Same(updated, bubble.DataContext);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstMeasureAfterTransfer_UsesTheNewBodyRatherThanTheOutgoingHeight(bool markdown)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            TranscriptTurn Answer(string text)
            {
                var source = new ChatMessageViewModel(new ChatMessage { Role = "assistant", Content = text });
                return new(source.Message.Id.ToString()) { Items = { new AssistantMessageItem(source, false) } };
            }

            var first = Answer(markdown ? "**First**" : "First");
            var row = new TranscriptTurnControl { Turn = first, DataContext = first };
            foreach (var template in new ChatView().DataTemplates) row.DataTemplates.Add(template);
            var window = new Window { Width = 700, Height = 600, Content = new StackPanel { Children = { row } } };
            var constraint = new Avalonia.Size(window.Width, double.PositiveInfinity);
            window.Show();
            try
            {
                window.UpdateLayout();
                row.Measure(constraint);
                var original = row.DesiredSize.Height;
                var next = Answer(string.Join('\n', Enumerable.Repeat(markdown ? "- **New**" : "New", 14)));
                Assert.True(row.TryRebind(next));
                row.Measure(constraint);
                var tall = row.DesiredSize.Height;
                Assert.True(tall > original + 200, $"Expected 14 lines, got {tall} DIP (was {original}).");
                window.UpdateLayout();
                Assert.Equal(tall, row.DesiredSize.Height);
                Assert.True(row.TryRebind(first));
                row.Measure(constraint);
                Assert.Equal(original, row.DesiredSize.Height);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task TransferringAnAnswer_NeverMovesAnOpenSourcesCardOrItsLinks()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            static TranscriptTurn Answer(string title, bool hasSources)
            {
                var message = new ChatMessage { Role = "assistant", Content = title };
                if (hasSources) message.Sources.Add(new SearchSource { Title = title, Url = "https://example.com/" + title });
                var item = new AssistantMessageItem(new(message), false);
                item.RefreshSources();
                return new(title) { Items = { item } };
            }

            var first = Answer("First", true);
            var plain = Answer("Plain", false);
            var other = Answer("Other", true);
            var row = new TranscriptTurnControl { Turn = first, DataContext = first };
            foreach (var template in new ChatView().DataTemplates) row.DataTemplates.Add(template);
            var window = new Window { Width = 700, Height = 500, Content = row };
            window.Show();
            try
            {
                window.UpdateLayout();
                var sources = Assert.Single(row.GetVisualDescendants().OfType<StrataThink>());
                sources.IsExpanded = true;
                window.UpdateLayout();
                Assert.False(row.TryRebind(plain));
                sources.IsExpanded = false;
                Assert.False(row.TryRebind(other));
                Assert.True(row.TryRebind(plain));
                window.UpdateLayout();
                Assert.False(sources.IsAttachedToVisualTree());
                Assert.True(row.TryRebind(other));
                window.UpdateLayout();
                var changed = Assert.Single(row.GetVisualDescendants().OfType<StrataThink>());
                Assert.NotSame(sources, changed);
                Assert.False(changed.IsExpanded);
                Assert.Same(other.Items[0], changed.DataContext);
                changed.IsExpanded = true;
                window.UpdateLayout();
                Assert.Contains(changed.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Other");
                Assert.DoesNotContain(changed.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "First");
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task TransferredAnswer_KeepsTheBubbleButNotTheOldMarkupOrBindings()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            const string markdown = "**Same answer**\n\n```checklist\n{\"id\":\"pack\",\"title\":\"Pack\",\"items\":[{\"id\":\"a\",\"label\":\"Passport\"}]}\n```";
            static AssistantMessageItem Answer(string text, string state) => new(new ChatMessageViewModel(
                new ChatMessage { Role = "assistant", Content = text, InteractionStates = new() { ["pack"] = state } }), false);
            var first = Answer(markdown, "first");
            var second = Answer(markdown, "second");
            var original = new TranscriptTurn("first") { Items = { first } };
            var reasoning = new ReasoningItem(new(new ChatMessage { Role = "reasoning", Content = "Why" }), false);
            var caption = new TurnModelItem("Second model") { IsItemVisible = false };
            var next = new TranscriptTurn("second") { Items = { reasoning, second, caption } };
            var row = new TranscriptTurnControl { Turn = original, DataContext = original };
            foreach (var template in new ChatView().DataTemplates) row.DataTemplates.Add(template);
            var window = new Window { Width = 700, Height = 600, Content = row };
            window.Show();
            try
            {
                window.UpdateLayout();
                var bubble = Assert.Single(row.GetVisualDescendants().OfType<StrataChatMessage>());
                var detached = false;
                bubble.DetachedFromVisualTree += (_, _) => detached = true;
                var body = Assert.Single(bubble.GetVisualDescendants().OfType<TranscriptTextContent>());
                var renderer = Assert.IsType<StrataMarkdown>(body.Content);
                var oldBlock = Assert.Single(renderer.GetVisualDescendants().OfType<StrataInteractiveBlock>());
                Assert.Same(first.InteractionStates, renderer.InteractionStates);
                second.IsStreaming = true;
                Assert.False(row.TryRebind(next));
                second.IsStreaming = false;
                SlideFadeEntrance.PlayComposited(bubble);
                Assert.False(row.TryRebind(next));
                SlideFadeEntrance.StopComposited(bubble);
                Assert.True(row.TryRebind(next));
                window.UpdateLayout();
                Assert.False(detached);
                Assert.False(original.IsViewportActive);
                Assert.True(next.IsViewportActive);
                Assert.Same(second, bubble.DataContext);
                Assert.Same(second, TranscriptTurnControl.GetHostedItem(bubble));
                var fresh = Assert.IsType<StrataMarkdown>(body.Content);
                Assert.NotSame(renderer, fresh);
                Assert.False(oldBlock.IsAttachedToVisualTree());
                Assert.NotSame(oldBlock, Assert.Single(fresh.GetVisualDescendants().OfType<StrataInteractiveBlock>()));
                Assert.Same(second.InteractionStates, fresh.InteractionStates);
                first.Content = "Stale data";
                first.IsItemVisible = false;
                original.Items.Clear();
                Assert.True(bubble.IsVisible);
                Assert.Equal(markdown, body.Text);
                Assert.Same(fresh, body.Content);
                Assert.False(row.Children[^1].IsVisible);
                caption.IsItemVisible = true;
                Assert.True(row.Children[^1].IsVisible);
                var last = new TranscriptTurn("third") { Items = { Answer("Plain text", "third") } };
                reasoning.IsExpanded = true;
                Assert.False(row.TryRebind(last));
                reasoning.IsExpanded = false;
                Assert.True(row.TryRebind(last));
                window.UpdateLayout();
                Assert.Same(bubble, Assert.Single(row.Children));
                Assert.Equal("Plain text", Assert.IsType<SelectableTextBlock>(body.Content).Text);
                Assert.False(detached);
                var user = new UserMessageItem(new(new ChatMessage { Role = "user", Content = "Hi" }), false);
                Assert.False(row.TryRebind(new TranscriptTurn("user") { Items = { user } }));
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("הרץ dotnet run --project SomeVeryLongProjectName", FlowDirection.RightToLeft)]
    [InlineData("شغل dotnet run --project SomeVeryLongProjectName", FlowDirection.RightToLeft)]
    [InlineData("Run שלום עולם בדיקה ארוכה בעברית", FlowDirection.LeftToRight)]
    public async Task PlainAndMarkdownTranscriptText_UseTheSameLeadingDirection(
        string text, FlowDirection expected)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            var control = new TranscriptTextContent { Text = text };
            var window = new Window
            {
                Width = 500,
                Height = 200,
                Content = new StrataChatMessage { Content = control },
            };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var plain = Assert.IsType<SelectableTextBlock>(control.Content);
                Assert.Equal(expected, plain.FlowDirection);
                Assert.Equal(expected == FlowDirection.RightToLeft ? TextAlignment.Right : TextAlignment.Left,
                    plain.TextAlignment);

                control.Text = "**" + text + "**";
                Assert.Equal(expected, Assert.IsType<StrataMarkdown>(control.Content).FlowDirection);

                control.PreferPlainText = true;
                Assert.Equal(expected, Assert.IsType<SelectableTextBlock>(control.Content).FlowDirection);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AMessageWithOnlyAList_ShowsItsBullets()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            var control = new TranscriptTextContent { Text = "Shopping:\n- milk\n- eggs" };
            var window = new Window { Width = 500, Height = 220, Content = control };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var block = Assert.Single(control.GetVisualDescendants().OfType<SelectableTextBlock>());
                Assert.Equal("Shopping:\n\n• milk\n• eggs", StrataTextSelection.GetSelectableText(block).ReplaceLineEndings("\n"));
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task QuoteWithoutSpace_RendersTheCopyAction()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            var control = new TranscriptTextContent { Text = ">Hi team,\n>Thanks for reviewing." };
            var window = new Window { Width = 500, Height = 220, Content = control };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                Assert.Single(control.GetVisualDescendants().OfType<Button>(),
                    button => button.Name == "PART_CopyQuoteButton");
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task StreamingMarkdown_UsesSelectablePlainTextUntilStreamingEnds()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            var control = new TranscriptTextContent
            {
                Text = "## Heading\n\n- item",
                PreferPlainText = true
            };

            var plainText = Assert.IsType<SelectableTextBlock>(control.Content);
            Assert.Equal(control.Text, plainText.Text);

            control.PreferPlainText = false;

            var markdown = Assert.IsType<StrataMarkdown>(control.Content);
            Assert.Equal(control.Text, markdown.Markdown);

            await Task.Delay(80);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task OnlyAssistantAnswersHostLiveInteractions()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(() =>
        {
            const string fence = "```checklist\n{\"id\":\"pack\",\"title\":\"Pack\",\"items\":[{\"id\":\"a\",\"label\":\"Passport\"}]}\n```";
            var quoted = new TranscriptTextContent { Text = fence };
            var answer = new TranscriptTextContent
            {
                Text = fence,
                DataContext = new AssistantMessageItem(
                    new ChatMessageViewModel(new ChatMessage { Role = "assistant", Content = fence }), showTimestamps: false)
            };
            var window = new Window { Width = 640, Height = 480, Content = new StackPanel { Children = { quoted, answer } } };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                Assert.False(Assert.IsType<StrataMarkdown>(quoted.Content).InteractionsHosted);
                Assert.True(Assert.IsType<StrataMarkdown>(answer.Content).InteractionsHosted);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task StreamingReasoningMarkdown_CanRenderMarkdownWhenEnabled()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(() =>
        {
            var control = new TranscriptTextContent
            {
                Text = "## Heading\n\n- item",
                PreferPlainText = true,
                RenderMarkdownWhileStreaming = true
            };

            Assert.IsType<StrataMarkdown>(control.Content);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task StreamingMarkdown_HeadingFollowedByBody_PreservesBlockFormatting()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            StrataMarkdown.ResetDiagnostics();

            var markdown = new StrataMarkdown
            {
                Markdown = "## Heading",
                IsInline = true
            };

            var window = new Window
            {
                Width = 640,
                Height = 360,
                Content = markdown
            };

            window.Show();
            await Task.Delay(80);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

            markdown.Markdown = "## Heading\n\nBody text";

            await Task.Delay(100);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

            var textBlock = Assert.Single(markdown.GetVisualDescendants().OfType<SelectableTextBlock>());
            var inlines = textBlock.Inlines;
            Assert.NotNull(inlines);
            var heading = Assert.Single(inlines.OfType<Run>(), run => run.Text == "Heading");
            var body = Assert.Single(inlines.OfType<Run>(), run => run.Text == "Body text");

            var headingIndex = inlines.IndexOf(heading);
            var bodyIndex = inlines.IndexOf(body);
            Assert.True(bodyIndex > headingIndex);
            Assert.Contains(inlines.Skip(headingIndex + 1).Take(bodyIndex - headingIndex - 1),
                inline => inline is LineBreak);
            Assert.True(heading.FontSize > body.FontSize);
            Assert.Equal(FontWeight.SemiBold, heading.FontWeight);
            Assert.Equal(FontWeight.Normal, body.FontWeight);
            Assert.True(StrataMarkdown.CaptureDiagnostics().IncrementalParseCount > 0);

            window.Close();
        }, CancellationToken.None);
    }

    [Fact]
    public async Task AssistantTemplate_RendersMarkdownWhileStreaming()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            var chatView = new ChatView();
            var assistantMessage = new ChatMessage
            {
                Role = "assistant",
                Content = "## Heading\n\nBody text",
                IsStreaming = true
            };

            var assistantItem = new AssistantMessageItem(new ChatMessageViewModel(assistantMessage), showTimestamps: false);
            var template = chatView.DataTemplates.FirstOrDefault(candidate => candidate.Match(assistantItem));

            Assert.NotNull(template);

            var control = Assert.IsAssignableFrom<Control>(template!.Build(assistantItem));
            control.DataContext = assistantItem;
            var window = new Window
            {
                Width = 640,
                Height = 360,
                Content = control
            };

            window.Show();
            await Task.Delay(80);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

            var textContent = control.GetVisualDescendants().OfType<TranscriptTextContent>().Single();

            Assert.True(textContent.PreferPlainText);
            Assert.True(textContent.RenderMarkdownWhileStreaming);
            Assert.IsType<StrataMarkdown>(textContent.Content);

            window.Close();
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReasoningTemplate_RendersMarkdownWhileStreamingAndCapsLongContent(bool subagent)
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            UserControl host = subagent ? new SubagentRunView() : new ChatView();
            var reasoningMessage = new ChatMessage
            {
                Role = "reasoning",
                Content = "**Reasoning**\n\n- first\n- second",
                IsStreaming = true
            };

            var reasoningItem = new ReasoningItem(new ChatMessageViewModel(reasoningMessage), expandWhileStreaming: true);
            var template = host.DataTemplates.FirstOrDefault(candidate => candidate.Match(reasoningItem));

            Assert.NotNull(template);

            var control = Assert.IsAssignableFrom<Control>(template!.Build(reasoningItem));
            control.DataContext = reasoningItem;
            var window = new Window
            {
                Width = 640,
                Height = 360,
                Content = new StackPanel { Children = { control } }
            };

            window.Show();
            await Task.Delay(80);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

            var textContent = control.GetVisualDescendants().OfType<TranscriptTextContent>().Single();

            Assert.True(textContent.PreferPlainText);
            Assert.True(textContent.RenderMarkdownWhileStreaming);
            Assert.IsType<StrataMarkdown>(textContent.Content);

            var think = Assert.IsType<StrataThink>(control);
            var contentScrollViewer = Assert.Single(think.GetVisualDescendants().OfType<ScrollViewer>());
            Assert.Equal(240, think.MaxContentHeight);
            Assert.InRange(contentScrollViewer.Bounds.Height, 1, 239);

            reasoningItem.Content = string.Join("\n\n", Enumerable.Range(1, 40)
                .Select(index => $"**Step {index}:** Review the evidence before choosing the next action."));
            await Task.Delay(450);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            window.UpdateLayout();

            Assert.Equal(240, contentScrollViewer.Bounds.Height, precision: 1);
            Assert.True(contentScrollViewer.Extent.Height > contentScrollViewer.Viewport.Height);
            var pill = think.GetVisualDescendants().OfType<Border>()
                .Single(control => control.Name == "PART_Pill");
            Assert.InRange(pill.Bounds.Height, 240, 300);

            reasoningItem.IsActive = false;
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            window.UpdateLayout();
            Assert.Equal(240, contentScrollViewer.Bounds.Height, precision: 1);

            window.Close();
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(@"Tes chiffres mesurent l'IC total de généralisation ($\sqrt{\sigma^2_Q/N + \sigma^2_E/(N\cdot k)}$). Le plancher de ±3,0 pts vient de la taille finie du benchmark (349 questions), pas d'un plafonnement de la consistance des runs.", true)]
    [InlineData(@"Inline parenthesis math \(E = mc^2\) in prose.", true)]
    [InlineData("Display equation:\n\n$$\n\\sum_{i=1}^{n} x_i\n$$", true)]
    [InlineData(@"Bracket equation: \[\int_0^1 x^2\,dx = \frac{1}{3}\]", true)]
    [InlineData("What is $x$?", true)]
    [InlineData(@"What is \(x\)?", true)]
    [InlineData("The ticket costs $5 to $10 per seat.", false)]
    [InlineData(@"Look in C:\Users\jesama\source\repos for logs.", false)]
    [InlineData(@"Copy \\srv1\c$\temp\a.txt to \\srv2\c$\temp\a.txt.", false)]
    [InlineData("Plain sentence without markdown or math.", false)]
    [InlineData("- first\n- second", true)]
    [InlineData("1. first\n2. second", true)]
    public void TranscriptMarkdown_DetectsListsAndMathWithoutCurrencyOrPathFalsePositives(string text, bool expected)
    {
        Assert.Equal(expected, Lumi.Services.TranscriptMarkdown.ShouldRender(text));
    }

    [Fact]
    public async Task TranscriptTextContent_RendersInlineAndDisplayLatexMathAsStrataMarkdown()
    {
        using var session = HeadlessTestSession.Start();

        await session.Dispatch(async () =>
        {
            const string inlineFormulaPrompt =
                @"Tes chiffres mesurent l'IC total de généralisation ($\sqrt{\sigma^2_Q/N + \sigma^2_E/(N\cdot k)}$). Le plancher de ±3,0 pts vient de la taille finie du benchmark (349 questions), pas d'un plafonnement de la consistance des runs.";

            var inlineHost = new TranscriptTextContent
            {
                Text = inlineFormulaPrompt
            };
            var displayHost = new TranscriptTextContent
            {
                Text = "Résultat :\n\n$$\n\\sigma = \\sqrt{\\frac{\\sigma_Q^2}{N} + \\frac{\\sigma_E^2}{N \\cdot k}}\n$$",
                PreferPlainText = true,
                RenderMarkdownWhileStreaming = true
            };

            var window = new Window
            {
                Width = 680,
                Height = 480,
                Content = new StackPanel { Children = { inlineHost, displayHost } }
            };

            window.Show();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            window.UpdateLayout();

            try
            {
                var inlineMd = Assert.IsType<StrataMarkdown>(inlineHost.Content);
                var inlineTextBlock = Assert.Single(inlineMd.GetVisualDescendants().OfType<SelectableTextBlock>());
                Assert.NotNull(inlineTextBlock.Inlines);
                Assert.Contains(inlineTextBlock.Inlines!, inline => inline is InlineUIContainer);
                Assert.DoesNotContain(@"\sqrt", inlineTextBlock.Inlines!.Text ?? string.Empty);

                var displayMd = Assert.IsType<StrataMarkdown>(displayHost.Content);
                var displayMath = Assert.Single(displayMd.GetVisualDescendants().OfType<StrataMath>());
                Assert.True(displayMath.DisplayMode);
                Assert.Contains(@"\sqrt", displayMath.Latex);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }
}
