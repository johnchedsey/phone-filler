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
                    if (args.Action == NotifyCollectionChangedAction.Add) ScrollLogToEnd();
                };
        };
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
