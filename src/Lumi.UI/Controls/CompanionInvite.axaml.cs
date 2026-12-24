using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Lumi.Views.Controls;

/// <summary>
/// Where <see cref="CompanionRow"/> will be, before the user meets My Lumi: one invitation, until it's taken or closed.
/// </summary>
public sealed partial class CompanionInvite : UserControl
{
    public static readonly StyledProperty<Control?> FaceProperty = AvaloniaProperty.Register<CompanionInvite, Control?>(nameof(Face));
    public static readonly StyledProperty<ICommand?> MeetCommandProperty = AvaloniaProperty.Register<CompanionInvite, ICommand?>(nameof(MeetCommand));
    public static readonly StyledProperty<ICommand?> DismissCommandProperty = AvaloniaProperty.Register<CompanionInvite, ICommand?>(nameof(DismissCommand));

    public CompanionInvite() => AvaloniaXamlLoader.Load(this);

    public Control? Face { get => GetValue(FaceProperty); set => SetValue(FaceProperty, value); }
    public ICommand? MeetCommand { get => GetValue(MeetCommandProperty); set => SetValue(MeetCommandProperty, value); }
    public ICommand? DismissCommand { get => GetValue(DismissCommandProperty); set => SetValue(DismissCommandProperty, value); }
}