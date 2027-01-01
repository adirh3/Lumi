using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Styling;
using Lumi.Views;
using Xunit;

namespace Lumi.Tests;

/// <summary>
/// Avalonia tries every rule of the app, the window and the page on every control created under them, so one more rule
/// there makes every page a little slower. "Where a style goes" in Strata/AGENTS.md says where a look belongs instead.
/// </summary>
[Collection("Headless UI")]
public sealed class AppWideStyleTests
{
    private static readonly string[] Allowed =
    [
        // Text roles, which any page's words can wear.
        "TextBlock.secondary", "TextBlock.tertiary", "TextBlock.mono",
        // How every composer of the app writes.
        "StrataChatComposer",
        // The frame Avalonia draws around each window, which belongs to no page.
        "Button#PART_FullScreenButton",
        "WindowDrawnDecorations",
        "WindowDrawnDecorations /template/ Button#PART_MinimizeButton, WindowDrawnDecorations /template/ Button#PART_MaximizeButton, WindowDrawnDecorations /template/ Button#PART_CloseButton",
        "WindowDrawnDecorations /template/ Border#PART_WindowBorder",
        "WindowDrawnDecorations /template/ Panel#PART_TitleBar",
        "WindowDrawnDecorations /template/ Panel#PART_TitleTextPanel",
        "WindowDrawnDecorations /template/ Panel#PART_UnderlayWrapper",
    ];

    [Fact]
    public Task OnlyTextAndWindowFramesAreStyledAppWide() => Run(() =>
    {
        // The base theme and Strata's come first; Strata's own AppWideStyleTests watches what it adds to every app.
        var rules = Application.Current!.Styles.Skip(2).SelectMany(Rules).ToArray();

        var added = rules.Except(Allowed).ToArray();
        Assert.True(added.Length == 0, $"Tried on every control of the app: {string.Join("; ", added)}. "
            + "Put a control's states and parts in its ControlTheme, and a page's rules in the Styles of the part they are for.");
        Assert.Equal(Allowed.Order(), rules.Order());
    });

    [Fact]
    public Task TheWindowAndTheChatKeepTheirRulesOnTheirParts() => Run(() =>
    {
        // Everything Lumi shows is inside its window, every row of the chat list inside the sidebar, every message inside the chat.
        var window = new MainWindow();
        Assert.Empty(window.Styles);
        Assert.Empty(window.FindControl<Border>("SidebarBorder")!.Styles);
        Assert.Empty(new ChatView().Styles);
    });

    private static IEnumerable<string> Rules(IStyle style) => style switch
    {
        StyleInclude include => Rules(include.Loaded),
        Style rule => [rule.Selector?.ToString() ?? "(every control)", .. rule.Children.SelectMany(Rules)],
        _ => style.Children.SelectMany(Rules),
    };

    private static async Task Run(Action check)
    {
        using var session = HeadlessTestSession.Start();
        await session.Dispatch(check, CancellationToken.None);
    }
}
