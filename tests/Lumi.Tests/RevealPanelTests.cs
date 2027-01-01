using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Views.Controls;
using Xunit;

namespace Lumi.Tests;

/// <summary>The motion a job wake's details open and fold with, as a "worked for" row's do.</summary>
[Collection("Headless UI")]
public sealed class RevealPanelTests
{
    [Fact]
    public async Task OffScreenChangesApplyAtOnce()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            var panel = new RevealPanel { Child = new Border { Width = 200, Height = 120 } };
            Assert.False(panel.IsVisible);
            Assert.Equal(0, panel.Reveal);

            panel.IsOpen = true;
            Assert.True(panel.IsVisible);
            Assert.Equal(1, panel.Reveal);
            Assert.Equal(1, panel.Opacity);
            panel.Measure(new Size(400, double.PositiveInfinity));
            Assert.Equal(120, panel.DesiredSize.Height);

            panel.IsOpen = false;
            Assert.False(panel.IsVisible);
            Assert.Equal(0, panel.Reveal);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task WhatItOpensOntoIsBuiltAtTheFirstOpening()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            var built = 0;
            var panel = new RevealPanel
            {
                Part = new Func<IServiceProvider?, object?>(_ => new TemplateResult<Control>(new Border { Tag = ++built }, new NameScope()))
            };
            Assert.Null(panel.Child);

            panel.IsOpen = true;
            var content = panel.Child;
            Assert.NotNull(content);
            panel.IsOpen = false;
            panel.IsOpen = true;
            Assert.Same(content, panel.Child);
            Assert.Equal(1, built);
        }, CancellationToken.None);
    }

    /// <summary>Such as a message's files, whether it has them from the start or not.</summary>
    [Fact]
    public async Task APartFewRowsHaveIsBuiltOnceARowHasIt()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            object? Files() => new Func<IServiceProvider?, object?>(_ => new TemplateResult<Control>(new Border(), new NameScope()));
            var part = new OptionalPart { Part = Files() };
            var fromTheStart = new OptionalPart { IsWanted = true, Part = Files() };
            var window = new Window { Content = new StackPanel { Children = { part, fromTheStart } } };
            try
            {
                Assert.Null(part.Child);
                Assert.False(part.IsVisible);

                part.IsWanted = true;
                var files = part.Child;
                Assert.NotNull(files);
                Assert.True(part.IsVisible);

                part.IsWanted = false;
                Assert.False(part.IsVisible);
                part.IsWanted = true;
                Assert.Same(files, part.Child);

                Assert.NotNull(fromTheStart.Child);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    /// <summary>A row gets its data just before it joins the page. A part built in between would never find that page.</summary>
    [Fact]
    public async Task APartARowHasFromTheStartFindsThePageAroundIt()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            object? PageName() => new Func<IServiceProvider?, object?>(_ => new TemplateResult<Control>(new TextBlock
            {
                [!TextBlock.TextProperty] = new Binding(nameof(Control.Tag))
                {
                    // What $parent[UserControl] is in XAML.
                    RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor) { AncestorType = typeof(UserControl), Tree = TreeType.Logical }
                }
            }, new NameScope()));
            var rows = new ItemsControl
            {
                ItemsSource = new[] { true },
                ItemTemplate = new FuncDataTemplate<bool>((_, _) => new Border
                {
                    Child = new OptionalPart { [!OptionalPart.IsWantedProperty] = new Binding(), Part = PageName() }
                })
            };
            var window = new Window { Content = new UserControl { Tag = "Jobs", Content = rows } };
            window.Show();
            try
            {
                Pump(window);
                Assert.Equal("Jobs", Assert.Single(rows.GetVisualDescendants().OfType<TextBlock>()).Text);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task OnScreenChangesMoveUntilSettledUnlessMotionIsOff()
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(() =>
        {
            var content = new Border { Width = 200, Height = 120 };
            var panel = new RevealPanel { Child = content };
            var host = new StackPanel { VerticalAlignment = VerticalAlignment.Top, Children = { new Border { Height = 20 }, panel } };
            var window = new Window { Width = 400, Height = 400, Content = host };
            window.Show();
            try
            {
                Pump(window);
                panel.IsOpen = true;
                Pump(window);
                // Opening starts from nothing: the content keeps its natural size, clipped by the panel.
                Assert.True(panel.IsVisible);
                Assert.True(panel.Reveal < 1);
                Assert.Equal(120, content.Bounds.Height);
                Assert.True(panel.Bounds.Height < 120);

                panel.Settle();
                Pump(window);
                Assert.Equal(1, panel.Reveal);
                Assert.Equal(120, panel.Bounds.Height);

                panel.IsOpen = false;
                Pump(window);
                Assert.True(panel.IsVisible);
                Assert.True(panel.Reveal > 0);
                panel.Settle();
                Assert.False(panel.IsVisible);

                panel.Classes.Add("motion-disabled");
                panel.IsOpen = true;
                Assert.Equal(1, panel.Reveal);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    private static void Pump(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }
}
