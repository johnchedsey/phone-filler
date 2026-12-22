using PhoneFiller.Core.Device;
using PhoneFiller.Core.Library;
using PhoneFiller.Core.Selection;
using PhoneFiller.Core.Settings;
using PhoneFiller.Core.Storage;
using PhoneFiller.Core.Transfer;

namespace PhoneFiller.Core.Tests;

/// <summary>v0.6.1 and v0.6.2: a full phone, accent spellings, the SD card's own volume, and the settings backup.</summary>
public sealed class ReviewFixesTests : IDisposable
{
    private const string Music = "/storage/emulated/0/Music";
    private const string Composed = "Beyonc\u00e9";
    private const string Decomposed = "Beyonce\u0301";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pf-fix-" + Guid.NewGuid().ToString("N"));

    public ReviewFixesTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch { /* temp */ }
    }

    // ------------------------------------------------------------------ phone full

    [Theory]
    [InlineData("Push failed: couldn't write: No space left on device", 100L << 30)]
    [InlineData("connection reset", 50L)] // the phone gave no reason, but the file can't fit
    public async Task A_full_phone_stops_the_job_and_it_can_be_resumed(string error, long free)
    {
        var journal = new TransferJournal(new Database(Path.Combine(_dir, "t.db")));
        var items = Enumerable.Range(0, 3).Select(i =>
        {
            var p = Path.Combine(_dir, $"{i}.mp3");
            File.WriteAllBytes(p, new byte[100]);
            return new PlannedItem(new Track { Path = p, Size = 100 }, $"{Music}/A/B/{i}.mp3");
        }).ToList();
        var job = journal.CreateJob(FakeDeviceClient.HardwareId, Music, clearTarget: false, 1, items);
        var phone = new FakeDeviceClient { PushError = error, FreeBytes = free };
        var engine = new TransferEngine(phone, journal);

        var full = await engine.RunAsync(job, FakeDeviceClient.Serial, null, null, CancellationToken.None);

        Assert.Equal(JobStatus.Interrupted, full.Status);
        Assert.Contains("full", full.Message);
        Assert.Single(phone.Pushes);
        Assert.Empty(phone.Files); // no .partial left behind
        Assert.All(journal.GetItems(job), i => Assert.Equal(ItemStatus.Pending, i.Status));

        phone.PushError = null;
        phone.FreeBytes = 100L << 30;
        var resumed = await engine.RunAsync(job, FakeDeviceClient.Serial, null, null, CancellationToken.None);
        Assert.Equal(JobStatus.Completed, resumed.Status);
        Assert.Equal(3, resumed.Done);
    }

    // ------------------------------------------------------------------ re-tagged files, discard

    private (TransferJournal Journal, long Job) JobFor(string file, long plannedSize)
    {
        var journal = new TransferJournal(new Database(Path.Combine(_dir, "t.db")));
        return (journal, journal.CreateJob(FakeDeviceClient.HardwareId, Music, clearTarget: false, 1,
            [new PlannedItem(new Track { Path = file, Size = plannedSize }, Music + "/A/B/s.mp3")]));
    }

    [Fact]
    public async Task A_file_retagged_after_the_preview_is_sent_once_at_its_new_size()
    {
        var file = Path.Combine(_dir, "s.mp3");
        File.WriteAllBytes(file, new byte[900]);
        var (journal, job) = JobFor(file, plannedSize: 800);
        var phone = new FakeDeviceClient();
        var outcome = await new TransferEngine(phone, journal).RunAsync(job, FakeDeviceClient.Serial, null, null, CancellationToken.None);
        Assert.Equal((JobStatus.Completed, 1, 0), (outcome.Status, outcome.Done, outcome.Failed));
        Assert.Single(phone.Pushes);
        Assert.Equal(900, phone.Files[Music + "/A/B/s.mp3"]);
    }

    [Fact]
    public async Task Discard_removes_only_the_jobs_own_partials_without_checking_every_file()
    {
        var journal = new TransferJournal(new Database(Path.Combine(_dir, "t.db")));
        var job = journal.CreateJob(FakeDeviceClient.HardwareId, Music, clearTarget: false, 1,
            Enumerable.Range(0, 500).Select(i => new PlannedItem(new Track { Path = $@"C:\{i}.mp3", Size = 1 }, $"{Music}/{i}.mp3")));
        var phone = new FakeDeviceClient();
        phone.Files[Music + "/7.mp3.partial"] = 1;
        phone.Files[Music + "/other.mp3.partial"] = 1;
        await new TransferEngine(phone, journal).DiscardAsync(job, FakeDeviceClient.Serial);
        Assert.Equal([Music + "/other.mp3.partial"], phone.Files.Keys);
        Assert.InRange(phone.SizeChecks, 0, 1);
        Assert.Null(journal.GetJob(job));
    }

    [Fact]
    public async Task Discard_forgets_the_job_even_if_the_phone_cannot_be_listed()
    {
        var (journal, job) = JobFor(Path.Combine(_dir, "none.mp3"), 1);
        await new TransferEngine(new FakeDeviceClient { ListingsFail = true }, journal).DiscardAsync(job, FakeDeviceClient.Serial);
        Assert.Null(journal.GetJob(job));
    }

    // ------------------------------------------------------------------ long names

    [Theory]
    [InlineData("\u3042", 200)]     // Japanese: 3 bytes each
    [InlineData("\U0001F3B5", 100)] // an emoji: 2 chars, 4 bytes
    [InlineData("x", 200)]
    public void A_long_name_fits_androids_limit_and_is_recognised_on_the_phone(string ch, int count)
    {
        var track = new Track { Path = $@"C:\m\{string.Concat(Enumerable.Repeat(ch, count))}.mp3", Size = 5, Artist = "A", AlbumArtist = "A", Album = "B", Title = "T" };
        var path = SelectionEngine.BuildRemotePath(Music, track, []);
        var name = RemotePath.FileName(path);
        Assert.EndsWith(".mp3", name);
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(name + " (99).partial"), 1, 255);
        Assert.DoesNotContain('\uFFFD', System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(name))); // no split emoji
        Assert.True(new DeviceIndex(Music, [new RemoteEntry(name, path, false, 5)]).Contains(track));
    }

    // ------------------------------------------------------------------ clashing names

    [Theory]
    [InlineData("Song.mp3")]
    [InlineData("Song (Live).mp3")]
    [InlineData("Song (2).mp3")] // a PC name that already looks like a numbered copy
    public void Tracks_with_the_same_file_name_are_all_recognised_after_sending(string name)
    {
        // Same artist, album and file name from three folders, with titles the path can't reveal.
        var tracks = Enumerable.Range(1, 3).Select(i => new Track
            { Path = $@"C:\m\CD{i}\{name}", Size = 100 + i, Artist = "A", AlbumArtist = "A", Album = "B", Title = "Title " + i }).ToList();
        var sent = QuickSend.Plan(tracks, Music, DeviceIndex.Empty, new DeviceIndex(Music, [])).Items;
        Assert.Equal(3, sent.Select(i => i.RemotePath).Distinct().Count());

        var onPhone = new DeviceIndex(Music, sent.Select(i => new RemoteEntry(RemotePath.FileName(i.RemotePath), i.RemotePath, false, i.Track.Size)));
        Assert.Empty(QuickSend.Plan(tracks, Music, DeviceIndex.Empty, onPhone).Items);

        // Another track with that name but its own size is still new.
        Assert.False(onPhone.Contains(new Track { Path = $@"C:\m\CD4\{name}", Size = 999, Artist = "A", Album = "B", Title = "Title 4" }));
    }

    // ------------------------------------------------------------------ adb dropping the connection

    [Fact]
    public async Task A_dropped_adb_connection_is_a_device_error()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var serve = Task.Run(async () =>
        {
            for (var i = 0; i < 3; i++)
            {
                using var c = await listener.AcceptTcpClientAsync();
                _ = await c.GetStream().ReadAsync(new byte[256]);
            }
        });
        var adb = new AdbClient("127.0.0.1", ((System.Net.IPEndPoint)listener.LocalEndpoint).Port);
        await Assert.ThrowsAsync<DeviceException>(() => adb.ListDevicesAsync());
        await Assert.ThrowsAsync<DeviceException>(() => adb.ShellAsync("s", "true"));
        await Assert.ThrowsAsync<DeviceException>(() => adb.GetFileSizeAsync("s", "/x"));
        await serve;
    }

    // ------------------------------------------------------------------ library database and scan

    [Fact]
    public void Unused_track_indexes_from_older_versions_are_dropped()
    {
        var file = Path.Combine(_dir, "t.db");
        using (var c = new Database(file).Open())
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "CREATE INDEX ix_tracks_artist ON tracks(artist COLLATE NOCASE);";
            cmd.ExecuteNonQuery();
        }
        using var again = new Database(file).Open();
        using var q = again.CreateCommand();
        q.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name LIKE 'ix_tracks%'";
        Assert.Equal(0L, q.ExecuteScalar());
    }

    [Fact]
    public async Task A_full_scan_rereads_only_changed_files_and_stores_their_real_size()
    {
        var root = Path.Combine(_dir, "lib", "Artist", "Album");
        Directory.CreateDirectory(root);
        foreach (var n in new[] { "a", "b" }) File.WriteAllBytes(Path.Combine(root, n + ".MP3"), new byte[10]);
        var db = new LibraryDb(new Database(Path.Combine(_dir, "t.db")));
        var scanner = new LibraryScanner(db);
        Task<ScanResult> Scan() => scanner.ScanAsync([Path.Combine(_dir, "lib")], ["mp3"], null, CancellationToken.None);

        Assert.Equal(2, (await Scan()).Added);
        Assert.False((await Scan()).HasChanges);
        File.WriteAllBytes(Path.Combine(root, "a.MP3"), new byte[25]);
        var r = await Scan();
        Assert.Equal((0, 1, 0), (r.Added, r.Updated, r.Removed));
        Assert.Equal(25, db.GetStamp(Path.Combine(root, "a.MP3"))!.Value.Size);
    }

    // ------------------------------------------------------------------ accents

    [Theory]
    [InlineData(Composed, Decomposed)]
    [InlineData(Decomposed, Composed)]
    public async Task The_guard_covers_both_spellings_of_an_accent(string isProtected, string used)
    {
        var safe = new SafeDeviceClient(new FakeDeviceClient(), () => [$"{Music}/{isProtected}"]);
        await Assert.ThrowsAsync<ProtectedPathException>(() => safe.MakeDirectoryAsync("s", $"{Music}/{used}/Album"));
        await Assert.ThrowsAsync<ProtectedPathException>(() => safe.DeleteAsync("s", $"{Music}/{used}"));
        Assert.False(ProtectedPaths.ContainsProtected($"{Music}/{used}", [$"{Music}/{isProtected}"]));
    }

    [Theory]
    [InlineData(Composed, Decomposed)]
    [InlineData(Decomposed, Composed)]
    public void Planning_and_duplicate_checks_treat_both_spellings_as_one_name(string onPhone, string onPc)
    {
        var track = new Track { Path = $@"C:\m\{onPc}.mp3", Size = 7, Artist = onPc, AlbumArtist = onPc, Album = "B" };
        Assert.StartsWith($"{Music}/{Composed} (2)/", SelectionEngine.BuildRemotePath(Music, track, [], [$"{Music}/{onPhone}"]));

        var existing = new DeviceIndex(Music, [new RemoteEntry(onPhone + ".mp3", $"{Music}/{onPhone}/B/{onPhone}.mp3", false, 7)]);
        Assert.True(existing.Contains(track));
        var used = new HashSet<string>(existing.Paths, StringComparer.OrdinalIgnoreCase);
        Assert.EndsWith(" (2).mp3", SelectionEngine.BuildRemotePath(Music, track, used));
    }

    // ------------------------------------------------------------------ free space volume

    [Theory]
    [InlineData(null, "/storage/emulated/0")]
    [InlineData("/sdcard/Music", "/storage/emulated/0")]
    [InlineData("/storage/1234-ABCD/Music/Random", "/storage/1234-ABCD")]
    public void Free_space_is_read_from_the_targets_volume(string? target, string volume) =>
        Assert.Equal(volume, RemotePath.VolumeOf(target));

    // ------------------------------------------------------------------ settings backup

    [Fact]
    public void Saving_over_a_damaged_file_keeps_the_good_backup()
    {
        var path = Path.Combine(_dir, "settings.json");
        var settings = new AppSettings();
        settings.ForDevice("X").ProtectedFolders.Add(Music + "/!Music");
        SettingsStore.Save(settings, path);
        SettingsStore.Save(settings, path);

        File.WriteAllText(path, "{ broken");
        var restored = SettingsStore.LoadDetailed(path);
        Assert.Equal(SettingsLoadStatus.RestoredFromBackup, restored.Status);
        SettingsStore.Save(restored.Settings, path);

        File.WriteAllText(path, "{ broken again");
        var again = SettingsStore.LoadDetailed(path);
        Assert.Equal(SettingsLoadStatus.RestoredFromBackup, again.Status);
        Assert.Equal([Music + "/!Music"], again.Settings.Devices["X"].ProtectedFolders);
    }
}
