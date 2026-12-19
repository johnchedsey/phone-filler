namespace PhoneFiller.Core.Device;

/// <summary>Path rules for a set of protected folders (all comparisons go through <see cref="RemotePath"/>).</summary>
public static class ProtectedPaths
{
    private static IEnumerable<string> Valid(IEnumerable<string>? folders) =>
        (folders ?? []).Where(f => !string.IsNullOrWhiteSpace(f));

    /// <summary>The protected folder that <paramref name="path"/> is, or is inside; null if none.</summary>
    public static string? Covering(string path, IEnumerable<string>? folders) =>
        Valid(folders).FirstOrDefault(p => RemotePath.IsSameOrInside(path, p));

    public static bool IsProtected(string path, IEnumerable<string>? folders) => Covering(path, folders) != null;

    /// <summary>True if some protected folder lies strictly inside <paramref name="folder"/> (deleting it would delete that one).</summary>
    public static bool ContainsProtected(string folder, IEnumerable<string>? folders) =>
        Valid(folders).Any(p => RemotePath.IsSameOrInside(p, folder) &&
                                !RemotePath.Normalize(p).Equals(RemotePath.Normalize(folder), StringComparison.OrdinalIgnoreCase));

    /// <summary>The protected folders that are inside (or equal to) <paramref name="folder"/>.</summary>
    public static IReadOnlyList<string> Inside(string folder, IEnumerable<string>? folders) =>
        Valid(folders).Where(p => RemotePath.IsSameOrInside(p, folder)).ToList();
}
