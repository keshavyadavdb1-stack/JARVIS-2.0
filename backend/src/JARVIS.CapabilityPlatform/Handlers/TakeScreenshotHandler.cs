using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-SYS-011 — TakeScreenshot
/// Captures the screen (full or active window) and saves to Pictures folder.
///
/// Risk: Low (read-only screen capture, saved locally). Idempotent: no (each call produces new file).
/// Security: THR-SYS-01 — captures only visible screen, never intercepts keystrokes or secure desktops.
///
/// Argument contract:
///   { "mode": "full" | "window" | "region" }   — capture mode (default: "full")
///   { "filename": string? }                     — custom filename (default: auto-timestamp)
/// </summary>
public sealed class TakeScreenshotHandler : CapabilityHandlerBase<TakeScreenshotArgs>
{
    public TakeScreenshotHandler(ILogger<TakeScreenshotHandler> logger) : base(logger) { }

    protected override Task<CapabilityResult> ExecuteAsync(TakeScreenshotArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            // Determine output path
            var picturesFolder = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            var screenshotsFolder = Path.Combine(picturesFolder, "JARVIS Screenshots");
            Directory.CreateDirectory(screenshotsFolder);

            var timestamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
            var filename = string.IsNullOrWhiteSpace(args.Filename)
                ? $"Screenshot_{timestamp}.png"
                : args.Filename.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                    ? args.Filename
                    : args.Filename + ".png";

            var outputPath = Path.Combine(screenshotsFolder, filename);

            var mode = args.Mode?.ToLowerInvariant() ?? "full";

            if (mode == "window")
            {
                // Capture the foreground window
                CaptureActiveWindow(outputPath);
            }
            else
            {
                // Default: capture full virtual screen (all monitors)
                CaptureFullScreen(outputPath);
            }

            sw.Stop();
            Logger.LogInformation("[CAP-SYS-011] Screenshot saved to '{Path}' (mode={Mode})", outputPath, mode);

            // Auto-open screenshot in default image viewer
            var opened = false;
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = outputPath,
                    UseShellExecute = true
                };
                System.Diagnostics.Process.Start(psi);
                opened = true;
                Logger.LogDebug("[CAP-SYS-011] Opened screenshot in default viewer");
            }
            catch (Exception openEx)
            {
                Logger.LogWarning(openEx, "[CAP-SYS-011] Could not auto-open screenshot, but file was saved successfully");
                // Don't fail - screenshot was saved successfully
            }

            return Task.FromResult(CapabilityResult.Success(
                new
                {
                    savedTo  = outputPath,
                    filename = filename,
                    mode     = mode,
                    opened   = opened,
                    // F18: only claim it opened when it did.
                    message  = opened ? "Screenshot taken and opened." : $"Screenshot saved to {outputPath}, but I couldn't open it."
                },
                sw.Elapsed));
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-SYS-011] Screenshot failed");
            return Task.FromResult(CapabilityResult.Failure(
                CapabilityFailureCause.Unknown, $"Screenshot failed: {ex.Message}", sw.Elapsed));
        }
    }

    private static void CaptureFullScreen(string outputPath)
    {
        // Get virtual screen bounds (covers all monitors)
        int x      = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int y      = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int width  = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int height = GetSystemMetrics(SM_CYVIRTUALSCREEN);

        if (width <= 0 || height <= 0)
        {
            // Fallback: primary screen only
            width  = GetSystemMetrics(SM_CXSCREEN);
            height = GetSystemMetrics(SM_CYSCREEN);
            x = 0; y = 0;
        }

        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.CopyFromScreen(x, y, 0, 0, new Size(width, height), CopyPixelOperation.SourceCopy);
        bitmap.Save(outputPath, ImageFormat.Png);
    }

    private static void CaptureActiveWindow(string outputPath)
    {
        var hWnd = GetForegroundWindow();
        if (hWnd == IntPtr.Zero)
        {
            CaptureFullScreen(outputPath);
            return;
        }

        if (!GetWindowRect(hWnd, out RECT rect))
        {
            CaptureFullScreen(outputPath);
            return;
        }

        int width  = rect.Right  - rect.Left;
        int height = rect.Bottom - rect.Top;

        if (width <= 0 || height <= 0)
        {
            CaptureFullScreen(outputPath);
            return;
        }

        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.CopyFromScreen(rect.Left, rect.Top, 0, 0, new Size(width, height), CopyPixelOperation.SourceCopy);
        bitmap.Save(outputPath, ImageFormat.Png);
    }

    // ── Win32 P/Invoke ────────────────────────────────────────────────────────
    private const int SM_CXSCREEN       = 0;
    private const int SM_CYSCREEN       = 1;
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN= 78;
    private const int SM_CYVIRTUALSCREEN= 79;

    [DllImport("user32.dll")] private static extern int  GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId     = CapabilityId.TakeScreenshot,
        Version          = SemanticVersion.V1,
        DisplayName      = "Take Screenshot",
        Description      = "Captures the screen (full or active window) and saves to Pictures/JARVIS Screenshots.",
        CategoryCode     = "SYS",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier         = RiskTier.Low,
        PermissionScope  = "SYS.Screenshot",
        IdempotencyClass = IdempotencyClass.NonIdempotent,
        DefaultTimeout   = TimeSpan.FromSeconds(5),
        MaxTimeout       = TimeSpan.FromSeconds(15),
        SupportsCancellation         = false,
        CancellationUnsupportedReason= "Synchronous GDI call — completes in <100ms.",
        SupportsCompensation         = false,
        FullOfflineSupport           = true,
        Visibility                   = CapabilityVisibility.UserInvocable,
        StabilityLevel               = CapabilityStabilityLevel.Stable
    };
}

public sealed record TakeScreenshotArgs
{
    /// <summary>"full" (default) or "window" (active window only)</summary>
    [AllowedText("full", "window")]
    public string? Mode     { get; init; }
    /// <summary>Custom filename without path. Auto-timestamped if null.</summary>
    public string? Filename { get; init; }
}
