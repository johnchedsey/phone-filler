using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PhoneFiller.App.ViewModels;
using PhoneFiller.Core.Library;

namespace PhoneFiller.App.Views;

public partial class TransferView : UserControl
{
    private readonly ColumnChooser _columns;
    private readonly ColumnFitter _fitter;

    public TransferView()
    {
        InitializeComponent();
        _columns = new ColumnChooser(QueueGrid, keys => (DataContext as TransferViewModel)?.SaveHiddenColumns(keys));
        _fitter = new ColumnFitter(QueueGrid);
        DataContextChanged += (_, e) =>
        {
            if (e.NewValue is not TransferViewModel vm) return;
            _columns.Apply(vm.HiddenColumns);
            vm.PropertyChanging += (_, args) =>
            {
                if (args.PropertyName == nameof(TransferViewModel.QueueRows)) KeepQueuePlace();
            };
            vm.Log.CollectionChanged += (_, args) =>
            {
                if (args.Action == NotifyCollectionChangedAction.Add) ScrollLogToEnd();
            };
            // Show the artist just added, so its number can be set straight away. Posted, like the log's scrolling.
            vm.ArtistAdded += () => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, ArtistScroller.ScrollToEnd);
        };
    }

    private void ColumnsButton_Click(object sender, RoutedEventArgs e) => _columns.OpenBelow(ColumnsButton);

    private void QueueGrid_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (_columns.TryOpenForHeader(e)) return;
        SortMenuItem.Header = ColumnChooser.SortLabel(QueueGrid);
        FitMenuItem.Header = ColumnFitter.MenuLabel(QueueGrid);
        SortMenuItem.IsEnabled = FitMenuItem.IsEnabled = QueueGrid.CurrentColumn != null;
        RemoveMenuItem.IsEnabled = QueueGrid.SelectedItems.Count > 0 && DataContext is TransferViewModel { CanEditQueue: true };
    }

    private void KeepQueuePlace() => KeyboardSupport.KeepPlace(QueueGrid, x => (x as QueueRow)?.Track.Path);

    private void SortMenuItem_Click(object sender, RoutedEventArgs e) => SortByCurrentColumn();

    private void FitMenuItem_Click(object sender, RoutedEventArgs e) => _fitter.FitCurrent();

    private void QueueGrid_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.F3) return;
        SortByCurrentColumn();
        e.Handled = true;
    }

    /// <summary>What a click on the current column's heading does, for the keyboard.</summary>
    private void SortByCurrentColumn()
    {
        if (QueueGrid.CurrentColumn is not { } col) return;
        KeepQueuePlace();
        var dir = col.SortDirection == ListSortDirection.Ascending ? ListSortDirection.Descending : ListSortDirection.Ascending;
        foreach (var c in QueueGrid.Columns) c.SortDirection = null;
        QueueGrid.Items.SortDescriptions.Clear();
        QueueGrid.Items.SortDescriptions.Add(new SortDescription(col.SortMemberPath, dir));
        col.SortDirection = dir;
    }

    private void ArtistMatches_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Space or Key.Enter) || e.OriginalSource is not ListBoxItem { DataContext: ArtistEntry artist }) return;
        (DataContext as TransferViewModel)?.AddArtistCommand.Execute(artist.Name);
        ArtistSearchBox.Focus(); // the list of matches is gone now
        e.Handled = true;
    }

    private bool _scrollPending;

    /// <summary>
    /// Shows the newest log line, once the list has taken in every change. Scrolling inside CollectionChanged makes the
    /// ListBox lay itself out while it still has the old item count ("ItemsControl is inconsistent with its items source").
    /// </summary>
    private void ScrollLogToEnd()
    {
        if (_scrollPending) return;
        _scrollPending = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            _scrollPending = false;
            if (LogList.Items.Count > 0) LogList.ScrollIntoView(LogList.Items[^1]);
        });
    }

    /// <summary>Enter in a number box applies it (leaving the box does too).</summary>
    private void Count_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter || sender is not TextBox box) return;
        box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        box.SelectAll();
        e.Handled = true;
    }
}
