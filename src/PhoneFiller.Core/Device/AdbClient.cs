using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace PhoneFiller.Core.Device;

/// <summary>
/// Minimal client for the adb server's wire protocol (tcp 127.0.0.1:5037): host services,
/// shell, and the sync service (push with byte progress, stat). The adb server itself is
/// started by <see cref="AdbCli"/>.
/// </summary>
public sealed class AdbClient(string host = "127.0.0.1", int port = 5037) : IDeviceClient
{
    private const int SyncChunk = 64 * 1024;
    private readonly ConcurrentDictionary<string, string> _hardwareIds = new();

    // ------------------------------------------------------------------ host services

    /// <summary>A connection that drops mid-request (the adb server was restarted, say) is a phone error like any other.</summary>
    private static async Task<T> Request<T>(Func<Task<T>> request)
    {
        try { return await request(); }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            throw new DeviceException("The connection to adb was lost: " + ex.Message, ex);
        }
    }

    public Task<IReadOnlyList<DeviceInfo>> ListDevicesAsync(CancellationToken ct = default) => Request(() => ListDevicesCoreAsync(ct));

    private async Task<IReadOnlyList<DeviceInfo>> ListDevicesCoreAsync(CancellationToken ct)
    {
        await using var s = await ConnectAsync(ct);
        await SendRequestAsync(s, "host:devices-l", ct);
        var text = await ReadHexStringAsync(s, ct);
        var list = new List<DeviceInfo>();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            var serial = parts[0];
            var model = parts.FirstOrDefault(p => p.StartsWith("model:"))?["model:".Length..].Replace('_', ' ') ?? serial;
            list.Add(new DeviceInfo(serial, parts[1], model, IsWifiSerial(serial)));
        }
        return list;
    }

    /// <summary>A serial that names a network connection (ip:port or an mDNS service), which changes between connections.</summary>
    public static bool IsNetworkSerial(string serial) => serial.Contains(':') || serial.Contains("._adb-tls-connect.");

    /// <summary>A network serial that isn't a local port forward (localhost:5555 and the like).</summary>
    public static bool IsWifiSerial(string serial) =>
        IsNetworkSerial(serial) &&
        !serial.StartsWith("localhost:", StringComparison.OrdinalIgnoreCase) &&
        !serial.StartsWith("127.", StringComparison.Ordinal) &&
        !serial.StartsWith("[::1]:", StringComparison.Ordinal);

    /// <summary>
    /// ro.serialno, which is the same over USB and WiFi. Only that value is cached: if it can't be read (a phone that is
    /// still booting, a shell hiccup), a fallback is returned for this call only, so it can't stick for the session and
    /// file the phone's folders under the wrong key. A WiFi serial is never used as an id, because it changes on
    /// every reconnect.
    /// </summary>
    public async Task<string> GetHardwareIdAsync(string serial, CancellationToken ct = default)
    {
        if (_hardwareIds.TryGetValue(serial, out var id)) return id;
        static string? Clean(string raw)
        {
            var v = raw.Trim();
            return v.Length > 0 && v != "null" && v != "unknown" && !v.Contains(' ') && !v.Contains('\n') ? v : null;
        }
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0) await Task.Delay(300, ct);
            if (Clean(await ShellAsync(serial, "getprop ro.serialno", ct)) is { } sn) return _hardwareIds[serial] = sn;
        }
        if (Clean(await ShellAsync(serial, "getprop ro.boot.serialno", ct)) is { } boot) return boot;
        if (Clean(await ShellAsync(serial, "settings get secure android_id", ct)) is { } androidId) return androidId;
        if (!IsNetworkSerial(serial)) return serial; // a USB serial is the phone's own serial number
        throw new DeviceException("Couldn't identify the phone. Try again in a moment.");
    }

    // ------------------------------------------------------------------ shell based

    public Task<string> ShellAsync(string serial, string command, CancellationToken ct = default) =>
        Request(() => ShellCoreAsync(serial, command, ct));

    private async Task<string> ShellCoreAsync(string serial, string command, CancellationToken ct)
    {
        await using var s = await OpenTransportAsync(serial, ct);
        await SendRequestAsync(s, "shell:" + command, ct);
        using var ms = new MemoryStream();
        await s.CopyToAsync(ms, ct);
        return Encoding.UTF8.GetString(ms.ToArray()).Replace("\r\n", "\n");
    }

    /// <summary>Runs a command and returns its exit code and output (stdout and stderr).</summary>
    private async Task<(string Rc, string Body)> ShellWithExitCodeAsync(string serial, string command, CancellationToken ct)
    {
        var output = await ShellAsync(serial, command + " 2>&1; echo \"" + ShellOutput.RcMarker + "$?\"", ct);
        var idx = output.LastIndexOf(ShellOutput.RcMarker, StringComparison.Ordinal);
        if (idx < 0) throw new DeviceException($"No exit code from device for: {command}");
        return (output[(idx + ShellOutput.RcMarker.Length)..].Trim(), output[..idx].Trim());
    }

    /// <summary>Runs a command and throws if its exit code is non-zero.</summary>
    private async Task<string> ShellCheckedAsync(string serial, string command, CancellationToken ct)
    {
        var (rc, body) = await ShellWithExitCodeAsync(serial, command, ct);
        if (rc != "0") throw new DeviceException($"Device command failed ({rc}): {command}\n{body}");
        return body;
    }

    /// <summary>Runs a listing command; "" for a folder that doesn't exist, and an error for a failed or cut-off listing.</summary>
    private async Task<string> ListingAsync(string serial, string dir, string listCommand, CancellationToken ct)
    {
        var q = RemotePath.Quote(dir.TrimEnd('/') + "/");
        var output = await ShellAsync(serial, ShellOutput.ListingCommand(q, listCommand.Replace("{dir}", q)), ct);
        return ShellOutput.ListingBody(output, dir) ?? "";
    }

    public async Task<IReadOnlyList<RemoteEntry>> ListDirectoryAsync(string serial, string path, CancellationToken ct = default)
    {
        var dir = RemotePath.Normalize(path);
        var output = await ListingAsync(serial, dir, "find {dir} -mindepth 1 -maxdepth 1 -exec stat -c '%F|%s|%n' {} + 2>/dev/null", ct);
        var list = new List<RemoteEntry>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var p = line.Split('|', 3);
            if (p.Length < 3) continue;
            var full = RemotePath.Normalize(p[2]);
            var isDir = p[0].Contains("directory") || p[0].Contains("symbolic link");
            long.TryParse(p[1], out var size);
            list.Add(new RemoteEntry(RemotePath.FileName(full), full, isDir, size));
        }
        return list.OrderByDescending(e => e.IsDirectory).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<IReadOnlyList<RemoteEntry>> ListFilesRecursiveAsync(string serial, string path, CancellationToken ct = default)
    {
        var dir = RemotePath.Normalize(path);
        var output = await ListingAsync(serial, dir, "find {dir} -type f -exec stat -c '%s|%n' {} + 2>/dev/null", ct);
        var list = new List<RemoteEntry>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var bar = line.IndexOf('|');
            if (bar <= 0 || !long.TryParse(line[..bar], out var size)) continue;
            var full = RemotePath.Normalize(line[(bar + 1)..]);
            list.Add(new RemoteEntry(RemotePath.FileName(full), full, false, size));
        }
        return list;
    }

    public async Task<long> GetFreeSpaceAsync(string serial, string path, CancellationToken ct = default)
    {
        var q = RemotePath.Quote(RemotePath.Normalize(path));
        var output = (await ShellAsync(serial, $"stat -f -c '%a %S' {q} 2>/dev/null", ct)).Trim();
        var p = output.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (p.Length == 2 && long.TryParse(p[0], out var blocks) && long.TryParse(p[1], out var bs))
            return blocks * bs;

        // Fallback: df -k, "Available" is the 4th column of the last line.
        var df = (await ShellAsync(serial, $"df -k {q}", ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var cols = df.Length > 1 ? df[^1].Split(' ', StringSplitOptions.RemoveEmptyEntries) : [];
        if (cols.Length >= 4 && long.TryParse(cols[3], out var kb)) return kb * 1024;
        throw new DeviceException("Couldn't read the phone's free space: " + output);
    }

    public Task MakeDirectoryAsync(string serial, string path, CancellationToken ct = default) =>
        ShellCheckedAsync(serial, $"mkdir -p {RemotePath.Quote(RemotePath.Normalize(path))}", ct);

    private const string ExistsMarker = "__EXISTS";

    /// <summary>Renames a file, refusing to replace anything already at <paramref name="to"/>.</summary>
    public async Task MoveAsync(string serial, string from, string to, CancellationToken ct = default)
    {
        var f = RemotePath.Quote(RemotePath.Normalize(from));
        var t = RemotePath.Quote(RemotePath.Normalize(to));
        var (rc, body) = await ShellWithExitCodeAsync(serial, $"if [ -e {t} ]; then echo {ExistsMarker}; false; else mv {f} {t}; fi", ct);
        if (rc == "0") return;
        if (body.Contains(ExistsMarker, StringComparison.Ordinal)) throw new DestinationExistsException(RemotePath.Normalize(to));
        throw new DeviceException($"Couldn't rename {from} ({rc}): {body}");
    }

    public Task DeleteAsync(string serial, string path, CancellationToken ct = default) =>
        ShellCheckedAsync(serial, $"rm -rf {RemotePath.Quote(RemotePath.Normalize(path))}", ct);

    // ------------------------------------------------------------------ sync service

    public Task<long?> GetFileSizeAsync(string serial, string path, CancellationToken ct = default) =>
        Request(() => GetFileSizeCoreAsync(serial, path, ct));

    private async Task<long?> GetFileSizeCoreAsync(string serial, string path, CancellationToken ct)
    {
        await using var s = await OpenSyncAsync(serial, ct);
        var pathBytes = Encoding.UTF8.GetBytes(RemotePath.Normalize(path));
        await WriteSyncHeaderAsync(s, "STAT", pathBytes.Length, ct);
        await s.WriteAsync(pathBytes, ct);
        var resp = new byte[16];
        await s.ReadExactlyAsync(resp, ct);
        if (Encoding.ASCII.GetString(resp, 0, 4) != "STAT") throw new DeviceException("Bad STAT response");
        var mode = BinaryPrimitives.ReadUInt32LittleEndian(resp.AsSpan(4));
        var size = BinaryPrimitives.ReadUInt32LittleEndian(resp.AsSpan(8));
        await WriteSyncHeaderAsync(s, "QUIT", 0, ct);
        return mode == 0 ? null : size; // STAT v1 is 32-bit; fine for audio files.
    }

    public async Task PushFileAsync(string serial, string localPath, string remotePath, IProgress<long>? bytesSent, CancellationToken ct = default)
    {
        // ConfigureAwait(false) throughout: this loop runs once per 64 KB, and resuming on a UI thread each time
        // (when called from the window) cut WiFi throughput to about a tenth.
        await using var file = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, SyncChunk, useAsync: true);
        var s = await OpenSyncAsync(serial, ct).ConfigureAwait(false);
        await using var _ = s.ConfigureAwait(false);

        var spec = Encoding.UTF8.GetBytes(RemotePath.Normalize(remotePath) + ",33188"); // 0100644 regular file
        if (spec.Length > 1024) throw new DeviceException("The path on the phone is too long: " + remotePath);
        await WriteSyncHeaderAsync(s, "SEND", spec.Length, ct).ConfigureAwait(false);
        await s.WriteAsync(spec, ct).ConfigureAwait(false);

        // Each DATA chunk goes out as one write: 8-byte header + payload in the same buffer.
        var buffer = new byte[8 + SyncChunk];
        Encoding.ASCII.GetBytes("DATA", buffer);
        long total = 0;
        int n;
        while ((n = await file.ReadAsync(buffer.AsMemory(8, SyncChunk), ct).ConfigureAwait(false)) > 0)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4), n);
            await s.WriteAsync(buffer.AsMemory(0, 8 + n), ct).ConfigureAwait(false);
            total += n;
            bytesSent?.Report(total);
        }
        var mtime = (int)new DateTimeOffset(File.GetLastWriteTimeUtc(localPath)).ToUnixTimeSeconds();
        await WriteSyncHeaderAsync(s, "DONE", mtime, ct).ConfigureAwait(false);

        var resp = new byte[8];
        await s.ReadExactlyAsync(resp, ct).ConfigureAwait(false);
        var id = Encoding.ASCII.GetString(resp, 0, 4);
        if (id == "FAIL")
        {
            var len = BinaryPrimitives.ReadInt32LittleEndian(resp.AsSpan(4));
            var msg = new byte[len];
            await s.ReadExactlyAsync(msg, ct);
            throw new DeviceException("Couldn't copy the song: " + Encoding.UTF8.GetString(msg));
        }
        if (id != "OKAY") throw new DeviceException("Unexpected push response: " + id);
        await WriteSyncHeaderAsync(s, "QUIT", 0, ct);
    }

    private const int SpeedTestBytes = 2 << 20;

    public Task<double> MeasureSpeedAsync(string serial, CancellationToken ct = default) =>
        Request(() => MeasureSpeedCoreAsync(serial, ct));

    /// <summary>The phone reads the bytes into /dev/null and answers when it has them all, so buffering on the PC isn't counted.</summary>
    private async Task<double> MeasureSpeedCoreAsync(string serial, CancellationToken ct)
    {
        var data = new byte[SpeedTestBytes];
        Random.Shared.NextBytes(data);
        var s = await OpenTransportAsync(serial, ct).ConfigureAwait(false);
        await using var _ = s.ConfigureAwait(false);
        await SendRequestAsync(s, $"exec:head -c {SpeedTestBytes} > /dev/null; echo {ShellOutput.RcMarker}$?", ct).ConfigureAwait(false);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < data.Length; i += SyncChunk)
            await s.WriteAsync(data.AsMemory(i, SyncChunk), ct).ConfigureAwait(false);
        using var reader = new StreamReader(s, Encoding.UTF8, leaveOpen: true);
        var reply = await reader.ReadLineAsync(ct).ConfigureAwait(false);
        if (reply?.Trim() != ShellOutput.RcMarker + "0") throw new DeviceException("Speed test failed: " + reply);
        return SpeedTestBytes / sw.Elapsed.TotalSeconds;
    }

    // ------------------------------------------------------------------ plumbing

    private async Task<NetworkStream> ConnectAsync(CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(host, port, ct);
        }
        catch (SocketException ex)
        {
            socket.Dispose();
            throw new DeviceException("The phone connection tool (adb) isn't running. Try Restart adb in Settings.", ex);
        }
        return new NetworkStream(socket, ownsSocket: true);
    }

    private async Task<NetworkStream> OpenTransportAsync(string serial, CancellationToken ct)
    {
        var s = await ConnectAsync(ct);
        try
        {
            await SendRequestAsync(s, "host:transport:" + serial, ct);
            return s;
        }
        catch
        {
            await s.DisposeAsync();
            throw;
        }
    }

    private async Task<NetworkStream> OpenSyncAsync(string serial, CancellationToken ct)
    {
        var s = await OpenTransportAsync(serial, ct);
        try
        {
            await SendRequestAsync(s, "sync:", ct);
            return s;
        }
        catch
        {
            await s.DisposeAsync();
            throw;
        }
    }

    private static async Task SendRequestAsync(Stream s, string request, CancellationToken ct)
    {
        var payload = Encoding.UTF8.GetBytes(request);
        var msg = Encoding.ASCII.GetBytes(payload.Length.ToString("X4")).Concat(payload).ToArray();
        await s.WriteAsync(msg, ct);
        var status = new byte[4];
        await s.ReadExactlyAsync(status, ct);
        var st = Encoding.ASCII.GetString(status);
        if (st == "OKAY") return;
        if (st == "FAIL") throw new DeviceException(await ReadHexStringAsync(s, ct));
        throw new DeviceException($"Unexpected adb response '{st}' to {request}");
    }

    private static async Task<string> ReadHexStringAsync(Stream s, CancellationToken ct)
    {
        var lenBytes = new byte[4];
        await s.ReadExactlyAsync(lenBytes, ct);
        var len = int.Parse(Encoding.ASCII.GetString(lenBytes), NumberStyles.HexNumber);
        var data = new byte[len];
        await s.ReadExactlyAsync(data, ct);
        return Encoding.UTF8.GetString(data);
    }

    private static async Task WriteSyncHeaderAsync(Stream s, string id, int value, CancellationToken ct)
    {
        var buf = new byte[8];
        Encoding.ASCII.GetBytes(id, buf);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4), value);
        await s.WriteAsync(buf, ct);
    }
}
