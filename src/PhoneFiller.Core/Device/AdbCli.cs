using System.Diagnostics;
using System.IO.Compression;

namespace PhoneFiller.Core.Device;

/// <summary>Runs adb.exe for things the wire protocol does not cover: server start, WiFi pair/connect, mDNS.</summary>
public sealed class AdbCli(string adbPath)
{
    public string AdbPath { get; } = adbPath;

    public async Task<(int ExitCode, string Output)> RunAsync(string arguments, CancellationToken ct = default, TimeSpan? timeout = null)
    {
        var psi = new ProcessStartInfo(AdbPath, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var p = Process.Start(psi) ?? throw new DeviceException("Could not start " + AdbPath);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(30));
        var stdout = p.StandardOutput.ReadToEndAsync(cts.Token);
        var stderr = p.StandardError.ReadToEndAsync(cts.Token);
        try
        {
            await p.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { /* already gone */ }
            throw;
        }
        return (p.ExitCode, ((await stdout) + (await stderr)).Trim());
    }

    // start-server returns once the server is up; the server keeps running in the background.
    public Task EnsureServerAsync(CancellationToken ct = default) => RunAsync("start-server", ct, TimeSpan.FromSeconds(20));

    /// <summary>Android 11+ Wireless debugging: pair once with the 6-digit code shown on the phone.</summary>
    public Task<(int ExitCode, string Output)> PairAsync(string hostPort, string code, CancellationToken ct = default) =>
        RunAsync($"pair {hostPort} {code}", ct);

    public Task<(int ExitCode, string Output)> ConnectAsync(string hostPort, CancellationToken ct = default) =>
        RunAsync($"connect {hostPort}", ct);

    public Task<(int ExitCode, string Output)> DisconnectAsync(string hostPort, CancellationToken ct = default) =>
        RunAsync($"disconnect {hostPort}", ct);

    /// <summary>Lists phones advertising Wireless debugging on the LAN. Returns (name, service, host:port).</summary>
    public async Task<IReadOnlyList<(string Name, string Service, string Address)>> MdnsServicesAsync(CancellationToken ct = default)
    {
        var (_, output) = await RunAsync("mdns services", ct);
        var list = new List<(string, string, string)>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var p = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length >= 3 && p[1].StartsWith("_adb")) list.Add((p[0], p[1], p[2]));
        }
        return list;
    }
}

public static class AdbLocator
{
    public static string PlatformToolsDir => Path.Combine(AppPaths.DataDir, "platform-tools");

    /// <summary>Settings path, then PATH, then our own downloaded copy.</summary>
    public static string? Find(string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath)) return configuredPath;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim('"'), "adb.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { /* malformed PATH entry */ }
        }
        var own = Path.Combine(PlatformToolsDir, "adb.exe");
        if (File.Exists(own)) return own;
        var sdk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk", "platform-tools", "adb.exe");
        return File.Exists(sdk) ? sdk : null;
    }

    public const string DownloadUrl = "https://dl.google.com/android/repository/platform-tools-latest-windows.zip";

    /// <summary>Downloads Google's official platform-tools into %LOCALAPPDATA%\PhoneFiller\platform-tools.</summary>
    public static async Task<string> DownloadAsync(IProgress<double>? progress, CancellationToken ct = default)
    {
        Directory.CreateDirectory(AppPaths.DataDir);
        var zipPath = Path.Combine(AppPaths.DataDir, "platform-tools.zip");
        using (var http = new HttpClient())
        using (var resp = await http.GetAsync(DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength ?? 0;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(zipPath);
            var buf = new byte[81920];
            long done = 0;
            int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                done += n;
                if (total > 0) progress?.Report((double)done / total);
            }
        }
        if (Directory.Exists(PlatformToolsDir)) Directory.Delete(PlatformToolsDir, recursive: true);
        ZipFile.ExtractToDirectory(zipPath, AppPaths.DataDir, overwriteFiles: true); // zip contains platform-tools/
        File.Delete(zipPath);
        var adb = Path.Combine(PlatformToolsDir, "adb.exe");
        return File.Exists(adb) ? adb : throw new DeviceException("adb.exe not found in downloaded platform-tools");
    }
}
