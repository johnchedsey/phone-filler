namespace PhoneFiller.Core.Device;

/// <summary>
/// End markers for shell commands whose output must be complete. A shell session that drops mid-output just ends the
/// stream, so without a marker a cut-off <c>find</c> would look like a short (or empty) listing.
/// </summary>
public static class ShellOutput
{
    public const string NoDirMarker = "__NODIR";
    public const string RcMarker = "__RC=";

    /// <summary>
    /// Shell snippet that runs <paramref name="listCommand"/> when <paramref name="quotedDir"/> is a folder and then
    /// prints its exit code, or prints <see cref="NoDirMarker"/> when there is no such folder.
    /// </summary>
    public static string ListingCommand(string quotedDir, string listCommand) =>
        $"if [ -d {quotedDir} ]; then {listCommand}; echo \"{RcMarker}$?\"; else echo {NoDirMarker}; fi";

    /// <summary>
    /// The listing lines of a <see cref="ListingCommand"/>'s output; null when the folder doesn't exist. Throws
    /// <see cref="DeviceException"/> when the exit code is missing (the output was cut off) or isn't 0.
    /// </summary>
    public static string? ListingBody(string output, string what)
    {
        var text = output.Replace("\r\n", "\n").TrimEnd('\n', '\r', ' ');
        if (text == NoDirMarker) return null;
        var idx = text.LastIndexOf(RcMarker, StringComparison.Ordinal);
        var rc = idx < 0 ? "" : text[(idx + RcMarker.Length)..].Trim();
        if (idx < 0 || (idx > 0 && text[idx - 1] != '\n') || rc.Length == 0 || !rc.All(char.IsAsciiDigit))
            throw new DeviceException($"The phone stopped responding while listing {what}. Check the connection.");
        if (rc != "0")
            throw new DeviceException($"Couldn't list {what} on the phone (exit code {rc}).");
        return text[..idx];
    }
}
