using System.Text;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using JARVIS.MemoryAndKnowledge.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace JARVIS.MemoryAndKnowledge.Tests;

/// <summary>
/// Sensitive memories are encrypted at rest; view/export must return what the user said,
/// and a correction must stay encrypted at rest.
/// </summary>
public sealed class GovernanceDecryptionTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"jarvis-gov-dec-{Guid.NewGuid():N}.db");
    private JarvisDatabase _db = null!;
    private MemoryEncryptionService _encryption = null!;

    public async Task InitializeAsync()
    {
        _db = new JarvisDatabase(_dbPath, NullLogger<JarvisDatabase>.Instance);
        await _db.InitializeAsync();

        var key = Convert.ToBase64String(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());
        var secrets = new Mock<ISecretsAdapter>();
        secrets.Setup(s => s.GetSecretAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
               .ReturnsAsync(key);
        _encryption = new MemoryEncryptionService(secrets.Object, NullLogger<MemoryEncryptionService>.Instance);
        await _encryption.InitializeAsync();
    }

    public Task DisposeAsync()
    {
        _encryption.Dispose();
        _db.Dispose();
        try { File.Delete(_dbPath); } catch { /* ignore */ }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task TemporaryNotesStayOutOfDurableStoresWhileEncryptedFactsSurviveRestart()
    {
        var repo = new MemoryRepository(_db, NullLogger<MemoryRepository>.Instance);
        using var working = new WorkingMemory();
        var vectors = new HashedBagOfWordsVectorIndex();
        var bus = new NoopBus();
        var writer = new MemoryWriter(repo, working, vectors, bus, NullLogger<MemoryWriter>.Instance, _encryption);
        var session = Guid.NewGuid();
        var fact = new MemoryWriteRequest
        {
            RecordType = MemoryRecordType.ExplicitPreference,
            Content = "my synthetic test color is gold",
            SensitivityClassification = PrivacyTier.Sensitive,
            ProvenanceSource = "user:quick-note",
            CorrelationId = CorrelationId.New()
        };
        var temporary = await writer.WriteAsync(fact with
        {
            Content = "my synthetic test color is teal", SessionOnly = session
        });
        var permanent = await writer.WriteAsync(fact);
        var repeated = await writer.WriteAsync(fact with { CorrelationId = CorrelationId.New() });
        Assert.True(temporary.Committed);
        Assert.True(permanent.Committed);
        Assert.Equal(permanent.RecordId, repeated.RecordId);

        var query = new MemoryRetrievalQuery
        {
            Query = "synthetic test color", SessionId = session, MatchFactTopic = true, SessionNotesOnly = true,
            SensitivityCeiling = PrivacyTier.Sensitive, MaxResults = 5, Deadline = TimeSpan.FromSeconds(5),
            RequestingCapabilityId = JARVIS.Contracts.Capabilities.CapabilityId.RecallMemory.Value,
            CorrelationId = CorrelationId.New()
        };
        var retriever = new MemoryRetriever(repo, working, vectors, NullLogger<MemoryRetriever>.Instance, _encryption);
        Assert.EndsWith("teal", Assert.Single((await retriever.RetrieveAsync(query)).Candidates).Content);
        Assert.Empty((await retriever.RetrieveAsync(query with { SessionId = Guid.NewGuid() })).Candidates);
        var stored = Assert.Single(await repo.GetAllAsync());
        Assert.Equal(permanent.RecordId, stored.RecordId);
        Assert.True(_encryption.IsEncrypted(stored.Content));
        Assert.EndsWith("gold", _encryption.DecryptIfNeeded(stored.Content));

        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM conversation_turns";
            Assert.Equal(0L, await cmd.ExecuteScalarAsync());
        });

        _db.Close();
        await _db.InitializeAsync();
        using var restarted = new WorkingMemory();
        var reopened = new MemoryRetriever(repo, restarted, new HashedBagOfWordsVectorIndex(),
            NullLogger<MemoryRetriever>.Instance, _encryption);
        Assert.Empty((await reopened.RetrieveAsync(query)).Candidates);
        Assert.EndsWith("gold", Assert.Single((await reopened.RetrieveAsync(query with { SessionNotesOnly = false })).Candidates).Content);

        var governance = new MemoryGovernance(repo, restarted, new HashedBagOfWordsVectorIndex(),
            bus, NullLogger<MemoryGovernance>.Instance, _encryption);
        var selector = new MemorySelector { RecordId = stored.RecordId };
        Assert.True((await governance.CorrectAsync(stored.RecordId, "my synthetic test color is violet")).Complete);
        Assert.EndsWith("violet", Assert.Single(await governance.ViewAsync(selector)).Content);
        Assert.True((await governance.DeleteAsync(selector)).Complete);
        Assert.Empty((await reopened.RetrieveAsync(query with { SessionNotesOnly = false })).Candidates);
    }

    [Fact]
    public async Task ExportViewAndCorrect_HandleEncryptedContent()
    {
        var repo = new MemoryRepository(_db, NullLogger<MemoryRepository>.Instance);
        var vectors = new HashedBagOfWordsVectorIndex();
        var writer = new MemoryWriter(repo, new WorkingMemory(), vectors, new NoopBus(),
            NullLogger<MemoryWriter>.Instance, _encryption);
        var gov = new MemoryGovernance(repo, new WorkingMemory(), vectors, new NoopBus(),
            NullLogger<MemoryGovernance>.Instance, _encryption);

        var write = await writer.WriteAsync(new MemoryWriteRequest
        {
            RecordType = MemoryRecordType.SemanticPersonalMemory,
            Content = "my locker code is 4729",
            SensitivityClassification = PrivacyTier.Sensitive,
            ProvenanceSource = "test",
            CorrelationId = CorrelationId.New()
        });
        Assert.True(write.Committed);

        var stored = (await repo.GetAllAsync(PrivacyTier.PrivacyCritical)).Single();
        Assert.True(_encryption.IsEncrypted(stored.Content));   // encrypted at rest

        var viewed = (await gov.ViewAsync(new MemorySelector { AllRecords = true })).Single();
        Assert.Equal("my locker code is 4729", viewed.Content);

        var export = await gov.ExportAsync(new MemorySelector { AllRecords = true });
        Assert.Contains("my locker code is 4729", Encoding.UTF8.GetString(export.Data));

        await gov.CorrectAsync(stored.RecordId, "my locker code is 1234");
        var corrected = await repo.GetByIdAsync(stored.RecordId);
        Assert.True(_encryption.IsEncrypted(corrected!.Content));  // still encrypted at rest
        Assert.Equal("my locker code is 1234",
            (await gov.ViewAsync(new MemorySelector { RecordId = stored.RecordId })).Single().Content);
    }
}
