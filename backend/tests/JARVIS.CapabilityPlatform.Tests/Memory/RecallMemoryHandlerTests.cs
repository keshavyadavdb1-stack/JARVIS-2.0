using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests.Memory;

public sealed class RecallMemoryHandlerTests
{
    // ── Helpers ───────────────────────────────────────────────────────────

    private static RecallMemoryHandler MakeHandler(
        IReadOnlyList<MemoryRecord>? candidates = null,
        bool isPartial = false)
        => new(new StubMemoryRetrieve(candidates ?? [], isPartial),
               NullLogger<RecallMemoryHandler>.Instance);

    private static MemoryRecord FakeRecord(string content = "test content") => new()
    {
        RecordId                  = Guid.NewGuid(),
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
    public async Task ValidQuery_ReturnsSuccess()
    {
        var handler = MakeHandler(candidates: [FakeRecord("coffee note"), FakeRecord("other note")]);
        var result  = await handler.ExecuteAsync(new RecallMemoryArgs { Query = "coffee" }, CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
    }

    [Fact]
    public async Task EmptyQuery_ReturnsSuccess()
    {
        // BUG-3 fix: empty query must succeed (recall-all path)
        var stub    = new StubMemoryRetrieve([], false);
        var handler = new RecallMemoryHandler(stub, NullLogger<RecallMemoryHandler>.Instance);
        var result  = await handler.ExecuteAsync(new RecallMemoryArgs { Query = "" }, CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Equal(string.Empty, stub.LastQuery);
    }

    [Fact]
    public async Task NullQuery_ReturnsSuccess()
    {
        var stub    = new StubMemoryRetrieve([], false);
        var handler = new RecallMemoryHandler(stub, NullLogger<RecallMemoryHandler>.Instance);
        var result  = await handler.ExecuteAsync(new RecallMemoryArgs { Query = null }, CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Equal(string.Empty, stub.LastQuery);
    }

    [Fact]
    public async Task MaxResults_Default_Is5()
    {
        var stub    = new StubMemoryRetrieve([], false);
        var handler = new RecallMemoryHandler(stub, NullLogger<RecallMemoryHandler>.Instance);
        await handler.ExecuteAsync(new RecallMemoryArgs { Query = "x", MaxResults = null }, CancellationToken.None);
        Assert.Equal(5, stub.LastMaxResults);
    }

    [Fact]
    public async Task MaxResults_Clamped_1_When_0()
    {
        var stub    = new StubMemoryRetrieve([], false);
        var handler = new RecallMemoryHandler(stub, NullLogger<RecallMemoryHandler>.Instance);
        await handler.ExecuteAsync(new RecallMemoryArgs { Query = "x", MaxResults = 0 }, CancellationToken.None);
        Assert.Equal(1, stub.LastMaxResults);
    }

    [Fact]
    public async Task MaxResults_Clamped_20_When_100()
    {
        var stub    = new StubMemoryRetrieve([], false);
        var handler = new RecallMemoryHandler(stub, NullLogger<RecallMemoryHandler>.Instance);
        await handler.ExecuteAsync(new RecallMemoryArgs { Query = "x", MaxResults = 100 }, CancellationToken.None);
        Assert.Equal(20, stub.LastMaxResults);
    }

    [Fact]
    public async Task PartialSource_Payload_Has_IsPartialTrue()
    {
        var handler = MakeHandler(candidates: [FakeRecord()], isPartial: true);
        var result  = await handler.ExecuteAsync(new RecallMemoryArgs { Query = "anything" }, CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        // Verify payload is serializable and contains isPartial field
        var json = System.Text.Json.JsonSerializer.Serialize(result.OutputPayload);
        Assert.Contains("isPartial", json);
        Assert.Contains("true", json);
    }

    [Fact]
    public async Task EmptyArgs_Dict_Succeeds()
    {
        // BUG-3 regression: empty dict from AI (no "query" key) must not return InvalidValue
        var handler = MakeHandler();
        var result  = await handler.ExecuteAsync(new Dictionary<string, object>(), CancellationToken.None);
        Assert.NotEqual(CapabilityFailureCause.InvalidValue, result.FailureCause);
    }

    // ── Stub ──────────────────────────────────────────────────────────────

    private sealed class StubMemoryRetrieve : IMemoryRetrieve
    {
        private readonly IReadOnlyList<MemoryRecord> _candidates;
        private readonly bool _isPartial;

        public string  LastQuery      { get; private set; } = string.Empty;
        public int     LastMaxResults { get; private set; }

        public StubMemoryRetrieve(IReadOnlyList<MemoryRecord> candidates, bool isPartial)
        {
            _candidates = candidates;
            _isPartial  = isPartial;
        }

        public Task<MemoryRetrievalResult> RetrieveAsync(MemoryRetrievalQuery query, CancellationToken ct = default)
        {
            LastQuery      = query.Query;
            LastMaxResults = query.MaxResults;
            return Task.FromResult(new MemoryRetrievalResult
            {
                Candidates      = _candidates,
                IsPartialSource = _isPartial,
                CorrelationId   = query.CorrelationId
            });
        }
    }
}
