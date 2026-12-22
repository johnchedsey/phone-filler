using PhoneFiller.Core.Device;
using PhoneFiller.Core.Library;
using PhoneFiller.Core.Selection;
using PhoneFiller.Core.Settings;
using PhoneFiller.Core.Storage;
using PhoneFiller.Core.Transfer;

namespace PhoneFiller.Core.Tests;

/// <summary>v0.6.1: a full phone, accent spellings, the SD card's own volume, and the settings backup.</summary>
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
