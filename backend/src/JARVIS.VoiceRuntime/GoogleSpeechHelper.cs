using System.Diagnostics;

namespace JARVIS.VoiceRuntime;

/// <summary>Google recognition goes through a Python helper, which needs Python and three packages.</summary>
public static class GoogleSpeechHelper
{
    // find_spec only looks for the packages; importing them would add seconds to the start.
    private const string Check =
        "import sys, importlib.util as u; sys.exit(0 if all(u.find_spec(m) for m in ('win32pipe', 'pyaudiowpatch', 'speech_recognition')) else 3)";

    /// <summary>False when it cannot work on this PC, so JARVIS should recognize speech offline.</summary>
    public static bool IsInstalled(string python = "python")
    {
        try
        {
            var start = new ProcessStartInfo(python) { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(Check);
            using var process = Process.Start(start);
            if (process is null) return false;
            if (process.WaitForExit(10_000)) return process.ExitCode == 0;
            process.Kill();
            return false;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;   // no Python
        }
    }
}
