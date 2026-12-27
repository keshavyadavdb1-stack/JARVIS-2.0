using System;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;

namespace JARVIS.Launcher
{
    /// <summary>Starts app\JARVIS.Host.exe, so the package has one obvious program to open.</summary>
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            var app = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "app");
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = Path.Combine(app, "JARVIS.Host.exe"),
                    // JARVIS only takes simple switches: --setup and --console.
                    Arguments = string.Join(" ", args),
                    WorkingDirectory = app,
                    UseShellExecute = false
                });
                return 0;
            }
            catch (Exception ex)
            {
                MessageBox.Show("JARVIS could not be started.\n\nKeep JARVIS.exe together with its \"app\" folder. " +
                    "If you opened it inside a ZIP file, extract the ZIP first.\n\n" + ex.Message,
                    "JARVIS", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }
    }
}
