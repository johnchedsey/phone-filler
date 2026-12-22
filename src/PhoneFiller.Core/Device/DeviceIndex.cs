using System.Text.RegularExpressions;
using PhoneFiller.Core.Library;

namespace PhoneFiller.Core.Device;

/// <summary>
/// What is already in a phone folder, keyed for duplicate detection:
/// primary = filename + size (files were copied from this library), fallback = normalized artist|title from the path.
/// </summary>
public sealed partial class DeviceIndex
{
    private readonly HashSet<string> _nameSize = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _artistTitle = new(StringComparer.Ordinal);

    public static DeviceIndex Empty { get; } = new("", []);

    /// <summary>The first (or only) root; path keys are taken relative to whichever root holds the file.</summary>
    public string Root => Roots.Count > 0 ? Roots[0] : "";
    public IReadOnlyList<string> Roots { get; }
    public int FileCount { get; }
    public long TotalBytes { get; }
    /// <summary>All existing remote paths (normalized, composed accents like planned paths), so new files never overwrite one by accident.</summary>
    public HashSet<string> Paths { get; } = new(StringComparer.OrdinalIgnoreCase);

    public DeviceIndex(string root, IEnumerable<RemoteEntry> files, IEnumerable<string>? exclude = null)
        : this(string.IsNullOrEmpty(root) ? [] : [root], files, exclude) { }

    /// <param name="exclude">Folders whose files are left out (e.g. protected folders nested in the target).</param>
    public DeviceIndex(IEnumerable<string> roots, IEnumerable<RemoteEntry> files, IEnumerable<string>? exclude = null)
    {
        Roots = roots.Where(r => !string.IsNullOrWhiteSpace(r)).Select(RemotePath.Normalize)
                     .OrderByDescending(r => r.Length).ToList();
        var ex = exclude?.Where(e => !string.IsNullOrWhiteSpace(e)).ToList();
        foreach (var f in files)
        {
            if (f.IsDirectory) continue;
            if (ex is { Count: > 0 } && ProtectedPaths.IsProtected(f.FullPath, ex)) continue;
            FileCount++;
            TotalBytes += f.Size;
            Paths.Add(RemotePath.Compose(RemotePath.Normalize(f.FullPath)));
            _nameSize.Add(NameSizeKey(f.Name, f.Size));
            // "Song (2).mp3" may be our copy of a second "Song.mp3" (SelectionEngine.BuildRemotePath numbers clashing
            // names). The size still has to match, so the first "Song.mp3" isn't mistaken for it.
            if (CopyNumber().Replace(f.Name, "") is var original && original != f.Name)
                _nameSize.Add(NameSizeKey(original, f.Size));
            foreach (var k in PathKeys(f.FullPath)) _artistTitle.Add(k);
        }
    }

    /// <summary>
    /// Indexes the target and the protected folders. Protected folders nested in the target are taken from the
    /// target's listing (one <c>find</c> instead of two) and are left out of the target index, so in Replace mode the
    /// space they use isn't counted as freed.
    /// </summary>
    public static async Task<(DeviceIndex Protected, DeviceIndex Target)> LoadAsync(IDeviceClient device, string serial,
        string target, IReadOnlyCollection<string> protectedFolders, CancellationToken ct = default)
    {
        var prot = protectedFolders.Where(p => !string.IsNullOrWhiteSpace(p)).Select(RemotePath.Normalize).ToList();
        var targetFiles = await device.ListFilesRecursiveAsync(serial, target, ct);
        var protFiles = targetFiles.Where(f => ProtectedPaths.IsProtected(f.FullPath, prot)).ToList();
        foreach (var p in prot.Where(p => !RemotePath.IsSameOrInside(p, target)))
            protFiles.AddRange(await device.ListFilesRecursiveAsync(serial, p, ct));
        return (prot.Count == 0 ? Empty : new DeviceIndex(prot, protFiles), new DeviceIndex(target, targetFiles, exclude: prot));
    }

    public bool Contains(Track t)
    {
        if (_nameSize.Contains(NameSizeKey(t.FileName, t.Size))) return true;
        // A very long name was shortened when it was sent.
        if (_nameSize.Count > 0 && _nameSize.Contains(NameSizeKey(RemotePath.SanitizeSegment(t.FileName), t.Size))) return true;
        if (_artistTitle.Count == 0) return false;
        var k1 = PathTags.ArtistTitleKey(t.Artist, t.Title);
        if (k1 != null && _artistTitle.Contains(k1)) return true;
        var k2 = PathTags.ArtistTitleKey(t.AlbumArtist, t.Title);
        return k2 != null && _artistTitle.Contains(k2);
    }

    /// <summary>The " (2)" before the extension of a numbered copy.</summary>
    [GeneratedRegex(@"(?<=\S) \(\d+\)(?=(\.[^.]*)?$)")]
    private static partial Regex CopyNumber();

    private static string NameSizeKey(string name, long size) => RemotePath.Compose(name) + "|" + size;

    /// <summary>Guesses artist|title keys from ".../Artist/Album/NN - Title.ext" and "Artist - Title.ext".</summary>
    private IEnumerable<string> PathKeys(string fullPath)
    {
        var rel = RemotePath.Normalize(fullPath);
        foreach (var root in Roots) // longest first, so a nested root wins
            if (rel.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase)) { rel = rel[(root.Length + 1)..]; break; }
        var segs = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segs.Length == 0) yield break;
        var stem = Path.GetFileNameWithoutExtension(segs[^1]);
        // Both the stripped and the whole name: "21 Guns.mp3" may be track 21 "Guns" or the song "21 Guns".
        foreach (var title in new[] { PathTags.StripTrackNumber(stem), stem.Trim() }.Distinct())
        {
            if (segs.Length >= 3 && PathTags.ArtistTitleKey(segs[^3], title) is { } k1) yield return k1;

            var dash = title.IndexOf(" - ", StringComparison.Ordinal);
            if (dash > 0 && PathTags.ArtistTitleKey(title[..dash], title[(dash + 3)..]) is { } k2) yield return k2;
        }
    }
}
