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
            if (e.NewValue is LibraryViewModel vm) vm.PropertyChanged += OnVmPropertyChanged;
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

    private void Grid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (TrackGrid.SelectedItem is Core.Library.Track t) Vm?.ShowArtistCommand.Execute(t);
    }
}
