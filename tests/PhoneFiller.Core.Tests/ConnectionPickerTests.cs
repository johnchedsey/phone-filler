using PhoneFiller.Core.Device;
using PhoneFiller.Core.Library;
using PhoneFiller.Core.Selection;
using PhoneFiller.Core.Storage;
using PhoneFiller.Core.Transfer;

namespace PhoneFiller.Core.Tests;

/// <summary>One phone connected over USB (<see cref="FakeDeviceClient.Serial"/>) and WiFi: which one a transfer uses.</summary>
public sealed class ConnectionPickerTests : IDisposable
{
    private const string Target = "/storage/emulated/0/Music/Random";
    private const string Usb = FakeDeviceClient.Serial;
    private const string Wifi = "adb-FAKE123-abc._adb-tls-connect._tcp";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pf-tests-" + Guid.NewGuid().ToString("N"));
    private readonly TransferJournal _journal;
    private readonly List<string> _log = [];

    public ConnectionPickerTests()
    {
        Directory.CreateDirectory(_dir);
        _journal = new TransferJournal(new Database(Path.Combine(_dir, "t.db")));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch { /* temp */ }
    }

    private long Job(int count = 4)
    {
        var used = new HashSet<string>();
        var items = Enumerable.Range(0, count).Select(i =>
        {
            var p = Path.Combine(_dir, $"{i:000} - Song.mp3");
            File.WriteAllBytes(p, new byte[10_000]);
            var t = new Track { Path = p, Size = 10_000, Artist = "A", Album = "B", Title = "S" + i };
            return new PlannedItem(t, SelectionEngine.BuildRemotePath(Target, t, used));
        }).ToList();
        return _journal.CreateJob(FakeDeviceClient.HardwareId, Target, clearTarget: false, seed: 1, items);
    }

    private TransferEngine Engine(FakeDeviceClient phone, long testFrom = 0)
    {
        var e = new TransferEngine(phone, _journal) { SpeedTestFromBytes = testFrom, ConnectionLookInterval = TimeSpan.Zero };
        e.Log += _log.Add;
        return e;
    }

    private static FakeDeviceClient Phone(double usb, double wifi) => new()
    {
        Extra = { [Wifi] = FakeDeviceClient.HardwareId },
        Speeds = { [Usb] = usb, [Wifi] = wifi },
    };

    [Theory]
    [InlineData(Wifi, 100e6, 4e6, Usb)]   // started on WiFi with a good cable plugged in
    [InlineData(Usb, 0.3e6, 4e6, Wifi)]   // a bad cable: USB isn't assumed to be faster
    [InlineData(Usb, 100e6, 4e6, Usb)]
    [InlineData(Wifi, 4.4e6, 4e6, Wifi)]  // hardly faster: stay
    public async Task Uses_the_faster_connection_from_the_first_file(string start, double usb, double wifi, string expected)
    {
        var phone = Phone(usb, wifi);
        var engine = Engine(phone);
        var outcome = await engine.RunAsync(Job(), start, null, null, CancellationToken.None);
        Assert.Equal(JobStatus.Completed, outcome.Status);
        Assert.Equal(4, phone.PushSerials.Count);
        Assert.All(phone.PushSerials, s => Assert.Equal(expected, s));
        Assert.Equal(expected, engine.Serial);
        Assert.Equal(2, phone.SpeedTests.Count); // each timed once, not before every file
    }

    [Fact]
    public async Task Connection_whose_test_fails_is_not_used()
    {
        var phone = Phone(100e6, 4e6);
        phone.Speeds.Remove(Usb);
        await Engine(phone).RunAsync(Job(), Wifi, null, null, CancellationToken.None);
        Assert.All(phone.PushSerials, s => Assert.Equal(Wifi, s));
    }

    [Fact]
    public async Task Switches_when_a_cable_is_plugged_in_during_the_transfer()
    {
        var phone = Phone(100e6, 4e6);
        phone.Connected = false;
        phone.OnPush = n => { if (n == 2) phone.Connected = true; };
        var outcome = await Engine(phone).RunAsync(Job(), Wifi, null, null, CancellationToken.None);
        Assert.Equal(4, outcome.Done);
        Assert.Equal([Wifi, Wifi, Usb, Usb], phone.PushSerials);
    }

    [Fact]
    public async Task Never_switches_to_another_phone()
    {
        var phone = new FakeDeviceClient { Extra = { ["OTHER"] = "HW-OTHER" }, Speeds = { [Usb] = 1e6, ["OTHER"] = 900e6 } };
        await Engine(phone).RunAsync(Job(), Usb, null, null, CancellationToken.None);
        Assert.All(phone.PushSerials, s => Assert.Equal(Usb, s));
        Assert.Empty(phone.SpeedTests);
    }

    [Fact]
    public async Task Never_carries_on_over_another_phone_when_the_cable_is_pulled()
    {
        var phone = new FakeDeviceClient { Extra = { ["OTHER"] = "HW-OTHER" }, DisconnectAfterBytes = 15_000 };
        var outcome = await Engine(phone).RunAsync(Job(), Usb, null, null, CancellationToken.None);
        Assert.Equal(JobStatus.Interrupted, outcome.Status);
        Assert.All(phone.PushSerials, s => Assert.Equal(Usb, s));
    }

    [Theory]
    [InlineData(true)]  // pulled while a file is being sent
    [InlineData(false)] // pulled between two files
    public async Task Carries_on_over_wifi_when_the_cable_is_pulled(bool midFile)
    {
        var phone = Phone(100e6, 4e6);
        var engine = Engine(phone);
        if (midFile) phone.DisconnectAfterBytes = 15_000;
        else phone.OnMove = n => { if (n == 1) phone.Connected = false; };
        var outcome = await engine.RunAsync(Job(), Usb, null, null, CancellationToken.None);
        Assert.Equal(JobStatus.Completed, outcome.Status);
        Assert.Equal((4, 0), (outcome.Done, outcome.Failed));
        Assert.Equal(Usb, phone.PushSerials[0]);
        Assert.Equal(Wifi, phone.PushSerials[^1]);
        Assert.Equal(4, phone.Files.Count);
        Assert.All(phone.Files, f => Assert.Equal(10_000, f.Value));
        Assert.Contains(_log, l => l.Contains("Carrying on over Wi-Fi"));
    }

    [Fact]
    public async Task Small_jobs_and_single_connections_are_not_tested()
    {
        var phone = Phone(100e6, 4e6);
        await Engine(phone, testFrom: 1_000_000).RunAsync(Job(), Wifi, null, null, CancellationToken.None);
        var single = new FakeDeviceClient();
        await Engine(single).RunAsync(Job(), Usb, null, null, CancellationToken.None);
        Assert.Empty(phone.SpeedTests);
        Assert.Empty(single.SpeedTests);
    }

    [Fact]
    public async Task Progress_names_the_connection()
    {
        var seen = new List<string?>();
        await Engine(Phone(100e6, 4e6)).RunAsync(Job(), Wifi, new Sync(p => seen.Add(p.Connection)), null, CancellationToken.None);
        Assert.Equal("USB", seen[^1]);
    }

    private sealed class Sync(Action<TransferProgress> a) : IProgress<TransferProgress>
    {
        public void Report(TransferProgress value) => a(value);
    }
}
