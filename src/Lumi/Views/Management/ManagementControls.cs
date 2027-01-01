using Avalonia.Controls;

namespace Lumi.Views.Management;

/// <summary>A small fact on a management page: a few words, often after an icon. A class gives it a color:
/// <c>hue</c>, <c>accent</c>, <c>success</c>, <c>warning</c>.</summary>
/// <remarks>Chips and tiles are types because what they hold is styled as well. A rule that starts from the type costs
/// nothing elsewhere; starting from a class on a Border, every text and icon on the page would keep a copy of the rule for
/// each border around it.</remarks>
public sealed class Chip : Border;

/// <summary>A rounded square that holds a glyph or an icon. A class gives its kind: <c>sm</c>, <c>lg</c>, <c>section</c>
/// (beside a section's title), <c>create</c> (on a card that adds something) or <c>hero</c> (on an empty page).</summary>
public sealed class Tile : Border;
