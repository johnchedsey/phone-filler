using PhoneFiller.Core.Library;
using PhoneFiller.Core.Storage;

namespace PhoneFiller.Core.Tests;

public sealed class LibraryWatchTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pf-watch-" + Guid.NewGuid().ToString("N"));
    private readonly string _root;
    private readonly LibraryDb _db;
    private readonly LibraryScanner _scanner;
    private static readonly string[] Exts = ["mp3", "flac"];

    public LibraryWatchTests()
    {
        _root = Path.Combine(_dir, "Music_100%"); // '_' and '%' must not confuse the folder queries
        Directory.CreateDirectory(_root);
        _db = new LibraryDb(new Database(Path.Combine(_dir, "lib.db")));
        _scanner = new LibraryScanner(_db);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch { /* temp */ }
    }

    private string Put(string rel, int size = 100)
    {
        var p = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllBytes(p, new byte[size]);
        return p;
    }

    private Task<PathScanResult> Scan(params string[] paths) => _scanner.ScanPathsAsync(paths, [_root], Exts);
    private List<string> Names() => _db.LoadAll().Select(t => Path.GetRelativePath(_root, t.Path)).OrderBy(x => x).ToList();

    // ------------------------------------------------------------------ targeted scans

    [Fact]
    public async Task Added_file_is_indexed_and_non_audio_ignored()
    {
        var f = Put(@"Band\Album\01 - A.mp3");
        var jpg = Put(@"Band\Album\cover.jpg");
        var r = await Scan(f, jpg);
        Assert.Equal(1, r.Result.Added);
        Assert.Equal([@"Band\Album\01 - A.mp3"], Names());
    }

    [Fact]
    public async Task Modified_file_is_updated_and_unchanged_file_is_skipped()
    {
        var f = Put(@"Band\Album\01 - A.mp3", 100);
        await Scan(f);
        var again = await Scan(f);
        Assert.False(again.Result.HasChanges);

        File.WriteAllBytes(f, new byte[250]);
        var r = await Scan(f);
        Assert.Equal(1, r.Result.Updated);
        Assert.Equal(250, _db.LoadAll().Single().Size);
    }

    [Fact]
    public async Task Copied_in_album_folder_is_indexed_recursively()
    {
        Put(@"New Album\CD1\01.mp3"); Put(@"New Album\CD1\02.mp3"); Put(@"New Album\CD2\01.flac"); Put(@"New Album\folder.jpg");
        var r = await Scan(Path.Combine(_root, "New Album"));
        Assert.Equal(3, r.Result.Added);
    }

    [Fact]
    public async Task Deleted_file_and_deleted_folder_are_removed()
    {
        var a = Put(@"Keep\01.mp3");
        var b = Put(@"Gone\01.mp3");
        Put(@"Gone\Sub\02.mp3");
        await _scanner.ScanAsync([_root], Exts, null, CancellationToken.None);
        Assert.Equal(3, Names().Count);

        File.Delete(a);
        Directory.Delete(Path.Combine(_root, "Gone"), true);
        var r = await Scan(a, Path.Combine(_root, "Gone"));
        Assert.Equal(3, r.Result.Removed);
        Assert.Empty(Names());
    }

    [Fact]
    public async Task Renamed_album_folder_moves_rows()
    {
        Put(@"Band\Old Name\01.mp3"); Put(@"Band\Old Name\02.mp3"); Put(@"Band\Old Name 2\01.mp3");
        await _scanner.ScanAsync([_root], Exts, null, CancellationToken.None);

        Directory.Move(Path.Combine(_root, @"Band\Old Name"), Path.Combine(_root, @"Band\New Name"));
        var r = await Scan(Path.Combine(_root, @"Band\Old Name"), Path.Combine(_root, @"Band\New Name"));

        Assert.Equal(2, r.Result.Removed);
        Assert.Equal(2, r.Result.Added);
        // the sibling "Old Name 2" must not be swept up by the "Old Name" folder query
        Assert.Equal([@"Band\New Name\01.mp3", @"Band\New Name\02.mp3", @"Band\Old Name 2\01.mp3"], Names());
    }

    [Fact]
    public async Task File_being_written_is_deferred_then_picked_up()
    {
        var p = Path.Combine(_root, "copying.flac");
        using (var writer = new FileStream(p, FileMode.Create, FileAccess.Write, FileShare.Read))
        {
            writer.Write(new byte[500]);
            writer.Flush();
            var r = await Scan(p);
            Assert.Equal([p], r.Deferred);
            Assert.Empty(Names());
        }
        var done = await Scan(p);
        Assert.Empty(done.Deferred);
        Assert.Equal(1, done.Result.Added);
    }

    [Fact]
    public async Task Paths_outside_roots_are_ignored()
    {
        var outside = Path.Combine(_dir, "elsewhere.mp3");
        File.WriteAllBytes(outside, new byte[10]);
        var r = await Scan(outside);
        Assert.False(r.Result.HasChanges);
    }

    [Fact]
    public async Task Full_scan_keeps_tracks_of_an_offline_root_but_drops_unconfigured_roots()
    {
        var other = Path.Combine(_dir, "OtherDrive");
        Directory.CreateDirectory(other);
        File.WriteAllBytes(Path.Combine(other, "x.mp3"), new byte[10]);
        Put("y.mp3");
        await _scanner.ScanAsync([_root, other], Exts, null, CancellationToken.None);
        Assert.Equal(2, _db.LoadAll().Count);

        Directory.Move(other, other + "_unplugged"); // root offline
        var r = await _scanner.ScanAsync([_root, other], Exts, null, CancellationToken.None);
        Assert.Equal(0, r.Removed);
        Assert.Equal(2, _db.LoadAll().Count);

        var r2 = await _scanner.ScanAsync([_root], Exts, null, CancellationToken.None); // root removed from settings
        Assert.Equal(1, r2.Removed);
    }

    // ------------------------------------------------------------------ live watching

    private static readonly WatcherOptions Fast = new()
    {
        Debounce = TimeSpan.FromMilliseconds(300),
        MaxDelay = TimeSpan.FromSeconds(5),
        RetryMissingRoot = TimeSpan.FromMilliseconds(300),
        Tick = TimeSpan.FromMilliseconds(50),
    };

    private static async Task<ScanResult> NextChange(System.Collections.Concurrent.BlockingCollection<ScanResult> q)
    {
        var r = await Task.Run(() => q.TryTake(out var x, TimeSpan.FromSeconds(15)) ? x : null);
        return r ?? throw new TimeoutException("no LibraryChanged event");
    }

    [Fact]
    public async Task Service_picks_up_copies_and_deletes_automatically()
    {
        using var svc = new LibraryService(_db, Fast);
        var changes = new System.Collections.Concurrent.BlockingCollection<ScanResult>();
        svc.LibraryChanged += changes.Add;
        await svc.StartAsync([_root], Exts, watch: true);
        Assert.StartsWith("Watching", svc.Status);

        Put(@"Band\Album\01.mp3"); Put(@"Band\Album\02.mp3"); Put(@"Band\Album\03.flac"); Put(@"Band\Album\cover.jpg");
        var added = await NextChange(changes);
        Assert.Equal(3, added.Added);
        Assert.Equal(3, _db.LoadAll().Count);

        Directory.Delete(Path.Combine(_root, "Band"), true);
        var removed = await NextChange(changes);
        Assert.Equal(3, removed.Removed);
        Assert.Empty(_db.LoadAll());
    }

    [Fact]
    public async Task Catch_up_scan_finds_changes_made_while_not_running()
    {
        Put(@"Offline\01.mp3"); Put(@"Offline\02.mp3");
        using var svc = new LibraryService(_db, Fast);
        var changes = new System.Collections.Concurrent.BlockingCollection<ScanResult>();
        svc.LibraryChanged += changes.Add;
        await svc.StartAsync([_root], Exts, watch: true);
        Assert.Equal(2, (await NextChange(changes)).Added);
    }

    [Fact]
    public async Task Turning_watching_back_on_catches_up_on_changes_made_while_off()
    {
        using var svc = new LibraryService(_db, Fast);
        var changes = new System.Collections.Concurrent.BlockingCollection<ScanResult>();
        svc.LibraryChanged += changes.Add;
        await svc.StartAsync([_root], Exts, watch: false);
        Assert.Contains("off", svc.Status);

        Put(@"WhileOff\01.mp3");
        await Task.Delay(800); // longer than the debounce: nothing may be picked up while off
        Assert.Empty(_db.LoadAll());

        svc.Configure([_root], Exts, watch: true);
        Assert.Equal(1, (await NextChange(changes)).Added);
        Assert.StartsWith("Watching", svc.Status);
    }

    [Fact]
    public async Task Missing_root_is_reported_and_picked_up_when_it_appears()
    {
        var late = Path.Combine(_dir, "LateDrive");
        using var svc = new LibraryService(_db, Fast);
        var changes = new System.Collections.Concurrent.BlockingCollection<ScanResult>();
        svc.LibraryChanged += changes.Add;
        await svc.StartAsync([late], Exts, watch: true);
        Assert.Contains("Can't see", svc.Status);

        Directory.CreateDirectory(Path.Combine(late, "A"));
        File.WriteAllBytes(Path.Combine(late, "A", "01.mp3"), new byte[10]);
        Assert.Equal(1, (await NextChange(changes)).Added); // root came back → full scan
        Assert.StartsWith("Watching", svc.Status);
    }
}
