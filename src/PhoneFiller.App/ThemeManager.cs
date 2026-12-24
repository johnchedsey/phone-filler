using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;
using PhoneFiller.Core.Settings;

namespace PhoneFiller.App;

/// <summary>
/// Light and dark mode: swaps the colour dictionary (Themes/Light.xaml or Dark.xaml, always the first merged one) and the
/// windows' title bars. In <see cref="AppTheme.System"/> it follows Windows' app mode, also when that changes while running.
/// </summary>
public static class ThemeManager
{
    private static AppTheme _choice;
    private static bool _started;

    public static bool IsDark { get; private set; }

    /// <summary>Call once, before the first window.</summary>
    public static void Start(AppTheme choice)
    {
        if (!_started)
        {
            _started = true;
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) => ApplyTitleBar((Window)s)));
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        }
        Apply(choice);
    }

    public static void Stop() => SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged; // a static event: it would keep us alive

    public static void Apply(AppTheme choice)
    {
        _choice = choice;
        var dark = choice == AppTheme.Dark || (choice == AppTheme.System && WindowsUsesDark());
        if (dark == IsDark) return; // App.xaml starts out light
        IsDark = dark;
        Application.Current.Resources.MergedDictionaries[0] =
            new ResourceDictionary { Source = new Uri($"pack://application:,,,/Themes/{(dark ? "Dark" : "Light")}.xaml") };
        foreach (Window w in Application.Current.Windows) ApplyTitleBar(w);
    }

    private static bool WindowsUsesDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    // Raised on a system thread, for all kinds of preferences; Apply does nothing unless the mode really changed.
    private static void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e) =>
        Application.Current?.Dispatcher.BeginInvoke(() => Apply(_choice));

    private const int DwmwaUseImmersiveDarkMode = 20;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private static void ApplyTitleBar(Window w)
    {
        var hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd == IntPtr.Zero) return; // done when it loads
        var on = IsDark ? 1 : 0;
        _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref on, sizeof(int)); // older Windows 10: keeps a light title bar
    }
}
