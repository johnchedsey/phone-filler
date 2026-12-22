using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhoneFiller.Core;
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

    /// <summary>What the current <see cref="Plan"/> was built from; Start refuses to run it anywhere else.</summary>
    private PlanStamp? _planStamp;

    public TransferViewModel(MainViewModel main)
    {
        _main = main;
        _capGb = main.Settings.Current.CapGb;
        _albumMode = main.Settings.Current.Mode == SelectionMode.Albums;
        _seed = Random.Shared.Next(1, 1_000_000);
        main.GenreFilterChanged += () => { OnPropertyChanged(nameof(GenreSummary)); InvalidatePlan(); };
        main.Quotas.CollectionChanged += (_, _) => InvalidatePlan();
        // A preview belongs to one phone and its folders: any change to them makes it stale.
        main.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.HardwareId) or nameof(MainViewModel.TargetFolder) or nameof(MainViewModel.ProtectedFolders))
                InvalidatePlan("The phone or its folders changed — click Preview again.");
        };
        foreach (var p in main.Settings.Profiles) Profiles.Add(p);
    }

    /// <summary>
    /// An engine for one job's phone: guarded by that phone's own protected folders (from settings, by hardware id),
    /// and holding the phone's lease while it runs so no other transfer writes to it at the same time.
    /// </summary>
    private TransferEngine CreateEngine(string hardwareId)
    {
        var engine = new TransferEngine(_main.DeviceFor(hardwareId), _main.Journal, () => _main.ProtectedFor(hardwareId), AppPaths.LocksDir);
        engine.Log += msg => Application.Current.Dispatcher.BeginInvoke(() => AddLog(msg));
        return engine;
    }

    private static bool PhoneBusy(string hardwareId) => DeviceLease.IsHeld(AppPaths.LocksDir, hardwareId);
    private const string PhoneBusyText = "Another Phone Filler transfer (e.g. a Send to phone from Explorer) is writing to this phone. Try again when it has finished.";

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
    /// <summary>Result of the last Library "Send to phone", shown under the Library grid.</summary>
    [ObservableProperty] private string _sendStatus = "";
    [ObservableProperty] private bool _isPreparingSend;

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

    private void InvalidatePlan() => InvalidatePlan("Settings changed — click Preview again.");

    private void InvalidatePlan(string why)
    {
        if (Plan == null) return;
        Plan = null;
        _planStamp = null;
        PlanSummary = why;
        PlanWarnings = "";
    }

    public void Notify(string msg) => AddLog(msg);

    private void AddLog(string msg)
    {
        AppLog.Write("[transfer] " + msg);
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
            // Taken once, up front: the stamp must describe what this preview really read, even if the phone changes meanwhile.
            var hardwareId = _main.DeviceReady ? _main.HardwareId : null;
            var protectedFolders = _main.ProtectedFolders;
            string targetRoot = _main.TargetFolder ?? "/storage/emulated/0/Music/PhoneFiller";
            var phoneIndexed = false;

            if (hardwareId != null && _main.SelectedDevice is { IsReady: true } d)
            {
                if (AppSettings.ValidateFolders(_main.TargetFolder, protectedFolders) is { } err)
                {
                    PlanSummary = err + " (Phone page)";
                    return;
                }
                targetRoot = _main.TargetFolder!;
                (prot, target) = await DeviceIndex.LoadAsync(_main.Device, d.Serial, targetRoot, protectedFolders);
                phoneIndexed = true;
                if (protectedFolders.Count == 0)
                    notes.Add("No protected folder set: nothing is treated as already on the phone.");
                await _main.RefreshFreeSpaceAsync();
                var reserve = (long)(_main.Settings.ReserveGb * (1L << 30));
                var effective = SelectionEngine.EffectiveCap(capBytes, _main.FreeBytes, reserve, mode, target.TotalBytes);
                if (effective < capBytes) notes.Add($"Cap reduced to {Fmt.Bytes(effective)} to fit free space on the phone (keeping {_main.Settings.ReserveGb:0.#} GB reserve).");
                capBytes = effective;
            }
            else
            {
                notes.Add("No phone connected: this preview ignores what is already on the phone and its free space. " +
                          "It can't be started; connect the phone and click Preview again.");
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
            _planStamp = new PlanStamp(hardwareId, targetRoot, protectedFolders, mode, phoneIndexed);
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
        if (Plan is not { Items.Count: > 0 } plan || _planStamp is not { } stamp) { MessageBox.Show("Preview a selection first.", "Phone Filler"); return; }
        if (!_main.DeviceReady || _main.HardwareId == null) { MessageBox.Show("Connect the phone first.", "Phone Filler"); return; }
        if (AppSettings.ValidateFolders(_main.TargetFolder, _main.ProtectedFolders) is { } err) { MessageBox.Show(err, "Phone Filler"); return; }
        var now = new PlanStamp(_main.HardwareId, _main.TargetFolder, _main.ProtectedFolders,
            ReplaceMode ? TargetMode.Replace : TargetMode.Add, phoneIndexed: true);
        if (stamp.CannotStartReason(now) is { } stale)
        {
            InvalidatePlan(stale);
            MessageBox.Show(stale, "Phone Filler");
            return;
        }
        if (PhoneBusy(_main.HardwareId)) { MessageBox.Show(PhoneBusyText, "Phone Filler"); return; }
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
        _planStamp = null;
        PlanSummary = "Transfer started.";
        var outcome = await RunJobAsync(jobId);
        if (outcome is { Refused: true })
        {
            _main.Journal.DeleteJob(jobId); // nothing happened; don't offer it for resuming
            _main.CheckForUnfinishedJobs();
            PlanSummary = outcome.Message ?? "The transfer didn't start.";
        }
    }

    internal static string ReplaceWarning(string target, IReadOnlyList<string> protectedFolders, int count)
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

    // ------------------------------------------------------------------ Library right-click send (Add only)

    /// <summary>Why the Library's "Send to phone" can't run right now, or null if it can.</summary>
    public string? SendBlockedReason =>
        IsRunning || IsPreparingSend ? "a transfer is running" :
        !_main.DeviceReady || _main.HardwareId == null ? "no phone connected" :
        PhoneBusy(_main.HardwareId) ? "another transfer is writing to the phone" :
        string.IsNullOrWhiteSpace(_main.TargetFolder) ? "set a target folder on the Phone page" : null;

    /// <summary>
    /// Sends hand-picked library tracks to the target folder, always in Add mode: tracks already in a protected folder or
    /// the target are skipped, and nothing on the phone is overwritten or deleted. Journaled, so it can be resumed.
    /// </summary>
    public async Task SendTracksAsync(IReadOnlyList<Core.Library.Track> tracks)
    {
        if (tracks.Count == 0) return;
        if (SendBlockedReason is { } why) { MessageBox.Show($"Can't send to the phone: {why}.", "Send to phone"); return; }
        if (AppSettings.ValidateFolders(_main.TargetFolder, _main.ProtectedFolders) is { } err)
        {
            MessageBox.Show(err + "\n\nChoose the folders on the Phone page.", "Send to phone");
            return;
        }
        var d = _main.SelectedDevice!;
        var target = _main.TargetFolder!;
        var hardwareId = _main.HardwareId!;
        var protectedFolders = _main.ProtectedFolders;
        IsPreparingSend = true;
        SendStatus = "Checking what's already on the phone…";
        long jobId;
        QuickSendPlan plan;
        try
        {
            var (prot, existing) = await DeviceIndex.LoadAsync(_main.Device, d.Serial, target, protectedFolders);
            plan = await Task.Run(() => Core.Selection.QuickSend.Plan(tracks, target, prot, existing));
            var skipped = plan.Skipped.Count;
            if (plan.Items.Count == 0)
            {
                SendStatus = tracks.Count == 1 ? "That track is already on the phone." : $"All {tracks.Count:N0} tracks are already on the phone.";
                AddLog("Send from Library: " + SendStatus);
                return;
            }
            await _main.RefreshFreeSpaceAsync();
            var available = _main.FreeBytes - (long)(_main.Settings.ReserveGb * (1L << 30));
            if (plan.TotalBytes > available)
            {
                SendStatus = "";
                MessageBox.Show($"Not enough space: {plan.Items.Count:N0} tracks need {Fmt.Bytes(plan.TotalBytes)}, and the phone has " +
                                $"{Fmt.Bytes(Math.Max(0, available))} available (keeping {_main.Settings.ReserveGb:0.#} GB free).", "Send to phone");
                return;
            }
            if (plan.Items.Count > 100 && MessageBox.Show(
                    $"Send {plan.Items.Count:N0} tracks ({Fmt.Bytes(plan.TotalBytes)}) to\n\n{target}\n\non {d.Model}?" +
                    (skipped > 0 ? $"\n\n{skipped:N0} more are already on the phone and will be skipped." : ""),
                    "Send to phone", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            {
                SendStatus = "";
                return;
            }
            // The phone or its folders may have changed while the phone was being read.
            if (_main.HardwareId != hardwareId || !RemotePath.Normalize(_main.TargetFolder ?? "").Equals(RemotePath.Normalize(target), StringComparison.OrdinalIgnoreCase) ||
                !ReferenceEquals(_main.ProtectedFolders, protectedFolders))
            {
                SendStatus = "The phone or its folders changed meanwhile. Try again.";
                return;
            }
            jobId = _main.Journal.CreateJob(hardwareId, target, clearTarget: false, seed: 0, plan.Items);
            AddLog($"Send from Library: {plan.Items.Count:N0} track(s), {Fmt.Bytes(plan.TotalBytes)} → {target}" +
                   (skipped > 0 ? $" ({skipped:N0} already on the phone, skipped)" : ""));
        }
        catch (Exception ex)
        {
            SendStatus = "Send failed: " + ex.Message;
            return;
        }
        finally
        {
            IsPreparingSend = false;
        }

        InvalidatePlan(); // a preview made before this send doesn't know about the new files
        var outcome = await RunJobAsync(jobId, resetTargetChoice: false);
        if (outcome is { Refused: true })
        {
            _main.Journal.DeleteJob(jobId);
            _main.CheckForUnfinishedJobs();
            SendStatus = "Not sent: " + outcome.Message;
            return;
        }
        var skippedText = plan.Skipped.Count > 0 ? $" ({plan.Skipped.Count:N0} already there, skipped)" : "";
        SendStatus = outcome?.Status switch
        {
            JobStatus.Completed when outcome.Failed == 0 =>
                $"✓ Sent {plan.Items.Count:N0} track{(plan.Items.Count == 1 ? "" : "s")} to {d.Model}{skippedText}.",
            JobStatus.Completed => $"Sent {outcome.Done:N0}, {outcome.Failed:N0} failed (see the Transfer page log){skippedText}.",
            null => "",
            _ => "Send interrupted: " + (outcome.Message ?? outcome.Status.ToString()) + " It can be resumed from the banner.",
        };
    }

    partial void OnIsRunningChanged(bool value) => OnPropertyChanged(nameof(SendBlockedReason));
    partial void OnIsPreparingSendChanged(bool value) => OnPropertyChanged(nameof(SendBlockedReason));

    // ------------------------------------------------------------------ run a journaled job

    /// <param name="resetTargetChoice">Clear the Replace/Add choice after success ("ask every run"). Library sends
    /// don't use that choice, so they leave it alone.</param>
    public async Task<TransferOutcome?> RunJobAsync(long jobId, bool resetTargetChoice = true)
    {
        if (IsRunning || _main.SelectedDevice is not { IsReady: true } d) return null;
        if (_main.Journal.GetJob(jobId) is not { } job) return null;
        IsRunning = true;
        _main.ResumeJob = null;
        _pause.Resume();
        IsPaused = false;
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var engine = CreateEngine(job.DeviceId);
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

        TransferOutcome? outcome = null;
        try
        {
            // Off the UI thread: the engine's per-chunk awaits would otherwise queue behind UI work and crawl.
            var ct = _cts.Token;
            outcome = await Task.Run(() => engine.RunAsync(jobId, d.Serial, progress, _pause, ct));
            AddLog(outcome.Message ?? outcome.Status.ToString());
            if (outcome.Refused)
            {
                CurrentFileText = outcome.Message ?? "The transfer didn't start.";
            }
            else if (outcome.Status == JobStatus.Completed)
            {
                if (_main.Settings.MediaScanAfterTransfer && job != null)
                {
                    try
                    {
                        var r = await engine.RequestMediaScanAsync(d.Serial, job.TargetRoot);
                        AddLog("Asked the phone to scan for new music. " + r);
                    }
                    catch (Exception ex) { AddLog("Media scan request failed: " + ex.Message); }
                }
                // "Ask each run": clear the Replace/Add choice for next time.
                if (resetTargetChoice)
                {
                    ReplaceMode = false;
                    AddMode = false;
                }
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
            _cts?.Dispose();
            _cts = null;
            await _main.RefreshFreeSpaceAsync();
            _main.CheckForUnfinishedJobs();
        }
        return outcome;
    }

    /// <summary>Forgets an unfinished job, removing its ".partial" files if its phone is the one connected.</summary>
    public async Task DiscardAsync(TransferJob job)
    {
        var serial = _main.DeviceReady && _main.HardwareId == job.DeviceId ? _main.SelectedDevice?.Serial : null;
        try { await CreateEngine(job.DeviceId).DiscardAsync(job.Id, serial); }
        catch (Exception ex) { AddLog("Discard failed: " + ex.Message); }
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
