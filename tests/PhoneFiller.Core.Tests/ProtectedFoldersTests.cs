using PhoneFiller.Core.Device;
using PhoneFiller.Core.Library;
using PhoneFiller.Core.Selection;
using PhoneFiller.Core.Storage;
using PhoneFiller.Core.Transfer;

namespace PhoneFiller.Core.Tests;

/// <summary>Several protected folders, including ones nested inside the target folder.</summary>
public sealed class ProtectedFoldersTests : IDisposable
{
    private const string Music = "/storage/emulated/0/Music";
    private const string Bang = Music + "/!Music";
    private const string Deep = Music + "/Old/Keepers";
    private const string Podcasts = "/storage/emulated/0/Podcasts";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pf-prot-" + Guid.NewGuid().ToString("N"));
    private readonly TransferJournal _journal;

    public ProtectedFoldersTests()
    {
        Directory.CreateDirectory(_dir);
        _journal = new TransferJournal(new Database(Path.Combine(_dir, "t.db")));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch { /* temp */ }
    }

    private Track LocalTrack(string name, int size, string artist = "A", string album = "B")
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllBytes(p, new byte[size]);
        return new Track { Path = p, Size = size, Artist = artist, Album = album, Title = Path.GetFileNameWithoutExtension(name) };
    }

    [Fact]
    public async Task Replace_keeps_protected_folders_nested_in_the_target()
    {
        var phone = new FakeDeviceClient();
        phone.Files[Music + "/Old Artist/Old Album/01 - a.mp3"] = 5;
        phone.Files[Music + "/loose.mp3"] = 5;
        phone.Files[Bang + "/Fav/Fav Album/01 - keep.mp3"] = 7;
        phone.Files[Music + "/Old/Other/x.mp3"] = 5;          // sibling of a deeper protected folder: goes
        phone.Files[Deep + "/y.mp3"] = 9;                    // two levels down: stays
        phone.Files[Podcasts + "/ep1.mp3"] = 11;              // protected, outside the target
        var prot = new List<string> { Bang, Deep, Podcasts };
        var safe = new SafeDeviceClient(phone, () => prot);

        var t = LocalTrack("01 - new.mp3", 100);
        var used = new HashSet<string>();
        var items = new List<PlannedItem> { new(t, SelectionEngine.BuildRemotePath(Music, t, used, prot)) };
        var job = _journal.CreateJob(FakeDeviceClient.HardwareId, Music, clearTarget: true, 1, items);
        var outcome = await new TransferEngine(safe, _journal, () => prot).RunAsync(job, FakeDeviceClient.Serial, null, null, CancellationToken.None);

        Assert.Equal(JobStatus.Completed, outcome.Status);
        Assert.Equal(7, phone.Files[Bang + "/Fav/Fav Album/01 - keep.mp3"]);
        Assert.Equal(9, phone.Files[Deep + "/y.mp3"]);
        Assert.Equal(11, phone.Files[Podcasts + "/ep1.mp3"]);
        Assert.False(phone.Files.ContainsKey(Music + "/Old Artist/Old Album/01 - a.mp3"));
        Assert.False(phone.Files.ContainsKey(Music + "/loose.mp3"));
        Assert.False(phone.Files.ContainsKey(Music + "/Old/Other/x.mp3"));
        Assert.Equal(100, phone.Files[Music + "/A/B/01 - new.mp3"]);
        Assert.DoesNotContain(phone.Deletes, d => d.Equals(Music, StringComparison.OrdinalIgnoreCase)); // never the whole target
        Assert.False(_journal.GetJob(job)!.ClearTargetPending);
    }

    [Fact]
    public async Task Replace_without_nested_protected_folder_still_deletes_and_recreates_the_target()
    {
        var phone = new FakeDeviceClient();
        phone.Files[Music + "/Random/old.mp3"] = 5;
        var prot = new List<string> { Bang };
        var t = LocalTrack("01 - new.mp3", 10);
        var items = new List<PlannedItem> { new(t, Music + "/Random/A/B/01 - new.mp3") };
        var job = _journal.CreateJob(FakeDeviceClient.HardwareId, Music + "/Random", clearTarget: true, 1, items);
        await new TransferEngine(new SafeDeviceClient(phone, () => prot), _journal, () => prot)
            .RunAsync(job, FakeDeviceClient.Serial, null, null, CancellationToken.None);
        Assert.Equal([Music + "/Random"], phone.Deletes);
        Assert.False(phone.Files.ContainsKey(Music + "/Random/old.mp3"));
    }

    [Fact]
    public async Task Safe_client_guards_every_protected_folder()
    {
        var phone = new SafeDeviceClient(new FakeDeviceClient(), () => [Bang, Podcasts]);
        await Assert.ThrowsAsync<ProtectedPathException>(() => phone.DeleteAsync("x", Bang));
        await Assert.ThrowsAsync<ProtectedPathException>(() => phone.DeleteAsync("x", Podcasts + "/ep1.mp3"));
        await Assert.ThrowsAsync<ProtectedPathException>(() => phone.DeleteAsync("x", Music)); // contains !Music
        await Assert.ThrowsAsync<ProtectedPathException>(() => phone.PushFileAsync("x", "nope", "/sdcard/Music/!music/a.mp3", null));
        await Assert.ThrowsAsync<ProtectedPathException>(() => phone.MoveAsync("x", Music + "/a.mp3", Podcasts + "/a.mp3"));
        await phone.DeleteAsync("x", Music + "/Some Artist"); // a sibling of a protected folder is fine
        await phone.PushFileAsync("x", Path.Combine(_dir, "missing"), Music + "/!Musical/a.mp3", null).ContinueWith(_ => { }); // not protected: no guard error
    }

    [Fact]
    public async Task Index_load_splits_nested_protected_files_out_of_the_target()
    {
        var phone = new FakeDeviceClient();
        phone.Files[Music + "/A/B/01 - random.mp3"] = 100;
        phone.Files[Bang + "/Fav/Album/01 - fav.mp3"] = 1_000;
        phone.Files[Podcasts + "/ep1.mp3"] = 10_000;
        var (prot, target) = await DeviceIndex.LoadAsync(phone, FakeDeviceClient.Serial, Music, [Bang, Podcasts]);

        Assert.Equal(1, target.FileCount);
        Assert.Equal(100, target.TotalBytes); // Replace frees only this, not the protected 1 000
        Assert.Equal(2, prot.FileCount);
        Assert.True(prot.Contains(new Track { Path = @"C:\x\01 - fav.mp3", Size = 1_000, Artist = "Q", Title = "Zzz" }));
        Assert.True(prot.Contains(new Track { Path = @"C:\x\ep1.mp3", Size = 10_000, Artist = "Q", Title = "Zzz" }));
        // artist|title guessed relative to the protected folder (…/!Music/Fav/Album/01 - fav.mp3 → Fav|fav)
        Assert.True(prot.Contains(new Track { Path = @"C:\x\other.flac", Size = 1, Artist = "Fav", Title = "fav" }));
    }

    [Fact]
    public void Planned_paths_never_land_in_a_protected_folder()
    {
        var used = new HashSet<string>();
        var t = new Track { Path = @"C:\lib\!Music\Hits\01 - x.mp3", Size = 1, Artist = "!Music", Album = "Hits", Title = "x" };
        var path = SelectionEngine.BuildRemotePath(Music, t, used, [Bang]);
        Assert.False(ProtectedPaths.IsProtected(path, [Bang]));
        Assert.Equal(Music + "/!Music (2)/Hits/01 - x.mp3", path);

        var t2 = new Track { Path = @"C:\lib\Old\Keepers\y.mp3", Size = 1, Artist = "Old", Album = "Keepers", Title = "y" };
        Assert.Equal(Music + "/Old/Keepers (2)/y.mp3", SelectionEngine.BuildRemotePath(Music, t2, used, [Deep]));
    }

    [Fact]
    public void Quick_send_skips_tracks_in_any_protected_folder()
    {
        var a = new Track { Path = @"C:\lib\a.mp3", Size = 10, Artist = "A", Album = "B", Title = "a" };
        var b = new Track { Path = @"C:\lib\b.mp3", Size = 20, Artist = "A", Album = "B", Title = "b" };
        var c = new Track { Path = @"C:\lib\c.mp3", Size = 30, Artist = "A", Album = "B", Title = "c" };
        var prot = new DeviceIndex([Bang, Podcasts],
            [new RemoteEntry("a.mp3", Bang + "/x/a.mp3", false, 10), new RemoteEntry("b.mp3", Podcasts + "/b.mp3", false, 20)]);
        var plan = QuickSend.Plan([a, b, c], Music, prot, new DeviceIndex(Music, []));
        Assert.Equal([c.Path], plan.Items.Select(i => i.Track.Path));
        Assert.Equal(2, plan.Skipped.Count);
    }

    [Fact]
    public void Protected_path_helpers()
    {
        Assert.Equal(Bang, ProtectedPaths.Covering("/sdcard/Music/!Music/a/b.mp3", [Podcasts, Bang]));
        Assert.Null(ProtectedPaths.Covering(Music, [Bang]));
        Assert.True(ProtectedPaths.ContainsProtected(Music, [Bang]));
        Assert.False(ProtectedPaths.ContainsProtected(Bang, [Bang]));
        Assert.False(ProtectedPaths.IsProtected(Music + "/!Musical", [Bang]));
        Assert.Equal([Bang, Deep], ProtectedPaths.Inside(Music, [Bang, Podcasts, Deep]));
        Assert.False(ProtectedPaths.IsProtected(Music, ["", "  "]));
    }
}
