using PhoneFiller.Core.Device;
using PhoneFiller.Core.Library;
using PhoneFiller.Core.Selection;
using PhoneFiller.Core.Settings;

namespace PhoneFiller.Core.Tests;

/// <summary>A preview can only run on the phone and folders it was made for; settings never silently reset.</summary>
public sealed class PlanAndSettingsSafetyTests : IDisposable
{
    private const string Music = "/storage/emulated/0/Music";
    private const string Bang = Music + "/!Music";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pf-safety-" + Guid.NewGuid().ToString("N"));

    public PlanAndSettingsSafetyTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* temp */ }
    }

    // ------------------------------------------------------------------ plan stamp (finding 1)

    private static PlanStamp Stamp(string? hw = "HW1", string? target = Music, string[]? prot = null,
        TargetMode mode = TargetMode.Replace, bool indexed = true) => new(hw, target, prot ?? [Bang], mode, indexed);

    [Fact]
    public void Plan_runs_only_in_the_situation_it_was_made_for()
    {
        var plan = Stamp();
        Assert.Null(plan.CannotStartReason(Stamp()));
        // Aliases, case, order and duplicates of the same folders are the same situation.
        Assert.Null(plan.CannotStartReason(Stamp(target: "/sdcard/music/", prot: ["/sdcard/Music/!music", Bang])));

        Assert.NotNull(plan.CannotStartReason(Stamp(hw: "HW2")));                       // another phone
        Assert.NotNull(plan.CannotStartReason(Stamp(hw: null)));                        // no phone now
        Assert.NotNull(plan.CannotStartReason(Stamp(target: Music + "/Random")));        // target changed
        Assert.NotNull(plan.CannotStartReason(Stamp(prot: [])));                        // protected folders forgotten
        Assert.NotNull(plan.CannotStartReason(Stamp(prot: [Bang, Music + "/Keep"])));    // one added
        Assert.NotNull(plan.CannotStartReason(Stamp(mode: TargetMode.Add)));            // Replace/Add switched
    }

    [Fact]
    public void A_preview_made_without_the_phone_never_runs()
    {
        var offline = Stamp(hw: null, prot: [], indexed: false);
        Assert.NotNull(offline.CannotStartReason(Stamp()));
        // Even when everything else happens to match (same hardware id from before the disconnect).
        Assert.NotNull(Stamp(indexed: false).CannotStartReason(Stamp()));
    }

    // ------------------------------------------------------------------ settings recovery (finding 2)

    private string SettingsPath => Path.Combine(_dir, "settings.json");

    private static AppSettings WithProtected()
    {
        var s = new AppSettings();
        s.ForDevice("HW1").TargetFolder = Music;
        s.ForDevice("HW1").ProtectedFolders = [Bang];
        return s;
    }

    [Fact]
    public void Each_save_keeps_the_previous_file_as_a_backup()
    {
        SettingsStore.Save(WithProtected(), SettingsPath);
        Assert.False(File.Exists(SettingsStore.BackupPath(SettingsPath))); // nothing to back up on the first save
        var second = WithProtected();
        second.ReserveGb = 3;
        SettingsStore.Save(second, SettingsPath);

        Assert.Equal(1, SettingsStore.Load(SettingsStore.BackupPath(SettingsPath)).ReserveGb);
        Assert.Equal(3, SettingsStore.Load(SettingsPath).ReserveGb);
        Assert.False(File.Exists(SettingsPath + ".tmp"));
    }

    [Theory]
    [InlineData("{ \"Devices\": { \"HW1\": ")] // cut off mid-write
    [InlineData("")]                           // empty after a power cut
    [InlineData("\0\0\0\0\0\0")]               // zero-filled
    [InlineData("null")]
    public void A_damaged_file_is_restored_from_the_backup(string damaged)
    {
        SettingsStore.Save(WithProtected(), SettingsPath);
        SettingsStore.Save(WithProtected(), SettingsPath); // now there is a .bak
        File.WriteAllText(SettingsPath, damaged);

        var r = SettingsStore.LoadDetailed(SettingsPath);

        Assert.Equal(SettingsLoadStatus.RestoredFromBackup, r.Status);
        Assert.Equal([Bang], r.Settings.Devices["HW1"].ProtectedFolders);
        Assert.Equal(damaged, File.ReadAllText(SettingsStore.DamagedCopyPath(SettingsPath))); // kept for a look
        Assert.NotNull(r.Problem);
    }

    [Fact]
    public void A_damaged_file_without_a_backup_is_reported_and_left_alone()
    {
        File.WriteAllText(SettingsPath, "{ broken");
        var r = SettingsStore.LoadDetailed(SettingsPath);

        Assert.Equal(SettingsLoadStatus.Unreadable, r.Status);
        Assert.Empty(r.Settings.Devices); // defaults, which the caller must not save without asking
        Assert.Equal("{ broken", File.ReadAllText(SettingsPath));
    }

    [Fact]
    public void A_missing_file_is_a_first_run_unless_a_backup_exists()
    {
        Assert.Equal(SettingsLoadStatus.Missing, SettingsStore.LoadDetailed(SettingsPath).Status);

        SettingsStore.Save(WithProtected(), SettingsPath);
        SettingsStore.Save(WithProtected(), SettingsPath);
        File.Delete(SettingsPath);
        var r = SettingsStore.LoadDetailed(SettingsPath);
        Assert.Equal(SettingsLoadStatus.RestoredFromBackup, r.Status);
        Assert.Equal([Bang], r.Settings.Devices["HW1"].ProtectedFolders);
    }

    [Fact]
    public void A_file_being_written_by_another_process_is_still_read()
    {
        SettingsStore.Save(WithProtected(), SettingsPath);
        // The main app holds the file open (sharing reads) while a quick-send loads it.
        using var writer = new FileStream(SettingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        var r = SettingsStore.LoadDetailed(SettingsPath);
        Assert.Equal(SettingsLoadStatus.Ok, r.Status);
    }

    // ------------------------------------------------------------------ target folder rules (finding 8)

    [Theory]
    [InlineData("/storage/emulated/0/DCIM")]
    [InlineData("/sdcard/Download")]
    [InlineData("/sdcard/pictures/")]
    [InlineData("/storage/emulated/0/Documents")]
    [InlineData("/storage/emulated/0/Movies")]
    [InlineData("/storage/emulated/0/Android")]
    [InlineData("/storage/emulated/0/Android/media/com.app")]
    [InlineData("/storage/1234-ABCD/DCIM")]          // SD card
    [InlineData("/storage/1234-ABCD")]               // SD card root
    [InlineData("/storage/emulated/10")]             // another user's storage root
    [InlineData("/storage/emulated/0/Music/../DCIM")]
    public void System_folders_and_roots_are_not_targets(string target) =>
        Assert.NotNull(AppSettings.ValidateFolders(target, []));

    [Theory]
    [InlineData("/storage/emulated/0/Music")]        // the user's own target
    [InlineData("/sdcard/Music/Random")]
    [InlineData("/storage/emulated/0/Download/Phone Filler")] // a folder of its own inside a system folder
    [InlineData("/storage/emulated/0/Random Music")]
    [InlineData("/storage/1234-ABCD/Music")]
    public void Ordinary_folders_are_fine_targets(string target) =>
        Assert.Null(AppSettings.ValidateFolders(target, []));

    // ------------------------------------------------------------------ track numbers (finding 14)

    [Theory]
    [InlineData("01 - Title", "Title")]
    [InlineData("1 - Title", "Title")]
    [InlineData("01 Title", "Title")]
    [InlineData("1-03 Title", "Title")]
    [InlineData("1.03 - Title", "Title")]
    [InlineData("7) Title", "Title")]
    [InlineData("7 Seconds", "7 Seconds")]
    [InlineData("101 Dalmatians", "101 Dalmatians")]
    [InlineData("1999", "1999")]
    [InlineData("2 + 2 = 5", "2 + 2 = 5")]
    public void Strip_track_number_keeps_numbers_that_belong_to_the_title(string stem, string expected) =>
        Assert.Equal(expected, PathTags.StripTrackNumber(stem));

    [Fact]
    public void A_title_that_starts_with_two_digits_still_matches_on_the_phone()
    {
        // On the phone: Jay-Z/The Black Album/99 Problems.mp3 (no track number in the name).
        var idx = new DeviceIndex(Music, [new RemoteEntry("99 Problems.mp3", Music + "/Jay-Z/The Black Album/99 Problems.mp3", false, 1)]);
        Assert.True(idx.Contains(new Track { Path = @"D:\x\other name.flac", Size = 2, Artist = "Jay-Z", Title = "99 Problems" }));
        Assert.False(idx.Contains(new Track { Path = @"D:\x\other name.flac", Size = 2, Artist = "Jay-Z", Title = "Encore" }));
    }

    // ------------------------------------------------------------------ seed reproducibility (finding 12)

    [Fact]
    public void Same_seed_picks_the_same_tracks_whatever_order_the_database_returns()
    {
        var lib = Enumerable.Range(0, 300).Select(i => new Track
        {
            Path = $@"D:\Music\A{i % 7}\B{i % 13}\{i:000}.mp3", Size = 1000 + i, Artist = $"A{i % 7}", Album = $"B{i % 13}", Title = $"T{i}",
        }).ToList();
        SelectionPlan Run(IEnumerable<Track> order) => SelectionEngine.Plan(new SelectionRequest
            { Tracks = order.ToList(), TargetRoot = Music, CapBytes = 60_000, Seed = 7 });

        var a = Run(lib).Items.Select(i => i.Track.Path).ToList();
        var b = Run(Enumerable.Reverse(lib)).Items.Select(i => i.Track.Path).ToList();
        var c = Run(lib.OrderBy(t => t.Size % 17)).Items.Select(i => i.Track.Path).ToList();
        Assert.NotEmpty(a);
        Assert.Equal(a, b);
        Assert.Equal(a, c);
    }
}
