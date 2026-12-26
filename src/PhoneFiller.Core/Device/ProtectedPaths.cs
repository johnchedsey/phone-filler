namespace PhoneFiller.Core.Device;

/// <summary>Path rules for a set of protected folders (all comparisons go through <see cref="RemotePath"/>).</summary>
public static class ProtectedPaths
{
    /// <summary>
    /// Ignores spaces around each name. Settings saved before v0.11 lost a space at the end of a folder name, so "Keep"
    /// may stand for the phone's "Keep ". Protecting both is the safe reading.
    /// </summary>
    private static string Loose(string path) => string.Join('/', RemotePath.Normalize(path).Split('/').Select(s => s.Trim()));

    private static IEnumerable<string> Valid(IEnumerable<string>? folders) =>
        (folders ?? []).Where(f => !string.IsNullOrWhiteSpace(f));

    /// <summary>The protected folder that <paramref name="path"/> is, or is inside; null if none.</summary>
    public static string? Covering(string path, IEnumerable<string>? folders) =>
        Valid(folders).FirstOrDefault(p => RemotePath.IsSameOrInside(Loose(path), Loose(p)));

    public static bool IsProtected(string path, IEnumerable<string>? folders) => Covering(path, folders) != null;

    /// <summary>True if some protected folder lies strictly inside <paramref name="folder"/> (deleting it would delete that one).</summary>
    public static bool ContainsProtected(string folder, IEnumerable<string>? folders) =>
        Valid(folders).Any(p => RemotePath.IsSameOrInside(Loose(p), Loose(folder)) && !RemotePath.IsSame(Loose(p), Loose(folder)));

    /// <summary>The protected folders that are inside (or equal to) <paramref name="folder"/>.</summary>
    public static IReadOnlyList<string> Inside(string folder, IEnumerable<string>? folders) =>
        Valid(folders).Where(p => RemotePath.IsSameOrInside(Loose(p), Loose(folder))).ToList();

    // ------------------------------------------------------------------ unlocked files and folders
    // Files and folders inside a protected folder that the user may change by hand on the Phone page. Only PhoneFileManager and its
    // guard ask about them; to Replace, transfers and duplicate detection they are as protected as the rest.

    /// <summary>
    /// The protected folder that keeps <paramref name="path"/> from being changed by hand; null if none does, or if the
    /// path was unlocked, by itself or with a folder around it. A protected folder nested in an unlocked one still locks its own contents.
    /// Unlocked paths match by their exact name, unlike protected ones: unlocking "Live" must not open "Live ".
    /// </summary>
    public static string? Locking(string path, IEnumerable<string>? folders, IEnumerable<string>? unlocked)
    {
        var open = Valid(unlocked).Where(u => RemotePath.IsSameOrInside(path, u)).ToList();
        return Valid(folders).FirstOrDefault(p =>
            RemotePath.IsSameOrInside(Loose(path), Loose(p)) && !open.Any(u => IsStrictlyInside(u, p)));
    }

    /// <summary>The unlocked file or folder that <paramref name="path"/> is, or is inside; null if none.</summary>
    public static string? UnlockedBy(string path, IEnumerable<string>? unlocked) =>
        Valid(unlocked).FirstOrDefault(u => RemotePath.IsSameOrInside(path, u));

    /// <summary>True if an unlocked file or folder lies strictly inside <paramref name="folder"/>.</summary>
    public static bool ContainsUnlocked(string folder, IEnumerable<string>? unlocked) =>
        Valid(unlocked).Any(u => RemotePath.IsSameOrInside(u, folder) && !RemotePath.IsSame(u, folder));

    private static bool IsStrictlyInside(string path, string folder) =>
        RemotePath.IsSameOrInside(Loose(path), Loose(folder)) && !RemotePath.IsSame(Loose(path), Loose(folder));

    /// <summary>The list with <paramref name="added"/> unlocked too. What is inside an unlocked folder isn't listed separately.</summary>
    public static IReadOnlyList<string> Unlock(IEnumerable<string>? unlocked, IEnumerable<string> added)
    {
        var list = Valid(unlocked).ToList();
        foreach (var folder in added.Select(RemotePath.Normalize))
        {
            if (UnlockedBy(folder, list) != null) continue;
            list.RemoveAll(u => RemotePath.IsSameOrInside(u, folder));
            list.Add(folder);
        }
        return list;
    }

    /// <summary>The unlocked files and folders that still lie inside a protected one (after a change to the protected folders).</summary>
    public static IReadOnlyList<string> StillUnlocked(IEnumerable<string>? unlocked, IReadOnlyCollection<string> folders) =>
        Valid(unlocked).Where(u => Valid(folders).Any(p => IsStrictlyInside(u, p))).ToList();

    /// <summary>
    /// The unlocked files and folders after some were deleted or moved away: those are forgotten, so a later one with the
    /// same name starts out locked.
    /// </summary>
    public static IReadOnlyList<string> UnlockedAfterRemoval(IEnumerable<string>? unlocked, IReadOnlyCollection<string> gone) =>
        Valid(unlocked).Where(u => !gone.Any(g => RemotePath.IsSameOrInside(u, g))).ToList();

    /// <summary>The unlocked files and folders after a rename: what was unlocked stays so under its new name.</summary>
    public static IReadOnlyList<string> UnlockedAfterRename(IEnumerable<string>? unlocked, string from, string to) =>
        Valid(unlocked).Where(u => RemotePath.IsSame(u, from) || !RemotePath.IsSameOrInside(u, from))
                       .Select(u => RemotePath.IsSame(u, from) ? RemotePath.Normalize(to) : u).ToList();
}
