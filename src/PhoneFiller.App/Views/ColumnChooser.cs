using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace PhoneFiller.App.Views;

/// <summary>
/// Lets the user hide a grid's columns, from a button or by right-clicking a column heading. Columns are remembered by
/// their <c>SortMemberPath</c>, so each needs a unique one. At least one column always stays visible.
/// </summary>
public sealed class ColumnChooser(DataGrid grid, Action<IEnumerable<string>> save)
{
    private static string Key(DataGridColumn c) => c.SortMemberPath;

    /// <summary>For a grid's menu: sorting by the current cell's column, so it doesn't need the mouse.</summary>
    public static string SortLabel(DataGrid grid) => grid.CurrentColumn is { } c ? $"Sort by {c.Header}" : "Sort by this column";

    public void Apply(IReadOnlyCollection<string> hidden)
    {
        foreach (var c in grid.Columns)
            c.Visibility = hidden.Contains(Key(c)) ? Visibility.Collapsed : Visibility.Visible;
        if (grid.Columns.All(c => c.Visibility != Visibility.Visible)) // never leave an empty grid
            foreach (var c in grid.Columns) c.Visibility = Visibility.Visible;
    }

    private void Save() => save(grid.Columns.Where(c => c.Visibility != Visibility.Visible).Select(Key));

    /// <summary>Tick list of the grid's columns. It stays open while ticking, so several can be changed at once.</summary>
    private ContextMenu BuildMenu()
    {
        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = "Show columns", IsEnabled = false, FontWeight = FontWeights.SemiBold });
        var items = new List<(MenuItem Item, DataGridColumn Column)>();
        void Refresh()
        {
            var visible = grid.Columns.Count(c => c.Visibility == Visibility.Visible);
            foreach (var (item, col) in items)
            {
                item.IsChecked = col.Visibility == Visibility.Visible;
                item.IsEnabled = !(item.IsChecked && visible == 1); // keep at least one column
            }
        }
        foreach (var col in grid.Columns)
        {
            var item = new MenuItem { Header = col.Header?.ToString() ?? Key(col), IsCheckable = true, StaysOpenOnClick = true };
            item.Click += (_, _) =>
            {
                col.Visibility = item.IsChecked ? Visibility.Visible : Visibility.Collapsed;
                Refresh();
                Save();
            };
            items.Add((item, col));
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var all = new MenuItem { Header = "Show all columns" };
        all.Click += (_, _) =>
        {
            foreach (var c in grid.Columns) c.Visibility = Visibility.Visible;
            Save();
        };
        menu.Items.Add(all);
        Refresh();
        return menu;
    }

    public void OpenBelow(UIElement button)
    {
        var menu = BuildMenu();
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>For the grid's ContextMenuOpening: opens the chooser if a column heading was right-clicked. True if it did.</summary>
    public bool TryOpenForHeader(ContextMenuEventArgs e)
    {
        for (var d = e.OriginalSource as DependencyObject; d != null && d != grid; d = ParentOf(d))
        {
            if (d is not DataGridColumnHeader header) continue;
            e.Handled = true;
            var menu = BuildMenu();
            menu.PlacementTarget = header;
            menu.IsOpen = true;
            return true;
        }
        return false;
    }

    private static DependencyObject? ParentOf(DependencyObject d) =>
        d is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
            ? System.Windows.Media.VisualTreeHelper.GetParent(d)
            : LogicalTreeHelper.GetParent(d); // e.g. a Run inside a TextBlock
}
