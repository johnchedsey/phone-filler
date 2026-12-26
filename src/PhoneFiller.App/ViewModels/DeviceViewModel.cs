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

/// <summary>A row in the phone folder browser, with what it is to Phone Filler (for the 🔒 and TARGET marks).</summary>
/// <param name="protectedBy">The protected folder that locks the entry; null if none does (also when it is unlocked).</param>
/// <param name="unlockedBy">The unlocked file or folder that the entry is, or the unlocked folder it is inside.</param>
public sealed class FolderEntry(RemoteEntry entry, string? protectedBy, bool isProtectedRoot, bool isTarget, string? unlockedBy = null)
{
    public RemoteEntry Entry => entry;
    public string Name => entry.Name;
    public string FullPath => entry.FullPath;
    public bool IsDirectory => entry.IsDirectory;
    public long Size => entry.Size;
    /// <summary>The entry is a protected folder or inside one: Phone Filler never changes it.</summary>
    public bool IsProtected => protectedBy != null;
    public bool IsProtectedRoot => isProtectedRoot;
    public bool IsTarget => isTarget;
    /// <summary>In a protected folder, but unlocked for changes by hand.</summary>
    public bool IsUnlocked => unlockedBy != null;
    public bool IsUnlockedRoot => unlockedBy != null && RemotePath.IsSame(unlockedBy, FullPath);
    public string Icon => IsProtected ? "🔒" : IsUnlocked ? "🔓" : IsDirectory ? "📁" : "♪";
    public string Badge => isProtectedRoot ? "PROTECTED" : IsUnlockedRoot ? "UNLOCKED" : isTarget ? "TARGET" : "";
    public string ToolTip => isProtectedRoot ? "Protected folder: Phone Filler never changes anything in it"
        : IsProtected ? $"Inside the protected folder {protectedBy}"
        : IsUnlocked ? "Unlocked: you can change it here. Replace and transfers still leave it alone."
        : isTarget ? "Target folder: random picks are copied here" : FullPath;
}

public partial class DeviceViewModel : ObservableObject
{
    private readonly MainViewModel main;

    public DeviceViewModel(MainViewModel main)
    {
        this.main = main;
        _connectAddress = main.Settings.LastWifiAddress ?? "";
        _isInfoPanelVisible = main.Settings.ShowPhoneInfoPanel;
        main.PropertyChanged += OnMainPropertyChanged;
        main.Transfer.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(TransferViewModel.IsRunning) or nameof(TransferViewModel.IsPreparingSend)) ManageStateChanged();
        };
    }

    public MainViewModel Main => main;

    public ObservableCollection<FolderEntry> Entries { get; } = [];
    private IReadOnlyList<RemoteEntry>? _listing; // null until a folder has been listed
    public ObservableCollection<StorageRoot> Roots { get; } = [];
    public ObservableCollection<MdnsService> Discovered { get; } = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ProtectButtonText))] private string _currentPath = RemotePath.InternalStorage;
    partial void OnCurrentPathChanged(string value) => ManageStateChanged();
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ProtectButtonText))] private FolderEntry? _selectedEntry;
    [ObservableProperty] private string _newFolderName = "";
    [ObservableProperty] private string _browseStatus = "";
    [ObservableProperty] private bool _isBusy;

    [ObservableProperty] private string _pairAddress = "";
    [ObservableProperty] private string _pairCode = "";
    [ObservableProperty] private string _connectAddress;

    /// <summary>The right-hand panel (current folders, USB and WiFi setup). Hidden, the folder list gets the whole width.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(InfoPanelButtonText))] private bool _isInfoPanelVisible;

    public string InfoPanelButtonText => IsInfoPanelVisible ? "Hide info panel ▸" : "◂ Show info panel";

    [RelayCommand]
    private void ToggleInfoPanel()
    {
        IsInfoPanelVisible = !IsInfoPanelVisible;
        main.Settings.ShowPhoneInfoPanel = IsInfoPanelVisible;
        main.SaveSettings();
    }

    private string? Serial => main.SelectedDevice is { IsReady: true } d ? d.Serial : null;

    public void OnDeviceReady()
    {
        _ = LoadRootsAsync();
        _ = NavigateAsync(main.TargetFolder ?? RemotePath.InternalStorage);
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
        var request = ++_navigation;
        bool Stale() => request != _navigation;
        IsBusy = true;
        try
        {
            var list = await main.Device.ListDirectoryAsync(s, path);
            if (Stale()) return;
            CurrentPath = RemotePath.Normalize(path);
            _listing = list;
            ShowListing();
        }
        catch (Exception ex)
        {
            if (!Stale()) BrowseStatus = "Cannot open folder: " + ex.Message;
        }
        finally
        {
            if (!Stale()) IsBusy = false;
        }
    }

    /// <summary>Bumped by every navigation and phone change, so a slow listing can't replace a newer one or show another phone's files.</summary>
    private int _navigation;

    /// <summary>The Go button: a typed path may have stray spaces around it, but the shown one is the folder's real name.</summary>
    [RelayCommand]
    private Task GoAsync(string? typed) => NavigateAsync(typed == CurrentPath ? typed : typed?.Trim());

    /// <summary>Empties the list when the phone changes: its rows must never be used on another phone.</summary>
    private void ClearListing()
    {
        _navigation++;
        IsBusy = false;
        _listing = null;
        SelectedEntry = null;
        Entries.Clear();
        _selection = [];
        CurrentPath = RemotePath.InternalStorage;
        BrowseStatus = "";
    }

    private static bool SamePath(string? a, string? b) =>
        a != null && b != null && RemotePath.Normalize(a).Equals(RemotePath.Normalize(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>Rebuilds the rows from the last listing, so the 🔒 / TARGET marks follow folder changes at once.</summary>
    private void ShowListing()
    {
        if (_listing == null) return;
        var keep = SelectedEntry?.FullPath;
        var selected = _selection.Select(e => e.FullPath).ToList();
        var prot = main.ProtectedFolders;
        var open = main.UnlockedFolders;
        Entries.Clear();
        foreach (var e in _listing)
        {
            var locking = ProtectedPaths.Locking(e.FullPath, prot, open);
            var unlockedBy = locking == null && ProtectedPaths.IsProtected(e.FullPath, prot) ? ProtectedPaths.UnlockedBy(e.FullPath, open) : null;
            Entries.Add(new FolderEntry(e, locking, prot.Any(p => SamePath(p, e.FullPath)), SamePath(main.TargetFolder, e.FullPath), unlockedBy));
        }
        if (keep != null) SelectedEntry = Entries.FirstOrDefault(e => SamePath(e.FullPath, keep));
        if (selected.Count > 1) SelectionRebuilt?.Invoke(Entries.Where(e => selected.Any(s => SamePath(s, e.FullPath))).ToList());
        var files = _listing.Count(e => !e.IsDirectory);
        BrowseStatus = $"{_listing.Count - files} folders, {files} files" + Marker(CurrentPath);
    }

    /// <summary>The rows to highlight again after the list was rebuilt (binding only restores one).</summary>
    public event Action<IReadOnlyList<FolderEntry>>? SelectionRebuilt;

    private string Marker(string path)
    {
        var prot = main.ProtectedFolders;
        if (SamePath(main.TargetFolder, path))
        {
            var kept = ProtectedPaths.Inside(path, prot);
            return "   ·   this is the TARGET folder" +
                   (kept.Count > 0 ? $" (Replace keeps its 🔒 {string.Join(", ", kept.Select(RemotePath.FileName))})" : "");
        }
        if (prot.Any(p => SamePath(p, path))) return "   ·   🔒 this is a PROTECTED folder: never changed" +
            (ProtectedPaths.ContainsUnlocked(path, main.UnlockedFolders) ? ", except what you unlocked 🔓 in it" : "");
        if (ProtectedPaths.IsProtected(path, prot) && ProtectedPaths.Locking(path, prot, main.UnlockedFolders) == null)
            return "   ·   🔓 unlocked: you can change what is in it; Replace and transfers leave it alone";
        if (ProtectedPaths.Covering(path, prot) is { } by) return $"   ·   🔒 inside the protected folder {by}";
        return "";
    }


    [RelayCommand]
    private Task OpenEntryAsync(FolderEntry? e) => e is { IsDirectory: true } ? NavigateAsync(e.FullPath) : Task.CompletedTask;

    [RelayCommand]
    private Task UpAsync() => NavigateAsync(RemotePath.Parent(CurrentPath));

    [RelayCommand]
    private Task RefreshAsync() => NavigateAsync(CurrentPath);

    [RelayCommand]
    private async Task CreateFolderAsync()
    {
        var name = RemotePath.SanitizeSegment(NewFolderName, "");
        if (Serial is not { } s || main.HardwareId is not { } hw || name.Length == 0) return;
        try
        {
            await main.ManualDeviceFor(hw).MakeDirectoryAsync(s, RemotePath.Combine(CurrentPath, name));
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
        var folder = RemotePath.Normalize(ChosenFolder);
        if (AppSettings.ValidateFolders(folder, main.ProtectedFolders) is { } err) { MessageBox.Show(err, "Target folder"); return; }
        main.SetFolders(folder, main.ProtectedFolders);
        var kept = ProtectedPaths.Inside(folder, main.ProtectedFolders);
        BrowseStatus = "Target folder set: " + folder +
                       (kept.Count > 0 ? $". Replace runs keep the protected {string.Join(", ", kept)}." : "");
    }

    /// <summary>The protected folder that <see cref="ChosenFolder"/> is, or null when it isn't one itself.</summary>
    private string? ChosenProtectedFolder => main.ProtectedFolders.FirstOrDefault(p => SamePath(p, ChosenFolder));

    public string ProtectButtonText => ChosenProtectedFolder != null ? "Remove Protected Status" : "🔒  Add as PROTECTED folder";

    /// <summary>The button under the folder list: protects the chosen folder, or stops protecting it if it already is.</summary>
    [RelayCommand]
    private void ToggleProtected()
    {
        if (ChosenProtectedFolder is { } folder) RemoveProtected(folder);
        else AddProtected();
    }

    private void AddProtected()
    {
        var folder = RemotePath.Normalize(ChosenFolder);
        var current = main.ProtectedFolders;
        if (folder.Count(c => c == '/') < 3 || folder.Equals(RemotePath.InternalStorage, StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show("Protect a folder (e.g. /storage/emulated/0/Music/Keep), not a whole storage root.", "Protected folder");
            return;
        }
        if (ProtectedPaths.Covering(folder, current) is { } by)
        {
            MessageBox.Show(SamePath(by, folder) ? "This folder is already protected." : ProtectedPaths.Locking(folder, current, main.UnlockedFolders) == null
                    ? "Replace and transfers already leave this folder alone, because it is inside a protected one. To stop changes by hand too, lock it again."
                    : $"This folder is already protected, because it is inside {by}.",
                "Protected folder");
            return;
        }
        if (main.TargetFolder != null && RemotePath.IsSameOrInside(main.TargetFolder, folder))
        {
            MessageBox.Show(SamePath(main.TargetFolder, folder)
                    ? "This is the target folder. Choose a different target first, or protect a folder inside it."
                    : $"The target folder {main.TargetFolder} is inside this folder, and a target can't be protected.\n\n" +
                      "Choose a different target first, or protect a folder inside the target instead.",
                "Protected folder");
            return;
        }
        // A new folder that contains already-protected ones replaces them.
        var list = current.Where(p => !RemotePath.IsSameOrInside(p, folder)).Append(folder).ToList();
        main.SetFolders(main.TargetFolder, list);
        BrowseStatus = "🔒 Protected: " + folder;
    }

    [RelayCommand]
    private void RemoveProtected(string? folder)
    {
        if (folder == null) return;
        var consequence = main.TargetFolder != null && RemotePath.IsSameOrInside(folder, main.TargetFolder)
            ? "It is inside the target folder. Without protection, the next Replace run will DELETE it along with the rest of the target folder."
            : "Phone Filler will no longer skip songs that are already in it.";
        if (MessageBox.Show($"Are you sure you want to remove the protected status from this folder?\n\n{folder}\n\n{consequence}",
                "Remove protected status", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        main.SetFolders(main.TargetFolder, main.ProtectedFolders.Where(p => !SamePath(p, folder)).ToList());
        BrowseStatus = "No longer protected: " + folder;
    }

    // ------------------------------------------------------------------ unlock files and folders inside a protected one

    /// <summary>The highlighted rows, or the folder being viewed if there are none.</summary>
    private IReadOnlyList<string> UnlockChoice => _selection.Count > 0 ? _selection.Select(e => e.FullPath).ToList() : [CurrentPath];

    private bool IsUnlockedRoot(string path) => main.UnlockedFolders.Any(u => RemotePath.IsSame(u, path));

    /// <summary>Everything chosen was unlocked by itself (not through a folder around it), so the button locks them again.</summary>
    private bool WillLock => UnlockChoice.All(IsUnlockedRoot);

    public string UnlockButtonText => WillLock ? "🔒  Lock again" : "🔓  Unlock for changes";

    private string? UnlockBlockedReason =>
        Serial == null || main.HardwareId == null ? "Connect a phone first."
        : IsManaging ? "Working…"
        : WillLock ? null
        : UnlockChoice.Where(p => !IsUnlockedRoot(p))
            .Select(p => PhoneFileManager.UnlockBlockedReason(p, main.TargetFolder, main.ProtectedFolders, main.UnlockedFolders)).FirstOrDefault(r => r != null);

    public bool CanToggleUnlock => UnlockBlockedReason == null;

    public string UnlockToolTip => UnlockBlockedReason ?? (WillLock
        ? "Stop allowing changes to what you selected"
        : "Lets you rename, move and delete the selected files, or folders and what is in them, here on the Phone page. The rest of the " +
          "protected folder stays locked, and Replace and transfers still leave them alone. They stay unlocked until you lock them again.");

    [RelayCommand(CanExecute = nameof(CanToggleUnlock))]
    private void ToggleUnlock()
    {
        if (!CanToggleUnlock || main.HardwareId is not { } hw) return;
        var chosen = UnlockChoice;
        var names = string.Join(", ", chosen.Take(5).Select(RemotePath.FileName)) + (chosen.Count > 5 ? $" and {chosen.Count - 5:N0} more" : "");
        if (WillLock)
        {
            main.SetUnlocked(hw, main.UnlockedFolders.Where(u => !chosen.Any(c => RemotePath.IsSame(u, c))).ToList());
            BrowseStatus = $"🔒 Locked again: {names}";
        }
        else
        {
            main.SetUnlocked(hw, ProtectedPaths.Unlock(main.UnlockedFolders, chosen));
            BrowseStatus = $"🔓 Unlocked: {names}. You can now rename, move or delete {(chosen.Count == 1 ? "it" : "them")}; Replace and transfers still leave {(chosen.Count == 1 ? "it" : "them")} alone.";
        }
    }

    /// <summary>The ✕ in the "Current folders" list.</summary>
    [RelayCommand]
    private void LockAgain(string? folder)
    {
        if (folder == null || IsManaging || main.HardwareId is not { } hw) return;
        main.SetUnlocked(hw, main.UnlockedFolders.Where(u => !RemotePath.IsSame(u, folder)).ToList());
        BrowseStatus = "🔒 Locked again: " + folder;
    }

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
        if (e.PropertyName is nameof(MainViewModel.ProtectedFolders) or nameof(MainViewModel.UnlockedFolders) or nameof(MainViewModel.TargetFolder))
        {
            ShowListing(); // keep the 🔒 / TARGET marks current
            OnPropertyChanged(nameof(ProtectButtonText));
            ManageStateChanged();
        }
        if (e.PropertyName is nameof(MainViewModel.SelectedDevice) or nameof(MainViewModel.HardwareId)) ClearListing();
        if (e.PropertyName is nameof(MainViewModel.SelectedDevice) or nameof(MainViewModel.DeviceReady) or nameof(MainViewModel.HardwareId))
        {
            OnPropertyChanged(nameof(IsWifiConnected));
            OnPropertyChanged(nameof(CanSwitchToWifi));
            OnPropertyChanged(nameof(WifiSummary));
            ManageStateChanged();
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
