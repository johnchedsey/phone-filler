using System.Security.Cryptography;
using System.Text;

namespace PhoneFiller.Core.Transfer;

/// <summary>
/// "One writer per phone", across processes (the main app and Explorer quick-sends): an exclusively opened lock file
/// per hardware id. A file rather than a named mutex, because a mutex belongs to the thread that took it and a transfer
/// awaits across threads. Windows releases the file when the process ends, even if it crashes.
/// </summary>
public sealed class DeviceLease : IDisposable
{
    private readonly FileStream _file;

    private DeviceLease(FileStream file) => _file = file;

    public static string PathFor(string dir, string hardwareId) =>
        Path.Combine(dir, "phone-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hardwareId)))[..16] + ".lock");

    /// <summary>Takes the lease for a phone, or returns null if another transfer holds it.</summary>
    public static DeviceLease? TryAcquire(string dir, string hardwareId)
    {
        Directory.CreateDirectory(dir);
        var path = PathFor(dir, hardwareId);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
                var stamp = Encoding.UTF8.GetBytes($"{Environment.ProcessId} {DateTime.Now:O}");
                fs.Write(stamp);
                fs.Flush();
                return new DeviceLease(fs);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Held, or a brief IsHeld probe from another process: look again before giving up.
                if (attempt >= 4) return null;
                Thread.Sleep(50);
            }
        }
    }

    /// <summary>True while some transfer (in any Phone Filler process) holds the phone's lease.</summary>
    public static bool IsHeld(string dir, string hardwareId)
    {
        var path = PathFor(dir, hardwareId);
        if (!File.Exists(path)) return false;
        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return false; // a leftover file nobody has open
        }
        catch (FileNotFoundException) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    public void Dispose() => _file.Dispose();
}
