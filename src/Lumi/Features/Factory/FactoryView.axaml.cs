using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Lumi.ViewModels;

namespace Lumi.Features.Factory;

/// <summary>The Workspace's Factory page (<see cref="FactoryViewModel"/>), beside one of the Factory's chats.</summary>
public partial class FactoryView : UserControl
{
    public static readonly StyledProperty<ChatViewModel?> ChatProperty =
        AvaloniaProperty.Register<FactoryView, ChatViewModel?>(nameof(Chat));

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

    /// <summary>The chat the page is beside, which opens the chats and files the user clicks.</summary>
    public ChatViewModel? Chat
    {
        get => GetValue(ChatProperty);
        set => SetValue(ChatProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        RefreshTeam();
        _steps.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _steps.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    private void RefreshTeam() => (DataContext as FactoryViewModel)?.RefreshTeam();
}
