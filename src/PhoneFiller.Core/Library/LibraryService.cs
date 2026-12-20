namespace PhoneFiller.Core.Library;

/// <summary>
/// Keeps the library index current: a catch-up scan at start, a file watcher for live changes,
/// a periodic safety scan, and manual rescans — never more than one scan at a time.
/// Events are raised on thread-pool threads.
/// </summary>
public sealed class LibraryService : IDisposable
{
    private static readonly TimeSpan GiveUpOnLockedFile = TimeSpan.FromMinutes(10);

    private readonly LibraryScanner _scanner;
    private readonly WatcherOptions _watcherOptions;
    private readonly TimeSpan _periodicScan;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, DateTime> _deferredSince = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _life = new();
    private LibraryWatcher? _watcher;
    private Timer? _periodic;
    private CancellationTokenSource? _fullScanCts;
    private List<string> _roots = [];
    private List<string> _extensions = [];
    private bool _watch;
    private int _fullScanPending;

    public LibraryService(LibraryDb db, WatcherOptions? watcherOptions = null, TimeSpan? periodicScan = null)
    {
        _scanner = new LibraryScanner(db);
        _watcherOptions = watcherOptions ?? new WatcherOptions();
        _periodicScan = periodicScan ?? TimeSpan.FromHours(6);
    }

    /// <summary>Something was added, changed or removed (from any kind of scan).</summary>
    public event Action<ScanResult>? LibraryChanged;
    /// <summary>A full scan started (progress reported) — or finished (null).</summary>
    public event Action<ScanProgress?>? FullScanProgress;
    public event Action? StatusChanged;

    public bool IsFullScanRunning { get; private set; }
    public string Status { get; private set; } = "Not started";

    // ------------------------------------------------------------------ lifecycle

    /// <summary>Starts watching (if enabled), then runs a catch-up scan for changes made while we weren't running.</summary>
    public Task StartAsync(IEnumerable<string> roots, IEnumerable<string> extensions, bool watch)
    {
        Configure(roots, extensions, watch, scan: false);
        _periodic = new Timer(_ => { if (_watch) RequestFullScan("periodic check"); }, null, _periodicScan, _periodicScan);
        return RunFullScanAsync("catch-up", null, _life.Token);
    }

    /// <summary>Apply new settings (roots, file types, watch on/off). Triggers a full scan when roots/types changed.</summary>
    public void Configure(IEnumerable<string> roots, IEnumerable<string> extensions, bool watch, bool scan = true)
    {
        var newRoots = roots.ToList();
        var newExts = extensions.ToList();
        var changed = !newRoots.SequenceEqual(_roots, StringComparer.OrdinalIgnoreCase) || !newExts.SequenceEqual(_extensions, StringComparer.OrdinalIgnoreCase);
        _roots = newRoots;
        _extensions = newExts;
        var turnedOn = watch && !_watch;
        if (changed || watch != _watch || (watch && _watcher == null))
        {
            _watch = watch;
            _watcher?.Dispose();
            _watcher = null;
            if (watch && _roots.Count > 0)
            {
                _watcher = new LibraryWatcher(_roots, _extensions, _watcherOptions);
                _watcher.Flush += paths => _ = ProcessChangesAsync(paths);
                _watcher.FullScanRequested += RequestFullScan;
                _watcher.RootsChanged += UpdateStatus;
                _watcher.Start();
            }
            UpdateStatus();
        }
        if (scan && changed) RequestFullScan("settings changed");
        else if (scan && turnedOn) RequestFullScan("watching turned on"); // catch changes made while it was off
    }

    public void Dispose()
    {
        _life.Cancel();
        _periodic?.Dispose();
        _watcher?.Dispose();
        _fullScanCts?.Cancel();
    }

    // ------------------------------------------------------------------ scans

    /// <summary>Queue a background full (incremental) scan; coalesces repeated requests.</summary>
    public void RequestFullScan(string reason)
    {
        if (Interlocked.Exchange(ref _fullScanPending, 1) == 1) return;
        _ = RunFullScanAsync(reason, null, _life.Token);
    }

    /// <summary>Manual "Rescan library": waits for any running scan, then scans everything.</summary>
    public Task<ScanResult?> RescanAllAsync(IProgress<ScanProgress>? progress, CancellationToken ct) =>
        RunFullScanAsync("manual", progress, ct);

    public void CancelFullScan() => _fullScanCts?.Cancel();

    private async Task<ScanResult?> RunFullScanAsync(string reason, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        try { await _gate.WaitAsync(ct); }
        catch (OperationCanceledException) { return null; }
        Interlocked.Exchange(ref _fullScanPending, 0);
        using var scanCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _life.Token);
        _fullScanCts = scanCts;
        IsFullScanRunning = true;
        Status = "Scanning library…";
        StatusChanged?.Invoke();
        try
        {
            var relay = new SyncProgress<ScanProgress>(p => { progress?.Report(p); FullScanProgress?.Invoke(p); });
            var result = await _scanner.ScanAsync(_roots, _extensions, relay, scanCts.Token);
            if (result.HasChanges) LibraryChanged?.Invoke(result);
            return result;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            // Background scans are fire-and-forget: an exception here (a NAS dropping mid-scan, a database error)
            // would otherwise vanish. The next trigger (watcher, 6-hourly, wake, manual) scans again.
            AppLog.Error($"Library scan ({reason})", ex);
            return null;
        }
        finally
        {
            _fullScanCts = null;
            IsFullScanRunning = false;
            FullScanProgress?.Invoke(null);
            _gate.Release();
            UpdateStatus();
        }
    }

    private async Task ProcessChangesAsync(IReadOnlyCollection<string> paths)
    {
        try { await _gate.WaitAsync(_life.Token); }
        catch (OperationCanceledException) { return; }
        PathScanResult r;
        try
        {
            r = await _scanner.ScanPathsAsync(paths, _roots, _extensions, _life.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            // The batch was already taken off the watcher, so scan everything rather than lose these changes.
            AppLog.Error("Processing library changes", ex);
            RequestFullScan("change could not be processed: " + ex.Message);
            return;
        }
        finally
        {
            _gate.Release();
        }

        // Files still being copied: try again later, but not forever.
        var now = DateTime.UtcNow;
        var retry = new List<string>();
        lock (_deferredSince)
        {
            foreach (var p in paths) if (!r.Deferred.Contains(p, StringComparer.OrdinalIgnoreCase)) _deferredSince.Remove(p);
            foreach (var p in r.Deferred)
            {
                if (!_deferredSince.TryGetValue(p, out var since)) _deferredSince[p] = since = now;
                if (now - since < GiveUpOnLockedFile) retry.Add(p);
                else _deferredSince.Remove(p);
            }
        }
        if (retry.Count > 0) _watcher?.MarkDirty(retry);
        if (r.Result.HasChanges) LibraryChanged?.Invoke(r.Result);
    }

    private void UpdateStatus()
    {
        if (!IsFullScanRunning)
        {
            Status = _roots.Count == 0 ? "No library folders set"
                : !_watch ? "Automatic updates are off"
                : _watcher == null ? "Not watching"
                : _watcher.MissingRoots is { Count: > 0 } missing
                    ? $"Can't see {string.Join(", ", missing)} (will keep checking)"
                    : $"Watching {string.Join(", ", _watcher.WatchedRoots)}";
        }
        StatusChanged?.Invoke();
    }

    private sealed class SyncProgress<T>(Action<T> a) : IProgress<T>
    {
        public void Report(T value) => a(value);
    }
}
