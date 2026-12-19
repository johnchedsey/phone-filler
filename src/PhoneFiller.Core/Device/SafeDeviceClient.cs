namespace PhoneFiller.Core.Device;

public sealed class ProtectedPathException(string message) : DeviceException(message);

/// <summary>
/// Decorator that enforces the safety rule centrally: no write, move or delete may touch the
/// protected folders (or any folder that contains one). All app code talks to the phone through this.
/// </summary>
public sealed class SafeDeviceClient(IDeviceClient inner, Func<IReadOnlyCollection<string>> protectedFolders) : IDeviceClient
{
    private void GuardWrite(string path)
    {
        if (ProtectedPaths.Covering(path, protectedFolders()) is { } p)
            throw new ProtectedPathException($"Refusing to modify protected folder '{p}': {path}");
    }

    private void GuardDelete(string path)
    {
        var folders = protectedFolders();
        if (ProtectedPaths.Covering(path, folders) is { } p)
            throw new ProtectedPathException($"Refusing to delete '{path}': it is inside the protected folder '{p}'");
        if (ProtectedPaths.Inside(path, folders) is [var inner1, ..])
            throw new ProtectedPathException($"Refusing to delete '{path}': it contains the protected folder '{inner1}'");
        var n = RemotePath.Normalize(path);
        if (n.Count(c => c == '/') < 3) // e.g. "/", "/storage", "/storage/emulated", "/storage/emulated/0"
            throw new ProtectedPathException($"Refusing to delete top-level path '{path}'");
        if (RemotePath.Normalize(path).Equals(RemotePath.InternalStorage, StringComparison.OrdinalIgnoreCase))
            throw new ProtectedPathException("Refusing to delete internal storage root");
    }

    public Task<IReadOnlyList<DeviceInfo>> ListDevicesAsync(CancellationToken ct = default) => inner.ListDevicesAsync(ct);
    public Task<string> GetHardwareIdAsync(string serial, CancellationToken ct = default) => inner.GetHardwareIdAsync(serial, ct);
    public Task<IReadOnlyList<RemoteEntry>> ListDirectoryAsync(string serial, string path, CancellationToken ct = default) => inner.ListDirectoryAsync(serial, path, ct);
    public Task<IReadOnlyList<RemoteEntry>> ListFilesRecursiveAsync(string serial, string path, CancellationToken ct = default) => inner.ListFilesRecursiveAsync(serial, path, ct);
    public Task<long?> GetFileSizeAsync(string serial, string path, CancellationToken ct = default) => inner.GetFileSizeAsync(serial, path, ct);
    public Task<long> GetFreeSpaceAsync(string serial, string path, CancellationToken ct = default) => inner.GetFreeSpaceAsync(serial, path, ct);
    public Task<string> ShellAsync(string serial, string command, CancellationToken ct = default) => inner.ShellAsync(serial, command, ct);

    public Task PushFileAsync(string serial, string localPath, string remotePath, IProgress<long>? bytesSent, CancellationToken ct = default)
    {
        GuardWrite(remotePath);
        return inner.PushFileAsync(serial, localPath, remotePath, bytesSent, ct);
    }

    public Task MakeDirectoryAsync(string serial, string path, CancellationToken ct = default)
    {
        GuardWrite(path);
        return inner.MakeDirectoryAsync(serial, path, ct);
    }

    public Task MoveAsync(string serial, string from, string to, CancellationToken ct = default)
    {
        GuardWrite(from);
        GuardWrite(to);
        return inner.MoveAsync(serial, from, to, ct);
    }

    public Task DeleteAsync(string serial, string path, CancellationToken ct = default)
    {
        GuardDelete(path);
        return inner.DeleteAsync(serial, path, ct);
    }
}
