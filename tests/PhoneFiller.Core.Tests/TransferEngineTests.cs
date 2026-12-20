using PhoneFiller.Core.Device;
using PhoneFiller.Core.Library;
using PhoneFiller.Core.Selection;
using PhoneFiller.Core.Storage;
using PhoneFiller.Core.Transfer;

namespace PhoneFiller.Core.Tests;

public sealed class TransferEngineTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pf-tests-" + Guid.NewGuid().ToString("N"));
    private readonly TransferJournal _journal;
    private const string Target = "/storage/emulated/0/Music/Random";
    private const string Protected = "/storage/emulated/0/Music/Keep";

    public TransferEngineTests()
    {
        Directory.CreateDirectory(_dir);
        _journal = new TransferJournal(new Database(Path.Combine(_dir, "t.db")));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch { /* temp */ }
    }

    private List<PlannedItem> MakeFiles(int count, int size)
    {
        var used = new HashSet<string>();
        var items = new List<PlannedItem>();
        for (int i = 0; i < count; i++)
        {
            var p = Path.Combine(_dir, $"{i:000} - Song.mp3");
            File.WriteAllBytes(p, new byte[size]);
            var t = new Track { Path = p, Size = size, Artist = "A", Album = "B", Title = "S" + i };
            items.Add(new PlannedItem(t, SelectionEngine.BuildRemotePath(Target, t, used)));
        }
        return items;
    }

    [Fact]
    public async Task Completes_and_leaves_no_partials()
    {
        var phone = new FakeDeviceClient();
        var items = MakeFiles(5, 10_000);
        var job = _journal.CreateJob(FakeDeviceClient.HardwareId, Target, clearTarget: false, seed: 1, items);
        var outcome = await new TransferEngine(phone, _journal).RunAsync(job, FakeDeviceClient.Serial, null, null, CancellationToken.None);

        Assert.Equal(JobStatus.Completed, outcome.Status);
        Assert.Equal(5, phone.Files.Count);
        Assert.DoesNotContain(phone.Files.Keys, k => k.EndsWith(TransferEngine.PartialSuffix));
        Assert.All(items, i => Assert.Equal(10_000, phone.Files[i.RemotePath]));
    }

    [Fact]
    public async Task Cable_pull_mid_file_then_resume_finishes_without_duplicates()
    {
        var phone = new FakeDeviceClient { DisconnectAfterBytes = 25_000 }; // dies inside the 3rd file
        var items = MakeFiles(5, 10_000);
        var job = _journal.CreateJob(FakeDeviceClient.HardwareId, Target, false, 1, items);
        var engine = new TransferEngine(phone, _journal);

        var first = await engine.RunAsync(job, FakeDeviceClient.Serial, null, null, CancellationToken.None);
        Assert.Equal(JobStatus.Interrupted, first.Status);
        Assert.Contains(phone.Files.Keys, k => k.EndsWith(TransferEngine.PartialSuffix)); // half file left
        Assert.Single(_journal.GetUnfinishedJobs(FakeDeviceClient.HardwareId));

        phone.Connected = true; // plug back in
        var second = await engine.RunAsync(job, FakeDeviceClient.Serial, null, null, CancellationToken.None);

        Assert.Equal(JobStatus.Completed, second.Status);
        Assert.Equal(5, phone.Files.Count);
        Assert.DoesNotContain(phone.Files.Keys, k => k.EndsWith(TransferEngine.PartialSuffix));
        Assert.Empty(_journal.GetUnfinishedJobs(FakeDeviceClient.HardwareId));
        // the two finished files were not pushed again
        Assert.Equal(6, phone.Pushes.Count); // 2 ok + 1 broken + 3 on resume
    }

    [Fact]
    public async Task Resume_marks_files_that_already_arrived_as_done()
    {
        var phone = new FakeDeviceClient();
        var items = MakeFiles(3, 1_000);
        phone.Files[items[1].RemotePath] = 1_000; // arrived before the journal update was written
        var job = _journal.CreateJob(FakeDeviceClient.HardwareId, Target, false, 1, items);
        await new TransferEngine(phone, _journal).RunAsync(job, FakeDeviceClient.Serial, null, null, CancellationToken.None);
        Assert.Equal(2, phone.Pushes.Count);
    }

    [Fact]
    public async Task Replace_mode_clears_only_target_and_never_protected()
    {
        var inner = new FakeDeviceClient();
        inner.Files[Target + "/old/song.mp3"] = 5;
        inner.Files[Protected + "/fav.mp3"] = 7;
        var phone = new SafeDeviceClient(inner, () => [Protected]);
        var items = MakeFiles(2, 100);
        var job = _journal.CreateJob(FakeDeviceClient.HardwareId, Target, clearTarget: true, 1, items);
        var outcome = await new TransferEngine(phone, _journal).RunAsync(job, FakeDeviceClient.Serial, null, null, CancellationToken.None);

        Assert.Equal(JobStatus.Completed, outcome.Status);
        Assert.False(inner.Files.ContainsKey(Target + "/old/song.mp3"));
        Assert.Equal(7, inner.Files[Protected + "/fav.mp3"]);
        Assert.False(_journal.GetJob(job)!.ClearTargetPending);
    }

    [Fact]
    public async Task Safe_client_refuses_to_touch_protected_folder()
    {
        var inner = new FakeDeviceClient();
        var phone = new SafeDeviceClient(inner, () => [Protected]);
        await Assert.ThrowsAsync<ProtectedPathException>(() => phone.DeleteAsync("x", Protected));
        await Assert.ThrowsAsync<ProtectedPathException>(() => phone.DeleteAsync("x", "/storage/emulated/0/Music")); // contains protected
        await Assert.ThrowsAsync<ProtectedPathException>(() => phone.DeleteAsync("x", "/sdcard"));
        await Assert.ThrowsAsync<ProtectedPathException>(() => phone.PushFileAsync("x", "nope", "/sdcard/Music/Keep/a.mp3", null));
        await Assert.ThrowsAsync<ProtectedPathException>(() => phone.MoveAsync("x", "/sdcard/Music/KEEP/a.mp3", Target + "/a.mp3"));
    }
}
