using System.Globalization;
using PhoneFiller.Core.Library;

namespace PhoneFiller.Core.Selection;

/// <summary>
/// Shortest and longest song allowed, in whole seconds, both inclusive; null = no limit. Only random single tracks use it, not whole albums.
/// </summary>
public sealed record LengthFilter(int? MinSeconds = null, int? MaxSeconds = null)
{
    public bool IsEmpty => MinSeconds is null && MaxSeconds is null;

    /// <summary>Part seconds are ignored, as in the Length column: a song shown as 10:00 passes a maximum of 10 minutes.
    /// A song of unknown length never passes a limit, because it could be any length.</summary>
    public bool Passes(Track t)
    {
        if (IsEmpty) return true;
        if (t.DurationMs <= 0) return false;
        var seconds = t.DurationMs / 1000;
        return seconds >= (MinSeconds ?? 0) && seconds <= (MaxSeconds ?? int.MaxValue);
    }

    /// <summary>"hh.mm.ss", or empty for no limit.</summary>
    public static string Format(int? seconds) =>
        seconds is { } s ? $"{s / 3600:00}.{s / 60 % 60:00}.{s % 60:00}" : "";

    /// <summary>
    /// Reads "hh.mm.ss"; colons work too. Shorter input is read from the right ("10.00" is 10 minutes), and the first
    /// number may then go past 59 ("90.00" is an hour and a half). Empty or zero means no limit (null).
    /// </summary>
    public static bool TryParse(string? text, out int? seconds)
    {
        seconds = null;
        text = text?.Trim() ?? "";
        if (text.Length == 0) return true;
        var parts = text.Split('.', ':');
        if (parts.Length > 3) return false;
        var total = 0;
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length > 4 || !int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return false;
            if (i > 0 && n > 59) return false;
            total = total * 60 + n;
        }
        if (total >= 100 * 3600) return false; // hh has two digits
        seconds = total == 0 ? null : total;
        return true;
    }
}
