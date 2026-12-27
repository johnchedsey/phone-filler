using System.Diagnostics;
using PhoneFiller.Core.Device;

namespace PhoneFiller.Core.Transfer;

public sealed record TransferProgress(
    int FilesDone, int FilesTotal, int FilesFailed,
    long BytesDone, long BytesTotal,
    string? CurrentFile, long CurrentBytes, long CurrentSize,
    double BytesPerSecond, TimeSpan? Eta, string? Connection = null);

/// <param name="Refused">True when the job was not started at all (another transfer holds the phone, or the job is for a
/// different phone). The journal is left as it was.</param>
public sealed record TransferOutcome(JobStatus Status, int Done, int Failed, string? Message, bool Refused = false);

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
/// <param name="protectedFolders">The protected folders of the job's phone (Replace keeps the ones inside the target).</param>
/// <param name="leaseDir">Folder for per-phone leases (<see cref="DeviceLease"/>), so two transfers, in this process
/// or another, never write to one phone at once. Null turns the check off (unit tests).</param>
public sealed class TransferEngine(IDeviceClient device, TransferJournal journal,
    Func<IReadOnlyCollection<string>>? protectedFolders = null, string? leaseDir = null)
{
    public const string PartialSuffix = ".partial";
    private const int MaxAttempts = 3;

    /// <summary>A push that moves no bytes for this long is abandoned (and retried if the phone is still there).</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Limit for single shell or sync requests (listing, size check, mkdir).</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>Limit for one delete while clearing the target (a large folder takes a while).</summary>
    public TimeSpan DeleteTimeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>A job with less than this left to send isn't worth a speed test.</summary>
    public long SpeedTestFromBytes { get; init; } = 20L << 20;
    /// <summary>How often to look for another connection to the phone (see <see cref="ConnectionPicker"/>).</summary>
    public TimeSpan ConnectionLookInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>The connection in use, or last used: it can differ from the one the job was started on.</summary>
    public string? Serial { get; private set; }

    public event Action<string>? Log;

    /// <summary>True while a transfer (in any Phone Filler process) is writing to the phone.</summary>
    public bool IsPhoneBusy(string hardwareId) => leaseDir != null && DeviceLease.IsHeld(leaseDir, hardwareId);

    /// <summary>
    /// Empties the target. With no protected folder inside it, the folder is deleted and recreated. Otherwise only
    /// the entries that are neither protected nor on the way to a protected folder are deleted, level by level.
    /// A listing that fails throws (it never counts as "empty"), so the target is only marked cleared when it was.
    /// </summary>
    private async Task ClearTargetAsync(string serial, string target, CancellationToken ct)
    {
        var keep = ProtectedPaths.Inside(target, protectedFolders?.Invoke());
        if (keep.Count == 0)
        {
            await Timed(c => device.DeleteAsync(serial, target, c), DeleteTimeout, "deleting " + target, ct);
            await Timed(c => device.MakeDirectoryAsync(serial, target, c), RequestTimeout, "creating " + target, ct);
            return;
        }
        foreach (var k in keep) Log?.Invoke($"Keeping the protected folder {k}");
        await ClearKeepingAsync(serial, target, keep, ct);
    }

    private async Task ClearKeepingAsync(string serial, string dir, IReadOnlyList<string> keep, CancellationToken ct)
    {
        var entries = await Timed(c => device.ListDirectoryAsync(serial, dir, c), RequestTimeout, "listing " + dir, ct);
        foreach (var e in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (ProtectedPaths.IsProtected(e.FullPath, keep)) continue;
            if (e.IsDirectory && ProtectedPaths.ContainsProtected(e.FullPath, keep))
                await ClearKeepingAsync(serial, e.FullPath, keep, ct);
            else
                await Timed(c => device.DeleteAsync(serial, e.FullPath, c), DeleteTimeout, "deleting " + e.FullPath, ct);
        }
    }

    public async Task<TransferOutcome> RunAsync(long jobId, string serial, IProgress<TransferProgress>? progress,
        PauseGate? pause, CancellationToken ct)
    {
        var job = journal.GetJob(jobId) ?? throw new InvalidOperationException($"Job {jobId} not found");
        TransferOutcome Refuse(string why) => new(job.Status, 0, 0, why, Refused: true);

        DeviceLease? lease = null;
        if (leaseDir != null && (lease = DeviceLease.TryAcquire(leaseDir, job.DeviceId)) == null)
            return Refuse("Phone Filler is already sending music to this phone. Try again when that's finished.");
        using var _ = lease;

        // The job's own phone, not just whichever phone is connected: its folders and protected set belong to it.
        try
        {
            var hw = await Timed(c => device.GetHardwareIdAsync(serial, c), RequestTimeout, "reading the phone's serial number", ct);
            if (!string.Equals(hw, job.DeviceId, StringComparison.Ordinal))
                return Refuse("This transfer is for a different phone. Connect that phone to continue.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return Refuse("Cancelled."); }
        catch (Exception ex) { return Refuse("Couldn't identify the phone: " + ex.Message); }

        Serial = serial;
        var connection = new ConnectionPicker(device, job.DeviceId, serial, m => Log?.Invoke(m)) { LookInterval = ConnectionLookInterval };
        journal.SetJobStatus(jobId, JobStatus.Running);
        int done = 0, failed = 0;
        try
        {
            if (job.ClearTargetPending)
            {
                Log?.Invoke($"Clearing the destination folder {job.TargetRoot}…");
                await ClearTargetAsync(serial, job.TargetRoot, ct);
                journal.MarkTargetCleared(jobId);
            }

            var items = journal.GetItems(jobId);
            done = items.Count(i => i.Status == ItemStatus.Done);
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
                progress.Report(new TransferProgress(done, items.Count, failed, bytesDone + cur, bytesTotal, file, cur, size, bps, eta, connection.Name));
            }

            // The speed and time left start afresh: the old connection's average says nothing about the new one.
            void UseConnection()
            {
                Serial = serial = connection.Serial;
                sessionBytes = 0;
                lastReport = TimeSpan.Zero;
                sw.Restart();
            }

            Report(null, 0, 0, force: true);

            foreach (var planned in items.Where(i => i.Status != ItemStatus.Done))
            {
                var item = planned;
                ct.ThrowIfCancellationRequested();
                if (pause != null) await pause.WaitAsync(ct);
                if (bytesTotal - bytesDone >= SpeedTestFromBytes && await connection.SwitchToFasterAsync(ct)) UseConnection();

                var local = new FileInfo(item.LocalPath);
                if (!local.Exists)
                {
                    journal.SetItemStatus(item.Id, ItemStatus.Failed, "No longer on this PC");
                    failed++;
                    Log?.Invoke($"Skipped, because it's no longer on this PC: {item.LocalPath}");
                    continue;
                }

                // Re-tagged since the job was made? Send the file as it is now.
                void UseCurrentSize()
                {
                    if (!local.Exists || local.Length == item.Size) return;
                    bytesTotal += local.Length - item.Size;
                    item = item with { Size = local.Length };
                }
                UseCurrentSize();

                // Already there from an earlier, interrupted run? (A file with its final name is always whole.)
                long? onPhone;
                try { onPhone = await SizeOnPhoneAsync(); }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    if (await IsConnectedAsync(serial) || !await connection.FailOverAsync(ct)) throw;
                    UseConnection();
                    onPhone = await SizeOnPhoneAsync();
                }
                Task<long?> SizeOnPhoneAsync() =>
                    Timed(c => device.GetFileSizeAsync(serial, item.RemotePath, c), RequestTimeout, "checking " + item.RemotePath, ct);

                if (onPhone == item.Size || onPhone == planned.Size)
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
                        await PushOneAsync(serial, item, createdDirs, b => Report(name, b, item.Size), ct);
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
                        {
                            if (attempt >= MaxAttempts || !await connection.FailOverAsync(ct))
                                throw new DeviceDisconnectedException($"The phone was disconnected while sending {name}", ex);
                            UseConnection();
                            await Task.Delay(TimeSpan.FromSeconds(1), ct); // let the phone drop the half-finished push first
                            continue;
                        }
                        if (ex is not (ProtectedPathException or DestinationExistsException) && await IsPhoneFullAsync(serial, item, ex))
                        {
                            // Every later file would fail too. Stop here: this file and the rest stay pending for a resume.
                            Log?.Invoke($"The phone is full, so {name} didn't fit.");
                            throw new PhoneFullException(ex);
                        }
                        if (ex is ProtectedPathException or DestinationExistsException || attempt >= MaxAttempts)
                        {
                            journal.SetItemStatus(item.Id, ItemStatus.Failed, ex.Message);
                            failed++;
                            Log?.Invoke($"Couldn't send {name}: {ex.Message}");
                            await TryDeleteAsync(serial, item.RemotePath + PartialSuffix); // don't leave half files behind
                            break;
                        }
                        Log?.Invoke($"Trying {name} again ({attempt} of {MaxAttempts - 1}): {ex.Message}");
                        await Task.Delay(TimeSpan.FromSeconds(attempt), ct);
                        local.Refresh();
                        UseCurrentSize(); // it may have been edited during the push
                    }
                }
            }

            Report(null, 0, 0, force: true);
            journal.SetJobStatus(jobId, JobStatus.Completed);
            return new TransferOutcome(JobStatus.Completed, done, failed,
                failed == 0 ? $"Sent {Wording.Count(done, "song")}." : $"Sent {Wording.Count(done, "song")}, but {failed:N0} failed. See the log for details.");
        }
        catch (OperationCanceledException)
        {
            journal.SetJobStatus(jobId, JobStatus.Interrupted);
            return new TransferOutcome(JobStatus.Interrupted, done, failed, "Transfer stopped.");
        }
        catch (Exception ex)
        {
            journal.SetJobStatus(jobId, JobStatus.Interrupted);
            return new TransferOutcome(JobStatus.Interrupted, done, failed, ex.Message.TrimEnd('.') + ".");
        }
    }

    /// <summary>Forgets an unfinished job, removing any half-written ".partial" files it left on the phone.</summary>
    public async Task DiscardAsync(long jobId, string? serial, CancellationToken ct = default)
    {
        if (serial != null)
        {
            // One listing instead of a size check per unsent file: a job can have thousands left, and at most a few partials.
            try
            {
                var target = journal.GetJob(jobId)?.TargetRoot;
                var ours = journal.GetItems(jobId).Where(i => i.Status != ItemStatus.Done)
                    .Select(i => RemotePath.Compose(RemotePath.Normalize(i.RemotePath + PartialSuffix)))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (target != null && ours.Count > 0)
                    foreach (var f in await Timed(c => device.ListFilesRecursiveAsync(serial, target, c), RequestTimeout, "listing " + target, ct))
                        if (ours.Contains(RemotePath.Compose(RemotePath.Normalize(f.FullPath)))) await TryDeleteAsync(serial, f.FullPath);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Log?.Invoke("Couldn't check the phone for partly copied songs: " + ex.Message);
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

    /// <summary>
    /// mkdir, push to ".partial", size check, rename. A watchdog cancels the whole step when no bytes move for
    /// <see cref="StallTimeout"/> (a WiFi link that vanished without a reset can otherwise hang a socket for a long time).
    /// </summary>
    private async Task PushOneAsync(string serial, JobItem item, HashSet<string> createdDirs, Action<long> onBytes, CancellationToken ct)
    {
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(ct);
        void Alive() => watchdog.CancelAfter(StallTimeout);
        var wct = watchdog.Token;
        Alive();
        try
        {
            var dir = RemotePath.Parent(item.RemotePath);
            if (!createdDirs.Contains(dir))
            {
                await device.MakeDirectoryAsync(serial, dir, wct);
                createdDirs.Add(dir);
                Alive();
            }

            var partial = item.RemotePath + PartialSuffix;
            await device.PushFileAsync(serial, item.LocalPath, partial, new SyncProgress(b => { Alive(); onBytes(b); }), wct);
            Alive();

            var size = await device.GetFileSizeAsync(serial, partial, wct);
            if (size != item.Size)
                throw new IOException($"The song didn't copy completely ({size} of {item.Size} bytes).");
            Alive();
            await device.MoveAsync(serial, partial, item.RemotePath, wct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && watchdog.IsCancellationRequested)
        {
            throw new TimeoutException($"No progress for {StallTimeout.TotalSeconds:0} seconds.");
        }
    }

    /// <summary>
    /// Whether a failed push failed for lack of space: the phone said so, or what is free (once the half-written file
    /// is removed) is less than the file needs.
    /// </summary>
    private async Task<bool> IsPhoneFullAsync(string serial, JobItem item, Exception ex)
    {
        await TryDeleteAsync(serial, item.RemotePath + PartialSuffix);
        if (ex.Message.Contains("No space left", StringComparison.OrdinalIgnoreCase)) return true;
        try
        {
            using var cts = new CancellationTokenSource(RequestTimeout);
            return await device.GetFreeSpaceAsync(serial, RemotePath.VolumeOf(item.RemotePath), cts.Token) < item.Size;
        }
        catch (Exception) { return false; } // unknown: treat it as an ordinary failure
    }

    /// <summary>Best-effort removal of a leftover file (through the guard, so never in a protected folder).</summary>
    private async Task TryDeleteAsync(string serial, string path)
    {
        try
        {
            using var cts = new CancellationTokenSource(RequestTimeout);
            if (await device.GetFileSizeAsync(serial, path, cts.Token) != null)
                await device.DeleteAsync(serial, path, cts.Token);
        }
        catch (Exception) { /* best effort: the phone may be gone */ }
    }

    private static async Task<T> Timed<T>(Func<CancellationToken, Task<T>> op, TimeSpan limit, string what, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(limit);
        try
        {
            return await op(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"The phone didn't answer within {limit.TotalSeconds:0} seconds ({what}).");
        }
    }

    private static Task Timed(Func<CancellationToken, Task> op, TimeSpan limit, string what, CancellationToken ct) =>
        Timed(async c => { await op(c); return true; }, limit, what, ct);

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

public sealed class PhoneFullException(Exception inner)
    : DeviceException("The phone is full. Free up some space on it first.", inner);

public sealed class DeviceDisconnectedException(string message, Exception inner) : DeviceException(message, inner);
