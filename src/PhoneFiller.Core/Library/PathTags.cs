using System.Text;
using System.Text.RegularExpressions;

namespace PhoneFiller.Core.Library;

/// <summary>Helpers for guessing artist/title from file paths and for fuzzy matching keys.</summary>
public static partial class PathTags
{
    // "01 - Title", "1-03 Title", "03. Title", "03_Title"
    [GeneratedRegex(@"^\s*\d{1,3}(?:[-.]\d{1,3})?\s*[-._)]?\s+|^\s*\d{1,3}(?:[-.]\d{1,3})?\s*[-._)]\s*")]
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
