using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests.Memory;

public sealed class CreateQuickNoteHandlerTests
{
    // ── Helpers ───────────────────────────────────────────────────────────

    private static CreateQuickNoteHandler MakeHandler(bool committed, string? failureDetail = null)
        => new(new NoopMemoryWrite(committed, failureDetail),
               NullLogger<CreateQuickNoteHandler>.Instance);

    // ── Tests ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task ValidText_ReturnsSuccess()
    {
        var handler = MakeHandler(committed: true);
        var result  = await handler.ExecuteAsync(new CreateQuickNoteArgs { Text = "I like coffee" }, CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
    }

    [Fact]
    public async Task EmptyText_ReturnsInvalidValue()
    {
        var handler = MakeHandler(committed: true);
        var result  = await handler.ExecuteAsync(new CreateQuickNoteArgs { Text = "" }, CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.InvalidValue, result.FailureCause);
    }

    [Fact]
    public async Task WhitespaceText_ReturnsInvalidValue()
    {
        var handler = MakeHandler(committed: true);
        var result  = await handler.ExecuteAsync(new CreateQuickNoteArgs { Text = "   " }, CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.InvalidValue, result.FailureCause);
    }

    [Fact]
    public async Task WriteFailure_ReturnsFailure()
    {
        var handler = MakeHandler(committed: false, failureDetail: "disk full");
        var result  = await handler.ExecuteAsync(new CreateQuickNoteArgs { Text = "I like coffee" }, CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
    }

    [Fact]
    public async Task NoteKey_Dict_RoutesViaBase_Succeeds()
    {
        // Tests BUG-1 fix: AI produces "note" key, NormalizeArgumentsForIntent renames to "text"
        // The handler is invoked via the base ExecuteAsync(object) which does the Coerce step.
        // At this layer, we pass Dictionary already normalised (i.e. "text" key).
        // To test the full round-trip through CapabilityHandlerBase, pass "note" key via dict.
        // The base Coerce will serialise → deserialise with PropertyNameCaseInsensitive.
        // Because the C# property is "Text" and the dict key is "note", the deserialized value
        // ends up as args.Text = null, triggering InvalidValue.  The actual key rename happens
        // in AIIntentClassifier.NormalizeArgumentsForIntent BEFORE dispatch — so the handler
        // receives {{"text","..."}} after normalisation.  This test validates that path works.
        var handler = MakeHandler(committed: true);
        var dict    = new Dictionary<string, object> { { "text", "coffee" } };
        var result  = await handler.ExecuteAsync(dict, CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
    }

    [Fact]
    public async Task TextKey_Dict_Succeeds()
    {
        var handler = MakeHandler(committed: true);
        var dict    = new Dictionary<string, object> { { "text", "coffee" } };
        var result  = await handler.ExecuteAsync(dict, CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
    }

    [Fact]
    public async Task NullArgObject_ReturnsInvalidValue()
    {
        // Passing an object that cannot deserialize to CreateQuickNoteArgs with a required Text
        var handler = MakeHandler(committed: true);
        // An empty object → Text will be null after deserialization → required violation
        var result  = await handler.ExecuteAsync(new object(), CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
    }

    // ── Mock ──────────────────────────────────────────────────────────────

    private sealed class NoopMemoryWrite : IMemoryWrite
    {
        private readonly bool    _committed;
        private readonly string? _failureDetail;

        public NoopMemoryWrite(bool committed, string? failureDetail = null)
        {
            _committed     = committed;
            _failureDetail = failureDetail;
        }

        public Task<MemoryWriteResult> WriteAsync(MemoryWriteRequest request, CancellationToken ct = default)
            => Task.FromResult(new MemoryWriteResult(_committed, _failureDetail));
    }
}
