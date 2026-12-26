using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace Lumi.Tests;

internal static class VisualSearch
{
    /// <summary>A control by its name wherever it is drawn. The parts of a shared control are in a name scope of their own.</summary>
    public static T Named<T>(this Visual root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().First(control => control.Name == name);
}
