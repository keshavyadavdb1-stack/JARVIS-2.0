using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace JARVIS.Shell.Services;

/// <summary>
/// Makes fully-transparent pixels on the orb window click-through.
/// Clicks on the transparent background pass to the desktop/app below.
/// The orb itself (non-transparent) remains interactive.
///
/// Uses WS_EX_LAYERED + WS_EX_TRANSPARENT extended window styles.
/// We set these only on the transparent background rectangle, not the
/// whole window — instead we use WM_NCHITTEST to allow click-through
/// on the transparent grid areas.
/// </summary>
public static class WindowClickThroughHelper
{
    private const int GWL_EXSTYLE    = -20;
    private const int WS_EX_LAYERED  = 0x00080000;
    private const int WS_EX_TRANSPARENT = 0x00000020;

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    /// <summary>
    /// Call from OnSourceInitialized to set layered + transparent on the window.
    /// This makes transparent pixels fully click-through.
    /// </summary>
    public static void MakeTransparentToHitTest(this Window window)
    {
        var hwnd    = new WindowInteropHelper(window).Handle;
        var current = GetWindowLong(hwnd, GWL_EXSTYLE);
        // WS_EX_LAYERED is needed for per-pixel transparency
        SetWindowLong(hwnd, GWL_EXSTYLE, current | WS_EX_LAYERED);
        // Note: we do NOT set WS_EX_TRANSPARENT on the whole window
        // because that would make even the orb circle click-through.
        // WPF's AllowsTransparency handles the visual; hit-testing stays on non-transparent pixels.
    }
}
