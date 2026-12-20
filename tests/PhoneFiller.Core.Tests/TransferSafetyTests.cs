using PhoneFiller.Core.Device;
using PhoneFiller.Core.Library;
using PhoneFiller.Core.Selection;
using PhoneFiller.Core.Storage;
using PhoneFiller.Core.Transfer;

namespace PhoneFiller.Core.Tests;

/// <summary>The engine refuses the wrong phone and concurrent runs, survives stalls, and never trusts a failed listing.</summary>
public sealed class TransferSafetyTests : IDisposable
{
    private const string Music = "/storage/emulated/0/Music";
    private const string Bang = Music + "/!Music";
    private const string Target = Music + "/Random";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pf-xfer-" + Guid.NewGuid().ToString("N"));
    private readonly TransferJournal _journal;
    private readonly Database _db;

    public TransferSafetyTests()
    {
        Directory.CreateDirectory(_dir);
        _db = new Database(Path.Combine(_dir, "t.db"));
        _journal = new TransferJournal(_db);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch { /* temp */ }
    }

    private string LeaseDir => Path.Combine(_dir, "locks");

    private List<PlannedItem> MakeFiles(int count, int size, string target = Target)
    {
        var used = new HashSet<string>();
        var items = new List<PlannedItem>();
        for (int i = 0; i < count; i++)
        {
            var p = Path.Combine(_dir, $"{i:000} - Song.mp3");
            File.WriteAllBytes(p, new byte[size]);
            var t = new Track { Path = p, Size = size, Artist = "A", Album = "B", Title = "S" + i };
            items.Add(new PlannedItem(t, SelectionEngine.BuildRemotePath(target, t, used)));
        }
        return items;
    }

    private static Task<TransferOutcome> Run(TransferEngine engine, long job) =>
        engine.RunAsync(job, FakeDeviceClient.Serial, null, null, CancellationToken.None);

    // ------------------------------------------------------------------ the job's own phone (finding 3)

    [Fact]
    public async Task A_job_for_another_phone_is_refused_and_left_as_it_was()
    {
        var phone = new FakeDeviceClient();
        var job = _journal.CreateJob("HW-SOMEONE-ELSE", Target, clearTarget: true, 1, MakeFiles(2, 100));
        var outcome = await Run(new TransferEngine(phone, _journal), job);

        Assert.True(outcome.Refused);
        Assert.Empty(phone.Pushes);
        Assert.Empty(phone.Deletes); // Replace's clear never ran
        var after = _journal.GetJob(job)!;
        Assert.Equal(JobStatus.Pending, after.Status);
        Assert.True(after.ClearTargetPending);
    }

    // ------------------------------------------------------------------ one writer per phone (finding 4)

    [Fact]
    public async Task A_second_transfer_to_the_same_phone_is_refused_while_the_first_runs()
    {
        var phone = new FakeDeviceClient();
        var job = _journal.CreateJob(FakeDeviceClient.HardwareId, Target, false, 1, MakeFiles(2, 100));
        var engine = new TransferEngine(phone, _journal, leaseDir: LeaseDir);

        using (var other = DeviceLease.TryAcquire(LeaseDir, FakeDeviceClient.HardwareId)) // e.g. a quick-send in another process
        {
            Assert.NotNull(other);
            Assert.True(engine.IsPhoneBusy(FakeDeviceClient.HardwareId));
            var refused = await Run(engine, job);
            Assert.True(refused.Refused);
            Assert.Empty(phone.Pushes);
            Assert.Equal(JobStatus.Pending, _journal.GetJob(job)!.Status);
        }

        Assert.False(engine.IsPhoneBusy(FakeDeviceClient.HardwareId));
        var outcome = await Run(engine, job);
        Assert.Equal(JobStatus.Completed, outcome.Status);
        Assert.False(engine.IsPhoneBusy(FakeDeviceClient.HardwareId)); // released after the run
    }

    [Fact]
    public void Leases_are_per_phone()
    {
        using var a = DeviceLease.TryAcquire(LeaseDir, "PHONE-A");
        using var b = DeviceLease.TryAcquire(LeaseDir, "PHONE-B");
        Assert.NotNull(a);
        Assert.NotNull(b);
        Assert.Null(DeviceLease.TryAcquire(LeaseDir, "PHONE-A"));
        Assert.True(DeviceLease.IsHeld(LeaseDir, "PHONE-A"));
        Assert.False(DeviceLease.IsHeld(LeaseDir, "PHONE-C"));
    }

    // ------------------------------------------------------------------ stalls (finding 5)

    [Fact]
    public async Task A_stalled_push_is_abandoned_and_retried()
    {
        var phone = new FakeDeviceClient { StallAfterBytes = 1_500 }; // the 2nd file hangs once, mid-way
        var items = MakeFiles(3, 1_000);
        var job = _journal.CreateJob(FakeDeviceClient.HardwareId, Target, false, 1, items);
        var engine = new TransferEngine(phone, _journal) { StallTimeout = TimeSpan.FromMilliseconds(300) };
        var log = new List<string>();
        engine.Log += log.Add;

        var run = Run(engine, job);
        var finished = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(20)));
        Assert.Same(run, finished); // it did not hang

        var outcome = await run;
        Assert.Equal(JobStatus.Completed, outcome.Status);
        Assert.Equal(0, outcome.Failed);
        Assert.All(items, i => Assert.Equal(1_000, phone.Files[i.RemotePath]));
        Assert.Contains(log, l => l.Contains("No progress"));
    }

    // ------------------------------------------------------------------ listings (finding 6)

    [Fact]
    public async Task Replace_with_a_failed_listing_neither_deletes_nor_counts_the_target_as_cleared()
    {
        var phone = new FakeDeviceClient { ListingsFail = true };
        phone.Files[Music + "/Old/old.mp3"] = 5;
        phone.Files[Bang + "/keep.mp3"] = 7;
        var prot = new List<string> { Bang };
        var job = _journal.CreateJob(FakeDeviceClient.HardwareId, Music, clearTarget: true, 1, MakeFiles(1, 10, Music));
        var outcome = await Run(new TransferEngine(new SafeDeviceClient(phone, () => prot), _journal, () => prot), job);

        Assert.Equal(JobStatus.Interrupted, outcome.Status);
        Assert.True(_journal.GetJob(job)!.ClearTargetPending); // the next try clears again
        Assert.Empty(phone.Pushes);                            // nothing added on top of the old content
        Assert.Equal(5, phone.Files[Music + "/Old/old.mp3"]);
        Assert.Equal(7, phone.Files[Bang + "/keep.mp3"]);
    }

    [Fact]
    public async Task A_failed_listing_is_an_error_not_an_empty_index()
    {
        var phone = new FakeDeviceClient { ListingsFail = true };
        await Assert.ThrowsAsync<DeviceException>(() => DeviceIndex.LoadAsync(phone, FakeDeviceClient.Serial, Music, [Bang]));
    }

    // ------------------------------------------------------------------ never overwrite, clean up (findings 1, 9)

    [Fact]
    public async Task A_different_file_with_the_planned_name_is_left_alone()
    {
        var phone = new FakeDeviceClient();
        var items = MakeFiles(2, 100);
        phone.Files[items[0].RemotePath] = 55; // someone else's file, different size
        var job = _journal.CreateJob(FakeDeviceClient.HardwareId, Target, false, 1, items);
        var outcome = await Run(new TransferEngine(phone, _journal), job);

        Assert.Equal(JobStatus.Completed, outcome.Status);
        Assert.Equal(1, outcome.Failed);
        Assert.Equal(55, phone.Files[items[0].RemotePath]);        // not overwritten
        Assert.Equal(100, phone.Files[items[1].RemotePath]);
        Assert.DoesNotContain(phone.Files.Keys, k => k.EndsWith(TransferEngine.PartialSuffix)); // its .partial was removed
        Assert.Single(phone.Pushes, p => p.StartsWith(items[0].RemotePath)); // no pointless retries
    }

    [Fact]
    public async Task An_item_that_fails_for_good_leaves_no_partial_file()
    {
        var phone = new FakeDeviceClient();
        var items = MakeFiles(1, 100);
        var prot = new List<string> { Target + "/A" }; // the planned folder became protected after planning
        var job = _journal.CreateJob(FakeDeviceClient.HardwareId, Target, false, 1, items);
        var outcome = await Run(new TransferEngine(new SafeDeviceClient(phone, () => prot), _journal, () => prot), job);

        Assert.Equal(1, outcome.Failed);
        Assert.Empty(phone.Files);
    }

    [Fact]
    public async Task An_interrupted_run_reports_what_it_did()
    {
        var phone = new FakeDeviceClient { DisconnectAfterBytes = 2_500 }; // dies in the 3rd file
        var job = _journal.CreateJob(FakeDeviceClient.HardwareId, Target, false, 1, MakeFiles(4, 1_000));
        var outcome = await Run(new TransferEngine(phone, _journal), job);

        Assert.Equal(JobStatus.Interrupted, outcome.Status);
        Assert.Equal(2, outcome.Done);
    }

    // ------------------------------------------------------------------ schema version (finding 13)

    [Fact]
    public void Database_records_its_schema_version()
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        Assert.Equal(Database.SchemaVersion, Convert.ToInt32(cmd.ExecuteScalar()));
        _ = new Database(Path.Combine(_dir, "t.db")); // reopening an up-to-date database is a no-op
    }
}
