using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

internal sealed class WindowsTestJob : IDisposable
{
    private readonly SafeFileHandle handle = CreateJobObject(IntPtr.Zero, null);

    public WindowsTestJob()
    {
        var limits = new JobLimits();
        limits.Basic.Flags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        if (handle.IsInvalid || !SetInformationJobObject(handle, 9, ref limits, Marshal.SizeOf(limits)))
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error);
        }
    }

    public void Own(Process process)
    {
        if (!AssignProcessToJobObject(handle, process.Handle) && !process.HasExited)
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    public void Dispose() { handle.Dispose(); }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public UIntPtr MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcesses;
        public UIntPtr Affinity;
        public uint Priority, Scheduling;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public BasicLimits Basic;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref JobLimits info, int length);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
}

public static class JarvisWindowsTestSupport
{
    public static IDisposable Own(Process process)
    {
        var job = new WindowsTestJob();
        try { job.Own(process); return job; }
        catch { job.Dispose(); throw; }
    }

    // Use the thread that owns this process's WPF window. This also works for the hidden orb.
    public static bool RequestQuit(int pid)
    {
        bool posted = false;
        EnumWindows(delegate(IntPtr window, IntPtr ignored)
        {
            uint owner;
            uint thread = GetWindowThreadProcessId(window, out owner);
            if (owner != pid) return true;
            var name = new StringBuilder(256);
            GetClassName(window, name, name.Capacity);
            if (!name.ToString().StartsWith("HwndWrapper[", StringComparison.Ordinal)) return true;
            posted = PostThreadMessage(thread, 0x0012, IntPtr.Zero, IntPtr.Zero); // WM_QUIT
            return !posted;
        }, IntPtr.Zero);
        return posted;
    }

    public static int ReadCount(string path, string sql)
    {
        // Windows ships winsqlite3. Open only the controller's synthetic database, read-only.
        IntPtr db;
        int result = sqlite3_open_v2(Utf8(path), out db, 1, IntPtr.Zero);
        try
        {
            if (result != 0) throw new InvalidOperationException("SQLite read-only open failed");
            IntPtr statement;
            result = sqlite3_prepare_v2(db, Utf8(sql), -1, out statement, IntPtr.Zero);
            if (result != 0) throw new InvalidOperationException("SQLite count query could not be prepared");
            try
            {
                if (sqlite3_step(statement) != 100) throw new InvalidOperationException("SQLite count query returned no row");
                return sqlite3_column_int(statement, 0);
            }
            finally { sqlite3_finalize(statement); }
        }
        finally { if (db != IntPtr.Zero) sqlite3_close(db); }
    }

    private static byte[] Utf8(string value) { return Encoding.UTF8.GetBytes(value + "\0"); }
    private delegate bool WindowCallback(IntPtr window, IntPtr parameter);
    [DllImport("user32.dll")]
    private static extern bool EnumWindows(WindowCallback callback, IntPtr parameter);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int maxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostThreadMessage(uint thread, uint message, IntPtr wparam, IntPtr lparam);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_open_v2(byte[] path, out IntPtr db, int flags, IntPtr vfs);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int bytes, out IntPtr statement, IntPtr tail);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_step(IntPtr statement);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_column_int(IntPtr statement, int index);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_finalize(IntPtr statement);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_close(IntPtr db);
}
