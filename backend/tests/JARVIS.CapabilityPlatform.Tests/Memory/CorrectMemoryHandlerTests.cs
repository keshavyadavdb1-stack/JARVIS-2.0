using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests.Memory;

public sealed class CorrectMemoryHandlerTests
{
    // ── Helpers ───────────────────────────────────────────────────────────

    private static readonly Guid _validGuid = Guid.NewGuid();

    private static CorrectMemoryHandler MakeHandler(
        bool complete = true,
        bool partiallyComplete = false,
        string? failureDetail = null,
        IReadOnlyList<MemoryRecord>? retrieveHits = null)
    {
        var gov      = new StubMemoryGovernance(complete, partiallyComplete, failureDetail);
        var retrieve = new StubMemoryRetrieve(retrieveHits ?? []);
        return new CorrectMemoryHandler(gov, retrieve, NullLogger<CorrectMemoryHandler>.Instance);
    }

    private static MemoryRecord FakeRecord(Guid? id = null, string content = "old content") => new()
    {
        RecordId                  = id ?? _validGuid,
        RecordType                = MemoryRecordType.ExplicitPreference,
        Content                   = content,
        SensitivityClassification = PrivacyTier.Internal,
        ProvenanceSource          = "test",
        Confidence                = 1.0,
        CreatedAt                 = DateTimeOffset.UtcNow,
        LastConfirmedAt           = DateTimeOffset.UtcNow
    };

    // ── Tests ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task ValidGuid_And_Content_ReturnsSuccess()
    {
        var handler = MakeHandler(complete: true);
        var result  = await handler.ExecuteAsync(
            new CorrectMemoryArgs { RecordId = _validGuid.ToString(), CorrectedContent = "new content" },
            CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
    }

    [Fact]
    public async Task InvalidGuid_NoQuery_ReturnsInvalidValue()
    {
        var handler = MakeHandler();
        var result  = await handler.ExecuteAsync(
            new CorrectMemoryArgs { RecordId = "not-a-guid", CorrectedContent = "new content" },
            CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.InvalidValue, result.FailureCause);
    }

    [Fact]
    public async Task NullRecordId_WithQuery_FindsRecord_ReturnsSuccess()
    {
        var handler = MakeHandler(complete: true, retrieveHits: [FakeRecord()]);
        var result  = await handler.ExecuteAsync(
            new CorrectMemoryArgs { RecordId = null, Query = "coffee", CorrectedContent = "updated" },
            CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
    }

    [Fact]
    public async Task ConflictingRecords_RequireClarification()
    {
        // Two different saved facts match; copies of one fact are corrected together instead.
        var handler = MakeHandler(retrieveHits: [FakeRecord(content: "badge is 1234"),
                                                 FakeRecord(Guid.NewGuid(), "badge for the gym is 99")]);
        var result = await handler.ExecuteAsync(new CorrectMemoryArgs { Query = "badge", CorrectedContent = "new badge" },
            CancellationToken.None);
        Assert.Equal(CapabilityFailureCause.ClarificationRequired, result.FailureCause);
    }

    [Fact]
    public async Task NullRecordId_WithQuery_NoHit_ReturnsNotFound()
    {
        var handler = MakeHandler(complete: true, retrieveHits: []);
        var result  = await handler.ExecuteAsync(
            new CorrectMemoryArgs { RecordId = null, Query = "coffee", CorrectedContent = "updated" },
            CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.NotFound, result.FailureCause);
    }

    [Fact]
    public async Task EmptyCorrectedContent_ReturnsInvalidValue()
    {
        var handler = MakeHandler();
        var result  = await handler.ExecuteAsync(
            new CorrectMemoryArgs { RecordId = _validGuid.ToString(), CorrectedContent = "" },
            CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.InvalidValue, result.FailureCause);
    }

    [Fact]
    public async Task PartialSuccess_ReturnsPartialSuccess()
    {
        var handler = MakeHandler(complete: false, partiallyComplete: true);
        var result  = await handler.ExecuteAsync(
            new CorrectMemoryArgs { RecordId = _validGuid.ToString(), CorrectedContent = "updated" },
            CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.PartialSuccess, result.Outcome);
    }

    [Fact]
    public async Task NotFound_ReturnsFailure()
    {
        var handler = MakeHandler(complete: false, partiallyComplete: false, failureDetail: "Record not found");
        var result  = await handler.ExecuteAsync(
            new CorrectMemoryArgs { RecordId = _validGuid.ToString(), CorrectedContent = "updated" },
            CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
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
            => Task.FromResult(new MemoryGovernanceResult
            {
                Complete          = _complete,
                PartiallyComplete = _partiallyComplete,
                FailureDetail     = _failureDetail
            });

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
