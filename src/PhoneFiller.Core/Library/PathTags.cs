using System.Text;
using System.Text.RegularExpressions;

namespace PhoneFiller.Core.Library;

/// <summary>Helpers for guessing artist/title from file paths and for fuzzy matching keys.</summary>
public static partial class PathTags
{
    // Stripped: "01 - Title", "1 - Title", "03. Title", "03_Title", "7) Title" (a number with a separator after it),
    // "01 Title" (exactly two digits and a space, the usual track numbering) and "1-03 Title" / "1.03 Title" (disc-track).
    // Kept: "7 Seconds", "101 Dalmatians" (one or three digits and a space are more likely part of the title).
    // "99 Problems" still looks like track 99; DeviceIndex therefore also matches on the unstripped name.
    // Alternatives in order: disc-track, number + separator, two digits + space.
    [GeneratedRegex(@"^\s*\d{1,3}[-.]\d{1,3}(?:\s*[-._)]\s*|\s+)|^\s*\d{1,3}\s*[-._)]\s*|^\s*\d{2}\s+")]
    private static partial Regex TrackNumberPrefix();

    public static string StripTrackNumber(string stem)
    {
        var stripped = TrackNumberPrefix().Replace(stem, "", 1).Trim();
        return stripped.Length == 0 ? stem.Trim() : stripped;
    }

    /// <summary>Lower-case letters and digits only, so "AC/DC" == "ac dc" == "acdc".</summary>
    public static string Normalize(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s.Normalize(NormalizationForm.FormKD))
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
        return sb.ToString();
    }

    public static string? ArtistTitleKey(string? artist, string? title)
    {
        var a = Normalize(artist);
        var t = Normalize(title);
        return a.Length == 0 || t.Length == 0 ? null : a + "|" + t;
    }
}
