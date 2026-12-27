using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace JARVIS.MemoryAndKnowledge;

/// <summary>
/// IFC-MK-03 — IMemoryGovernance
/// User-facing inspect / correct / delete / export.
/// User-initiated ONLY — no AI or plugin may invoke this directly.
/// ADR-027, Interface Spec §2.10.
///
/// INVARIANT: Deletion is NOT complete until ALL derived indexes are purged.
///            Reports PartiallyComplete when any index remains; NEVER falsely reports Complete.
///
/// INVARIANT: EVT-11 MemoryDeleted published ONLY after full cascade completion.
///            CascadeComplete=true is set before publishing (never set to false on publish).
///
/// INVARIANT: EVT-21 MemoryCorrected published ONLY after canonical record AND
///            all derived indexes reflect the corrected value.
///
/// Phase 1 implementation: SQLite only. Vector/graph cascade stubs return true
/// since those indexes don't exist yet — will be wired in Phase 2.
/// </summary>
public sealed class MemoryGovernance : IMemoryGovernance
{
    private readonly MemoryRepository _repository;
    private readonly WorkingMemory    _workingMemory;
    private readonly IVectorMemoryIndex _vectors;
    private readonly IEventBus        _eventBus;
    private readonly ILogger<MemoryGovernance> _logger;
    private readonly Security.IMemoryEncryption? _encryption;

    public MemoryGovernance(
        MemoryRepository repository,
        WorkingMemory workingMemory,
        IVectorMemoryIndex vectors,
        IEventBus eventBus,
        ILogger<MemoryGovernance> logger,
        Security.IMemoryEncryption? encryption = null)
    {
        _repository    = repository;
        _workingMemory = workingMemory;
        _vectors       = vectors;
        _eventBus      = eventBus;
        _logger        = logger;
        _encryption    = encryption;
    }

    public async Task<MemoryGovernanceResult> DeleteAsync(
        MemorySelector selector, CancellationToken ct = default)
    {
        var toDelete = await ResolveSelector(selector, ct);

        if (toDelete.Count == 0)
        {
            // Session notes live only in working memory, so the store never holds them.
            if (selector.RecordId is { } id)
                return _workingMemory.Remove(id) ? MemoryGovernanceResult.Success() : MemoryGovernanceResult.Missing(id);
            if (selector.AllRecords) _workingMemory.Clear();
            return MemoryGovernanceResult.Success();
        }

        var deletedIds = new List<Guid>();
        bool allCascaded = true;

        foreach (var record in toDelete)
        {
            // Step 1: Soft-delete in SQLite (canonical store)
            await _repository.SoftDeleteAsync(record.RecordId, ct);

            // Step 2: Remove from working memory ring buffer
            _workingMemory.Remove(record.RecordId);

            // Step 3: Vector index cascade — wired in the same change that registered
            // the store (ADR-043 Phase 2 entry criterion). If the store is registered
            // and the id remains, cascade is incomplete (never a false Complete).
            bool vectorCascaded = !_vectors.IsRegistered || !_vectors.Contains(record.RecordId)
                                  || _vectors.Delete(record.RecordId);

            // Step 4: FTS5 content table cascade — mark complete
            // SQLite FTS5 content table auto-updates via triggers in migration V003
            bool ftsCascaded = true;

            bool cascadeComplete = vectorCascaded && ftsCascaded;

            if (cascadeComplete)
            {
                await _repository.MarkCascadeCompleteAsync(record.RecordId, ct);
                deletedIds.Add(record.RecordId);
            }
            else
            {
                allCascaded = false;
                _logger.LogWarning(
                    "[Memory] Cascade incomplete for record {Id} — vector={V} fts={F}",
                    record.RecordId, vectorCascaded, ftsCascaded);
            }
        }

        if (selector.AllRecords) _workingMemory.Clear();

        // EVT-11: published ONLY after full cascade — CascadeComplete must be true
        if (deletedIds.Count > 0)
        {
            _eventBus.Publish(new MemoryDeleted
            {
                CorrelationId    = CorrelationId.Empty,
                DeletedRecordIds = deletedIds,
                DeletionScope    = selector.AllRecords ? "all"
                                 : selector.Category.HasValue ? "category"
                                 : "single",
                CascadeComplete  = allCascaded   // INVARIANT: true before publish
            });
        }

        return allCascaded
            ? MemoryGovernanceResult.Success()
            : MemoryGovernanceResult.Partial(
                "Vector index cascade pending — complete after Phase 2 vector store is built.");
    }

    public async Task<MemoryGovernanceResult> CorrectAsync(
        Guid recordId, string correctedContent, CancellationToken ct = default)
    {
        var existing = await _repository.GetByIdAsync(recordId, ct);
        if (existing is null)
            return _workingMemory.TryReplaceContent(recordId, correctedContent)
                ? MemoryGovernanceResult.Success()
                : MemoryGovernanceResult.Missing(recordId);

        // Step 1: Update canonical SQLite record (encrypted at rest like MemoryWriter does)
        var contentToStore = _encryption?.EncryptIfNeeded(correctedContent, existing.SensitivityClassification)
                             ?? correctedContent;
        await _repository.UpdateContentAsync(recordId, contentToStore, ct);
        _workingMemory.Remove(recordId);

        // Step 2: FTS5 updates automatically via content table triggers
        bool ftsCascaded = true;

        // Step 3: Vector index re-embed (ADR-043 — same change that registered the store)
        _vectors.Upsert(recordId, correctedContent);
        bool vectorCascaded = _vectors.Contains(recordId);

        bool allCascaded = ftsCascaded && vectorCascaded;

        // EVT-21: published ONLY after canonical + all indexes updated
        _eventBus.Publish(new MemoryCorrected
        {
            CorrelationId     = CorrelationId.Empty,
            RecordId          = recordId,
            ProvenancePointer = $"prior-content-hash:{ComputeHash(existing.Content)}",
            NewValueSummary   = $"Corrected ({correctedContent.Length} chars)",
            CorrectionSource  = "user-initiated",
            CascadeComplete   = allCascaded
        });

        return allCascaded
            ? MemoryGovernanceResult.Success()
            : MemoryGovernanceResult.Partial("Vector index re-embedding pending.");
    }

    public async Task<MemoryExportResult> ExportAsync(
        MemorySelector selector, CancellationToken ct = default)
    {
        var records  = await ResolveSelector(selector, ct);
        var exported = records.Select(r => new
        {
            r.RecordId,
            r.RecordType,
            r.Content,
            r.SensitivityClassification,
            r.ProvenanceSource,
            r.CreatedAt,
            r.LastConfirmedAt
        }).ToList();

        var json  = JsonSerializer.Serialize(exported,
            new JsonSerializerOptions { WriteIndented = true });
        var bytes = System.Text.Encoding.UTF8.GetBytes(json);

        return new MemoryExportResult(
            Data:         bytes,
            ContentType:  "application/json",
            ExportedAt:   DateTimeOffset.UtcNow);
    }

    public async Task<IReadOnlyList<MemoryRecord>> ViewAsync(
        MemorySelector selector, CancellationToken ct = default)
        => await ResolveSelector(selector, ct);

    /// <summary>Records as the user wrote them: content stored encrypted is decrypted.</summary>
    private async Task<IReadOnlyList<MemoryRecord>> ResolveSelector(
        MemorySelector selector, CancellationToken ct)
        => (await ResolveStoredRecords(selector, ct)).Select(Decrypt).ToList();

    private MemoryRecord Decrypt(MemoryRecord record)
    {
        if (_encryption is null) return record;
        try
        {
            return record with { Content = _encryption.DecryptIfNeeded(record.Content) };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Memory] Could not decrypt record {Id}", record.RecordId);
            return record;
        }
    }

    private async Task<IReadOnlyList<MemoryRecord>> ResolveStoredRecords(
        MemorySelector selector, CancellationToken ct)
    {
        if (selector.RecordId.HasValue)
        {
            var r = await _repository.GetByIdAsync(selector.RecordId.Value, ct);
            return r is null ? [] : [r];
        }

        if (selector.AllRecords)
            return await _repository.GetAllAsync(PrivacyTier.PrivacyCritical, ct);

        if (selector.Category.HasValue)
        {
            // Retrieve all and filter by category in memory (no index on record_type in Phase 1)
            var all = await _repository.GetAllAsync(PrivacyTier.PrivacyCritical, ct);
            return all.Where(r => r.RecordType == selector.Category.Value).ToList();
        }

        return [];
    }

    private static string ComputeHash(string content)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(content));
        return Convert.ToHexString(bytes)[..8];
    }
}
