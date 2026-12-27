using System.Runtime.InteropServices;
using System.Text;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>Inserts literal text directly into a focused Windows RichEditD2D document.</summary>
internal static class NativeEditInput
{
    private const uint GetText = 0x000D;
    private const uint GetTextLength = 0x000E;
    private const uint GetSelection = 0x00B0;
    private const uint ReplaceSelection = 0x00C2;
    private const uint AbortIfHung = 0x0002;
    private const uint TimeoutMs = 1000;

    internal static IntPtr FocusedControl(IntPtr foreground)
    {
        uint thread = GetWindowThreadProcessId(foreground, out var process);
        if (thread == 0 || process == Environment.ProcessId) return IntPtr.Zero;
        var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        return GetGUIThreadInfo(thread, ref info) && info.Active == foreground ? info.Focus : IntPtr.Zero;
    }

    internal static bool IsRichEditDocument(IntPtr window)
    {
        var name = new StringBuilder(32);
        return GetClassName(window, name, name.Capacity) != 0 &&
            name.ToString().Equals("RichEditD2DPT", StringComparison.OrdinalIgnoreCase);
    }

    internal static EditResult Insert(IntPtr editor, string text, Func<bool> stillFocused)
    {
        var expected = ExpectedDocument(editor, text);
        if (!stillFocused()) return EditResult.FocusChanged;

        // EM_REPLACESEL is a system message. Windows marshals its string to the
        // target process and enforces UIPI. TRUE keeps the insertion undoable.
        if (Replace(editor, ReplaceSelection, 1, text, AbortIfHung, TimeoutMs, out _) == IntPtr.Zero)
            return Marshal.GetLastPInvokeError() == 5 ? EditResult.Denied : EditResult.Unconfirmed;

        return expected is not null && string.Equals(expected, ReadDocument(editor), StringComparison.Ordinal)
            ? EditResult.Verified : EditResult.Unconfirmed;
    }

    private static string? ExpectedDocument(IntPtr editor, string text)
    {
        var before = ReadDocument(editor);
        if (before is null || before.AsSpan().ContainsAny('\r', '\n')) return null;

        // RichEdit selection offsets count paragraph boundaries differently from
        // WM_GETTEXT. Verify single-line insertions with directly comparable offsets.
        if (Read(editor, GetSelection, 0, 0, AbortIfHung, TimeoutMs, out var selection) == IntPtr.Zero ||
            selection > uint.MaxValue || selection == uint.MaxValue) return null;
        var start = (int)(selection & 0xFFFF);
        var end = (int)(selection >> 16);
        // A selection that includes RichEdit's terminal paragraph can extend
        // one position beyond the text returned by WM_GETTEXT.
        if (start > end || end > before.Length + 1) return null;
        return before[..Math.Min(start, before.Length)] + text + before[Math.Min(end, before.Length)..];
    }

    internal static string? ReadDocument(IntPtr editor)
    {
        if (Read(editor, GetTextLength, 0, 0, AbortIfHung, TimeoutMs, out var length) == IntPtr.Zero ||
            length > 65535) return null;
        var buffer = new StringBuilder((int)length + 1);
        var ok = ReadText(editor, GetText, (nuint)buffer.Capacity, buffer, AbortIfHung, TimeoutMs, out var copied);
        return ok != IntPtr.Zero && copied == length ? buffer.ToString() : null;
    }

    internal enum EditResult { Verified, Unconfirmed, FocusChanged, Denied }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public uint Size, Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
    private static extern IntPtr Read(IntPtr window, uint message, nuint wParam, nint lParam, uint flags, uint timeout, out nuint result);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr ReadText(IntPtr window, uint message, nuint wParam, StringBuilder text, uint flags, uint timeout, out nuint result);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr Replace(IntPtr window, uint message, nuint wParam, string text, uint flags, uint timeout, out nuint result);
}
