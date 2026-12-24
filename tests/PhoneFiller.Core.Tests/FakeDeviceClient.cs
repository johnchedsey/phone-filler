using PhoneFiller.Core.Device;

namespace PhoneFiller.Core.Tests;

/// <summary>In-memory phone: remote path → size. Can simulate a cable pull after N bytes.</summary>
public sealed class FakeDeviceClient : IDeviceClient
{
    public const string Serial = "FAKE123";
    /// <summary>What <see cref="GetHardwareIdAsync"/> returns for <see cref="Serial"/>; jobs for this phone use it.</summary>
    public const string HardwareId = "HW-" + Serial;
    public Dictionary<string, long> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool Connected { get; set; } = true;
    /// <summary>When set, the push that crosses this many total bytes "pulls the cable".</summary>
    public long? DisconnectAfterBytes { get; set; }
    public long TotalBytesPushed { get; private set; }
    /// <summary>When set, the push that crosses this many total bytes hangs (no bytes, no error) until cancelled; once.</summary>
    public long? StallAfterBytes { get; set; }
    /// <summary>When true, listings throw as a failed or cut-off <c>find</c> would.</summary>
    public bool ListingsFail { get; set; }
    public List<string> Pushes { get; } = [];
    public int SizeChecks { get; private set; }
    public long FreeBytes { get; set; } = 100L << 30;
    /// <summary>When set, every push fails with this message (after creating the file).</summary>
    public string? PushError { get; set; }

    /// <summary>More connections, by serial: the hardware id behind each. <see cref="Serial"/> itself is always listed.</summary>
    public Dictionary<string, string> Extra { get; } = [];
    /// <summary>Speed-test results by serial. A serial that is missing here fails its test.</summary>
    public Dictionary<string, double> Speeds { get; } = [];
    public List<string> SpeedTests { get; } = [];
    /// <summary>The serial each push used, in step with <see cref="Pushes"/>.</summary>
    public List<string> PushSerials { get; } = [];
    public Action<int>? OnPush { get; set; }
    public Action<int>? OnMove { get; set; }
    /// <summary>Called before each delete takes effect; may throw or disconnect.</summary>
    public Action<string>? OnDelete { get; set; }
    /// <summary>When true, deletes never answer (until cancelled).</summary>
    public bool DeletesHang { get; set; }
    private int _moves;

    public Task<double> MeasureSpeedAsync(string serial, CancellationToken ct = default)
    {
        SpeedTests.Add(serial);
        return Speeds.TryGetValue(serial, out var v) ? Task.FromResult(v) : throw new DeviceException("speed test failed");
    }

    private void EnsureConnected(string serial)
    {
        if (Extra.ContainsKey(serial)) return;
        if (!Connected) throw new IOException("device offline");
    }

    public Task<IReadOnlyList<DeviceInfo>> ListDevicesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<DeviceInfo>>(
            [.. Connected ? [new DeviceInfo(Serial, "device", "Fake Phone", false)] : Array.Empty<DeviceInfo>(),
             .. Extra.Keys.Select(s => new DeviceInfo(s, "device", "Fake Phone", AdbClient.IsWifiSerial(s)))]);

    public Task<string> GetHardwareIdAsync(string serial, CancellationToken ct = default) => Task.FromResult(Extra.GetValueOrDefault(serial, "HW-" + serial));

    /// <summary>Folders made with MakeDirectoryAsync (folders that hold files exist implicitly).</summary>
    public HashSet<string> Dirs { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Deletes { get; } = [];

    /// <summary>The immediate children of <paramref name="path"/>, derived from the file and folder paths.</summary>
    public Task<IReadOnlyList<RemoteEntry>> ListDirectoryAsync(string serial, string path, CancellationToken ct = default)
    {
        EnsureConnected(serial);
        if (ListingsFail) throw new DeviceException("listing cut off");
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
        EnsureConnected(serial);
        if (ListingsFail) throw new DeviceException("listing cut off");
        return Task.FromResult<IReadOnlyList<RemoteEntry>>(Files
            .Where(f => RemotePath.IsSameOrInside(f.Key, path) && !RemotePath.Normalize(f.Key).Equals(RemotePath.Normalize(path), StringComparison.OrdinalIgnoreCase))
            .Select(f => new RemoteEntry(RemotePath.FileName(f.Key), f.Key, false, f.Value)).ToList());
    }

    public Task<long?> GetFileSizeAsync(string serial, string path, CancellationToken ct = default)
    {
        EnsureConnected(serial);
        SizeChecks++;
        return Task.FromResult(Files.TryGetValue(RemotePath.Normalize(path), out var s) ? s : (long?)null);
    }

    public Task<long> GetFreeSpaceAsync(string serial, string path, CancellationToken ct = default) => Task.FromResult(FreeBytes);

    public async Task PushFileAsync(string serial, string localPath, string remotePath, IProgress<long>? bytesSent, CancellationToken ct = default)
    {
        EnsureConnected(serial);
        var key = RemotePath.Normalize(remotePath);
        Pushes.Add(key);
        PushSerials.Add(serial);
        OnPush?.Invoke(Pushes.Count);
        var len = new FileInfo(localPath).Length;
        long sent = 0;
        Files[key] = 0;
        if (PushError != null) throw new DeviceException(PushError);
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
            if (StallAfterBytes is { } stall && TotalBytesPushed + n > stall)
            {
                StallAfterBytes = null;
                await Task.Delay(Timeout.Infinite, ct); // a WiFi link that went quiet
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
        EnsureConnected(serial);
        Dirs.Add(RemotePath.Normalize(path));
        return Task.CompletedTask;
    }

    public Task MoveAsync(string serial, string from, string to, CancellationToken ct = default)
    {
        EnsureConnected(serial);
        var f = RemotePath.Normalize(from);
        var t = RemotePath.Normalize(to);
        if (Exists(t)) throw new DestinationExistsException(t); // like the real one: never overwrites
        if (!Exists(f)) throw new DeviceException("No such file or directory: " + f);
        foreach (var (k, size) in Files.Where(x => RemotePath.IsSameOrInside(x.Key, f)).ToList())
        {
            Files.Remove(k);
            Files[t + k[f.Length..]] = size;
        }
        foreach (var d in Dirs.Where(x => RemotePath.IsSameOrInside(x, f)).ToList())
        {
            Dirs.Remove(d);
            Dirs.Add(t + d[f.Length..]);
        }
        OnMove?.Invoke(++_moves);
        return Task.CompletedTask;

        bool Exists(string p) => Files.Keys.Concat(Dirs).Any(x => RemotePath.IsSameOrInside(x, p));
    }

    public Task DeleteAsync(string serial, string path, CancellationToken ct = default)
    {
        EnsureConnected(serial);
        Deletes.Add(RemotePath.Normalize(path));
        OnDelete?.Invoke(path);
        if (DeletesHang) return Task.Delay(Timeout.Infinite, ct);
        foreach (var k in Files.Keys.Where(k => RemotePath.IsSameOrInside(k, path)).ToList()) Files.Remove(k);
        Dirs.RemoveWhere(d => RemotePath.IsSameOrInside(d, path));
        return Task.CompletedTask;
    }

    /// <summary>Canned shell output: the first key contained in the command wins; anything else returns "".</summary>
    public Dictionary<string, string> ShellReplies { get; } = [];

    public Task<string> ShellAsync(string serial, string command, CancellationToken ct = default) =>
        Task.FromResult(ShellReplies.FirstOrDefault(kv => command.Contains(kv.Key)).Value ?? "");
}
