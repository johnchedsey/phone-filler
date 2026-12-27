using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhoneFiller.Core;
using PhoneFiller.Core.Device;
using PhoneFiller.Core.Library;
using PhoneFiller.Core.Settings;
using PhoneFiller.Core.Storage;
using PhoneFiller.Core.Transfer;

namespace PhoneFiller.App.QuickSend;

/// <summary>Drives the small "Send to phone" window opened from the Explorer context menu.</summary>
public partial class QuickSendViewModel : ObservableObject
{
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan CloseAfterSuccess = TimeSpan.FromSeconds(5);

    private readonly List<string> _pending = [];
    private readonly object _lock = new();
    private DateTime _lastReceived = DateTime.UtcNow;
    private CancellationTokenSource _cts = new();
    private readonly string _logFile = Path.Combine(AppPaths.DataDir, "quicksend.log");

    [ObservableProperty] private string _title = "Send to phone";
    [ObservableProperty] private string _status = "Getting the selected files…";
    [ObservableProperty] private string _detail = "";
    [ObservableProperty] private double _percent;
    [ObservableProperty] private bool _isIndeterminate = true;
    [ObservableProperty] private bool _isWorking = true;
    [ObservableProperty] private bool _isError;
    [ObservableProperty] private bool _showOpenApp;

    public event Action? RequestClose;

    public QuickSendViewModel(IEnumerable<string> initialPaths, QuickSendIpc? ipc)
    {
        Add(initialPaths);
        if (ipc != null) ipc.PathReceived += p => Add([p]);
    }

    private void Add(IEnumerable<string> paths)
    {
        lock (_lock)
        {
            foreach (var p in paths) { _pending.Add(p); Log("received " + p); }
            _lastReceived = DateTime.UtcNow;
        }
    }

    private List<string> TakePending()
    {
        lock (_lock)
        {
            var list = _pending.ToList();
            _pending.Clear();
            return list;
        }
    }

    private void Log(string msg)
    {
        try { File.AppendAllText(_logFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{Environment.ProcessId}] {msg}{Environment.NewLine}"); }
        catch (IOException) { /* diagnostics only */ }
    }

    /// <summary>
    /// Sends batches for as long as the window is open. While it is, this process collects every new right-click send
    /// (see <see cref="QuickSendIpc"/>), so it must keep taking them after an error or a finished send too.
    /// </summary>
    public async Task RunAsync()
    {
        for (var round = 1; ; round++)
        {
            bool ok;
            try
            {
                // Explorer starts the other processes over a few hundred ms; wait until they've all reported in.
                while (DateTime.UtcNow - _lastReceived < QuietPeriod)
                    await Task.Delay(100, _cts.Token);
                ok = await SendBatchAsync(TakePending(), round);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                RequestClose?.Invoke();
                return;
            }
            catch (Exception ex)
            {
                ok = Fail("Something went wrong: " + ex.Message);
            }
            IsWorking = false;

            // Close by itself after a success; an error stays up until it is closed or something new is sent.
            var shownAt = DateTime.UtcNow;
            while (!HasPending)
            {
                if (ok && DateTime.UtcNow - shownAt >= CloseAfterSuccess)
                {
                    RequestClose?.Invoke();
                    return;
                }
                await Task.Delay(100);
            }
            StartOver();
        }
    }

    private bool HasPending { get { lock (_lock) return _pending.Count > 0; } }

    /// <summary>Clears the last result before the next batch.</summary>
    private void StartOver()
    {
        if (_cts.IsCancellationRequested) _cts = new CancellationTokenSource();
        IsError = false;
        ShowOpenApp = false;
        IsWorking = true;
        IsIndeterminate = true;
        Percent = 0;
        Detail = "";
        Status = "Getting the selected files…";
    }

    private async Task<bool> SendBatchAsync(List<string> paths, int round)
    {
        var loaded = SettingsStore.LoadDetailed();
        if (loaded.Status == SettingsLoadStatus.Unreadable)
            return Fail($"Phone Filler can't read its settings ({loaded.Problem}). Open Phone Filler to fix this.", openApp: true);
        var settings = loaded.Settings;
        var folders = paths.Count(Directory.Exists);
        IsIndeterminate = true;
        Status = "Finding music files…";
        var files = await Task.Run(() => Core.Selection.QuickSend.ExpandPaths(paths, settings.Extensions));
        Log($"round {round}: {paths.Count} selected → {files.Count} audio files");
        if (files.Count == 0) return Fail(folders > 0 ? "There's no music in the selected folder." : "None of the selected files are music.");

        Title = folders > 0
            ? (folders == 1 ? $"Send album to phone: {Path.GetFileName(paths.First(Directory.Exists).TrimEnd('\\'))}" : $"Send {folders} albums to phone")
            : files.Count == 1 ? $"Send song to phone: {Path.GetFileNameWithoutExtension(files[0])}" : $"Send {files.Count:N0} songs to phone";

        // --- phone
        Status = "Looking for your phone…";
        var adbPath = AdbLocator.Find(settings.AdbPath);
        if (adbPath == null) return Fail("Phone Filler needs a small tool from Google to connect. Open Phone Filler and download it in Settings.", openApp: true);
        var cli = new AdbCli(adbPath);
        await cli.EnsureServerAsync(_cts.Token);
        var adb = new AdbClient();
        var ready = (await adb.ListDevicesAsync(_cts.Token)).Where(d => d.IsReady).ToList();
        if (ready.Count == 0 && settings.PairedPhones.Count > 0)
        {
            // A phone used over WiFi before may just need reconnecting (its port changes when Wireless debugging restarts).
            Status = "Looking for your phone on Wi-Fi…";
            var r = await new WifiSetup(cli).ReconnectAsync(settings.PairedPhones, _cts.Token);
            Log("wifi reconnect: " + (r?.Message ?? "no paired phone found"));
            for (var i = 0; i < 5 && r is { Ok: true } && ready.Count == 0; i++)
            {
                await Task.Delay(600, _cts.Token); // freshly connected phones are "authorizing" for a moment
                ready = (await adb.ListDevicesAsync(_cts.Token)).Where(d => d.IsReady).ToList();
            }
        }
        if (ready.Count == 0)
            return Fail("No phone connected. Plug it in with USB debugging on, or turn on Wireless debugging if you've set up Wi-Fi. Then try again.", openApp: true);

        DeviceInfo? device = null;
        string? hwId = null;
        DeviceSettings? ds = null;
        foreach (var d in ready)
        {
            var id = await adb.GetHardwareIdAsync(d.Serial, _cts.Token);
            if (settings.Devices.TryGetValue(id, out var s) && !string.IsNullOrWhiteSpace(s.TargetFolder))
            {
                (device, hwId, ds) = (d, id, s);
                break;
            }
        }
        if (device == null || ds == null || hwId == null)
            return Fail($"You haven't chosen a destination folder on {ready[0].Model}. Open Phone Filler and choose one on the Phone page.", openApp: true);
        if (AppSettings.ValidateFolders(ds.TargetFolder, ds.ProtectedFolders) is { } err) return Fail(err, openApp: true);

        if (DeviceLease.IsHeld(AppPaths.LocksDir, hwId))
            return Fail("Phone Filler is already sending music to this phone. Try again when that's finished.", openApp: true);
        var protectedFolders = ds.ProtectedFolders.ToList();
        var phone = new SafeDeviceClient(adb, () => protectedFolders);
        var target = ds.TargetFolder!;

        // --- what's already there
        Status = $"Checking what's already on {device.Model}…";
        var (prot, existing) = await DeviceIndex.LoadAsync(phone, device.Serial, target, protectedFolders, _cts.Token);

        Status = "Reading tags…";
        var tracks = await Task.Run(() => files.Select(f => TagReader.Read(new FileInfo(f), out _)).ToList());
        var plan = Core.Selection.QuickSend.Plan(tracks, target, prot, existing);
        foreach (var s in plan.Skipped) Log($"skip {s.Path}: {s.Reason}");
        var skippedNote = plan.Skipped.Count > 0 ? $"Skipped {plan.Skipped.Count:N0} already on the phone." : "";

        if (plan.Items.Count == 0)
        {
            Done(files.Count == 1 ? "That song is already on the phone." : $"All {files.Count:N0} songs are already on the phone.", "");
            return true;
        }

        var free = await phone.GetFreeSpaceAsync(device.Serial, RemotePath.VolumeOf(target), _cts.Token);
        var reserve = (long)(settings.ReserveGb * (1L << 30));
        if (plan.TotalBytes > free - reserve)
            return Fail($"There isn't enough space on the phone. You need {Fmt.Bytes(plan.TotalBytes)}, but only {Fmt.Bytes(Math.Max(0, free - reserve))} is available " +
                        $"after keeping {settings.ReserveGb:0.#} GB free.");

        // --- transfer (journaled, so an interruption can be resumed from the main app)
        var journal = new TransferJournal(new Database(AppPaths.DatabaseFile));
        var jobId = journal.CreateJob(hwId, target, clearTarget: false, seed: 0, plan.Items);
        var engine = new TransferEngine(phone, journal, () => protectedFolders, AppPaths.LocksDir);
        engine.Log += m => Log(m);
        IsIndeterminate = false;
        Status = $"Sending {Wording.Count(plan.Items.Count, "song")} ({Fmt.Bytes(plan.TotalBytes)}) to {device.Model}…";
        var progress = new Progress<TransferProgress>(p =>
        {
            Percent = p.BytesTotal > 0 ? 100.0 * p.BytesDone / p.BytesTotal : 0;
            Detail = $"{p.FilesDone:N0} of {p.FilesTotal:N0}   {p.CurrentFile}" + (p.BytesPerSecond > 0 ? $"   ·   {Fmt.Bytes((long)p.BytesPerSecond)}/s over {p.Connection}" : "");
        });
        var ct = _cts.Token;
        var outcome = await Task.Run(() => engine.RunAsync(jobId, device.Serial, progress, null, ct)); // off the UI thread
        Log($"outcome: {outcome.Status} {outcome.Message}");
        if (outcome.Refused)
        {
            journal.DeleteJob(jobId); // never started: nothing to resume
            return Fail(outcome.Message ?? "The transfer didn't start.", openApp: true);
        }

        if (outcome.Status != JobStatus.Completed)
            return Fail((outcome.Message ?? "Transfer stopped.") + " Open Phone Filler to resume it.", openApp: true);

        if (settings.MediaScanAfterTransfer)
        {
            try { await engine.RequestMediaScanAsync(engine.Serial ?? device.Serial, target); } catch (Exception ex) { Log("media scan: " + ex.Message); }
        }
        Done(outcome.Failed > 0 ? $"Sent {Wording.Count(outcome.Done, "song")}, but {outcome.Failed:N0} failed." : $"Sent {Wording.Count(outcome.Done, "song")} to {device.Model}.", skippedNote);
        return true;
    }

    private void Done(string status, string detail)
    {
        IsIndeterminate = false;
        Percent = 100;
        Status = status;
        Detail = detail;
    }

    private bool Fail(string message, bool openApp = false)
    {
        Log("error: " + message);
        IsIndeterminate = false;
        IsWorking = false;
        IsError = true;
        ShowOpenApp = openApp;
        Status = message;
        Detail = "";
        return false;
    }

    [RelayCommand]
    private void Cancel()
    {
        if (IsWorking)
        {
            TakePending(); // Cancel covers what is still queued as well
            _cts.Cancel();
        }
        else RequestClose?.Invoke();
    }

    [RelayCommand]
    private void OpenApp()
    {
        // Bring the running Phone Filler (usually in the tray) forward; start it if it isn't running.
        if (!SingleInstance.SignalExisting() && Environment.ProcessPath is { } exe)
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false });
        RequestClose?.Invoke();
    }
}
