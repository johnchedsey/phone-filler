using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhoneFiller.Core;
using PhoneFiller.Core.Device;
using PhoneFiller.Core.Library;
using PhoneFiller.Core.Selection;
using PhoneFiller.Core.Settings;
using PhoneFiller.Core.Transfer;

namespace PhoneFiller.App.ViewModels;

/// <summary>One line of the queue on the Transfer page. <paramref name="No"/> is the sending order.</summary>
public sealed record QueueRow(int No, TrackSource Source, Track Track, string RemotePath, string Status);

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
        _artistSeed = Random.Shared.Next(1, 1_000_000);
        Genres = new GenreFilterList(
            "Click to cycle: ✓ include only · ✕ exclude · blank = no filter. Applies to the artist and random tracks; tracks you picked yourself are always kept.",
            () => (main.Settings.Current.IncludeGenres, main.Settings.Current.ExcludeGenres),
            (include, exclude) =>
            {
                main.Settings.Current.IncludeGenres = include;
                main.Settings.Current.ExcludeGenres = exclude;
                main.SaveSettings();
            });
        Genres.Changed += OnFillSettingsChanged;
        _queue.Changed += () =>
        {
            QueueStatus = "";
            _inputsVersion++;
            if (_undoing) return; // Undo puts the plan back itself
            if (Plan is { } plan) EditPlan(plan.Items); // the artist and random tracks stay as they are
            else RebuildQueue();
        };
        // Changing the artist list leaves the queue alone (only removing an artist takes its tracks out); see UpdateWarnings.
        foreach (var q in main.Quotas) q.PropertyChanged += OnQuotaEdited;
        main.Quotas.CollectionChanged += (_, e) =>
        {
            foreach (var q in e.OldItems?.OfType<QuotaItem>() ?? []) q.PropertyChanged -= OnQuotaEdited;
            foreach (var q in e.NewItems?.OfType<QuotaItem>() ?? []) q.PropertyChanged += OnQuotaEdited;
            UpdateWarnings();
        };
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

    /// <summary>Queue columns the user hid; the view applies them.</summary>
    public IReadOnlyCollection<string> HiddenColumns => _main.Settings.HiddenQueueColumns;

    public void SaveHiddenColumns(IEnumerable<string> keys)
    {
        _main.Settings.HiddenQueueColumns = keys.ToList();
        _main.SaveSettings();
    }

    public event Action? ArtistAdded { add => _main.QuotaAdded += value; remove => _main.QuotaAdded -= value; }
    /// <summary>The genre filter for the artist and random tracks; separate from the Library page's.</summary>
    public GenreFilterList Genres { get; }
    public ObservableCollection<FilterProfile> Profiles { get; } = [];
    public ObservableCollection<string> Log { get; } = [];

    [ObservableProperty] private double _capGb;
    private long CapBytes => (long)(CapGb * (1L << 30));
    [ObservableProperty] private bool _albumMode;
    [ObservableProperty] private int _seed;
    /// <summary>Asked every run (per the user's decision); null until chosen.</summary>
    [ObservableProperty] private bool _replaceMode;
    [ObservableProperty] private bool _addMode;

    /// <summary>Seed of the artist tracks, apart from <see cref="Seed"/> so that Reroll leaves them alone.</summary>
    [ObservableProperty] private int _artistSeed;

    [ObservableProperty] private SelectionPlan? _plan;
    [ObservableProperty] private string _planSummary = ChooseFirst;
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
        OnFillSettingsChanged();
        RebuildQueue(); // the size warning depends on it
    }

    partial void OnAlbumModeChanged(bool value)
    {
        _main.Settings.Current.Mode = value ? SelectionMode.Albums : SelectionMode.Tracks;
        _main.SaveSettings();
        OnFillSettingsChanged();
    }

    /// <summary>Shortest random track as "hh.mm.ss"; empty = no limit. Always raises a change, so the box shows the tidied or restored text.</summary>
    public string MinLength
    {
        get => LengthFilter.Format(_main.Settings.Current.MinLengthSeconds);
        set => SetLength(value, isMax: false);
    }

    /// <summary>Longest random track; see <see cref="MinLength"/>.</summary>
    public string MaxLength
    {
        get => LengthFilter.Format(_main.Settings.Current.MaxLengthSeconds);
        set => SetLength(value, isMax: true);
    }

    /// <summary>The limits in use: none for whole albums, which are sent complete whatever their songs' lengths.</summary>
    private LengthFilter ActiveLength => AlbumMode ? new LengthFilter() : _main.Settings.Current.Length;

    /// <summary>What is wrong with the length limits, or empty.</summary>
    [ObservableProperty] private string _lengthStatus = "";

    private void SetLength(string text, bool isMax)
    {
        var c = _main.Settings.Current;
        if (LengthFilter.TryParse(text, out var seconds)) SetLengths(isMax ? c.MinLengthSeconds : seconds, isMax ? seconds : c.MaxLengthSeconds);
        else
        {
            LengthStatus = $"\"{text.Trim()}\" isn't a length. Type it as hh.mm.ss, for example 00.10.00.";
            OnPropertyChanged(isMax ? nameof(MaxLength) : nameof(MinLength));
        }
    }

    private void SetLengths(int? min, int? max)
    {
        var c = _main.Settings.Current;
        var changed = c.Length != new LengthFilter(min, max);
        c.MinLengthSeconds = min;
        c.MaxLengthSeconds = max;
        LengthStatus = min > max ? "The minimum is longer than the maximum, so no song can match." : "";
        OnPropertyChanged(nameof(MinLength));
        OnPropertyChanged(nameof(MaxLength));
        if (!changed) return;
        _main.SaveSettings();
        OnFillSettingsChanged();
    }

    /// <summary>
    /// Max data, the random fill type, the length limits and the genre filter only decide what the next fill adds. The queue built so far
    /// stays as it is; <see cref="UpdateWarnings"/> says when it no longer matches the settings.
    /// </summary>
    private void OnFillSettingsChanged()
    {
        _inputsVersion++;
        if (Plan is { } plan) ShowPlan(plan);
    }

    private const string ReadyText = "Click Preview to fill the queue with artist and random tracks, or add only artist tracks on the left.";
    private const string ChooseFirst = "First choose Add or Replace on the left.";

    /// <summary>
    /// Add or Replace is chosen for this run. Until then the rest of the page is disabled: the choice decides which
    /// tracks count as already on the phone.
    /// </summary>
    public bool TargetModeChosen => AddMode || ReplaceMode;
    /// <summary>For the controls that change or start the queue. Pause and Stop don't use it: a resumed job runs without a choice.</summary>
    public bool CanEditQueue => TargetModeChosen && !IsRunning;

    partial void OnReplaceModeChanged(bool value) => OnTargetModeChanged();
    partial void OnAddModeChanged(bool value) => OnTargetModeChanged();

    private void OnTargetModeChanged()
    {
        InvalidatePlan();
        PlanSummary = TargetModeChosen ? ReadyText : ChooseFirst;
        OnPropertyChanged(nameof(TargetModeChosen));
        OnPropertyChanged(nameof(CanEditQueue));
        UndoChanged();
    }

    private void InvalidatePlan() => InvalidatePlan("Settings changed — click Preview again.");

    /// <summary>Bumped by every change a preview depends on, so one still being made then isn't shown as current.</summary>
    private int _inputsVersion;

    private void InvalidatePlan(string why)
    {
        ForgetUndoPlans();
        DropPlan(why);
    }

    /// <summary>Files were renamed, moved or deleted on the Phone page: a preview made before that no longer holds.</summary>
    public void OnPhoneFilesChanged() => InvalidatePlan("Files on the phone changed — click Preview again.");

    /// <summary>Takes the artist and random tracks out of the queue; the picks stay.</summary>
    private void DropPlan(string why)
    {
        _inputsVersion++;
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

    // ------------------------------------------------------------------ artists

    private ArtistCatalog _artists = new([]);

    /// <summary>What is typed in the "find an artist" box.</summary>
    [ObservableProperty] private string _artistSearch = "";
    [ObservableProperty] private IReadOnlyList<ArtistEntry> _artistMatches = [];
    [ObservableProperty] private string _artistStatus = "";

    partial void OnArtistSearchChanged(string value)
    {
        ArtistMatches = _artists.Search(value);
        ArtistStatus = value.Trim().Length > 0 && ArtistMatches.Count == 0 ? "No artist in your library matches that." : "";
    }

    [RelayCommand]
    private void AddArtist(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        ArtistSearch = "";
        ArtistStatus = _main.AddQuota(name) ? $"Added {name}." : $"{name} is already in the list.";
    }

    /// <summary>Enter in the search box: the best match.</summary>
    [RelayCommand]
    private void AddFirstMatch() => AddArtist(ArtistMatches.FirstOrDefault()?.Name);

    /// <summary>Adds an artist chosen at random from those the genre filter allows.</summary>
    [RelayCommand]
    private void AddRandomArtist()
    {
        if (_artists.PickRandom(Genres.Filter, _main.Quotas.Select(q => q.Artist), Random.Shared) is { } name) AddArtist(name);
        else ArtistStatus = "No other artist matches the genre filter below.";
    }

    private void OnQuotaEdited(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        _main.SaveQuotas();
        UpdateWarnings();
    }

    [RelayCommand]
    private void RemoveQuota(QuotaItem? q)
    {
        if (q == null) return;
        PushUndo($"remove {q.Artist}", [q]);
        _main.Quotas.Remove(q);
        _main.SaveQuotas();
        ArtistStatus = "";
        _inputsVersion++;
        if (Plan is { } plan)
        {
            bool Is(string? artist) => string.Equals(artist?.Trim(), q.Artist.Trim(), StringComparison.OrdinalIgnoreCase);
            _drawnQuotas = _drawnQuotas.Where(d => !Is(d.Artist)).ToList();
            EditPlan(plan.Items.Where(i => i.Source != TrackSource.Artist || !Is(i.ForArtist)).ToList());
        }
    }

    /// <summary>The "Clear all" button: like removing every artist, but one Undo brings them all back.</summary>
    [RelayCommand]
    private void ClearAllArtists()
    {
        if (!CanEditQueue || _main.Quotas.Count == 0) return;
        PushUndo("clear the artist list", _main.Quotas.ToList());
        while (_main.Quotas.Count > 0) _main.Quotas.RemoveAt(_main.Quotas.Count - 1); // not Clear(): that wouldn't detach OnQuotaEdited
        _main.SaveQuotas();
        ArtistStatus = "";
        _inputsVersion++;
        _drawnQuotas = [];
        if (Plan is { } plan) EditPlan(plan.Items.Where(i => i.Source != TrackSource.Artist).ToList());
    }

    /// <summary>Empties the artist list after a finished transfer. Saved profiles keep theirs.</summary>
    private void ClearArtists()
    {
        _main.Quotas.Clear();
        _main.SaveQuotas();
        _drawnQuotas = [];
        ArtistSearch = "";
        ArtistStatus = "";
    }

    // ------------------------------------------------------------------ queue

    private readonly TransferQueue _queue = new(AppPaths.QueueFile);
    private Dictionary<string, Track> _byPath = [];
    /// <summary>Keeps showing the queue being sent (its plan is already gone) until that transfer ends.</summary>
    private bool _showingRun;

    /// <summary>In sending order: picked tracks (always shown), then the preview's artist and random tracks.</summary>
    [ObservableProperty] private IReadOnlyList<QueueRow> _queueRows = [];
    /// <summary>"Queue: 12 picked tracks · 96 MB".</summary>
    [ObservableProperty] private string _queueText = "";
    /// <summary>Set while there is no preview (a preview has its own warnings).</summary>
    [ObservableProperty] private string _queueWarning = "";
    /// <summary>Result of the last "Add to transfer queue", shown under the Library grid.</summary>
    [ObservableProperty] private string _queueStatus = "";

    partial void OnPlanChanged(SelectionPlan? value) => RebuildQueue();

    public void OnLibraryLoaded()
    {
        var byPath = new Dictionary<string, Track>(_main.Tracks.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var t in _main.Tracks) byPath[t.Path] = t;
        _byPath = byPath;
        _artists = new ArtistCatalog(_main.Tracks);
        if (ArtistSearch.Length > 0) ArtistMatches = _artists.Search(ArtistSearch);
        RebuildQueue();
    }

    /// <summary>The picks that are in the library, in queue order.</summary>
    private List<Track> PickedTracks() => _queue.Paths.Select(p => _byPath.GetValueOrDefault(p)).OfType<Track>().ToList();

    private void RebuildQueue()
    {
        var picked = PickedTracks();
        var bytes = picked.Sum(t => t.Size);
        QueueText = _queue.Paths.Count == 0
            ? "No picked tracks. Right-click tracks in the Library to add some."
            : $"{_queue.Paths.Count:N0} picked track{(_queue.Paths.Count == 1 ? "" : "s")} · {Fmt.Bytes(bytes)}";
        QueueWarning = Plan == null && picked.Count > 0 && bytes >= CapBytes
            ? $"⚠ Your picked tracks ({Fmt.Bytes(bytes)}) reach the {CapGb:0.##} GB size limit. They will all be sent if the phone has room, but no artist or random tracks will be added."
            : "";
        if (_showingRun) return;

        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var skipped = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Plan is { } plan)
        {
            foreach (var i in plan.Items.Where(i => i.Source == TrackSource.Picked)) paths[i.Track.Path] = i.RemotePath;
            foreach (var s in plan.SkippedPicks) skipped[s.Track.Path] = s.Reason;
        }
        var rows = new List<QueueRow>();
        foreach (var p in _queue.Paths)
        {
            var inLibrary = _byPath.TryGetValue(p, out var t);
            t ??= new Track { Path = p, Title = Path.GetFileName(p) };
            rows.Add(new QueueRow(rows.Count + 1, TrackSource.Picked, t, paths.GetValueOrDefault(p, ""),
                skipped.GetValueOrDefault(p) ?? (inLibrary ? "" : "no longer in the library")));
        }
        if (Plan != null)
            foreach (var i in Plan.Items.Where(i => i.Source != TrackSource.Picked))
                rows.Add(new QueueRow(rows.Count + 1, i.Source, i.Track, i.RemotePath, ""));
        QueueRows = rows;
    }

    // ------------------------------------------------------------------ undo

    /// <summary>A plan with everything needed to show, edit and start it again.</summary>
    private sealed record PlanState(SelectionPlan Plan, PlanStamp? Stamp, SelectionRequest? Request, List<string> Notes, IReadOnlyList<ArtistQuota> Drawn, FillSettings? FilledWith);

    /// <summary>The queue before one change. <paramref name="Artists"/>: the lines that change removed from the artist list, with their places in it, top first.</summary>
    private sealed record UndoStep(string What, IReadOnlyList<string> Picks, PlanState? Plan, IReadOnlyList<string> Removed, IReadOnlyList<(QuotaItem Item, int Index)> Artists);

    private const int MaxUndo = 30;
    private readonly List<UndoStep> _undo = [];
    private bool _undoing;

    public bool CanUndo => CanEditQueue && _undo.Count > 0;
    public string UndoText => _undo.Count == 0 ? "Nothing to undo" : $"Undo: {_undo[^1].What}";

    private void UndoChanged()
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(UndoText));
    }

    /// <summary>Remembers the queue as it is now. Call before changing it.</summary>
    private void PushUndo(string what, IReadOnlyList<QuotaItem>? artists = null)
    {
        var plan = Plan is { } p ? new PlanState(p, _planStamp, _planRequest, _planNotes, _drawnQuotas, _filledWith) : null;
        _undo.Add(new UndoStep(what, _queue.Paths.ToList(), plan, _removed.ToList(),
            (artists ?? []).Select(q => (q, _main.Quotas.IndexOf(q))).ToList()));
        if (_undo.Count > MaxUndo) _undo.RemoveAt(0);
        UndoChanged();
    }

    /// <summary>
    /// After a change of phone, folders or Add/Replace the remembered plans no longer hold; only the picks can
    /// still be brought back. Steps that wouldn't change anything any more are dropped.
    /// </summary>
    private void ForgetUndoPlans()
    {
        IReadOnlyList<string> next = _queue.Paths;
        for (var i = _undo.Count - 1; i >= 0; i--)
        {
            _undo[i] = _undo[i] with { Plan = null };
            if (_undo[i].Artists.Count == 0 && _undo[i].Picks.SequenceEqual(next, StringComparer.OrdinalIgnoreCase)) _undo.RemoveAt(i);
            else next = _undo[i].Picks;
        }
        UndoChanged();
    }

    /// <summary>Takes back the last change to the queue: the last batch added, or the last removal.</summary>
    [RelayCommand]
    private void Undo()
    {
        if (!CanUndo || IsPlanning) return;
        var step = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        _undoing = true;
        try { _queue.Set(step.Picks); }
        finally { _undoing = false; }
        _removed.Clear();
        _removed.UnionWith(step.Removed);
        foreach (var (q, index) in step.Artists)
            if (!_main.Quotas.Any(x => x.Artist.Equals(q.Artist, StringComparison.OrdinalIgnoreCase)))
                _main.Quotas.Insert(Math.Clamp(index, 0, _main.Quotas.Count), q);
        if (step.Artists.Count > 0) _main.SaveQuotas();
        if (step.Plan is { } old)
        {
            _planStamp = old.Stamp;
            _planRequest = old.Request;
            _planNotes = old.Notes;
            _drawnQuotas = old.Drawn;
            _filledWith = old.FilledWith;
            Seed = old.Plan.Seed;
            if (old.Request?.ArtistSeed is { } artistSeed) ArtistSeed = artistSeed;
            ShowPlan(old.Plan);
        }
        else
        {
            DropPlan(ReadyText);
            RebuildQueue();
        }
        UndoChanged();
    }

    /// <summary>Adds hand-picked library tracks to the end of the picks. Needs no phone, and works during a transfer (for the next one).</summary>
    public void AddToQueue(IReadOnlyList<Track> tracks)
    {
        if (tracks.Count == 0) return;
        var fresh = tracks.Select(t => t.Path).Except(_queue.Paths, StringComparer.OrdinalIgnoreCase).Count();
        if (fresh > 0) PushUndo($"add {fresh:N0} track{(fresh == 1 ? "" : "s")} from the Library");
        var added = _queue.Add(tracks.Select(t => t.Path));
        var already = tracks.Count - added;
        QueueStatus = (added == 0 ? "Already in the transfer queue." : $"✓ Added {added:N0} track{(added == 1 ? "" : "s")} to the transfer queue" +
                       (already > 0 ? $" ({already:N0} already in it)." : ".")) + $"  Queue: {QueueText}";
    }

    /// <summary>Tracks taken out of the queue by hand: Preview, Reroll and the artist button don't bring them back until the queue is cleared or sent.</summary>
    private readonly HashSet<string> _removed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Removes the selected rows, whether picked, artist or random.</summary>
    [RelayCommand]
    private void RemoveSelected(System.Collections.IList? selected)
    {
        if (!CanEditQueue || selected == null) return;
        var rows = selected.OfType<QueueRow>().ToList(); // a copy: the selection goes away as the queue changes
        if (rows.Count == 0) return;
        PushUndo($"remove {rows.Count:N0} track{(rows.Count == 1 ? "" : "s")}");
        var gone = rows.Select(r => r.Track.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _removed.UnionWith(gone);
        _inputsVersion++;
        if (Plan is { } plan && rows.Any(r => r.Source != TrackSource.Picked))
            EditPlan(plan.Items.Where(i => i.Source == TrackSource.Picked || !gone.Contains(i.Track.Path)).ToList());
        _queue.Remove(rows.Where(r => r.Source == TrackSource.Picked).Select(r => r.Track.Path));
    }

    /// <summary>Empties the whole queue. The artist list on the left stays.</summary>
    [RelayCommand]
    private void ClearQueue()
    {
        if (!CanEditQueue || QueueRows.Count == 0) return;
        var picks = _queue.Paths.Count;
        if (picks > 1 && MessageBox.Show($"Clear the queue? This includes the {picks:N0} tracks you picked in the Library.", "Transfer queue",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        PushUndo("clear queue");
        _removed.Clear();
        DropPlan("The queue is empty.");
        _queue.Clear();
    }

    // ------------------------------------------------------------------ preview

    /// <summary>What the current plan was made from, so it can be edited without reading the phone again.</summary>
    private SelectionRequest? _planRequest;
    private List<string> _planNotes = [];
    private sealed record FillSettings(SelectionMode Mode, double CapGb, GenreFilter Genres, LengthFilter Length);
    /// <summary>The settings the queue was last filled with.</summary>
    private FillSettings? _filledWith;
    /// <summary>The artist list that the queue's artist tracks were drawn for.</summary>
    private IReadOnlyList<ArtistQuota> _drawnQuotas = [];

    /// <summary>Puts the listed artists' tracks in the queue. Random tracks already there stay; none are added.</summary>
    [RelayCommand]
    private Task QueueArtistsAsync()
    {
        if (_main.Settings.Current.Quotas.Count > 0) return BuildPlanAsync(DrawParts.Artists);
        ArtistStatus = "Add an artist to the list first.";
        return Task.CompletedTask;
    }

    /// <summary>Other tracks by the same artists; the picked and random tracks stay.</summary>
    [RelayCommand]
    private Task RerollArtistsAsync()
    {
        ArtistSeed = Random.Shared.Next(1, 1_000_000);
        return QueueArtistsAsync();
    }

    /// <summary>
    /// Changes the current plan in place: the picks as they are now plus the given artist and random tracks, with
    /// nothing new drawn. It stays startable, because everything it was checked against is unchanged.
    /// </summary>
    private void EditPlan(IReadOnlyList<PlannedItem> keep)
    {
        if (Plan is not { } old || _planRequest is not { } request) return;
        var plan = SelectionEngine.Plan(new SelectionRequest
        {
            Tracks = keep.Where(i => i.Source != TrackSource.Picked).Select(i => i.Track).ToList(),
            Picked = PickedTracks(), Keep = keep, Draw = DrawParts.None,
            TargetRoot = request.TargetRoot,
            // Max data may have been lowered since: that alone never takes tracks out.
            CapBytes = Math.Max(old.TotalBytes, CapBytes), SpaceBytes = request.SpaceBytes, Mode = request.Mode,
            Seed = request.Seed, ArtistSeed = request.ArtistSeed, Protected = request.Protected, ExistingTarget = request.ExistingTarget,
        });
        if (plan.Items.Count == 0 && plan.SkippedPicks.Count == 0)
        {
            DropPlan("The queue is empty.");
            RebuildQueue();
            return;
        }
        ShowPlan(plan with { EligibleTracks = old.EligibleTracks, SkippedAsDuplicates = old.SkippedAsDuplicates });
    }

    private void ShowPlan(SelectionPlan plan)
    {
        Plan = plan;
        var albums = plan.Items.Select(i => i.Track.AlbumKey).Distinct().Count();
        int Count(TrackSource s) => plan.Items.Count(i => i.Source == s);
        var cap = Math.Min(CapBytes, _planRequest?.SpaceBytes ?? long.MaxValue);
        PlanSummary = $"{plan.Items.Count:N0} tracks ({Count(TrackSource.Picked):N0} picked, {Count(TrackSource.Artist):N0} artist, {Count(TrackSource.Random):N0} random) from {albums:N0} albums   ·   {Fmt.Bytes(plan.TotalBytes)} of {Fmt.Bytes(cap)} cap   ·   " +
                      $"{plan.EligibleTracks:N0} eligible, {plan.SkippedAsDuplicates:N0} already on phone   ·   seed {plan.Seed}" +
                      (Count(TrackSource.Artist) > 0 ? $", artist seed {_planRequest?.ArtistSeed}" : "") +
                      (Count(TrackSource.Random) == 0 && plan.TotalBytes < cap ? "\nClick Preview to fill the rest with random tracks, or Start transfer to send just these." : "");
        UpdateWarnings();
    }

    /// <summary>The plan's warnings, plus a reminder when the artist list no longer matches the queue.</summary>
    private void UpdateWarnings()
    {
        if (Plan is not { } plan) return;
        IEnumerable<string> lines = _planNotes.Concat(plan.Warnings);
        if (!_main.Quotas.Where(q => !string.IsNullOrWhiteSpace(q.Artist)).Select(q => new ArtistQuota(q.Artist.Trim(), q.Count)).SequenceEqual(_drawnQuotas))
            lines = lines.Append("The artist list changed — click \"Add artist tracks to queue\" to update the queue.");
        if (_filledWith is { } filled)
        {
            var hasRandom = plan.Items.Any(i => i.Source == TrackSource.Random);
            var genres = Genres.Filter;
            var genresChanged = !filled.Genres.Include.SetEquals(genres.Include) || !filled.Genres.Exclude.SetEquals(genres.Exclude);
            if (hasRandom && (filled.Mode != _main.Settings.Current.Mode || filled.CapGb != CapGb || filled.Length != ActiveLength || genresChanged))
                lines = lines.Append("The random fill settings changed. The queue stays as it is; click Preview to fill it again with the new settings.");
            else if (genresChanged && plan.Items.Any(i => i.Source == TrackSource.Artist))
                lines = lines.Append("The genre filter changed. The queue stays as it is; click \"Add artist tracks to queue\" to choose those tracks again.");
            if (plan.TotalBytes > CapBytes && filled.CapGb != CapGb)
                lines = lines.Append($"The queue ({Fmt.Bytes(plan.TotalBytes)}) is larger than Max data ({Fmt.Bytes(CapBytes)}).");
        }
        PlanWarnings = string.Join("\n", lines);
    }

    /// <summary>Other random tracks; the picked and artist tracks stay.</summary>
    [RelayCommand]
    private Task RerollAsync()
    {
        Seed = Random.Shared.Next(1, 1_000_000);
        return PreviewAsync();
    }

    [RelayCommand]
    private Task PreviewAsync() => BuildPlanAsync(DrawParts.All);

    /// <summary>Reads the phone and makes a new plan.</summary>
    private async Task BuildPlanAsync(DrawParts draw)
    {
        if (IsPlanning || IsRunning) return;
        if (_main.Tracks.Count == 0) { MessageBox.Show("The library is empty. Add folders in Settings and rescan.", "Phone Filler"); return; }
        if (!ReplaceMode && !AddMode)
        {
            MessageBox.Show("Choose what to do with the target folder for this run: Replace or Add.", "Phone Filler");
            return;
        }
        IsPlanning = true;
        var inputs = _inputsVersion;
        PlanSummary = "Reading phone folders…";
        PlanWarnings = "";
        try
        {
            var mode = ReplaceMode ? TargetMode.Replace : TargetMode.Add;
            var capBytes = CapBytes;
            var spaceBytes = long.MaxValue;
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
                spaceBytes = SelectionEngine.EffectiveCap(long.MaxValue, _main.FreeBytes, reserve, mode, target.TotalBytes);
            }
            else
            {
                notes.Add("No phone connected: this preview ignores what is already on the phone and its free space. " +
                          "It can't be started; connect the phone and click Preview again.");
            }

            var fill = new FillSettings(_main.Settings.Current.Mode, CapGb, Genres.Filter, ActiveLength);
            var picked = PickedTracks();
            if (_queue.Paths.Count - picked.Count is > 0 and var missing)
                notes.Add($"{missing:N0} picked track(s) are no longer in the library and won't be sent.");

            var request = new SelectionRequest
            {
                Picked = picked,
                SpaceBytes = spaceBytes,
                ArtistSeed = ArtistSeed,
                Tracks = _removed.Count == 0 ? _main.Tracks : _main.Tracks.Where(t => !_removed.Contains(t.Path)).ToList(),
                TargetRoot = targetRoot,
                CapBytes = capBytes,
                Seed = Seed,
                Mode = AlbumMode ? SelectionMode.Albums : SelectionMode.Tracks,
                Genres = Genres.Filter,
                Length = fill.Length,
                Quotas = _main.Settings.Current.Quotas.ToList(),
                Draw = draw,
                Keep = Plan?.Items ?? [],
                Protected = prot,
                // Add mode: skip what's in the target and never overwrite its files. Replace mode: it gets cleared.
                ExistingTarget = mode == TargetMode.Add ? target : null,
            };
            var plan = await Task.Run(() => SelectionEngine.Plan(request));
            if (inputs != _inputsVersion)
            {
                PlanSummary = "Something changed while the queue was being filled — try again.";
                return;
            }
            var before = Plan?.Items.Select(i => (i.Track.Path, i.Source)) ?? PickedTracks().Select(t => (t.Path, TrackSource.Picked));
            if (!plan.Items.Select(i => (i.Track.Path, i.Source)).SequenceEqual(before))
                PushUndo(draw == DrawParts.Artists ? "add artist tracks" : "fill with artist and random tracks");
            // Random tracks that were only kept still come from the earlier settings.
            if (draw == DrawParts.All || _filledWith == null || !plan.Items.Any(i => i.Source == TrackSource.Random))
                _filledWith = fill;
            _planRequest = request;
            _planNotes = notes;
            _drawnQuotas = request.Quotas;
            _planStamp = new PlanStamp(hardwareId, targetRoot, protectedFolders, mode, phoneIndexed);
            ShowPlan(plan);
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
        if (Plan is not { Items.Count: > 0 } plan || _planStamp is not { } stamp) { MessageBox.Show("Fill the queue first: click Preview, or \"Add artist tracks to queue\".", "Phone Filler"); return; }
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
        _showingRun = true;
        Plan = null;
        _planStamp = null;
        PlanSummary = "Transfer started.";
        PlanWarnings = "";
        TransferOutcome? outcome;
        try
        {
            outcome = await RunJobAsync(jobId);
            // Picks that were on the phone all along are done with too.
            if (outcome is { Status: JobStatus.Completed, Refused: false })
            {
                _removed.Clear();
                _queue.Remove(plan.SkippedPicks.Where(s => s.OnPhone).Select(s => s.Track.Path));
            }
        }
        finally
        {
            _showingRun = false;
            RebuildQueue();
        }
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
    public async Task SendTracksAsync(IReadOnlyList<Track> tracks)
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

    partial void OnIsRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(SendBlockedReason));
        OnPropertyChanged(nameof(CanEditQueue));
        UndoChanged();
    }

    partial void OnIsPreparingSendChanged(bool value) => OnPropertyChanged(nameof(SendBlockedReason));

    // ------------------------------------------------------------------ run a journaled job

    /// <param name="resetTargetChoice">Clear the Replace/Add choice ("ask every run") and the artist list after success.
    /// Library sends use neither, so they leave them alone.</param>
    public async Task<TransferOutcome?> RunJobAsync(long jobId, bool resetTargetChoice = true)
    {
        if (IsRunning || _main.SelectedDevice is not { IsReady: true } d) return null;
        if (_main.Journal.GetJob(jobId) is not { } job) return null;
        _undo.Clear(); // what is sent can't be undone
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
                ? $"{Fmt.Bytes((long)p.BytesPerSecond)}/s over {p.Connection}" + (p.Eta is { } eta ? $"   ·   {Fmt.LongDuration(eta)} left" : "")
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
                // Sent picks leave the queue, also after a resume. Until a job completes they stay: a new Replace run
                // started instead of resuming would delete what was sent and needs them again.
                var sent = await Task.Run(() => _main.Journal.GetItems(jobId).Where(i => i.Status == ItemStatus.Done).Select(i => i.LocalPath).ToList());
                _queue.Remove(sent);
                if (_main.Settings.MediaScanAfterTransfer)
                {
                    try
                    {
                        var r = await engine.RequestMediaScanAsync(engine.Serial ?? d.Serial, job.TargetRoot);
                        AddLog("Asked the phone to scan for new music. " + r);
                    }
                    catch (Exception ex) { AddLog("Media scan request failed: " + ex.Message); }
                }
                // "Ask each run": clear the Replace/Add choice for next time.
                if (resetTargetChoice)
                {
                    ReplaceMode = false;
                    AddMode = false;
                    // The next run starts with an empty artist list too. Jobs from "Send to phone" (always seed 0) didn't
                    // use the list, so resuming one of those leaves it alone.
                    if (job.Seed != 0) ClearArtists();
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
            MinLengthSeconds = c.MinLengthSeconds,
            MaxLengthSeconds = c.MaxLengthSeconds,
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
        Genres.Set(g => include.Contains(g.Key) ? GenreState.Include : exclude.Contains(g.Key) ? GenreState.Exclude : GenreState.Neutral);
        _main.Quotas.Clear();
        foreach (var q in p.Quotas) _main.Quotas.Add(new QuotaItem { Artist = q.Artist, Count = q.Count });
        _main.SaveQuotas();
        AlbumMode = p.Mode == SelectionMode.Albums;
        CapGb = p.CapGb;
        SetLengths(p.MinLengthSeconds, p.MaxLengthSeconds);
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
