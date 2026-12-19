using PhoneFiller.Core.Library;

namespace PhoneFiller.Core.Device;

/// <summary>
/// What is already in a phone folder, keyed for duplicate detection:
/// primary = filename + size (files were copied from this library), fallback = normalized artist|title from the path.
/// </summary>
public sealed class DeviceIndex
{
    private readonly HashSet<string> _nameSize = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _artistTitle = new(StringComparer.Ordinal);

    public static DeviceIndex Empty { get; } = new("", []);

    public string Root { get; }
    public int FileCount { get; }
    public long TotalBytes { get; }
    /// <summary>All existing remote paths (normalized), so new files never overwrite one by accident.</summary>
    public HashSet<string> Paths { get; } = new(StringComparer.OrdinalIgnoreCase);

    public DeviceIndex(string root, IEnumerable<RemoteEntry> files)
    {
        Root = RemotePath.Normalize(root);
        foreach (var f in files)
        {
            if (f.IsDirectory) continue;
            FileCount++;
            TotalBytes += f.Size;
            Paths.Add(RemotePath.Normalize(f.FullPath));
            _nameSize.Add(NameSizeKey(f.Name, f.Size));
            foreach (var k in PathKeys(f.FullPath)) _artistTitle.Add(k);
        }
    }

    public bool Contains(Track t)
    {
        if (_nameSize.Contains(NameSizeKey(t.FileName, t.Size))) return true;
        if (_artistTitle.Count == 0) return false;
        var k1 = PathTags.ArtistTitleKey(t.Artist, t.Title);
        if (k1 != null && _artistTitle.Contains(k1)) return true;
        var k2 = PathTags.ArtistTitleKey(t.AlbumArtist, t.Title);
        return k2 != null && _artistTitle.Contains(k2);
    }

    private static string NameSizeKey(string name, long size) => name + "|" + size;

    /// <summary>Guesses artist|title keys from ".../Artist/Album/NN - Title.ext" and "Artist - Title.ext".</summary>
    private IEnumerable<string> PathKeys(string fullPath)
    {
        var rel = RemotePath.Normalize(fullPath);
        if (Root.Length > 0 && rel.StartsWith(Root + "/", StringComparison.OrdinalIgnoreCase)) rel = rel[(Root.Length + 1)..];
        var segs = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segs.Length == 0) yield break;
        var stem = Path.GetFileNameWithoutExtension(segs[^1]);
        var title = PathTags.StripTrackNumber(stem);

        if (segs.Length >= 3 && PathTags.ArtistTitleKey(segs[^3], title) is { } k1) yield return k1;

        var dash = title.IndexOf(" - ", StringComparison.Ordinal);
        if (dash > 0 && PathTags.ArtistTitleKey(title[..dash], title[(dash + 3)..]) is { } k2) yield return k2;
    }
}
