using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.Templates;
using Avalonia.Metadata;

namespace Lumi.Views.Controls;

/// <summary>
/// A part few rows have, such as the files of a message. It is built once a row has it: built up front and hidden, it
/// would still be styled and bound in every row of a conversation.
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

    private void BuildIfWanted()
    {
        if (IsWanted && Part is not null)
            Child ??= TemplateContent.Load(Part)?.Result;
    }
}
