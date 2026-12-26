using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;

namespace Lumi.Views.Controls;

/// <summary>
/// Chats under their headings, over <see cref="Lumi.UI.IChatGroup"/>. <see cref="ChatList"/> is how they are opened, walked
/// and marked.
/// </summary>
public sealed partial class ChatGroups : ItemsControl
{
    public static readonly StyledProperty<IDataTemplate?> RowTemplateProperty =
        AvaloniaProperty.Register<ChatGroups, IDataTemplate?>(nameof(RowTemplate));

    public ChatGroups() => AvaloniaXamlLoader.Load(this);

    /// <summary>A chat's row: a <see cref="ChatRowContent"/>, with what its side does with it.</summary>
    public IDataTemplate? RowTemplate
    {
        get => GetValue(RowTemplateProperty);
        set => SetValue(RowTemplateProperty, value);
    }

    /// <summary>How to get at what a row offers, for screen readers, where it isn't the platform's usual way.</summary>
    public string? RowHint { get; set; }

    /// <summary>A heading's rows are there to mark.</summary>
    internal event Action? ListAttached;

    protected override Type StyleKeyOverride => typeof(ItemsControl);

    private void OnListAttached(object? sender, VisualTreeAttachmentEventArgs e) => ListAttached?.Invoke();

    /// <summary>
    /// A layout pass can measure a row just after the list recycled it. Avalonia then marks the detached row
    /// as styled, so it returns without the sidebar's styles: indented, taller, and with no hover or selection.
    /// Every styled row carries IsSubChat, so one without it is styled again.
    /// </summary>
    private void OnRowPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (sender is ListBox list && !e.Container.IsSet(ChatListRow.IsSubChatProperty))
            ((IStyleHost)e.Container).StylesAdded(list.Styles);
        if (RowHint is { } hint)
            AutomationProperties.SetHelpText(e.Container, hint);
    }
}