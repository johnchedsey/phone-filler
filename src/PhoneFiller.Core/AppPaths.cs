namespace PhoneFiller.Core;

public static class AppPaths
{
    /// <summary>
    /// %LOCALAPPDATA%\PhoneFiller — library.db, settings.json, platform-tools\.
    /// Override with the PHONEFILLER_DATA environment variable (handy for testing with a throwaway library).
    /// </summary>
    public static string DataDir { get; set; } =
        Environment.GetEnvironmentVariable("PHONEFILLER_DATA") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PhoneFiller");

    public static string DatabaseFile => Path.Combine(DataDir, "library.db");
    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
}
