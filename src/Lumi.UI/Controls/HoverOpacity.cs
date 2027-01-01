using Avalonia.Data.Converters;

namespace Lumi.Converters;

/// <summary>How clearly a part shows, by whether the pointer is over what it belongs to.</summary>
public static class HoverOpacity
{
    /// <summary>Quiet until the pointer is there, then in full.</summary>
    public static readonly IValueConverter Quiet = new FuncValueConverter<bool, double>(static isHovered => isHovered ? 1 : 0.6);
}
