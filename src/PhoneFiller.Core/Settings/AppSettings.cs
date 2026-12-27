using System.Text.Json;
using System.Text.Json.Serialization;
using PhoneFiller.Core.Device;
using PhoneFiller.Core.Selection;

namespace PhoneFiller.Core.Settings;

public sealed class FilterProfile
{
    public string Name { get; set; } = "Default";
    public List<string> IncludeGenres { get; set; } = [];
    public List<string> ExcludeGenres { get; set; } = [];
    public List<ArtistQuota> Quotas { get; set; } = [];
    public SelectionMode Mode { get; set; } = SelectionMode.Tracks;
    public double CapGb { get; set; } = 50;
    /// <summary>Song length limits for random single tracks (not whole albums); null = no limit.</summary>
    public int? MinLengthSeconds { get; set; }
    public int? MaxLengthSeconds { get; set; }

    [JsonIgnore]
    public LengthFilter Length => new(MinLengthSeconds, MaxLengthSeconds);
}

/// <summary>Per-phone folders, keyed by hardware id so they survive switching USB ↔ WiFi.</summary>
public sealed class DeviceSettings
{
    /// <summary>Folders Phone Filler never modifies; their songs count as already on the phone. May sit inside the target.</summary>
    public List<string> ProtectedFolders { get; set; } = [];
    public string? TargetFolder { get; set; }
    /// <summary>
    /// Folders, and since v0.13.1 also single files, inside a protected folder that the user may change by hand on the Phone
    /// page. Replace, transfers and duplicate detection don't look at this: to them everything stays protected.
    /// </summary>
    public List<string> UnlockedFolders { get; set; } = [];

    /// <summary>Settings from before v0.4 had a single "ProtectedFolder"; it is read into <see cref="ProtectedFolders"/> and not written back.</summary>
    [JsonPropertyName("ProtectedFolder"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyProtectedFolder
    {
        get => null;
        set
        {
            if (!string.IsNullOrWhiteSpace(value) && !ProtectedFolders.Contains(value, StringComparer.OrdinalIgnoreCase))
                ProtectedFolders.Add(value);
        }
    }
}

/// <summary>
/// A window's restored (not maximized) bounds in screen pixels, plus whether it was maximized. Windows moves the window
/// back on screen if the monitor it was on is gone.
/// </summary>
public sealed record WindowBounds(int Left, int Top, int Right, int Bottom, bool Maximized)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsUsable => Right - Left >= 200 && Bottom - Top >= 150;
}

/// <summary>Light or dark mode; System follows the Windows setting.</summary>
public enum AppTheme { System, Light, Dark }

public sealed class AppSettings
{
    public static readonly string[] DefaultExtensions = ["mp3", "flac", "m4a", "aac", "ogg", "opus", "wav", "wma"];

    public List<string> LibraryRoots { get; set; } = [];
    public List<string> Extensions { get; set; } = [.. DefaultExtensions];
    public string? AdbPath { get; set; }
    public double ReserveGb { get; set; } = 1;
    public bool MediaScanAfterTransfer { get; set; } = true;
    /// <summary>Watch library folders and update the index automatically.</summary>
    public bool WatchLibrary { get; set; } = true;
    /// <summary>Start hidden in the tray at Windows login (HKCU Run key).</summary>
    public bool StartWithWindows { get; set; } = true;
    /// <summary>Set once the Run key was first written, so a later "off" choice is respected.</summary>
    public bool StartupConfigured { get; set; }
    public bool TrayHintShown { get; set; }
    /// <summary>Main window position and size from the last time it was closed; null = default centred size.</summary>
    public WindowBounds? MainWindow { get; set; }
    public AppTheme Theme { get; set; } = AppTheme.System;
    /// <summary>Library grid columns the user hid, by sort field (e.g. "Path", "Bitrate"). Empty = all shown.</summary>
    public List<string> HiddenLibraryColumns { get; set; } = [];
    /// <summary>The same for the Transfer page's queue.</summary>
    public List<string> HiddenQueueColumns { get; set; } = [];
    /// <summary>The Phone page's right-hand panel (current folders, USB and WiFi setup) is shown.</summary>
    public bool ShowPhoneInfoPanel { get; set; } = true;
    /// <summary>The Library page's own genre filter. It only changes what is shown there; transfers use <see cref="Current"/>.</summary>
    public List<string> LibraryIncludeGenres { get; set; } = [];
    public List<string> LibraryExcludeGenres { get; set; } = [];
    public Dictionary<string, DeviceSettings> Devices { get; set; } = [];
    public string? LastWifiAddress { get; set; }
    /// <summary>Phones used over WiFi before; Phone Filler reconnects them by itself when no phone is connected.</summary>
    public List<PairedPhone> PairedPhones { get; set; } = [];
    public FilterProfile Current { get; set; } = new();
    public List<FilterProfile> Profiles { get; set; } = [];

    /// <summary>Adds or updates a phone in <see cref="PairedPhones"/>. Null values keep what was stored.</summary>
    public PairedPhone RememberPairedPhone(string id, string? name = null, string? address = null)
    {
        var phone = PairedPhones.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
        if (phone == null) PairedPhones.Add(phone = new PairedPhone { Id = id });
        if (!string.IsNullOrWhiteSpace(name)) phone.Name = name;
        if (!string.IsNullOrWhiteSpace(address)) phone.LastAddress = address;
        return phone;
    }

    public DeviceSettings ForDevice(string hardwareId)
    {
        if (!Devices.TryGetValue(hardwareId, out var d)) Devices[hardwareId] = d = new DeviceSettings();
        return d;
    }

    /// <summary>
    /// Folders that Android or other apps own at the top of a storage volume. Replace would wipe photos, downloads and
    /// the like, so they can't be the target (a folder of your own inside one can). Music is not on the list.
    /// </summary>
    public static readonly string[] SystemFolders =
        ["Alarms", "Audiobooks", "DCIM", "Documents", "Download", "Movies", "Notifications", "Pictures", "Podcasts", "Recordings", "Ringtones"];

    /// <summary>
    /// Returns an error message if the folders are unsafe, else null. A protected folder may sit inside the target
    /// (Replace then clears everything else); the target may not be, or be inside, a protected folder. Storage roots,
    /// Android/ and the system folders above are refused as targets.
    /// </summary>
    public static string? ValidateFolders(string? target, IReadOnlyCollection<string> protectedFolders)
    {
        if (string.IsNullOrWhiteSpace(target)) return "Choose a destination folder on the phone.";
        var t = RemotePath.Normalize(target);
        if (RemotePath.HasDotSegment(t)) return "The destination folder's path can't contain '.' or '..'.";
        if (RemotePath.IsStorageRoot(t))
            return "The destination can't be the phone's whole storage. Choose a folder in it, such as /storage/emulated/0/Music/Random.";
        if (RemotePath.SplitStorageRoot(t) is { Below.Length: > 0 } s)
        {
            if (s.Below[0].Equals("Android", StringComparison.OrdinalIgnoreCase))
                return "The destination can't be in the Android folder, because apps keep their data there.";
            if (s.Below.Length == 1 && SystemFolders.FirstOrDefault(f => f.Equals(s.Below[0], StringComparison.OrdinalIgnoreCase)) is { } sys)
                return $"{sys} is a system folder, and Replace would delete everything in it. Choose a separate folder, " +
                       $"for example {RemotePath.Combine(s.Root, "Music", "Random")}.";
        }
        if (ProtectedPaths.Covering(t, protectedFolders) is { } p)
            return RemotePath.IsSame(p, t)
                ? "The destination can't also be a protected folder."
                : $"The destination can't be inside the protected folder {p}.";
        return null;
    }
}

public enum SettingsLoadStatus
{
    Ok,
    /// <summary>No settings file yet (first run).</summary>
    Missing,
    /// <summary>settings.json was damaged or missing; the last good copy (settings.json.bak) was loaded instead.</summary>
    RestoredFromBackup,
    /// <summary>Neither settings.json nor its backup could be read. <see cref="SettingsLoadResult.Settings"/> holds defaults,
    /// which must not be saved over the file without asking: they would forget the protected folders.</summary>
    Unreadable,
}

public sealed record SettingsLoadResult(AppSettings Settings, SettingsLoadStatus Status, string? Problem = null);

public static class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string BackupPath(string path) => path + ".bak";
    public static string DamagedCopyPath(string path) => path + ".bad";

    /// <summary>Loads the settings, or defaults when there are none. See <see cref="LoadDetailed"/> to tell the cases apart.</summary>
    public static AppSettings Load(string? path = null) => LoadDetailed(path).Settings;

    /// <summary>
    /// Loads settings.json. A damaged file is copied to settings.json.bad and the backup from the last save is used;
    /// if that fails too the result is <see cref="SettingsLoadStatus.Unreadable"/>. Briefly locked files are retried.
    /// </summary>
    public static SettingsLoadResult LoadDetailed(string? path = null)
    {
        path ??= AppPaths.SettingsFile;
        string? problem;
        if (!File.Exists(path))
        {
            if (TryRead(BackupPath(path), out var fromBackup, out _))
                return new SettingsLoadResult(fromBackup, SettingsLoadStatus.RestoredFromBackup, "settings.json was missing");
            return new SettingsLoadResult(new AppSettings(), SettingsLoadStatus.Missing);
        }
        if (TryRead(path, out var settings, out problem)) return new SettingsLoadResult(settings, SettingsLoadStatus.Ok);

        try { File.Copy(path, DamagedCopyPath(path), overwrite: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* keep going: the backup may still load */ }
        if (TryRead(BackupPath(path), out var backup, out _))
            return new SettingsLoadResult(backup, SettingsLoadStatus.RestoredFromBackup, problem);
        return new SettingsLoadResult(new AppSettings(), SettingsLoadStatus.Unreadable, problem);
    }

    private static bool TryRead(string path, out AppSettings settings, out string? problem)
    {
        settings = new AppSettings();
        problem = null;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                // Share everything: the main app may be replacing the file while a quick-send reads it.
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (JsonSerializer.Deserialize<AppSettings>(fs, Options) is not { } s)
                {
                    problem = "settings.json is empty (null)";
                    return false;
                }
                settings = s;
                return true;
            }
            catch (FileNotFoundException) { problem = "the file is missing"; return false; }
            catch (DirectoryNotFoundException) { problem = "the file is missing"; return false; }
            catch (JsonException ex) { problem = "it is damaged: " + ex.Message; return false; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problem = "it could not be read: " + ex.Message;
                if (attempt >= 5) return false;
                Thread.Sleep(100);
            }
        }
    }

    private static bool IsDamaged(string path)
    {
        try { return JsonSerializer.Deserialize<AppSettings>(File.ReadAllBytes(path), Options) is null; }
        catch (JsonException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Writes the settings to a temp file, flushes it to disk, and swaps it in. The previous file becomes
    /// settings.json.bak, so a damaged file (a power cut, a bad edit) can be recovered from the last good save.
    /// A damaged settings.json never replaces the backup.
    /// </summary>
    public static void Save(AppSettings settings, string? path = null)
    {
        path ??= AppPaths.SettingsFile;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(settings, Options);
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            fs.Write(bytes);
            fs.Flush(flushToDisk: true);
        }
        if (File.Exists(path))
            File.Replace(tmp, path, IsDamaged(path) ? null : BackupPath(path), ignoreMetadataErrors: true);
        else
            File.Move(tmp, path);
    }
}
