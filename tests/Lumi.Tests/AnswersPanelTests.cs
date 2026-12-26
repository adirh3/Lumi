using Avalonia;
using Avalonia.Controls;
using Lumi.Views.Controls;
using Xunit;

namespace Lumi.Tests;

[Collection("Headless UI")]
public sealed class AnswersPanelTests
{
    // Three answers of 100 by 30, and what refuses them, 60 wide, 8 away.
    [Theory]
    [InlineData(368, false, "0,0 100,0 200,0 | 308,0")]
    [InlineData(368, true, "0,0 100,0 200,0 | 308,0")]
    [InlineData(300, false, "0,0 100,0 0,30 | 240,0")]
    [InlineData(300, true, "0,0 100,0 200,0 | 240,30")]
    [InlineData(250, true, "0,0 100,0 0,30 | 190,30")]
    public async Task WhatRefusesStandsAtTheEnd_AndOnAPhoneWhereTheOthersLeaveItRoom(double width, bool wrapsFullWidth, string places)
    {
        using var ui = HeadlessTestSession.Start();
        await ui.Dispatch(() =>
        {
            var panel = new AnswersPanel { WrapsFullWidth = wrapsFullWidth };
            for (var index = 0; index < 4; index++)
                panel.Children.Add(new Border { Width = index < 3 ? 100 : 60, Height = 30 });

            panel.Measure(new Size(width, double.PositiveInfinity));
            panel.Arrange(new Rect(0, 0, width, panel.DesiredSize.Height));

            var at = panel.Children.Select(child => $"{child.Bounds.X},{child.Bounds.Y}").ToList();
            Assert.Equal(places, $"{string.Join(" ", at.Take(3))} | {at[3]}");
        }, CancellationToken.None);
    }
}
