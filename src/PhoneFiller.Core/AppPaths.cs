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
    /// <summary>The hand-picked part of the transfer queue (<see cref="Selection.TransferQueue"/>).</summary>
    public static string QueueFile => Path.Combine(DataDir, "queue.json");
    public static string LogFile => Path.Combine(DataDir, "phonefiller.log");
    /// <summary>Per-phone transfer leases (<see cref="Transfer.DeviceLease"/>).</summary>
    public static string LocksDir => Path.Combine(DataDir, "locks");
}
