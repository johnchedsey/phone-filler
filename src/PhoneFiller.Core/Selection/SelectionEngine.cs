using PhoneFiller.Core.Device;
using PhoneFiller.Core.Library;

namespace PhoneFiller.Core.Selection;

public enum SelectionMode { Tracks, Albums }
public enum TargetMode { Add, Replace }

/// <summary>Why a track is in a plan. Plans are ordered this way too: picked, then artist, then random.</summary>
public enum TrackSource { Picked, Artist, Random }

/// <summary>Which parts of a plan are drawn anew. The others are taken over from <see cref="SelectionRequest.Keep"/>.</summary>
public enum DrawParts
{
    /// <summary>Artist and random tracks.</summary>
    All,
    /// <summary>Artist tracks; random ones are only kept, never added.</summary>
    Artists,
    /// <summary>Nothing: for editing a plan (a pick added or removed, an artist removed).</summary>
    None,
}

public sealed record ArtistQuota(string Artist, int Count);

public sealed class SelectionRequest
{
    public required IReadOnlyList<Track> Tracks { get; init; }
    public required string TargetRoot { get; init; }
    /// <summary>
    /// Hand-picked tracks: always first, in this order, whatever the genre filter says. They may exceed
    /// <see cref="CapBytes"/> (then nothing is added after them) but never <see cref="SpaceBytes"/>.
    /// </summary>
    public IReadOnlyList<Track> Picked { get; init; } = [];
    /// <summary>What the phone can really take. A hard limit, unlike the user's <see cref="CapBytes"/>.</summary>
    public long SpaceBytes { get; init; } = long.MaxValue;
    public long CapBytes { get; init; }
    public int Seed { get; init; }
    /// <summary>Seed for the artist quotas, so the random part can be rerolled without changing them. Null = use <see cref="Seed"/>.</summary>
    public int? ArtistSeed { get; init; }
    public DrawParts Draw { get; init; } = DrawParts.All;
    /// <summary>The items of the plan being changed, for the parts that <see cref="Draw"/> doesn't draw.</summary>
    public IReadOnlyList<PlannedItem> Keep { get; init; } = [];
    /// <summary>How the random part is filled. Picked and artist tracks are always single tracks.</summary>
    public SelectionMode Mode { get; init; } = SelectionMode.Tracks;
    public GenreFilter Genres { get; init; } = new();
    /// <summary>Song lengths allowed for random single tracks. Picked tracks, artist tracks and whole albums may be any length.</summary>
    public LengthFilter Length { get; init; } = new();
    public IReadOnlyList<ArtistQuota> Quotas { get; init; } = [];
    /// <summary>Contents of the protected folders: these tracks are never selected, and no path is planned inside them.</summary>
    public DeviceIndex Protected { get; init; } = DeviceIndex.Empty;
    /// <summary>Contents of the target folder. In Add mode its tracks are skipped and its paths are never overwritten.</summary>
    public DeviceIndex? ExistingTarget { get; init; }
}

/// <param name="ForArtist">For artist tracks: the quota it was drawn for.</param>
public sealed record PlannedItem(Track Track, string RemotePath, TrackSource Source = TrackSource.Picked, string? ForArtist = null);

/// <summary>A hand-picked track that a plan leaves out. <paramref name="OnPhone"/>: it is already there.</summary>
public sealed record SkippedPick(Track Track, string Reason, bool OnPhone);

public sealed record SelectionPlan
{
    public required IReadOnlyList<PlannedItem> Items { get; init; }
    public IReadOnlyList<SkippedPick> SkippedPicks { get; init; } = [];
    public long TotalBytes { get; init; }
    public long CapBytes { get; init; }
    public int Seed { get; init; }
    public int EligibleTracks { get; init; }
    public int SkippedAsDuplicates { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>Pure, deterministic (for given seeds) selection: picked tracks, then artist quotas, then a random fill up to the cap.</summary>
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
        var space = Math.Max(0, r.SpaceBytes);
        var cap = Math.Min(Math.Max(0, r.CapBytes), space);

        var chosen = new List<(Track Track, TrackSource Source, string? ForArtist)>();
        long total = 0;

        // 0. Hand-picked tracks come first. Only what is already on the phone, or can't fit on it, is left out.
        var skippedPicks = new List<SkippedPick>();
        var picked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in r.Picked)
        {
            if (!picked.Add(t.Path)) continue;
            if (r.Protected.Contains(t)) skippedPicks.Add(new SkippedPick(t, "already in a protected folder", OnPhone: true));
            else if (r.ExistingTarget?.Contains(t) ?? false) skippedPicks.Add(new SkippedPick(t, "already in the destination folder", OnPhone: true));
            else if (t.Size > space - total) skippedPicks.Add(new SkippedPick(t, "won't fit in the phone's free space", OnPhone: false));
            else
            {
                chosen.Add((t, TrackSource.Picked, null));
                total += t.Size;
            }
        }
        var noFit = skippedPicks.Count(p => !p.OnPhone);
        if (noFit > 0) warnings.Add($"{Wording.Count(noFit, "picked song")} won't fit in the phone's free space, so {(noFit == 1 ? "it" : "they")} won't be sent.");
        // The picks used up the size limit: they all stay, but nothing is added after them.
        var filledByPicks = chosen.Count > 0 && total >= cap;
        if (filledByPicks) warnings.Add("The songs you picked reach the size limit, so no artist or random songs were added.");

        // 1. Drop tracks already on the phone (protected folder always; target folder in Add mode). Tracks are taken in
        //    path order, not database order (which shifts as scans delete and insert rows), so a seed picks the same
        //    tracks again for the same library and phone contents.
        int dupes = 0;
        var candidates = new List<Track>(r.Tracks.Count);
        foreach (var t in r.Tracks.OrderBy(t => t.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (picked.Contains(t.Path)) continue;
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
        // The length limits are for random single tracks only (whole albums stay whole), so they are applied in step 4
        // and not to the units, which the artist quotas use too.
        var length = r.Mode == SelectionMode.Tracks ? r.Length : new LengthFilter();
        var eligibleTracks = units.Sum(u => u.Tracks.Count(length.Passes));

        bool TryTake(Unit u, TrackSource source, string? forArtist = null)
        {
            if (u.Taken || total + u.Size > cap) return false;
            u.Taken = true;
            total += u.Size;
            chosen.AddRange(u.Tracks.Select(t => (t, source, forArtist)));
            return true;
        }

        // Takes over a part of the plan being changed, as far as it is still available and fits.
        int dropped = 0;
        void KeepPart(TrackSource source)
        {
            var available = candidates.ToDictionary(t => t.Path, StringComparer.OrdinalIgnoreCase);
            foreach (var c in chosen) available.Remove(c.Track.Path);
            var kept = r.Keep.Where(i => i.Source == source && available.ContainsKey(i.Track.Path)).ToList();
            var groups = r.Mode == SelectionMode.Albums && source == TrackSource.Random
                ? kept.GroupBy(i => (object)i.Track.AlbumKey) // whole albums stay whole
                : kept.GroupBy(i => (object)i);
            foreach (var g in groups)
                if (!TryTake(new Unit(g.Select(i => available[i.Track.Path]).ToList()), source, g.First().ForArtist)) dropped += g.Count();
        }

        // 3. Artist quotas: exactly that many single tracks, also when whole albums are used for the random part. Picked
        //    tracks by the artist count towards the number.
        var singles = r.Mode == SelectionMode.Tracks ? units
            : candidates.Where(t => r.Genres.Passes(t.GenreKeys)).Select(t => new Unit([t])).ToList();
        if (r.Draw == DrawParts.None) KeepPart(TrackSource.Artist);
        foreach (var q in r.Quotas.Where(q => r.Draw != DrawParts.None && !filledByPicks && q.Count > 0 && !string.IsNullOrWhiteSpace(q.Artist)))
        {
            var pool = singles.Where(u => !u.Taken && u.MatchesArtist(q.Artist)).ToArray();
            // Each artist has a draw of its own, so adding or removing one doesn't change the tracks of the others.
            (r.ArtistSeed is { } artistSeed ? new Random(SeedFor(artistSeed, q.Artist)) : rng).Shuffle(pool);
            int got = chosen.Count(c => c.Source == TrackSource.Picked && c.Track.MatchesArtist(q.Artist));
            foreach (var u in pool)
            {
                if (got >= q.Count) break;
                if (TryTake(u, TrackSource.Artist, q.Artist)) got += u.Tracks.Count(t => t.MatchesArtist(q.Artist));
            }
            if (got < q.Count)
                warnings.Add(pool.Length == 0 && got == 0
                    ? $"No songs to add for {q.Artist}. They may already be on your phone or be filtered out by genre."
                    : $"Could only add {got} of {q.Count} songs by {q.Artist}.");
        }

        var noneOfLength = eligibleTracks == 0 && units.Count > 0; // the other filters did leave some
        if (r.Draw == DrawParts.All && !filledByPicks && !length.IsEmpty)
        {
            var unknown = units.Sum(u => u.Tracks.Count(t => t.DurationMs <= 0));
            if (unknown > 0) warnings.Add($"{Wording.Count(unknown, "song")} of unknown length {(unknown == 1 ? "was" : "were")} left out of the random songs.");
            if (noneOfLength) warnings.Add("No songs are within the song length range, so no random songs were added.");
        }

        // 4. Random fill up to the cap. An album that an artist track was taken from offers the rest of its tracks.
        if (r.Mode == SelectionMode.Albums)
        {
            var taken = chosen.Select(c => c.Track.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            units = units.Select(u => new Unit(u.Tracks.Where(t => !taken.Contains(t.Path)).ToList())).Where(u => u.Tracks.Count > 0).ToList();
        }
        if (r.Draw != DrawParts.All) KeepPart(TrackSource.Random);
        if (dropped > 0) warnings.Add($"{Wording.Count(dropped, "artist or random song")} {(dropped == 1 ? "was" : "were")} taken out of the queue to stay within the size limit.");
        var rest = r.Draw == DrawParts.All ? units.Where(u => !u.Taken && u.Tracks.All(length.Passes)).ToArray() : [];
        rng.Shuffle(rest);
        int skipStreak = 0;
        long nearlyFull = cap / 100;
        foreach (var u in rest)
        {
            if (total >= cap) break;
            if (TryTake(u, TrackSource.Random)) { skipStreak = 0; continue; }
            if (++skipStreak >= 200 && cap - total < nearlyFull) break;
        }

        // 5. Remote paths: <target>/<AlbumArtist>/<Album>/<file>, never colliding with each other or existing files.
        var used = new HashSet<string>(r.ExistingTarget?.Paths ?? [], StringComparer.OrdinalIgnoreCase);
        var items = chosen.Select(c => new PlannedItem(c.Track, BuildRemotePath(r.TargetRoot, c.Track, used, r.Protected.Roots), c.Source, c.ForArtist)).ToList();

        if (items.Count == 0 && r.Draw == DrawParts.All && !noneOfLength) warnings.Add(eligibleTracks == 0 ? "No songs match your filters." : "Nothing fits within the size limit.");

        return new SelectionPlan
        {
            Items = items,
            SkippedPicks = skippedPicks,
            TotalBytes = total,
            CapBytes = cap,
            Seed = r.Seed,
            EligibleTracks = eligibleTracks,
            SkippedAsDuplicates = dupes,
            Warnings = warnings,
        };
    }

    /// <summary>The same on every run, unlike string.GetHashCode.</summary>
    private static int SeedFor(int seed, string artist)
    {
        unchecked
        {
            uint h = 2166136261 ^ (uint)seed;
            foreach (var c in artist.Trim().ToLowerInvariant()) h = (h ^ c) * 16777619;
            return (int)h;
        }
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
