using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhoneFiller.Core.Device;
using PhoneFiller.Core.Settings;
using QRCoder;

namespace PhoneFiller.App.ViewModels;

public sealed record StorageRoot(string Name, string Path);

public partial class DeviceViewModel : ObservableObject
{
    private readonly MainViewModel main;

    public DeviceViewModel(MainViewModel main)
    {
        this.main = main;
        _connectAddress = main.Settings.LastWifiAddress ?? "";
        main.PropertyChanged += OnMainPropertyChanged;
    }

    public MainViewModel Main => main;

    public ObservableCollection<RemoteEntry> Entries { get; } = [];
    public ObservableCollection<StorageRoot> Roots { get; } = [];
    public ObservableCollection<MdnsService> Discovered { get; } = [];

    [ObservableProperty] private string _currentPath = RemotePath.InternalStorage;
    [ObservableProperty] private RemoteEntry? _selectedEntry;
    [ObservableProperty] private string _newFolderName = "";
    [ObservableProperty] private string _browseStatus = "";
    [ObservableProperty] private bool _isBusy;

    [ObservableProperty] private string _pairAddress = "";
    [ObservableProperty] private string _pairCode = "";
    [ObservableProperty] private string _connectAddress;

    private string? Serial => main.SelectedDevice is { IsReady: true } d ? d.Serial : null;

    public void OnDeviceReady()
    {
        _ = LoadRootsAsync();
        _ = NavigateAsync(main.TargetFolder != null ? RemotePath.Parent(main.TargetFolder) : RemotePath.InternalStorage);
    }

    private async Task LoadRootsAsync()
    {
        Roots.Clear();
        Roots.Add(new StorageRoot("Internal storage", RemotePath.InternalStorage));
        if (Serial is not { } s) return;
        try
        {
            foreach (var e in await main.Device.ListDirectoryAsync(s, "/storage"))
                if (e.IsDirectory && e.Name is not ("emulated" or "self"))
                    Roots.Add(new StorageRoot($"SD card ({e.Name})", e.FullPath));
        }
        catch (DeviceException) { /* no SD card listing permission */ }
    }

    [RelayCommand]
    public async Task NavigateAsync(string? path)
    {
        if (Serial is not { } s || string.IsNullOrWhiteSpace(path)) { BrowseStatus = "Connect a phone to browse its folders."; return; }
        IsBusy = true;
        try
        {
            var list = await main.Device.ListDirectoryAsync(s, path);
            CurrentPath = RemotePath.Normalize(path);
            Entries.Clear();
            foreach (var e in list) Entries.Add(e);
            var files = list.Count(e => !e.IsDirectory);
            BrowseStatus = $"{list.Count - files} folders, {files} files" + Marker(CurrentPath);
        }
        catch (Exception ex)
        {
            BrowseStatus = "Cannot open folder: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private string Marker(string path) =>
        main.TargetFolder != null && RemotePath.Normalize(main.TargetFolder).Equals(path, StringComparison.OrdinalIgnoreCase) ? "   ·   this is the TARGET folder" :
        main.ProtectedFolder != null && RemotePath.Normalize(main.ProtectedFolder).Equals(path, StringComparison.OrdinalIgnoreCase) ? "   ·   this is the PROTECTED folder" : "";

    [RelayCommand]
    private Task OpenEntryAsync(RemoteEntry? e) => e is { IsDirectory: true } ? NavigateAsync(e.FullPath) : Task.CompletedTask;

    [RelayCommand]
    private Task UpAsync() => NavigateAsync(RemotePath.Parent(CurrentPath));

    [RelayCommand]
    private Task RefreshAsync() => NavigateAsync(CurrentPath);

    [RelayCommand]
    private async Task CreateFolderAsync()
    {
        var name = RemotePath.SanitizeSegment(NewFolderName, "");
        if (Serial is not { } s || name.Length == 0) return;
        try
        {
            await main.Device.MakeDirectoryAsync(s, RemotePath.Combine(CurrentPath, name));
            NewFolderName = "";
            await NavigateAsync(RemotePath.Combine(CurrentPath, name));
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Create folder");
        }
    }

    /// <summary>The selected sub-folder if one is selected, otherwise the folder being viewed.</summary>
    private string ChosenFolder => SelectedEntry is { IsDirectory: true } e ? e.FullPath : CurrentPath;

    [RelayCommand]
    private void SetTarget()
    {
        var folder = ChosenFolder;
        if (AppSettings.ValidateFolders(folder, main.ProtectedFolder) is { } err) { MessageBox.Show(err, "Target folder"); return; }
        main.SetFolders(folder, main.ProtectedFolder);
        BrowseStatus = "Target folder set: " + folder;
    }

    [RelayCommand]
    private void SetProtected()
    {
        var folder = ChosenFolder;
        if (main.TargetFolder != null && RemotePath.Overlaps(folder, main.TargetFolder))
        {
            MessageBox.Show("The protected folder must not contain, or be inside, the target folder.", "Protected folder");
            return;
        }
        main.SetFolders(main.TargetFolder, folder);
        BrowseStatus = "Protected folder set: " + folder;
    }

    [RelayCommand]
    private void ClearProtected() => main.SetFolders(main.TargetFolder, null);

    // ------------------------------------------------------------------ WiFi (Android 11+ Wireless debugging)

    [ObservableProperty] private ImageSource? _qrImage;
    [ObservableProperty] private bool _isQrPairing;
    [ObservableProperty] private string _qrStatus = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanSwitchToWifi))] private bool _isWifiBusy;
    /// <summary>Result of the last WiFi action, in plain words.</summary>
    [ObservableProperty] private string _wifiStatus = "";
    [ObservableProperty] private bool _wifiStatusIsError;

    private CancellationTokenSource? _qrCts;
    private bool _qrCancelledByUser;

    public bool IsWifiConnected => main.SelectedDevice is { IsReady: true, IsWifi: true };
    public bool CanSwitchToWifi => main.SelectedDevice is { IsReady: true, IsWifi: false } && !main.Transfer.IsRunning && !IsWifiBusy;

    /// <summary>One line at the top of the WiFi card: connected, set up, or not set up yet.</summary>
    public string WifiSummary
    {
        get
        {
            if (main.SelectedDevice is { IsReady: true, IsWifi: true } d) return $"✓ Connected over WiFi: {d.Model}";
            var names = main.Settings.PairedPhones.Select(p => p.Name ?? "your phone").Distinct().ToList();
            return names.Count > 0
                ? $"Set up for WiFi: {string.Join(", ", names)}. It reconnects by itself whenever Wireless debugging is on and the phone is on this WiFi network."
                : "Not set up yet. The phone and this PC need to be on the same WiFi network.";
        }
    }

    private void OnMainPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.SelectedDevice) or nameof(MainViewModel.DeviceReady) or nameof(MainViewModel.HardwareId))
        {
            OnPropertyChanged(nameof(IsWifiConnected));
            OnPropertyChanged(nameof(CanSwitchToWifi));
            OnPropertyChanged(nameof(WifiSummary));
        }
    }

    private void SetWifiStatus(string message, bool error = false)
    {
        WifiStatus = message;
        WifiStatusIsError = error;
    }

    private WifiSetup? Setup()
    {
        if (main.Cli is { } cli) return new WifiSetup(cli);
        SetWifiStatus("adb isn't available yet. Open Settings → Android tools and click Download platform-tools.", error: true);
        return null;
    }

    private static ImageSource MakeQrImage(string payload)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M);
        var png = new PngByteQRCode(data).GetGraphic(10);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = new MemoryStream(png);
        image.EndInit();
        image.Freeze();
        return image;
    }

    /// <summary>Step 2: show a QR code for the phone's "Pair device with QR code" scanner, then pair and connect.</summary>
    [RelayCommand]
    private async Task StartQrPairingAsync()
    {
        if (Setup() is not { } setup) return;
        _qrCts?.Cancel();
        var cts = _qrCts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        _qrCancelledByUser = false;
        var qr = PairingQr.Create();
        QrImage = MakeQrImage(qr.Payload);
        IsQrPairing = true;
        SetWifiStatus("");
        try
        {
            var result = await setup.PairWithQrAsync(qr, new Progress<string>(s => QrStatus = s), cts.Token);
            IsQrPairing = false;
            await AfterPairingAsync(setup, result);
        }
        catch (OperationCanceledException) when (cts == _qrCts)
        {
            IsQrPairing = false;
            if (!_qrCancelledByUser) SetWifiStatus("The QR code expired after 3 minutes without being scanned. Click \"Show pairing QR code\" to try again.", error: true);
        }
        catch (Exception ex) when (cts == _qrCts)
        {
            IsQrPairing = false;
            SetWifiStatus("Pairing stopped: " + ex.Message, error: true);
        }
    }

    [RelayCommand]
    private void CancelQrPairing()
    {
        _qrCancelledByUser = true;
        _qrCts?.Cancel();
        IsQrPairing = false;
    }

    /// <summary>Fallback for step 2: the 6-digit code from "Pair device with pairing code". The address is looked up if left empty.</summary>
    [RelayCommand]
    private async Task PairWithCodeAsync()
    {
        if (IsWifiBusy || Setup() is not { } setup) return;
        IsWifiBusy = true;
        SetWifiStatus("Pairing…");
        try
        {
            var result = await setup.PairWithCodeAsync(PairCode, PairAddress, CancellationToken.None);
            if (result.Ok) PairCode = "";
            await AfterPairingAsync(setup, result);
        }
        catch (Exception ex) { SetWifiStatus("Pairing stopped: " + ex.Message, error: true); }
        finally { IsWifiBusy = false; }
    }

    /// <summary>Step 3, automatic: wait for the newly paired phone to appear (adb often connects by itself) or connect to it.</summary>
    private async Task AfterPairingAsync(WifiSetup setup, WifiResult paired)
    {
        if (!paired.Ok) { SetWifiStatus(paired.Message, error: true); return; }
        if (paired.PhoneSerial is { } serial)
        {
            main.Settings.RememberPairedPhone(serial);
            main.SaveSettings();
        }
        OnPropertyChanged(nameof(WifiSummary));
        SetWifiStatus("✓ Paired. Connecting…");
        var before = main.Devices.Where(d => d.IsReady && d.IsWifi).Select(d => d.Serial).ToHashSet();
        var connected = await setup.ConnectAfterPairingAsync(paired.PhoneSerial, async () =>
        {
            await main.PollDevicesAsync();
            return main.Devices.Any(d => d.IsReady && d.IsWifi &&
                                         (paired.PhoneSerial != null && d.Serial.Contains(paired.PhoneSerial, StringComparison.OrdinalIgnoreCase) ||
                                          !before.Contains(d.Serial)));
        }, TimeSpan.FromSeconds(30), CancellationToken.None);
        if (connected.Ok)
        {
            if (connected.Address != null) { main.Settings.LastWifiAddress = connected.Address; main.SaveSettings(); }
            await main.PollDevicesAsync();
            SetWifiStatus("✓ Paired and connected. From now on the phone reconnects by itself whenever Wireless debugging is on.");
        }
        else SetWifiStatus(connected.Message, error: true);
        OnPropertyChanged(nameof(WifiSummary));
    }

    /// <summary>Lists phones advertising Wireless debugging (for manual connect).</summary>
    [RelayCommand]
    private async Task DiscoverAsync()
    {
        if (main.Cli is not { } cli) { Setup(); return; }
        SetWifiStatus("Looking for phones with Wireless debugging on…");
        Discovered.Clear();
        try
        {
            foreach (var svc in await cli.MdnsServicesAsync()) Discovered.Add(svc);
            SetWifiStatus(Discovered.Count == 0
                ? "No phones found. Check Wireless debugging is on and the phone is on the same WiFi as this PC."
                : $"Found {Discovered.Count}. Double-click one to use its address.", error: Discovered.Count == 0);
        }
        catch (Exception ex) { SetWifiStatus(ex.Message, error: true); }
    }

    [RelayCommand]
    private void UseDiscovered(MdnsService? e)
    {
        if (e == null) return;
        if (e.IsPairing) PairAddress = e.Address; else ConnectAddress = e.Address;
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        if (IsWifiBusy || Setup() is not { } setup) return;
        IsWifiBusy = true;
        SetWifiStatus("Connecting…");
        try
        {
            var r = await setup.ConnectAsync(ConnectAddress, CancellationToken.None);
            SetWifiStatus(r.Ok ? "✓ Connected." : r.Message, error: !r.Ok);
            if (r.Ok) { main.Settings.LastWifiAddress = r.Address; main.SaveSettings(); }
            await main.PollDevicesAsync();
        }
        catch (Exception ex) { SetWifiStatus("Couldn't connect: " + ex.Message, error: true); }
        finally { IsWifiBusy = false; }
    }

    [RelayCommand]
    private async Task DisconnectWifiAsync()
    {
        if (main.Cli is not { } cli || main.SelectedDevice is not { IsWifi: true } d) return;
        main.AutoReconnectPaused = true; // don't reconnect straight away; cleared when a phone connects again
        await cli.DisconnectAsync(d.Serial);
        SetWifiStatus("Disconnected. Phone Filler won't reconnect by itself until a phone is connected again.");
        await main.PollDevicesAsync();
    }

    /// <summary>
    /// Switches the phone connected by USB to WiFi (adb tcpip 5555). No pairing needed and any Android version; it
    /// lasts until the phone restarts.
    /// </summary>
    [RelayCommand]
    private async Task SwitchToWifiAsync()
    {
        if (!CanSwitchToWifi || main.SelectedDevice is not { } usb || Setup() is not { } setup) return;
        var hardwareId = main.HardwareId;
        IsWifiBusy = true;
        try
        {
            var r = await setup.SwitchUsbToWifiAsync(main.Device, usb.Serial, new Progress<string>(s => SetWifiStatus(s)), CancellationToken.None);
            if (!r.Ok) { SetWifiStatus(r.Message, error: true); return; }
            if (hardwareId != null) main.Settings.RememberPairedPhone(hardwareId, usb.Model, r.Address);
            main.Settings.LastWifiAddress = r.Address;
            ConnectAddress = r.Address ?? ConnectAddress;
            main.SaveSettings();
            await main.PollDevicesAsync();
            SetWifiStatus($"✓ {usb.Model} is connected over WiFi ({r.Address}). You can unplug the cable. " +
                          "This lasts until the phone restarts; after that, plug it in and click this again.");
            OnPropertyChanged(nameof(WifiSummary));
        }
        catch (Exception ex) { SetWifiStatus("Couldn't switch to WiFi: " + ex.Message, error: true); }
        finally { IsWifiBusy = false; }
    }
}
