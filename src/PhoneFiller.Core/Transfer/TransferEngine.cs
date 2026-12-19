using System.Diagnostics;
using PhoneFiller.Core.Device;

namespace PhoneFiller.Core.Transfer;

public sealed record TransferProgress(
    int FilesDone, int FilesTotal, int FilesFailed,
    long BytesDone, long BytesTotal,
    string? CurrentFile, long CurrentBytes, long CurrentSize,
    double BytesPerSecond, TimeSpan? Eta);

public sealed record TransferOutcome(JobStatus Status, int Done, int Failed, string? Message);

/// <summary>Pause/resume switch the engine waits on between (and during) files.</summary>
public sealed class PauseGate
{
    private volatile TaskCompletionSource? _paused;
    public bool IsPaused => _paused != null;
    public void Pause() => Interlocked.CompareExchange(ref _paused, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), null);
    public void Resume() => Interlocked.Exchange(ref _paused, null)?.TrySetResult();
    public Task WaitAsync(CancellationToken ct) => _paused is { } tcs ? tcs.Task.WaitAsync(ct) : Task.CompletedTask;
}

/// <summary>
/// Runs a journaled job. Each file goes to "name.partial" and is renamed when complete, so a file
/// with its final name is always whole. Resume = skip done items, re-check sizes, re-push the rest.
/// Replace mode clears the target but keeps any protected folders nested inside it.
/// </summary>
public sealed class TransferEngine(IDeviceClient device, TransferJournal journal,
    Func<IReadOnlyCollection<string>>? protectedFolders = null)
{
    public const string PartialSuffix = ".partial";
    private const int MaxAttempts = 3;

    public event Action<string>? Log;

    /// <summary>
    /// Empties the target. With no protected folder inside it, the folder is deleted and recreated. Otherwise only
    /// the entries that are neither protected nor on the way to a protected folder are deleted, level by level.
    /// </summary>
    private async Task ClearTargetAsync(string serial, string target, CancellationToken ct)
    {
        var keep = ProtectedPaths.Inside(target, protectedFolders?.Invoke());
        if (keep.Count == 0)
        {
            await device.DeleteAsync(serial, target, ct);
            await device.MakeDirectoryAsync(serial, target, ct);
            return;
        }
        foreach (var k in keep) Log?.Invoke($"Keeping protected folder {k}");
        await ClearKeepingAsync(serial, target, keep, ct);
    }

    private async Task ClearKeepingAsync(string serial, string dir, IReadOnlyList<string> keep, CancellationToken ct)
    {
        foreach (var e in await device.ListDirectoryAsync(serial, dir, ct))
        {
            ct.ThrowIfCancellationRequested();
            if (ProtectedPaths.IsProtected(e.FullPath, keep)) continue;
            if (e.IsDirectory && ProtectedPaths.ContainsProtected(e.FullPath, keep))
                await ClearKeepingAsync(serial, e.FullPath, keep, ct);
            else
                await device.DeleteAsync(serial, e.FullPath, ct);
        }
    }

    public async Task<TransferOutcome> RunAsync(long jobId, string serial, IProgress<TransferProgress>? progress,
        PauseGate? pause, CancellationToken ct)
    {
        var job = journal.GetJob(jobId) ?? throw new InvalidOperationException($"Job {jobId} not found");
        journal.SetJobStatus(jobId, JobStatus.Running);
        try
        {
            if (job.ClearTargetPending)
            {
                Log?.Invoke($"Clearing target folder {job.TargetRoot} …");
                await ClearTargetAsync(serial, job.TargetRoot, ct);
                journal.MarkTargetCleared(jobId);
            }

            var items = journal.GetItems(jobId);
            int done = items.Count(i => i.Status == ItemStatus.Done);
            int failed = 0;
            long bytesDone = items.Where(i => i.Status == ItemStatus.Done).Sum(i => i.Size);
            long bytesTotal = items.Sum(i => i.Size);
            long sessionBytes = 0;
            var sw = Stopwatch.StartNew();
            var lastReport = TimeSpan.Zero;
            var createdDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void Report(string? file, long cur, long size, bool force = false)
            {
                if (progress == null) return;
                var now = sw.Elapsed;
                if (!force && now - lastReport < TimeSpan.FromMilliseconds(150)) return;
                lastReport = now;
                var sent = sessionBytes + cur;
                var bps = now.TotalSeconds > 0.5 ? sent / now.TotalSeconds : 0;
                var remaining = bytesTotal - bytesDone - cur;
                TimeSpan? eta = bps > 0 ? TimeSpan.FromSeconds(remaining / bps) : null;
                progress.Report(new TransferProgress(done, items.Count, failed, bytesDone + cur, bytesTotal, file, cur, size, bps, eta));
            }

            Report(null, 0, 0, force: true);

            foreach (var item in items.Where(i => i.Status != ItemStatus.Done))
            {
                ct.ThrowIfCancellationRequested();
                if (pause != null) await pause.WaitAsync(ct);

                if (!File.Exists(item.LocalPath))
                {
                    journal.SetItemStatus(item.Id, ItemStatus.Failed, "Missing on PC");
                    failed++;
                    Log?.Invoke($"Skipped (missing on PC): {item.LocalPath}");
                    continue;
                }

                // Already there from an earlier, interrupted run?
                if (await device.GetFileSizeAsync(serial, item.RemotePath, ct) == item.Size)
                {
                    journal.SetItemStatus(item.Id, ItemStatus.Done);
                    done++;
                    bytesDone += item.Size;
                    Report(item.RemotePath, 0, item.Size, force: true);
                    continue;
                }

                var name = RemotePath.FileName(item.RemotePath);
                for (int attempt = 1; ; attempt++)
                {
                    try
                    {
                        await PushOneAsync(serial, item, createdDirs, b => Report(name, b, item.Size), pause, ct);
                        journal.SetItemStatus(item.Id, ItemStatus.Done);
                        done++;
                        bytesDone += item.Size;
                        sessionBytes += item.Size;
                        Report(name, 0, item.Size, force: true);
                        break;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        if (!await IsConnectedAsync(serial))
                            throw new DeviceDisconnectedException($"Phone disconnected during {name}", ex);
                        if (ex is ProtectedPathException || attempt >= MaxAttempts)
                        {
                            journal.SetItemStatus(item.Id, ItemStatus.Failed, ex.Message);
                            failed++;
                            Log?.Invoke($"Failed: {name}: {ex.Message}");
                            break;
                        }
                        Log?.Invoke($"Retry {attempt}/{MaxAttempts - 1}: {name}: {ex.Message}");
                        await Task.Delay(TimeSpan.FromSeconds(attempt), ct);
                    }
                }
            }

            Report(null, 0, 0, force: true);
            journal.SetJobStatus(jobId, JobStatus.Completed);
            return new TransferOutcome(JobStatus.Completed, done, failed,
                failed == 0 ? $"Transferred {done} files." : $"Transferred {done} files, {failed} failed (see log).");
        }
        catch (OperationCanceledException)
        {
            journal.SetJobStatus(jobId, JobStatus.Interrupted);
            return new TransferOutcome(JobStatus.Interrupted, 0, 0, "Cancelled; the transfer can be resumed.");
        }
        catch (Exception ex)
        {
            journal.SetJobStatus(jobId, JobStatus.Interrupted);
            return new TransferOutcome(JobStatus.Interrupted, 0, 0, $"{ex.Message} — the transfer can be resumed.");
        }
    }

    /// <summary>Forgets an unfinished job, removing any half-written ".partial" files it left on the phone.</summary>
    public async Task DiscardAsync(long jobId, string? serial, CancellationToken ct = default)
    {
        if (serial != null)
        {
            foreach (var item in journal.GetItems(jobId).Where(i => i.Status != ItemStatus.Done))
            {
                var partial = item.RemotePath + PartialSuffix;
                try
                {
                    if (await device.GetFileSizeAsync(serial, partial, ct) != null)
                        await device.DeleteAsync(serial, partial, ct);
                }
                catch (DeviceException) { /* best effort */ }
            }
        }
        journal.DeleteJob(jobId);
    }

    /// <summary>
    /// Asks Android's MediaStore to index the target folder so music players see new files.
    /// On Android 10+ the scanner walks a directory recursively. Android 11+ usually indexes
    /// adb-pushed files by itself as well; this is a nudge, not a guarantee.
    /// </summary>
    public async Task<string> RequestMediaScanAsync(string serial, string folder, CancellationToken ct = default)
    {
        var uri = "file://" + string.Join('/', RemotePath.Normalize(folder).Split('/').Select(Uri.EscapeDataString));
        return (await device.ShellAsync(serial,
            $"am broadcast -a android.intent.action.MEDIA_SCANNER_SCAN_FILE -d {RemotePath.Quote(uri)} 2>&1", ct)).Trim();
    }

    private async Task PushOneAsync(string serial, JobItem item, HashSet<string> createdDirs, Action<long> onBytes,
        PauseGate? pause, CancellationToken ct)
    {
        var dir = RemotePath.Parent(item.RemotePath);
        if (createdDirs.Add(dir)) await device.MakeDirectoryAsync(serial, dir, ct);

        var partial = item.RemotePath + PartialSuffix;
        var progress = new SyncProgress(onBytes);
        await device.PushFileAsync(serial, item.LocalPath, partial, progress, ct);

        var size = await device.GetFileSizeAsync(serial, partial, ct);
        if (size != item.Size)
            throw new IOException($"Size mismatch after push ({size} vs {item.Size})");
        await device.MoveAsync(serial, partial, item.RemotePath, ct);
    }

    private async Task<bool> IsConnectedAsync(string serial)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var list = await device.ListDevicesAsync(cts.Token);
            return list.Any(d => d.Serial == serial && d.IsReady);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Synchronous IProgress so byte counts are not marshalled per 64 KB chunk.</summary>
    private sealed class SyncProgress(Action<long> a) : IProgress<long>
    {
        public void Report(long value) => a(value);
    }
}

public sealed class DeviceDisconnectedException(string message, Exception inner) : DeviceException(message, inner);
