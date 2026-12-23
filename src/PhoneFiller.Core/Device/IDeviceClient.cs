namespace PhoneFiller.Core.Device;

/// <param name="Serial">adb serial used to address the device (USB serial or ip:port for WiFi).</param>
/// <param name="State">"device" when usable; "unauthorized", "offline", ... otherwise.</param>
public sealed record DeviceInfo(string Serial, string State, string Model, bool IsWifi)
{
    public bool IsReady => State == "device";
    public override string ToString() => $"{Model} ({(IsWifi ? "WiFi" : "USB")}) {(IsReady ? "" : "– " + State)}".Trim();
}

public sealed record RemoteEntry(string Name, string FullPath, bool IsDirectory, long Size);

public class DeviceException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A rename was refused because something already has the destination name (nothing is ever overwritten).</summary>
public sealed class DestinationExistsException(string path)
    : DeviceException($"Something with this name is already on the phone, so it was left as it is: {path}")
{
    public string Path { get; } = path;
}

/// <summary>Everything the app does to a phone goes through this interface (fakeable in tests).</summary>
public interface IDeviceClient
{
    Task<IReadOnlyList<DeviceInfo>> ListDevicesAsync(CancellationToken ct = default);
    /// <summary>A stable id for the physical phone (ro.serialno), identical over USB and WiFi.</summary>
    Task<string> GetHardwareIdAsync(string serial, CancellationToken ct = default);
    /// <summary>
    /// The entries directly inside <paramref name="path"/>; empty if the folder doesn't exist. Throws
    /// <see cref="DeviceException"/> if the listing failed or was cut off, so a failure never looks like an empty folder.
    /// </summary>
    Task<IReadOnlyList<RemoteEntry>> ListDirectoryAsync(string serial, string path, CancellationToken ct = default);
    /// <summary>All regular files below <paramref name="path"/>, with sizes. Same error rules as <see cref="ListDirectoryAsync"/>.</summary>
    Task<IReadOnlyList<RemoteEntry>> ListFilesRecursiveAsync(string serial, string path, CancellationToken ct = default);
    /// <summary>Size of a remote file, or null if it does not exist.</summary>
    Task<long?> GetFileSizeAsync(string serial, string path, CancellationToken ct = default);
    Task<long> GetFreeSpaceAsync(string serial, string path, CancellationToken ct = default);
    Task PushFileAsync(string serial, string localPath, string remotePath, IProgress<long>? bytesSent, CancellationToken ct = default);
    /// <summary>Times a small upload that the phone throws away (nothing is stored). Bytes per second.</summary>
    Task<double> MeasureSpeedAsync(string serial, CancellationToken ct = default);
    Task MakeDirectoryAsync(string serial, string path, CancellationToken ct = default);
    /// <summary>Renames <paramref name="from"/>. Never overwrites: throws <see cref="DestinationExistsException"/> if <paramref name="to"/> exists.</summary>
    Task MoveAsync(string serial, string from, string to, CancellationToken ct = default);
    Task DeleteAsync(string serial, string path, CancellationToken ct = default);
    Task<string> ShellAsync(string serial, string command, CancellationToken ct = default);
}
