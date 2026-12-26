using PhoneFiller.Core.Library;
using PhoneFiller.Core.Selection;
using PhoneFiller.Core.Settings;

namespace PhoneFiller.Core.Tests;

public class LengthFilterTests
{
    private const long MB = 1024 * 1024;

    [Theory]
    [InlineData("00.10.00", 600)]
    [InlineData("01.02.03", 3723)]
    [InlineData("1:02:03", 3723)]
    [InlineData("10.00", 600)]
    [InlineData("90.00", 5400)]
    [InlineData(" 45 ", 45)]
    [InlineData("99.59.59", 359999)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("00.00.00", null)]
    public void Parses_lengths(string? text, int? expected)
    {
        Assert.True(LengthFilter.TryParse(text, out var s));
        Assert.Equal(expected, s);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("-5")]
    [InlineData("10.")]
    [InlineData("00.60.00")]
    [InlineData("00.00.75")]
    [InlineData("1.2.3.4")]
    [InlineData("100.00.00")]
    [InlineData("9999.59.59")]
    [InlineData("99999999999")]
    public void Refuses_what_is_not_a_length(string text) => Assert.False(LengthFilter.TryParse(text, out _));

    [Fact]
    public void Formats_as_hh_mm_ss()
    {
        Assert.Equal("00.10.00", LengthFilter.Format(600));
        Assert.Equal("01.02.03", LengthFilter.Format(3723));
        Assert.Equal("", LengthFilter.Format(null));
    }

    [Theory]
    [InlineData(59_999, false)]
    [InlineData(60_000, true)]
    [InlineData(600_900, true)] // shown as 10:00
    [InlineData(601_000, false)]
    [InlineData(0, false)] // unknown
    public void Limits_are_inclusive(int ms, bool passes) =>
        Assert.Equal(passes, new LengthFilter(60, 600).Passes(new Track { Path = "x", DurationMs = ms }));

    [Fact]
    public void One_limit_or_none()
    {
        var hour = new Track { Path = "x", DurationMs = 3_600_000 };
        Assert.True(new LengthFilter(MinSeconds: 600).Passes(hour));
        Assert.False(new LengthFilter(MaxSeconds: 600).Passes(hour));
        Assert.True(new LengthFilter().Passes(new Track { Path = "x" }));
    }

    /// <summary>10 albums of 5 tracks lasting 1, 5, 10, 15 and 0 (unknown) minutes.</summary>
    private static List<Track> Library() =>
        (from a in Enumerable.Range(0, 10)
         from t in Enumerable.Range(0, 5)
         select new Track
         {
             Path = $@"D:\Music\Artist {a}\Album\{t}.mp3", Size = MB, Artist = $"Artist {a}", Album = "Album", TrackNo = t + 1,
             Genre = "Rock", DurationMs = new[] { 1, 5, 10, 15, 0 }[t] * 60_000,
         }).ToList();

    private static SelectionRequest Req(List<Track> lib, SelectionMode mode, LengthFilter length) => new()
    {
        Tracks = lib, TargetRoot = "/storage/emulated/0/Music/Random", CapBytes = 1000 * MB, Seed = 1, ArtistSeed = 1, Mode = mode, Length = length,
        Picked = [lib[3]], Quotas = [new ArtistQuota("Artist 1", 5)],
    };

    [Fact]
    public void Only_random_tracks_are_limited()
    {
        var plan = SelectionEngine.Plan(Req(Library(), SelectionMode.Tracks, new LengthFilter(120, 600)));
        var random = plan.Items.Where(i => i.Source == TrackSource.Random).ToList();
        Assert.Equal(18, random.Count); // the 5 and 10 minute tracks of the 9 other artists
        Assert.All(random, i => Assert.InRange(i.Track.DurationMs, 120_000, 600_000));
        Assert.Contains(plan.Items, i => i.Source == TrackSource.Picked && i.Track.DurationMs == 900_000);
        Assert.Equal(5, plan.Items.Count(i => i.Source == TrackSource.Artist));
        Assert.Contains(plan.Warnings, w => w.Contains("unknown length"));
    }

    [Fact]
    public void Whole_albums_are_not_limited()
    {
        var plan = SelectionEngine.Plan(Req(Library(), SelectionMode.Albums, new LengthFilter(120, 600)));
        Assert.Equal(50, plan.Items.Count); // everything: 1 picked, 5 artist, 44 random
        Assert.Equal(44, plan.Items.Count(i => i.Source == TrackSource.Random));
        Assert.Empty(plan.Warnings);
    }

    [Fact]
    public void Says_when_no_track_has_an_allowed_length()
    {
        var plan = SelectionEngine.Plan(Req(Library(), SelectionMode.Tracks, new LengthFilter(MinSeconds: 7200)));
        Assert.DoesNotContain(plan.Items, i => i.Source == TrackSource.Random);
        Assert.Contains(plan.Warnings, w => w.Contains("song length range"));
    }

    [Fact]
    public void Keeping_the_queue_ignores_the_length()
    {
        var lib = Library();
        var before = SelectionEngine.Plan(Req(lib, SelectionMode.Tracks, new LengthFilter()));
        var after = SelectionEngine.Plan(new SelectionRequest
        {
            Tracks = lib, TargetRoot = "/storage/emulated/0/Music/Random", CapBytes = 1000 * MB, Keep = before.Items, Draw = DrawParts.None,
            Picked = [lib[3]], Length = new LengthFilter(MaxSeconds: 60),
        });
        Assert.Equal(before.Items.Count, after.Items.Count);
    }

    [Fact]
    public void Settings_keep_the_limits_and_old_settings_have_none()
    {
        var file = Path.Combine(Path.GetTempPath(), $"pf-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(file, """{ "Current": { "CapGb": 20 } }""");
            var s = SettingsStore.Load(file);
            Assert.True(s.Current.Length.IsEmpty);
            s.Current.MaxLengthSeconds = 600;
            SettingsStore.Save(s, file);
            Assert.Equal(new LengthFilter(null, 600), SettingsStore.Load(file).Current.Length);
        }
        finally
        {
            File.Delete(file);
            File.Delete(SettingsStore.BackupPath(file));
        }
    }
}
