using PhoneFiller.Core.Device;
using PhoneFiller.Core.Library;

namespace PhoneFiller.Core.Selection;

public sealed record SkippedFile(string Path, string Reason);

public sealed class QuickSendPlan
{
    public required IReadOnlyList<PlannedItem> Items { get; init; }
    public required IReadOnlyList<SkippedFile> Skipped { get; init; }
    public long TotalBytes => Items.Sum(i => i.Track.Size);
}

/// <summary>
/// Planning for hand-picked sends from the Explorer context menu ("Send to phone" / "Send album to phone"):
/// no randomness or cap. The chosen files go to the target folder, minus whatever is already on the phone.
/// </summary>
public static class QuickSend
{
    /// <summary>Selected files and folders → audio files (folders recursively), de-duplicated, in folder/file order.</summary>
    public static List<string> ExpandPaths(IEnumerable<string> paths, IEnumerable<string> extensions)
    {
        var exts = new HashSet<string>(extensions.Select(e => "." + e.Trim().TrimStart('.')), StringComparer.OrdinalIgnoreCase);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        foreach (var raw in paths)
        {
            var p = raw.Trim().Trim('"');
            if (p.Length == 0) continue;
            if (Directory.Exists(p))
            {
                foreach (var f in Directory.EnumerateFiles(p, "*", options))
                    if (exts.Contains(Path.GetExtension(f))) files.Add(Path.GetFullPath(f));
            }
            else if (File.Exists(p) && exts.Contains(Path.GetExtension(p)))
            {
                files.Add(Path.GetFullPath(p));
            }
        }
        return files
            .OrderBy(f => Path.GetDirectoryName(f), StringComparer.OrdinalIgnoreCase)
            .ThenBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static QuickSendPlan Plan(IEnumerable<Track> tracks, string targetRoot, DeviceIndex protectedFolders, DeviceIndex targetFolder)
    {
        var used = new HashSet<string>(targetFolder.Paths, StringComparer.OrdinalIgnoreCase);
        var items = new List<PlannedItem>();
        var skipped = new List<SkippedFile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in tracks)
        {
            if (!seen.Add(t.Path)) continue;
            if (protectedFolders.Contains(t)) { skipped.Add(new SkippedFile(t.Path, "already in a protected folder")); continue; }
            if (targetFolder.Contains(t)) { skipped.Add(new SkippedFile(t.Path, "already in the destination folder")); continue; }
            items.Add(new PlannedItem(t, SelectionEngine.BuildRemotePath(targetRoot, t, used, protectedFolders.Roots)));
        }
        return new QuickSendPlan { Items = items, Skipped = skipped };
    }
}
