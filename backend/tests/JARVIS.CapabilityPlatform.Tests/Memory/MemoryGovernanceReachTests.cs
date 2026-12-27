using JARVIS.CapabilityPlatform.Handlers;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using JARVIS.MemoryAndKnowledge;
using JARVIS.MemoryAndKnowledge.Retrieval;
using Microsoft.Extensions.Logging.Abstractions;

namespace JARVIS.CapabilityPlatform.Tests.Memory;

/// <summary>
/// Whatever recall shows the user must be deletable and correctable by the same words,
/// against the real store: session notes, clipboard notes and repeated facts.
/// </summary>
public sealed class MemoryGovernanceReachTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"jarvis-reach-{Guid.NewGuid():N}.db");
    private readonly Guid _session = Guid.NewGuid();
    private JarvisDatabase _db = null!;
    private MemoryWriter _writer = null!;
    private MemoryRetriever _retriever = null!;
    private MemoryGovernance _governance = null!;

    public async Task InitializeAsync()
    {
        _db = new JarvisDatabase(_dbPath, NullLogger<JarvisDatabase>.Instance);
        await _db.InitializeAsync();
        var repo = new MemoryRepository(_db, NullLogger<MemoryRepository>.Instance);
        var working = new WorkingMemory();
        var vectors = new SemanticVectorIndex(new JARVIS.MemoryAndKnowledge.Embeddings.SimpleEmbeddingProvider(384),
            NullLogger<SemanticVectorIndex>.Instance);
        var bus = new SilentBus();
        _writer = new MemoryWriter(repo, working, vectors, bus, NullLogger<MemoryWriter>.Instance);
        _retriever = new MemoryRetriever(repo, working, vectors, NullLogger<MemoryRetriever>.Instance);
        _governance = new MemoryGovernance(repo, working, vectors, bus, NullLogger<MemoryGovernance>.Instance);
    }

    public Task DisposeAsync()
    {
        _db.Dispose();
        try { File.Delete(_dbPath); } catch { /* temp file */ }
        return Task.CompletedTask;
    }

    private Task Write(string content, MemoryRecordType type = MemoryRecordType.ExplicitPreference,
        string provenance = "user:quick-note", bool sessionOnly = false)
        => _writer.WriteAsync(new MemoryWriteRequest
        {
            RecordType = type,
            Content = content,
            SensitivityClassification = PrivacyTier.Sensitive,
            ProvenanceSource = provenance,
            CorrelationId = CorrelationId.New(),
            SessionOnly = sessionOnly ? _session : null
        });

    private async Task<IReadOnlyList<string>> Recall(string query)
    {
        var result = await _retriever.RetrieveAsync(new MemoryRetrievalQuery
        {
            RequestingCapabilityId = CapabilityId.RecallMemory.Value,
            Query = query,
            SessionId = _session,
            SensitivityCeiling = PrivacyTier.PrivacyCritical,
            CorrelationId = CorrelationId.New(),
            Deadline = TimeSpan.FromSeconds(3),
            MatchFactTopic = true,
            MaxResults = 10
        });
        return result.Candidates.Select(c => c.Content).ToList();
    }

    private Task<CapabilityResult> Delete(string query) =>
        new DeleteMemoryHandler(_governance, _retriever, NullLogger<DeleteMemoryHandler>.Instance)
            .ExecuteAsync(new DeleteMemoryArgs { Query = query, SessionId = _session }, CancellationToken.None);

    private Task<CapabilityResult> Correct(string query, string value) =>
        new CorrectMemoryHandler(_governance, _retriever, NullLogger<CorrectMemoryHandler>.Instance)
            .ExecuteAsync(new CorrectMemoryArgs { Query = query, CorrectedContent = value, SessionId = _session },
                CancellationToken.None);

    [Fact]
    public async Task SessionNote_RecallShowsIt_DeleteRemovesIt()
    {
        await Write("parking spot is level three", sessionOnly: true);
        Assert.Single(await Recall("parking spot"));

        var result = await Delete("parking spot");

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Empty(await Recall("parking spot"));
    }

    [Fact]
    public async Task SessionNote_Correct_ChangesWhatRecallSays()
    {
        await Write("parking spot is level three", sessionOnly: true);

        var result = await Correct("parking spot", "five");

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Equal(["parking spot is five"], await Recall("parking spot"));
    }

    [Fact]
    public async Task ClipboardNote_RecallShowsIt_DeleteRemovesIt()
    {
        await Write("wifi password hunter2", MemoryRecordType.WorkingMemory, "user:clipboard");
        Assert.Single(await Recall("wifi password"));

        var result = await Delete("wifi password");

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Empty(await Recall("wifi password"));
    }

    [Fact]
    public async Task RepeatedFact_DeleteRemovesEveryCopy()
    {
        // Exact repeats of one quick note are merged on write; the same fact saved by a
        // quick note and learned from conversation is stored twice and shown once.
        await Write("favorite color is green");
        await Write("favorite color is green", MemoryRecordType.SemanticPersonalMemory, "conversation:fact");
        Assert.Single(await Recall("favorite color"));

        var result = await Delete("favorite color");

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Empty(await Recall("favorite color"));
    }

    [Fact]
    public async Task RepeatedFact_CorrectChangesEveryCopy()
    {
        // Exact repeats of one quick note are merged on write; the same fact saved by a
        // quick note and learned from conversation is stored twice and shown once.
        await Write("favorite color is green");
        await Write("favorite color is green", MemoryRecordType.SemanticPersonalMemory, "conversation:fact");
        Assert.Single(await Recall("favorite color"));

        var result = await Correct("favorite color", "blue");

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Equal(["favorite color is blue"], await Recall("favorite color"));
    }

    [Fact]
    public async Task DifferentFacts_StillNeedTheUserToChoose()
    {
        await Write("favorite color is green");
        await Write("favorite color for cars is red");

        var result = await Delete("favorite color");

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(2, (await Recall("favorite color")).Count);
    }

    [Fact]
    public async Task DeletingAnUnknownId_IsNotReportedAsDeleted()
    {
        var result = await new DeleteMemoryHandler(_governance, _retriever, NullLogger<DeleteMemoryHandler>.Instance)
            .ExecuteAsync(new DeleteMemoryArgs { RecordId = Guid.NewGuid().ToString() }, CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Failure, result.Outcome);
        Assert.Equal(CapabilityFailureCause.NotFound, result.FailureCause);
    }

    [Fact]
    public async Task ForgetEverything_AlsoForgetsSessionNotes()
    {
        await Write("parking spot is level three", sessionOnly: true);

        var result = await _governance.DeleteAsync(new MemorySelector { AllRecords = true });

        Assert.True(result.Complete);
        Assert.Empty(await Recall("parking spot"));
    }

    [Fact]
    public async Task NamedCorrectionAndDeletionOnlyAffectTheExactDurableFact()
    {
        await Write("project name is ProjectX");
        await Write("project color is Blue");
        var repo = new MemoryRepository(_db, NullLogger<MemoryRepository>.Instance);
        var before = (await repo.GetAllAsync()).Select(item => item.RecordId).ToHashSet();
        var correction = await new CorrectMemoryHandler(_governance, _retriever, NullLogger<CorrectMemoryHandler>.Instance)
            .ExecuteAsync(new CorrectMemoryArgs
            {
                Query = "project name", CorrectedContent = "Project Y", ReplaceFactValue = true, SessionId = _session
            }, CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Success, correction.Outcome);
        Assert.Equal("project name is Project Y", Assert.Single(await Recall("project name")));
        Assert.Equal("project color is Blue", Assert.Single(await Recall("project color")));
        Assert.True(before.SetEquals((await repo.GetAllAsync()).Select(item => item.RecordId)));

        Assert.Equal(CapabilityResultOutcome.Failure, (await Delete("my project information")).Outcome);
        Assert.True(before.SetEquals((await repo.GetAllAsync()).Select(item => item.RecordId)));
        Assert.Equal(CapabilityResultOutcome.Success, (await Delete("my project name")).Outcome);
        Assert.Empty(await Recall("project name"));
        Assert.Equal("project color is Blue", Assert.Single(await Recall("project color")));
        Assert.Contains(Assert.Single(await repo.GetAllAsync()).RecordId, before);
    }

    [Fact]
    public async Task TemporaryQuickNoteDoesNotChangeDurableRecords()
    {
        var repository = new MemoryRepository(_db, NullLogger<MemoryRepository>.Instance);
        await Write("project name is Durable");
        var before = Assert.Single(await repository.GetAllAsync()).RecordId;
        var note = new CreateQuickNoteHandler(_writer, NullLogger<CreateQuickNoteHandler>.Instance);

        var result = await note.ExecuteAsync(new CreateQuickNoteArgs
        {
            Text = "test color is blue", SessionOnly = true, SessionId = _session
        }, CancellationToken.None);

        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        Assert.Equal(before, Assert.Single(await repository.GetAllAsync()).RecordId);
        Assert.Equal("test color is blue", Assert.Single(await Recall("test color")));
    }

    [Fact]
    public async Task QualifiedCancellationChangesOnlyMatchingScheduleRows()
    {
        using var store = new JARVIS.Scheduling.ScheduleStore(_db, new SilentBus(),
            NullLogger<JARVIS.Scheduling.ScheduleStore>.Instance);
        await store.InitializeAsync();
        async Task<Guid> Add(string name) => (await store.CreateAsync(new ScheduleDefinition
        {
            DisplayName = "Reminder: " + name, HandlerReference = "notification:reminder",
            Trigger = new ScheduleTrigger { OneShot = DateTimeOffset.UtcNow.AddHours(2) },
            MisfirePolicy = MisfirePolicy.CatchUpOnce, TimeZoneId = TimeZoneInfo.Local.Id
        })).ScheduleId;

        var matching = await Add("test deploy");
        var other = await Add("prod deploy");
        var similar = await Add("contest deploy");
        var handler = new CancelScheduleHandler(store, NullLogger<CancelScheduleHandler>.Instance);
        var ambiguous = await handler.ExecuteAsync(new CancelScheduleArgs { ScopeUnclear = true }, CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Failure, ambiguous.Outcome);
        Assert.Equal(3, (await store.ListAsync("notification:reminder")).Count);

        var result = await handler.ExecuteAsync(new CancelScheduleArgs { ScheduleId = "all reminders", NameFilter = "test" },
            CancellationToken.None);
        Assert.Equal(CapabilityResultOutcome.Success, result.Outcome);
        var rows = await store.ListAsync("notification:reminder");
        Assert.DoesNotContain(rows, row => row.Id == matching);
        Assert.Contains(rows, row => row.Id == other);
        Assert.Contains(rows, row => row.Id == similar);
        Assert.Equal(2, rows.Count);
    }

    private sealed class SilentBus : IEventBus
    {
        public void Publish<T>(T evt) where T : JarvisEventBase { }
        public IDisposable Subscribe<T>(Func<T, Task> handler) where T : JarvisEventBase => new Nothing();
        private sealed class Nothing : IDisposable { public void Dispose() { } }
    }
}
