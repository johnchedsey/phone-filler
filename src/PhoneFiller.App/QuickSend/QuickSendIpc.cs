using System.IO.Pipes;

namespace PhoneFiller.App.QuickSend;

/// <summary>
/// Explorer starts one PhoneFiller process per selected file. The first process becomes the
/// collector (owns the mutex and serves a named pipe); later ones forward their paths to it and exit,
/// so a multi-file selection becomes one window and one transfer.
/// </summary>
public sealed class QuickSendIpc : IDisposable
{
    // A test copy (PHONEFILLER_DATA) gets its own names, as SingleInstance does, so it never joins the real app's selection.
    private static readonly string MutexName = @"Local\PhoneFiller.QuickSend" + SingleInstance.TestSuffix();
    private static string PipeName => "PhoneFiller.QuickSend." + Environment.UserName + SingleInstance.TestSuffix();

    private readonly Mutex _mutex;
    private readonly CancellationTokenSource _cts = new();

    public event Action<string>? PathReceived;

    private QuickSendIpc(Mutex mutex) => _mutex = mutex;

    /// <summary>Returns a collector if this process is first; otherwise null (forward with <see cref="TryForward"/>).</summary>
    public static QuickSendIpc? TryBecomeCollector()
    {
        var m = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
        if (createdNew) return new QuickSendIpc(m);
        m.Dispose();
        return null;
    }

    /// <summary>Sends paths to the running collector. Retries briefly in case it is still starting its pipe.</summary>
    public static bool TryForward(IReadOnlyList<string> paths, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(6));
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                client.Connect(500);
                using var w = new StreamWriter(client);
                foreach (var p in paths) w.WriteLine(p);
                w.Flush();
                return true;
            }
            catch (TimeoutException) { }
            catch (IOException) { Thread.Sleep(100); }
        }
        return false;
    }

    public void StartServer() => _ = Task.Run(() => ServeAsync(_cts.Token));

    private async Task ServeAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var server = new NamedPipeServerStream(PipeName, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await server.WaitForConnectionAsync(ct);
            }
            catch (Exception)
            {
                await server.DisposeAsync();
                if (ct.IsCancellationRequested) return;
                continue;
            }
            _ = Task.Run(async () =>
            {
                await using (server)
                {
                    using var r = new StreamReader(server);
                    while (await r.ReadLineAsync(ct) is { } line)
                        if (line.Trim().Length > 0) PathReceived?.Invoke(line.Trim());
                }
            }, ct);
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _mutex.ReleaseMutex(); } catch (ApplicationException) { /* not owned */ }
        _mutex.Dispose();
    }
}
