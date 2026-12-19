namespace PhoneFiller.Core.Library;

public static class GenreUtil
{
    public const string NoGenreKey = "(no genre)";
    private static readonly char[] Separators = [';', '/', '\0'];

    /// <summary>Splits a raw genre tag into display names ("Rock; Pop" → ["Rock", "Pop"]).</summary>
    public static IEnumerable<string> Split(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) yield break;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in raw.Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (seen.Add(part)) yield return part;
    }

    public static string Key(string genre) => genre.Trim().ToLowerInvariant();

    public static string[] Keys(string? raw)
    {
        var keys = Split(raw).Select(Key).ToArray();
        return keys.Length == 0 ? [NoGenreKey] : keys;
    }

    public static string Join(IEnumerable<string> genres) => string.Join("; ", genres.SelectMany(Split).Distinct(StringComparer.OrdinalIgnoreCase));
}

/// <summary>Include/exclude genre filter. Empty include set means "all genres".</summary>
public sealed class GenreFilter
{
    public HashSet<string> Include { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Exclude { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool IsEmpty => Include.Count == 0 && Exclude.Count == 0;

    public bool Passes(IReadOnlyList<string> genreKeys)
    {
        if (Exclude.Count > 0)
            foreach (var g in genreKeys)
                if (Exclude.Contains(g)) return false;
        if (Include.Count == 0) return true;
        foreach (var g in genreKeys)
            if (Include.Contains(g)) return true;
        return false;
    }

    public static GenreFilter From(IEnumerable<string>? include, IEnumerable<string>? exclude)
    {
        var f = new GenreFilter();
        foreach (var g in include ?? []) f.Include.Add(GenreUtil.Key(g));
        foreach (var g in exclude ?? []) f.Exclude.Add(GenreUtil.Key(g));
        return f;
    }
}
