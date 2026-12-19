namespace PhoneFiller.Core.Library;

public sealed class WatcherOptions
{
    /// <summary>Flush once no event has arrived for this long.</summary>
    public TimeSpan Debounce { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>…but never hold changes longer than this while events keep coming (big copies).</summary>
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>How often to retry watching a root folder that is missing.</summary>
    public TimeSpan RetryMissingRoot { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan Tick { get; init; } = TimeSpan.FromMilliseconds(250);
}

/// <summary>
/// Watches the library roots and batches change notifications into sets of "dirty" paths.
/// Raises <see cref="FullScanRequested"/> when notifications may have been lost (buffer overflow,
/// root folder appeared/disappeared).
/// </summary>
public sealed class LibraryWatcher : IDisposable
{
    private readonly WatcherOptions _opt;
    private readonly HashSet<string> _exts;
    private readonly object _lock = new();
    private readonly HashSet<string> _dirty = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FileSystemWatcher?> _watchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _timer;
    private DateTime _firstDirty, _lastEvent, _lastRootCheck;
    private bool _disposed;

    /// <summary>Batch of changed paths (files or folders, may no longer exist). Raised on a thread-pool thread.</summary>
    public event Action<IReadOnlyCollection<string>>? Flush;
    public event Action<string>? FullScanRequested;
    public event Action? RootsChanged;

    public LibraryWatcher(IEnumerable<string> roots, IEnumerable<string> extensions, WatcherOptions? options = null)
    {
        _opt = options ?? new WatcherOptions();
        _exts = LibraryScanner.ExtensionSet(extensions);
        foreach (var r in roots.Distinct(StringComparer.OrdinalIgnoreCase)) _watchers[r] = null;
        _timer = new Timer(_ => OnTick(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public IReadOnlyList<string> WatchedRoots { get { lock (_lock) return _watchers.Where(w => w.Value != null).Select(w => w.Key).ToList(); } }
    public IReadOnlyList<string> MissingRoots { get { lock (_lock) return _watchers.Where(w => w.Value == null).Select(w => w.Key).ToList(); } }

    public void Start()
    {
        lock (_lock)
            foreach (var root in _watchers.Keys.ToList()) TryWatch(root);
        _lastRootCheck = DateTime.UtcNow;
        _timer.Change(_opt.Tick, _opt.Tick);
        RootsChanged?.Invoke();
    }

    /// <summary>Queue paths for the next flush (also used to retry files that were still being written).</summary>
    public void MarkDirty(IEnumerable<string> paths)
    {
        lock (_lock)
        {
            foreach (var p in paths) AddDirty(p);
        }
    }

    private bool TryWatch(string root)
    {
        if (!Directory.Exists(root)) return false;
        try
        {
            var w = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024,
            };
            w.Created += (_, e) => OnChange(e.FullPath, isChangedEvent: false);
            w.Changed += (_, e) => OnChange(e.FullPath, isChangedEvent: true);
            w.Deleted += (_, e) => OnChange(e.FullPath, isChangedEvent: false);
            w.Renamed += (_, e) => { OnChange(e.OldFullPath, false); OnChange(e.FullPath, false); };
            w.Error += (_, e) => OnError(root, e.GetException());
            w.EnableRaisingEvents = true;
            _watchers[root] = w;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void OnChange(string path, bool isChangedEvent)
    {
        // A folder's "Changed" just means its contents changed; the file events inside cover that.
        if (isChangedEvent && Directory.Exists(path)) return;
        // Ignore existing non-audio files (covers, playlists, temp files). Keep folders and vanished paths.
        if (File.Exists(path) && !_exts.Contains(Path.GetExtension(path))) return;
        lock (_lock) AddDirty(path);
    }

    private void AddDirty(string path)
    {
        var now = DateTime.UtcNow;
        if (_dirty.Count == 0) _firstDirty = now;
        _dirty.Add(path);
        _lastEvent = now;
    }

    private void OnError(string root, Exception ex)
    {
        lock (_lock)
        {
            if (!Directory.Exists(root) && _watchers.TryGetValue(root, out var w) && w != null)
            {
                w.Dispose();
                _watchers[root] = null; // retried by OnTick
            }
        }
        RootsChanged?.Invoke();
        FullScanRequested?.Invoke(ex is InternalBufferOverflowException ? "too many changes at once" : $"watcher error: {ex.Message}");
    }

    private void OnTick()
    {
        if (_disposed) return;
        List<string>? batch = null;
        var rootsCameBack = false;
        var rootsWentAway = false;
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            if (_dirty.Count > 0 && (now - _lastEvent >= _opt.Debounce || now - _firstDirty >= _opt.MaxDelay))
            {
                batch = _dirty.ToList();
                _dirty.Clear();
            }
            if (now - _lastRootCheck >= _opt.RetryMissingRoot)
            {
                _lastRootCheck = now;
                foreach (var (root, w) in _watchers.ToList())
                {
                    if (w == null) { if (TryWatch(root)) rootsCameBack = true; }
                    else if (!Directory.Exists(root)) { w.Dispose(); _watchers[root] = null; rootsWentAway = true; }
                }
            }
        }
        if (batch != null) Flush?.Invoke(batch);
        if (rootsWentAway) RootsChanged?.Invoke();
        if (rootsCameBack)
        {
            RootsChanged?.Invoke();
            FullScanRequested?.Invoke("library folder is available again");
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Dispose();
        lock (_lock)
        {
            foreach (var w in _watchers.Values) w?.Dispose();
            _watchers.Clear();
        }
    }
}
