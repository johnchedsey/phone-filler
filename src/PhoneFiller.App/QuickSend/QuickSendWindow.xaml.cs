using System.Windows;

namespace PhoneFiller.App.QuickSend;

public partial class QuickSendWindow : Window
{
    public QuickSendWindow(QuickSendViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        vm.RequestClose += () => Dispatcher.BeginInvoke(Close);
        Loaded += async (_, _) =>
        {
            Topmost = false; // came to front on open; don't stay pinned above everything
            await vm.RunAsync();
        };
        Closing += (_, _) => { if (vm.IsWorking) vm.CancelCommand.Execute(null); };
    }
}
