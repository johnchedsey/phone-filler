using PhoneFiller.Core.Device;
using PhoneFiller.Core.Library;
using PhoneFiller.Core.Selection;

namespace PhoneFiller.Core.Tests;

public class SelectionEngineTests
{
    private const string Target = "/storage/emulated/0/Music/Random";
    private const long MB = 1024 * 1024;

    /// <summary>20 artists × 5 albums × 10 tracks, ~5 MB each, genres rotate.</summary>
    private static List<Track> Library()
    {
        var genres = new[] { "Rock", "Jazz", "Pop; Dance", "Classical", "" };
        var list = new List<Track>();
        long id = 1;
        for (int a = 0; a < 20; a++)
        for (int al = 0; al < 5; al++)
        for (int t = 1; t <= 10; t++)
            list.Add(new Track
            {
                Id = id++,
                Path = $@"D:\Music\Artist {a}\Album {al}\{t:00} - Song {t}.mp3",
                Size = (4 + (id % 3)) * MB,
                Artist = $"Artist {a}",
                AlbumArtist = $"Artist {a}",
                Album = $"Album {al}",
                Title = $"Song {t}",
                TrackNo = t,
                Genre = genres[(a + al) % genres.Length],
            });
        return list;
    }

    private static SelectionRequest Req(List<Track> lib, long cap, int seed = 42, SelectionMode mode = SelectionMode.Tracks,
        GenreFilter? genres = null, ArtistQuota[]? quotas = null, DeviceIndex? prot = null, DeviceIndex? existing = null) => new()
    {
        Tracks = lib, TargetRoot = Target, CapBytes = cap, Seed = seed, Mode = mode,
        Genres = genres ?? new GenreFilter(), Quotas = quotas ?? [], Protected = prot ?? DeviceIndex.Empty, ExistingTarget = existing,
    };

    [Fact]
    public void Never_exceeds_cap_and_fills_close_to_it()
    {
        var plan = SelectionEngine.Plan(Req(Library(), 500 * MB));
        Assert.True(plan.TotalBytes <= 500 * MB);
        Assert.True(plan.TotalBytes > 490 * MB);
        Assert.Equal(plan.Items.Sum(i => i.Track.Size), plan.TotalBytes);
    }

    [Fact]
    public void Same_seed_same_plan_different_seed_different_plan()
    {
        var lib = Library();
        var a = SelectionEngine.Plan(Req(lib, 300 * MB, seed: 7)).Items.Select(i => i.Track.Id).ToList();
        var b = SelectionEngine.Plan(Req(lib, 300 * MB, seed: 7)).Items.Select(i => i.Track.Id).ToList();
        var c = SelectionEngine.Plan(Req(lib, 300 * MB, seed: 8)).Items.Select(i => i.Track.Id).ToList();
        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
    }

    [Fact]
    public void Genre_include_and_exclude()
    {
        var lib = Library();
        var inc = SelectionEngine.Plan(Req(lib, 10_000 * MB, genres: GenreFilter.From(["rock"], null)));
        Assert.NotEmpty(inc.Items);
        Assert.All(inc.Items, i => Assert.Contains("rock", i.Track.GenreKeys));

        var exc = SelectionEngine.Plan(Req(lib, 10_000 * MB, genres: GenreFilter.From(null, ["Pop", GenreUtil.NoGenreKey])));
        Assert.All(exc.Items, i => Assert.DoesNotContain("pop", i.Track.GenreKeys));
        Assert.All(exc.Items, i => Assert.NotEqual("", i.Track.Genre));
        // multi-genre tag "Pop; Dance" must be excluded via its "pop" part
        Assert.DoesNotContain(exc.Items, i => i.Track.GenreKeys.Contains("dance"));
    }

    [Fact]
    public void Artist_quota_is_met_even_with_tiny_cap()
    {
        var plan = SelectionEngine.Plan(Req(Library(), 40 * MB, quotas: [new ArtistQuota("artist 13", 4)]));
        Assert.True(plan.Items.Count(i => i.Track.Artist == "Artist 13") >= 4);
        Assert.True(plan.TotalBytes <= 40 * MB);
    }

    [Fact]
    public void Quota_warns_when_artist_unknown()
    {
        var plan = SelectionEngine.Plan(Req(Library(), 100 * MB, quotas: [new ArtistQuota("Nobody", 3)]));
        Assert.Contains(plan.Warnings, w => w.Contains("Nobody"));
    }

    [Fact]
    public void Album_mode_never_splits_an_album()
    {
        var lib = Library();
        var plan = SelectionEngine.Plan(Req(lib, 1000 * MB, mode: SelectionMode.Albums));
        Assert.NotEmpty(plan.Items);
        var albumSizes = lib.GroupBy(t => t.AlbumKey).ToDictionary(g => g.Key, g => g.Count());
        foreach (var g in plan.Items.GroupBy(i => i.Track.AlbumKey))
            Assert.Equal(albumSizes[g.Key], g.Count());
        Assert.True(plan.TotalBytes <= 1000 * MB);
    }

    [Fact]
    public void Protected_duplicates_are_skipped_by_filename_and_size()
    {
        var lib = Library();
        var victim = lib[17];
        var prot = new DeviceIndex("/storage/emulated/0/Music/Keep",
            [new RemoteEntry(victim.FileName, "/storage/emulated/0/Music/Keep/x/" + victim.FileName, false, victim.Size)]);
        // victim's filename is shared by other albums with different sizes; only exact name+size match is excluded
        var plan = SelectionEngine.Plan(Req(lib, 100_000 * MB, prot: prot));
        Assert.DoesNotContain(plan.Items, i => i.Track.Id == victim.Id);
        Assert.True(plan.SkippedAsDuplicates >= 1);
    }

    [Fact]
    public void Protected_duplicates_are_skipped_by_artist_title_from_path()
    {
        var lib = Library();
        var victim = lib.First(t => t.Artist == "Artist 3" && t.Title == "Song 7");
        var prot = new DeviceIndex("/storage/emulated/0/Keep",
            [new RemoteEntry("07 - Song 7.flac", "/storage/emulated/0/Keep/Artist 3/Whatever/07 - Song 7.flac", false, 123)]);
        var plan = SelectionEngine.Plan(Req(lib, 100_000 * MB, prot: prot));
        Assert.DoesNotContain(plan.Items, i => i.Track.Artist == "Artist 3" && i.Track.Title == "Song 7");
        Assert.Contains(plan.Items, i => i.Track.Artist == "Artist 4" && i.Track.Title == "Song 7");
        Assert.NotNull(victim);
    }

    [Fact]
    public void Remote_paths_are_unique_inside_target_and_avoid_existing_files()
    {
        var lib = Library();
        var first = lib[0];
        var existingPath = $"{Target}/Artist 0/Album 0/{first.FileName}";
        var existing = new DeviceIndex(Target, [new RemoteEntry(first.FileName, existingPath, false, 1)]); // same name, different size
        var plan = SelectionEngine.Plan(Req(lib, 100_000 * MB, existing: existing));
        Assert.Equal(plan.Items.Count, plan.Items.Select(i => i.RemotePath.ToLowerInvariant()).Distinct().Count());
        Assert.All(plan.Items, i => Assert.StartsWith(Target + "/", i.RemotePath));
        Assert.DoesNotContain(plan.Items, i => i.RemotePath.Equals(existingPath, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Effective_cap_accounts_for_reserve_and_replace()
    {
        Assert.Equal(9 * MB, SelectionEngine.EffectiveCap(50 * MB, 10 * MB, 1 * MB, TargetMode.Add, 5 * MB));
        Assert.Equal(14 * MB, SelectionEngine.EffectiveCap(50 * MB, 10 * MB, 1 * MB, TargetMode.Replace, 5 * MB));
        Assert.Equal(3 * MB, SelectionEngine.EffectiveCap(3 * MB, 10 * MB, 1 * MB, TargetMode.Add, 0));
        Assert.Equal(0, SelectionEngine.EffectiveCap(3 * MB, 0, 1 * MB, TargetMode.Add, 0));
    }
}
