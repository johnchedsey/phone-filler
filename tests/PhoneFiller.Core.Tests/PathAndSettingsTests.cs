using PhoneFiller.Core.Device;
using PhoneFiller.Core.Library;
using PhoneFiller.Core.Settings;
using PhoneFiller.Core.Storage;

namespace PhoneFiller.Core.Tests;

public class PathAndSettingsTests
{
    [Theory]
    [InlineData("AC/DC", "AC_DC")]
    [InlineData("What?: \"Live\" <1999>|", "What__ _Live_ _1999__")]
    [InlineData("  trailing dots... ", "trailing dots")]
    [InlineData("", "_")]
    [InlineData("..", "_")]
    public void Sanitize_segment(string input, string expected) =>
        Assert.Equal(expected, RemotePath.SanitizeSegment(input));

    [Fact]
    public void Sanitize_truncates_long_names_but_keeps_extension()
    {
        var s = RemotePath.SanitizeSegment(new string('x', 300) + ".flac");
        Assert.True(s.Length <= 120);
        Assert.EndsWith(".flac", s);
    }

    [Theory]
    [InlineData("/sdcard/Music", "/storage/emulated/0/Music")]
    [InlineData("/storage/self/primary/Music/", "/storage/emulated/0/Music")]
    [InlineData("\\storage\\emulated\\0\\\\x", "/storage/emulated/0/x")]
    [InlineData("/sdcard/Music/Live ", "/storage/emulated/0/Music/Live ")] // another folder than "Live"
    public void Normalize_maps_aliases(string input, string expected) =>
        Assert.Equal(expected, RemotePath.Normalize(input));

    [Fact]
    public void Overlap_detection()
    {
        Assert.True(RemotePath.Overlaps("/sdcard/Music", "/storage/emulated/0/Music/Keep"));
        Assert.True(RemotePath.Overlaps("/storage/emulated/0/music/keep", "/sdcard/Music/Keep"));
        Assert.False(RemotePath.Overlaps("/sdcard/Music/Random", "/sdcard/Music/Keep"));
        Assert.False(RemotePath.Overlaps("/sdcard/Music/Keeper", "/sdcard/Music/Keep"));
    }

    [Fact]
    public void Settings_folder_rules()
    {
        Assert.Null(AppSettings.ValidateFolders("/sdcard/Music/Random", ["/sdcard/Music/Keep"]));
        // A protected folder may sit inside the target (Replace keeps it) …
        Assert.Null(AppSettings.ValidateFolders("/sdcard/Music", ["/sdcard/Music/Keep"]));
        Assert.Null(AppSettings.ValidateFolders("/storage/emulated/0/Music", ["/storage/emulated/0/Music/!Music", "/sdcard/Podcasts"]));
        // … but the target can't be a protected folder or inside one.
        Assert.NotNull(AppSettings.ValidateFolders("/sdcard/Music/Keep", ["/sdcard/Music/Keep"]));
        Assert.NotNull(AppSettings.ValidateFolders("/sdcard/Music/Keep/sub", ["/sdcard/Other", "/sdcard/Music/Keep"]));
        Assert.NotNull(AppSettings.ValidateFolders("/storage/emulated/0/music/KEEP", ["/sdcard/Music/Keep"])); // aliases, case
        Assert.NotNull(AppSettings.ValidateFolders("/sdcard", []));
        Assert.NotNull(AppSettings.ValidateFolders("", []));
    }

    [Fact]
    public void Several_protected_folders_round_trip()
    {
        var path = Path.Combine(Path.GetTempPath(), $"pf-settings-{Guid.NewGuid():N}.json");
        var s = new AppSettings();
        s.ForDevice("HW1").ProtectedFolders = ["/sdcard/Music/!Music", "/sdcard/Podcasts"];
        SettingsStore.Save(s, path);
        var json = File.ReadAllText(path);
        var back = SettingsStore.Load(path);
        File.Delete(path);
        Assert.Equal(["/sdcard/Music/!Music", "/sdcard/Podcasts"], back.Devices["HW1"].ProtectedFolders);
        Assert.DoesNotContain("\"ProtectedFolder\"", json); // the old single-folder key isn't written any more
    }

    [Fact]
    public void Settings_from_before_v0_4_keep_their_protected_folder()
    {
        var path = Path.Combine(Path.GetTempPath(), $"pf-settings-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """
            { "Devices": { "HW1": { "ProtectedFolder": "/sdcard/Music/Keep", "TargetFolder": "/sdcard/Music/Random" },
                           "HW2": { "ProtectedFolder": null } } }
            """);
        var back = SettingsStore.Load(path);
        File.Delete(path);
        Assert.Equal(["/sdcard/Music/Keep"], back.Devices["HW1"].ProtectedFolders);
        Assert.Equal("/sdcard/Music/Random", back.Devices["HW1"].TargetFolder);
        Assert.Empty(back.Devices["HW2"].ProtectedFolders);
    }

    [Fact]
    public void Settings_round_trip()
    {
        var path = Path.Combine(Path.GetTempPath(), $"pf-settings-{Guid.NewGuid():N}.json");
        var s = new AppSettings { LibraryRoots = [@"D:\Music"], ReserveGb = 2, MainWindow = new(-1700, 40, -100, 1000, true),
            HiddenLibraryColumns = ["Path", "Bitrate"], ShowPhoneInfoPanel = false, HiddenQueueColumns = ["Track.Genre"], Theme = AppTheme.Dark };
        s.Current.Quotas.Add(new("Radiohead", 5));
        s.ForDevice("HW1").TargetFolder = "/sdcard/Music/Random";
        SettingsStore.Save(s, path);
        var json = File.ReadAllText(path);
        var back = SettingsStore.Load(path);
        File.Delete(path);
        Assert.Equal(@"D:\Music", back.LibraryRoots.Single());
        Assert.Equal("Radiohead", back.Current.Quotas.Single().Artist);
        Assert.Equal("/sdcard/Music/Random", back.Devices["HW1"].TargetFolder);
        Assert.Equal(new WindowBounds(-1700, 40, -100, 1000, true), back.MainWindow); // negative = monitor left of the main one
        Assert.DoesNotContain("IsUsable", json);
        Assert.Equal(["Path", "Bitrate"], back.HiddenLibraryColumns);
        Assert.False(back.ShowPhoneInfoPanel);
        Assert.Equal(["Track.Genre"], back.HiddenQueueColumns);
        Assert.Equal(AppTheme.Dark, back.Theme);
    }

    [Fact]
    public void Older_settings_without_window_bounds_still_load()
    {
        var path = Path.Combine(Path.GetTempPath(), $"pf-settings-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """{ "LibraryRoots": ["D:\\Music"], "TrayHintShown": true }""");
        var back = SettingsStore.Load(path);
        File.Delete(path);
        Assert.Null(back.MainWindow);
        Assert.Empty(back.HiddenLibraryColumns); // every column shown
        Assert.True(back.ShowPhoneInfoPanel);
        Assert.Equal(AppTheme.System, back.Theme);
        Assert.Equal(@"D:\Music", back.LibraryRoots.Single());
    }

    [Theory]
    [InlineData(0, 0, 1320, 820, true)]
    [InlineData(0, 0, 100, 820, false)] // collapsed width: fall back to the default size
    [InlineData(0, 0, 1320, 0, false)]
    public void Window_bounds_sanity(int l, int t, int r, int b, bool usable) =>
        Assert.Equal(usable, new WindowBounds(l, t, r, b, false).IsUsable);

    [Theory]
    [InlineData("01 - Title", "Title")]
    [InlineData("1-03 Title", "Title")]
    [InlineData("03. Title", "Title")]
    [InlineData("03_Title", "Title")]
    [InlineData("1999", "1999")]
    [InlineData("Title", "Title")]
    public void Strip_track_number(string stem, string expected) =>
        Assert.Equal(expected, PathTags.StripTrackNumber(stem));

    [Fact]
    public void Genre_split_and_keys()
    {
        Assert.Equal(["Rock", "Pop"], GenreUtil.Split("Rock; Pop;rock").ToArray());
        Assert.Equal(["r&b", "soul"], GenreUtil.Keys("R&B/Soul"));
        Assert.Equal([GenreUtil.NoGenreKey], GenreUtil.Keys("  "));
    }

    [Fact]
    public async Task Library_db_round_trip_and_scanner_on_untaggable_files()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pf-lib-" + Guid.NewGuid().ToString("N"));
        var albumDir = Path.Combine(dir, "Some Artist", "Some Album");
        Directory.CreateDirectory(albumDir);
        File.WriteAllBytes(Path.Combine(albumDir, "01 - First Song.mp3"), new byte[1234]); // not a real mp3: falls back to path
        File.WriteAllBytes(Path.Combine(albumDir, "cover.jpg"), new byte[10]);
        try
        {
            var lib = new LibraryDb(new Database(Path.Combine(dir, "lib.db")));
            var result = await new LibraryScanner(lib).ScanAsync([dir], ["mp3"], null, CancellationToken.None);
            Assert.Equal(1, result.FilesSeen);
            var t = lib.LoadAll().Single();
            Assert.Equal("Some Artist", t.Artist);
            Assert.Equal("Some Album", t.Album);
            Assert.Equal("First Song", t.Title);
            Assert.Equal(1234, t.Size);

            var again = await new LibraryScanner(lib).ScanAsync([dir], ["mp3"], null, CancellationToken.None);
            Assert.Equal(0, again.Added + again.Updated); // incremental: nothing changed

            File.Delete(Path.Combine(albumDir, "01 - First Song.mp3"));
            var removed = await new LibraryScanner(lib).ScanAsync([dir], ["mp3"], null, CancellationToken.None);
            Assert.Equal(1, removed.Removed);
            Assert.Empty(lib.LoadAll());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch { /* temp */ }
        }
    }
}
