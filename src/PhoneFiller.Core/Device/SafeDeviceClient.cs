namespace PhoneFiller.Core.Device;

public sealed class ProtectedPathException(string message) : DeviceException(message);

/// <summary>
/// Decorator that enforces the safety rule centrally: no write, move or delete may touch the
/// protected folders (or any folder that contains one). All app code talks to the phone through this.
/// </summary>
/// <param name="unlockedFolders">Files and folders inside a protected folder that may be changed all the same. Only for what the user does
/// by hand on the Phone page (<see cref="PhoneFileManager"/>, "New folder here"): transfers must leave this out.</param>
public sealed class SafeDeviceClient(
    IDeviceClient inner, Func<IReadOnlyCollection<string>> protectedFolders, Func<IReadOnlyCollection<string>>? unlockedFolders = null) : IDeviceClient
{
    /// <summary>
    /// The same guard with some more paths unlocked, for renaming something unlocked: its new name lies in the protected
    /// parent. Protected folders themselves stay locked.
    /// </summary>
    internal SafeDeviceClient AlsoUnlocking(params string[] paths) =>
        new(inner, protectedFolders, () => [.. unlockedFolders?.Invoke() ?? [], .. paths]);

    private string? Locking(string path) => ProtectedPaths.Locking(path, protectedFolders(), unlockedFolders?.Invoke());

    /// <summary>The phone's shell resolves "." and "..", which the path checks below don't, so such paths are refused.</summary>
    private static void GuardShape(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ProtectedPathException("Refusing an empty phone path");
        if (RemotePath.HasDotSegment(path))
            throw new ProtectedPathException($"Refusing a phone path with '.' or '..' in it: {path}");
    }

    private void GuardWrite(string path)
    {
        GuardShape(path);
        if (Locking(path) is { } p)
            throw new ProtectedPathException($"Refusing to modify protected folder '{p}': {path}");
    }

    /// <summary>Rules for anything that disappears from its place: deleted, or moved away.</summary>
    private void GuardRemove(string path, string verb)
    {
        GuardShape(path);
        if (Locking(path) is { } p)
            throw new ProtectedPathException($"Refusing to {verb} '{path}': it is inside the protected folder '{p}'");
        if (ProtectedPaths.Inside(path, protectedFolders()) is [var inner1, ..])
            throw new ProtectedPathException($"Refusing to {verb} '{path}': it contains the protected folder '{inner1}'");
        if (RemotePath.IsStorageRoot(path)) // "/", "/storage", "/storage/emulated/0", "/storage/emulated/10", an SD card…
            throw new ProtectedPathException($"Refusing to {verb} the top-level path '{path}'");
    }

    public Task<IReadOnlyList<DeviceInfo>> ListDevicesAsync(CancellationToken ct = default) => inner.ListDevicesAsync(ct);
    public Task<string> GetHardwareIdAsync(string serial, CancellationToken ct = default) => inner.GetHardwareIdAsync(serial, ct);
    public Task<IReadOnlyList<RemoteEntry>> ListDirectoryAsync(string serial, string path, CancellationToken ct = default) => inner.ListDirectoryAsync(serial, path, ct);
    public Task<IReadOnlyList<RemoteEntry>> ListFilesRecursiveAsync(string serial, string path, CancellationToken ct = default) => inner.ListFilesRecursiveAsync(serial, path, ct);
    public Task<long?> GetFileSizeAsync(string serial, string path, CancellationToken ct = default) => inner.GetFileSizeAsync(serial, path, ct);
    public Task<long> GetFreeSpaceAsync(string serial, string path, CancellationToken ct = default) => inner.GetFreeSpaceAsync(serial, path, ct);
    public Task<string> ShellAsync(string serial, string command, CancellationToken ct = default) => inner.ShellAsync(serial, command, ct);

    public Task<double> MeasureSpeedAsync(string serial, CancellationToken ct = default) => inner.MeasureSpeedAsync(serial, ct);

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
        GuardRemove(from, "move"); // moving a folder that holds a protected folder would relocate it
        GuardWrite(to);
        return inner.MoveAsync(serial, from, to, ct);
    }

    public Task DeleteAsync(string serial, string path, CancellationToken ct = default)
    {
        GuardRemove(path, "delete");
        return inner.DeleteAsync(serial, path, ct);
    }
}
