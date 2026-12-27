using System.ComponentModel;
using System.Runtime.InteropServices;
using JARVIS.CapabilityPlatform.Handlers;

namespace JARVIS.CapabilityPlatform.Tests;

public sealed class NativeEditInputTests
{
    [Theory]
    [InlineData("hello world")]
    [InlineData("Hello World!")]
    [InlineData("Keep  TWO spaces")]
    [InlineData("Project Alpha 8462")]
    [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXYZ")]
    [InlineData("abcdefghijklmnopqrstuvwxyz")]
    [InlineData("0123456789")]
    [InlineData("AaBbCc 112233")]
    [InlineData("Hello, sir! How are you?")]
    [InlineData("  leading  internal and trailing  ")]
    [InlineData("Caf\u00e9 \u0939\u093f\u0928\u094d\u0926\u0940 \u4f60\u597d \U0001f642")]
    public void RichEditDocumentRetainsLiteralPayloadAcrossTenInsertions(string text)
    {
        using var editor = new TestEditor();
        for (int i = 0; i < 10; i++)
        {
            editor.SetSelection(0, -1);
            var before = NativeEditInput.ReadDocument(editor.Handle);
            var selection = editor.Selection;
            var result = NativeEditInput.Insert(editor.Handle, text, () => true);
            Assert.True(result == NativeEditInput.EditResult.Verified,
                $"Iteration {i}, before '{before}', selection {selection:X}, after '{NativeEditInput.ReadDocument(editor.Handle)}', result {result}");
            Assert.Equal(text, NativeEditInput.ReadDocument(editor.Handle));
        }
    }

    [Fact]
    public void InsertionReplacesOnlyTheSelectionAndMakesNoEditAfterFocusChanges()
    {
        using var editor = new TestEditor();
        Assert.Equal(NativeEditInput.EditResult.Verified, NativeEditInput.Insert(editor.Handle, "before OLD after", () => true));
        editor.SetSelection(7, 10);
        Assert.Equal(NativeEditInput.EditResult.FocusChanged, NativeEditInput.Insert(editor.Handle, "wrong", () => false));
        Assert.Equal("before OLD after", NativeEditInput.ReadDocument(editor.Handle));
        Assert.Equal(NativeEditInput.EditResult.Verified, NativeEditInput.Insert(editor.Handle, "NEW", () => true));
        Assert.Equal("before NEW after", NativeEditInput.ReadDocument(editor.Handle));
    }

    private sealed class TestEditor : IDisposable
    {
        private readonly IntPtr _library = NativeLibrary.Load(Path.Combine(Environment.SystemDirectory, "Msftedit.dll"));
        public IntPtr Handle { get; }

        public TestEditor()
        {
            // Hidden real Windows RichEdit fixture. It never takes focus or sends keyboard input.
            Handle = CreateWindowEx(0, "RICHEDIT50W", "", 0, 0, 0, 200, 100,
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (Handle != IntPtr.Zero) return;
            var error = Marshal.GetLastWin32Error();
            NativeLibrary.Free(_library);
            throw new Win32Exception(error);
        }

        public nint Selection => SendMessage(Handle, 0x00B0, 0, 0);

        public void SetSelection(int start, int end) => SendMessage(Handle, 0x00B1, start, end);

        public void Dispose()
        {
            DestroyWindow(Handle);
            NativeLibrary.Free(_library);
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowEx(uint extendedStyle, string className, string title, uint style,
            int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr hwnd, uint message, nint wParam, nint lParam);
        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(IntPtr hwnd);
    }
}
