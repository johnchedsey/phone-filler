using PhoneFiller.Core.Device;
using PhoneFiller.Core.Library;

namespace PhoneFiller.Core.Selection;

public enum SelectionMode { Tracks, Albums }
public enum TargetMode { Add, Replace }

public sealed record ArtistQuota(string Artist, int Count);

public sealed class SelectionRequest
{
    public required IReadOnlyList<Track> Tracks { get; init; }
    public required string TargetRoot { get; init; }
    public long CapBytes { get; init; }
    public int Seed { get; init; }
    public SelectionMode Mode { get; init; } = SelectionMode.Tracks;
    public GenreFilter Genres { get; init; } = new();
    public IReadOnlyList<ArtistQuota> Quotas { get; init; } = [];
    /// <summary>Contents of the protected folders: these tracks are never selected, and no path is planned inside them.</summary>
    public DeviceIndex Protected { get; init; } = DeviceIndex.Empty;
    /// <summary>Contents of the target folder. In Add mode its tracks are skipped and its paths are never overwritten.</summary>
    public DeviceIndex? ExistingTarget { get; init; }
}

public sealed record PlannedItem(Track Track, string RemotePath);

public sealed class SelectionPlan
{
    public required IReadOnlyList<PlannedItem> Items { get; init; }
    public long TotalBytes { get; init; }
    public long CapBytes { get; init; }
    public int Seed { get; init; }
    public int EligibleTracks { get; init; }
    public int SkippedAsDuplicates { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>Pure, deterministic (for a given seed) random selection under a size cap.</summary>
public static class SelectionEngine
{
    /// <summary>min(user cap, free − reserve [+ current target size when it will be cleared]).</summary>
    public static long EffectiveCap(long userCap, long freeBytes, long reserveBytes, TargetMode mode, long existingTargetBytes)
    {
        var available = freeBytes - reserveBytes + (mode == TargetMode.Replace ? existingTargetBytes : 0);
        return Math.Max(0, Math.Min(userCap, available));
    }

    private sealed class Unit(List<Track> tracks)
    {
        public List<Track> Tracks { get; } = tracks;
        public long Size { get; } = tracks.Sum(t => t.Size);
        public bool Taken { get; set; }
        public bool MatchesArtist(string a) => Tracks.Any(t => t.MatchesArtist(a));
    }

    public static SelectionPlan Plan(SelectionRequest r)
    {
        var rng = new Random(r.Seed);
        var warnings = new List<string>();
        var cap = Math.Max(0, r.CapBytes);

        // 1. Drop tracks already on the phone (protected folder always; target folder in Add mode). Tracks are taken in
        //    path order, not database order (which shifts as scans delete and insert rows), so a seed picks the same
        //    tracks again for the same library and phone contents.
        int dupes = 0;
        var candidates = new List<Track>(r.Tracks.Count);
        foreach (var t in r.Tracks.OrderBy(t => t.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (r.Protected.Contains(t) || (r.ExistingTarget?.Contains(t) ?? false)) { dupes++; continue; }
            candidates.Add(t);
        }

        // 2. Build units (single tracks, or whole albums judged by their majority genre).
        List<Unit> units;
        if (r.Mode == SelectionMode.Tracks)
        {
            units = candidates.Where(t => r.Genres.Passes(t.GenreKeys)).Select(t => new Unit([t])).ToList();
        }
        else
        {
            units = [];
            foreach (var album in candidates.GroupBy(t => t.AlbumKey))
            {
                var tracks = album.OrderBy(t => t.Disc).ThenBy(t => t.TrackNo).ThenBy(t => t.FileName, StringComparer.OrdinalIgnoreCase).ToList();
                if (r.Genres.IsEmpty || r.Genres.Passes([MajorityGenre(tracks)]))
                    units.Add(new Unit(tracks));
            }
        }
        var eligibleTracks = units.Sum(u => u.Tracks.Count);

        var chosen = new List<Track>();
        long total = 0;

        bool TryTake(Unit u)
        {
            if (u.Taken || total + u.Size > cap) return false;
            u.Taken = true;
            total += u.Size;
            chosen.AddRange(u.Tracks);
            return true;
        }

        // 3. Artist quotas first.
        foreach (var q in r.Quotas.Where(q => q.Count > 0 && !string.IsNullOrWhiteSpace(q.Artist)))
        {
            var pool = units.Where(u => !u.Taken && u.MatchesArtist(q.Artist)).ToArray();
            rng.Shuffle(pool);
            int got = 0;
            foreach (var u in pool)
            {
                if (got >= q.Count) break;
                if (TryTake(u)) got += u.Tracks.Count(t => t.MatchesArtist(q.Artist));
            }
            if (got < q.Count)
                warnings.Add(pool.Length == 0
                    ? $"No eligible tracks for artist '{q.Artist}' (check genre filter / already on phone)."
                    : $"Only {got} of {q.Count} tracks for '{q.Artist}' fit or were available.");
        }

        // 4. Random fill up to the cap.
        var rest = units.Where(u => !u.Taken).ToArray();
        rng.Shuffle(rest);
        int skipStreak = 0;
        long nearlyFull = cap / 100;
        foreach (var u in rest)
        {
            if (total >= cap) break;
            if (TryTake(u)) { skipStreak = 0; continue; }
            if (++skipStreak >= 200 && cap - total < nearlyFull) break;
        }

        // 5. Remote paths: <target>/<AlbumArtist>/<Album>/<file>, never colliding with each other or existing files.
        var used = new HashSet<string>(r.ExistingTarget?.Paths ?? [], StringComparer.OrdinalIgnoreCase);
        var items = chosen.Select(t => new PlannedItem(t, BuildRemotePath(r.TargetRoot, t, used, r.Protected.Roots))).ToList();

        if (items.Count == 0) warnings.Add(eligibleTracks == 0 ? "No tracks match the current filters." : "Nothing fits under the size cap.");

        return new SelectionPlan
        {
            Items = items,
            TotalBytes = total,
            CapBytes = cap,
            Seed = r.Seed,
            EligibleTracks = eligibleTracks,
            SkippedAsDuplicates = dupes,
            Warnings = warnings,
        };
    }

    private static string MajorityGenre(List<Track> tracks) =>
        tracks.Select(t => t.GenreKeys[0]).GroupBy(g => g).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First().Key;

    /// <param name="avoid">Protected folders. If an artist or album folder name would land inside one (an artist
    /// called "!Music" next to a protected "Music/!Music"), the folder gets a " (2)", " (3)" … suffix instead.</param>
    public static string BuildRemotePath(string targetRoot, Track t, HashSet<string> used, IReadOnlyCollection<string>? avoid = null)
    {
        var root = RemotePath.Normalize(targetRoot);
        bool Use(string p) => used.Add(RemotePath.Compose(p)); // the target's own name may have separate accents
        var artist = RemotePath.SanitizeSegment(t.EffectiveAlbumArtist, "Unknown Artist");
        var album = RemotePath.SanitizeSegment(t.Album, "Unknown Album");
        for (int i = 2; ProtectedPaths.IsProtected(RemotePath.Combine(root, artist), avoid) && i < 100; i++)
            artist = RemotePath.SanitizeSegment(t.EffectiveAlbumArtist, "Unknown Artist") + $" ({i})";
        for (int i = 2; ProtectedPaths.IsProtected(RemotePath.Combine(root, artist, album), avoid) && i < 100; i++)
            album = RemotePath.SanitizeSegment(t.Album, "Unknown Album") + $" ({i})";
        var dir = RemotePath.Combine(root, artist, album);
        var name = RemotePath.SanitizeSegment(t.FileName);
        var path = RemotePath.Combine(dir, name);
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (int i = 2; !Use(path); i++)
            path = RemotePath.Combine(dir, $"{stem} ({i}){ext}");
        return path;
    }
}
