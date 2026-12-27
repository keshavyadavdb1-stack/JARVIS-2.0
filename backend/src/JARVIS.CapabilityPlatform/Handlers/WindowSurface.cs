using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// The Win32 window calls the window handlers share. Defaults call user32; tests replace the
/// delegates with a fake desktop, so target selection and post-operation state checks run
/// deterministically without touching a real window.
/// </summary>
internal sealed class WindowSurface
{
    public static WindowSurface Real { get; } = new();

    internal uint OwnProcessId { get; init; } = (uint)Environment.ProcessId;
    internal Func<IntPtr> ForegroundWindow { get; init; } = ForegroundWindowNative;
    internal Action<Func<IntPtr, bool>> EnumWindows { get; init; } = EnumWindowsNative;
    internal Func<IntPtr, bool> IsWindow { get; init; } = IsWindowNative;
    internal Func<IntPtr, bool> IsVisible { get; init; } = IsWindowVisibleNative;
    internal Func<IntPtr, bool> IsMinimized { get; init; } = IsIconicNative;
    internal Func<IntPtr, bool> IsMaximized { get; init; } = IsZoomedNative;
    internal Func<IntPtr, string> Title { get; init; } = TitleNative;
    internal Func<IntPtr, string> ClassName { get; init; } = ClassNameNative;
    internal Func<IntPtr, (int Left, int Top, int Right, int Bottom)> Bounds { get; init; } = BoundsNative;
    internal Func<IntPtr, uint> ProcessId { get; init; } = ProcessIdNative;
    internal Func<IntPtr, string?> ProcessName { get; init; } = ProcessNameNative;
    internal Func<IntPtr, IReadOnlyList<string>> ChildProcessNames { get; init; } = ChildProcessNamesNative;
    internal Func<IntPtr, int, bool> ShowWindow { get; init; } = ShowWindowNative;
    internal Func<IntPtr, bool> SetForeground { get; init; } = SetForegroundWindowNative;
    internal Action<IntPtr> BringToFront { get; init; } = ShellWindowCommands.BringToFront;
    internal Func<IntPtr, bool> IsForeground { get; init; } = ShellWindowCommands.IsForeground;
    internal Func<IntPtr, bool> SendMinimize { get; init; } = SendMinimizeNative;
    internal Func<IntPtr, bool> PostClose { get; init; } = PostCloseNative;
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;
    internal Action<int> Sleep { get; init; } = Thread.Sleep;

    // ── Native implementations ────────────────────────────────────────────────

    private static void EnumWindowsNative(Func<IntPtr, bool> visitor) =>
        EnumWindowsNativeProc((hWnd, _) => visitor(hWnd), IntPtr.Zero);

    private static string TitleNative(IntPtr hWnd)
    {
        var sb = new StringBuilder(256);
        GetWindowTextNative(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string ClassNameNative(IntPtr hWnd)
    {
        var sb = new StringBuilder(256);
        GetClassNameNative(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static (int Left, int Top, int Right, int Bottom) BoundsNative(IntPtr hWnd)
    {
        GetWindowRectNative(hWnd, out var rect);
        return (rect.Left, rect.Top, rect.Right, rect.Bottom);
    }

    private static uint ProcessIdNative(IntPtr hWnd)
    {
        GetWindowThreadProcessIdNative(hWnd, out var pid);
        return pid;
    }

    private static string? ProcessNameNative(IntPtr hWnd)
    {
        var pid = ProcessIdNative(hWnd);
        if (pid == 0) return null;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    private static IReadOnlyList<string> ChildProcessNamesNative(IntPtr hWnd)
    {
        var processes = new List<string>();
        EnumChildWindowsNative(hWnd, (child, _) =>
        {
            if (ProcessNameNative(child) is { } name)
                processes.Add(name);
            return true;
        }, IntPtr.Zero);
        return processes;
    }

    private static bool SendMinimizeNative(IntPtr hWnd)
    {
        SendMessageNative(hWnd, WM_SYSCOMMAND, (IntPtr)SC_MINIMIZE, IntPtr.Zero);
        return true;
    }

    private static bool PostCloseNative(IntPtr hWnd) =>
        PostMessageNative(hWnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero) ||
        PostMessageNative(hWnd, WM_SYSCOMMAND, (IntPtr)SC_CLOSE, IntPtr.Zero);

    // ── Win32 P/Invoke ────────────────────────────────────────────────────────

    private const uint WM_CLOSE = 0x0010;
    private const uint WM_SYSCOMMAND = 0x0112;
    private const int SC_MINIMIZE = 0xF020;
    private const int SC_CLOSE = 0xF060;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "EnumWindows")]
    private static extern bool EnumWindowsNativeProc(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll", EntryPoint = "GetWindowText", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextNative(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll", EntryPoint = "GetClassName", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameNative(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll", EntryPoint = "GetWindowRect")]
    private static extern bool GetWindowRectNative(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")]
    private static extern uint GetWindowThreadProcessIdNative(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll", EntryPoint = "ShowWindow")]
    private static extern bool ShowWindowNative(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll", EntryPoint = "SetForegroundWindow")]
    private static extern bool SetForegroundWindowNative(IntPtr hWnd);
    [DllImport("user32.dll", EntryPoint = "SendMessage")]
    private static extern IntPtr SendMessageNative(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", EntryPoint = "PostMessage")]
    private static extern bool PostMessageNative(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", EntryPoint = "EnumChildWindows")]
    private static extern bool EnumChildWindowsNative(IntPtr parent, EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll", EntryPoint = "IsWindow")]
    private static extern bool IsWindowNative(IntPtr hWnd);
    [DllImport("user32.dll", EntryPoint = "IsWindowVisible")]
    private static extern bool IsWindowVisibleNative(IntPtr hWnd);
    [DllImport("user32.dll", EntryPoint = "IsIconic")]
    private static extern bool IsIconicNative(IntPtr hWnd);
    [DllImport("user32.dll", EntryPoint = "IsZoomed")]
    private static extern bool IsZoomedNative(IntPtr hWnd);
    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")]
    private static extern IntPtr ForegroundWindowNative();

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }
}
