using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhoneFiller.Core.Device;
using PhoneFiller.Core.Settings;

namespace PhoneFiller.App.ViewModels;

public sealed record StorageRoot(string Name, string Path);
public sealed record MdnsEntry(string Name, string Service, string Address)
{
    public bool IsPairing => Service.Contains("pairing");
    public string Display => $"{Name}  ·  {Address}  ·  {(IsPairing ? "pairing" : "connect")}";
}

public partial class DeviceViewModel(MainViewModel main) : ObservableObject
{
    public MainViewModel Main => main;

    public ObservableCollection<RemoteEntry> Entries { get; } = [];
    public ObservableCollection<StorageRoot> Roots { get; } = [];
    public ObservableCollection<MdnsEntry> Discovered { get; } = [];

    [ObservableProperty] private string _currentPath = RemotePath.InternalStorage;
    [ObservableProperty] private RemoteEntry? _selectedEntry;
    [ObservableProperty] private string _newFolderName = "";
    [ObservableProperty] private string _browseStatus = "";
    [ObservableProperty] private bool _isBusy;

    [ObservableProperty] private string _pairAddress = "";
    [ObservableProperty] private string _pairCode = "";
    [ObservableProperty] private string _connectAddress = main.Settings.LastWifiAddress ?? "";
    [ObservableProperty] private string _wifiOutput = "";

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

    [RelayCommand]
    private async Task DiscoverAsync()
    {
        if (main.Cli is not { } cli) return;
        WifiOutput = "Looking for phones with Wireless debugging on…";
        Discovered.Clear();
        try
        {
            foreach (var (n, s, a) in await cli.MdnsServicesAsync()) Discovered.Add(new MdnsEntry(n, s, a));
            WifiOutput = Discovered.Count == 0 ? "None found. Make sure the phone is on the same WiFi and Wireless debugging is on." : $"Found {Discovered.Count}.";
        }
        catch (Exception ex) { WifiOutput = ex.Message; }
    }

    [RelayCommand]
    private void UseDiscovered(MdnsEntry? e)
    {
        if (e == null) return;
        if (e.IsPairing) PairAddress = e.Address; else ConnectAddress = e.Address;
    }

    [RelayCommand]
    private async Task PairAsync()
    {
        if (main.Cli is not { } cli || PairAddress.Trim().Length == 0 || PairCode.Trim().Length == 0)
        {
            WifiOutput = "Enter the pairing IP:port and the 6-digit code shown under Wireless debugging → Pair device with pairing code.";
            return;
        }
        WifiOutput = "Pairing…";
        var (_, output) = await cli.PairAsync(PairAddress.Trim(), PairCode.Trim());
        WifiOutput = output;
        PairCode = "";
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        if (main.Cli is not { } cli || ConnectAddress.Trim().Length == 0)
        {
            WifiOutput = "Enter the IP address & port shown at the top of the Wireless debugging screen.";
            return;
        }
        WifiOutput = "Connecting…";
        var (_, output) = await cli.ConnectAsync(ConnectAddress.Trim());
        WifiOutput = output;
        if (output.Contains("connected", StringComparison.OrdinalIgnoreCase) && !output.Contains("cannot", StringComparison.OrdinalIgnoreCase))
        {
            main.Settings.LastWifiAddress = ConnectAddress.Trim();
            main.SaveSettings();
        }
        await main.PollDevicesAsync();
    }

    [RelayCommand]
    private async Task DisconnectWifiAsync()
    {
        if (main.Cli is not { } cli || main.SelectedDevice is not { IsWifi: true } d) return;
        var (_, output) = await cli.DisconnectAsync(d.Serial);
        WifiOutput = output;
        await main.PollDevicesAsync();
    }
}
