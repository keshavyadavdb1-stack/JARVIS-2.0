using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests.Memory;

public sealed class DeleteMemoryHandlerTests
{
    // ── Helpers ───────────────────────────────────────────────────────────

    private static readonly Guid _validGuid = Guid.NewGuid();

    private static DeleteMemoryHandler MakeHandler(
        bool complete = true,
        bool partiallyComplete = false,
        string? failureDetail = null,
        IReadOnlyList<MemoryRecord>? retrieveHits = null)
    {
        var gov      = new StubMemoryGovernance(complete, partiallyComplete, failureDetail);
        var retrieve = new StubMemoryRetrieve(retrieveHits ?? []);
        return new DeleteMemoryHandler(gov, retrieve, NullLogger<DeleteMemoryHandler>.Instance);
    }

    private static MemoryRecord FakeRecord(Guid? id = null) => new()
    {
        RecordId                  = id ?? _validGuid,
        RecordType                = MemoryRecordType.ExplicitPreference,
        Content                   = "coffee preference",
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
        var handler = MakeHandler(complete: true);
        var result  = await handler.ExecuteAsync(
            new DeleteMemoryArgs { RecordId = _validGuid.ToString() },
            CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
    }

    [Fact]
    public async Task AllRecordsTrue_ReturnsSuccess()
    {
        var handler = MakeHandler(complete: true);
        var result  = await handler.ExecuteAsync(
            new DeleteMemoryArgs { AllRecords = true },
            CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
    }

    [Fact]
    public async Task NoGuid_NoQuery_NoAllRecords_ReturnsInvalidValue()
    {
        var handler = MakeHandler();
        var result  = await handler.ExecuteAsync(
            new DeleteMemoryArgs { RecordId = null, Query = null, AllRecords = null },
            CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.InvalidValue, result.FailureCause);
    }

    [Fact]
    public async Task NullGuid_Query_FindsRecord_ReturnsSuccess()
    {
        var handler = MakeHandler(complete: true, retrieveHits: [FakeRecord()]);
        var result  = await handler.ExecuteAsync(
            new DeleteMemoryArgs { RecordId = null, Query = "coffee" },
            CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
    }

    [Fact]
    public async Task NullGuid_Query_NoHit_ReturnsNotFound()
    {
        var handler = MakeHandler(complete: true, retrieveHits: []);
        var result  = await handler.ExecuteAsync(
            new DeleteMemoryArgs { RecordId = null, Query = "coffee" },
            CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.NotFound, result.FailureCause);
    }

    [Fact]
    public async Task PartialCascade_ReturnsPartialSuccess()
    {
        var handler = MakeHandler(complete: false, partiallyComplete: true);
        var result  = await handler.ExecuteAsync(
            new DeleteMemoryArgs { RecordId = _validGuid.ToString() },
            CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.PartialSuccess, result.Outcome);
    }

    [Fact]
    public async Task DeleteFails_ReturnsFailure()
    {
        var handler = MakeHandler(complete: false, partiallyComplete: false, failureDetail: "delete error");
        var result  = await handler.ExecuteAsync(
            new DeleteMemoryArgs { RecordId = _validGuid.ToString() },
            CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
    }

    [Fact]
    public async Task AllRecords_Dict_Succeeds()
    {
        // Tests dict path: {"allRecords":true}
        var handler = MakeHandler(complete: true);
        var dict    = new Dictionary<string, object> { { "allRecords", true } };
        var result  = await handler.ExecuteAsync(dict, CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
    }

    // ── Stubs ─────────────────────────────────────────────────────────────

    private sealed class StubMemoryGovernance : IMemoryGovernance
    {
        private readonly bool    _complete;
        private readonly bool    _partiallyComplete;
        private readonly string? _failureDetail;

        public StubMemoryGovernance(bool complete, bool partiallyComplete, string? failureDetail)
        {
            _complete          = complete;
            _partiallyComplete = partiallyComplete;
            _failureDetail     = failureDetail;
        }

        public Task<MemoryGovernanceResult> DeleteAsync(MemorySelector selector, CancellationToken ct = default)
            => Task.FromResult(new MemoryGovernanceResult
            {
                Complete          = _complete,
                PartiallyComplete = _partiallyComplete,
                FailureDetail     = _failureDetail
            });

        public Task<MemoryGovernanceResult> CorrectAsync(Guid recordId, string correctedContent, CancellationToken ct = default)
            => Task.FromResult(MemoryGovernanceResult.Success());

        public Task<MemoryExportResult> ExportAsync(MemorySelector selector, CancellationToken ct = default)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes("[]");
            return Task.FromResult(new MemoryExportResult(bytes, "application/json", DateTimeOffset.UtcNow));
        }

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
