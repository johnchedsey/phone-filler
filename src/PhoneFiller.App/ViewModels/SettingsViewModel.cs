using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using PhoneFiller.Core;
using PhoneFiller.Core.Device;
using PhoneFiller.Core.Settings;

namespace PhoneFiller.App.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    private readonly MainViewModel _main;

    public SettingsViewModel(MainViewModel main)
    {
        _main = main;
        foreach (var r in main.Settings.LibraryRoots) LibraryRoots.Add(r);
        _extensions = string.Join(", ", main.Settings.Extensions);
        _adbPath = main.Settings.AdbPath ?? "";
        _reserveGb = main.Settings.ReserveGb;
        _mediaScan = main.Settings.MediaScanAfterTransfer;
        _watchLibrary = main.Settings.WatchLibrary;
        _startWithWindows = main.Settings.StartWithWindows;
        UpdateAdbStatus();
        UpdateExplorerStatus();
    }

    public ObservableCollection<string> LibraryRoots { get; } = [];
    public string DataDir => AppPaths.DataDir;
    public string VersionText => $"Phone Filler v{AppVersion.Current}";

    [ObservableProperty] private string? _selectedRoot;
    [ObservableProperty] private string _extensions;
    [ObservableProperty] private string _adbPath;
    [ObservableProperty] private string _adbStatus = "";
    [ObservableProperty] private double _reserveGb;
    [ObservableProperty] private bool _mediaScan;
    [ObservableProperty] private bool _isDownloading;
    [ObservableProperty] private double _downloadPercent;
    [ObservableProperty] private bool _watchLibrary;
    [ObservableProperty] private bool _startWithWindows;

    public bool IsSystemTheme { get => _main.Settings.Theme == AppTheme.System; set { if (value) SetTheme(AppTheme.System); } }
    public bool IsLightTheme { get => _main.Settings.Theme == AppTheme.Light; set { if (value) SetTheme(AppTheme.Light); } }
    public bool IsDarkTheme { get => _main.Settings.Theme == AppTheme.Dark; set { if (value) SetTheme(AppTheme.Dark); } }

    private void SetTheme(AppTheme theme)
    {
        if (_main.Settings.Theme == theme) return;
        _main.Settings.Theme = theme;
        _main.SaveSettings();
        ThemeManager.Apply(theme);
        OnPropertyChanged(nameof(IsSystemTheme));
        OnPropertyChanged(nameof(IsLightTheme));
        OnPropertyChanged(nameof(IsDarkTheme));
    }

    partial void OnWatchLibraryChanged(bool value)
    {
        _main.Settings.WatchLibrary = value;
        _main.SaveSettings();
        _main.ApplyLibrarySettings();
    }

    partial void OnStartWithWindowsChanged(bool value)
    {
        _main.Settings.StartWithWindows = value;
        _main.Settings.StartupConfigured = true;
        _main.SaveSettings();
        try { StartupRegistration.Set(value); }
        catch (Exception ex) { MessageBox.Show("Couldn't change whether Phone Filler starts with Windows: " + ex.Message, "Phone Filler"); }
    }

    partial void OnExtensionsChanged(string value)
    {
        _main.Settings.Extensions = value.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries)
            .Select(e => e.TrimStart('.').ToLowerInvariant()).Distinct().ToList();
        _main.SaveSettings();
        _main.ApplyLibrarySettings(); // rescans if the set of types really changed
    }

    partial void OnReserveGbChanged(double value) { _main.Settings.ReserveGb = Math.Max(0, value); _main.SaveSettings(); }
    partial void OnMediaScanChanged(bool value) { _main.Settings.MediaScanAfterTransfer = value; _main.SaveSettings(); }

    partial void OnAdbPathChanged(string value)
    {
        _main.Settings.AdbPath = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        _main.SaveSettings();
        UpdateAdbStatus();
    }

    private void UpdateAdbStatus()
    {
        var found = AdbLocator.Find(_main.Settings.AdbPath);
        AdbStatus = found != null ? "Ready. Using " + found : "Phone Filler needs this small tool to connect to your phone. Download it from Google (about 15 MB), or browse to adb.exe if you already have it.";
    }

    [RelayCommand]
    private void AddRoot()
    {
        var dlg = new OpenFolderDialog { Title = "Choose a music folder", Multiselect = true };
        if (dlg.ShowDialog() != true) return;
        foreach (var f in dlg.FolderNames)
            if (!LibraryRoots.Contains(f, StringComparer.OrdinalIgnoreCase)) LibraryRoots.Add(f);
        SaveRoots();
    }

    [RelayCommand]
    private void RemoveRoot()
    {
        if (SelectedRoot is { } r) LibraryRoots.Remove(r);
        SaveRoots();
    }

    private void SaveRoots()
    {
        _main.Settings.LibraryRoots = [.. LibraryRoots];
        _main.SaveSettings();
        _main.ApplyLibrarySettings(); // re-watch and scan the new set of folders
    }

    [RelayCommand]
    private async Task ScanNowAsync()
    {
        _main.SelectedTab = 0;
        await _main.Library.RescanCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private void BrowseAdb()
    {
        var dlg = new OpenFileDialog { Title = "Find adb.exe", Filter = "adb.exe|adb.exe" };
        if (dlg.ShowDialog() == true) AdbPath = dlg.FileName;
        _ = _main.StartAdbAsync();
    }

    [RelayCommand]
    private async Task DownloadAdbAsync()
    {
        if (IsDownloading) return;
        IsDownloading = true;
        try
        {
            var path = await AdbLocator.DownloadAsync(new Progress<double>(p => DownloadPercent = p * 100));
            AdbPath = "";
            UpdateAdbStatus();
            await _main.StartAdbAsync();
            MessageBox.Show("The phone connection tool is ready. It was saved in:\n" + Path.GetDirectoryName(path), "Phone Filler");
        }
        catch (Exception ex)
        {
            MessageBox.Show("Couldn't download the tool: " + ex.Message, "Phone Filler");
        }
        finally
        {
            IsDownloading = false;
        }
    }

    [RelayCommand]
    private Task RestartAdbAsync() => _main.StartAdbAsync();

    // ------------------------------------------------------------------ Explorer context menu

    [ObservableProperty] private string _explorerStatus = "";

    private void UpdateExplorerStatus()
    {
        var registered = QuickSend.ExplorerIntegration.RegisteredExe();
        ExplorerStatus = registered == null
            ? "Not added yet."
            : string.Equals(registered, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)
                ? $"Added. Right-click music files and choose \"{QuickSend.ExplorerIntegration.FileLabel}\", or right-click a folder and choose \"{QuickSend.ExplorerIntegration.FolderLabel}\"."
                : $"The menu opens a different copy of Phone Filler ({registered}). Click Add to use this one instead.";
    }

    [RelayCommand]
    private void AddToExplorer()
    {
        if (Environment.ProcessPath is not { } exe) return;
        QuickSend.ExplorerIntegration.Register(exe, _main.Settings.Extensions);
        UpdateExplorerStatus();
    }

    [RelayCommand]
    private void RemoveFromExplorer()
    {
        QuickSend.ExplorerIntegration.Unregister();
        UpdateExplorerStatus();
    }
}
