using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhoneFiller.Core;
using PhoneFiller.Core.Library;

namespace PhoneFiller.App.ViewModels;

public sealed record ArtistFacet(string Name, int Albums, int Tracks)
{
    public string Counts => $"{Wording.Count(Albums, "album")} · {Wording.Count(Tracks, "song")}";
    public override string ToString() => Name;
}

public sealed record AlbumFacet(string Key, string Name, int Year, int Tracks)
{
    public string Display => Year > 0 ? $"{Name} ({Year})" : Name;
}

public sealed record SortKey(string Member, ListSortDirection Direction);

public partial class LibraryViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly DispatcherTimer _debounce;
    private List<ArtistFacet> _allArtists = [];
    private CancellationTokenSource? _scanCts;

    public static IReadOnlyList<string> GroupOptions { get; } = ["None", "Album artist", "Album", "Genre", "Year", "Format"];

    public LibraryViewModel(MainViewModel main)
    {
        _main = main;
        _debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _debounce.Tick += (_, _) => { _debounce.Stop(); Refresh(); };
        Genres = new GenreFilterList(
            "Click once to show only that genre (✓), or twice to hide it (✕). This doesn't affect transfers.",
            () => (main.Settings.LibraryIncludeGenres, main.Settings.LibraryExcludeGenres),
            (include, exclude) =>
            {
                main.Settings.LibraryIncludeGenres = include;
                main.Settings.LibraryExcludeGenres = exclude;
                main.SaveSettings();
            });
        Genres.Changed += Refresh;
    }

    /// <summary>This page's own genre filter; it doesn't affect transfers.</summary>
    public GenreFilterList Genres { get; }

    /// <summary>Grid columns the user hid (keys are the columns' sort fields); the view applies them.</summary>
    public IReadOnlyCollection<string> HiddenColumns => _main.Settings.HiddenLibraryColumns;
    /// <summary>For the "Send to phone" progress strip under the grid.</summary>
    public TransferViewModel Transfer => _main.Transfer;

    public void SaveHiddenColumns(IEnumerable<string> keys)
    {
        _main.Settings.HiddenLibraryColumns = keys.ToList();
        _main.SaveSettings();
    }

    [ObservableProperty] private ListCollectionView? _rows;
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private string _artistFilter = "";
    [ObservableProperty] private IReadOnlyList<ArtistFacet> _artists = [];
    [ObservableProperty] private ArtistFacet? _selectedArtist;
    [ObservableProperty] private IReadOnlyList<AlbumFacet> _albums = [];
    [ObservableProperty] private AlbumFacet? _selectedAlbum;
    [ObservableProperty] private string _groupBy = "None";
    [ObservableProperty] private string _status = "Library not loaded";
    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private double _scanPercent;
    [ObservableProperty] private string _scanText = "";

    /// <summary>Active sort, most significant first. Default: Album artist → Year → Album → Disc/Track.</summary>
    public List<SortKey> Sort { get; } =
    [
        new("AlbumArtist", ListSortDirection.Ascending),
        new("Year", ListSortDirection.Ascending),
        new("Album", ListSortDirection.Ascending),
        new("DiscTrack", ListSortDirection.Ascending),
    ];

    public void OnLibraryLoaded()
    {
        var byArtist = _main.Tracks.GroupBy(t => t.ListArtist, StringComparer.OrdinalIgnoreCase);
        _allArtists = byArtist
            .Select(g => new ArtistFacet(g.First().ListArtist, g.Select(t => t.AlbumKey).Distinct().Count(), g.Count()))
            .OrderBy(a => SortName(a.Name), StringComparer.OrdinalIgnoreCase)
            .ToList();
        // Automatic reloads must not lose the user's place: keep artist/album selection (search, sort, genres live elsewhere).
        var artistName = SelectedArtist?.Name;
        var albumKey = SelectedAlbum?.Key;
        FilterArtists();
        _suppressRefresh = true; // restoring artist and album would each refresh; refresh once at the end instead
        try
        {
            if (artistName != null)
            {
                SelectedArtist = _allArtists.FirstOrDefault(a => a.Name.Equals(artistName, StringComparison.OrdinalIgnoreCase));
                if (albumKey != null) SelectedAlbum = Albums.FirstOrDefault(a => a.Key == albumKey);
            }
        }
        finally { _suppressRefresh = false; }
        Refresh();
    }

    // ------------------------------------------------------------------ automatic updates (LibraryService)

    [ObservableProperty] private string _watchStatus = "";
    [ObservableProperty] private string _autoUpdateText = "";
    private ScanResult? _lastAuto;
    private DateTime _lastAutoAt;
    private DispatcherTimer? _ageTimer;

    public void OnAutoUpdate(ScanResult r)
    {
        _lastAuto = r;
        _lastAutoAt = DateTime.Now;
        if (_ageTimer == null)
        {
            _ageTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
            _ageTimer.Tick += (_, _) => UpdateAutoUpdateText();
            _ageTimer.Start();
        }
        UpdateAutoUpdateText();
    }

    private void UpdateAutoUpdateText()
    {
        if (_lastAuto is not { } r) return;
        var age = DateTime.Now - _lastAutoAt;
        var when = age.TotalMinutes < 1 ? "just now" : age.TotalHours < 1 ? $"{(int)age.TotalMinutes} min ago" : age.TotalDays < 1 ? $"{(int)age.TotalHours} h ago" : _lastAutoAt.ToString("g");
        var parts = new List<string>();
        if (r.Added > 0) parts.Add($"{r.Added:N0} added");
        if (r.Updated > 0) parts.Add($"{r.Updated:N0} changed");
        if (r.Removed > 0) parts.Add($"{r.Removed:N0} removed");
        AutoUpdateText = $"·  Updated {when}: {string.Join(", ", parts)}";
    }

    /// <summary>Progress of any full scan (catch-up, periodic, manual); null when it ends.</summary>
    public void OnFullScanProgress(ScanProgress? p)
    {
        IsScanning = p != null;
        if (p == null)
        {
            ScanPercent = 0;
            // Background scans leave no "Done: n / n" behind (the status line reports what changed). A manual rescan's
            // summary is kept: it overwrites ScanText itself, which clears the flag.
            if (_scanTextIsProgress) ScanText = "";
            _scanTextIsProgress = false;
            return;
        }
        ScanPercent = p.Total > 0 ? 100.0 * p.Done / p.Total : 0;
        ScanText = p.Total > 0 ? $"{p.Phase}: {p.Done:N0} of {p.Total:N0}" : $"{p.Phase}: {Wording.Count(p.Done, "file")}";
        _scanTextIsProgress = true;
    }

    private bool _scanTextIsProgress;

    partial void OnScanTextChanged(string value) => _scanTextIsProgress = false; // progress writes set it again right after

    /// <summary>"The Beatles" sorts under B.</summary>
    private static string SortName(string s) => s.StartsWith("The ", StringComparison.OrdinalIgnoreCase) ? s[4..] : s;

    partial void OnSearchTextChanged(string value) { _debounce.Stop(); _debounce.Start(); }
    partial void OnArtistFilterChanged(string value) => FilterArtists();
    partial void OnGroupByChanged(string value) => Refresh();
    partial void OnSelectedAlbumChanged(AlbumFacet? value) => Refresh();

    partial void OnSelectedArtistChanged(ArtistFacet? value)
    {
        Albums = value == null ? [] : _main.Tracks.Where(t => IsBy(t, value.Name))
            .GroupBy(t => t.AlbumKey)
            .Select(g => new AlbumFacet(g.Key, g.First().Album, g.Max(t => t.Year), g.Count()))
            .OrderBy(a => a.Year).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        SelectedAlbum = null;
        Refresh();
    }

    private static bool IsBy(Track t, string artist) => t.ListArtist.Equals(artist, StringComparison.OrdinalIgnoreCase);

    private void FilterArtists()
    {
        var f = ArtistFilter.Trim();
        Artists = f.Length == 0 ? _allArtists : _allArtists.Where(a => a.Name.Contains(f, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    [RelayCommand]
    private void ClearFilters()
    {
        SelectedArtist = null;
        ArtistFilter = "";
        SearchText = "";
        GroupBy = "None";
        Refresh();
    }

    // ------------------------------------------------------------------ filter + sort

    public void ApplySort(string member, ListSortDirection direction, bool addToExisting)
    {
        if (!addToExisting) Sort.Clear();
        Sort.RemoveAll(s => s.Member == member);
        Sort.Add(new SortKey(member, direction));
        Refresh();
    }

    private bool _suppressRefresh;
    private int _refreshVersion;

    /// <summary>
    /// Re-filters and re-sorts the grid. The filter and multi-key sort over 50k+ tracks run off the UI thread; if
    /// another refresh starts meanwhile, only the newest result is shown.
    /// </summary>
    public void Refresh()
    {
        if (_suppressRefresh) return;
        _ = RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        var version = ++_refreshVersion;
        var genre = Genres.Filter;
        var tokens = SearchText.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var artist = SelectedArtist?.Name;
        var album = SelectedAlbum?.Key;
        var tracks = _main.Tracks; // replaced on reload, never mutated
        var sortKeys = Sort.ToList();

        List<Track> sorted;
        long bytes = 0, ms = 0;
        try
        {
            (sorted, bytes, ms) = await Task.Run(() =>
            {
                IEnumerable<Track> q = tracks;
                if (!genre.IsEmpty) q = q.Where(t => genre.Passes(t.GenreKeys));
                if (artist != null) q = q.Where(t => IsBy(t, artist));
                if (album != null) q = q.Where(t => t.AlbumKey == album);
                if (tokens.Length > 0) q = q.Where(t => tokens.All(t.SearchText.Contains));
                var list = ApplySortKeys(q, sortKeys).ToList();
                long b = 0, d = 0;
                foreach (var t in list) { b += t.Size; d += t.DurationMs; }
                return (list, b, d);
            });
        }
        catch (Exception ex)
        {
            AppLog.Error("Library refresh", ex);
            return;
        }
        if (version != _refreshVersion) return; // a newer refresh is on its way

        var view = new ListCollectionView(sorted);
        var groupProp = GroupBy switch
        {
            "Album artist" => nameof(Track.EffectiveAlbumArtist),
            "Album" => nameof(Track.Album),
            "Genre" => nameof(Track.Genre),
            "Year" => nameof(Track.Year),
            "Format" => nameof(Track.Format),
            _ => null,
        };
        if (groupProp != null) view.GroupDescriptions.Add(new PropertyGroupDescription(groupProp));
        Rows = view;

        Status = tracks.Count == 0
            ? "Your library is empty. Add your music folders in Settings to get started."
            : $"{sorted.Count:N0} of {Wording.Count(tracks.Count, "song")}   ·   {Fmt.Bytes(bytes)}   ·   {Fmt.LongDuration(TimeSpan.FromMilliseconds(ms))}";
    }

    private static IEnumerable<Track> ApplySortKeys(IEnumerable<Track> q, IReadOnlyList<SortKey> keys)
    {
        IOrderedEnumerable<Track>? o = null;
        foreach (var s in keys)
        {
            if (s.Member == "DiscTrack")
            {
                o = Then(o, q, t => t.Disc, s.Direction);
                o = Then(o, q, t => t.TrackNo, s.Direction);
                continue;
            }
            o = s.Member switch
            {
                "Artist" => ThenStr(o, q, t => SortName(t.Artist), s.Direction),
                "AlbumArtist" => ThenStr(o, q, t => SortName(t.EffectiveAlbumArtist), s.Direction),
                "Album" => ThenStr(o, q, t => t.Album, s.Direction),
                "Title" => ThenStr(o, q, t => t.Title, s.Direction),
                "Genre" => ThenStr(o, q, t => t.Genre, s.Direction),
                "Format" => ThenStr(o, q, t => t.Format, s.Direction),
                "Path" => ThenStr(o, q, t => t.Path, s.Direction),
                "Year" => Then(o, q, t => t.Year, s.Direction),
                "Duration" => Then(o, q, t => t.DurationMs, s.Direction),
                "Bitrate" => Then(o, q, t => t.Bitrate, s.Direction),
                "Size" => Then(o, q, t => t.Size, s.Direction),
                "DateAdded" => Then(o, q, t => t.DateAdded, s.Direction),
                _ => o,
            };
        }
        return o ?? q;
    }

    private static IOrderedEnumerable<Track> Then<TKey>(IOrderedEnumerable<Track>? o, IEnumerable<Track> q, Func<Track, TKey> key, ListSortDirection d) =>
        o == null
            ? (d == ListSortDirection.Ascending ? q.OrderBy(key) : q.OrderByDescending(key))
            : (d == ListSortDirection.Ascending ? o.ThenBy(key) : o.ThenByDescending(key));

    private static IOrderedEnumerable<Track> ThenStr(IOrderedEnumerable<Track>? o, IEnumerable<Track> q, Func<Track, string> key, ListSortDirection d) =>
        o == null
            ? (d == ListSortDirection.Ascending ? q.OrderBy(key, StringComparer.OrdinalIgnoreCase) : q.OrderByDescending(key, StringComparer.OrdinalIgnoreCase))
            : (d == ListSortDirection.Ascending ? o.ThenBy(key, StringComparer.OrdinalIgnoreCase) : o.ThenByDescending(key, StringComparer.OrdinalIgnoreCase));

    // ------------------------------------------------------------------ context menu

    [RelayCommand]
    private void AddQuota(Track? t)
    {
        if (t == null) return;
        _main.AddQuota(t.Artist.Length > 0 ? t.Artist : t.EffectiveAlbumArtist);
        _main.Transfer.Notify($"Added {t.Artist} to the artist list. You can change the number of songs on the Transfer page.");
    }

    /// <summary>Right-click → Send to phone: the selected tracks go to the target folder (Add only, duplicates skipped).</summary>
    [RelayCommand]
    private Task SendToPhoneAsync(System.Collections.IList? selected) =>
        selected == null ? Task.CompletedTask : _main.Transfer.SendTracksAsync(selected.OfType<Track>().ToList());

    /// <summary>Right-click → Add to transfer queue: works without a phone; the tracks are queued in the grid's order.</summary>
    [RelayCommand]
    private void AddToQueue(System.Collections.IList? selected)
    {
        if (selected == null) return;
        var tracks = selected.OfType<Track>().ToList(); // in the order they were clicked
        if (tracks.Count > 1 && Rows != null)
        {
            var set = tracks.ToHashSet();
            tracks = Rows.OfType<Track>().Where(set.Contains).ToList();
        }
        _main.Transfer.AddToQueue(tracks);
    }

    [RelayCommand]
    private void ExcludeGenre(Track? t)
    {
        if (t == null) return;
        var keys = t.GenreKeys.ToHashSet();
        Genres.Set(g => keys.Contains(g.Key) ? GenreState.Exclude : null);
    }

    [RelayCommand]
    private void IncludeOnlyGenre(Track? t)
    {
        if (t == null) return;
        var keys = t.GenreKeys.ToHashSet();
        Genres.Set(g => keys.Contains(g.Key) ? GenreState.Include : GenreState.Neutral);
    }

    [RelayCommand]
    private void ShowArtist(Track? t)
    {
        if (t == null) return;
        ArtistFilter = "";
        SelectedArtist = _allArtists.FirstOrDefault(a => a.Name.Equals(t.ListArtist, StringComparison.OrdinalIgnoreCase));
    }

    [RelayCommand]
    private void OpenFolder(Track? t)
    {
        if (t == null || !File.Exists(t.Path)) return;
        System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{t.Path}\"");
    }

    // ------------------------------------------------------------------ scan

    [RelayCommand]
    private async Task RescanAsync()
    {
        // Any full scan (manual or automatic) can be stopped with the same button.
        if (IsScanning) { _main.LibraryService.CancelFullScan(); return; }
        if (_main.Settings.LibraryRoots.Count == 0)
        {
            MessageBox.Show("Add a music folder in Settings first.", "Phone Filler");
            _main.SelectedTab = 3;
            return;
        }
        _scanCts = new CancellationTokenSource();
        try
        {
            // Progress and the reload after changes arrive through LibraryService events.
            var r = await _main.LibraryService.RescanAllAsync(null, _scanCts.Token);
            if (r == null)
            {
                ScanText = "Scan stopped. What was found so far is saved.";
                await _main.ReloadLibraryAsync();
                return;
            }
            var parts = new List<string>();
            if (r.Added > 0) parts.Add($"{r.Added:N0} added");
            if (r.Updated > 0) parts.Add($"{r.Updated:N0} changed");
            if (r.Removed > 0) parts.Add($"{r.Removed:N0} removed");
            ScanText = (parts.Count == 0 ? "Your library is up to date." : $"Library updated: {string.Join(", ", parts)}.") +
                       (r.Failed > 0 ? $" Couldn't read tags in {Wording.Count(r.Failed, "file")}." : "");
        }
        catch (Exception ex)
        {
            ScanText = "Couldn't scan the library: " + ex.Message;
        }
    }
}
