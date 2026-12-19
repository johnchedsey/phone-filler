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
        // Reopen where it was last closed; the first time, centred at the default size.
        if (_vm.Settings.MainWindow is { IsUsable: true }) WindowStartupLocation = WindowStartupLocation.Manual;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowPlacement.Apply(this, _vm.Settings.MainWindow);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (WindowPlacement.Capture(this) is { IsUsable: true } bounds) _vm.Settings.MainWindow = bounds;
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
