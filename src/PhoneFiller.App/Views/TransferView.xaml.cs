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

    /// <summary>Enter in a number box applies it (leaving the box does too).</summary>
    private void Count_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter || sender is not TextBox box) return;
        box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        box.SelectAll();
        e.Handled = true;
    }
}
