using PhoneFiller.Core.Library;

namespace PhoneFiller.Core.Tests;

public class ArtistCatalogTests
{
    private static int _n;
    private static Track T(string artist, string genre = "Rock", string albumArtist = "") =>
        new() { Path = $@"D:\{++_n}.mp3", Artist = artist, AlbumArtist = albumArtist, Genre = genre };

    private static ArtistCatalog Catalog() => new([
        T("Queen"), T("queen"), T("Queens of the Stone Age"), T("Dancing Queen Band"), T("Miles Davis", "Jazz"),
        T("Guest", "Pop", "Various Artists"), T(""),
    ]);

    [Fact]
    public void Search_puts_exact_then_prefix_matches_first_and_counts_tracks()
    {
        var found = Catalog().Search(" QUEEN ");
        Assert.Equal(["Queen", "Queens of the Stone Age", "Dancing Queen Band"], found.Select(a => a.Name));
        Assert.Equal(2, found[0].Tracks);
        Assert.Empty(Catalog().Search("  "));
        Assert.Empty(Catalog().Search("nobody"));
        Assert.Single(Catalog().Search("guest")); // a track artist on a compilation can be found too
    }

    [Fact]
    public void Random_artist_obeys_genres_skips_listed_ones_and_runs_out()
    {
        var c = Catalog();
        Assert.Equal("Miles Davis", c.PickRandom(GenreFilter.From(["Jazz"], null), [], new Random(1)));
        Assert.Null(c.PickRandom(GenreFilter.From(["Jazz"], null), ["miles davis"], new Random(1)));
        Assert.Equal("Guest", c.PickRandom(GenreFilter.From(["Pop"], null), [], new Random(1))); // not "Various Artists"

        var listed = new List<string>();
        while (c.PickRandom(new GenreFilter(), listed, new Random(5)) is { } a) listed.Add(a);
        Assert.Equal(5, listed.Count);
    }

    [Fact]
    public void Album_artist_names_are_only_used_when_the_artist_tag_is_empty()
    {
        var c = new ArtistCatalog([T("The Bats", albumArtist: "MR0072-2"), T("", albumArtist: "Solo"), T("Various Artists", "Pop")]);
        Assert.Empty(c.Search("MR0072"));
        Assert.Equal(1, Assert.Single(c.Search("The Bats")).Tracks);
        Assert.Single(c.Search("Solo"));

        var listed = new List<string>();
        while (c.PickRandom(new GenreFilter(), listed, new Random(5)) is { } a) listed.Add(a);
        Assert.Equal(["Solo", "The Bats"], listed.Order());
    }
}
