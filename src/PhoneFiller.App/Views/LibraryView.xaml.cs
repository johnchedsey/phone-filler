using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PhoneFiller.App.ViewModels;

namespace PhoneFiller.App.Views;

public partial class LibraryView : UserControl
{
    private readonly ColumnChooser _columns;
    private readonly ColumnFitter _fitter;

    public LibraryView()
    {
        InitializeComponent();
        _columns = new ColumnChooser(TrackGrid, keys => Vm?.SaveHiddenColumns(keys));
        _fitter = new ColumnFitter(TrackGrid);
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is LibraryViewModel old)
            {
                old.PropertyChanged -= OnVmPropertyChanged;
                old.PropertyChanging -= OnVmPropertyChanging;
            }
            if (e.NewValue is LibraryViewModel vm)
            {
                vm.PropertyChanged += OnVmPropertyChanged;
                vm.PropertyChanging += OnVmPropertyChanging;
                _columns.Apply(vm.HiddenColumns);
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
        SortBy(e.Column);
    }

    private void SortBy(DataGridColumn? column)
    {
        if (Vm == null || column == null) return;
        var dir = column.SortDirection == ListSortDirection.Ascending ? ListSortDirection.Descending : ListSortDirection.Ascending;
        var add = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        Vm.ApplySort(column.SortMemberPath, dir, add);
    }

    private void SortMenuItem_Click(object sender, RoutedEventArgs e) => SortBy(TrackGrid.CurrentColumn);

    private void FitMenuItem_Click(object sender, RoutedEventArgs e) => _fitter.FitCurrent();

    /// <summary>F3 sorts by the current cell's column (Shift+F3 adds it), like a click on its heading.</summary>
    private void Grid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.F3) return;
        SortBy(TrackGrid.CurrentColumn);
        e.Handled = true;
    }

    private void OnVmPropertyChanging(object? sender, PropertyChangingEventArgs e)
    {
        if (e.PropertyName == nameof(LibraryViewModel.Rows)) KeyboardSupport.KeepPlace(TrackGrid, x => (x as Core.Library.Track)?.Path);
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

    private void ColumnsButton_Click(object sender, RoutedEventArgs e) => _columns.OpenBelow(ColumnsButton);

    /// <summary>Right-click on a column heading shows the column chooser instead of the track menu.</summary>
    private void Grid_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (_columns.TryOpenForHeader(e)) return;
        UpdateSendMenuItem();
        SortMenuItem.Header = ColumnChooser.SortLabel(TrackGrid);
        FitMenuItem.Header = ColumnFitter.MenuLabel(TrackGrid);
        SortMenuItem.IsEnabled = FitMenuItem.IsEnabled = TrackGrid.CurrentColumn != null;
        var n = TrackGrid.SelectedItems.Count;
        QueueMenuItem.Header = n <= 1 ? "Add to transfer queue" : $"Add {n:N0} songs to transfer queue";
        QueueMenuItem.IsEnabled = n > 0;
    }

    /// <summary>"Send to phone" / "Send 12 songs to phone", greyed out with the reason when it can't run.</summary>
    private void UpdateSendMenuItem()
    {
        if (Vm == null) return;
        var n = TrackGrid.SelectedItems.Count;
        var label = n <= 1 ? "Send to phone" : $"Send {n:N0} songs to phone";
        var why = n == 0 ? "select some songs first" : Vm.Transfer.SendBlockedReason;
        SendMenuItem.Header = why == null ? label : $"{label}  ({why})";
        SendMenuItem.IsEnabled = why == null;
        SendMenuItem.ToolTip = "Copies to your destination folder. Songs already on the phone are skipped, and nothing is deleted.";
    }

    /// <summary>Double-clicking a song shows its artist. The grid also reports double-clicks on its headings and scroll bars; those don't count.</summary>
    private void Grid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (VisualTree.Ancestor<DataGridRow>(e.OriginalSource as DependencyObject, TrackGrid) is { Item: Core.Library.Track t }) Vm?.ShowArtistCommand.Execute(t);
    }
}
