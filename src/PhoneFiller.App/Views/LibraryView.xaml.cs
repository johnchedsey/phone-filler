using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PhoneFiller.App.ViewModels;

namespace PhoneFiller.App.Views;

public partial class LibraryView : UserControl
{
    public LibraryView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is LibraryViewModel old) old.PropertyChanged -= OnVmPropertyChanged;
            if (e.NewValue is LibraryViewModel vm)
            {
                vm.PropertyChanged += OnVmPropertyChanged;
                ApplyHiddenColumns(vm.HiddenColumns);
            }
        };
    }

    private LibraryViewModel? Vm => DataContext as LibraryViewModel;

    /// <summary>
    /// Sorting is done by the view model with LINQ (fast for 50k+ rows) instead of WPF's
    /// reflection-based sort. Shift+click adds a secondary sort column.
    /// </summary>
    private void Grid_Sorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        if (Vm == null) return;
        var dir = e.Column.SortDirection == ListSortDirection.Ascending ? ListSortDirection.Descending : ListSortDirection.Ascending;
        var add = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        Vm.ApplySort(e.Column.SortMemberPath, dir, add);
    }

    // A new ItemsSource resets the column arrows; put them back from the VM's sort list.
    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(LibraryViewModel.Rows) || Vm == null) return;
        Dispatcher.BeginInvoke(() =>
        {
            foreach (var col in TrackGrid.Columns)
            {
                var key = Vm.Sort.FirstOrDefault(s => s.Member == col.SortMemberPath);
                col.SortDirection = key?.Direction;
            }
        });
    }

    // ------------------------------------------------------------------ column chooser

    private static string ColumnKey(DataGridColumn c) => c.SortMemberPath;

    private void ApplyHiddenColumns(IReadOnlyCollection<string> hidden)
    {
        foreach (var c in TrackGrid.Columns)
            c.Visibility = hidden.Contains(ColumnKey(c)) ? Visibility.Collapsed : Visibility.Visible;
        if (TrackGrid.Columns.All(c => c.Visibility != Visibility.Visible)) // never leave an empty grid
            foreach (var c in TrackGrid.Columns) c.Visibility = Visibility.Visible;
    }

    private void SaveHiddenColumns() =>
        Vm?.SaveHiddenColumns(TrackGrid.Columns.Where(c => c.Visibility != Visibility.Visible).Select(ColumnKey));

    /// <summary>Tick list of the grid's columns. It stays open while ticking, so several can be changed at once.</summary>
    private ContextMenu BuildColumnMenu()
    {
        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = "Show columns", IsEnabled = false, FontWeight = FontWeights.SemiBold });
        var items = new List<(MenuItem Item, DataGridColumn Column)>();
        void Refresh()
        {
            var visible = TrackGrid.Columns.Count(c => c.Visibility == Visibility.Visible);
            foreach (var (item, col) in items)
            {
                item.IsChecked = col.Visibility == Visibility.Visible;
                item.IsEnabled = !(item.IsChecked && visible == 1); // keep at least one column
            }
        }
        foreach (var col in TrackGrid.Columns)
        {
            var item = new MenuItem { Header = col.Header?.ToString() ?? ColumnKey(col), IsCheckable = true, StaysOpenOnClick = true };
            item.Click += (_, _) =>
            {
                col.Visibility = item.IsChecked ? Visibility.Visible : Visibility.Collapsed;
                Refresh();
                SaveHiddenColumns();
            };
            items.Add((item, col));
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var all = new MenuItem { Header = "Show all columns" };
        all.Click += (_, _) =>
        {
            foreach (var c in TrackGrid.Columns) c.Visibility = Visibility.Visible;
            SaveHiddenColumns();
        };
        menu.Items.Add(all);
        Refresh();
        return menu;
    }

    private void ColumnsButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = BuildColumnMenu();
        menu.PlacementTarget = ColumnsButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>Right-click on a column heading shows the column chooser instead of the track menu.</summary>
    private void Grid_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        for (var d = e.OriginalSource as DependencyObject; d != null && d != TrackGrid; d = ParentOf(d))
        {
            if (d is not System.Windows.Controls.Primitives.DataGridColumnHeader header) continue;
            e.Handled = true;
            var menu = BuildColumnMenu();
            menu.PlacementTarget = header;
            menu.IsOpen = true;
            return;
        }
        UpdateSendMenuItem();
        var n = TrackGrid.SelectedItems.Count;
        QueueMenuItem.Header = n <= 1 ? "Add to transfer queue" : $"Add {n:N0} tracks to transfer queue";
        QueueMenuItem.IsEnabled = n > 0;
    }

    /// <summary>"Send to phone" / "Send 12 tracks to phone", greyed out with the reason when it can't run.</summary>
    private void UpdateSendMenuItem()
    {
        if (Vm == null) return;
        var n = TrackGrid.SelectedItems.Count;
        var label = n <= 1 ? "Send to phone" : $"Send {n:N0} tracks to phone";
        var why = n == 0 ? "select tracks first" : Vm.Transfer.SendBlockedReason;
        SendMenuItem.Header = why == null ? label : $"{label}  ({why})";
        SendMenuItem.IsEnabled = why == null;
        SendMenuItem.ToolTip = "Adds to the target folder. Tracks already on the phone are skipped; nothing is replaced or deleted.";
    }

    private static DependencyObject? ParentOf(DependencyObject d) =>
        d is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
            ? System.Windows.Media.VisualTreeHelper.GetParent(d)
            : LogicalTreeHelper.GetParent(d); // e.g. a Run inside a TextBlock

    private void Grid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (TrackGrid.SelectedItem is Core.Library.Track t) Vm?.ShowArtistCommand.Execute(t);
    }
}
