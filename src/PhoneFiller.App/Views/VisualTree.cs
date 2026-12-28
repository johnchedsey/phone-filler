using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace PhoneFiller.App.Views;

/// <summary>Finds out what was clicked inside a control.</summary>
internal static class VisualTree
{
    /// <summary>The nearest <typeparamref name="T"/> at or above <paramref name="source"/>, looking no higher than <paramref name="root"/>.</summary>
    public static T? Ancestor<T>(DependencyObject? source, DependencyObject root) where T : DependencyObject
    {
        for (var d = source; d != null && d != root; d = ParentOf(d))
            if (d is T found) return found;
        return null;
    }

    private static DependencyObject? ParentOf(DependencyObject d) =>
        d is Visual or Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d); // e.g. a Run inside a TextBlock
}
