using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using JARVIS.MemoryAndKnowledge;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.MemoryAndKnowledge.Tests;

public sealed class MemoryWriterTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"jarvis-writer-{Guid.NewGuid():N}.db");
    private JarvisDatabase _db = null!;

    public async Task InitializeAsync()
    {
        _db = new JarvisDatabase(_dbPath, NullLogger<JarvisDatabase>.Instance);
        await _db.InitializeAsync();
    }

    public Task DisposeAsync()
    {
        _db.Dispose();
        try { File.Delete(_dbPath); } catch { /* ignore */ }
        return Task.CompletedTask;
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private MemoryWriter MakeWriter(IEventBus? bus = null, IVectorMemoryIndex? vectors = null)
    {
        var repo = new MemoryRepository(_db, NullLogger<MemoryRepository>.Instance);
        return new MemoryWriter(
            repo,
            new WorkingMemory(),
            vectors ?? new HashedBagOfWordsVectorIndex(),
            bus     ?? new NoopBus(),
            NullLogger<MemoryWriter>.Instance);
    }

    private static MemoryWriteRequest MakeRequest(
        string content,
        MemoryRecordType type = MemoryRecordType.SemanticPersonalMemory,
        PrivacyTier sensitivity = PrivacyTier.Internal)
    => new()
    {
        RecordType                = type,
        Content                   = content,
        SensitivityClassification = sensitivity,
        ProvenanceSource          = "test",
        CorrelationId             = CorrelationId.New()
    };

    // ── Tests ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Write_Commits_To_SQLite()
    {
        var repo   = new MemoryRepository(_db, NullLogger<MemoryRepository>.Instance);
        var writer = new MemoryWriter(repo, new WorkingMemory(), new HashedBagOfWordsVectorIndex(),
                                      new NoopBus(), NullLogger<MemoryWriter>.Instance);

        var result = await writer.WriteAsync(MakeRequest("I like coffee"));
        Assert.True(result.Committed);

        // Retrieve from SQLite by search
        var all = await repo.GetAllAsync(PrivacyTier.PrivacyCritical);
        Assert.Contains(all, r => r.Content == "I like coffee");
    }

    [Fact]
    public async Task Write_Upserts_Vector()
    {
        var vectors = new HashedBagOfWordsVectorIndex();
        var writer  = MakeWriter(vectors: vectors);

        var result = await writer.WriteAsync(MakeRequest("unique bicycle garage content"));
        Assert.True(result.Committed);

        var hits = vectors.Search("bicycle garage", 5);
        Assert.NotEmpty(hits);
        Assert.True(vectors.Contains(hits[0].RecordId));
    }

    [Fact]
    public async Task Write_Pushes_To_WorkingMemory_ForWorkingMemoryType()
    {
        var workingMem = new WorkingMemory();
        var repo       = new MemoryRepository(_db, NullLogger<MemoryRepository>.Instance);
        var writer     = new MemoryWriter(repo, workingMem, new HashedBagOfWordsVectorIndex(),
                                          new NoopBus(), NullLogger<MemoryWriter>.Instance);

        var result = await writer.WriteAsync(MakeRequest("session content", MemoryRecordType.WorkingMemory));
        Assert.True(result.Committed);

        var recent = workingMem.GetRecent(count: 10, maxSensitivity: PrivacyTier.PrivacyCritical);
        Assert.NotEmpty(recent);
    }

    [Fact]
    public async Task Write_DoesNotPush_ForExplicitPreference()
    {
        var workingMem = new WorkingMemory();
        var repo       = new MemoryRepository(_db, NullLogger<MemoryRepository>.Instance);
        var writer     = new MemoryWriter(repo, workingMem, new HashedBagOfWordsVectorIndex(),
                                          new NoopBus(), NullLogger<MemoryWriter>.Instance);

        var result = await writer.WriteAsync(MakeRequest("explicit preference data", MemoryRecordType.ExplicitPreference));
        Assert.True(result.Committed);

        // ExplicitPreference must NOT be pushed to working memory ring buffer
        var recent = workingMem.GetRecent(count: 10, maxSensitivity: PrivacyTier.PrivacyCritical);
        Assert.Empty(recent);
    }

    [Fact]
    public async Task Write_Publishes_EVT10()
    {
        var bus    = new CapturingBus();
        var writer = MakeWriter(bus: bus);

        var result = await writer.WriteAsync(MakeRequest("publish test content"));
        Assert.True(result.Committed);

        var evt = bus.Published.OfType<MemoryWritten>().FirstOrDefault();
        Assert.NotNull(evt);
        Assert.NotEqual(Guid.Empty, evt.RecordId);
    }

    [Fact]
    public async Task Write_Returns_Failure_On_Exception()
    {
        // Dispose the DB to force an exception on the next write attempt
        _db.Dispose();
        var repo   = new MemoryRepository(_db, NullLogger<MemoryRepository>.Instance);
        var writer = new MemoryWriter(repo, new WorkingMemory(), new HashedBagOfWordsVectorIndex(),
                                      new NoopBus(), NullLogger<MemoryWriter>.Instance);

        var result = await writer.WriteAsync(MakeRequest("should fail"));
        Assert.False(result.Committed);
        Assert.NotNull(result.FailureDetail);

        // Re-open DB for DisposeAsync cleanup
        _db = new JarvisDatabase(_dbPath, NullLogger<JarvisDatabase>.Instance);
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private sealed class NoopBus : IEventBus
    {
        public void Publish<TEvent>(TEvent evt) where TEvent : JarvisEventBase { }
        public IDisposable Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : JarvisEventBase => new D();
        private sealed class D : IDisposable { public void Dispose() { } }
    }

    private sealed class CapturingBus : IEventBus
    {
        public List<JarvisEventBase> Published { get; } = [];

        public void Publish<TEvent>(TEvent evt) where TEvent : JarvisEventBase
            => Published.Add(evt);

        public IDisposable Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : JarvisEventBase => new D();
        private sealed class D : IDisposable { public void Dispose() { } }
    }
}
