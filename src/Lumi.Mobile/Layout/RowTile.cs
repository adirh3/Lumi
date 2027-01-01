using Avalonia.Controls;

namespace Lumi.Mobile.Layout;

/// <summary>
/// The rounded tile a row's icon sits on. A type of its own keeps the look off every other <see cref="Border"/>, and
/// off every icon and text that has no tile.
/// </summary>
public class RowTile : Border;
