using Avalonia;
using Avalonia.Animation;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Lumi.Models;
using Lumi.UI;
using StrataTheme.Animation;
using StrataTheme.Controls;

namespace Lumi.Views.Controls;

/// <summary>
/// The one state a chat is in, as a mark at the end of its row: blue for a reply to read, blinking while Lumi works;
/// orange when the chat waits on the user, blinking while its session is blocked on them; hollow while it is read but
/// background work still runs; a pause glyph when it is paused. Only the mark that shows is built.
/// A heading over chats in one state ends with that state's mark too, and there a read chat has one, in faint grey.
/// </summary>
public sealed class ChatStateMark : Panel
{
    public static readonly StyledProperty<ChatListState> StateProperty =
        AvaloniaProperty.Register<ChatStateMark, ChatListState>(nameof(State));
    public static readonly StyledProperty<bool> ShowsIdleProperty =
        AvaloniaProperty.Register<ChatStateMark, bool>(nameof(ShowsIdle));

    public ChatStateMark()
    {
        Classes.Add("chat-state");
        IsHitTestVisible = false;
        IsVisible = false;
        VerticalAlignment = VerticalAlignment.Center;
        this[!WidthProperty] = new DynamicResourceExtension("Size.ChatState");
        this[!MarginProperty] = new DynamicResourceExtension("Margin.ChatState");
    }

    public ChatListState State { get => GetValue(StateProperty); set => SetValue(StateProperty, value); }

    /// <summary>An idle chat has nothing to say, so its row has no mark. A heading names that state, so it has one.</summary>
    public bool ShowsIdle { get => GetValue(ShowsIdleProperty); set => SetValue(ShowsIdleProperty, value); }

    protected override Type StyleKeyOverride => typeof(Panel);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != StateProperty && change.Property != ShowsIdleProperty)
            return;

        Children.Clear();
        IsVisible = State != ChatListState.Idle || ShowsIdle;
        if (IsVisible)
            Children.Add(State == ChatListState.Paused ? PauseGlyph() : Dot(State));
    }

    private static StrataLineIcon PauseGlyph()
    {
        var glyph = new StrataLineIcon
        {
            Name = "PausedChatIndicator",
            Data = StrataIcons.Pause,
            StrokeThickness = 2.3,
            // The glyph's own edges are empty, so it may reach past the column the dots sit in.
            Margin = new Thickness(-1, 0),
            [!WidthProperty] = new DynamicResourceExtension("Size.ChatStateGlyph"),
            [!HeightProperty] = new DynamicResourceExtension("Size.ChatStateGlyph"),
            [!StrataLineIcon.ForegroundProperty] = new DynamicResourceExtension("Brush.TextSecondary"),
        };
        AutomationProperties.SetName(glyph, UIText.Lookup("Chat_Paused"));
        return glyph;
    }

    private static Border Dot(ChatListState state)
    {
        var (name, brush) = state switch
        {
            ChatListState.NeedsYouNow => ("NeedsYouNowIndicator", "Brush.NeedsYou"),
            ChatListState.ReplyNeedsInput => ("ReplyNeedsInputIndicator", "Brush.NeedsYou"),
            ChatListState.Working => ("BusyIndicator", "Brush.AccentDefault"),
            ChatListState.Background => ("BackgroundChatIndicator", "Brush.TextTertiary"),
            ChatListState.Idle => ("IdleIndicator", "Brush.TextTertiary"),
            _ => ("UnreadIndicator", "Brush.AccentDefault"),
        };
        var isHollow = state == ChatListState.Background;
        var size = isHollow ? 8 : 7;
        var dot = new Border
        {
            Name = name,
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size / 2d),
            BorderThickness = new Thickness(isHollow ? 1.5 : 0),
            Background = Brushes.Transparent,
            Opacity = state == ChatListState.Idle ? 0.55 : 1,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        dot[isHollow ? !Border.BorderBrushProperty : !Border.BackgroundProperty] = new DynamicResourceExtension(brush);

        if (state is ChatListState.NeedsYouNow or ChatListState.Working)
        {
            var isUrgent = state == ChatListState.NeedsYouNow;
            LifecycleOpacityPulse.SetFromOpacity(dot, 1);
            LifecycleOpacityPulse.SetToOpacity(dot, isUrgent ? 0.35 : 0.3);
            LifecycleOpacityPulse.SetDuration(dot, TimeSpan.FromSeconds(isUrgent ? 0.9 : 1.2));
            LifecycleOpacityPulse.SetPlaybackDirection(dot, PlaybackDirection.Alternate);
            LifecycleOpacityPulse.SetIsActive(dot, true);
        }

        return dot;
    }
}