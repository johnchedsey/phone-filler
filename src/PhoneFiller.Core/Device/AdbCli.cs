using System.Diagnostics;
using System.IO.Compression;

namespace PhoneFiller.Core.Device;

/// <summary>Runs adb.exe commands. An interface so the WiFi setup logic can be tested without a phone.</summary>
public interface IAdbCli
{
    /// <summary>Runs adb with these arguments, each passed as one argument (no quoting needed). On its own timeout it
    /// returns (-1, "timed out") instead of throwing.</summary>
    Task<(int ExitCode, string Output)> RunAsync(IReadOnlyList<string> args, CancellationToken ct = default, TimeSpan? timeout = null);
}

/// <summary>Runs adb.exe for things the wire protocol does not cover: server start, WiFi pair/connect, mDNS.</summary>
public sealed class AdbCli(string adbPath) : IAdbCli
{
    public string AdbPath { get; } = adbPath;

    public async Task<(int ExitCode, string Output)> RunAsync(IReadOnlyList<string> args, CancellationToken ct = default, TimeSpan? timeout = null)
    {
        var psi = new ProcessStartInfo(AdbPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a); // quoted by .NET: an address or code with a space stays one argument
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
            if (ct.IsCancellationRequested) throw;
            return (-1, "timed out");
        }
        return (p.ExitCode, ((await OutputOf(stdout)) + (await OutputOf(stderr))).Trim());
    }

    /// <summary>
    /// adb can leave a child (the server it just started) holding the output pipes, so a read may not finish when the
    /// process exits; it then ends at the timeout, and whatever wasn't read is dropped rather than thrown.
    /// </summary>
    private static async Task<string> OutputOf(Task<string> read)
    {
        try { return await read; }
        catch (OperationCanceledException) { return ""; }
    }

    // start-server returns once the server is up; the server keeps running in the background.
    public async Task EnsureServerAsync(CancellationToken ct = default)
    {
        var (code, output) = await RunAsync(["start-server"], ct, TimeSpan.FromSeconds(20));
        if (code == -1 && output == "timed out") throw new DeviceException("adb start-server timed out");
    }
}

/// <summary>adb.exe commands used for WiFi (Android 11+ Wireless debugging, and USB → WiFi).</summary>
public static class AdbCommands
{
    /// <summary>Pair once with the code shown on the phone (6 digits, or the password from our QR code).</summary>
    public static Task<(int ExitCode, string Output)> PairAsync(this IAdbCli cli, string hostPort, string code, CancellationToken ct = default) =>
        cli.RunAsync(["pair", hostPort, code], ct, TimeSpan.FromSeconds(30));

    public static Task<(int ExitCode, string Output)> ConnectAsync(this IAdbCli cli, string hostPort, CancellationToken ct = default) =>
        cli.RunAsync(["connect", hostPort], ct, TimeSpan.FromSeconds(15));

    public static Task<(int ExitCode, string Output)> DisconnectAsync(this IAdbCli cli, string hostPort, CancellationToken ct = default) =>
        cli.RunAsync(["disconnect", hostPort], ct);

    /// <summary>Phones advertising Wireless debugging (pairing or connect) on the local network.</summary>
    public static async Task<IReadOnlyList<MdnsService>> MdnsServicesAsync(this IAdbCli cli, CancellationToken ct = default) =>
        MdnsService.ParseList((await cli.RunAsync(["mdns", "services"], ct, TimeSpan.FromSeconds(10))).Output);
}

public static class AdbLocator
{
    public static string PlatformToolsDir => Path.Combine(AppPaths.DataDir, "platform-tools");

    /// <summary>
    /// The adb.exe set in Settings, then our own downloaded copy (Google's latest platform-tools), then PATH, then the
    /// Android SDK. Our copy comes before PATH because an old adb.exe there (from a phone tool, say) may lack
    /// <c>pair</c> and <c>mdns services</c>, which WiFi needs.
    /// </summary>
    public static string? Find(string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath)) return configuredPath;
        var own = Path.Combine(PlatformToolsDir, "adb.exe");
        if (File.Exists(own)) return own;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim('"'), "adb.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { /* malformed PATH entry */ }
        }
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
