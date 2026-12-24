namespace PhoneFiller.Core.Library;

/// <summary>One audio file in the PC library, with the tags we care about.</summary>
public sealed class Track
{
    private string[]? _genreKeys;
    private string _genre = "";

    public long Id { get; set; }
    public required string Path { get; init; }
    public long Size { get; set; }
    /// <summary>Last-write time, UTC ticks. Used for incremental rescans.</summary>
    public long MTime { get; set; }
    public string Artist { get; set; } = "";
    public string AlbumArtist { get; set; } = "";
    public string Album { get; set; } = "";
    public string Title { get; set; } = "";
    public int TrackNo { get; set; }
    public int Disc { get; set; }
    public int Year { get; set; }

    /// <summary>Raw genre text as displayed, multiple genres joined with "; ".</summary>
    public string Genre
    {
        get => _genre;
        set { _genre = value ?? ""; _genreKeys = null; }
    }

    public int DurationMs { get; set; }
    public int Bitrate { get; set; }
    public string Format { get; set; } = "";
    public DateTime DateAdded { get; set; }

    // ---- derived ----
    /// <summary>Normalized genre keys (lower-case, split). Never empty: untagged tracks get <see cref="GenreUtil.NoGenreKey"/>.</summary>
    public string[] GenreKeys => _genreKeys ??= GenreUtil.Keys(_genre);
    public TimeSpan Duration => TimeSpan.FromMilliseconds(DurationMs);
    public string FileName => System.IO.Path.GetFileName(Path);
    public string Folder => System.IO.Path.GetDirectoryName(Path) ?? "";
    public string EffectiveAlbumArtist => string.IsNullOrWhiteSpace(AlbumArtist) ? Artist : AlbumArtist;
    /// <summary>The Library's Artists list and the Transfer page's artist search and random artist go by this: the Artist tag, or the album artist when that is empty.</summary>
    public string ListArtist => string.IsNullOrWhiteSpace(Artist) ? AlbumArtist : Artist;
    public string DiscTrack => Disc > 0 ? $"{Disc}-{TrackNo:00}" : TrackNo > 0 ? TrackNo.ToString("00") : "";

    /// <summary>Groups tracks into albums: album artist + album + folder.</summary>
    public string AlbumKey => $"{EffectiveAlbumArtist}\u001f{Album}\u001f{Folder}".ToLowerInvariant();

    private string? _searchText;
    /// <summary>Lower-cased blob of the searchable fields, built on first use.</summary>
    public string SearchText => _searchText ??=
        $"{Artist}\n{AlbumArtist}\n{Album}\n{Title}\n{_genre}\n{Year}\n{FileName}".ToLowerInvariant();

    public bool MatchesArtist(string artist) =>
        string.Equals(Artist, artist, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(EffectiveAlbumArtist, artist, StringComparison.OrdinalIgnoreCase);
}
