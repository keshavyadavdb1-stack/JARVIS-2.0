using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests;

public sealed class AuditAndVoiceStabilizationTests
{
    [Theory]
    [InlineData("shutdown")]
    [InlineData("restart")]
    [InlineData("hibernate")]
    public async Task FailedAuditFlushPreventsPowerAction(string state)
    {
        var audit = new FailingAuditSink();
        var invoked = false;
        var handler = new SetPowerStateHandler(audit, NullLogger<SetPowerStateHandler>.Instance,
            _ => invoked = true, () => invoked = true);

        var result = await handler.ExecuteAsync(new SetPowerStateArgs { State = state, DelaySeconds = 0 },
            CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Contains("audit log could not be flushed", result.FailureMessage);
        Assert.Equal(1, audit.FlushCalls);
        Assert.False(invoked);
    }

    [Theory]
    [InlineData(true, CapabilityResultOutcome.Success)]
    [InlineData(false, CapabilityResultOutcome.Failure)]
    public async Task WakePreferenceResultReflectsMemoryCommit(bool committed, CapabilityResultOutcome expected)
    {
        var handler = new SetWakeWordSensitivityHandler(new MemoryWriter(committed),
            NullLogger<SetWakeWordSensitivityHandler>.Instance);

        var result = await handler.ExecuteAsync(new SetWakeWordSensitivityArgs { Sensitivity = 0.7 },
            CancellationToken.None);

        Assert.Equal(expected, result.Outcome);
    }

    private sealed class FailingAuditSink : IAuditSink
    {
        public int FlushCalls { get; private set; }
        public void Write(AuditEntry entry) { }
        public void WriteWithDedup(AuditEntry entry, Guid eventId) { }
        public Task FlushAsync(CancellationToken ct = default)
        {
            FlushCalls++;
            return Task.FromException(new IOException("Test storage failure"));
        }
    }

    private sealed class MemoryWriter(bool committed) : IMemoryWrite
    {
        public Task<MemoryWriteResult> WriteAsync(MemoryWriteRequest request, CancellationToken ct = default) =>
            Task.FromResult(new MemoryWriteResult(committed));
    }
}
