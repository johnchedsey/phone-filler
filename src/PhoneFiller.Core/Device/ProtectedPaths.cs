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
}
