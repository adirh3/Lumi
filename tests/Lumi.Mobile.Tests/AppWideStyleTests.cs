using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Styling;
using Lumi.Mobile.Views;
using Xunit;

namespace Lumi.Mobile.Tests;

/// <summary>
/// Avalonia tries every rule of the app and of the page on every control created under them, and a phone pays several
/// times what a PC does. "Where a style goes" in Strata/AGENTS.md says where a look belongs instead.
/// </summary>
[Collection("Headless mobile UI")]
public sealed class AppWideStyleTests
{
    // Touch.axaml and MobileStyles.axaml, which the desktop's window onto another computer also brings. Lower it when a
    // rule leaves them.
    private const int Most = 124;

    [Fact]
    public Task NoRuleJoinsTheAppWideOnes() => Run(() =>
    {
        // The base theme and Strata's come first; Strata's own AppWideStyleTests watches what it adds to every app.
        var rules = Application.Current!.Styles.Skip(2).SelectMany(Rules).ToArray();
        Assert.True(rules.Length == Most, $"{rules.Length} rules are tried on every control of the app, not {Most}. "
            + "Put a control's states and parts in its ControlTheme, and a page's rules in the Styles of the part they are for.");
    });

    [Fact]
    public Task TheChatKeepsItsRulesOnItsParts() => Run(() => Assert.Empty(new ChatDetailView().Styles));

    private static IEnumerable<string> Rules(IStyle style) => style switch
    {
        StyleInclude include => Rules(include.Loaded),
        Style rule => [rule.Selector?.ToString() ?? "(every control)", .. rule.Children.SelectMany(Rules)],
        _ => style.Children.SelectMany(Rules),
    };

    private static async Task Run(Action check)
    {
        using var session = HeadlessMobileSession.Start();
        await session.Dispatch(check, CancellationToken.None);
    }
}
