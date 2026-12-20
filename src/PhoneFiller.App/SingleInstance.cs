using System.IO.Pipes;

namespace PhoneFiller.App;

/// <summary>
/// Keeps one main Phone Filler instance per user session (one library watcher). Launching the exe again
/// sends "show" to the running instance, which brings its window forward. Quick-send (--send) is separate.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private static readonly string MutexName = @"Local\PhoneFiller.Main" + TestSuffix();
    private static string PipeName => "PhoneFiller.Main." + Environment.UserName + TestSuffix();

    /// <summary>
    /// A test copy run with PHONEFILLER_DATA (its own data folder) gets its own instance, so it can run next to the
    /// real app. Normal runs use the plain names.
    /// </summary>
    internal static string TestSuffix()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PHONEFILLER_DATA"))) return "";
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Core.AppPaths.DataDir.ToLowerInvariant()));
        return "." + Convert.ToHexString(hash)[..12];
    }

    private readonly Mutex _mutex;
    private readonly CancellationTokenSource _cts = new();

    /// <summary>Raised (on a thread-pool thread) when another launch asks this instance to show itself.</summary>
    public event Action? ShowRequested;

    private SingleInstance(Mutex mutex) => _mutex = mutex;

    public static SingleInstance? TryAcquire()
    {
        var m = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
        if (!createdNew) { m.Dispose(); return null; }
        var s = new SingleInstance(m);
        _ = Task.Run(() => s.ServeAsync(s._cts.Token));
        return s;
    }

    /// <summary>Asks the running instance to show its window. Returns false if none answered.</summary>
    public static bool SignalExisting()
    {
        if (!Mutex.TryOpenExisting(MutexName, out var existing)) return false;
        existing.Dispose();
        // We were just launched by the user, so we may hand our right to take the foreground to the running instance.
        AllowSetForegroundWindow(-1 /* ASFW_ANY */);
        for (int attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                using var c = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                c.Connect(500);
                using var w = new StreamWriter(c);
                w.WriteLine("show");
                return true;
            }
            catch (TimeoutException) { }
            catch (IOException) { Thread.Sleep(100); }
        }
        return false;
    }

    private async Task ServeAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(ct);
                using var r = new StreamReader(server);
                if (await r.ReadLineAsync(ct) == "show") ShowRequested?.Invoke();
            }
            catch (OperationCanceledException) { return; }
            catch (IOException) { /* client went away; keep serving */ }
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    public void Dispose()
    {
        _cts.Cancel();
        try { _mutex.ReleaseMutex(); } catch (ApplicationException) { /* not owned by this thread */ }
        _mutex.Dispose();
    }
}
