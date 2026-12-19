using Microsoft.Win32;

namespace PhoneFiller.App;

/// <summary>"Start with Windows": HKCU\...\Run\PhoneFiller = "&lt;exe&gt;" --background (per user, no admin).</summary>
public static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "PhoneFiller";

    public static string Command(string exe) => $"\"{exe}\" --background";

    public static string? Current()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue(ValueName) as string;
    }

    public static void Set(bool enabled)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled && Environment.ProcessPath is { } exe) k.SetValue(ValueName, Command(exe));
        else k.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    /// <summary>
    /// First run after install: register (the default the user chose). Afterwards keep the entry pointing at this exe
    /// if it is enabled. Skipped when PHONEFILLER_DATA is set (a sandbox/test run must not take over the login entry).
    /// </summary>
    public static void Sync(Core.Settings.AppSettings settings)
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PHONEFILLER_DATA"))) return;
        if (!settings.StartupConfigured)
        {
            settings.StartupConfigured = true;
            Set(settings.StartWithWindows);
            return;
        }
        if (settings.StartWithWindows && Environment.ProcessPath is { } exe && Current() != Command(exe)) Set(true);
    }
}
