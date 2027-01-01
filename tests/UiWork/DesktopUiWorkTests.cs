using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumi.Localization;
using Lumi.Models;
using Lumi.Services;
using Lumi.Services.WhatsNew;
using Lumi.Tests.UiWork;
using Lumi.ViewModels;
using Lumi.Views;
using StrataTheme.Controls;
using Xunit;
using Xunit.Abstractions;

namespace Lumi.Tests;

[Collection("Headless UI")]
[Trait("Category", "UiWork")]
public sealed class DesktopUiWorkTests(ITestOutputHelper output)
{
    [Fact]
    public Task WhatsNew() => Run(window =>
    {
        // A new release must not silently replace the workload.
        var version = new Version(1, 2, 0);
        var selection = WhatsNewSchedule.Select(WhatsNewCatalog.Releases, WhatsNewSchedule.Baseline, version,
            WhatsNewPlatforms.Windows);
        var model = new WhatsNewViewModel();
        model.Show(selection, version, since: null, isPhoneConnected: false, releaseNotesUrl: "about:blank");
        Assert.True(model.HasSpotlight && model.HasHighlights);

        var meter = new UiWorkMeter();
        using (meter)
        {
            var view = new WhatsNewView { DataContext = model };
            view.PlayEntrance(animate: false);
            Attach(window, view);
            var tiles = view.GetVisualDescendants().OfType<Border>().Count(tile =>
                tile.Classes.Contains("wn-tile") && tile.IsEffectivelyVisible && tile.IsArrangeValid &&
                tile.Bounds.Width > 0 && tile.Bounds.Height > 0);
            Assert.Equal(model.Highlights.Count, tiles);
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(),
                text => text.IsEffectivelyVisible && text.Text == model.Spotlight!.Title);
        }
        UiWorkSample.Verify(output, meter.Snapshot("desktop-whats-new"));
    });

    [Fact]
    public Task Appearance() => Run(window =>
    {
        using var model = new SettingsViewModel(new DataStore(new AppData()), TestCopilot.Shared,
            new BrowserService(), new UpdateService(), new FakeSecureKeyStore());
        model.SelectedPageIndex = 3;
        var meter = new UiWorkMeter();
        SettingsView view;
        using (meter)
        {
            view = new SettingsView { DataContext = model };
            Attach(window, view);
        }
        using (view)
        {
            Assert.True(view.FindSettingsControl<Control>("PageAppearance")!.IsEffectivelyVisible);
            Assert.True(view.FindSettingsControl<Button>("ThemeLightButton")!.Bounds.Width > 0);
            UiWorkSample.Verify(output, meter.Snapshot("desktop-appearance"));
        }
    });

    [Fact]
    public Task FormattedAnswer() => Run(window =>
    {
        const string answer = """
            # Rendering a response

            This is a **formatted answer** with _inline emphasis_ and `inline code`.

            - One item
            - Another item

            > An example quotation

            | Control | State |
            | --- | --- |
            | Button | Active |
            | Row | Selected |
            """;
        var meter = new UiWorkMeter();
        using (meter)
            Attach(window, new StrataMarkdown { Markdown = answer });
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(),
            text => text.IsEffectivelyVisible && text.Text == "Selected");
        UiWorkSample.Verify(output, meter.Snapshot("desktop-markdown"));
    });

    private static void Attach(Window window, Control view)
    {
        window.Content = view;
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs(DispatcherPriority.Loaded);
        window.UpdateLayout();
        Assert.True(view.IsMeasureValid && view.IsArrangeValid && view.Bounds.Width > 0 && view.Bounds.Height > 0);
    }

    private static async Task Run(Action<Window> test)
    {
        UiWorkSample.RequireSourceInfo(typeof(App).Assembly);
        using var session = HeadlessTestSession.Start(typeof(SkiaHeadlessTestApp));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await session.Dispatch(() =>
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            Loc.Load("en");
            var app = Application.Current!;
            // The test host skips desktop startup, including these application styles.
            app.Styles.Add(App.CreateModelPickerTextStyle());
            app.Styles.Add(App.CreateConnectorPickerTextStyle());
            app.Styles.Add(App.CreateComposerPickerTextStyles());
            app.Styles.Add(App.CreateSharedControlTextStyles());
            app.RequestedThemeVariant = ThemeVariant.Dark;
            var window = new Window { Width = 1060, Height = 760 };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                test(window);
            }
            finally { window.Close(); }
        }, timeout.Token);
    }
}
