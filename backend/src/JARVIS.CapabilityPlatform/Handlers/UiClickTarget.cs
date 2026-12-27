using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>The exact control a click would reach: application, window and element.</summary>
internal sealed record UiClickTarget(
    int ProcessId, string ProcessName, int WindowHandle, string WindowTitle,
    string ElementName, string ElementType, string RuntimeId)
{
    // Windows' own security prompts and settings, which only the user may answer.
    private static readonly HashSet<string> ProtectedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "consent", "CredentialUIBroker", "LogonUI", "LockApp", "SecHealthUI", "SecurityHealthHost",
        "SmartScreen", "UserAccountControlSettings"
    };

    /// <summary>Why this control must never be clicked automatically, or null.</summary>
    internal string? Refusal =>
        ProcessId == Environment.ProcessId ? "JARVIS does not click its own windows."
        : ProcessName.Length == 0 ? "The application behind this control could not be identified."
        : ProtectedProcesses.Contains(ProcessName) ? "Windows security prompts must be answered by you."
        : null;

    internal static UiClickTarget From(AutomationElement element)
    {
        var current = element.Current;
        var window = element;
        for (var parent = TreeWalker.RawViewWalker.GetParent(window);
             parent is not null && parent != AutomationElement.RootElement;
             parent = TreeWalker.RawViewWalker.GetParent(window))
            window = parent;

        string process;
        try { using var owner = Process.GetProcessById(current.ProcessId); process = owner.ProcessName; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { process = ""; }

        return new(current.ProcessId, process, window.Current.NativeWindowHandle, window.Current.Name ?? "",
            current.Name ?? "", current.ControlType?.ProgrammaticName.Replace("ControlType.", "") ?? "",
            string.Join('.', element.GetRuntimeId()));
    }
}

/// <summary>
/// Ties an approved click to the control that was on screen when the prompt was shown. The entry is
/// used once; without one, or when the control is no longer the same, nothing is clicked.
/// </summary>
internal static class UiClickApprovals
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private static readonly ConcurrentDictionary<ClickUiElementArgs, (UiClickTarget Target, DateTimeOffset At)> Shown = new();

    internal static void Remember(ClickUiElementArgs args, UiClickTarget? target)
    {
        foreach (var old in Shown)
            if (DateTimeOffset.UtcNow - old.Value.At >= Lifetime) Shown.TryRemove(old.Key, out _);
        if (target is null) Shown.TryRemove(args, out _);
        else Shown[args] = (target, DateTimeOffset.UtcNow);
    }

    internal static UiClickTarget? Take(ClickUiElementArgs args) =>
        Shown.TryRemove(args, out var entry) && DateTimeOffset.UtcNow - entry.At < Lifetime ? entry.Target : null;
}

/// <summary>A left click at a screen point, only when that point really belongs to the element.</summary>
internal static class UiPointClick
{
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);

    internal static void Click(AutomationElement element)
    {
        var point = element.GetClickablePoint();
        var (width, height) = (GetSystemMetrics(0), GetSystemMetrics(1));
        if (point.X < 0 || point.Y < 0 || point.X >= width || point.Y >= height)
            throw new InvalidOperationException("the control is not on the main screen");

        for (var hit = AutomationElement.FromPoint(point); hit != element; hit = TreeWalker.RawViewWalker.GetParent(hit))
            if (hit is null || hit == AutomationElement.RootElement)
                throw new InvalidOperationException("another window covers the control");

        // SendInput takes 0-65535 across the screen, not pixels.
        if (!InputSimulation.MoveMouse(InputSimulation.NormalizeScreenCoordinate((int)point.X, width),
                InputSimulation.NormalizeScreenCoordinate((int)point.Y, height)) ||
            !InputSimulation.SendMouseClick(MouseButton.Left))
            throw new InvalidOperationException("Windows did not accept the click");
    }
}
