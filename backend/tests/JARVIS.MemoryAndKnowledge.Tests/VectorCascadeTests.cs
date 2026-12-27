using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using JARVIS.MemoryAndKnowledge;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.MemoryAndKnowledge.Tests;

public sealed class VectorCascadeTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"jarvis-vec-{Guid.NewGuid():N}.db");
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

    [Fact]
    public async Task Delete_RemovesVectorHit_AndReportsComplete()
    {
        var vectors = new HashedBagOfWordsVectorIndex();
        var repo = new MemoryRepository(_db, NullLogger<MemoryRepository>.Instance);
        var writer = new MemoryWriter(repo, new WorkingMemory(), vectors, new NoopBus(), NullLogger<MemoryWriter>.Instance);
        var gov = new MemoryGovernance(repo, new WorkingMemory(), vectors, new NoopBus(), NullLogger<MemoryGovernance>.Instance);

        var write = await writer.WriteAsync(new MemoryWriteRequest
        {
            RecordType = MemoryRecordType.SemanticPersonalMemory,
            Content = "the red bicycle lives in the garage",
            SensitivityClassification = PrivacyTier.Internal,
            ProvenanceSource = "test",
            CorrelationId = CorrelationId.New()
        });
        Assert.True(write.Committed);

        var hits = vectors.Search("bicycle garage", 5);
        Assert.NotEmpty(hits);
        var id = hits[0].RecordId;
        Assert.True(vectors.Contains(id));

        var deleted = await gov.DeleteAsync(new MemorySelector { RecordId = id });
        Assert.True(deleted.Complete);
        Assert.False(vectors.Contains(id));
        Assert.Empty(vectors.Search("bicycle garage", 5));
    }

    [Fact]
    public async Task Correct_ReembedsSoOldQueryMisses()
    {
        var vectors = new HashedBagOfWordsVectorIndex();
        var repo = new MemoryRepository(_db, NullLogger<MemoryRepository>.Instance);
        var writer = new MemoryWriter(repo, new WorkingMemory(), vectors, new NoopBus(), NullLogger<MemoryWriter>.Instance);
        var gov = new MemoryGovernance(repo, new WorkingMemory(), vectors, new NoopBus(), NullLogger<MemoryGovernance>.Instance);

        await writer.WriteAsync(new MemoryWriteRequest
        {
            RecordType = MemoryRecordType.SemanticPersonalMemory,
            Content = "favorite fruit is mango",
            SensitivityClassification = PrivacyTier.Internal,
            ProvenanceSource = "test",
            CorrelationId = CorrelationId.New()
        });
        var id = vectors.Search("mango", 1)[0].RecordId;

        var result = await gov.CorrectAsync(id, "favorite mineral is quartz");
        Assert.True(result.Complete);
        Assert.True(vectors.Contains(id));
        Assert.DoesNotContain(vectors.Search("mango", 3), h => h.RecordId == id);
        Assert.Contains(vectors.Search("quartz", 3), h => h.RecordId == id);
    }

    private sealed class NoopBus : IEventBus
    {
        public void Publish<TEvent>(TEvent evt) where TEvent : JarvisEventBase { }
        public IDisposable Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : JarvisEventBase => new D();
        private sealed class D : IDisposable { public void Dispose() { } }
    }
}
