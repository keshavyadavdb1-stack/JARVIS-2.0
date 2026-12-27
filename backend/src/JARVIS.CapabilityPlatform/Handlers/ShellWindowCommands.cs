using System.Runtime.InteropServices;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// Window-level helpers for ArrangeWindows, ShowDesktop and FocusWindow:
/// - "minimize all" without the Win+D toggle (saying "show desktop" twice brought every window back);
/// - "restore all" that brings back exactly the windows JARVIS minimized — remembered in memory and in
///   a small file, so it still works after JARVIS restarts (Explorer's own undo is forgotten as soon
///   as another window is activated);
/// - "next / previous window" switching through the open app windows (like Alt+Esc).
/// </summary>
internal static class ShellWindowCommands
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, List<(IntPtr Hwnd, uint Pid)>> MinimizedByProfile = new(StringComparer.OrdinalIgnoreCase);

    private static string StateFile(string? dataDirectory) => Path.Combine(dataDirectory ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "JARVIS"), "minimized-windows.txt");

    public static void MinimizeAll(string? dataDirectory = null)
    {
        // Merge, never replace: a repeated "show desktop" finds nothing left to minimize and must
        // not forget the windows minimized the first time.
        var path = StateFile(dataDirectory);
        var windows = AppWindows(includeMinimized: false, includeNormal: true);
        lock (Gate)
        {
            var remembered = windows.Select(h => (h, ProcessOf(h)))
                .Concat(LoadRemembered(path).Where(w => StillMinimized(w)))
                .DistinctBy(w => w.Item1)
                .ToList();
            MinimizedByProfile[path] = remembered;
            SaveRemembered(path, remembered);
        }

        try
        {
            InvokeShell("MinimizeAll");
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            foreach (var hwnd in windows) ShowWindowAsync(hwnd, SW_MINIMIZE);
        }
    }

    /// <summary>
    /// Restores the windows minimized by <see cref="MinimizeAll"/>. With no record (nothing was
    /// minimized by JARVIS), restores every minimized app window, as asked. Returns how many.
    /// </summary>
    public static int RestoreAll(string? dataDirectory = null)
    {
        var path = StateFile(dataDirectory);
        List<(IntPtr Hwnd, uint Pid)> remembered;
        lock (Gate)
        {
            remembered = LoadRemembered(path);
            MinimizedByProfile.Remove(path);
            SaveRemembered(path, []);
        }

        var toRestore = remembered.Where(StillMinimized).Select(w => w.Hwnd).ToList();
        if (toRestore.Count == 0)
            toRestore = AppWindows(includeMinimized: true, includeNormal: false);

        // Bottom first, so the window that was on top ends up on top again.
        for (var i = toRestore.Count - 1; i >= 0; i--)
            ShowWindow(toRestore[i], SW_RESTORE);   // SW_RESTORE brings a maximized window back maximized
        return toRestore.Count;
    }

    /// <summary>
    /// Switches like Alt+Esc. next: the current window goes to the back and the most recently used
    /// other window comes forward — repeating it walks through every open window.
    /// previous: the window at the back (the one "next" just left) comes forward again.
    /// Minimized windows are used only when no other window is open.
    /// Returns the window it switched to (check <see cref="IsForeground"/>), or Zero when there is no other window.
    /// </summary>
    public static IntPtr SwitchWindow(bool next)
    {
        var foreground = GetForegroundWindow();
        var open = AppWindows(includeMinimized: false, includeNormal: true);
        var others = open.Where(h => h != foreground).ToList();
        if (others.Count == 0)
            others = AppWindows(includeMinimized: true, includeNormal: false).Where(h => h != foreground).ToList();
        if (others.Count == 0) return IntPtr.Zero;

        var target = next ? others[0] : others[^1];
        if (IsIconic(target)) ShowWindow(target, SW_RESTORE);
        BringToFront(target);
        // Send the window we left to the back, so the next "next window" moves on instead of
        // toggling between two windows.
        if (next && open.Contains(foreground))
            SetWindowPos(foreground, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        return target;
    }

    /// <summary>An open app window (what the taskbar shows) and its title.</summary>
    internal readonly record struct AppWindowInfo(IntPtr Handle, string Title);

    /// <summary>Every open app window, minimized ones included, except JARVIS's own (for "close all windows").</summary>
    public static IReadOnlyList<AppWindowInfo> ListAppWindows() =>
        AppWindows(includeMinimized: true, includeNormal: true)
            .Select(h => new AppWindowInfo(h, TitleOf(h)))
            .Where(w => w.Title.Length > 0)
            .ToList();

    /// <summary>How many normal (not minimized) app windows are still open and visible.</summary>
    internal static int NormalAppWindowCount() =>
        AppWindows(includeMinimized: false, includeNormal: true).Count;

    /// <summary>Asks the window to close, like clicking X (the app may ask to save first).</summary>
    public static void RequestClose(IntPtr hwnd)
    {
        if (!PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero))
            PostMessage(hwnd, WM_SYSCOMMAND, (IntPtr)SC_CLOSE, IntPtr.Zero);
    }

    /// <summary>True while the window exists and is visible.</summary>
    public static bool IsOpen(IntPtr hwnd) => IsWindow(hwnd) && IsWindowVisible(hwnd);

    private static string TitleOf(IntPtr hwnd)
    {
        var sb = new System.Text.StringBuilder(256);
        GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    /// <summary>True once the window is in front (activation is asynchronous: waits up to 0.5 s).</summary>
    public static bool IsForeground(IntPtr hwnd)
    {
        for (var i = 0; i < 10; i++)
        {
            if (GetForegroundWindow() == hwnd) return true;
            Thread.Sleep(50);
        }
        return false;
    }

    internal static void BringToFront(IntPtr hwnd)
    {
        if (SetForegroundWindow(hwnd)) return;
        // Windows may refuse to change the foreground window for a background process; a
        // synthetic Alt key press makes it accept (the usual workaround).
        keybd_event(VK_MENU, 0, 0, UIntPtr.Zero);
        keybd_event(VK_MENU, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        SetForegroundWindow(hwnd);
    }

    private static bool StillMinimized((IntPtr Hwnd, uint Pid) w) =>
        IsWindow(w.Hwnd) && IsIconic(w.Hwnd) && ProcessOf(w.Hwnd) == w.Pid;

    private static List<(IntPtr Hwnd, uint Pid)> LoadRemembered(string path)
    {
        lock (Gate)
        {
            if (MinimizedByProfile.TryGetValue(path, out var windows)) return windows.ToList();
            try
            {
                if (!File.Exists(path)) return new();
                return File.ReadAllLines(path)
                    .Select(line => line.Split('|'))
                    .Where(p => p.Length == 2 && long.TryParse(p[0], out _) && uint.TryParse(p[1], out _))
                    .Select(p => (new IntPtr(long.Parse(p[0])), uint.Parse(p[1])))
                    .ToList();
            }
            catch { return new(); }
        }
    }

    private static void SaveRemembered(string path, List<(IntPtr Hwnd, uint Pid)> windows)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (windows.Count == 0) { File.Delete(path); return; }
            File.WriteAllLines(path, windows.Select(w => $"{w.Hwnd.ToInt64()}|{w.Pid}"));
        }
        catch { /* best effort: the in-memory list still works until JARVIS restarts */ }
    }

    private static uint ProcessOf(IntPtr hwnd)
    {
        GetWindowThreadProcessId(hwnd, out var pid);
        return pid;
    }

    /// <summary>
    /// Visible, un-owned app windows that can be minimized (what the taskbar shows), not JARVIS's own,
    /// in z-order (most recently used first).
    /// </summary>
    private static List<IntPtr> AppWindows(bool includeMinimized, bool includeNormal)
    {
        var ownPid = (uint)Environment.ProcessId;
        var result = new List<IntPtr>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            var minimized = IsIconic(hwnd);
            if (minimized ? !includeMinimized : !includeNormal) return true;
            if (GetWindow(hwnd, GW_OWNER) != IntPtr.Zero) return true;
            var style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
            var exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            if ((style & WS_MINIMIZEBOX) == 0 || (exStyle & WS_EX_TOOLWINDOW) != 0) return true;
            if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
            if (ProcessOf(hwnd) == ownPid) return true;
            result.Add(hwnd);
            return true;
        }, IntPtr.Zero);
        return result;
    }

    private static void InvokeShell(string method)
    {
        var type = Type.GetTypeFromProgID("Shell.Application")
                   ?? throw new InvalidOperationException("Shell.Application is not available.");
        var shell = Activator.CreateInstance(type)
                    ?? throw new InvalidOperationException("Shell.Application could not be created.");
        try
        {
            type.InvokeMember(method, System.Reflection.BindingFlags.InvokeMethod, null, shell, null);
        }
        finally
        {
            Marshal.FinalReleaseComObject(shell);
        }
    }

    private const uint WM_CLOSE = 0x0010, WM_SYSCOMMAND = 0x0112;
    private const int SC_CLOSE = 0xF060;
    private static readonly IntPtr HWND_BOTTOM = new(1);
    private const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOACTIVATE = 0x0010;
    private const byte VK_MENU = 0x12;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const int SW_MINIMIZE = 6;
    private const int SW_RESTORE = 9;
    private const uint GW_OWNER = 4;
    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const long WS_MINIMIZEBOX = 0x00020000;
    private const long WS_EX_TOOLWINDOW = 0x00000080;
    private const int DWMWA_CLOAKED = 14;

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, System.Text.StringBuilder text, int max);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);
}
