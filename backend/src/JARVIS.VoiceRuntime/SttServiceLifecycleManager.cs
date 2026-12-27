using System.Diagnostics;
using System.IO.Pipes;
using System.Management;
using System.Text;
using Microsoft.Extensions.Logging;

namespace JARVIS.VoiceRuntime;

/// <summary>
/// Manages Python STT server lifecycle: auto-start, health monitoring, auto-restart, graceful shutdown.
/// 
/// EXEC-004 Phase 3: Service lifecycle management for ADR-004 isolated worker compliance.
/// 
/// Responsibilities:
/// - Start Python server on JARVIS startup
/// - Monitor process health, auto-restart on crash (exponential backoff)
/// - Send graceful shutdown command on JARVIS exit
/// - Degrade gracefully if server unavailable (don't crash host)
/// </summary>
public sealed class SttServiceLifecycleManager : IDisposable
{
    private readonly ILogger<SttServiceLifecycleManager> _logger;
    private readonly string _scriptPath;
    private readonly string _workingDirectory;
    private readonly object _lock = new();
    
    private Process? _serverProcess;
    private CancellationTokenSource? _monitorCts;
    private int _restartAttempts = 0;
    private bool _disposed = false;

    // Constants
    private const string PipeName = "jarvis_stt_v1";
    private const int MaxRestartAttempts = 5;
    private const int StableRunResetMs = 60_000;
    private const int BaseRetryDelayMs = 1000; // Exponential backoff base
    private const int MaxRetryDelayMs = 30000; // Cap at 30 seconds
    private const int GracefulShutdownTimeoutMs = 2000;
    private const int ImmediateCrashCheckMs = 500;

    public SttServiceLifecycleManager(ILogger<SttServiceLifecycleManager> logger)
    {
        _logger = logger;

        _scriptPath = JARVIS.Contracts.Common.InstallPaths.Find("python_voice", "google_stt_service.py");
        _workingDirectory = Path.GetDirectoryName(_scriptPath) 
            ?? throw new InvalidOperationException("Could not resolve python_voice directory");
    }

    /// <summary>
    /// Start the Python STT server process and begin health monitoring.
    /// </summary>
    public void EnsureStarted()
    {
        lock (_lock)
        {
            if (_disposed) return;
        }
        Start();
    }

    public void Start(CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_disposed || _serverProcess != null)
            {
                return;
            }

            if (!File.Exists(_scriptPath))
            {
                _logger.LogError("[STT-Lifecycle] google_stt_service.py not found at: {Path}", _scriptPath);
                _logger.LogWarning("[STT-Lifecycle] JARVIS will continue without STT functionality");
                return; // Graceful degradation
            }

            _logger.LogInformation("[STT-Lifecycle] Starting Python STT service...");
            _logger.LogDebug("[STT-Lifecycle] Script path: {Path}", _scriptPath);

            // FIX 1: clean up orphans only when the pipe is actually held; the WMI scan
            // behind it costs up to 2 seconds and is pointless when the pipe is free.
            if (IsPipeHeld())
                CleanupOrphanedProcesses(ct);

            // FIX 2: Ensure pipe is available before starting
            WaitForPipeRelease(5000, ct);

            StartServerProcess();

            // Start health monitoring
            _monitorCts = new CancellationTokenSource();
        }
    }

    /// <summary>
    /// Stop the Python STT server with graceful shutdown attempt, then forced kill if needed.
    /// </summary>
    public void Stop()
    {
        lock (_lock)
        {
            if (_serverProcess == null || _serverProcess.HasExited)
                return;

            _logger.LogInformation("[STT-Lifecycle] Stopping Python STT service...");

            // Cancel monitoring
            _monitorCts?.Cancel();

            try
            {
                // Attempt graceful shutdown via named pipe
                SendGracefulShutdownAsync().GetAwaiter().GetResult();

                // Wait for graceful exit
                if (!_serverProcess.WaitForExit(GracefulShutdownTimeoutMs))
                {
                    _logger.LogWarning("[STT-Lifecycle] Server did not exit gracefully, forcing kill");
                    _serverProcess.Kill();
                    _serverProcess.WaitForExit(1000);
                }
                else
                {
                    _logger.LogInformation("[STT-Lifecycle] Python STT service stopped gracefully");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[STT-Lifecycle] Error during shutdown");
                try
                {
                    if (!_serverProcess.HasExited)
                        _serverProcess.Kill();
                }
                catch { /* ignore kill errors */ }
            }
            finally
            {
                _serverProcess?.Dispose();
                _serverProcess = null;
            }
        }
    }

    private void StartServerProcess()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "python",
                Arguments = $"\"{_scriptPath}\" server",
                WorkingDirectory = _workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                // Windows closes this pipe however JARVIS ends, and the worker exits with it.
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.Environment["JARVIS_STT_EXIT_WITH_PARENT"] = "1";

            _serverProcess = Process.Start(psi);
            if (_serverProcess == null)
            {
                _logger.LogError("[STT-Lifecycle] Failed to start process (Process.Start returned null)");
                return;
            }

            // Enable exit event
            _serverProcess.EnableRaisingEvents = true;
            _serverProcess.Exited += OnServerExited;

            _logger.LogInformation("[STT-Lifecycle] Python STT service started (PID: {Pid})", _serverProcess.Id);

            // Forward stderr to diagnostics log (Python logs to stderr)
            _ = Task.Run(async () =>
            {
                try
                {
                    string? line;
                    while ((line = await _serverProcess.StandardError.ReadLineAsync()) != null)
                        _logger.LogDebug("[STT.py] {Line}", line);
                }
                catch { /* ignore stderr read errors */ }
            });

            // Check for immediate crash (e.g., Python not found, syntax error)
            _ = Task.Delay(ImmediateCrashCheckMs).ContinueWith(t =>
            {
                lock (_lock)
                {
                    if (_serverProcess != null && _serverProcess.HasExited)
                    {
                        var exitCode = _serverProcess.ExitCode;
                        _logger.LogError("[STT-Lifecycle] Server crashed immediately (exit code={Code})", exitCode);
                        // OnServerExited will handle restart logic
                    }
                }
            });

            // Reset the restart counter only once this process has stayed up. Resetting on
            // Process.Start made a crash-on-start loop (e.g. missing pywin32) restart forever.
            var startedProcess = _serverProcess;
            _ = Task.Delay(StableRunResetMs).ContinueWith(_ =>
            {
                lock (_lock)
                {
                    if (ReferenceEquals(_serverProcess, startedProcess) && !startedProcess.HasExited)
                        _restartAttempts = 0;
                }
            });
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.Message.Contains("cannot find") || ex.Message.Contains("not found"))
        {
            _logger.LogError(ex, "[STT-Lifecycle] Python not found in PATH");
            _logger.LogWarning("[STT-Lifecycle] JARVIS will continue without STT functionality");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[STT-Lifecycle] Failed to start Python STT service");
        }
    }

    private void OnServerExited(object? sender, EventArgs e)
    {
        lock (_lock)
        {
            // Check if shutdown was initiated
            if (_monitorCts?.IsCancellationRequested ?? true)
            {
                _logger.LogDebug("[STT-Lifecycle] Server exited during shutdown (expected)");
                return;
            }

            var exitCode = _serverProcess?.ExitCode ?? -1;
            _logger.LogWarning("[STT-Lifecycle] Server exited unexpectedly (exit code={Code})", exitCode);

            _restartAttempts++;
            if (_restartAttempts > MaxRestartAttempts)
            {
                _logger.LogError("[STT-Lifecycle] Max restart attempts ({Max}) exceeded, giving up", MaxRestartAttempts);
                _logger.LogWarning("[STT-Lifecycle] STT will be unavailable until JARVIS restart");
                return;
            }

            var delayMs = GetRetryDelayMs();
            _logger.LogInformation("[STT-Lifecycle] Restarting in {Delay}ms (attempt {Attempt}/{Max})",
                delayMs, _restartAttempts, MaxRestartAttempts);

            // FIX 4: Schedule restart with pipe cleanup verification
            Task.Run(async () =>
            {
                try
                {
                    // Wait for exponential backoff delay
                    await Task.Delay(delayMs, _monitorCts?.Token ?? CancellationToken.None);

                    // FIX 4: Clean up any orphaned processes before restart
                    lock (_lock)
                    {
                        if (!(_monitorCts?.IsCancellationRequested ?? true))
                        {
                            CleanupOrphanedProcesses(_monitorCts?.Token ?? CancellationToken.None);
                            
                            // FIX 4: Wait for pipe to be released before restart
                            WaitForPipeRelease(5000, _monitorCts?.Token ?? CancellationToken.None);
                            
                            StartServerProcess();
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    _logger.LogDebug("[STT-Lifecycle] Restart cancelled");
                }
            });
        }
    }

    private static bool IsPipeHeld()
    {
        try
        {
            using var testPipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut);
            using var timeout = new CancellationTokenSource(100);
            testPipe.ConnectAsync(timeout.Token).GetAwaiter().GetResult();
            return testPipe.IsConnected;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException)
        {
            return false;
        }
    }

    private int GetRetryDelayMs()
    {
        // Exponential backoff: 2^(attempts-1) * 1000ms, capped at 30s
        var delay = (int)(Math.Pow(2, _restartAttempts - 1) * BaseRetryDelayMs);
        return Math.Min(delay, MaxRetryDelayMs);
    }

    /// <summary>
    /// FIX 1: Clean up orphaned Python STT processes from previous JARVIS crashes.
    /// Orphaned processes may hold the named pipe, preventing new service startup.
    /// </summary>
    private void CleanupOrphanedProcesses(CancellationToken ct = default)
    {
        try
        {
            var pythonProcesses = Process.GetProcessesByName("python");
            var serverArguments = $"{(char)34}{_scriptPath}{(char)34} server";
            var cleanedCount = 0;

            foreach (var proc in pythonProcesses)
            {
                try
                {
                    var info = GetProcessInfo(proc.Id);
                    if (info is { } worker
                        && worker.CommandLine.EndsWith(serverArguments, StringComparison.OrdinalIgnoreCase)
                        && HasExited(worker.ParentId))
                    {
                        _logger.LogWarning("[STT-Lifecycle] Killing orphaned Python STT process (PID: {Pid})", proc.Id);
                        proc.Kill();
                        proc.WaitForExit(1000);
                        cleanedCount++;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "[STT-Lifecycle] Could not check/kill process {Pid}", proc.Id);
                }
                finally
                {
                    proc.Dispose();
                }
            }

            if (cleanedCount > 0)
            {
                _logger.LogInformation("[STT-Lifecycle] Cleaned up {Count} orphaned Python STT process(es)", cleanedCount);
                
                // Give Windows time to fully release resources after killing processes
                if (ct.IsCancellationRequested) return;
                System.Threading.Thread.Sleep(500);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[STT-Lifecycle] Could not cleanup orphaned processes (non-fatal)");
        }
    }

    /// <summary>
    /// Get the command line of a process using WMI.
    /// Returns null if process cannot be queried (access denied, process exited, etc.)
    /// </summary>
    private static (string CommandLine, int ParentId)? GetProcessInfo(int processId)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                $"SELECT CommandLine, ParentProcessId FROM Win32_Process WHERE ProcessId = {processId}");
            using var results = searcher.Get();
            var result = results.Cast<ManagementObject>().FirstOrDefault();
            if (result?["CommandLine"] is not string commandLine
                || result["ParentProcessId"] is not uint parentId)
                return null;
            return (commandLine, (int)parentId);
        }
        catch
        {
            return null;
        }
    }

    private static bool HasExited(int parentId)
    {
        if (parentId <= 0) return false;
        try
        {
            using var parent = Process.GetProcessById(parentId);
            return parent.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    /// <summary>
    /// FIX 2: Wait for the named pipe to be released before starting Python service.
    /// Verifies pipe is available by attempting a test connection.
    /// </summary>
    private void WaitForPipeRelease(int timeoutMs, CancellationToken ct = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var logged = false;

        while (stopwatch.ElapsedMilliseconds < timeoutMs)
        {
            try
            {
                // Try to create a test connection to the pipe
                // If pipe doesn't exist or is free, this will fail quickly with specific error
                using var testPipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut);
                
                // Use very short timeout - we're just checking if pipe exists and is busy
                var connectTask = testPipe.ConnectAsync(100);
                connectTask.Wait(100);

                if (testPipe.IsConnected)
                {
                    // Pipe exists and we connected - it's being held by a server
                    // This means cleanup didn't finish yet
                    if (!logged)
                    {
                        _logger.LogDebug("[STT-Lifecycle] Pipe still held by another process, waiting for release...");
                        logged = true;
                    }
                    testPipe.Close();
                    if (ct.IsCancellationRequested) return;
                    if (ct.IsCancellationRequested) return;
                System.Threading.Thread.Sleep(100);
                    continue;
                }
            }
            catch (TimeoutException)
            {
                // Pipe exists but connection timed out - might still be busy
                if (!logged)
                {
                    _logger.LogDebug("[STT-Lifecycle] Pipe connection timeout, waiting for release...");
                    logged = true;
                }
                if (ct.IsCancellationRequested) return;
                System.Threading.Thread.Sleep(100);
                continue;
            }
            catch (IOException)
            {
                // Pipe doesn't exist or is not available for connection - this is good, we can proceed
                if (logged)
                {
                    _logger.LogDebug("[STT-Lifecycle] Pipe released after {Elapsed}ms", stopwatch.ElapsedMilliseconds);
                }
                return;
            }
            catch
            {
                // Any other error means pipe is likely free
                return;
            }
        }

        if (logged)
        {
            _logger.LogWarning("[STT-Lifecycle] Pipe not confirmed released after {Timeout}ms, proceeding with startup (may fail)", timeoutMs);
        }
    }

    private async Task SendGracefulShutdownAsync()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut);
            using var cts = new CancellationTokenSource(1000); // 1s timeout

            await client.ConnectAsync(cts.Token);

            var shutdownCmd = "{\"command\":\"shutdown\"}\n";
            var bytes = Encoding.UTF8.GetBytes(shutdownCmd);
            await client.WriteAsync(bytes, 0, bytes.Length, cts.Token);
            await client.FlushAsync(cts.Token);

            _logger.LogDebug("[STT-Lifecycle] Sent graceful shutdown command");
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("[STT-Lifecycle] Timeout connecting to pipe for graceful shutdown");
        }
        catch (IOException)
        {
            _logger.LogDebug("[STT-Lifecycle] Pipe not available for graceful shutdown (server may already be down)");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[STT-Lifecycle] Failed to send graceful shutdown");
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        Stop();
        _monitorCts?.Dispose();
        _disposed = true;

        _logger.LogDebug("[STT-Lifecycle] Disposed");
    }
}

