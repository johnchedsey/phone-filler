using System.Text;

namespace PhoneFiller.Core.Device;

/// <summary>Path rules for the phone side (always '/'-separated, case-insensitive on Android shared storage).</summary>
public static class RemotePath
{
    public const string InternalStorage = "/storage/emulated/0";
    private const int MaxSegment = 120;
    /// <summary>Android allows 255 UTF-8 bytes per name; this leaves room for " (2)" and ".partial".</summary>
    private const int MaxSegmentBytes = 240;

    /// <summary>
    /// Canonical form: forward slashes, no trailing slash, aliases (/sdcard etc.) mapped to /storage/emulated/0. A space at
    /// the end stays: on the phone "Live " and "Live" are two folders. Trim what the user types before calling this.
    /// </summary>
    public static string Normalize(string path)
    {
        var p = path.Replace('\\', '/').TrimStart();
        while (p.Contains("//")) p = p.Replace("//", "/");
        if (p.Length > 1) p = p.TrimEnd('/');
        foreach (var alias in new[] { "/sdcard", "/storage/self/primary", "/mnt/sdcard" })
        {
            if (p.Equals(alias, StringComparison.OrdinalIgnoreCase)) return InternalStorage;
            if (p.StartsWith(alias + "/", StringComparison.OrdinalIgnoreCase)) return InternalStorage + p[alias.Length..];
        }
        return p;
    }

    /// <summary>
    /// True for "/", "/storage", "/storage/emulated", a user's storage ("/storage/emulated/0", "/storage/emulated/10"),
    /// an SD card ("/storage/1234-ABCD") and anything else with fewer than three segments.
    /// </summary>
    public static bool IsStorageRoot(string path)
    {
        var segs = Normalize(path).Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segs.Length < 3 ||
               (segs.Length == 3 && segs[0].Equals("storage", StringComparison.OrdinalIgnoreCase) &&
                segs[1].Equals("emulated", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The storage root that holds <paramref name="path"/> ("/storage/emulated/0", "/storage/1234-ABCD") and the
    /// path's segments below it; null if the path isn't under /storage.
    /// </summary>
    public static (string Root, string[] Below)? SplitStorageRoot(string path)
    {
        var segs = Normalize(path).Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segs.Length < 2 || !segs[0].Equals("storage", StringComparison.OrdinalIgnoreCase)) return null;
        var rootLen = segs[1].Equals("emulated", StringComparison.OrdinalIgnoreCase) ? 3 : 2;
        if (segs.Length < rootLen) return null;
        return ("/" + string.Join('/', segs[..rootLen]), segs[rootLen..]);
    }

    /// <summary>The volume that holds <paramref name="path"/> (internal storage or an SD card), for reading its free space.</summary>
    public static string VolumeOf(string? path) =>
        string.IsNullOrWhiteSpace(path) ? InternalStorage : SplitStorageRoot(path)?.Root ?? InternalStorage;

    /// <summary>
    /// One Unicode spelling (NFC) for comparing names. Android's shared storage treats "é" as one character and "e" plus
    /// a combining accent as the same name, so comparisons must too. Only for comparing: the path sent to the phone keeps
    /// its own spelling.
    /// </summary>
    public static string Compose(string s)
    {
        try { return s.IsNormalized(NormalizationForm.FormC) ? s : s.Normalize(NormalizationForm.FormC); }
        catch (ArgumentException) { return s; } // broken UTF-16 in a file name
    }

    /// <summary>True if both name the same file or folder on the phone (case and accent spelling don't matter).</summary>
    public static bool IsSame(string a, string b) =>
        Compose(Normalize(a)).Equals(Compose(Normalize(b)), StringComparison.OrdinalIgnoreCase);

    /// <summary>True if a segment is "." or "..". The phone's shell resolves them, so the guards refuse such paths.</summary>
    public static bool HasDotSegment(string path) =>
        path.Replace('\\', '/').Split('/').Any(s => s.Trim() is "." or "..");

    public static bool IsSameOrInside(string path, string parent)
    {
        var a = Compose(Normalize(path));
        var b = Compose(Normalize(parent));
        return a.Equals(b, StringComparison.OrdinalIgnoreCase) ||
               a.StartsWith(b.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase);
    }

    public static bool Overlaps(string a, string b) => IsSameOrInside(a, b) || IsSameOrInside(b, a);

    public static string Combine(params string[] parts)
    {
        var sb = new StringBuilder();
        foreach (var part in parts)
        {
            if (string.IsNullOrEmpty(part)) continue;
            if (sb.Length > 0 && sb[^1] != '/') sb.Append('/');
            sb.Append(sb.Length > 0 ? part.TrimStart('/') : part);
        }
        return sb.ToString();
    }

    public static string Parent(string path)
    {
        var p = Normalize(path);
        var i = p.LastIndexOf('/');
        return i <= 0 ? "/" : p[..i];
    }

    public static string FileName(string path)
    {
        var p = Normalize(path);
        return p[(p.LastIndexOf('/') + 1)..];
    }

    /// <summary>Makes one path segment safe for Android shared storage (FAT-like name rules).</summary>
    public static string SanitizeSegment(string? name, string fallback = "_")
    {
        if (string.IsNullOrWhiteSpace(name)) return fallback;
        var sb = new StringBuilder(name.Length);
        foreach (var ch in Compose(name))
            sb.Append(ch < 32 || "\\/:*?\"<>|".Contains(ch) ? '_' : ch);
        var s = sb.ToString().Trim().TrimEnd('.', ' ');
        if (s.Length > MaxSegment || Encoding.UTF8.GetByteCount(s) > MaxSegmentBytes)
        {
            var ext = Path.GetExtension(s);
            if (ext.Length is 0 or >= 10) ext = "";
            s = Shorten(s[..^ext.Length], MaxSegment - ext.Length, MaxSegmentBytes - Encoding.UTF8.GetByteCount(ext)).TrimEnd() + ext;
        }
        return s.Length == 0 || s is "." or ".." ? fallback : s;
    }

    /// <summary>The longest start of <paramref name="s"/> within both limits, never splitting a character (an emoji, say).</summary>
    private static string Shorten(string s, int maxChars, int maxBytes)
    {
        int chars = 0, bytes = 0;
        foreach (var r in s.EnumerateRunes())
        {
            if (chars + r.Utf16SequenceLength > maxChars || bytes + r.Utf8SequenceLength > maxBytes) break;
            chars += r.Utf16SequenceLength;
            bytes += r.Utf8SequenceLength;
        }
        return s[..chars];
    }

    /// <summary>Single-quotes a string for the Android (toybox/mksh) shell.</summary>
    public static string Quote(string s) => "'" + s.Replace("'", "'\\''") + "'";
}
