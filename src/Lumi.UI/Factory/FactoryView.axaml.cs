using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;

namespace Lumi.Features.Factory;

/// <summary>The team's shared Workspace page, beside a participant or covering its chat.</summary>
public partial class FactoryView : UserControl
{
    private const double TwoColumnWidth = 860;

    // The step a worker is on changes without its chat saying so.
    private readonly DispatcherTimer _steps = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };

    public FactoryView()
    {
        AvaloniaXamlLoader.Load(this);
        var page = this.FindControl<Grid>("FactoryPage")!;
        SizeChanged += (_, e) => page.Classes.Set("wide", e.NewSize.Width >= TwoColumnWidth);
        _steps.Tick += (_, _) =>
        {
            if (IsEffectivelyVisible)
                RefreshTeam();
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (DataContext is FactoryPage { RefreshActivity: not null })
        {
            RefreshTeam();
            _steps.Start();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _steps.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    private void RefreshTeam() => (DataContext as FactoryPage)?.RefreshActivity?.Invoke();
}
