using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace PhoneFiller.App.QuickSend;

/// <summary>
/// Classic Explorer context-menu entries, registered per user under HKCU (no admin rights needed).
/// On Windows 11 they appear under "Show more options" (or Shift+right-click).
///   audio files → "Send to phone"        → PhoneFiller.exe --send "file"
///   folders     → "Send album to phone"  → PhoneFiller.exe --send "folder"
/// MultiSelectModel=Player lifts Explorer's 15-item limit; each item still gets its own process,
/// which <see cref="QuickSendIpc"/> merges into one transfer.
/// </summary>
public static class ExplorerIntegration
{
    private const string FileVerb = "PhoneFiller.SendToPhone";
    private const string FolderVerb = "PhoneFiller.SendAlbumToPhone";
    private const string ClassesRoot = @"Software\Classes";
    public const string FileLabel = "Send to phone";
    public const string FolderLabel = "Send album to phone";

    private static string FileVerbKey(string ext) => $@"{ClassesRoot}\SystemFileAssociations\.{ext.TrimStart('.').ToLowerInvariant()}\shell\{FileVerb}";
    private static string FolderVerbKey => $@"{ClassesRoot}\Directory\shell\{FolderVerb}";

    public static void Register(string exePath, IEnumerable<string> extensions)
    {
        Unregister(); // drop entries for extensions no longer configured
        foreach (var ext in extensions.Distinct(StringComparer.OrdinalIgnoreCase))
            WriteVerb(FileVerbKey(ext), FileLabel, exePath);
        WriteVerb(FolderVerbKey, FolderLabel, exePath);
        NotifyShell();
    }

    public static void Unregister()
    {
        using (var sfa = Registry.CurrentUser.OpenSubKey($@"{ClassesRoot}\SystemFileAssociations"))
        {
            foreach (var ext in sfa?.GetSubKeyNames() ?? [])
                Registry.CurrentUser.DeleteSubKeyTree($@"{ClassesRoot}\SystemFileAssociations\{ext}\shell\{FileVerb}", throwOnMissingSubKey: false);
        }
        Registry.CurrentUser.DeleteSubKeyTree(FolderVerbKey, throwOnMissingSubKey: false);
        NotifyShell();
    }

    /// <summary>The exe path the folder entry points at, or null if not registered.</summary>
    public static string? RegisteredExe()
    {
        using var k = Registry.CurrentUser.OpenSubKey(FolderVerbKey + @"\command");
        var cmd = k?.GetValue(null) as string;
        if (cmd == null || !cmd.StartsWith('"')) return null;
        var end = cmd.IndexOf('"', 1);
        return end > 1 ? cmd[1..end] : null;
    }

    private static void WriteVerb(string keyPath, string label, string exePath)
    {
        using var k = Registry.CurrentUser.CreateSubKey(keyPath);
        k.SetValue("MUIVerb", label);
        k.SetValue("Icon", $"\"{exePath}\",0");
        k.SetValue("MultiSelectModel", "Player");
        using var cmd = k.CreateSubKey("command");
        cmd.SetValue(null, $"\"{exePath}\" --send \"%1\"");
    }

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

    private static void NotifyShell() => SHChangeNotify(0x08000000 /* SHCNE_ASSOCCHANGED */, 0, IntPtr.Zero, IntPtr.Zero);
}
