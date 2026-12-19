using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhoneFiller.Core.Device;
using PhoneFiller.Core.Selection;
using PhoneFiller.Core.Settings;
using PhoneFiller.Core.Transfer;

namespace PhoneFiller.App.ViewModels;

public partial class TransferViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private CancellationTokenSource? _cts;
    private readonly PauseGate _pause = new();

    public TransferEngine Engine { get; }

    public TransferViewModel(MainViewModel main)
    {
        _main = main;
        Engine = new TransferEngine(main.Device, main.Journal, () => main.ProtectedFolders);
        Engine.Log += msg => Application.Current.Dispatcher.BeginInvoke(() => AddLog(msg));
        _capGb = main.Settings.Current.CapGb;
        _albumMode = main.Settings.Current.Mode == SelectionMode.Albums;
        _seed = Random.Shared.Next(1, 1_000_000);
        main.GenreFilterChanged += () => { OnPropertyChanged(nameof(GenreSummary)); InvalidatePlan(); };
        main.Quotas.CollectionChanged += (_, _) => InvalidatePlan();
        foreach (var p in main.Settings.Profiles) Profiles.Add(p);
    }

    public MainViewModel Main => _main;
    public ObservableCollection<QuotaItem> Quotas => _main.Quotas;
    public string GenreSummary => _main.GenreSummary();
    public ObservableCollection<FilterProfile> Profiles { get; } = [];
    public ObservableCollection<string> Log { get; } = [];

    [ObservableProperty] private double _capGb;
    [ObservableProperty] private bool _albumMode;
    [ObservableProperty] private int _seed;
    /// <summary>Asked every run (per the user's decision); null until chosen.</summary>
    [ObservableProperty] private bool _replaceMode;
    [ObservableProperty] private bool _addMode;

    [ObservableProperty] private SelectionPlan? _plan;
    [ObservableProperty] private string _planSummary = "Click Preview to roll a random selection.";
    [ObservableProperty] private string _planWarnings = "";
    [ObservableProperty] private bool _isPlanning;

    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private double _overallPercent;
    [ObservableProperty] private double _currentPercent;
    [ObservableProperty] private string _progressText = "";
    [ObservableProperty] private string _currentFileText = "";
    [ObservableProperty] private string _speedText = "";

    [ObservableProperty] private string _profileName = "";
    [ObservableProperty] private FilterProfile? _selectedProfile;

    partial void OnCapGbChanged(double value)
    {
        _main.Settings.Current.CapGb = value;
        _main.SaveSettings();
        InvalidatePlan();
    }

    partial void OnAlbumModeChanged(bool value)
    {
        _main.Settings.Current.Mode = value ? SelectionMode.Albums : SelectionMode.Tracks;
        _main.SaveSettings();
        InvalidatePlan();
    }

    partial void OnReplaceModeChanged(bool value) => InvalidatePlan();
    partial void OnAddModeChanged(bool value) => InvalidatePlan();

    private void InvalidatePlan()
    {
        if (Plan == null) return;
        Plan = null;
        PlanSummary = "Settings changed — click Preview again.";
        PlanWarnings = "";
    }

    public void Notify(string msg) => AddLog(msg);

    private void AddLog(string msg)
    {
        Log.Add($"{DateTime.Now:HH:mm:ss}  {msg}");
        while (Log.Count > 2000) Log.RemoveAt(0);
    }

    [RelayCommand]
    private void AddQuotaRow() => _main.Quotas.Add(new QuotaItem { Artist = "", Count = 5 });

    [RelayCommand]
    private void RemoveQuota(QuotaItem? q)
    {
        if (q == null) return;
        _main.Quotas.Remove(q);
        _main.SaveQuotas();
    }

    public void QuotasEdited()
    {
        _main.SaveQuotas();
        InvalidatePlan();
    }

    // ------------------------------------------------------------------ preview

    [RelayCommand]
    private Task RerollAsync()
    {
        Seed = Random.Shared.Next(1, 1_000_000);
        return PreviewAsync();
    }

    [RelayCommand]
    private async Task PreviewAsync()
    {
        if (IsPlanning || IsRunning) return;
        if (_main.Tracks.Count == 0) { MessageBox.Show("The library is empty. Add folders in Settings and rescan.", "Phone Filler"); return; }
        if (!ReplaceMode && !AddMode)
        {
            MessageBox.Show("Choose what to do with the target folder for this run: Replace or Add.", "Phone Filler");
            return;
        }
        IsPlanning = true;
        PlanSummary = "Reading phone folders…";
        PlanWarnings = "";
        try
        {
            var mode = ReplaceMode ? TargetMode.Replace : TargetMode.Add;
            var capBytes = (long)(CapGb * (1L << 30));
            var notes = new List<string>();
            DeviceIndex prot = DeviceIndex.Empty;
            DeviceIndex? target = null;
            string targetRoot = _main.TargetFolder ?? "/storage/emulated/0/Music/PhoneFiller";

            if (_main.DeviceReady && _main.SelectedDevice is { } d)
            {
                if (AppSettings.ValidateFolders(_main.TargetFolder, _main.ProtectedFolders) is { } err)
                {
                    PlanSummary = err + " (Phone page)";
                    return;
                }
                targetRoot = _main.TargetFolder!;
                (prot, target) = await DeviceIndex.LoadAsync(_main.Device, d.Serial, targetRoot, _main.ProtectedFolders);
                if (_main.ProtectedFolders.Count == 0)
                    notes.Add("No protected folder set: nothing is treated as already on the phone.");
                await _main.RefreshFreeSpaceAsync();
                var reserve = (long)(_main.Settings.ReserveGb * (1L << 30));
                var effective = SelectionEngine.EffectiveCap(capBytes, _main.FreeBytes, reserve, mode, target.TotalBytes);
                if (effective < capBytes) notes.Add($"Cap reduced to {Fmt.Bytes(effective)} to fit free space on the phone (keeping {_main.Settings.ReserveGb:0.#} GB reserve).");
                capBytes = effective;
            }
            else
            {
                notes.Add("No phone connected: this preview ignores what is already on the phone and its free space.");
            }

            var request = new SelectionRequest
            {
                Tracks = _main.Tracks,
                TargetRoot = targetRoot,
                CapBytes = capBytes,
                Seed = Seed,
                Mode = AlbumMode ? SelectionMode.Albums : SelectionMode.Tracks,
                Genres = _main.CurrentGenreFilter(),
                Quotas = _main.Settings.Current.Quotas,
                Protected = prot,
                // Add mode: skip what's in the target and never overwrite its files. Replace mode: it gets cleared.
                ExistingTarget = mode == TargetMode.Add ? target : null,
            };
            var plan = await Task.Run(() => SelectionEngine.Plan(request));
            Plan = plan;
            var albums = plan.Items.Select(i => i.Track.AlbumKey).Distinct().Count();
            PlanSummary = $"{plan.Items.Count:N0} tracks from {albums:N0} albums   ·   {Fmt.Bytes(plan.TotalBytes)} of {Fmt.Bytes(plan.CapBytes)} cap   ·   " +
                          $"{plan.EligibleTracks:N0} eligible, {plan.SkippedAsDuplicates:N0} already on phone   ·   seed {plan.Seed}";
            PlanWarnings = string.Join("\n", notes.Concat(plan.Warnings));
        }
        catch (Exception ex)
        {
            PlanSummary = "Preview failed: " + ex.Message;
        }
        finally
        {
            IsPlanning = false;
        }
    }

    // ------------------------------------------------------------------ run

    [RelayCommand]
    private async Task StartAsync()
    {
        if (IsRunning) return;
        if (Plan is not { Items.Count: > 0 } plan) { MessageBox.Show("Preview a selection first.", "Phone Filler"); return; }
        if (!_main.DeviceReady || _main.HardwareId == null) { MessageBox.Show("Connect the phone first.", "Phone Filler"); return; }
        if (AppSettings.ValidateFolders(_main.TargetFolder, _main.ProtectedFolders) is { } err) { MessageBox.Show(err, "Phone Filler"); return; }
        if (!plan.Items.All(i => RemotePath.IsSameOrInside(i.RemotePath, _main.TargetFolder!)))
        {
            MessageBox.Show("The target folder changed since the preview. Click Preview again.", "Phone Filler");
            return;
        }
        if (ReplaceMode && MessageBox.Show(ReplaceWarning(_main.TargetFolder!, _main.ProtectedFolders, plan.Items.Count),
                "Replace target folder", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;

        var jobId = _main.Journal.CreateJob(_main.HardwareId, _main.TargetFolder!, ReplaceMode, plan.Seed, plan.Items);
        Plan = null;
        PlanSummary = "Transfer started.";
        await RunJobAsync(jobId);
    }

    private static string ReplaceWarning(string target, IReadOnlyList<string> protectedFolders, int count)
    {
        var inside = ProtectedPaths.Inside(target, protectedFolders);
        var text = inside.Count == 0
            ? $"Replace mode will DELETE everything inside\n\n{target}\n\non the phone, then copy {count:N0} new tracks.\n\n"
            : $"Replace mode will DELETE everything inside\n\n{target}\n\nexcept these protected folders, which are kept as they are:\n\n" +
              string.Join("\n", inside.Select(p => "🔒 " + p)) + $"\n\nThen it copies {count:N0} new tracks.\n\n";
        var outside = protectedFolders.Except(inside, StringComparer.OrdinalIgnoreCase).ToList();
        if (outside.Count > 0) text += $"Other protected folders ({string.Join(", ", outside)}) are not touched.\n\n";
        return text + "Continue?";
    }

    public async Task RunJobAsync(long jobId)
    {
        if (IsRunning || _main.SelectedDevice is not { IsReady: true } d) return;
        IsRunning = true;
        _main.ResumeJob = null;
        _pause.Resume();
        IsPaused = false;
        _cts = new CancellationTokenSource();
        var job = _main.Journal.GetJob(jobId);
        AddLog(job is { DoneItems: > 0 } ? $"Resuming transfer: {job.DoneItems:N0} of {job.TotalItems:N0} already done." : "Starting transfer.");

        var progress = new Progress<TransferProgress>(p =>
        {
            OverallPercent = p.BytesTotal > 0 ? 100.0 * p.BytesDone / p.BytesTotal : 0;
            CurrentPercent = p.CurrentSize > 0 ? 100.0 * p.CurrentBytes / p.CurrentSize : 0;
            ProgressText = $"{p.FilesDone:N0} / {p.FilesTotal:N0} files   ·   {Fmt.Bytes(p.BytesDone)} / {Fmt.Bytes(p.BytesTotal)}" +
                           (p.FilesFailed > 0 ? $"   ·   {p.FilesFailed} failed" : "");
            CurrentFileText = p.CurrentFile ?? "";
            SpeedText = p.BytesPerSecond > 0
                ? $"{Fmt.Bytes((long)p.BytesPerSecond)}/s" + (p.Eta is { } eta ? $"   ·   {Fmt.LongDuration(eta)} left" : "")
                : "";
        });

        try
        {
            var outcome = await Engine.RunAsync(jobId, d.Serial, progress, _pause, _cts.Token);
            AddLog(outcome.Message ?? outcome.Status.ToString());
            if (outcome.Status == JobStatus.Completed)
            {
                if (_main.Settings.MediaScanAfterTransfer && job != null)
                {
                    try
                    {
                        var r = await Engine.RequestMediaScanAsync(d.Serial, job.TargetRoot);
                        AddLog("Asked the phone to scan for new music. " + r);
                    }
                    catch (Exception ex) { AddLog("Media scan request failed: " + ex.Message); }
                }
                // "Ask each run": clear the Replace/Add choice for next time.
                ReplaceMode = false;
                AddMode = false;
                CurrentFileText = "Done.";
            }
            else
            {
                CurrentFileText = outcome.Message ?? "Interrupted.";
            }
        }
        finally
        {
            IsRunning = false;
            IsPaused = false;
            await _main.RefreshFreeSpaceAsync();
            _main.CheckForUnfinishedJobs();
        }
    }

    [RelayCommand]
    private void TogglePause()
    {
        if (!IsRunning) return;
        if (_pause.IsPaused) { _pause.Resume(); IsPaused = false; AddLog("Resumed."); }
        else { _pause.Pause(); IsPaused = true; AddLog("Pausing after the current file…"); }
    }

    [RelayCommand]
    private void Cancel()
    {
        if (!IsRunning) return;
        _cts?.Cancel();
        _pause.Resume();
    }

    // ------------------------------------------------------------------ profiles

    [RelayCommand]
    private void SaveProfile()
    {
        var name = ProfileName.Trim();
        if (name.Length == 0) { MessageBox.Show("Type a profile name first.", "Phone Filler"); return; }
        var c = _main.Settings.Current;
        var p = new FilterProfile
        {
            Name = name,
            IncludeGenres = [.. c.IncludeGenres],
            ExcludeGenres = [.. c.ExcludeGenres],
            Quotas = [.. c.Quotas],
            Mode = c.Mode,
            CapGb = c.CapGb,
        };
        _main.Settings.Profiles.RemoveAll(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        _main.Settings.Profiles.Add(p);
        _main.SaveSettings();
        Profiles.Clear();
        foreach (var x in _main.Settings.Profiles) Profiles.Add(x);
        SelectedProfile = Profiles.FirstOrDefault(x => x.Name == name);
        AddLog($"Saved profile '{name}'.");
    }

    [RelayCommand]
    private void LoadProfile()
    {
        if (SelectedProfile is not { } p) return;
        var include = p.IncludeGenres.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var exclude = p.ExcludeGenres.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _main.SetGenreStates(g => include.Contains(g.Key) ? GenreState.Include : exclude.Contains(g.Key) ? GenreState.Exclude : GenreState.Neutral);
        _main.Quotas.Clear();
        foreach (var q in p.Quotas) _main.Quotas.Add(new QuotaItem { Artist = q.Artist, Count = q.Count });
        _main.SaveQuotas();
        AlbumMode = p.Mode == SelectionMode.Albums;
        CapGb = p.CapGb;
        ProfileName = p.Name;
        AddLog($"Loaded profile '{p.Name}'.");
    }

    [RelayCommand]
    private void DeleteProfile()
    {
        if (SelectedProfile is not { } p) return;
        _main.Settings.Profiles.Remove(p);
        _main.SaveSettings();
        Profiles.Remove(p);
    }
}
