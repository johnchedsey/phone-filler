namespace PhoneFiller.Core.Library;

public sealed record ArtistEntry(string Name, int Tracks);

/// <summary>The library's artist names, for finding one by typing or picking one at random.</summary>
public sealed class ArtistCatalog
{
    private static readonly HashSet<string> NotAnArtist = new(StringComparer.OrdinalIgnoreCase)
        { "Various Artists", "Various", "VA", "Unknown Artist", "Unknown" };

    private readonly IReadOnlyList<Track> _tracks;
    private readonly List<ArtistEntry> _all;

    public ArtistCatalog(IReadOnlyList<Track> tracks)
    {
        _tracks = tracks;
        // The same names Track.MatchesArtist accepts: the track artist and the album artist.
        var counts = new Dictionary<string, (string Name, int Count)>(StringComparer.OrdinalIgnoreCase);
        void Count(string name) => counts[name] = counts.TryGetValue(name, out var c) ? (c.Name, c.Count + 1) : (name, 1);
        foreach (var t in tracks)
        {
            if (!string.IsNullOrWhiteSpace(t.Artist)) Count(t.Artist);
            var album = t.EffectiveAlbumArtist;
            if (!string.IsNullOrWhiteSpace(album) && !album.Equals(t.Artist, StringComparison.OrdinalIgnoreCase)) Count(album);
        }
        _all = counts.Values.Select(v => new ArtistEntry(v.Name, v.Count)).OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Artists whose name contains the text: an exact match first, then names starting with it, then the rest.</summary>
    public IReadOnlyList<ArtistEntry> Search(string text, int max = 50)
    {
        var s = text.Trim();
        if (s.Length == 0) return [];
        return _all.Where(a => a.Name.Contains(s, StringComparison.OrdinalIgnoreCase))
            .OrderBy(a => a.Name.Equals(s, StringComparison.OrdinalIgnoreCase) ? 0 : a.Name.StartsWith(s, StringComparison.OrdinalIgnoreCase) ? 1 : 2)
            .Take(max).ToList();
    }

    /// <summary>
    /// A random album artist (each equally likely) with at least one track that passes the genre filter, leaving out
    /// the given names and collective ones like "Various Artists". Null when there is none left.
    /// </summary>
    public string? PickRandom(GenreFilter genres, IEnumerable<string> except, Random rng)
    {
        var skip = new HashSet<string>(except.Select(a => a.Trim()), StringComparer.OrdinalIgnoreCase);
        var names = _tracks.Where(t => genres.Passes(t.GenreKeys)).Select(t => t.EffectiveAlbumArtist)
            .Where(a => !string.IsNullOrWhiteSpace(a) && !NotAnArtist.Contains(a.Trim()) && !skip.Contains(a.Trim()))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return names.Count == 0 ? null : names[rng.Next(names.Count)];
    }
}
