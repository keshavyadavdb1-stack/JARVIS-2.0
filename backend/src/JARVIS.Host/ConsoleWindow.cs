using System.Runtime.InteropServices;
using System.Text;

namespace JARVIS.Host;

/// <summary>JARVIS has no console window. These open one for API key setup and for --console.</summary>
internal static class ConsoleWindow
{
    private const uint ParentProcess = 0xFFFFFFFF;

    /// <summary>Uses the console JARVIS was started from, or opens a new one.</summary>
    public static void UseCallerOrOpen()
    {
        if (!AttachConsole(ParentProcess)) AllocConsole();
        Reconnect();
    }

    public static void Open()
    {
        AllocConsole();
        Reconnect();
    }

    public static void Close()
    {
        FreeConsole();
        // Writing to the closed console would throw.
        Console.SetOut(TextWriter.Null);
        Console.SetError(TextWriter.Null);
    }

    private static void Reconnect()
    {
        // Anything written before this point tied Console to "no output".
        try { Console.OutputEncoding = Encoding.UTF8; }
        catch (IOException) { /* output is redirected */ }
        Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
        Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true });
    }

    [DllImport("kernel32.dll")] private static extern bool AttachConsole(uint processId);
    [DllImport("kernel32.dll")] private static extern bool AllocConsole();
    [DllImport("kernel32.dll")] private static extern bool FreeConsole();
}
