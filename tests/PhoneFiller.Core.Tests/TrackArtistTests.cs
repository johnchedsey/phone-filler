using PhoneFiller.Core.Library;

namespace PhoneFiller.Core.Tests;

public class TrackArtistTests
{
    [Theory]
    [InlineData("The Bats", "MR0072-2", "The Bats")]
    [InlineData("The Bats", "", "The Bats")]
    [InlineData(" ", "The Bats", "The Bats")]
    public void Library_artist_list_uses_the_artist_tag_first(string artist, string albumArtist, string expected) =>
        Assert.Equal(expected, new Track { Path = @"C:\m\a.mp3", Artist = artist, AlbumArtist = albumArtist }.ListArtist);
}
