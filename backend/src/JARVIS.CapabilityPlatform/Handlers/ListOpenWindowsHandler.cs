using System.Runtime.InteropServices;
using System.Text;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-WIN-003 — ListOpenWindows
/// Returns a list of currently visible top-level windows with title and process name.
///
/// Risk: Low — read-only, no side effects.
/// Idempotent: yes.
///
/// Argument contract:
///   { "filter": string? }        — optional title filter (case-insensitive contains)
///   { "includeMinimized": bool? } — include minimised windows (default true)
/// </summary>
public sealed class ListOpenWindowsHandler : CapabilityHandlerBase<ListOpenWindowsArgs>
{
    public ListOpenWindowsHandler(ILogger<ListOpenWindowsHandler> logger) : base(logger) { }

    protected override async Task<CapabilityResult> ExecuteAsync(
        ListOpenWindowsArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var windows = await SyncHelper.RunAsync(() =>
        {
            var result = new List<WindowInfo>();

            EnumWindows((hWnd, _) =>
            {
                if (!IsWindowVisible(hWnd)) return true;

                var titleBuf = new StringBuilder(256);
                GetWindowText(hWnd, titleBuf, titleBuf.Capacity);
                var title = titleBuf.ToString();

                if (string.IsNullOrWhiteSpace(title)) return true;

                // Filter minimised if requested
                bool isMinimised = IsIconic(hWnd);
                if (isMinimised && args.IncludeMinimized == false) return true;

                // Optional title filter
                if (!string.IsNullOrWhiteSpace(args.Filter) &&
                    !title.Contains(args.Filter, StringComparison.OrdinalIgnoreCase))
                    return true;

                GetWindowThreadProcessId(hWnd, out uint pid);
                string processName;
                try
                {
                    processName = System.Diagnostics.Process.GetProcessById((int)pid).ProcessName;
                }
                catch { processName = "unknown"; }

                result.Add(new WindowInfo(
                    Handle:      hWnd.ToString("X"),
                    Title:       title,
                    ProcessName: processName,
                    Pid:         (int)pid,
                    IsMinimised: isMinimised));

                return true;
            }, IntPtr.Zero);

            return result;
        }, ct);

        sw.Stop();
        Logger.LogDebug("[CAP-WIN-003] Listed {Count} windows (filter={Filter})",
            windows.Count, args.Filter ?? "*");

        return CapabilityResult.Success(windows, sw.Elapsed);
    }

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int  GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.ListOpenWindows,
        Version          = SemanticVersion.V1,
        DisplayName      = "List Open Windows",
        Description      = "Returns a list of visible top-level windows with title and process name.",
        CategoryCode     = "WIN",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Low,
        PermissionScope  = "WIN.Read",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout   = TimeSpan.FromSeconds(2),
        MaxTimeout       = TimeSpan.FromSeconds(5),
        SupportsCancellation         = false,
        CancellationUnsupportedReason= "Synchronous Win32 enumeration.",
        SupportsCompensation         = false,
        FullOfflineSupport           = true,
        Visibility                   = CapabilityVisibility.UserInvocable,
        StabilityLevel               = CapabilityStabilityLevel.Stable
    };
}

public sealed record ListOpenWindowsArgs
{
    public string? Filter          { get; init; }
    public bool?   IncludeMinimized { get; init; }
}

public sealed record WindowInfo(
    string Handle,
    string Title,
    string ProcessName,
    int    Pid,
    bool   IsMinimised);
