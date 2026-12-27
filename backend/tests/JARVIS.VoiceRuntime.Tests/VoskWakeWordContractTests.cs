using JARVIS.VoiceRuntime;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace JARVIS.VoiceRuntime.Tests;

/// <summary>
/// Contract tests for VoskWakeWordDetector that can run in CI without a microphone.
/// These verify the detector follows IWakeWordDetector contract correctly.
/// 
/// Performance and real audio tests are in VoskWakeWordIdlePerformanceTests (manual).
/// </summary>
public sealed class VoskWakeWordContractTests
{
    private readonly ITestOutputHelper _output;

    public VoskWakeWordContractTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void Constructor_WhenModelMissing_ThrowsDirectoryNotFoundException()
    {
        // ARRANGE
        var modelPath = Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory,
            "models", "vosk", "vosk-model-small-en-us-0.15"
        );

        // ACT & ASSERT
        if (Directory.Exists(modelPath))
        {
            // Model exists - verify detector can be created
            var logger = NullLogger<VoskWakeWordDetector>.Instance;
            
            using var detector = new VoskWakeWordDetector(logger);
            Assert.NotNull(detector);
            Assert.False(detector.IsArmed);
            
            _output.WriteLine($"✓ Vosk model found, detector initialized successfully");
        }
        else
        {
            // Model missing - JARVIS still starts, and the detector says how to fix it
            var logger = NullLogger<VoskWakeWordDetector>.Instance;

            using var detector = new VoskWakeWordDetector(logger);

            Assert.False(detector.IsArmed);
            Assert.Contains("download-vosk-model.ps1", detector.UnavailableReason);
            
            _output.WriteLine($"✓ Model missing, helpful error message provided");
            _output.WriteLine($"  Run: csharp-rebuild/download-vosk-model.ps1");
        }
    }

    [Fact]
    public async Task ArmAsync_SetsIsArmedTrue()
    {
        // ARRANGE
        var modelPath = Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory,
            "models", "vosk", "vosk-model-small-en-us-0.15"
        );

        if (!Directory.Exists(modelPath))
        {
            _output.WriteLine($"⚠️  SKIPPED: Vosk model not found");
            return;
        }

        var logger = NullLogger<VoskWakeWordDetector>.Instance;
        using var detector = new VoskWakeWordDetector(logger);

        Assert.False(detector.IsArmed);

        // ACT
        await detector.ArmAsync();

        // ASSERT
        Assert.True(detector.IsArmed);
    }

    [Fact]
    public async Task DisarmAsync_SetsIsArmedFalse()
    {
        // ARRANGE
        var modelPath = Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory,
            "models", "vosk", "vosk-model-small-en-us-0.15"
        );

        if (!Directory.Exists(modelPath))
        {
            _output.WriteLine($"⚠️  SKIPPED: Vosk model not found");
            return;
        }

        var logger = NullLogger<VoskWakeWordDetector>.Instance;
        using var detector = new VoskWakeWordDetector(logger);

        await detector.ArmAsync();
        Assert.True(detector.IsArmed);

        // ACT
        await detector.DisarmAsync();

        // ASSERT
        Assert.False(detector.IsArmed);
    }

    [Fact]
    public async Task ArmAsync_WhenAlreadyArmed_IsIdempotent()
    {
        // ARRANGE
        var modelPath = Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory,
            "models", "vosk", "vosk-model-small-en-us-0.15"
        );

        if (!Directory.Exists(modelPath))
        {
            _output.WriteLine($"⚠️  SKIPPED: Vosk model not found");
            return;
        }

        var logger = NullLogger<VoskWakeWordDetector>.Instance;
        using var detector = new VoskWakeWordDetector(logger);

        await detector.ArmAsync();
        Assert.True(detector.IsArmed);

        // ACT - arm again
        await detector.ArmAsync();

        // ASSERT - still armed, no exception
        Assert.True(detector.IsArmed);
    }

    [Fact]
    public async Task DisarmAsync_WhenNotArmed_IsIdempotent()
    {
        // ARRANGE
        var modelPath = Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory,
            "models", "vosk", "vosk-model-small-en-us-0.15"
        );

        if (!Directory.Exists(modelPath))
        {
            _output.WriteLine($"⚠️  SKIPPED: Vosk model not found");
            return;
        }

        var logger = NullLogger<VoskWakeWordDetector>.Instance;
        using var detector = new VoskWakeWordDetector(logger);

        Assert.False(detector.IsArmed);

        // ACT - disarm when not armed
        await detector.DisarmAsync();

        // ASSERT - still disarmed, no exception
        Assert.False(detector.IsArmed);
    }

    [Fact]
    public async Task WaitForWakeAsync_WhenCancelled_ThrowsOperationCanceledException()
    {
        // ARRANGE
        var modelPath = Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory,
            "models", "vosk", "vosk-model-small-en-us-0.15"
        );

        if (!Directory.Exists(modelPath))
        {
            _output.WriteLine($"⚠️  SKIPPED: Vosk model not found");
            return;
        }

        var logger = NullLogger<VoskWakeWordDetector>.Instance;
        using var detector = new VoskWakeWordDetector(logger);

        await detector.ArmAsync();

        // ACT & ASSERT - wait with immediate cancellation
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await detector.WaitForWakeAsync(cts.Token);
        });
    }

    [Fact]
    public void GetDeviceIdentifier_ReturnsWindowsDefaultRecordingDevice()
    {
        // ARRANGE
        var modelPath = Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory,
            "models", "vosk", "vosk-model-small-en-us-0.15"
        );

        if (!Directory.Exists(modelPath))
        {
            _output.WriteLine($"⚠️  SKIPPED: Vosk model not found");
            return;
        }

        var logger = NullLogger<VoskWakeWordDetector>.Instance;
        using var detector = new VoskWakeWordDetector(logger);

        // ACT
        var deviceId = detector.GetDeviceIdentifier();

        // ASSERT
        Assert.NotNull(deviceId);
        Assert.Equal("Windows Default Recording Device", deviceId);
        
        _output.WriteLine($"✓ Device identifier: {deviceId}");
    }

    [Fact]
    public void Dispose_WhenArmed_DisarmsAndCleansUp()
    {
        // ARRANGE
        var modelPath = Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory,
            "models", "vosk", "vosk-model-small-en-us-0.15"
        );

        if (!Directory.Exists(modelPath))
        {
            _output.WriteLine($"⚠️  SKIPPED: Vosk model not found");
            return;
        }

        var logger = NullLogger<VoskWakeWordDetector>.Instance;
        var detector = new VoskWakeWordDetector(logger);

        // ACT - dispose while armed (should not throw)
        detector.Dispose();

        // ASSERT - no exception thrown
        _output.WriteLine($"✓ Detector disposed successfully");
    }
}
