using System.Diagnostics;
using System.Globalization;
using PhoneFiller.Core.Device;

namespace PhoneFiller.Core.Transfer;

/// <summary>
/// Chooses which connection (USB or WiFi) a transfer uses when the same phone is connected more than one way. It times
/// them against each other rather than assuming USB wins: a bad cable can be slower than WiFi.
/// Only connections whose hardware id is the job's phone are ever considered.
/// </summary>
internal sealed class ConnectionPicker(IDeviceClient device, string hardwareId, string serial, Action<string> log)
{
    /// <summary>Another connection must be this much faster to be worth switching to (measurements vary a little).</summary>
    private const double WorthSwitching = 1.25;

    /// <summary>How often to look for a new connection.</summary>
    public TimeSpan LookInterval { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>How often to time known connections again: WiFi speed changes, and a cable may have been swapped.</summary>
    public TimeSpan RetestInterval { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>A connection that can't finish the speed test in this time counts as having no speed.</summary>
    public TimeSpan TestTimeout { get; init; } = TimeSpan.FromSeconds(8);

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly HashSet<string> _tested = [];
    private readonly Dictionary<string, bool> _isOurPhone = [];
    private TimeSpan? _lastLook;
    private TimeSpan _lastTest;

    public string Serial { get; private set; } = serial;
    public string Name => NameOf(Serial);

    private static string NameOf(string serial) => AdbClient.IsWifiSerial(serial) ? "Wi-Fi" : "USB";

    /// <summary>Between files: switches to a faster connection if there is one. True if it switched.</summary>
    public async Task<bool> SwitchToFasterAsync(CancellationToken ct)
    {
        if (_lastLook is { } look && _clock.Elapsed - look < LookInterval) return false;
        _lastLook = _clock.Elapsed;

        var others = await OthersAsync(ct);
        _tested.RemoveWhere(s => s != Serial && !others.Contains(s)); // unplugged: time it again when it is back
        if (others.Count == 0) return false;
        var news = others.Any(s => !_tested.Contains(s));
        if (!news && _clock.Elapsed - _lastTest < RetestInterval) return false;

        // One at a time, so they don't slow each other down.
        var speeds = new List<(string Serial, double Speed)>();
        foreach (var s in others.Prepend(Serial))
        {
            speeds.Add((s, await MeasureAsync(s, ct)));
            _tested.Add(s);
        }
        _lastTest = _clock.Elapsed;

        var current = speeds[0].Speed;
        var best = speeds.MaxBy(s => s.Speed);
        var switching = best.Serial != Serial && best.Speed > current * WorthSwitching;
        if (news || switching)
            log("Connection speeds: " + string.Join(", ", speeds.Select(s => $"{NameOf(s.Serial)} {Describe(s.Speed)}")) +
                (switching ? $". Switching to {NameOf(best.Serial)}." : $". Using {Name}."));
        if (switching) Serial = best.Serial;
        return switching;
    }

    /// <summary>After the current connection was lost: moves to another one to the same phone. False if there is none.</summary>
    public async Task<bool> FailOverAsync(CancellationToken ct)
    {
        var others = await OthersAsync(ct);
        if (others.Count == 0) return false;
        var lost = Name;
        _tested.Remove(Serial);
        Serial = others[0];
        log($"The {lost} connection was lost. Carrying on over {Name}.");
        return true;
    }

    /// <summary>The other usable connections to this same phone.</summary>
    private async Task<List<string>> OthersAsync(CancellationToken ct)
    {
        IReadOnlyList<DeviceInfo> list;
        try { list = await Limited(device.ListDevicesAsync, TimeSpan.FromSeconds(5), ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { return []; }

        var ready = list.Where(d => d.IsReady && d.Serial != Serial).Select(d => d.Serial).ToList();
        foreach (var gone in _isOurPhone.Keys.Except(ready).ToList()) _isOurPhone.Remove(gone);
        foreach (var s in ready.Where(s => !_isOurPhone.ContainsKey(s)))
        {
            // Asked once per connection: one that doesn't answer mustn't hold up the transfer again and again.
            try { _isOurPhone[s] = await Limited(c => device.GetHardwareIdAsync(s, c), TimeSpan.FromSeconds(5), ct) == hardwareId; }
            catch (Exception) when (!ct.IsCancellationRequested) { _isOurPhone[s] = false; }
        }
        return ready.Where(s => _isOurPhone[s]).ToList();
    }

    private async Task<double> MeasureAsync(string s, CancellationToken ct)
    {
        try { return await Limited(c => device.MeasureSpeedAsync(s, c), TestTimeout, ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { return 0; }
    }

    private static async Task<T> Limited<T>(Func<CancellationToken, Task<T>> op, TimeSpan limit, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(limit);
        return await op(cts.Token).ConfigureAwait(false);
    }

    private static string Describe(double bytesPerSecond) => bytesPerSecond <= 0
        ? "too slow to measure"
        : (bytesPerSecond / (1 << 20)).ToString(bytesPerSecond < 10 << 20 ? "0.0" : "0", CultureInfo.CurrentCulture) + " MB/s";
}
