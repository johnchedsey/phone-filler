using PhoneFiller.Core.Device;
using PhoneFiller.Core.Library;
using PhoneFiller.Core.Selection;

namespace PhoneFiller.Core.Tests;

public sealed class QuickSendTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pf-qs-" + Guid.NewGuid().ToString("N"));
    private const string Target = "/storage/emulated/0/Music/Random";

    public QuickSendTests()
    {
        foreach (var f in new[] { @"Album\CD1\01 - A.mp3", @"Album\CD1\02 - B.flac", @"Album\CD2\01 - C.mp3", @"Album\cover.jpg", @"Album\notes.txt", "Single.m4a" })
        {
            var p = Path.Combine(_dir, f);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllBytes(p, new byte[10]);
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* temp */ }
    }

    [Fact]
    public void Expands_folders_recursively_keeps_only_audio_and_dedupes()
    {
        var files = QuickSend.ExpandPaths(
            [Path.Combine(_dir, "Album"), Path.Combine(_dir, @"Album\CD1\01 - A.mp3"), Path.Combine(_dir, "Single.m4a"), Path.Combine(_dir, @"Album\cover.jpg"), "\"" + Path.Combine(_dir, "missing.mp3") + "\""],
            ["mp3", "flac", ".m4a"]);
        Assert.Equal(4, files.Count);
        Assert.DoesNotContain(files, f => f.EndsWith(".jpg") || f.EndsWith(".txt"));
        // grouped by folder (parent before its sub-folders), then by file name
        Assert.Equal(["Single.m4a", "01 - A.mp3", "02 - B.flac", "01 - C.mp3"], files.Select(f => Path.GetFileName(f)!).ToArray());
    }

    [Fact]
    public void Plan_skips_tracks_already_on_phone_and_never_overwrites()
    {
        Track T(string name, long size) => new() { Path = $@"D:\Music\Band\Record\{name}", Size = size, Artist = "Band", AlbumArtist = "Band", Album = "Record", Title = name };
        var tracks = new[] { T("01 - One.mp3", 100), T("02 - Two.mp3", 200), T("03 - Three.mp3", 300), T("04 - Four.mp3", 400) };
        var prot = new DeviceIndex("/storage/emulated/0/Music/Keep", [new RemoteEntry("01 - One.mp3", "/storage/emulated/0/Music/Keep/x/01 - One.mp3", false, 100)]);
        var target = new DeviceIndex(Target,
        [
            new RemoteEntry("02 - Two.mp3", $"{Target}/Band/Record/02 - Two.mp3", false, 200),       // same file: skip
            new RemoteEntry("03 - Three.mp3", $"{Target}/Band/Record/03 - Three.mp3", false, 999),   // different file, same name: don't overwrite
        ]);

        var plan = QuickSend.Plan(tracks, Target, prot, target);

        Assert.Equal(2, plan.Skipped.Count);
        Assert.Contains(plan.Skipped, s => s.Path.EndsWith("01 - One.mp3") && s.Reason.Contains("protected"));
        Assert.Contains(plan.Skipped, s => s.Path.EndsWith("02 - Two.mp3") && s.Reason.Contains("destination"));
        Assert.Equal(2, plan.Items.Count);
        Assert.Equal($"{Target}/Band/Record/03 - Three (2).mp3", plan.Items[0].RemotePath);
        Assert.Equal($"{Target}/Band/Record/04 - Four.mp3", plan.Items[1].RemotePath);
        Assert.Equal(700, plan.TotalBytes);
    }
}
