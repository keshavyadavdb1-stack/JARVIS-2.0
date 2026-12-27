using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace JARVIS.OrchestrationKernel;

/// <summary>
/// The window in front: handle, owning process name, title and when that process started. A packaged app's
/// window belongs to ApplicationFrameHost; IsHosted says the process is the app's own, found inside the frame.
/// </summary>
internal readonly record struct ForegroundInfo(IntPtr Handle, string ProcessName, string Title = "", DateTime? ProcessStarted = null, int ProcessId = 0,
    bool IsHosted = false);

internal interface IForegroundWindow
{
    /// <summary>The window in front; Handle is zero when there is none or it is one of JARVIS's own.</summary>
    ForegroundInfo Current();

    /// <summary>
    /// Brings the top-most visible window that <paramref name="match"/> accepts to the front.
    /// False when there is none. (Windows does not let an app started by a background process
    /// take the foreground, so a launched app often opens behind the current window.)
    /// </summary>
    bool BringToFront(Func<ForegroundInfo, bool> match);
}

/// <summary>
/// "open notepad and type hello": launching returns as soon as the process starts, before its window
/// is in front, so the text used to go into whatever window had been in front (a browser, a chat,
/// JARVIS's own window). Before typing or pressing keys right after a launch, the compound runner
/// waits here until a window of the launched app is in front — and refuses to type if none comes.
/// </summary>
internal static class LaunchedWindowWaiter
{
    /// <summary>Intents that send input to the window in front.</summary>
    public static bool IsInputIntent(string? intent) => intent is "TypeText" or "SendKeyboardShortcut";

    /// <summary>
    /// Waits until the window in front belongs to the launched app (see <see cref="IsLaunchedApp"/>),
    /// then a short settle delay so it is ready for input. False when none comes within the timeout.
    /// </summary>
    public static async Task<IntPtr> WaitAsync(IForegroundWindow foreground, DateTime launchedAt, IReadOnlyList<string> appNames,
        TimeSpan timeout, CancellationToken ct, int? processId, bool allowFileAssociation, TimeSpan? poll = null, TimeSpan? settle = null)
    {
        bool Matches(ForegroundInfo window) => window.Handle != IntPtr.Zero &&
            (window.ProcessId == processId || IsLaunchedApp(window, launchedAt, appNames, allowFileAssociation));
        var sw = Stopwatch.StartNew();
        var nextBringToFront = TimeSpan.FromMilliseconds(1000);
        while (true)
        {
            // Not in front after a moment: the window may have opened behind the current one.
            if (sw.Elapsed >= nextBringToFront)
            {
                nextBringToFront = sw.Elapsed + TimeSpan.FromMilliseconds(1000);
                foreground.BringToFront(Matches);
            }
            var candidate = foreground.Current();
            if (Matches(candidate))
            {
                await Task.Delay(settle ?? TimeSpan.FromMilliseconds(400), ct);
                if (foreground.Current().Handle == candidate.Handle) return candidate.Handle;
            }
            if (sw.Elapsed >= timeout) return IntPtr.Zero;
            await Task.Delay(poll ?? TimeSpan.FromMilliseconds(100), ct);
        }
    }

    /// <summary>
    /// The window is the launched app's when its process has the app's name ("notepad" ~ Notepad,
    /// "C:\...\mspaint.exe" ~ mspaint), its title names the app ("Calculator" for "calculator",
    /// "Untitled - Paint" for "paint") or its process was started by the launch.
    /// </summary>
    internal static bool IsLaunchedApp(ForegroundInfo window, DateTime launchedAt, IReadOnlyList<string> appNames,
        bool allowFileAssociation = true)
    {
        if (window.Handle == IntPtr.Zero) return false;
        if (allowFileAssociation && window.ProcessStarted is { } started && started >= launchedAt.AddSeconds(-1)) return true;
        foreach (var raw in appNames)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var name = raw.Trim().Trim('"');
            try { name = Path.GetFileNameWithoutExtension(name); } catch (ArgumentException) { /* not a path */ }
            if (string.Equals(name, window.ProcessName, StringComparison.OrdinalIgnoreCase)) return true;
            foreach (var word in Regex.Split(name, @"[^\p{L}\p{N}]+"))
                if (word.Length >= 4 && (allowFileAssociation ||
                        Regex.IsMatch(window.ProcessName, $@"^{Regex.Escape(word)}(?:app|host)?$", RegexOptions.IgnoreCase) ||
                        // "calc" opens CalculatorApp, inside a frame titled "Calculator"
                        window.IsHosted && window.ProcessName.StartsWith(word, StringComparison.OrdinalIgnoreCase)) &&
                    Regex.IsMatch(window.Title, $@"\b{Regex.Escape(word)}", RegexOptions.IgnoreCase))
                    return true;
        }
        return false;
    }
}

internal sealed class Win32ForegroundWindow : IForegroundWindow
{
    public ForegroundInfo Current() => Describe(GetForegroundWindow());

    public bool BringToFront(Func<ForegroundInfo, bool> match)
    {
        var target = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || GetWindow(hwnd, GW_OWNER) != IntPtr.Zero) return true;
            if (!match(Describe(hwnd))) return true;
            target = hwnd;
            return false;   // z-order: the first match is the top-most
        }, IntPtr.Zero);
        if (target == IntPtr.Zero) return false;
        if (IsIconic(target)) ShowWindow(target, SW_RESTORE);
        if (!SetForegroundWindow(target))
        {
            // A synthetic Alt press lets a background process change the foreground window.
            keybd_event(VK_MENU, 0, 0, UIntPtr.Zero);
            keybd_event(VK_MENU, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            SetForegroundWindow(target);
        }
        return true;
    }

    private static ForegroundInfo Describe(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return default;
        GetWindowThreadProcessId(hwnd, out var pid);
        // JARVIS's own windows (its main window, a permission prompt) are never the launched app:
        // typing into them is what this check prevents.
        if (pid == (uint)Environment.ProcessId) return default;
        var title = new StringBuilder(256);
        GetWindowText(hwnd, title, title.Capacity);
        try
        {
            using var owner = Process.GetProcessById((int)pid);
            using var content = owner.ProcessName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase)
                ? HostedProcess(hwnd, pid) : null;
            var p = content ?? owner;
            DateTime? started = null;
            try { started = p.StartTime; } catch (Exception) { /* access denied for some system processes */ }
            return new ForegroundInfo(hwnd, p.ProcessName, title.ToString(), started, p.Id, content is not null);
        }
        catch (ArgumentException) { return new ForegroundInfo(hwnd, "", title.ToString()); }
        catch (InvalidOperationException) { return new ForegroundInfo(hwnd, "", title.ToString()); }
    }

    /// <summary>The packaged app shown inside a frame, or null while its content isn't there yet.</summary>
    private static Process? HostedProcess(IntPtr frame, uint framePid)
    {
        uint found = 0;
        EnumChildWindows(frame, (child, _) =>
        {
            GetWindowThreadProcessId(child, out var pid);
            if (pid != 0 && pid != framePid) found = pid;
            return found == 0;
        }, IntPtr.Zero);
        return found == 0 ? null : Process.GetProcessById((int)found);
    }

    private const uint GW_OWNER = 4;
    private const int SW_RESTORE = 9;
    private const byte VK_MENU = 0x12;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc proc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
}
