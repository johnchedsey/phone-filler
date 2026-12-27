using System.Collections.ObjectModel;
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

namespace PhoneFiller.App.ViewModels;

public partial class QuotaItem : ObservableObject
{
    public const int MaxCount = 9999;

    [ObservableProperty] private string _artist = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CountLabel))] private int _count = 5;

    partial void OnCountChanged(int value) => Count = Math.Clamp(value, 1, MaxCount);

    /// <summary>What follows the number: "[5] songs from Queen".</summary>
    public string CountLabel => Count == 1 ? "song from" : "songs from";

    [RelayCommand] private void More() => Count++;
    [RelayCommand] private void Fewer() => Count--;
}

/// <summary>App shell: owns services, shared state (library, genres, quotas, phone) and the child pages.</summary>
public partial class MainViewModel : ObservableObject
{
    public AppSettings Settings { get; }
    public LibraryDb LibraryDb { get; }
    public TransferJournal Journal { get; }
    public IDeviceClient Device { get; }
    public AdbCli? Cli { get; private set; }

    public LibraryViewModel Library { get; }
    public TransferViewModel Transfer { get; }
    public DeviceViewModel DevicePage { get; }
    public SettingsViewModel SettingsPage { get; }

    public List<Track> Tracks { get; private set; } = [];
    public ObservableCollection<QuotaItem> Quotas { get; } = [];

    public ObservableCollection<DeviceInfo> Devices { get; } = [];
    [ObservableProperty] private DeviceInfo? _selectedDevice;
    [ObservableProperty] private string? _hardwareId;
    [ObservableProperty] private string _deviceStatus = "Starting…";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(FreeText))] private bool _deviceReady;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(FreeText))] private long _freeBytes;

    public string FreeText => DeviceReady ? $"{Fmt.Bytes(FreeBytes)} free on phone" : "no phone connected";
    [ObservableProperty] private string? _targetFolder;
    /// <summary>Protected folders of the current phone. Replaced, never mutated, so the device guard can read it from any thread.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasProtectedFolders))]
    private IReadOnlyList<string> _protectedFolders = [];
    public bool HasProtectedFolders => ProtectedFolders.Count > 0;
    /// <summary>Files and folders inside the protected folders that the Phone page may change. Replace and transfers ignore this list.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasUnlockedFolders))]
    private IReadOnlyList<string> _unlockedFolders = [];
    public bool HasUnlockedFolders => UnlockedFolders.Count > 0;
    [ObservableProperty] private int _selectedTab;

    [ObservableProperty] private TransferJob? _resumeJob;
    [ObservableProperty] private string _resumeText = "";

    private readonly DispatcherTimer _pollTimer;
    private bool _polling;

    private readonly AdbClient _adb = new();

    /// <param name="settings">Loaded by the App, which deals with a damaged settings file before anything can save over it.</param>
    public MainViewModel(AppSettings settings)
    {
        Settings = settings;
        var db = new Database(AppPaths.DatabaseFile);
        LibraryDb = new LibraryDb(db);
        Journal = new TransferJournal(db);
        Device = new SafeDeviceClient(_adb, () => ProtectedFolders);

        foreach (var q in Settings.Current.Quotas) Quotas.Add(new QuotaItem { Artist = q.Artist, Count = q.Count });

        Library = new LibraryViewModel(this);
        Transfer = new TransferViewModel(this);
        DevicePage = new DeviceViewModel(this);
        SettingsPage = new SettingsViewModel(this);

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _pollTimer.Tick += async (_, _) => await PollDevicesAsync();

        LibraryService = new LibraryService(LibraryDb);
        var ui = Application.Current.Dispatcher;
        LibraryService.LibraryChanged += r => ui.BeginInvoke(() => _ = OnLibraryChangedAsync(r));
        LibraryService.FullScanProgress += p => ui.BeginInvoke(() => Library.OnFullScanProgress(p));
        LibraryService.StatusChanged += () => ui.BeginInvoke(() => Library.WatchStatus = LibraryService.Status);
    }

    /// <summary>Keeps the library index current (watcher + catch-up + periodic scans).</summary>
    public LibraryService LibraryService { get; }

    private bool _windowVisible;
    private bool _libraryDirty = true;
    private bool _adbStarted;

    /// <summary>Starts background work. With <paramref name="visible"/> false (tray-only start) the library and adb stay unloaded until the window is first shown.</summary>
    public async Task InitializeAsync(bool visible)
    {
        _ = LibraryService.StartAsync(Settings.LibraryRoots, Settings.Extensions, Settings.WatchLibrary);
        await SetWindowVisibleAsync(visible);
        if (visible && Tracks.Count == 0 && Settings.LibraryRoots.Count == 0) SelectedTab = 3; // first run: pick library folders
    }

    /// <summary>Called by the App when the main window is shown or hidden to the tray.</summary>
    public async Task SetWindowVisibleAsync(bool visible)
    {
        _windowVisible = visible;
        if (!visible)
        {
            _pollTimer.Stop();
            return;
        }
        if (_libraryDirty)
        {
            _libraryDirty = false;
            await ReloadLibraryAsync();
        }
        if (!_adbStarted)
        {
            _adbStarted = true;
            await StartAdbAsync();
        }
        _pollTimer.Start();
    }

    private async Task OnLibraryChangedAsync(ScanResult r)
    {
        Library.OnAutoUpdate(r);
        if (_windowVisible) await ReloadLibraryAsync();
        else _libraryDirty = true; // reload when the window is next shown
    }

    /// <summary>Re-apply library folders / file types / watch setting after Settings changes.</summary>
    public void ApplyLibrarySettings() =>
        LibraryService.Configure(Settings.LibraryRoots, Settings.Extensions, Settings.WatchLibrary);

    // ------------------------------------------------------------------ library + genres

    public async Task ReloadLibraryAsync()
    {
        Tracks = await Task.Run(LibraryDb.LoadAll);
        RebuildGenres();
        Library.OnLibraryLoaded();
        Transfer.OnLibraryLoaded();
    }

    private void RebuildGenres()
    {
        var counts = new Dictionary<string, (string Name, int Count)>();
        foreach (var t in Tracks)
        {
            var names = GenreUtil.Split(t.Genre).ToList();
            if (names.Count == 0) names.Add(GenreUtil.NoGenreKey);
            foreach (var n in names)
            {
                var k = GenreUtil.Key(n);
                counts[k] = counts.TryGetValue(k, out var c) ? (c.Name, c.Count + 1) : (n, 1);
            }
        }
        var genres = counts.OrderByDescending(kv => kv.Value.Count).ThenBy(kv => kv.Key)
            .Select(kv => (kv.Key, kv.Value.Name, kv.Value.Count)).ToList();
        Library.Genres.Rebuild(genres);
        Transfer.Genres.Rebuild(genres);
    }

    /// <summary>An artist was added at the end of the list (not raised when a profile or Undo fills it).</summary>
    public event Action? QuotaAdded;

    /// <summary>Adds an artist to the Transfer page's list; false if it is already there.</summary>
    public bool AddQuota(string artist, int count = 5)
    {
        var existing = Quotas.FirstOrDefault(q => q.Artist.Equals(artist, StringComparison.OrdinalIgnoreCase));
        if (existing != null) return false;
        Quotas.Add(new QuotaItem { Artist = artist, Count = count });
        SaveQuotas();
        QuotaAdded?.Invoke();
        return true;
    }

    public void SaveQuotas()
    {
        Settings.Current.Quotas = Quotas.Where(q => !string.IsNullOrWhiteSpace(q.Artist))
            .Select(q => new Core.Selection.ArtistQuota(q.Artist.Trim(), q.Count)).ToList();
        SaveSettings();
    }

    public void SaveSettings()
    {
        try { SettingsStore.Save(Settings); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Write("Saving settings failed (the next save retries): " + ex.Message);
        }
    }

    /// <summary>The saved protected folders of a phone, by hardware id (not "whichever phone is selected").</summary>
    public IReadOnlyList<string> ProtectedFor(string hardwareId) =>
        Settings.Devices.TryGetValue(hardwareId, out var ds) ? ds.ProtectedFolders : [];

    /// <summary>
    /// A phone client guarded by one phone's own protected folders. Transfers use this for their job's phone, so the
    /// guard follows the phone being written to even if the selection in the UI changes meanwhile.
    /// </summary>
    public IDeviceClient DeviceFor(string hardwareId) => new SafeDeviceClient(_adb, () => ProtectedFor(hardwareId));

    public IReadOnlyList<string> UnlockedFor(string hardwareId) =>
        Settings.Devices.TryGetValue(hardwareId, out var ds) ? ds.UnlockedFolders : [];

    /// <summary>
    /// The client for what the user changes by hand on the Phone page: it also allows what was unlocked there. Never
    /// give it to a <see cref="TransferEngine"/>, which must leave that alone.
    /// </summary>
    public SafeDeviceClient ManualDeviceFor(string hardwareId) =>
        new(_adb, () => ProtectedFor(hardwareId), () => UnlockedFor(hardwareId));

    // ------------------------------------------------------------------ adb + phone

    public async Task StartAdbAsync()
    {
        var path = AdbLocator.Find(Settings.AdbPath);
        if (path == null)
        {
            Cli = null;
            DeviceStatus = "Phone Filler needs a small tool from Google to connect. Download it in Settings.";
            return;
        }
        Cli = new AdbCli(path);
        try
        {
            await Cli.EnsureServerAsync();
            DeviceStatus = "No phone connected";
        }
        catch (Exception ex)
        {
            DeviceStatus = "Couldn't start the phone connection tool (adb): " + ex.Message;
        }
        await PollDevicesAsync();
    }

    private async Task<IReadOnlyList<DeviceInfo>> ListDevicesAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10)); // a hung adb server must not stop polling for good
        return await Device.ListDevicesAsync(cts.Token);
    }

    [RelayCommand]
    public async Task PollDevicesAsync()
    {
        if (_polling || Cli == null) return;
        _polling = true;
        try
        {
            IReadOnlyList<DeviceInfo> list;
            try { list = await ListDevicesAsync(); }
            catch (Exception ex) when (ex is DeviceException or OperationCanceledException)
            {
                // The adb server stopped, was restarted or hangs. Start it and look again before calling the phone gone.
                try
                {
                    await Cli.EnsureServerAsync();
                    list = await ListDevicesAsync();
                }
                catch { list = []; /* the next poll tries again */ }
            }

            var selectedSerial = SelectedDevice?.Serial;
            if (!list.SequenceEqual(Devices))
            {
                Devices.Clear();
                foreach (var d in list) Devices.Add(d);
            }
            var next = Devices.FirstOrDefault(d => d.Serial == selectedSerial)
                       ?? Devices.FirstOrDefault(d => d.IsReady) ?? Devices.FirstOrDefault();
            if (!Equals(next, SelectedDevice)) SelectedDevice = next;
            else if (SelectedDevice == null) UpdateDeviceStatus();
            if (!Devices.Any(d => d.IsReady)) _ = TryReconnectWifiAsync();
            // A quick-send from Explorer may have started or finished a job for this phone meanwhile.
            if (DeviceReady && !Transfer.IsRunning) CheckForUnfinishedJobs();
            DevicePage.ManageStateChanged();
        }
        finally
        {
            _polling = false;
        }
    }

    // ------------------------------------------------------------------ WiFi auto-reconnect

    /// <summary>Set by a manual WiFi disconnect, so the phone isn't reconnected straight away; cleared when a phone connects.</summary>
    public bool AutoReconnectPaused { get; set; }

    private DateTime _lastReconnectTry = DateTime.MinValue;
    private bool _reconnecting;

    /// <summary>
    /// With no phone connected, looks for phones used over WiFi before (at their advertised port, or last address) and
    /// connects. Runs at most every 20 s, only while the window is open (device polling is paused in the tray).
    /// </summary>
    private async Task TryReconnectWifiAsync()
    {
        if (_reconnecting || AutoReconnectPaused || Cli is not { } cli || Settings.PairedPhones.Count == 0) return;
        if (DateTime.UtcNow - _lastReconnectTry < TimeSpan.FromSeconds(20)) return;
        _reconnecting = true;
        _lastReconnectTry = DateTime.UtcNow;
        try
        {
            if (await new WifiSetup(cli).ReconnectAsync(Settings.PairedPhones, CancellationToken.None) is { Ok: true })
                await PollDevicesAsync();
        }
        catch (Exception) { /* not reachable right now; try again later */ }
        finally { _reconnecting = false; }
    }

    partial void OnSelectedDeviceChanged(DeviceInfo? value) => _ = OnDeviceSelectedAsync(value);

    /// <summary>Bumped on every selection change, so a slow lookup for an earlier phone can't apply its folders to this one.</summary>
    private int _deviceGeneration;

    private async Task OnDeviceSelectedAsync(DeviceInfo? d)
    {
        var generation = ++_deviceGeneration;
        bool Stale() => generation != _deviceGeneration;
        DeviceReady = false;
        HardwareId = null;
        // Forget the previous phone's folders straight away: nothing may use them while no phone (or another) is selected.
        TargetFolder = null;
        ProtectedFolders = [];
        UnlockedFolders = [];
        if (d is { IsReady: true })
        {
            try
            {
                var hardwareId = await Device.GetHardwareIdAsync(d.Serial);
                if (Stale()) return;
                var ds = Settings.ForDevice(hardwareId);
                HardwareId = hardwareId;
                ProtectedFolders = ds.ProtectedFolders.ToList();
                UnlockedFolders = ds.UnlockedFolders.ToList();
                TargetFolder = ds.TargetFolder;
                DeviceReady = true;
                AutoReconnectPaused = false;
                if (d.IsWifi)
                {
                    // Remember it so it can be reconnected later (adb names auto-connected phones by service, not ip:port).
                    var address = d.Serial.Contains(':') && !d.Serial.Contains("._adb") ? d.Serial : null;
                    Settings.RememberPairedPhone(HardwareId, d.Model, address);
                    if (address != null) Settings.LastWifiAddress = address;
                    SaveSettings();
                }
                await RefreshFreeSpaceAsync();
                if (Stale()) return;
                CheckForUnfinishedJobs();
                DevicePage.OnDeviceReady();
            }
            catch (Exception ex)
            {
                if (Stale()) return;
                DeviceStatus = "Couldn't read the phone: " + ex.Message;
                return;
            }
        }
        UpdateDeviceStatus();
    }

    public async Task RefreshFreeSpaceAsync()
    {
        if (SelectedDevice is not { IsReady: true } d) return;
        var volume = RemotePath.VolumeOf(TargetFolder); // the target may be on an SD card
        long free;
        try { free = await Device.GetFreeSpaceAsync(d.Serial, volume); }
        catch (Exception ex) when (ex is DeviceException or IOException) { free = 0; }
        if (SelectedDevice?.Serial != d.Serial || RemotePath.VolumeOf(TargetFolder) != volume) return; // a newer read is on its way
        FreeBytes = free;
        UpdateDeviceStatus();
    }

    private void UpdateDeviceStatus()
    {
        DeviceStatus = SelectedDevice switch
        {
            null => Cli == null ? DeviceStatus : "No phone connected. Plug it in with USB debugging on, or connect over Wi-Fi.",
            { State: "unauthorized" } => "Tap Allow on your phone to connect it to this PC.",
            { IsReady: false } d => $"{d.Model}: {d.State}",
            var d => $"{d.Model} · {(d.IsWifi ? "Wi-Fi" : "USB")} · {Fmt.Bytes(FreeBytes)} free",
        };
    }

    public void SetFolders(string? target, IReadOnlyList<string> protectedFolders)
    {
        if (HardwareId == null) return;
        var ds = Settings.ForDevice(HardwareId);
        ds.TargetFolder = target;
        ds.ProtectedFolders = protectedFolders.ToList();
        ds.UnlockedFolders = ProtectedPaths.StillUnlocked(ds.UnlockedFolders, protectedFolders).ToList();
        TargetFolder = target;
        ProtectedFolders = protectedFolders.ToList();
        UnlockedFolders = ds.UnlockedFolders.ToList();
        SaveSettings();
        _ = RefreshFreeSpaceAsync(); // the new target may be on another volume
    }

    /// <summary>Saves which files and folders inside a phone's protected ones may be changed by hand. The transfer queue isn't affected.</summary>
    public void SetUnlocked(string hardwareId, IReadOnlyList<string> unlocked)
    {
        if (UnlockedFor(hardwareId).SequenceEqual(unlocked, StringComparer.Ordinal)) return;
        Settings.ForDevice(hardwareId).UnlockedFolders = unlocked.ToList();
        if (HardwareId == hardwareId) UnlockedFolders = unlocked.ToList();
        SaveSettings();
    }

    // ------------------------------------------------------------------ resume

    public void CheckForUnfinishedJobs()
    {
        // Hidden while a transfer (here, or a quick-send in another process) is writing to this phone: its job shows as
        // unfinished, but resuming it would run it twice.
        if (HardwareId == null || Transfer.IsRunning || DeviceLease.IsHeld(AppPaths.LocksDir, HardwareId)) { ResumeJob = null; return; }
        ResumeJob = Journal.GetUnfinishedJobs(HardwareId).FirstOrDefault();
        if (ResumeJob is { } j)
            ResumeText = $"Your transfer from {j.Created.ToLocalTime():g} didn't finish. {j.DoneItems:N0} of {Wording.Count(j.TotalItems, "song")} {(j.TotalItems == 1 ? "was" : "were")} sent.";
    }

    [RelayCommand]
    private async Task ResumeTransferAsync()
    {
        if (ResumeJob is not { } job) return;
        if (job.ClearTargetPending)
        {
            // A Replace that stopped before the target was cleared: resuming deletes, and the target or the protected
            // folders may have changed since it was confirmed. Check and ask again.
            var protectedFolders = ProtectedFor(job.DeviceId);
            if (AppSettings.ValidateFolders(job.TargetRoot, protectedFolders) is { } err)
            {
                MessageBox.Show($"This transfer can't be resumed. {err}\n\nDiscard it and start a new one.", "Resume transfer");
                return;
            }
            if (MessageBox.Show("This transfer stopped before the destination folder was fully cleared.\n\n" +
                                TransferViewModel.ReplaceWarning(job.TargetRoot, protectedFolders, job.TotalItems - job.DoneItems),
                    "Replace what's on your phone?", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
                return;
        }
        ResumeJob = null;
        SelectedTab = 1;
        await Transfer.RunJobAsync(job.Id);
    }

    [RelayCommand]
    private async Task DiscardTransferAsync()
    {
        if (ResumeJob is not { } job) return;
        if (MessageBox.Show("Discard this transfer? Songs already copied will stay on your phone, but you won't be able to resume it.", "Discard transfer",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        ResumeJob = null;
        await Transfer.DiscardAsync(job);
        CheckForUnfinishedJobs();
    }
}
