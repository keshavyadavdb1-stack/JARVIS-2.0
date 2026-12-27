using System.Diagnostics;
using System.Text;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// Runs a fixed script in the built-in Windows PowerShell 5.1, which can call WinRT APIs
/// (radios, media sessions) that this net10.0-windows project has no projection for.
/// Callers insert only validated values into their scripts — never user text.
/// The script's last line containing '|' is its result.
/// </summary>
internal static class WindowsPowerShellScript
{
    /// <summary>Helpers for awaiting WinRT async operations from PowerShell.</summary>
    public const string WinRtPrelude = """
        $ErrorActionPreference = 'Stop'
        Add-Type -AssemblyName System.Runtime.WindowsRuntime
        $asTask = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
        function Await($op, [Type]$t) { $task = $asTask.MakeGenericMethod($t).Invoke($null, @($op)); $task.Wait(-1) | Out-Null; $task.Result }
        """;

    public static async Task<string[]> RunAsync(string script, TimeSpan timeout, CancellationToken ct)
    {
        var exe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var psi = new ProcessStartInfo(exe,
            "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " +
            Convert.ToBase64String(Encoding.Unicode.GetBytes(script)))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("PowerShell could not be started.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(limit.Token);
            var stderr = process.StandardError.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token);
            var line = (await stdout).Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Contains('|'));
            if (line is null)
                throw new InvalidOperationException((await stderr).Trim() is { Length: > 0 } err ? err : "no result");
            return line.Split('|');
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already exited */ }
            if (ct.IsCancellationRequested) throw;
            throw new TimeoutException($"No response within {timeout.TotalSeconds:0} seconds.");
        }
    }
}
