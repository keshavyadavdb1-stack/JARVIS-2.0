using System.Diagnostics;
using JARVIS.VoiceRuntime;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace JARVIS.VoiceRuntime.Tests;

/// <summary>
/// ADR-031 Idle Performance Gate: Wake word detector CPU usage ≤2% average.
/// These tests measure real VoskWakeWordDetector performance to verify
/// it meets the idle-efficiency NFR before replacing IdleSafeVoiceRuntime.
/// 
/// REQUIREMENTS (ADR-031):
/// - Idle CPU ≤2% average when armed
/// - No audio persisted to disk (THR-VOI-01)
/// - Memory footprint reasonable (~100MB for 40MB model + runtime)
/// 
/// TEST STRATEGY:
/// - Arm wake word detector
/// - Measure CPU usage over 30-60 second window
/// - Verify average stays under threshold
/// - Check temp directories for leaked audio files
/// </summary>
public sealed class VoskWakeWordIdlePerformanceTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly ILoggerFactory _loggerFactory;
    private readonly Process _currentProcess;

    public VoskWakeWordIdlePerformanceTests(ITestOutputHelper output)
    {
        _output = output;
        _loggerFactory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Information);
        });
        _currentProcess = Process.GetCurrentProcess();
    }

    [Fact(Skip = "MANUAL: Requires Vosk model download and real microphone. Run locally to verify ADR-031 compliance.")]
    [Trait("Category", "Performance")]
    [Trait("Category", "Manual")]
    public async Task VoskWakeWord_IdleCpuUsage_StaysUnder2Percent()
    {
        var modelPath = FindModel();

        var logger = _loggerFactory.CreateLogger<VoskWakeWordDetector>();
        VoskWakeWordDetector? detector = null;

        try
        {
            detector = new VoskWakeWordDetector(logger, modelPath);
            
            // ACT: Arm detector and measure CPU over 60 seconds
            _output.WriteLine("⏱️  Starting idle CPU measurement (60 seconds)...");
            _output.WriteLine($"   Process: {_currentProcess.ProcessName} (PID {_currentProcess.Id})");
            
            // Arming alone discards the audio: speech is decoded only while something waits for the wake word.
            using var listening = new CancellationTokenSource();
            var wake = detector.WaitForWakeAsync(listening.Token);
            await Task.Delay(500);
            Assert.True(detector.IsArmed, "Detector should be armed");

            var measurements = await MeasureCpuUsageAsync(durationSeconds: 60, sampleIntervalMs: 1000);
            Assert.False(wake.IsCompleted, "Listening stopped early, so the measurement is not valid");
            listening.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wake);

            await detector.DisarmAsync();
            Assert.False(detector.IsArmed, "Detector should be disarmed");

            // ASSERT: Average CPU ≤2%
            var avgCpu = measurements.Average();
            var maxCpu = measurements.Max();
            var p95Cpu = Percentile(measurements, 0.95);

            _output.WriteLine($"\n📊 CPU Usage Statistics:");
            _output.WriteLine($"   Average: {avgCpu:F2}%");
            _output.WriteLine($"   Max:     {maxCpu:F2}%");
            _output.WriteLine($"   P95:     {p95Cpu:F2}%");
            _output.WriteLine($"   Samples: {measurements.Count}");

            // ADR-031 compliance check
            const double MaxAverageCpu = 2.0;
            Assert.True(
                avgCpu <= MaxAverageCpu,
                $"Average CPU {avgCpu:F2}% exceeds ADR-031 threshold of {MaxAverageCpu}%"
            );

            _output.WriteLine($"\n✅ PASS: Idle CPU usage within ADR-031 limits");
        }
        finally
        {
            detector?.Dispose();
        }
    }

    [Fact(Skip = "MANUAL: Requires Vosk model download and real microphone.")]
    [Trait("Category", "Performance")]
    [Trait("Category", "Manual")]
    public async Task VoskWakeWord_IdleMemoryFootprint_IsReasonable()
    {
        // ARRANGE
        var modelPath = FindModel();

        // Force GC to get baseline
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        await Task.Delay(500);

        var memoryBefore = GC.GetTotalMemory(forceFullCollection: true);
        var workingSetBefore = _currentProcess.WorkingSet64;

        _output.WriteLine($"📊 Memory Baseline:");
        _output.WriteLine($"   GC Memory:    {memoryBefore / 1024.0 / 1024.0:F2} MB");
        _output.WriteLine($"   Working Set:  {workingSetBefore / 1024.0 / 1024.0:F2} MB");

        var logger = _loggerFactory.CreateLogger<VoskWakeWordDetector>();
        VoskWakeWordDetector? detector = null;

        try
        {
            // ACT: Load model and arm detector
            detector = new VoskWakeWordDetector(logger, modelPath);
            using var listening = new CancellationTokenSource();
            var wake = detector.WaitForWakeAsync(listening.Token);
            
            // Let it decode for a while
            await Task.Delay(10000);
            Assert.False(wake.IsCompleted, "Listening stopped early, so the measurement is not valid");

            _currentProcess.Refresh();
            var memoryAfter = GC.GetTotalMemory(forceFullCollection: false);
            var workingSetAfter = _currentProcess.WorkingSet64;

            var gcDelta = (memoryAfter - memoryBefore) / 1024.0 / 1024.0;
            var wsDelta = (workingSetAfter - workingSetBefore) / 1024.0 / 1024.0;

            _output.WriteLine($"\n📊 Memory After Loading:");
            _output.WriteLine($"   GC Memory:    {memoryAfter / 1024.0 / 1024.0:F2} MB (+{gcDelta:F2} MB)");
            _output.WriteLine($"   Working Set:  {workingSetAfter / 1024.0 / 1024.0:F2} MB (+{wsDelta:F2} MB)");

            // ASSERT: Memory increase reasonable (model is ~40MB, allow up to 150MB total delta)
            const double MaxMemoryIncreaseMB = 150.0;
            Assert.True(
                wsDelta <= MaxMemoryIncreaseMB,
                $"Working set increased by {wsDelta:F2} MB, exceeds {MaxMemoryIncreaseMB} MB threshold"
            );

            _output.WriteLine($"\n✅ PASS: Memory footprint reasonable for 40MB model");
        }
        finally
        {
            detector?.Dispose();
        }
    }

    [Fact(Skip = "MANUAL: Requires Vosk model download and real microphone.")]
    [Trait("Category", "Security")]
    [Trait("Category", "Manual")]
    public async Task VoskWakeWord_Armed60Seconds_WritesNoAudioFiles()
    {
        // ARRANGE: Monitor temp directory for audio file creation
        var modelPath = FindModel();

        var tempDir = Path.GetTempPath();
        var appDataLocal = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var documentsDir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

        _output.WriteLine($"🔍 Monitoring directories for audio file creation:");
        _output.WriteLine($"   - {tempDir}");
        _output.WriteLine($"   - {appDataLocal}");
        _output.WriteLine($"   - {documentsDir}");

        // Snapshot before
        var audioExtensions = new[] { ".wav", ".mp3", ".ogg", ".flac", ".pcm", ".raw" };
        var filesBefore = SnapshotAudioFiles(new[] { tempDir, appDataLocal, documentsDir }, audioExtensions);

        _output.WriteLine($"   Files before: {filesBefore.Count}");

        var logger = _loggerFactory.CreateLogger<VoskWakeWordDetector>();
        VoskWakeWordDetector? detector = null;

        try
        {
            detector = new VoskWakeWordDetector(logger, modelPath);
            
            // ACT: Arm for 60 seconds (long enough to detect any periodic flushing)
            await detector.ArmAsync();
            _output.WriteLine($"\n⏱️  Detector armed, waiting 60 seconds...");
            
            // Wait with cancellation token (wake word should never trigger without speech)
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                await detector.WaitForWakeAsync(cts.Token);
                // If we get here without cancellation, detector falsely triggered
                Assert.Fail("Wake word detector should not trigger without speech input");
            }
            catch (OperationCanceledException)
            {
                // Expected - 60 seconds elapsed with no wake word
                _output.WriteLine($"   ✓ No false wake detection");
            }

            await detector.DisarmAsync();

            // ASSERT: No new audio files (THR-VOI-01 compliance)
            var filesAfter = SnapshotAudioFiles(new[] { tempDir, appDataLocal, documentsDir }, audioExtensions);
            var newFiles = filesAfter.Except(filesBefore).ToList();

            _output.WriteLine($"\n📊 File System Audit:");
            _output.WriteLine($"   Files after:  {filesAfter.Count}");
            _output.WriteLine($"   New files:    {newFiles.Count}");

            if (newFiles.Any())
            {
                _output.WriteLine($"\n⚠️  New audio files detected:");
                foreach (var file in newFiles)
                {
                    _output.WriteLine($"      - {file}");
                }
            }

            Assert.Empty(newFiles); // THR-VOI-01: MUST NOT persist audio

            _output.WriteLine($"\n✅ PASS: No audio files persisted (THR-VOI-01 compliant)");
        }
        finally
        {
            detector?.Dispose();
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // Helper Methods
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>The downloaded model. These tests fail without it: passing would claim a check that never ran.</summary>
    private static string FindModel()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var model = Path.Combine(dir.FullName, "models", "vosk", "vosk-model-small-en-us-0.15");
            if (Directory.Exists(model)) return model;
        }
        throw new DirectoryNotFoundException("Vosk model not found. Run backend\\download-vosk-model.ps1 first.");
    }

    private async Task<List<double>> MeasureCpuUsageAsync(int durationSeconds, int sampleIntervalMs)
    {
        var measurements = new List<double>();
        var stopwatch = Stopwatch.StartNew();
        
        // Initial sample
        var startTime = _currentProcess.TotalProcessorTime;
        var startStopwatch = Stopwatch.GetTimestamp();

        while (stopwatch.Elapsed.TotalSeconds < durationSeconds)
        {
            await Task.Delay(sampleIntervalMs);
            
            _currentProcess.Refresh();
            var endTime = _currentProcess.TotalProcessorTime;
            var endStopwatch = Stopwatch.GetTimestamp();

            var cpuUsedMs = (endTime - startTime).TotalMilliseconds;
            var totalElapsedMs = (endStopwatch - startStopwatch) / (Stopwatch.Frequency / 1000.0);
            var cpuUsagePercent = (cpuUsedMs / totalElapsedMs) * 100.0 / Environment.ProcessorCount;

            measurements.Add(cpuUsagePercent);

            // Update for next iteration
            startTime = endTime;
            startStopwatch = endStopwatch;

            // Periodic progress
            if (measurements.Count % 10 == 0)
            {
                var currentAvg = measurements.Average();
                _output.WriteLine($"   {stopwatch.Elapsed.TotalSeconds:F0}s - Avg CPU: {currentAvg:F2}%");
            }
        }

        return measurements;
    }

    private static double Percentile(List<double> values, double percentile)
    {
        if (values.Count == 0) return 0;
        
        var sorted = values.OrderBy(x => x).ToList();
        var index = (int)Math.Ceiling(percentile * sorted.Count) - 1;
        return sorted[Math.Max(0, Math.Min(index, sorted.Count - 1))];
    }

    private static HashSet<string> SnapshotAudioFiles(string[] directories, string[] extensions)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in directories)
        {
            if (!Directory.Exists(dir))
                continue;

            try
            {
                foreach (var ext in extensions)
                {
                    var matches = Directory.EnumerateFiles(dir, $"*{ext}", SearchOption.TopDirectoryOnly);
                    foreach (var file in matches)
                    {
                        files.Add(file);
                    }
                }
            }
            catch (UnauthorizedAccessException)
            {
                // Skip directories we can't access
            }
        }

        return files;
    }

    public void Dispose()
    {
        _loggerFactory?.Dispose();
    }
}
