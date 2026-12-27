namespace JARVIS.CapabilityPlatform.Handlers;

internal enum WindowMatchKind
{
    Found,
    NotFound,
    OwnWindow
}

internal readonly record struct WindowMatch(WindowMatchKind Kind, IntPtr Handle, string Title)
{
    public bool Found => Kind == WindowMatchKind.Found;
}

/// <summary>
/// Shared window identification and post-operation verification for every window command, so
/// minimize, maximize, restore, focus and close pick the same window and report what Windows did.
/// </summary>
internal static class WindowTargets
{
    internal const int SW_MAXIMIZE = 3;
    internal const int SW_MINIMIZE = 6;
    internal const int SW_RESTORE = 9;

    internal const int ResolutionAttempts = 3;
    internal static readonly TimeSpan ResolutionDelay = TimeSpan.FromMilliseconds(500);
    internal const int PostconditionAttempts = 5;
    internal static readonly TimeSpan PostconditionDelay = TimeSpan.FromMilliseconds(50);

    private static readonly string[] SkippedClasses =
    [
        "Shell_TrayWnd", "Progman", "WorkerW", "Windows.UI.Core.CoreWindow"
    ];

    internal static bool IsSkippedClass(string className) =>
        SkippedClasses.Any(c => className.Contains(c, StringComparison.OrdinalIgnoreCase));

    internal static bool IsOwnProcess(WindowSurface windows, IntPtr hwnd) =>
        windows.ProcessId(hwnd) == windows.OwnProcessId && windows.OwnProcessId != 0;

    internal static bool MatchesProcess(string? owner, string requested, Func<IReadOnlyList<string>> frameContent)
    {
        var name = Path.GetFileNameWithoutExtension(requested.Trim());
        if (string.IsNullOrWhiteSpace(name) || owner is null) return false;
        if (owner.Contains(name, StringComparison.OrdinalIgnoreCase)) return true;

        // Windows hosts some packaged apps in a visible frame that belongs to
        // ApplicationFrameHost. The app's process owns a child, not the activatable frame.
        return owner.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase) &&
               frameContent().Any(process => process.Contains(name, StringComparison.OrdinalIgnoreCase));
    }

    internal static bool BelongsTo(WindowSurface windows, IntPtr window, string processName) =>
        MatchesProcess(windows.ProcessName(window), processName, () => windows.ChildProcessNames(window));

    internal static async Task<WindowMatch> ResolveAsync(
        WindowSurface windows, string? titlePattern, string? processName, CancellationToken ct)
    {
        var match = new WindowMatch(WindowMatchKind.NotFound, IntPtr.Zero, "");
        for (var attempt = 1; attempt <= ResolutionAttempts; attempt++)
        {
            match = FindWithProcessFallback(windows, titlePattern, processName);
            if (match.Kind != WindowMatchKind.NotFound) return match;
            ct.ThrowIfCancellationRequested();
            if (attempt < ResolutionAttempts)
                await windows.Delay(ResolutionDelay, ct);
        }
        return match;
    }

    internal static WindowMatch FindWithProcessFallback(WindowSurface windows, string? titlePattern, string? processName)
    {
        var match = FindWindow(windows, titlePattern, processName);
        if (match.Kind != WindowMatchKind.NotFound) return match;

        // If not found and the requested name may be a process name, try it as one.
        if (string.IsNullOrWhiteSpace(processName) && !string.IsNullOrWhiteSpace(titlePattern))
            match = FindWindow(windows, null, titlePattern);
        return match;
    }

    internal static WindowMatch ResolveForeground(WindowSurface windows)
    {
        var hwnd = windows.ForegroundWindow();
        if (hwnd == IntPtr.Zero)
            return new WindowMatch(WindowMatchKind.NotFound, IntPtr.Zero, "");
        var title = windows.Title(hwnd);
        return IsOwnProcess(windows, hwnd)
            ? new WindowMatch(WindowMatchKind.OwnWindow, hwnd, title)
            : new WindowMatch(WindowMatchKind.Found, hwnd, title);
    }

    internal static WindowMatch FindWindow(WindowSurface windows, string? titlePattern, string? processName)
    {
        IntPtr found = IntPtr.Zero;
        var maxArea = 0;
        string? bestTitle = null;
        WindowMatch? ownMatch = null;

        windows.EnumWindows(hwnd =>
        {
            if (!windows.IsWindow(hwnd) || !windows.IsVisible(hwnd)) return true;

            if (IsSkippedClass(windows.ClassName(hwnd))) return true;

            if (!string.IsNullOrWhiteSpace(processName) && !BelongsTo(windows, hwnd, processName))
                return true;

            var title = windows.Title(hwnd);
            if (!string.IsNullOrWhiteSpace(titlePattern) &&
                !title.Contains(titlePattern, StringComparison.OrdinalIgnoreCase))
                return true;

            if (IsOwnProcess(windows, hwnd))
            {
                ownMatch ??= new WindowMatch(WindowMatchKind.OwnWindow, hwnd, title);
                return true;
            }

            // Prefer windows with titles over empty titles.
            bool hasTitleAdvantage = !string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(bestTitle);

            var rect = windows.Bounds(hwnd);
            int area = (rect.Right - rect.Left) * (rect.Bottom - rect.Top);

            // Skip tiny windows (likely utility processes). A minimized window reports only its
            // title-bar size, so it is not judged by area.
            if (area < 10000 && !windows.IsMinimized(hwnd)) return true;

            // Windows are listed front to back. Of one app's windows, the one in front is the one
            // just opened or used; the largest may be another the user left open.
            if (!string.IsNullOrWhiteSpace(processName) && !string.IsNullOrWhiteSpace(title))
            {
                found = hwnd;
                bestTitle = title;
                return false;
            }

            if (hasTitleAdvantage || area > maxArea)
            {
                found = hwnd;
                maxArea = area;
                bestTitle = title;
            }

            return true;
        });

        return found != IntPtr.Zero
            ? new WindowMatch(WindowMatchKind.Found, found, bestTitle ?? windows.Title(found))
            : ownMatch ?? new WindowMatch(WindowMatchKind.NotFound, IntPtr.Zero, "");
    }

    internal static void ActivateWindow(WindowSurface windows, IntPtr target)
    {
        if (windows.IsMinimized(target))
            windows.ShowWindow(target, SW_RESTORE);
        windows.BringToFront(target);
    }

    internal static async Task<bool> WaitForStateAsync(
        WindowSurface windows, IntPtr hwnd, Func<bool> reached, CancellationToken ct,
        int attempts = PostconditionAttempts, TimeSpan? delay = null)
    {
        var wait = delay ?? PostconditionDelay;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (!windows.IsWindow(hwnd)) return false;
            if (reached()) return true;
            if (attempt < attempts)
                await windows.Delay(wait, ct);
        }
        return windows.IsWindow(hwnd) && reached();
    }
}
