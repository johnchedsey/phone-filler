using System.ComponentModel;
using System.Windows;
using PhoneFiller.App.ViewModels;

namespace PhoneFiller.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;

    public MainWindow(MainViewModel vm)
    {
        InitializeComponent();
        Title = $"Phone Filler v{Core.AppVersion.Current}";
        _vm = vm;
        DataContext = _vm;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _vm.SaveSettings();
        if (Application.Current is App { IsQuitting: false } app)
        {
            // Close = hide to the tray; the library watcher (and any running transfer) keeps going.
            e.Cancel = true;
            Hide();
            _ = _vm.SetWindowVisibleAsync(false);
            app.OnHiddenToTray();
            return;
        }
        base.OnClosing(e);
    }
}
