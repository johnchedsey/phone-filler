using PhoneFiller.Core.Device;
using PhoneFiller.Core.Library;
using PhoneFiller.Core.Selection;

namespace PhoneFiller.Core.Tests;

public sealed class TransferQueueTests : IDisposable
{
    private const string Target = "/storage/emulated/0/Music/Random";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pf-q-" + Guid.NewGuid().ToString("N"));
    private string QueueFile => Path.Combine(_dir, "queue.json");

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* temp */ }
    }

    /// <summary>10 artists × 2 albums × 10 tracks of 100 bytes; even artists are Rock, odd ones Jazz.</summary>
    private static List<Track> Library() =>
        (from a in Enumerable.Range(0, 10)
         from al in Enumerable.Range(0, 2)
         from t in Enumerable.Range(1, 10)
         select new Track
         {
             Path = $@"D:\Music\Artist {a}\Album {al}\{t:00} - Song {a}-{al}-{t}.mp3", Size = 100, Artist = $"Artist {a}",
             AlbumArtist = $"Artist {a}", Album = $"Album {al}", Title = $"Song {a}-{al}-{t}", TrackNo = t, Genre = a % 2 == 0 ? "Rock" : "Jazz",
         }).ToList();

    private static SelectionPlan Plan(List<Track> lib, IReadOnlyList<Track> picked, long cap = 5000, long space = long.MaxValue, int seed = 1,
        int? artistSeed = 9, ArtistQuota[]? quotas = null, GenreFilter? genres = null, SelectionMode mode = SelectionMode.Tracks,
        DeviceIndex? prot = null, DeviceIndex? existing = null,
        DrawParts draw = DrawParts.All, IReadOnlyList<PlannedItem>? keep = null) =>
        SelectionEngine.Plan(new SelectionRequest
        {
            Tracks = lib, Picked = picked, TargetRoot = Target, CapBytes = cap, SpaceBytes = space, Seed = seed, ArtistSeed = artistSeed,
            Quotas = quotas ?? [], Genres = genres ?? new GenreFilter(), Mode = mode, Protected = prot ?? DeviceIndex.Empty, ExistingTarget = existing,
            Draw = draw, Keep = keep ?? [],
        });

    private static List<string> Paths(SelectionPlan p, TrackSource s) => p.Items.Where(i => i.Source == s).Select(i => i.Track.Path).ToList();

    [Fact]
    public void Order_is_picked_then_artist_then_random_without_repeats()
    {
        var lib = Library();
        Track[] picked = [lib[150], lib[3], lib[77], lib[3]];
        var plan = Plan(lib, picked, quotas: [new ArtistQuota("Artist 5", 4)]);

        Assert.Equal([lib[150].Path, lib[3].Path, lib[77].Path], plan.Items.Take(3).Select(i => i.Track.Path));
        Assert.Equal(plan.Items.Select(i => i.Source).Order(), plan.Items.Select(i => i.Source));
        Assert.Equal(4, Paths(plan, TrackSource.Artist).Count);
        Assert.Equal(43, Paths(plan, TrackSource.Random).Count);
        Assert.Equal(plan.Items.Count, plan.Items.Select(i => i.Track.Path).Distinct().Count());
        Assert.Equal(5000, plan.TotalBytes);
    }

    [Fact]
    public void Reroll_changes_only_the_random_part()
    {
        var lib = Library();
        ArtistQuota[] quotas = [new("Artist 5", 4), new("Artist 6", 3)];
        var a = Plan(lib, [lib[0], lib[1]], seed: 1, quotas: quotas);
        var b = Plan(lib, [lib[0], lib[1]], seed: 2, quotas: quotas);
        Assert.Equal(Paths(a, TrackSource.Picked), Paths(b, TrackSource.Picked));
        Assert.Equal(Paths(a, TrackSource.Artist), Paths(b, TrackSource.Artist));
        Assert.NotEqual(Paths(a, TrackSource.Random), Paths(b, TrackSource.Random));

        var c = Plan(lib, [lib[0], lib[1]], seed: 1, artistSeed: 10, quotas: quotas);
        Assert.NotEqual(Paths(a, TrackSource.Artist), Paths(c, TrackSource.Artist));
    }

    [Fact]
    public void Picks_ignore_the_genre_filter_but_the_rest_obeys_it()
    {
        var lib = Library();
        var rock = lib.First(t => t.Genre == "Rock");
        var plan = Plan(lib, [rock], genres: GenreFilter.From(null, ["Rock"]));
        Assert.Equal([rock.Path], Paths(plan, TrackSource.Picked));
        Assert.All(plan.Items.Skip(1), i => Assert.Equal("Jazz", i.Track.Genre));
    }

    [Fact]
    public void Picks_count_towards_an_artist_quota()
    {
        var lib = Library();
        var picked = lib.Where(t => t.Artist == "Artist 5").Take(3).ToList();
        Assert.Equal(2, Paths(Plan(lib, picked, quotas: [new ArtistQuota("Artist 5", 5)]), TrackSource.Artist).Count);
        Assert.Empty(Paths(Plan(lib, picked, quotas: [new ArtistQuota("Artist 5", 2)]), TrackSource.Artist));
    }

    [Theory]
    [InlineData(300)] // exactly reached
    [InlineData(150)] // exceeded
    public void Picks_reaching_the_cap_all_stay_with_a_warning_and_nothing_is_added(long cap)
    {
        var lib = Library();
        var plan = Plan(lib, lib.Take(3).ToList(), cap: cap, quotas: [new ArtistQuota("Artist 5", 4)]);
        Assert.Equal(3, plan.Items.Count);
        Assert.All(plan.Items, i => Assert.Equal(TrackSource.Picked, i.Source));
        Assert.Contains(plan.Warnings, w => w.Contains("size limit"));
    }

    [Fact]
    public void Picks_never_exceed_the_phones_space()
    {
        var lib = Library();
        var plan = Plan(lib, lib.Take(5).ToList(), cap: 5000, space: 350);
        Assert.Equal(300, plan.TotalBytes);
        Assert.Equal(2, plan.SkippedPicks.Count);
        Assert.All(plan.SkippedPicks, s => Assert.False(s.OnPhone));
        Assert.Contains(plan.Warnings, w => w.Contains("free space"));
    }

    [Fact]
    public void Picks_already_on_the_phone_are_reported_not_sent()
    {
        var lib = Library();
        DeviceIndex On(string root, Track t) => new(root, [new RemoteEntry(t.FileName, $"{root}/x/{t.FileName}", false, t.Size)]);
        var plan = Plan(lib, [lib[0], lib[1], lib[2]], prot: On("/storage/emulated/0/Keep", lib[0]), existing: On(Target, lib[1]));
        Assert.Equal([lib[2].Path], Paths(plan, TrackSource.Picked));
        Assert.Equal([lib[0].Path, lib[1].Path], plan.SkippedPicks.Select(s => s.Track.Path));
        Assert.All(plan.SkippedPicks, s => Assert.True(s.OnPhone));
        Assert.DoesNotContain(plan.Items, i => i.Track.Path == lib[0].Path || i.Track.Path == lib[1].Path);
    }

    [Fact]
    public void Album_mode_adds_only_the_rest_of_an_album_with_a_picked_track()
    {
        var lib = Library();
        var plan = Plan(lib, [lib[4]], cap: 1_000_000, mode: SelectionMode.Albums);
        Assert.Equal(lib.Count, plan.Items.Count);
        Assert.Single(plan.Items, i => i.Track.Path == lib[4].Path);
    }

    [Fact]
    public void Drawing_artists_adds_no_random_tracks_and_keeps_those_there()
    {
        var lib = Library();
        ArtistQuota[] one = [new("Artist 5", 4)], two = [new("Artist 5", 4), new("Artist 6", 3)];
        var first = Plan(lib, [lib[0]], quotas: one, draw: DrawParts.Artists);
        Assert.Equal(5, first.Items.Count);
        Assert.Empty(Paths(first, TrackSource.Random));

        var full = Plan(lib, [lib[0]], cap: 3000, quotas: one);
        Assert.Equal(Paths(first, TrackSource.Artist), Paths(full, TrackSource.Artist)); // same tracks once random ones follow
        var more = Plan(lib, [lib[0]], cap: 5000, quotas: two, draw: DrawParts.Artists, keep: full.Items);
        Assert.Equal(Paths(full, TrackSource.Artist), Paths(more, TrackSource.Artist).Take(4)); // the first artist is unaffected
        Assert.Equal(7, Paths(more, TrackSource.Artist).Count);
        Assert.Equal(Paths(full, TrackSource.Random).Except(Paths(more, TrackSource.Artist)), Paths(more, TrackSource.Random));
    }

    [Fact]
    public void Removing_an_artist_or_changing_picks_leaves_everything_else()
    {
        var lib = Library();
        var plan = Plan(lib, [lib[0], lib[1]], quotas: [new ArtistQuota("Artist 5", 4), new ArtistQuota("Artist 6", 3)]);
        List<string> Others(SelectionPlan p, string without) => p.Items.Where(i => i.ForArtist != without).Select(i => i.Track.Path).ToList();

        var removed = Plan(lib, [lib[0], lib[1]], keep: plan.Items.Where(i => i.ForArtist != "Artist 5").ToList(), draw: DrawParts.None);
        Assert.Equal(plan.Items.Count - 4, removed.Items.Count);
        Assert.Equal(Others(plan, "Artist 5"), removed.Items.Select(i => i.Track.Path));

        var unpicked = Plan(lib, [lib[1]], keep: plan.Items, draw: DrawParts.None);
        Assert.Equal(plan.Items.Skip(1).Select(i => i.Track.Path), unpicked.Items.Select(i => i.Track.Path));

        // A new pick in a full queue pushes out one random track, with a warning.
        var extra = lib.First(t => plan.Items.All(i => i.Track.Path != t.Path));
        var added = Plan(lib, [lib[0], lib[1], extra], keep: plan.Items, draw: DrawParts.None);
        Assert.Equal(5000, added.TotalBytes);
        Assert.Equal(Paths(plan, TrackSource.Artist), Paths(added, TrackSource.Artist));
        Assert.Equal(Paths(plan, TrackSource.Random).SkipLast(1), Paths(added, TrackSource.Random));
        Assert.Contains(added.Warnings, w => w.Contains("size limit"));
    }

    [Fact]
    public void Album_mode_still_adds_exactly_the_asked_number_of_artist_tracks()
    {
        var lib = Library();
        ArtistQuota[] quotas = [new("Artist 5", 5), new("Artist 6", 3)];
        var artists = Plan(lib, [], quotas: quotas, mode: SelectionMode.Albums, draw: DrawParts.Artists);
        Assert.Equal(8, artists.Items.Count);
        Assert.Equal(5, artists.Items.Count(i => i.ForArtist == "Artist 5"));

        // The random part is made of whole albums: complete, counting the artist tracks taken from them.
        var full = Plan(lib, [], quotas: quotas, mode: SelectionMode.Albums);
        Assert.Equal(Paths(artists, TrackSource.Artist), Paths(full, TrackSource.Artist));
        Assert.NotEmpty(Paths(full, TrackSource.Random));
        Assert.Equal(full.Items.Count, full.Items.Select(i => i.Track.Path).Distinct().Count());
        foreach (var album in full.Items.Where(i => i.Source == TrackSource.Random).Select(i => i.Track.AlbumKey).Distinct())
            Assert.Equal(10, full.Items.Count(i => i.Track.AlbumKey == album));

        var edited = Plan(lib, [], mode: SelectionMode.Albums, draw: DrawParts.None, keep: full.Items.Where(i => i.ForArtist != "Artist 6").ToList());
        Assert.Equal(full.Items.Count - 3, edited.Items.Count);
    }

    [Fact]
    public void Queue_can_be_set_back()
    {
        var q = new TransferQueue(QueueFile);
        q.Add([@"D:\a.mp3", @"D:\b.mp3"]);
        var before = q.Paths.ToList();
        q.Add([@"D:\c.mp3"]);
        var changes = 0;
        q.Changed += () => changes++;
        q.Set(before);
        q.Set(before);
        Assert.Equal(1, changes);
        Assert.Equal(before, new TransferQueue(QueueFile).Paths);
        Assert.Equal(1, q.Add([@"D:\c.mp3"]));
    }

    [Fact]
    public void Queue_keeps_order_drops_duplicates_and_survives_a_restart()
    {
        var q = new TransferQueue(QueueFile);
        var changes = 0;
        q.Changed += () => changes++;
        Assert.Equal(3, q.Add([@"D:\c.mp3", @"D:\a.mp3", @"D:\é.mp3"]));
        Assert.Equal(1, q.Add([@"d:\A.mp3", @"D:\b.mp3"]));
        Assert.Equal(0, q.Add([@"D:\b.mp3"]));
        Assert.Equal(1, q.Remove([@"D:\A.MP3", @"D:\nope.mp3"]));
        Assert.Equal(3, changes);
        Assert.Equal([@"D:\c.mp3", @"D:\é.mp3", @"D:\b.mp3"], new TransferQueue(QueueFile).Paths);
        Assert.Equal(1, q.Add([@"D:\a.mp3"])); // removed ones can come back
        q.Clear();
        Assert.Empty(new TransferQueue(QueueFile).Paths);
    }

    [Fact]
    public void Damaged_queue_file_starts_empty_and_is_kept_aside()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(QueueFile, "[\"D:\\\\a.mp3\", ");
        var q = new TransferQueue(QueueFile);
        Assert.Empty(q.Paths);
        Assert.True(File.Exists(QueueFile + ".bad"));
        Assert.Equal(1, q.Add([@"D:\b.mp3"]));
        Assert.Single(new TransferQueue(QueueFile).Paths);
    }
}
