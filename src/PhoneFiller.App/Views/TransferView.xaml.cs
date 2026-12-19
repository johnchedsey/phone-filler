using System.Collections.Specialized;
using System.Windows.Controls;
using PhoneFiller.App.ViewModels;

namespace PhoneFiller.App.Views;

public partial class TransferView : UserControl
{
    public TransferView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.NewValue is TransferViewModel vm)
                vm.Log.CollectionChanged += (_, args) =>
                {
                    if (args.Action == NotifyCollectionChangedAction.Add && LogList.Items.Count > 0)
                        LogList.ScrollIntoView(LogList.Items[^1]);
                };
        };
    }

    private void QuotaGrid_CellEditEnding(object? sender, DataGridCellEditEndingEventArgs e)
    {
        // Let the binding commit first, then persist.
        Dispatcher.BeginInvoke(() => (DataContext as TransferViewModel)?.QuotasEdited());
    }
}
