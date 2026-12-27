using System.Runtime.InteropServices;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// Shared P/Invoke helper for input automation capabilities (CAP-INPUT-xxx).
/// Uses SendInput API (modern replacement for keybd_event/mouse_event).
/// 
/// References:
/// - SendInput: https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-sendinput
/// - INPUT structure: https://learn.microsoft.com/en-us/windows/win32/api/winuser/ns-winuser-input
/// - Virtual-Key Codes: https://learn.microsoft.com/en-us/windows/win32/inputdev/virtual-key-codes
/// 
/// UIPI (User Interface Privilege Isolation):
/// - SendInput cannot send input to higher-privilege processes (e.g., UAC dialogs, admin apps)
/// - Returns 0 when blocked by UIPI (not an exception)
/// - Handlers should detect this and return appropriate CapabilityResult
/// </summary>
internal static class InputSimulation
{
    // ── Constants ─────────────────────────────────────────────────────────────
    
    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;
    
    // Mouse event flags
    public const uint MOUSEEVENTF_MOVE = 0x0001;
    public const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    public const uint MOUSEEVENTF_LEFTUP = 0x0004;
    public const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    public const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    public const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    public const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    public const uint MOUSEEVENTF_WHEEL = 0x0800;
    public const uint MOUSEEVENTF_HWHEEL = 0x1000;
    public const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    
    // Keyboard event flags
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    public const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;
    private const uint KEYEVENTF_SCANCODE = 0x0008;
    
    // ── P/Invoke ──────────────────────────────────────────────────────────────
    
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    internal static extern IntPtr GetForegroundWindow();
    
    [DllImport("user32.dll")]
    private static extern IntPtr GetMessageExtraInfo();
    
    [DllImport("user32.dll")]
    private static extern short VkKeyScan(char ch);
    
    // ── Structures ────────────────────────────────────────────────────────────
    
    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint Type;
        public INPUTUNION Union;
    }
    
    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT MouseInput;
        [FieldOffset(0)] public KEYBDINPUT KeyboardInput;
    }
    
    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }
    
    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }
    
    // ── Public API ────────────────────────────────────────────────────────────
    
    /// <summary>
    /// Sends a keyboard key press (down + up).
    /// </summary>
    /// <param name="virtualKeyCode">Virtual-Key code (e.g., 0x41 for 'A', 0x0D for Enter)</param>
    /// <returns>True if input was sent successfully; false if blocked by UIPI</returns>
    public static bool SendKeyPress(ushort virtualKeyCode)
    {
        var inputs = new INPUT[2];
        
        // Key down
        inputs[0] = new INPUT
        {
            Type = INPUT_KEYBOARD,
            Union = new INPUTUNION
            {
                KeyboardInput = new KEYBDINPUT
                {
                    wVk = virtualKeyCode,
                    wScan = 0,
                    dwFlags = 0,
                    time = 0,
                    dwExtraInfo = GetMessageExtraInfo()
                }
            }
        };
        
        // Key up
        inputs[1] = new INPUT
        {
            Type = INPUT_KEYBOARD,
            Union = new INPUTUNION
            {
                KeyboardInput = new KEYBDINPUT
                {
                    wVk = virtualKeyCode,
                    wScan = 0,
                    dwFlags = KEYEVENTF_KEYUP,
                    time = 0,
                    dwExtraInfo = GetMessageExtraInfo()
                }
            }
        };
        
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
        return sent == inputs.Length;
    }
    
    /// <summary>
    /// Sends a keyboard key down event (without releasing).
    /// </summary>
    public static bool SendKeyDown(ushort virtualKeyCode)
    {
        var input = new INPUT
        {
            Type = INPUT_KEYBOARD,
            Union = new INPUTUNION
            {
                KeyboardInput = new KEYBDINPUT
                {
                    wVk = virtualKeyCode,
                    wScan = 0,
                    dwFlags = 0,
                    time = 0,
                    dwExtraInfo = GetMessageExtraInfo()
                }
            }
        };
        
        uint sent = SendInput(1, new[] { input }, Marshal.SizeOf(typeof(INPUT)));
        return sent == 1;
    }
    
    /// <summary>
    /// Sends a keyboard key up event.
    /// </summary>
    public static bool SendKeyUp(ushort virtualKeyCode)
    {
        var input = new INPUT
        {
            Type = INPUT_KEYBOARD,
            Union = new INPUTUNION
            {
                KeyboardInput = new KEYBDINPUT
                {
                    wVk = virtualKeyCode,
                    wScan = 0,
                    dwFlags = KEYEVENTF_KEYUP,
                    time = 0,
                    dwExtraInfo = GetMessageExtraInfo()
                }
            }
        };
        
        uint sent = SendInput(1, new[] { input }, Marshal.SizeOf(typeof(INPUT)));
        return sent == 1;
    }
    
    /// <summary>
    /// Types a Unicode character using KEYEVENTF_UNICODE.
    /// Supports characters beyond ASCII (e.g., emoji, non-English text).
    /// </summary>
    public static bool SendUnicodeChar(char character)
    {
        var inputs = new INPUT[2];
        
        // Key down
        inputs[0] = new INPUT
        {
            Type = INPUT_KEYBOARD,
            Union = new INPUTUNION
            {
                KeyboardInput = new KEYBDINPUT
                {
                    wVk = 0,
                    wScan = character,
                    dwFlags = KEYEVENTF_UNICODE,
                    time = 0,
                    dwExtraInfo = GetMessageExtraInfo()
                }
            }
        };
        
        // Key up
        inputs[1] = new INPUT
        {
            Type = INPUT_KEYBOARD,
            Union = new INPUTUNION
            {
                KeyboardInput = new KEYBDINPUT
                {
                    wVk = 0,
                    wScan = character,
                    dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP,
                    time = 0,
                    dwExtraInfo = GetMessageExtraInfo()
                }
            }
        };
        
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
        return sent == inputs.Length;
    }
    
    internal static int NormalizeScreenCoordinate(int coordinate, int extent)
    {
        if (extent <= 0)
            throw new ArgumentOutOfRangeException(nameof(extent));

        // Windows maps normalized values down to pixels. Round up to reach the requested pixel.
        return (int)Math.Clamp((coordinate * 65536L + extent - 1) / extent, 0, 65535);
    }

    /// <summary>
    /// Moves the mouse cursor to absolute coordinates.
    /// </summary>
    /// <param name="x">X coordinate (0-65535, scaled to screen width)</param>
    /// <param name="y">Y coordinate (0-65535, scaled to screen height)</param>
    public static bool MoveMouse(int x, int y)
    {
        var input = new INPUT
        {
            Type = INPUT_MOUSE,
            Union = new INPUTUNION
            {
                MouseInput = new MOUSEINPUT
                {
                    dx = x,
                    dy = y,
                    mouseData = 0,
                    dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE,
                    time = 0,
                    dwExtraInfo = GetMessageExtraInfo()
                }
            }
        };
        
        uint sent = SendInput(1, new[] { input }, Marshal.SizeOf(typeof(INPUT)));
        return sent == 1;
    }
    
    /// <summary>
    /// Sends a mouse button click (down + up).
    /// </summary>
    public static bool SendMouseClick(MouseButton button)
    {
        uint downFlag = button switch
        {
            MouseButton.Left => MOUSEEVENTF_LEFTDOWN,
            MouseButton.Right => MOUSEEVENTF_RIGHTDOWN,
            MouseButton.Middle => MOUSEEVENTF_MIDDLEDOWN,
            _ => throw new ArgumentException($"Unsupported mouse button: {button}")
        };
        
        uint upFlag = button switch
        {
            MouseButton.Left => MOUSEEVENTF_LEFTUP,
            MouseButton.Right => MOUSEEVENTF_RIGHTUP,
            MouseButton.Middle => MOUSEEVENTF_MIDDLEUP,
            _ => throw new ArgumentException($"Unsupported mouse button: {button}")
        };
        
        var inputs = new INPUT[2];
        
        // Button down
        inputs[0] = new INPUT
        {
            Type = INPUT_MOUSE,
            Union = new INPUTUNION
            {
                MouseInput = new MOUSEINPUT
                {
                    dx = 0,
                    dy = 0,
                    mouseData = 0,
                    dwFlags = downFlag,
                    time = 0,
                    dwExtraInfo = GetMessageExtraInfo()
                }
            }
        };
        
        // Button up
        inputs[1] = new INPUT
        {
            Type = INPUT_MOUSE,
            Union = new INPUTUNION
            {
                MouseInput = new MOUSEINPUT
                {
                    dx = 0,
                    dy = 0,
                    mouseData = 0,
                    dwFlags = upFlag,
                    time = 0,
                    dwExtraInfo = GetMessageExtraInfo()
                }
            }
        };
        
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
        return sent == inputs.Length;
    }
    
    /// <summary>
    /// Scrolls the mouse wheel.
    /// </summary>
    /// <param name="delta">Scroll amount (positive = up, negative = down). WHEEL_DELTA = 120.</param>
    /// <param name="horizontal">True for horizontal scroll, false for vertical</param>
    public static bool SendMouseScroll(int delta, bool horizontal = false)
    {
        var input = new INPUT
        {
            Type = INPUT_MOUSE,
            Union = new INPUTUNION
            {
                MouseInput = new MOUSEINPUT
                {
                    dx = 0,
                    dy = 0,
                    mouseData = (uint)delta,
                    dwFlags = horizontal ? MOUSEEVENTF_HWHEEL : MOUSEEVENTF_WHEEL,
                    time = 0,
                    dwExtraInfo = GetMessageExtraInfo()
                }
            }
        };
        
        uint sent = SendInput(1, new[] { input }, Marshal.SizeOf(typeof(INPUT)));
        return sent == 1;
    }
    
    /// <summary>
    /// Gets the virtual-key code for a character.
    /// Returns 0 if the character has no VK mapping (use Unicode input instead).
    /// </summary>
    public static ushort GetVirtualKeyCode(char ch)
    {
        short result = VkKeyScan(ch);
        if (result == -1) return 0; // No VK mapping
        return (ushort)(result & 0xFF); // Low byte = VK code
    }
}

/// <summary>
/// Mouse button enumeration for click operations.
/// </summary>
public enum MouseButton
{
    Left,
    Right,
    Middle
}

/// <summary>
/// Common virtual-key codes for keyboard operations.
/// Full list: https://learn.microsoft.com/en-us/windows/win32/inputdev/virtual-key-codes
/// </summary>
public static class VirtualKeyCodes
{
    // Modifier keys
    public const ushort VK_SHIFT = 0x10;
    public const ushort VK_CONTROL = 0x11;
    public const ushort VK_ALT = 0x12;
    public const ushort VK_LWIN = 0x5B;
    public const ushort VK_RWIN = 0x5C;
    
    // Common keys
    public const ushort VK_RETURN = 0x0D;
    public const ushort VK_ESCAPE = 0x1B;
    public const ushort VK_SPACE = 0x20;
    public const ushort VK_BACK = 0x08;
    public const ushort VK_TAB = 0x09;
    public const ushort VK_DELETE = 0x2E;
    public const ushort VK_INSERT = 0x2D;
    public const ushort VK_HOME = 0x24;
    public const ushort VK_END = 0x23;
    public const ushort VK_PRIOR = 0x21; // Page Up
    public const ushort VK_NEXT = 0x22;  // Page Down
    
    // Arrow keys
    public const ushort VK_LEFT = 0x25;
    public const ushort VK_UP = 0x26;
    public const ushort VK_RIGHT = 0x27;
    public const ushort VK_DOWN = 0x28;
    
    // Function keys
    public const ushort VK_F1 = 0x70;
    public const ushort VK_F2 = 0x71;
    public const ushort VK_F3 = 0x72;
    public const ushort VK_F4 = 0x73;
    public const ushort VK_F5 = 0x74;
    public const ushort VK_F6 = 0x75;
    public const ushort VK_F7 = 0x76;
    public const ushort VK_F8 = 0x77;
    public const ushort VK_F9 = 0x78;
    public const ushort VK_F10 = 0x79;
    public const ushort VK_F11 = 0x7A;
    public const ushort VK_F12 = 0x7B;
    
    // Alphanumeric (0-9, A-Z)
    public const ushort VK_0 = 0x30;
    public const ushort VK_1 = 0x31;
    public const ushort VK_2 = 0x32;
    public const ushort VK_3 = 0x33;
    public const ushort VK_4 = 0x34;
    public const ushort VK_5 = 0x35;
    public const ushort VK_6 = 0x36;
    public const ushort VK_7 = 0x37;
    public const ushort VK_8 = 0x38;
    public const ushort VK_9 = 0x39;
    
    public const ushort VK_A = 0x41;
    public const ushort VK_B = 0x42;
    public const ushort VK_C = 0x43;
    public const ushort VK_D = 0x44;
    public const ushort VK_E = 0x45;
    public const ushort VK_F = 0x46;
    public const ushort VK_G = 0x47;
    public const ushort VK_H = 0x48;
    public const ushort VK_I = 0x49;
    public const ushort VK_J = 0x4A;
    public const ushort VK_K = 0x4B;
    public const ushort VK_L = 0x4C;
    public const ushort VK_M = 0x4D;
    public const ushort VK_N = 0x4E;
    public const ushort VK_O = 0x4F;
    public const ushort VK_P = 0x50;
    public const ushort VK_Q = 0x51;
    public const ushort VK_R = 0x52;
    public const ushort VK_S = 0x53;
    public const ushort VK_T = 0x54;
    public const ushort VK_U = 0x55;
    public const ushort VK_V = 0x56;
    public const ushort VK_W = 0x57;
    public const ushort VK_X = 0x58;
    public const ushort VK_Y = 0x59;
    public const ushort VK_Z = 0x5A;
}
