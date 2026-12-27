using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Lumi.UI;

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

    // A parent and its children live in separate lists. Follow the row even when scrolling moves it under the pointer.
    private void OnParentHover(object? sender, PointerEventArgs e)
    {
        if (sender is not ListBoxItem { DataContext: IChatRow { HasSubChats: true, IsSubChatsExpanded: true } parent } row)
            return;

        var children = this.GetVisualDescendants().OfType<ListBox>()
            .FirstOrDefault(list => list.DataContext is ChatListSection section && section.ParentId == parent.Id);
        children?.Classes.Set("parent-hover", row.IsPointerOver);
    }

    private void OnRowClearing(object? sender, ContainerClearingEventArgs e)
    {
        e.Container.PointerEntered -= OnParentHover;
        e.Container.PointerExited -= OnParentHover;
    }

    /// <summary>
    /// A layout pass can measure a row just after the list recycled it. Avalonia then marks the detached row
    /// as styled, so it returns without the sidebar's styles: indented, taller, and with no hover or selection.
    /// Every styled row carries IsSubChat, so one without it is styled again.
    /// </summary>
    private void OnRowPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (sender is ListBox list && !e.Container.IsSet(ChatListRow.IsSubChatProperty))
            ((IStyleHost)e.Container).StylesAdded(list.Styles);
        if (sender is ListBox { DataContext: ChatListSection { IsSubChats: false } } && !Classes.Contains("touch"))
        {
            e.Container.PointerEntered += OnParentHover;
            e.Container.PointerExited += OnParentHover;
        }
        if (RowHint is { } hint)
            AutomationProperties.SetHelpText(e.Container, hint);
        ListAttached?.Invoke();
    }
}