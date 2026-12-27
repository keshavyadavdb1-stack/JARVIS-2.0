using System.Text.Json;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using JARVIS.MemoryAndKnowledge;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.MemoryAndKnowledge.Tests;

public sealed class MemoryGovernanceTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"jarvis-gov-{Guid.NewGuid():N}.db");
    private JarvisDatabase _db = null!;
    private MemoryRepository _repo = null!;

    public async Task InitializeAsync()
    {
        _db   = new JarvisDatabase(_dbPath, NullLogger<JarvisDatabase>.Instance);
        await _db.InitializeAsync();
        _repo = new MemoryRepository(_db, NullLogger<MemoryRepository>.Instance);
    }

    public Task DisposeAsync()
    {
        _db.Dispose();
        try { File.Delete(_dbPath); } catch { /* ignore */ }
        return Task.CompletedTask;
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private MemoryGovernance MakeGovernance(IVectorMemoryIndex? vectors = null)
        => new(_repo, new WorkingMemory(), vectors ?? new HashedBagOfWordsVectorIndex(),
               new NoopBus(), NullLogger<MemoryGovernance>.Instance);

    private MemoryWriter MakeWriter(IVectorMemoryIndex? vectors = null)
        => new(_repo, new WorkingMemory(), vectors ?? new HashedBagOfWordsVectorIndex(),
               new NoopBus(), NullLogger<MemoryWriter>.Instance);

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
    public async Task Delete_ArchiveRecord_EvictsCachedCopy()
    {
        var working = new WorkingMemory();
        var vectors = new HashedBagOfWordsVectorIndex();
        var bus = new NoopBus();
        var writer = new MemoryWriter(_repo, working, vectors, bus, NullLogger<MemoryWriter>.Instance);
        var governance = new MemoryGovernance(_repo, working, vectors, bus, NullLogger<MemoryGovernance>.Instance);

        await writer.WriteAsync(MakeRequest("synthetic cached transcript", MemoryRecordType.ConversationArchive));
        var entry = Assert.Single(working.GetRecent());
        var history = new SqliteConversationHistory(_db, NullLogger<SqliteConversationHistory>.Instance);
        var sessionId = Guid.NewGuid().ToString();
        await history.AddLinkedTurnAsync(sessionId, "user", entry.Content, entry.RecordId);
        Assert.Equal(entry.Content, Assert.Single(await history.GetRecentAsync(sessionId)).Content);

        var deletion = await governance.DeleteAsync(new MemorySelector { RecordId = entry.RecordId });

        Assert.True(deletion.Complete);
        Assert.Empty(working.GetRecent());
        Assert.Empty(await history.GetRecentAsync(sessionId));
    }

    [Fact]
    public async Task Delete_SingleRecord_SoftDeletesInDb()
    {
        var vectors = new HashedBagOfWordsVectorIndex();
        var writer  = MakeWriter(vectors);
        await writer.WriteAsync(MakeRequest("content to delete"));
        var id = vectors.Search("content delete", 1)[0].RecordId;

        var gov    = MakeGovernance(vectors);
        var result = await gov.DeleteAsync(new MemorySelector { RecordId = id });
        Assert.True(result.Complete);

        // GetByIdAsync returns null for soft-deleted records
        var record = await _repo.GetByIdAsync(id);
        Assert.Null(record);
    }

    [Fact]
    public async Task Delete_AllRecords_ClearsAll()
    {
        var writer = MakeWriter();
        await writer.WriteAsync(MakeRequest("record one for all-delete"));
        await writer.WriteAsync(MakeRequest("record two for all-delete"));
        await writer.WriteAsync(MakeRequest("record three for all-delete"));

        var gov    = MakeGovernance();
        var result = await gov.DeleteAsync(new MemorySelector { AllRecords = true });
        Assert.True(result.Complete);

        var all = await _repo.GetAllAsync(PrivacyTier.PrivacyCritical);
        Assert.Empty(all);
    }

    [Fact]
    public async Task Delete_NonExistent_ReportsMissing()
    {
        var gov    = MakeGovernance();
        var result = await gov.DeleteAsync(new MemorySelector { RecordId = Guid.NewGuid() });
        // Nothing was deleted, so the caller must not be told it was.
        Assert.False(result.Complete);
        Assert.True(result.RecordMissing);
    }

    [Fact]
    public async Task Correct_UpdatesContent_In_SQLite()
    {
        var vectors = new HashedBagOfWordsVectorIndex();
        var writer  = MakeWriter(vectors);
        await writer.WriteAsync(MakeRequest("original content for correction"));
        var id = vectors.Search("original content", 1)[0].RecordId;

        var gov    = MakeGovernance(vectors);
        var result = await gov.CorrectAsync(id, "corrected updated content value");
        Assert.True(result.Complete);

        var record = await _repo.GetByIdAsync(id);
        Assert.NotNull(record);
        Assert.Equal("corrected updated content value", record.Content);
    }

    [Fact]
    public async Task Correct_NotFound_ReturnsFailure()
    {
        var gov    = MakeGovernance();
        var result = await gov.CorrectAsync(Guid.NewGuid(), "some content");
        Assert.False(result.Complete);
        Assert.NotNull(result.FailureDetail);
    }

    [Fact]
    public async Task Export_AllRecords_ValidJson()
    {
        var writer = MakeWriter();
        await writer.WriteAsync(MakeRequest("export record A"));
        await writer.WriteAsync(MakeRequest("export record B"));

        var gov    = MakeGovernance();
        var export = await gov.ExportAsync(new MemorySelector { AllRecords = true });
        Assert.Equal("application/json", export.ContentType);
        Assert.True(export.Data.Length > 0);

        var json = System.Text.Encoding.UTF8.GetString(export.Data);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        Assert.True(doc.RootElement.GetArrayLength() >= 2);
    }

    [Fact]
    public async Task Export_ById_SingleRecord()
    {
        var vectors = new HashedBagOfWordsVectorIndex();
        var writer  = MakeWriter(vectors);
        await writer.WriteAsync(MakeRequest("first exportable record xyz"));
        await writer.WriteAsync(MakeRequest("second exportable record xyz"));

        var id = vectors.Search("first exportable", 1)[0].RecordId;

        var gov    = MakeGovernance(vectors);
        var export = await gov.ExportAsync(new MemorySelector { RecordId = id });
        Assert.True(export.Data.Length > 0);

        var json = System.Text.Encoding.UTF8.GetString(export.Data);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        Assert.Equal(1, doc.RootElement.GetArrayLength());
    }

    [Fact]
    public async Task Export_EmptySelector_ReturnsEmptyArray()
    {
        var gov    = MakeGovernance();
        // Empty selector — no RecordId, no AllRecords, no Category
        var export = await gov.ExportAsync(new MemorySelector());
        Assert.True(export.Data.Length > 0);

        var json = System.Text.Encoding.UTF8.GetString(export.Data);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        Assert.Equal(0, doc.RootElement.GetArrayLength());
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private sealed class NoopBus : IEventBus
    {
        public void Publish<TEvent>(TEvent evt) where TEvent : JarvisEventBase { }
        public IDisposable Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : JarvisEventBase => new D();
        private sealed class D : IDisposable { public void Dispose() { } }
    }
}
