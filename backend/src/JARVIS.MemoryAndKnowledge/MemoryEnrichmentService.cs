using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.MemoryAndKnowledge.Consolidation;
using JARVIS.MemoryAndKnowledge.KnowledgeGraph;
using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge;

/// <summary>
/// Orchestrates automatic memory enrichment processes.
/// Connects Phase 7 services to events and schedules:
/// 
/// - GraphEnricher: Runs on memory writes (EVT-10 MemoryWritten)
/// - ConsolidationOrchestrator: Runs on schedule (nightly or on-demand)
/// 
/// All enrichment runs async off the critical path — failures never block users.
/// </summary>
public sealed class MemoryEnrichmentService : IDisposable
{
    private readonly GraphEnricher _graphEnricher;
    private readonly MemoryRepository _repository;
    private readonly ConsolidationOrchestrator _consolidationOrchestrator;
    private readonly IEventBus _eventBus;
    private readonly ILogger<MemoryEnrichmentService> _logger;

    private IDisposable? _memoryWrittenSubscription;

    private readonly SemaphoreSlim _graphEnrichmentLock = new(1, 1);

    public MemoryEnrichmentService(
        GraphEnricher graphEnricher,
        ConsolidationOrchestrator consolidationOrchestrator,
        IEventBus eventBus,
        ILogger<MemoryEnrichmentService> logger,
        MemoryRepository repository)
    {
        _graphEnricher = graphEnricher;
        _consolidationOrchestrator = consolidationOrchestrator;
        _eventBus = eventBus;
        _logger = logger;
        _repository = repository;
    }

    /// <summary>
    /// Start listening to events and enable automatic enrichment.
    /// Call this once during application startup.
    /// </summary>
    public void Start()
    {
        if (_memoryWrittenSubscription is not null) return;
        _logger.LogInformation("[MemoryEnrichment] Starting automatic enrichment service");

        // Subscribe to memory writes for graph enrichment
        _memoryWrittenSubscription = _eventBus.Subscribe<MemoryWritten>(async evt =>
        {
            await OnMemoryWrittenAsync(evt);
        });

        // Conversation threading is not driven from TurnStateChanged: that event carries no
        // session ID, and the former handler queried threads by the turn's correlation ID (never
        // a session key), discarded the result and logged "completed" — one wasted, lock-taking
        // database read per turn.

        _logger.LogInformation("[MemoryEnrichment] Subscribed to MemoryWritten events");
    }

    /// <summary>
    /// Stop automatic enrichment and unsubscribe from events.
    /// Call this during application shutdown.
    /// </summary>
    public void Stop()
    {
        _logger.LogInformation("[MemoryEnrichment] Stopping automatic enrichment service");

        _memoryWrittenSubscription?.Dispose();
        _memoryWrittenSubscription = null;

    }

    /// <summary>
    /// Trigger graph enrichment manually (e.g., for batch processing or testing).
    /// </summary>
    public async Task EnrichGraphAsync(MemoryRecord record, CancellationToken ct = default)
    {
        await _graphEnricher.EnrichFromMemoryAsync(record, ct);
    }

    /// <summary>
    /// Run consolidation process manually (normally scheduled for nightly runs).
    /// </summary>
    public async Task<ConsolidationResult> RunConsolidationAsync(
        ConsolidationRequest request,
        CancellationToken ct = default)
    {
        _logger.LogInformation(
            "[MemoryEnrichment] Starting manual consolidation: {Count} memories",
            request.Memories.Count);

        return await _consolidationOrchestrator.ConsolidateAsync(request, ct);
    }

    // ── Event Handlers ────────────────────────────────────────────────────

    private async Task OnMemoryWrittenAsync(MemoryWritten evt)
    {
        if (!ShouldEnrichGraph(evt.StoreType)
            || evt.SensitivityClassification != PrivacyTier.Internal.ToString())
            return;

        // The in-process event bus already runs callbacks off the write path.
        await _graphEnrichmentLock.WaitAsync();
        try
        {
            if (_memoryWrittenSubscription is null) return;
            var record = await _repository.GetByIdAsync(evt.RecordId);
            // Graph labels are readable in SQLite. Keep personal data out of them.
            if (record is { SensitivityClassification: PrivacyTier.Internal })
                await _graphEnricher.EnrichFromMemoryAsync(record);
        }
        finally
        {
            _graphEnrichmentLock.Release();
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static bool ShouldEnrichGraph(string storeType)
    {
        // Only enrich semantic memory and episodic memory
        // Skip transient stores (working memory, conversation archive)
        return storeType is "SemanticPersonalMemory" or "EpisodicMemory" or "ExplicitPreference";
    }

    public void Dispose()
    {
        Stop();
        // Event callbacks already queued by the bus can still release these managed gates.
    }
}
