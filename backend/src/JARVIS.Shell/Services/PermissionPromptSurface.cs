using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using JARVIS.Shell.Views;

namespace JARVIS.Shell.Services;

/// <summary>
/// IFC-PS-02 — IPermissionPromptSurface
/// Renders permission/confirmation prompts and returns the user's decision.
/// Interface Spec §2.1.
///
/// INVARIANT: Never auto-approves. Cancellation, closing or timeout = DenyOnce, never a lasting denial.
/// INVARIANT: Dispatched at DispatcherPriority.Send (elevated priority) —
///            never queued behind ordinary UI paint work (MED-02 correction).
/// </summary>
public sealed class PermissionPromptSurface : IPermissionPromptSurface
{
    public async Task<PermissionGrantScope> ShowPromptAsync(
        ConfirmationPromptSpec promptSpec,
        CancellationToken cancellationToken = default)
    {
        // No UI yet (a command arriving during startup) or already shut down: nobody can
        // answer the prompt, so deny (fail-closed) instead of failing the turn with an exception.
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
            return PermissionGrantScope.DenyOnce;

        // PHASE 2: Use rich confirmation dialog for enhanced UX
        // Elevated priority — never behind ordinary UI work (Interface Spec MED-02)
        return await dispatcher.InvokeAsync(
            () => ShowRichDialog(promptSpec, cancellationToken),
            DispatcherPriority.Send);
    }

    private static PermissionGrantScope ShowRichDialog(
        ConfirmationPromptSpec spec, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return PermissionGrantScope.DenyOnce;   // Fail-closed on cancellation

        // The prompt takes focus. Give it back to the window the user was in, so an approved
        // action (typing, shortcuts, clicks, closing "this window") reaches that window and
        // not JARVIS.
        var previousForeground = GetForegroundWindow();
        var isMouseClick = spec.CapabilityId == CapabilityId.ClickMouse.Value;
        var clickPoint = default(CursorPoint);
        var clickTarget = isMouseClick && GetCursorPos(out clickPoint)
            ? WindowFromPoint(clickPoint)
            : IntPtr.Zero;
        bool? result;
        RichConfirmationDialog dialog;
        try
        {
            dialog = new RichConfirmationDialog(spec);
            WindowOwnership.AttachToMain(dialog);
            // If the command is cancelled while waiting (timeout, new command), close the prompt:
            // an answer given later would be ignored. Closing without a result = Deny.
            var promptDialog = dialog;
            using var closeOnCancel = ct.Register(() =>
                promptDialog.Dispatcher.BeginInvoke(() => { if (promptDialog.IsVisible) promptDialog.Close(); }));
            result = dialog.ShowDialog();
        }
        finally
        {
            if (previousForeground != IntPtr.Zero && IsWindow(previousForeground))
                SetForegroundWindow(previousForeground);
        }

        if (ct.IsCancellationRequested)
            return PermissionGrantScope.DenyOnce;
        // Only a lasting denial the user chose is passed on; closing or Escape leaves DenyOnce.
        if (result != true || dialog.Result.IsDenial())
            return dialog.Result.IsDenial() ? dialog.Result : PermissionGrantScope.DenyOnce;

        // The button that granted permission moved the cursor. Restore the intended point
        // only if Windows still identifies the same target there.
        if (isMouseClick && (clickTarget == IntPtr.Zero || WindowFromPoint(clickPoint) != clickTarget ||
            !SetCursorPos(clickPoint.X, clickPoint.Y)))
            return PermissionGrantScope.DenyOnce;

        return dialog.Result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint { public int X, Y; }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out CursorPoint point);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(CursorPoint point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);

    // Fallback: Keep simple dialog for backwards compatibility
    private static PermissionGrantScope ShowDialog(
        ConfirmationPromptSpec spec, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return PermissionGrantScope.DenyOnce;   // Fail-closed on cancellation

        var dialog = new PermissionPromptDialog(spec);
        WindowOwnership.AttachToMain(dialog);
        var result = dialog.ShowDialog();

        return result == true
            ? dialog.Result
            : PermissionGrantScope.DenyOnce;   // No answer = Deny — NEVER auto-approve
    }
}
