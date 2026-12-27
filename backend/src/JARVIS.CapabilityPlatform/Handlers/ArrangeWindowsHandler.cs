using System.Runtime.InteropServices;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>CAP-WIN-002 — ArrangeWindows. Tile / cascade / minimize-all via Win32.</summary>
public sealed class ArrangeWindowsHandler : CapabilityHandlerBase<ArrangeWindowsArgs>
{
    private readonly string? _dataDirectory;

    public ArrangeWindowsHandler(ILogger<ArrangeWindowsHandler> logger, string? dataDirectory = null)
        : base(logger) => _dataDirectory = dataDirectory;

    protected override Task<CapabilityResult> ExecuteAsync(ArrangeWindowsArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var layout = (args.Layout ?? "tile").Trim().ToLowerInvariant();
        
        try
        {
            if (layout is "minimize" or "minimizeall")
            {
                Logger.LogDebug("[CAP-WIN-002] Minimizing all windows (show desktop)");
                MinimizeAllWindows();
                sw.Stop();
                Logger.LogInformation("[CAP-WIN-002] All windows minimized, desktop shown");
                return Task.FromResult(CapabilityResult.Success(
                    new { layout = "minimizeall", message = "Minimized all windows." }, sw.Elapsed));
            }

            if (layout is "restore" or "restoreall")
            {
                var restored = ShellWindowCommands.RestoreAll(_dataDirectory);
                sw.Stop();
                Logger.LogInformation("[CAP-WIN-002] Restored {Count} minimized windows", restored);
                var restoreMessage = restored switch
                {
                    0 => "There are no minimized windows to restore.",
                    1 => "Restored 1 window.",
                    _ => $"Restored {restored} windows."
                };
                return Task.FromResult(CapabilityResult.Success(
                    new { layout = "restoreall", restored, message = restoreMessage }, sw.Elapsed));
            }

            // For tile/cascade, use the desktop window
            var desktop = GetDesktopWindow();
            int code = layout switch
            {
                "cascade" => CascadeWindows(desktop, 0, IntPtr.Zero, 0, IntPtr.Zero),
                "vertical" or "sidebyside" or "side-by-side" => TileWindows(desktop, MDITILE_VERTICAL, IntPtr.Zero, 0, IntPtr.Zero),
                _ => TileWindows(desktop, MDITILE_HORIZONTAL, IntPtr.Zero, 0, IntPtr.Zero)
            };
            
            sw.Stop();
            if (code == 0)
            {
                Logger.LogWarning("[CAP-WIN-002] Win32 arrange '{Layout}' returned 0", layout);
                return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.Unsupported,
                    $"Win32 arrange '{layout}' returned 0.", sw.Elapsed));
            }
            
            Logger.LogInformation("[CAP-WIN-002] Windows arranged: {Layout}", layout);
            var message = layout switch
            {
                "cascade" => "Cascaded the windows.",
                "vertical" or "sidebyside" or "side-by-side" => "Arranged the windows side by side.",
                _ => "Tiled the windows."
            };
            return Task.FromResult(CapabilityResult.Success(new { layout, message }, sw.Elapsed));
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-WIN-002] Failed to arrange windows");
            return Task.FromResult(CapabilityResult.Failure(
                CapabilityFailureCause.Unknown, 
                $"Window arrangement error: {ex.Message}", 
                sw.Elapsed));
        }
    }
    
    /// <summary>
    /// Minimize all windows. Shell MinimizeAll is idempotent (Win+D is a toggle: asking twice
    /// restored everything); Win+D is only the fallback if the shell object is unavailable.
    /// </summary>
    private void MinimizeAllWindows()
    {
        try
        {
            ShellWindowCommands.MinimizeAll(_dataDirectory);
            return;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "[CAP-WIN-002] Shell MinimizeAll failed; falling back to Win+D");
        }

        const byte VK_LWIN = 0x5B;
        const byte VK_D = 0x44;
        const uint KEYEVENTF_KEYUP = 0x0002;
        keybd_event(VK_LWIN, 0, 0, UIntPtr.Zero);
        System.Threading.Thread.Sleep(50);
        keybd_event(VK_D, 0, 0, UIntPtr.Zero);
        System.Threading.Thread.Sleep(50);
        keybd_event(VK_D, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        System.Threading.Thread.Sleep(50);
        keybd_event(VK_LWIN, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    private const int MDITILE_HORIZONTAL = 0x0001;
    private const int MDITILE_VERTICAL   = 0x0000;

    [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll")] private static extern int TileWindows(IntPtr hwndParent, uint wHow, IntPtr lpRect, uint cKids, IntPtr lpKids);
    [DllImport("user32.dll")] private static extern int CascadeWindows(IntPtr hwndParent, uint wHow, IntPtr lpRect, uint cKids, IntPtr lpKids);
    [DllImport("user32.dll")] private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.ArrangeWindows,
        Version = SemanticVersion.V1,
        DisplayName = "Arrange Windows",
        Description = "Tiles, cascades, minimizes or restores desktop windows (Win32, no pixel simulation).",
        CategoryCode = "WIN",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Low,
        PermissionScope = "WIN.Arrange",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout = TimeSpan.FromSeconds(3),
        MaxTimeout = TimeSpan.FromSeconds(8),
        SupportsCancellation = false,
        CancellationUnsupportedReason = "Synchronous Win32 arrange.",
        SupportsCompensation = false,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record ArrangeWindowsArgs
{
    [AllowedText("tile", "horizontal", "cascade", "vertical", "sidebyside", "side-by-side", "minimize", "minimizeall", "restore", "restoreall")]
    public string? Layout { get; init; }
}
