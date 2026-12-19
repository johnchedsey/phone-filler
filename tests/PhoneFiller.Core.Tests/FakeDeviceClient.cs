using PhoneFiller.Core.Device;

namespace PhoneFiller.Core.Tests;

/// <summary>In-memory phone: remote path → size. Can simulate a cable pull after N bytes.</summary>
public sealed class FakeDeviceClient : IDeviceClient
{
    public const string Serial = "FAKE123";
    public Dictionary<string, long> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool Connected { get; set; } = true;
    /// <summary>When set, the push that crosses this many total bytes "pulls the cable".</summary>
    public long? DisconnectAfterBytes { get; set; }
    public long TotalBytesPushed { get; private set; }
    public List<string> Pushes { get; } = [];

    private void EnsureConnected()
    {
        if (!Connected) throw new IOException("device offline");
    }

    public Task<IReadOnlyList<DeviceInfo>> ListDevicesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<DeviceInfo>>(Connected ? [new DeviceInfo(Serial, "device", "Fake Phone", false)] : []);

    public Task<string> GetHardwareIdAsync(string serial, CancellationToken ct = default) => Task.FromResult("HW-" + serial);

    /// <summary>Folders made with MakeDirectoryAsync (folders that hold files exist implicitly).</summary>
    public HashSet<string> Dirs { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Deletes { get; } = [];

    /// <summary>The immediate children of <paramref name="path"/>, derived from the file and folder paths.</summary>
    public Task<IReadOnlyList<RemoteEntry>> ListDirectoryAsync(string serial, string path, CancellationToken ct = default)
    {
        EnsureConnected();
        var dir = RemotePath.Normalize(path).TrimEnd('/');
        var entries = new Dictionary<string, RemoteEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Files.Keys.Concat(Dirs).Select(RemotePath.Normalize))
        {
            if (!p.StartsWith(dir + "/", StringComparison.OrdinalIgnoreCase)) continue;
            var rest = p[(dir.Length + 1)..];
            var slash = rest.IndexOf('/');
            var name = slash < 0 ? rest : rest[..slash];
            var full = dir + "/" + name;
            var isDir = slash >= 0 || Dirs.Contains(p);
            entries.TryAdd(full, new RemoteEntry(name, full, isDir, isDir ? 0 : Files[p]));
        }
        return Task.FromResult<IReadOnlyList<RemoteEntry>>(entries.Values.ToList());
    }

    public Task<IReadOnlyList<RemoteEntry>> ListFilesRecursiveAsync(string serial, string path, CancellationToken ct = default)
    {
        EnsureConnected();
        return Task.FromResult<IReadOnlyList<RemoteEntry>>(Files
            .Where(f => RemotePath.IsSameOrInside(f.Key, path) && !RemotePath.Normalize(f.Key).Equals(RemotePath.Normalize(path), StringComparison.OrdinalIgnoreCase))
            .Select(f => new RemoteEntry(RemotePath.FileName(f.Key), f.Key, false, f.Value)).ToList());
    }

    public Task<long?> GetFileSizeAsync(string serial, string path, CancellationToken ct = default)
    {
        EnsureConnected();
        return Task.FromResult(Files.TryGetValue(RemotePath.Normalize(path), out var s) ? s : (long?)null);
    }

    public Task<long> GetFreeSpaceAsync(string serial, string path, CancellationToken ct = default) => Task.FromResult(100L << 30);

    public async Task PushFileAsync(string serial, string localPath, string remotePath, IProgress<long>? bytesSent, CancellationToken ct = default)
    {
        EnsureConnected();
        var key = RemotePath.Normalize(remotePath);
        Pushes.Add(key);
        var len = new FileInfo(localPath).Length;
        long sent = 0;
        Files[key] = 0;
        while (sent < len)
        {
            ct.ThrowIfCancellationRequested();
            var n = Math.Min(4096, len - sent);
            if (DisconnectAfterBytes is { } limit && TotalBytesPushed + n > limit)
            {
                Connected = false;
                DisconnectAfterBytes = null;
                throw new IOException("cable pulled");
            }
            sent += n;
            TotalBytesPushed += n;
            Files[key] = sent; // partial file left behind on failure
            bytesSent?.Report(sent);
        }
        await Task.Yield();
    }

    public Task MakeDirectoryAsync(string serial, string path, CancellationToken ct = default)
    {
        EnsureConnected();
        Dirs.Add(RemotePath.Normalize(path));
        return Task.CompletedTask;
    }

    public Task MoveAsync(string serial, string from, string to, CancellationToken ct = default)
    {
        EnsureConnected();
        var f = RemotePath.Normalize(from);
        Files[RemotePath.Normalize(to)] = Files[f];
        Files.Remove(f);
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string serial, string path, CancellationToken ct = default)
    {
        EnsureConnected();
        Deletes.Add(RemotePath.Normalize(path));
        foreach (var k in Files.Keys.Where(k => RemotePath.IsSameOrInside(k, path)).ToList()) Files.Remove(k);
        Dirs.RemoveWhere(d => RemotePath.IsSameOrInside(d, path));
        return Task.CompletedTask;
    }

    /// <summary>Canned shell output: the first key contained in the command wins; anything else returns "".</summary>
    public Dictionary<string, string> ShellReplies { get; } = [];

    public Task<string> ShellAsync(string serial, string command, CancellationToken ct = default) =>
        Task.FromResult(ShellReplies.FirstOrDefault(kv => command.Contains(kv.Key)).Value ?? "");
}
