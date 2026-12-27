namespace PhoneFiller.Core;

/// <summary>Helpers for text the user reads.</summary>
public static class Wording
{
    /// <summary>"1 song", "2 songs", "1,204 songs".</summary>
    public static string Count(int n, string noun) => $"{n:N0} {noun}{(n == 1 ? "" : "s")}";
}
