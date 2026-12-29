using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Lumi.Views.Controls;

/// <summary>
/// What the button over a list of chats says: how many of them work or are paused, a bell that wears a dot while
/// something waits, and what waits in words.
/// </summary>
public sealed partial class InboxSummary : Grid
{
    public static readonly StyledProperty<int> ActivityCountProperty = AvaloniaProperty.Register<InboxSummary, int>(nameof(ActivityCount));
    public static readonly StyledProperty<bool> IsWorkingProperty = AvaloniaProperty.Register<InboxSummary, bool>(nameof(IsWorking));
    public static readonly StyledProperty<bool> HasItemsProperty = AvaloniaProperty.Register<InboxSummary, bool>(nameof(HasItems));
    public static readonly StyledProperty<bool> HasWaitingProperty = AvaloniaProperty.Register<InboxSummary, bool>(nameof(HasWaiting));
    public static readonly StyledProperty<string?> LabelProperty = AvaloniaProperty.Register<InboxSummary, string?>(nameof(Label));

    public InboxSummary() => AvaloniaXamlLoader.Load(this);

    /// <summary>How many chats work, or, when none does, how many are paused.</summary>
    public int ActivityCount { get => GetValue(ActivityCountProperty); set => SetValue(ActivityCountProperty, value); }
    public bool IsWorking { get => GetValue(IsWorkingProperty); set => SetValue(IsWorkingProperty, value); }

    /// <summary>Replies wait to be read, or chats for an answer (<see cref="HasWaiting"/>), which turns the dot orange.</summary>
    public bool HasItems { get => GetValue(HasItemsProperty); set => SetValue(HasItemsProperty, value); }
    public bool HasWaiting { get => GetValue(HasWaitingProperty); set => SetValue(HasWaitingProperty, value); }
    public string? Label { get => GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
}