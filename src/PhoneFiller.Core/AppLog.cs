namespace PhoneFiller.Core;

/// <summary>
/// The main app's diagnostics log, <c>&lt;DataDir&gt;\phonefiller.log</c>, kept to about 2 MB (one older file,
/// <c>phonefiller.log.1</c>). Does nothing until <see cref="Start"/> is called, so tests and tools stay quiet.
/// </summary>
public static class AppLog
{
    private const long MaxBytes = 1024 * 1024;
    private static readonly object Lock = new();
    private static string? _path;

    public static string? FilePath => _path;

    public static void Start(string path)
    {
        lock (Lock) _path = path;
        Write($"---- Phone Filler {AppVersion.Current} started (pid {Environment.ProcessId})");
    }

    public static void Write(string message)
    {
        lock (Lock)
        {
            if (_path == null) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var info = new FileInfo(_path);
                if (info.Exists && info.Length > MaxBytes) File.Move(_path, _path + ".1", overwrite: true);
                File.AppendAllText(_path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* diagnostics only */ }
        }
    }

    public static void Error(string context, Exception ex) => Write($"ERROR {context}: {ex}");
}
