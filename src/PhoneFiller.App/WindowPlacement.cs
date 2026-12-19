using System.Runtime.InteropServices;
using System.Windows.Interop;
using PhoneFiller.Core.Settings;

namespace PhoneFiller.App;

/// <summary>
/// Saves and restores a window's position, size and maximized state with Get/SetWindowPlacement. Unlike Left/Top/Width/
/// Height this keeps the normal bounds of a maximized window, and Windows pulls a window back on screen if its monitor
/// was disconnected since.
/// </summary>
public static class WindowPlacement
{
    private const int SW_SHOWNORMAL = 1, SW_SHOWMAXIMIZED = 3;

    public static WindowBounds? Capture(System.Windows.Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        var p = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
        if (hwnd == IntPtr.Zero || !GetWindowPlacement(hwnd, ref p)) return null;
        var r = p.rcNormalPosition;
        // A window minimized from maximized reports showCmd minimized; WPF tells us where it goes back to.
        var maximized = p.showCmd == SW_SHOWMAXIMIZED ||
                        (window.WindowState == System.Windows.WindowState.Minimized && (p.flags & WPF_RESTORETOMAXIMIZED) != 0);
        return new WindowBounds(r.Left, r.Top, r.Right, r.Bottom, maximized);
    }

    /// <summary>Call from OnSourceInitialized (the window has a handle but isn't shown yet). Never restores minimized.</summary>
    public static void Apply(System.Windows.Window window, WindowBounds? b)
    {
        if (b is not { IsUsable: true }) return;
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        var p = new WINDOWPLACEMENT
        {
            length = Marshal.SizeOf<WINDOWPLACEMENT>(),
            showCmd = b.Maximized ? SW_SHOWMAXIMIZED : SW_SHOWNORMAL,
            rcNormalPosition = new RECT { Left = b.Left, Top = b.Top, Right = b.Right, Bottom = b.Bottom },
            ptMinPosition = new POINT { X = -1, Y = -1 },
            ptMaxPosition = new POINT { X = -1, Y = -1 },
        };
        SetWindowPlacement(hwnd, ref p);
    }

    private const int WPF_RESTORETOMAXIMIZED = 2;

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT
    {
        public int length, flags, showCmd;
        public POINT ptMinPosition, ptMaxPosition;
        public RECT rcNormalPosition;
    }

    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);
    [DllImport("user32.dll")] private static extern bool SetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);
}
