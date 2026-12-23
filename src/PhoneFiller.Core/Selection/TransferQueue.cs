using System.Text.Json;

namespace PhoneFiller.Core.Selection;

/// <summary>
/// The tracks the user picked by hand for the next transfer: PC paths, in the order they were added, without
/// duplicates. Saved on every change, so the picks survive a restart.
/// </summary>
public sealed class TransferQueue
{
    private readonly string _file;
    private readonly List<string> _paths = [];
    private readonly HashSet<string> _set = new(StringComparer.OrdinalIgnoreCase);

    public TransferQueue(string file)
    {
        _file = file;
        Load();
    }

    public IReadOnlyList<string> Paths => _paths;

    /// <summary>Raised after the picks changed (and were saved).</summary>
    public event Action? Changed;

    /// <summary>Appends the paths that aren't queued yet; returns how many that were.</summary>
    public int Add(IEnumerable<string> paths)
    {
        var before = _paths.Count;
        foreach (var p in paths)
            if (_set.Add(p)) _paths.Add(p);
        var added = _paths.Count - before;
        if (added > 0) SaveAndNotify();
        return added;
    }

    public int Remove(IEnumerable<string> paths)
    {
        var gone = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        var removed = _paths.RemoveAll(gone.Contains);
        if (removed == 0) return 0;
        _set.ExceptWith(gone);
        SaveAndNotify();
        return removed;
    }

    /// <summary>Sets the whole list (undo).</summary>
    public void Set(IReadOnlyList<string> paths)
    {
        if (paths.SequenceEqual(_paths, StringComparer.OrdinalIgnoreCase)) return;
        _paths.Clear();
        _set.Clear();
        foreach (var p in paths)
            if (_set.Add(p)) _paths.Add(p);
        SaveAndNotify();
    }

    public void Clear() => Remove(_paths.ToList());

    private void Load()
    {
        if (!File.Exists(_file)) return;
        try
        {
            foreach (var p in JsonSerializer.Deserialize<List<string?>>(File.ReadAllBytes(_file)) ?? [])
                if (!string.IsNullOrWhiteSpace(p) && _set.Add(p)) _paths.Add(p);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // Only a list of picks: start empty rather than refuse to run, but keep the file for a look.
            AppLog.Write("The transfer queue could not be read: " + ex.Message);
            try { File.Copy(_file, _file + ".bad", overwrite: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* nothing more to do */ }
        }
    }

    private void SaveAndNotify()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var tmp = _file + ".tmp";
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(_paths));
            File.Move(tmp, _file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Write("Saving the transfer queue failed (the next change retries): " + ex.Message);
        }
        Changed?.Invoke();
    }
}
