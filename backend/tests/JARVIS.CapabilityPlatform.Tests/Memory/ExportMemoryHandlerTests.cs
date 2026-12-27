using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests.Memory;

public sealed class ExportMemoryHandlerTests
{
    // ── Helpers ───────────────────────────────────────────────────────────

    private static readonly Guid _validGuid = Guid.NewGuid();

    private static ExportMemoryHandler MakeHandler(
        byte[]? exportData = null,
        IReadOnlyList<MemoryRecord>? retrieveHits = null)
    {
        var data     = exportData ?? System.Text.Encoding.UTF8.GetBytes("[{\"id\":\"test\"}]");
        var gov      = new StubMemoryGovernance(data);
        var retrieve = new StubMemoryRetrieve(retrieveHits ?? []);
        return new ExportMemoryHandler(gov, retrieve, NullLogger<ExportMemoryHandler>.Instance);
    }

    private static MemoryRecord FakeRecord(Guid? id = null) => new()
    {
        RecordId                  = id ?? _validGuid,
        RecordType                = MemoryRecordType.ExplicitPreference,
        Content                   = "coffee note",
        SensitivityClassification = PrivacyTier.Internal,
        ProvenanceSource          = "test",
        Confidence                = 1.0,
        CreatedAt                 = DateTimeOffset.UtcNow,
        LastConfirmedAt           = DateTimeOffset.UtcNow
    };

    // ── Tests ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task ValidGuid_ReturnsSuccess()
    {
        var handler = MakeHandler();
        var result  = await handler.ExecuteAsync(
            new ExportMemoryArgs { RecordId = _validGuid.ToString() },
            CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
    }

    [Fact]
    public async Task AllRecordsTrue_ReturnsSuccess()
    {
        var handler = MakeHandler();
        var result  = await handler.ExecuteAsync(
            new ExportMemoryArgs { AllRecords = true },
            CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
    }

    [Fact]
    public async Task NoSelector_ReturnsInvalidValue()
    {
        // BUG-4 regression: no recordId, no query, no allRecords → must return InvalidValue
        var handler = MakeHandler();
        var result  = await handler.ExecuteAsync(
            new ExportMemoryArgs { RecordId = null, AllRecords = null, Query = null },
            CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.InvalidValue, result.FailureCause);
    }

    [Fact]
    public async Task QueryFindsRecord_ReturnsSuccess()
    {
        var handler = MakeHandler(retrieveHits: [FakeRecord()]);
        var result  = await handler.ExecuteAsync(
            new ExportMemoryArgs { Query = "coffee" },
            CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
    }

    [Fact]
    public async Task QueryNoHit_ReturnsNotFound()
    {
        var handler = MakeHandler(retrieveHits: []);
        var result  = await handler.ExecuteAsync(
            new ExportMemoryArgs { Query = "coffee" },
            CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.NotFound, result.FailureCause);
    }

    [Fact]
    public async Task ExportPayload_Has_ContentType_Bytes_ExportedAt()
    {
        var data    = System.Text.Encoding.UTF8.GetBytes("[{\"test\":true}]");
        var handler = MakeHandler(exportData: data);
        var result  = await handler.ExecuteAsync(
            new ExportMemoryArgs { AllRecords = true },
            CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);

        var json    = System.Text.Json.JsonSerializer.Serialize(result.OutputPayload);
        Assert.Contains("contentType", json);
        Assert.Contains("bytes", json);
        Assert.Contains("exportedAt", json);

        // bytes must be > 0
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var bytesVal  = doc.RootElement.GetProperty("bytes").GetInt32();
        Assert.True(bytesVal > 0);
    }

    // ── Stubs ─────────────────────────────────────────────────────────────

    private sealed class StubMemoryGovernance : IMemoryGovernance
    {
        private readonly byte[] _exportData;

        public StubMemoryGovernance(byte[] exportData) => _exportData = exportData;

        public Task<MemoryGovernanceResult> DeleteAsync(MemorySelector selector, CancellationToken ct = default)
            => Task.FromResult(MemoryGovernanceResult.Success());

        public Task<MemoryGovernanceResult> CorrectAsync(Guid recordId, string correctedContent, CancellationToken ct = default)
            => Task.FromResult(MemoryGovernanceResult.Success());

        public Task<MemoryExportResult> ExportAsync(MemorySelector selector, CancellationToken ct = default)
            => Task.FromResult(new MemoryExportResult(_exportData, "application/json", DateTimeOffset.UtcNow));

        public Task<IReadOnlyList<MemoryRecord>> ViewAsync(MemorySelector selector, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<MemoryRecord>>([]);
    }

    private sealed class StubMemoryRetrieve : IMemoryRetrieve
    {
        private readonly IReadOnlyList<MemoryRecord> _hits;

        public StubMemoryRetrieve(IReadOnlyList<MemoryRecord> hits) => _hits = hits;

        public Task<MemoryRetrievalResult> RetrieveAsync(MemoryRetrievalQuery query, CancellationToken ct = default)
            => Task.FromResult(new MemoryRetrievalResult
            {
                Candidates      = _hits,
                IsPartialSource = false,
                CorrelationId   = query.CorrelationId
            });
    }
}
