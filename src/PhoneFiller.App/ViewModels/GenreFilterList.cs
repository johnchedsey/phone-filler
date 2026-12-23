using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhoneFiller.Core.Library;

namespace PhoneFiller.App.ViewModels;

public enum GenreState { Neutral, Include, Exclude }

public partial class GenreFacet(string key, string name, int count, Action changed) : ObservableObject
{
    public string Key { get; } = key;
    public string Name { get; } = name;
    public int Count { get; } = count;

    [ObservableProperty] private GenreState _state;

    public string Marker => State switch { GenreState.Include => "✓", GenreState.Exclude => "✕", _ => "" };

    partial void OnStateChanged(GenreState value)
    {
        OnPropertyChanged(nameof(Marker));
        changed();
    }

    /// <summary>Click cycles: neutral → include → exclude → neutral.</summary>
    [RelayCommand]
    private void Cycle() => State = State switch { GenreState.Neutral => GenreState.Include, GenreState.Include => GenreState.Exclude, _ => GenreState.Neutral };
}

/// <summary>
/// One include/exclude genre list (shown by GenreFilterView). The Library and Transfer pages each have their own: the
/// Library's only changes what is shown there, the Transfer page's decides which artist and random tracks are picked.
/// </summary>
/// <param name="load">Reads the saved include and exclude lists.</param>
/// <param name="save">Stores them after a change.</param>
public partial class GenreFilterList(string hint, Func<(List<string> Include, List<string> Exclude)> load, Action<List<string>, List<string>> save)
    : ObservableObject
{
    private readonly ObservableCollection<GenreFacet> _items = [];
    private bool _suppress;

    [ObservableProperty] private string _search = "";
    [ObservableProperty] private ICollectionView? _view;

    public string Hint { get; } = hint;

    /// <summary>Raised after the user (or a profile) changed the filter, not when the library reloads.</summary>
    public event Action? Changed;

    partial void OnSearchChanged(string value) => View?.Refresh();

    /// <summary>Refills the list after a library (re)load, with the saved states.</summary>
    public void Rebuild(IEnumerable<(string Key, string Name, int Count)> genres)
    {
        var (inc, exc) = load();
        var include = inc.Select(GenreUtil.Key).ToHashSet();
        var exclude = exc.Select(GenreUtil.Key).ToHashSet();
        _suppress = true;
        _items.Clear();
        foreach (var (key, name, count) in genres)
            _items.Add(new GenreFacet(key, name, count, OnStateChanged)
            {
                State = include.Contains(key) ? GenreState.Include : exclude.Contains(key) ? GenreState.Exclude : GenreState.Neutral,
            });
        _suppress = false;
        View ??= new ListCollectionView(_items)
        {
            Filter = o => Search.Length == 0 || ((GenreFacet)o).Name.Contains(Search, StringComparison.OrdinalIgnoreCase),
        };
        OnPropertyChanged(nameof(Summary));
    }

    /// <summary>Sets several genre states with one change event. Null leaves a genre as it is.</summary>
    public void Set(Func<GenreFacet, GenreState?> change)
    {
        _suppress = true;
        foreach (var g in _items)
            if (change(g) is { } s) g.State = s;
        _suppress = false;
        OnStateChanged();
    }

    [RelayCommand]
    private void Clear() => Set(_ => GenreState.Neutral);

    private void OnStateChanged()
    {
        if (_suppress) return;
        save(Keys(GenreState.Include), Keys(GenreState.Exclude));
        OnPropertyChanged(nameof(Summary));
        Changed?.Invoke();
    }

    private List<string> Keys(GenreState state) => _items.Where(g => g.State == state).Select(g => g.Key).ToList();

    public GenreFilter Filter
    {
        get
        {
            var (include, exclude) = load();
            return GenreFilter.From(include, exclude);
        }
    }

    public string Summary
    {
        get
        {
            var inc = _items.Where(g => g.State == GenreState.Include).Select(g => g.Name).ToList();
            var exc = _items.Where(g => g.State == GenreState.Exclude).Select(g => g.Name).ToList();
            if (inc.Count == 0 && exc.Count == 0) return "All genres";
            var parts = new List<string>();
            if (inc.Count > 0) parts.Add("Only: " + string.Join(", ", inc));
            if (exc.Count > 0) parts.Add("Excluding: " + string.Join(", ", exc));
            return string.Join("   ·   ", parts);
        }
    }
}
