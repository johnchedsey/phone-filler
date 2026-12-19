using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using PhoneFiller.App.QuickSend;
using PhoneFiller.App.Tray;
using PhoneFiller.App.ViewModels;

namespace PhoneFiller.App;

public partial class App : Application
{
    private QuickSendIpc? _ipc;
    private SingleInstance? _instance;
    private TrayIcon? _tray;
    private MainViewModel? _vm;
    private MainWindow? _window;

    /// <summary>True once the user chose Quit (or Windows is logging off); the main window then really closes.</summary>
    public bool IsQuitting { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnUnhandled;
        base.OnStartup(e);

        // Scriptable (un)registration of the Explorer menu entries.
        if (e.Args is ["--register-explorer"] or ["--unregister-explorer"])
        {
            if (e.Args[0] == "--register-explorer")
                ExplorerIntegration.Register(Environment.ProcessPath!, Core.Settings.SettingsStore.Load().Extensions);
            else
                ExplorerIntegration.Unregister();
            Shutdown();
            return;
        }

        // Explorer context menu: PhoneFiller.exe --send "<file or folder>"
        if (e.Args.Length >= 2 && e.Args[0].Equals("--send", StringComparison.OrdinalIgnoreCase))
        {
            var paths = e.Args.Skip(1).ToList();
            _ipc = QuickSendIpc.TryBecomeCollector();
            if (_ipc == null && QuickSendIpc.TryForward(paths))
            {
                Shutdown(); // another process is collecting this selection
                return;
            }
            var vm = new QuickSendViewModel(paths, _ipc);
            _ipc?.StartServer();
            new QuickSendWindow(vm).Show();
            return;
        }

        // Main app: one instance per user (it owns the library watcher). A second launch brings the first one forward;
        // a second --background launch (login entry while already running) just exits.
        var background = e.Args.Any(a => a.Equals("--background", StringComparison.OrdinalIgnoreCase));
        _instance = SingleInstance.TryAcquire();
        if (_instance == null)
        {
            if (!background) SingleInstance.SignalExisting();
            Shutdown();
            return;
        }

        ShutdownMode = ShutdownMode.OnExplicitShutdown; // closing the window hides it to the tray
        _vm = new MainViewModel();
        try { StartupRegistration.Sync(_vm.Settings); _vm.SaveSettings(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException) { /* leave as is */ }

        _tray = new TrayIcon();
        _tray.OpenRequested += ShowMainWindow;
        _tray.RescanRequested += () => _vm.LibraryService.RequestFullScan("rescan requested from the tray");
        _tray.QuitRequested += Quit;
        _vm.LibraryService.StatusChanged += () => Dispatcher.BeginInvoke(UpdateTooltip);
        UpdateTooltip();

        _instance.ShowRequested += () => Dispatcher.BeginInvoke(ShowMainWindow);
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SessionEnding += (_, _) => IsQuitting = true;

        _window = new MainWindow(_vm);
        if (!background) _window.Show();
        _ = _vm.InitializeAsync(visible: !background);
    }

    private void UpdateTooltip() => _tray?.SetTooltip("Phone Filler · " + _vm!.LibraryService.Status);

    public void ShowMainWindow()
    {
        if (_window == null || _vm == null) return;
        if (!_window.IsVisible)
        {
            _window.Show();
            _ = _vm.SetWindowVisibleAsync(true);
        }
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
        // Windows may refuse focus to a background process; a brief Topmost flip still brings the window to the front.
        _window.Topmost = true;
        _window.Topmost = false;
        _window.Focus();
    }

    /// <summary>Called by the main window after it hid itself instead of closing.</summary>
    public void OnHiddenToTray()
    {
        if (_vm == null || _tray == null || _vm.Settings.TrayHintShown) return;
        _vm.Settings.TrayHintShown = true;
        _vm.SaveSettings();
        _tray.ShowBalloon("Phone Filler is still running",
            "It keeps your library up to date in the background. Right-click the tray icon to quit.");
    }

    private void Quit()
    {
        if (_vm == null) { Shutdown(); return; }
        if (_vm.Transfer.IsRunning)
        {
            ShowMainWindow();
            var r = MessageBox.Show(_window!, "A transfer is running. Stop it and quit? You can resume it next time.",
                "Phone Filler", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (r != MessageBoxResult.OK) return;
            _vm.Transfer.CancelCommand.Execute(null);
        }
        IsQuitting = true;
        _window?.Close();
        Shutdown();
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        // Changes made while asleep (or on another PC sharing the drive) aren't reported to the watcher.
        if (e.Mode == PowerModes.Resume && _vm is { Settings.WatchLibrary: true }) _vm.LibraryService.RequestFullScan("resumed from sleep");
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _vm?.SaveSettings();
        _vm?.LibraryService.Dispose();
        _tray?.Dispose();
        _instance?.Dispose();
        _ipc?.Dispose();
        base.OnExit(e);
    }

    // Keep the app alive on unexpected UI errors; the transfer journal makes any interrupted run resumable.
    private static void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(e.Exception.Message, "Phone Filler — unexpected error", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
