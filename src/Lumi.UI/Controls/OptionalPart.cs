using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml.Templates;
using Avalonia.Metadata;

namespace Lumi.Views.Controls;

/// <summary>
/// A part few rows have, such as the files of a message. It is built once a row on the page has it: built up front and
/// hidden, it would still be styled and bound in every row of a conversation.
/// </summary>
public sealed class OptionalPart : Decorator
{
    public static readonly StyledProperty<bool> IsWantedProperty =
        AvaloniaProperty.Register<OptionalPart, bool>(nameof(IsWanted));

    private object? _part;

    static OptionalPart() => IsVisibleProperty.OverrideDefaultValue<OptionalPart>(false);

    public bool IsWanted
    {
        get => GetValue(IsWantedProperty);
        set => SetValue(IsWantedProperty, value);
    }

    [Content, TemplateContent]
    public object? Part
    {
        get => _part;
        set
        {
            _part = value;
            BuildIfWanted();
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != IsWantedProperty)
            return;

        BuildIfWanted();
        IsVisible = IsWanted;
    }

    protected override void OnAttachedToLogicalTree(LogicalTreeAttachmentEventArgs e)
    {
        base.OnAttachedToLogicalTree(e);
        BuildIfWanted();
    }

    // A row gets its data just before it joins the page. A part built in between would look for the page around it in
    // vain, and a binding to it ($parent[UserControl]) would never look again.
    private void BuildIfWanted()
    {
        if (IsWanted && Part is not null && ((ILogical)this).IsAttachedToLogicalTree)
            Child ??= TemplateContent.Load(Part)?.Result;
    }
}
