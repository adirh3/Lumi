using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Lumi.UI;
using Lumi.ViewModels;
using StrataTheme.Controls;

namespace Lumi.Views.Controls;

/// <summary>My Lumi's face, wherever the companion appears: the sidebar, the chat header, Settings, its setup.</summary>
public partial class CompanionAvatarView : UserControl
{
    /// <summary>The profile to show; the companion as set up when null (the setup sheet shows its draft).</summary>
    public static readonly StyledProperty<ICompanionProfile?> ProfileProperty =
        AvaloniaProperty.Register<CompanionAvatarView, ICompanionProfile?>(nameof(Profile));

    public static readonly StyledProperty<StrataAvatarPresence> PresenceProperty =
        AvaloniaProperty.Register<CompanionAvatarView, StrataAvatarPresence>(nameof(Presence));

    private readonly Panel _root;
    private readonly StrataAvatar _mark;
    private readonly StrataAvatar _face;

    public CompanionAvatarView()
    {
        AvaloniaXamlLoader.Load(this);
        _root = this.FindControl<Panel>("AvatarRoot")!;
        _mark = this.FindControl<StrataAvatar>("MarkAvatar")!;
        _face = this.FindControl<StrataAvatar>("FaceAvatar")!;
        _root.DataContext = MyLumiProfile.Current;
    }

    public ICompanionProfile? Profile
    {
        get => GetValue(ProfileProperty);
        set => SetValue(ProfileProperty, value);
    }

    public StrataAvatarPresence Presence
    {
        get => GetValue(PresenceProperty);
        set => SetValue(PresenceProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ProfileProperty && _root is not null)
            _root.DataContext = Profile ?? MyLumiProfile.Current;
        else if (change.Property == PresenceProperty && _mark is not null)
            _mark.Presence = _face.Presence = Presence;
    }
}
