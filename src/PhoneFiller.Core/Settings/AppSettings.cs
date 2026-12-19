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
}

/// <summary>Per-phone folders, keyed by hardware id so they survive switching USB ↔ WiFi.</summary>
public sealed class DeviceSettings
{
    /// <summary>Folders Phone Filler never modifies; their songs count as already on the phone. May sit inside the target.</summary>
    public List<string> ProtectedFolders { get; set; } = [];
    public string? TargetFolder { get; set; }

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
    /// <summary>Library grid columns the user hid, by sort field (e.g. "Path", "Bitrate"). Empty = all shown.</summary>
    public List<string> HiddenLibraryColumns { get; set; } = [];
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
    /// Returns an error message if the folders are unsafe, else null. A protected folder may sit inside the target
    /// (Replace then clears everything else); the target may not be, or be inside, a protected folder.
    /// </summary>
    public static string? ValidateFolders(string? target, IReadOnlyCollection<string> protectedFolders)
    {
        if (string.IsNullOrWhiteSpace(target)) return "Choose a target folder on the phone.";
        var t = RemotePath.Normalize(target);
        if (t.Count(c => c == '/') < 3 || t.Equals(RemotePath.InternalStorage, StringComparison.OrdinalIgnoreCase))
            return "The target folder must be a sub-folder (e.g. /storage/emulated/0/Music/Random), not a storage root.";
        if (ProtectedPaths.Covering(t, protectedFolders) is { } p)
            return RemotePath.Normalize(p).Equals(t, StringComparison.OrdinalIgnoreCase)
                ? "The target folder can't also be a protected folder."
                : $"The target folder can't be inside the protected folder {p}.";
        return null;
    }
}

public static class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static AppSettings Load(string? path = null)
    {
        path ??= AppPaths.SettingsFile;
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Options) ?? new AppSettings();
        }
        catch (JsonException)
        {
            File.Copy(path, path + ".bad", overwrite: true);
        }
        return new AppSettings();
    }

    public static void Save(AppSettings settings, string? path = null)
    {
        path ??= AppPaths.SettingsFile;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Options));
        File.Move(tmp, path, overwrite: true);
    }
}
