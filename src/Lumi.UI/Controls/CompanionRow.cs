using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Lumi.Views.Controls;

/// <summary>
/// My Lumi's row, above a list of chats: its face, which each app draws, what it said last and when, and a dot while
/// that waits for the user.
/// </summary>
public sealed class CompanionRow : Button
{
    public static readonly StyledProperty<Control?> FaceProperty = AvaloniaProperty.Register<CompanionRow, Control?>(nameof(Face));
    public static readonly StyledProperty<string?> DisplayNameProperty = AvaloniaProperty.Register<CompanionRow, string?>(nameof(DisplayName));
    public static readonly StyledProperty<string?> TimeProperty = AvaloniaProperty.Register<CompanionRow, string?>(nameof(Time));
    public static readonly StyledProperty<string?> PreviewProperty = AvaloniaProperty.Register<CompanionRow, string?>(nameof(Preview));
    public static readonly StyledProperty<bool> HasUnreadProperty = AvaloniaProperty.Register<CompanionRow, bool>(nameof(HasUnread));
    public static readonly StyledProperty<bool> NeedsYouProperty = AvaloniaProperty.Register<CompanionRow, bool>(nameof(NeedsYou));
    public static readonly StyledProperty<bool> IsActiveProperty = AvaloniaProperty.Register<CompanionRow, bool>(nameof(IsActive));

    public CompanionRow() => Content = new CompanionRowContent();

    public Control? Face { get => GetValue(FaceProperty); set => SetValue(FaceProperty, value); }
    public string? DisplayName { get => GetValue(DisplayNameProperty); set => SetValue(DisplayNameProperty, value); }
    public string? Time { get => GetValue(TimeProperty); set => SetValue(TimeProperty, value); }
    public string? Preview { get => GetValue(PreviewProperty); set => SetValue(PreviewProperty, value); }

    /// <summary>What it said last hasn't been read.</summary>
    public bool HasUnread { get => GetValue(HasUnreadProperty); set => SetValue(HasUnreadProperty, value); }

    /// <summary>It is blocked on the user: a question, a form or an approval.</summary>
    public bool NeedsYou { get => GetValue(NeedsYouProperty); set => SetValue(NeedsYouProperty, value); }

    /// <summary>Its chat is the open one.</summary>
    public bool IsActive { get => GetValue(IsActiveProperty); set => SetValue(IsActiveProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == HasUnreadProperty)
            PseudoClasses.Set(":unread", HasUnread);
        else if (change.Property == IsActiveProperty)
            PseudoClasses.Set(":active", IsActive);
    }
}

/// <summary>What <see cref="CompanionRow"/> shows, bound to its row.</summary>
public sealed partial class CompanionRowContent : Grid
{
    public CompanionRowContent() => AvaloniaXamlLoader.Load(this);
}
