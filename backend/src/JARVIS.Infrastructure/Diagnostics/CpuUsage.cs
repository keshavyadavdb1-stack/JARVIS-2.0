using System.Runtime.InteropServices;

namespace JARVIS.Infrastructure.Diagnostics;

/// <summary>
/// Whole-machine CPU usage from GetSystemTimes. The "% Processor Time" counter used before
/// returned exactly 0 in about one of five short samples on a machine that was not idle.
/// </summary>
public static class CpuUsage
{
    // 100 ms keeps the reading representative while a voice/text CPU query answers promptly.
    private static readonly TimeSpan SampleLength = TimeSpan.FromMilliseconds(100);

    public readonly record struct Times(long Idle, long Kernel, long User);

    /// <summary>Usage in percent, or -1 when Windows gives no reading.</summary>
    public static double Read()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return -1;
        var before = new Times(idle, kernel, user);
        Thread.Sleep(SampleLength);
        if (!GetSystemTimes(out idle, out kernel, out user)) return -1;
        return Percent(before, new Times(idle, kernel, user));
    }

    /// <summary>Kernel time includes idle time, so busy time is kernel + user - idle.</summary>
    public static double Percent(Times before, Times after)
    {
        var total = after.Kernel - before.Kernel + (after.User - before.User);
        if (total <= 0) return -1;
        var busy = total - (after.Idle - before.Idle);
        return Math.Round(Math.Clamp(100.0 * busy / total, 0, 100), 1);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out long idleTime, out long kernelTime, out long userTime);
}
