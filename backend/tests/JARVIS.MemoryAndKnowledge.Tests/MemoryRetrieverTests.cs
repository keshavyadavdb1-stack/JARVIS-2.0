using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using JARVIS.MemoryAndKnowledge;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.MemoryAndKnowledge.Tests;

public sealed class MemoryRetrieverTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"jarvis-retriever-{Guid.NewGuid():N}.db");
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

    private MemoryRetriever MakeRetriever(IVectorMemoryIndex? vectors = null)
        => new(_repo, new WorkingMemory(), vectors ?? new HashedBagOfWordsVectorIndex(),
               NullLogger<MemoryRetriever>.Instance);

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

    private static MemoryRetrievalQuery MakeQuery(
        string query = "",
        PrivacyTier ceiling = PrivacyTier.PrivacyCritical,
        int maxResults = 20)
    => new()
    {
        Query             = query,
        SensitivityCeiling = ceiling,
        CorrelationId     = CorrelationId.New(),
        Deadline          = TimeSpan.FromSeconds(5),
        MaxResults        = maxResults
    };

    // ── Tests ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("", PrivacyTier.Internal, 2)]
    [InlineData("batchtoken", PrivacyTier.Internal, 2)]
    [InlineData("", PrivacyTier.Sensitive, 4)]
    [InlineData("batchtoken", PrivacyTier.Sensitive, 4)]
    [InlineData("batchtoken", PrivacyTier.PrivacyCritical, 6)]
    public async Task RepositoryCeilingsFilterBeforeLimitAndDecodeLegacyTiers(string text, PrivacyTier ceiling, int count)
    {
        var tiers = new[] { "0", " Internal ", "1", "Sensitive", "2", "PrivacyCritical", "-1", "4", "1.5", "corrupt", "" };
        foreach (var tier in tiers)
        {
            var record = await MakeWriter().WriteAsync(MakeRequest("batchtoken " + tier));
            await _db.ExecuteWriteAsync(async conn =>
            {
                using var command = conn.CreateCommand();
                command.CommandText = "UPDATE memory_records SET sensitivity = @tier WHERE id = @id";
                command.Parameters.AddWithValue("@tier", tier);
                command.Parameters.AddWithValue("@id", record.RecordId!.Value.ToString());
                await command.ExecuteNonQueryAsync();
            });
            if (tier == "corrupt") Assert.Null(await _repo.GetByIdAsync(record.RecordId!.Value));
        }

        var records = await _repo.SearchAsync(MakeQuery(text, ceiling, count));
        Assert.Equal(count, records.Count);
        var overview = await _repo.GetAllAsync(ceiling);
        Assert.Equal(count, overview.Count);
        Assert.All(overview.Concat(records), r => Assert.InRange(r.SensitivityClassification, PrivacyTier.Internal, ceiling));
        Assert.Empty(await _repo.SearchAsync(MakeQuery(text, (PrivacyTier)99)));
    }

    [Fact]
    public async Task VectorCandidatesAreRecheckedAgainstTheAuthoritativeTier()
    {
        var vectors = new HashedBagOfWordsVectorIndex();
        var writer = MakeWriter();
        var allowed = await writer.WriteAsync(MakeRequest("unrelated public text"));
        var restricted = await writer.WriteAsync(MakeRequest("unrelated restricted text", sensitivity: PrivacyTier.CloudExcluded));
        vectors.Upsert(allowed.RecordId!.Value, "syntheticvectorprobe");
        vectors.Upsert(restricted.RecordId!.Value, "syntheticvectorprobe");

        var result = await MakeRetriever(vectors).RetrieveAsync(MakeQuery("syntheticvectorprobe", PrivacyTier.Internal));
        Assert.Equal(allowed.RecordId.Value, Assert.Single(result.Candidates).RecordId);
    }

    [Fact]
    public async Task LinkedConversationDoesNotReturnRestrictedOrExpiredArchiveRows()
    {
        var writer = MakeWriter();
        var history = new SqliteConversationHistory(_db, NullLogger<SqliteConversationHistory>.Instance);
        var session = Guid.NewGuid().ToString();
        var request = MakeRequest("User: visible archive", MemoryRecordType.ConversationArchive, PrivacyTier.Sensitive);
        var visible = await writer.WriteAsync(request);
        var restricted = await writer.WriteAsync(request with
        {
            Content = "User: restricted archive", SensitivityClassification = PrivacyTier.CloudExcluded
        });
        var expired = await writer.WriteAsync(request with
        {
            Content = "User: expired archive", ExpiresAt = DateTimeOffset.UtcNow.AddDays(-1)
        });
        foreach (var id in new[] { visible.RecordId, restricted.RecordId, expired.RecordId })
            await history.AddLinkedTurnAsync(session, "user", "", id!.Value);
        Assert.Equal("visible archive", Assert.Single(await history.GetRecentAsync(session)).Content);
    }

    [Fact]
    public async Task Retrieve_ByKeyword_HitsStoredRecord()
    {
        var writer    = MakeWriter();
        await writer.WriteAsync(MakeRequest("I like coffee very much"));

        var retriever = MakeRetriever();
        var result    = await retriever.RetrieveAsync(MakeQuery("coffee"));
        Assert.Contains(result.Candidates, c => c.Content.Contains("coffee"));
    }

    [Fact]
    public async Task EmptyQuery_Returns_All_Records()
    {
        var writer = MakeWriter();
        await writer.WriteAsync(MakeRequest("record alpha"));
        await writer.WriteAsync(MakeRequest("record beta"));
        await writer.WriteAsync(MakeRequest("record gamma"));

        var retriever = MakeRetriever();
        var result    = await retriever.RetrieveAsync(MakeQuery("", maxResults: 50));
        Assert.True(result.Candidates.Count >= 3);
    }

    [Fact]
    public async Task SensitivityCeiling_Filters_HighSensitivity()
    {
        var writer = MakeWriter();
        // Write a PrivacyCritical record
        await writer.WriteAsync(MakeRequest("critical secret data", sensitivity: PrivacyTier.PrivacyCritical));

        var retriever = MakeRetriever();
        // Retrieve with ceiling = Sensitive — must NOT return PrivacyCritical records
        var result = await retriever.RetrieveAsync(MakeQuery("critical secret", ceiling: PrivacyTier.Sensitive));
        Assert.DoesNotContain(result.Candidates, c =>
            c.SensitivityClassification > PrivacyTier.Sensitive);
    }

    [Fact]
    public async Task MaxResults_Limits_Return()
    {
        var writer = MakeWriter();
        for (int i = 0; i < 5; i++)
            await writer.WriteAsync(MakeRequest($"apple fruit record {i}"));

        var retriever = MakeRetriever();
        var result    = await retriever.RetrieveAsync(MakeQuery("apple", maxResults: 2));
        Assert.True(result.Candidates.Count <= 2);
    }

    [Fact]
    public async Task FTS_Updated_After_Correct_Via_Trigger()
    {
        // BUG-5 fix: V009 FTS triggers must keep FTS index in sync after UpdateContentAsync
        var vectors   = new HashedBagOfWordsVectorIndex();
        var writer    = MakeWriter(vectors);
        await writer.WriteAsync(MakeRequest("old fashioned phrase for testing triggers"));

        // Retrieve old content via FTS to confirm it was indexed
        var retriever = MakeRetriever(vectors);
        var before    = await retriever.RetrieveAsync(MakeQuery("fashioned phrase"));
        var record    = before.Candidates.FirstOrDefault(c => c.Content.Contains("fashioned phrase"));
        Assert.NotNull(record);

        // Update via repo (triggers the V009 AFTER UPDATE trigger)
        await _repo.UpdateContentAsync(record.RecordId, "completely different quartz crystal content");

        // FTS must now find the new content
        var after = await retriever.RetrieveAsync(MakeQuery("quartz crystal"));
        Assert.Contains(after.Candidates, c => c.RecordId == record.RecordId);
    }

    [Fact]
    public async Task FTS_NoHit_After_SoftDelete()
    {
        // BUG-5: after soft-delete the FTS trigger should blank the FTS entry
        var vectors = new HashedBagOfWordsVectorIndex();
        var writer  = MakeWriter(vectors);
        await writer.WriteAsync(MakeRequest("unique xylophone rhubarb content for delete test"));

        var retriever = MakeRetriever(vectors);
        var before    = await retriever.RetrieveAsync(MakeQuery("xylophone rhubarb"));
        var record    = before.Candidates.FirstOrDefault(c => c.Content.Contains("xylophone"));
        Assert.NotNull(record);

        // Soft-delete (triggers V009 AFTER UPDATE trigger which blanks FTS entry)
        await _repo.SoftDeleteAsync(record.RecordId);

        // FTS and LIKE-based search must both return 0 hits (is_deleted=1)
        var after = await retriever.RetrieveAsync(MakeQuery("xylophone rhubarb"));
        Assert.DoesNotContain(after.Candidates, c => c.RecordId == record.RecordId);
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    [Fact]
    public async Task ExplicitRecall_RequiresWholeTopic_AndPreservesDistinctCurrentValues()
    {
        var writer = MakeWriter();
        foreach (var fact in new[] { "badge code 71", "badge code 71", "badge code 19", "badge codename Alice" })
            await writer.WriteAsync(MakeRequest(fact));
        await writer.WriteAsync(MakeRequest("badge code 12") with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) });
        var query = MakeQuery("badge code") with
        {
            MatchFactTopic = true,
            RequestingCapabilityId = JARVIS.Contracts.Capabilities.CapabilityId.RecallMemory.Value,
            SourceFilter = [MemoryRecordType.SemanticPersonalMemory]
        };
        var retriever = MakeRetriever();
        var result = await retriever.RetrieveAsync(query);
        Assert.Equal(new[] { "badge code 19", "badge code 71" }, result.Candidates.Select(r => r.Content).Order());
        Assert.Empty((await retriever.RetrieveAsync(query with { Query = "badge issuer" })).Candidates);
        var expired = await retriever.RetrieveAsync(query with { Query = "badge code 12" });
        Assert.True(expired.HasExpiredMatch);
        Assert.Empty(expired.Candidates);
    }

    [Fact]
    public async Task ConcurrentRepeatedQuickNote_ReusesStoredIdentity()
    {
        var writer = MakeWriter();
        var note = MakeRequest("badge code 71", MemoryRecordType.ExplicitPreference) with { ProvenanceSource = "user:quick-note" };
        var writes = await Task.WhenAll(writer.WriteAsync(note), writer.WriteAsync(note));
        Assert.All(writes, result => Assert.True(result.Committed));
        Assert.Equal(writes[0].RecordId, writes[1].RecordId);
        Assert.Single(await _repo.SearchAsync(MakeQuery()));
    }

    [Fact]
    public async Task TemporaryNoteIsVisibleOnlyToItsSessionAndNeverPersisted()
    {
        var working = new WorkingMemory();
        var vectors = new HashedBagOfWordsVectorIndex();
        var writer = new MemoryWriter(_repo, working, vectors, new NoopBus(), NullLogger<MemoryWriter>.Instance);
        var retriever = new MemoryRetriever(_repo, working, vectors, NullLogger<MemoryRetriever>.Instance);
        var session = Guid.NewGuid();
        var request = MakeRequest("my reference number is 8462", MemoryRecordType.ExplicitPreference)
            with { SessionOnly = session };
        Assert.True((await writer.WriteAsync(request)).Committed);
        Assert.True((await writer.WriteAsync(request)).Committed);
        var query = MakeQuery("reference number") with
        {
            MatchFactTopic = true,
            RequestingCapabilityId = JARVIS.Contracts.Capabilities.CapabilityId.RecallMemory.Value,
            SessionId = session
        };
        Assert.Equal(request.Content, Assert.Single((await retriever.RetrieveAsync(query)).Candidates).Content);
        Assert.Empty((await retriever.RetrieveAsync(query with { SessionId = Guid.NewGuid() })).Candidates);
        Assert.Empty((await MakeRetriever().RetrieveAsync(query)).Candidates);
        Assert.Empty(await _repo.SearchAsync(MakeQuery()));
        working.ClearSession(session);
        Assert.Empty((await retriever.RetrieveAsync(query)).Candidates);
    }

    private sealed class NoopBus : IEventBus
    {
        public void Publish<TEvent>(TEvent evt) where TEvent : JarvisEventBase { }
        public IDisposable Subscribe<TEvent>(Func<TEvent, Task> handler) where TEvent : JarvisEventBase => new D();
        private sealed class D : IDisposable { public void Dispose() { } }
    }
}
