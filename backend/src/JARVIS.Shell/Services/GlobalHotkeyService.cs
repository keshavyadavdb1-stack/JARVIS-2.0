using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Extensions.Logging;

namespace JARVIS.Shell.Services;

/// <summary>
/// Registers Win+J as a system-wide hotkey via Win32 RegisterHotKey.
/// When pressed, fires the HotkeyPressed event regardless of which app has focus.
///
/// Win+J was chosen to match the "J" on the orb.
/// The hotkey is registered on the message-loop window handle (HwndSource)
/// after the orb window is shown so the handle is available.
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    private const int WM_HOTKEY    = 0x0312;
    private const int HOTKEY_ID    = 0xBEEF;   // arbitrary unique ID
    private const uint MOD_WIN     = 0x0008;
    private const uint VK_J        = 0x4A;

    private readonly ILogger<GlobalHotkeyService>? _logger;
    private HwndSource? _source;
    private bool        _registered;

    public GlobalHotkeyService(ILogger<GlobalHotkeyService>? logger = null) => _logger = logger;

    public event EventHandler? HotkeyPressed;

    /// <summary>True only when Windows accepted the Win+J registration.</summary>
    public bool IsRegistered => _registered;

    /// <summary>Why registration failed, or null when it succeeded.</summary>
    public string? RegistrationFailure { get; private set; }

    internal Func<IntPtr, int, uint, uint, bool> RegisterHotKeyImpl { get; init; } = RegisterHotKeyNative;
    internal Action<IntPtr, int> UnregisterHotKeyImpl { get; init; } = (hwnd, id) => UnregisterHotKeyNative(hwnd, id);

    [DllImport("user32.dll", EntryPoint = "RegisterHotKey")]
    private static extern bool RegisterHotKeyNative(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll", EntryPoint = "UnregisterHotKey")]
    private static extern bool UnregisterHotKeyNative(IntPtr hWnd, int id);

    /// <summary>
    /// Register the hotkey on the given window.
    /// Call this after the window's handle is initialized (OnSourceInitialized).
    /// </summary>
    public void Register(Window window)
    {
        try
        {
            var helper = new WindowInteropHelper(window);
            if (helper.Handle == IntPtr.Zero)
            {
                Fail("the orb window has no handle yet");
                return;
            }

            _source = HwndSource.FromHwnd(helper.Handle);
            if (_source is null)
            {
                Fail("the orb window is not ready for a hotkey");
                return;
            }

            _source.AddHook(WndProc);
            _registered = RegisterHotKeyImpl(helper.Handle, HOTKEY_ID, MOD_WIN, VK_J);
            if (!_registered)
            {
                // Win+J may already be used by the system or another app. Report it honestly;
                // the tray icon remains as the activation fallback.
                Fail("Win+J is already in use by another application or blocked by Windows");
                return;
            }

            RegistrationFailure = null;
        }
        catch (Exception ex)
        {
            Fail(ex.Message);
        }
    }

    private void Fail(string reason)
    {
        _registered = false;
        RegistrationFailure = reason;
        _logger?.LogWarning(
            "[Hotkey] Win+J registration failed: {Reason}. Tray activation remains available.", reason);
        System.Diagnostics.Debug.WriteLine(
            $"[Hotkey] Win+J registration failed: {reason}. Tray activation remains available.");
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_ID)
        {
            HotkeyPressed?.Invoke(this, EventArgs.Empty);
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_registered && _source is not null)
        {
            UnregisterHotKeyImpl(_source.Handle, HOTKEY_ID);
            _registered = false;
        }
        _source?.RemoveHook(WndProc);
    }
}
