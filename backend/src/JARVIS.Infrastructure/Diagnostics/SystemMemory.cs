using System.Runtime.InteropServices;

namespace JARVIS.Infrastructure.Diagnostics;

/// <summary>Whole-machine physical memory from GlobalMemoryStatusEx (no WMI/COM overhead).</summary>
public static class SystemMemory
{
    public readonly record struct MemoryInfo(long TotalMb, long UsedMb);

    /// <summary>Total and used physical memory in MB, or null when Windows gives no reading.</summary>
    public static MemoryInfo? Read()
    {
        var status = new MEMORYSTATUSEX { Length = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref status)) return null;
        const double mb = 1024 * 1024;
        var total = (long)Math.Round(status.TotalPhys / mb);
        var used = (long)Math.Round((status.TotalPhys - status.AvailPhys) / mb);
        return total > 0 ? new MemoryInfo(total, used) : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
}
