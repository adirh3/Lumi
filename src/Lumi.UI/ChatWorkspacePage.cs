using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Lumi.ViewModels;

/// <summary>
/// An optional default page shared by related chats. Templates build separate controls per window;
/// the key preserves navigation and dismissal while switching between those chats.
/// </summary>
public abstract partial class ChatWorkspacePage : ObservableObject
{
    public abstract Guid Key { get; }
    public abstract string Title { get; }
    public abstract double AutoOpenWidth { get; }
    public abstract IDataTemplate PageTemplate { get; }
    public abstract IDataTemplate ChatActionTemplate { get; }
    public abstract IDataTemplate HeaderActionsTemplate { get; }
    public abstract IDataTemplate OverviewTemplate { get; }

    [ObservableProperty] private string? _status;
}

/// <summary>The window hosting a shared page owns navigation, not the team or its plan.</summary>
public sealed class WorkspaceNavigation : AvaloniaObject
{
    public static readonly AttachedProperty<ICommand?> OpenPageProperty =
        AvaloniaProperty.RegisterAttached<WorkspaceNavigation, Control, ICommand?>("OpenPage", inherits: true);
    public static readonly AttachedProperty<ICommand?> OpenChatProperty =
        AvaloniaProperty.RegisterAttached<WorkspaceNavigation, Control, ICommand?>("OpenChat", inherits: true);
    public static readonly AttachedProperty<ICommand?> OpenFileProperty =
        AvaloniaProperty.RegisterAttached<WorkspaceNavigation, Control, ICommand?>("OpenFile", inherits: true);

    public static ICommand? GetOpenPage(Control control) => control.GetValue(OpenPageProperty);
    public static void SetOpenPage(Control control, ICommand? value) => control.SetValue(OpenPageProperty, value);
    public static ICommand? GetOpenChat(Control control) => control.GetValue(OpenChatProperty);
    public static void SetOpenChat(Control control, ICommand? value) => control.SetValue(OpenChatProperty, value);
    public static ICommand? GetOpenFile(Control control) => control.GetValue(OpenFileProperty);
    public static void SetOpenFile(Control control, ICommand? value) => control.SetValue(OpenFileProperty, value);
}
