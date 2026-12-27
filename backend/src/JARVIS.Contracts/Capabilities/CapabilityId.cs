namespace JARVIS.Contracts.Capabilities;

/// <summary>
/// Strongly-typed capability identifier following the CAP-&lt;CAT&gt;-&lt;NNN&gt; scheme.
/// Capability Contract Specification §4.
/// Once registered, a capability ID is immutable and never reused even after deprecation.
/// </summary>
public readonly record struct CapabilityId(string Value)
{
    // Version 1 capability IDs — Capability Contract Specification §5
    public static readonly CapabilityId SetSystemVolume       = new("CAP-SYS-001");
    public static readonly CapabilityId SetDisplayBrightness  = new("CAP-SYS-002");
    public static readonly CapabilityId SetPowerState         = new("CAP-SYS-003");
    public static readonly CapabilityId ToggleSystemSetting   = new("CAP-SYS-004");
    public static readonly CapabilityId SearchFiles           = new("CAP-FILE-001");
    public static readonly CapabilityId ReadFileContent       = new("CAP-FILE-002");
    public static readonly CapabilityId MoveFile              = new("CAP-FILE-003");
    public static readonly CapabilityId DeleteFile            = new("CAP-FILE-004");
    public static readonly CapabilityId CreateFolder          = new("CAP-FILE-005");
    public static readonly CapabilityId DeleteFolder          = new("CAP-FILE-006");
    public static readonly CapabilityId OpenFile              = new("CAP-FILE-007");
    public static readonly CapabilityId GetFileInfo           = new("CAP-FILE-008");
    public static readonly CapabilityId CreateFile            = new("CAP-FILE-009");
    public static readonly CapabilityId RenameFile            = new("CAP-FILE-010");
    public static readonly CapabilityId CopyFile              = new("CAP-FILE-011");
    public static readonly CapabilityId VerifyContent         = new("CAP-FILE-012");
    public static readonly CapabilityId FocusWindow           = new("CAP-WIN-001");
    public static readonly CapabilityId ArrangeWindows        = new("CAP-WIN-002");
    public static readonly CapabilityId ListOpenWindows       = new("CAP-WIN-003");
    public static readonly CapabilityId MinimizeWindow        = new("CAP-WIN-004");
    public static readonly CapabilityId MaximizeWindow        = new("CAP-WIN-005");
    public static readonly CapabilityId RestoreWindow         = new("CAP-WIN-006");
    public static readonly CapabilityId CloseWindow           = new("CAP-WIN-007");
    public static readonly CapabilityId ShowDesktop           = new("CAP-WIN-008");
    public static readonly CapabilityId CloseAllWindows       = new("CAP-WIN-009");  // Close every app window (graceful)
    public static readonly CapabilityId LaunchApplication     = new("CAP-PROC-001");
    public static readonly CapabilityId TerminateProcess      = new("CAP-PROC-002");
    public static readonly CapabilityId ListRunningProcesses  = new("CAP-PROC-003");
    public static readonly CapabilityId ControlMediaPlayback  = new("CAP-APP-001");
    public static readonly CapabilityId SendApplicationCommand= new("CAP-APP-002");
    public static readonly CapabilityId NavigateBrowser       = new("CAP-BROW-001");
    public static readonly CapabilityId ExtractPageContent    = new("CAP-BROW-002");
    public static readonly CapabilityId FillWebForm           = new("CAP-BROW-003");
    public static readonly CapabilityId SubmitWebForm         = new("CAP-BROW-004");
    public static readonly CapabilityId SearchYouTube         = new("CAP-BROW-005");  // YouTube search / play in a browser
    public static readonly CapabilityId LocalSearch           = new("CAP-SRCH-001");
    public static readonly CapabilityId WebSearch             = new("CAP-SRCH-002");
    public static readonly CapabilityId CreateReminder        = new("CAP-SCHED-001");
    public static readonly CapabilityId CancelSchedule        = new("CAP-SCHED-002");
    public static readonly CapabilityId ListReminders         = new("CAP-SCHED-003");
    public static readonly CapabilityId GetReminder           = new("CAP-SCHED-004");
    public static readonly CapabilityId ModifyReminder        = new("CAP-SCHED-005");
    public static readonly CapabilityId SnoozeReminder        = new("CAP-SCHED-006");
    public static readonly CapabilityId RecallMemory          = new("CAP-MEM-001");
    public static readonly CapabilityId CorrectMemory         = new("CAP-MEM-002");
    public static readonly CapabilityId DeleteMemory          = new("CAP-MEM-003");
    public static readonly CapabilityId ExportMemory          = new("CAP-MEM-004");
    public static readonly CapabilityId SummarizeText         = new("CAP-AI-001");
    public static readonly CapabilityId GenerateText          = new("CAP-AI-002");
    public static readonly CapabilityId GetSystemHealthReport = new("CAP-DIAG-001");
    public static readonly CapabilityId ExportDiagnosticLogs  = new("CAP-DIAG-002");
    public static readonly CapabilityId GetConfigValue        = new("CAP-CFG-001");
    public static readonly CapabilityId SetConfigValue        = new("CAP-CFG-002");
    public static readonly CapabilityId InstallPlugin         = new("CAP-PLUG-001");
    public static readonly CapabilityId EnableDisablePlugin   = new("CAP-PLUG-002");
    public static readonly CapabilityId GetWeather            = new("CAP-EXT-001");
    public static readonly CapabilityId ComposeEmailDraft     = new("CAP-COMM-001");
    public static readonly CapabilityId SendEmail             = new("CAP-COMM-002");
    
    // ── Workflow Management (NEXT-3: Removed unused workflow capability IDs)
    // Only the workflow capabilities below are implemented.
    public static readonly CapabilityId RunWorkflow           = new("CAP-WFLW-001");
    public static readonly CapabilityId CancelWorkflowRun     = new("CAP-WFLW-002");
    public static readonly CapabilityId ListWorkflows         = new("CAP-WFLW-003");
    
    public static readonly CapabilityId CaptureClipboardNote  = new("CAP-PROD-001");
    public static readonly CapabilityId CreateQuickNote       = new("CAP-PROD-002");
    public static readonly CapabilityId SetVoicePersona       = new("CAP-VOICE-001");
    public static readonly CapabilityId SetWakeWordSensitivity= new("CAP-VOICE-002");
    public static readonly CapabilityId GetCurrentTime        = new("CAP-SYS-006");
    public static readonly CapabilityId IntelligentSystemControl = new("CAP-SYS-010");  // AI-powered full system control
    public static readonly CapabilityId TakeScreenshot           = new("CAP-SYS-011");  // Screen capture
    public static readonly CapabilityId GetCpuInfo               = new("CAP-SYS-012");  // CPU usage and information
    public static readonly CapabilityId GetMemoryInfo            = new("CAP-SYS-013");  // RAM usage and information
    public static readonly CapabilityId GetDiskInfo              = new("CAP-SYS-014");  // Disk space for all drives
    public static readonly CapabilityId GetBatteryInfo           = new("CAP-SYS-015");  // Battery status and percentage
    public static readonly CapabilityId ListProcesses            = new("CAP-SYS-016");  // Running processes with memory/CPU
    public static readonly CapabilityId GetNetworkInfo           = new("CAP-SYS-017");  // Network adapters and connection status

    // ── Vision (CAP-VI-xxx) ──────────────────────────────────────────────────
    public static readonly CapabilityId AnalyzeScreenshot      = new("CAP-VI-001");  // Vision-based screenshot analysis
    public static readonly CapabilityId FindSimilarImages      = new("CAP-VI-002");  // Image similarity search

    // ── Network (CAP-NET-xxx) ─────────────────────────────────────────────────
    public static readonly CapabilityId OpenUrl                   = new("CAP-NET-001");  // Open URL in browser
    public static readonly CapabilityId PingHost                  = new("CAP-NET-002");  // ICMP ping a host
    public static readonly CapabilityId GetPublicIp               = new("CAP-NET-003");  // Get WAN IP address
    public static readonly CapabilityId CheckInternetConnection   = new("CAP-NET-004");  // Check connectivity
    public static readonly CapabilityId SetRadioState             = new("CAP-NET-005");  // Wi-Fi / Bluetooth on/off

    // ── UI Automation (CAP-UI-xxx) ────────────────────────────────────────────
    public static readonly CapabilityId GetActiveWindowInfo       = new("CAP-UI-001");   // Active window title/process/bounds
    public static readonly CapabilityId FindUiElement             = new("CAP-UI-002");   // Find a UI control in a window
    public static readonly CapabilityId ClickUiElement            = new("CAP-UI-003");   // Click a named UI control
    public static readonly CapabilityId GetUiElementText          = new("CAP-UI-004");   // Read text/value from a UI control
    public static readonly CapabilityId TakeDesktopControl        = new("CAP-UI-005");   // Composite desktop control: coordinate window focus, input, and UI automation

    // ── Input Automation (CAP-INPUT-xxx) ──────────────────────────────────────
    public static readonly CapabilityId SendKeystrokes         = new("CAP-INPUT-001");  // Send keyboard input
    public static readonly CapabilityId SendKeyboardShortcut   = new("CAP-INPUT-002");  // Send keyboard shortcuts
    public static readonly CapabilityId MoveMouse              = new("CAP-INPUT-003");  // Move mouse cursor
    public static readonly CapabilityId ClickMouse             = new("CAP-INPUT-004");  // Click mouse buttons
    public static readonly CapabilityId ScrollMouse            = new("CAP-INPUT-005");  // Scroll mouse wheel
    public static readonly CapabilityId TypeText               = new("CAP-INPUT-006");  // Type Unicode text

    public override string ToString() => Value;
    public bool IsEmpty => string.IsNullOrWhiteSpace(Value);
}
