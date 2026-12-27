using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using PhoneFiller.App.QuickSend;
using PhoneFiller.App.Tray;
using PhoneFiller.App.ViewModels;
using PhoneFiller.Core;
using PhoneFiller.Core.Settings;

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
        KeyboardSupport.Register();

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
            ThemeManager.Start(SettingsStore.LoadDetailed().Settings.Theme);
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
        AppLog.Start(AppPaths.LogFile);
        TaskScheduler.UnobservedTaskException += (_, ev) => { AppLog.Error("Unobserved task exception", ev.Exception); ev.SetObserved(); };
        AppDomain.CurrentDomain.UnhandledException += (_, ev) => AppLog.Write("FATAL unhandled exception: " + ev.ExceptionObject);

        // Before anything can save: a damaged settings file must not be replaced by defaults without asking.
        if (LoadSettings() is not { } settings)
        {
            Shutdown();
            return;
        }
        ThemeManager.Start(settings.Theme);
        _vm = new MainViewModel(settings);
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

    /// <summary>
    /// Loads settings.json. A damaged file is replaced by its backup from the last save (with a note to check the
    /// protected folders); if neither can be read, the user decides between defaults and quitting. Null = quit.
    /// </summary>
    private static AppSettings? LoadSettings()
    {
        var r = SettingsStore.LoadDetailed();
        var file = AppPaths.SettingsFile;
        switch (r.Status)
        {
            case SettingsLoadStatus.RestoredFromBackup:
                AppLog.Write($"Settings restored from {SettingsStore.BackupPath(file)}: {r.Problem}");
                MessageBox.Show(
                    $"Phone Filler's settings file couldn't be used ({r.Problem}), so your last saved copy was loaded instead." +
                    (File.Exists(SettingsStore.DamagedCopyPath(file)) ? $"\n\nThe damaged file was kept as {SettingsStore.DamagedCopyPath(file)}." : "") +
                    "\n\nCheck that your destination and protected folders are right on the Phone page.",
                    "Settings restored", MessageBoxButton.OK, MessageBoxImage.Information);
                return r.Settings;

            case SettingsLoadStatus.Unreadable:
                AppLog.Write($"Settings unreadable, no usable backup: {r.Problem}");
                var kept = File.Exists(SettingsStore.DamagedCopyPath(file))
                    ? $" (a copy of the damaged file is kept at {SettingsStore.DamagedCopyPath(file)})" : "";
                var answer = MessageBox.Show(
                    $"Phone Filler can't read its settings file:\n\n{file}\n\n{r.Problem}\n\nThe backup couldn't be read either.\n\n" +
                    "If you start with default settings, Phone Filler forgets your library folders, your destination folder and which folders are protected. " +
                    "Set them again before you use Replace, or it could delete music you meant to keep.\n\n" +
                    $"Yes: start with default settings{kept}.\nNo: quit, so you can fix or restore the file first.",
                    "Can't read settings", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                return answer == MessageBoxResult.Yes ? r.Settings : null;

            default:
                return r.Settings;
        }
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
            "It keeps your library up to date in the background. To exit, right-click the tray icon and choose Quit.");
    }

    private void Quit()
    {
        if (_vm == null) { Shutdown(); return; }
        if (_vm.Transfer.IsRunning)
        {
            ShowMainWindow();
            var r = MessageBox.Show(_window!, "A transfer is running. Stop it and quit? You can resume it later.",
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
        ThemeManager.Stop();
        _vm?.SaveSettings();
        _vm?.LibraryService.Dispose();
        _tray?.Dispose();
        _instance?.Dispose();
        _ipc?.Dispose();
        base.OnExit(e);
    }

    // Keep the app alive on unexpected UI errors; the transfer journal makes any interrupted run resumable.
    private static bool _errorShown;
    private static int _errorsWhileShown;

    /// <summary>
    /// Logs the error and shows one message. A message box keeps the UI running, so an error that comes back on every
    /// redraw would open box upon box until the stack overflows (and a running transfer dies with the app). Hence:
    /// never more than one box, opened after the failing work has unwound; repeats are only logged, up to a limit.
    /// </summary>
    private static void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        if (_errorShown)
        {
            if (++_errorsWhileShown <= 5) AppLog.Error("Unhandled UI exception (another error is being shown)", e.Exception);
            return;
        }
        _errorShown = true;
        _errorsWhileShown = 0;
        AppLog.Error("Unhandled UI exception", e.Exception);
        var message = e.Exception.Message;
        Current.Dispatcher.BeginInvoke(() =>
        {
            try { MessageBox.Show(message, "Something went wrong", MessageBoxButton.OK, MessageBoxImage.Error); }
            finally
            {
                if (_errorsWhileShown > 5) AppLog.Write($"The error came back {_errorsWhileShown:N0} times while its message was open.");
                _errorShown = false;
            }
        });
    }
}
