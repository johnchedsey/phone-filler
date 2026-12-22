namespace PhoneFiller.Core.Library;

public sealed record ScanProgress(string Phase, int Done, int Total, string? Current = null);

public sealed record ScanResult(int FilesSeen, int Added, int Updated, int Removed, int Failed, TimeSpan Elapsed)
{
    public bool HasChanges => Added + Updated + Removed > 0;
}

/// <summary>Result of a targeted rescan; <see cref="Deferred"/> files were still being written and should be retried.</summary>
public sealed record PathScanResult(ScanResult Result, IReadOnlyList<string> Deferred);

/// <summary>
/// Incremental library scan: only files whose size or mtime changed are re-read.
/// Tags are read in parallel; results are written to SQLite in batches.
/// </summary>
public sealed class LibraryScanner(LibraryDb db)
{
    private const int BatchSize = 1000;
    private static readonly EnumerationOptions Recursive = new() { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System };

    public static HashSet<string> ExtensionSet(IEnumerable<string> extensions) =>
        new(extensions.Select(e => "." + e.Trim().TrimStart('.').ToLowerInvariant()), StringComparer.OrdinalIgnoreCase);

    public static bool IsUnder(string path, string folder)
    {
        var f = folder.TrimEnd('\\', '/');
        return path.Length > f.Length && path.StartsWith(f, StringComparison.OrdinalIgnoreCase) && path[f.Length] is '\\' or '/';
    }

    // ------------------------------------------------------------------ full scan

    public Task<ScanResult> ScanAsync(IEnumerable<string> roots, IEnumerable<string> extensions,
        IProgress<ScanProgress>? progress, CancellationToken ct) =>
        Task.Run(() => Scan(roots.ToList(), extensions.ToList(), progress, ct), ct);

    private ScanResult Scan(List<string> roots, List<string> extensions, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var exts = ExtensionSet(extensions);
        var stamps = db.LoadStamps();

        progress?.Report(new ScanProgress("Finding files", 0, 0));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var toRead = new List<FileInfo>();
        var onlineRoots = roots.Where(Directory.Exists).ToList();
        foreach (var root in onlineRoots)
        {
            foreach (var fi in ListFiles(root))
            {
                ct.ThrowIfCancellationRequested();
                if (!exts.Contains(fi.Extension)) continue;
                if (!seen.Add(fi.FullName)) continue;
                if (IsChangedOnDisk(stamps, fi)) toRead.Add(fi);
                if (seen.Count % 2000 == 0) progress?.Report(new ScanProgress("Finding files", seen.Count, 0));
            }
        }

        var (added, updated, failed) = ReadAndStore(toRead, stamps, progress, ct);

        // Remove tracks that disappeared from a root we could read, or whose root is no longer configured.
        // Never remove tracks of a root that is merely offline (unplugged/sleeping drive).
        var removed = stamps.Keys.Where(p =>
            onlineRoots.Any(r => IsUnder(p, r)) ? !seen.Contains(p) : !roots.Any(r => IsUnder(p, r))).ToList();
        if (removed.Count > 0) db.Delete(removed);

        progress?.Report(new ScanProgress("Done", toRead.Count, toRead.Count));
        return new ScanResult(seen.Count, added, updated, removed.Count, failed, sw.Elapsed);
    }

    // ------------------------------------------------------------------ targeted scan (file watcher)

    /// <summary>
    /// Re-checks only the given paths: changed/new audio files are (re)read; existing folders are reconciled
    /// with the DB (adds + removes, covers copied/renamed album folders); vanished paths are removed with everything under them.
    /// Paths outside <paramref name="roots"/> are ignored. Files still being written are returned as deferred.
    /// </summary>
    public Task<PathScanResult> ScanPathsAsync(IEnumerable<string> dirtyPaths, IEnumerable<string> roots,
        IEnumerable<string> extensions, CancellationToken ct = default) =>
        Task.Run(() => ScanPaths(dirtyPaths.ToList(), roots.ToList(), extensions.ToList(), ct), ct);

    private PathScanResult ScanPaths(List<string> dirty, List<string> roots, List<string> extensions, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var exts = ExtensionSet(extensions);
        var paths = dirty.Select(p => Path.GetFullPath(p).TrimEnd('\\'))
            .Where(p => roots.Any(r => IsUnder(p, r)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Folders (existing ones, and vanished paths that may have been folders) cover everything below them.
        var folders = paths.Where(p => !File.Exists(p) && (Directory.Exists(p) || !Path.HasExtension(p) || !exts.Contains(Path.GetExtension(p)))).ToList();
        paths = paths.Where(p => !folders.Any(f => IsUnder(p, f))).ToList();

        var stamps = new Dictionary<string, (long Size, long MTime)>(StringComparer.OrdinalIgnoreCase);
        var toRead = new List<FileInfo>();
        var deferred = new List<string>();
        var removed = new List<string>();
        int seen = 0;

        void Consider(FileInfo fi)
        {
            seen++;
            if (!IsChangedOnDisk(stamps, fi)) return;
            if (IsBeingWritten(fi.FullName)) deferred.Add(fi.FullName);
            else toRead.Add(fi);
        }

        foreach (var p in paths)
        {
            ct.ThrowIfCancellationRequested();
            if (File.Exists(p))
            {
                if (!exts.Contains(Path.GetExtension(p))) continue;
                if (db.GetStamp(p) is { } st) stamps[p] = st;
                Consider(new FileInfo(p));
            }
            else if (Directory.Exists(p))
            {
                var under = db.LoadStampsUnder(p);
                foreach (var (k, v) in under) stamps[k] = v;
                var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var f in ListFiles(p))
                {
                    if (!exts.Contains(f.Extension)) continue;
                    present.Add(f.FullName);
                    Consider(f);
                }
                removed.AddRange(under.Keys.Where(k => !present.Contains(k)));
            }
            else
            {
                if (db.GetStamp(p) != null) removed.Add(p);   // a deleted file
                removed.AddRange(db.LoadStampsUnder(p).Keys);  // a deleted folder
            }
        }

        var (added, updated, failed) = ReadAndStore(toRead, stamps, null, ct);
        removed = removed.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (removed.Count > 0) db.Delete(removed);
        return new PathScanResult(new ScanResult(seen, added, updated, removed.Count, failed, sw.Elapsed), deferred);
    }

    // ------------------------------------------------------------------ shared

    /// <summary>
    /// Every file below a folder, with the size and mtime that came with the folder listing. Asking for them per file
    /// (new FileInfo(path)) costs an extra disk or network round trip for each of 50k+ files.
    /// </summary>
    private static IEnumerable<FileInfo> ListFiles(string folder) => new DirectoryInfo(folder).EnumerateFiles("*", Recursive);

    /// <summary>
    /// Like <see cref="IsChanged"/>, but a difference is confirmed with the file itself: a listing can lag behind (a file
    /// just written, a hard link), and the values stored must be the real ones.
    /// </summary>
    private static bool IsChangedOnDisk(Dictionary<string, (long Size, long MTime)> stamps, FileInfo fi)
    {
        if (!IsChanged(stamps, fi)) return false;
        fi.Refresh();
        return fi.Exists && IsChanged(stamps, fi);
    }

    private static bool IsChanged(Dictionary<string, (long Size, long MTime)> stamps, FileInfo fi) =>
        !stamps.TryGetValue(fi.FullName, out var st) || st.Size != fi.Length || st.MTime != fi.LastWriteTimeUtc.Ticks;

    /// <summary>True while another process still has the file open for writing (e.g. a copy in progress).</summary>
    public static bool IsBeingWritten(string path)
    {
        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return false;
        }
        catch (IOException)
        {
            return File.Exists(path);
        }
        catch (UnauthorizedAccessException)
        {
            return false; // unreadable for good; TagReader will fall back to path info
        }
    }

    private (int Added, int Updated, int Failed) ReadAndStore(List<FileInfo> toRead, Dictionary<string, (long, long)> stamps,
        IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        int added = 0, updated = 0, failed = 0, done = 0;
        for (int i = 0; i < toRead.Count; i += BatchSize)
        {
            ct.ThrowIfCancellationRequested();
            var batch = toRead.GetRange(i, Math.Min(BatchSize, toRead.Count - i));
            var results = new Track[batch.Count];
            Parallel.For(0, batch.Count, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, j =>
            {
                results[j] = TagReader.Read(batch[j], out var ok);
                if (!ok) Interlocked.Increment(ref failed);
            });
            db.Upsert(results);
            foreach (var t in results)
                if (stamps.ContainsKey(t.Path)) updated++; else added++;
            done += batch.Count;
            progress?.Report(new ScanProgress("Reading tags", done, toRead.Count, batch[^1].FullName));
        }
        return (added, updated, failed);
    }
}
