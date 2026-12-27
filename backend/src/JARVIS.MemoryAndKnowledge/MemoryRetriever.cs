using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge;

/// <summary>
/// IFC-MK-02 — IMemoryRetrieve
/// Unified retrieval across all memory store types.
/// ADR-025: single facade — callers never know which backing store was used.
/// Interface Spec §2.10.
///
/// Retrieval strategy (in priority order):
///   1. Working memory (in-process ring buffer) — sub-millisecond
///   2. SQLite FTS5 full-text search — milliseconds
///
/// Vector/semantic search will be added in Phase 2 when the embedding pipeline is built.
///
/// INVARIANT: NEVER returns a record whose sensitivity exceeds the caller's ceiling.
///            Enforced here as a second check — ContextService also filters before calling.
/// INVARIANT: Partial source failure → IsPartialSource = true, not a hard error.
///            Callers receive what was available; they may still proceed.
/// 
/// Phase 8.1: Decrypts encrypted memory content after retrieval.
/// Phase 8.2: Enforces access control based on capability authorization.
/// Phase 8.3: Audits all read operations.
/// </summary>
public sealed class MemoryRetriever : IMemoryRetrieve
{
    private readonly MemoryRepository _repository;
    private readonly WorkingMemory    _workingMemory;
    private readonly IVectorMemoryIndex _vectors;
    private readonly Security.IMemoryEncryption? _encryption;  // Phase 8.1: Optional encryption
    private readonly Security.IMemoryAccessControl? _accessControl;  // Phase 8.2: Optional access control
    private readonly Security.IMemoryAuditLog? _auditLog;  // Phase 8.3: Optional audit log
    private readonly ILogger<MemoryRetriever> _logger;

    public MemoryRetriever(
        MemoryRepository repository,
        WorkingMemory workingMemory,
        IVectorMemoryIndex vectors,
        ILogger<MemoryRetriever> logger,
        Security.IMemoryEncryption? encryption = null,  // Phase 8.1: Optional
        Security.IMemoryAccessControl? accessControl = null,  // Phase 8.2: Optional
        Security.IMemoryAuditLog? auditLog = null)  // Phase 8.3: Optional
    {
        _repository    = repository;
        _workingMemory = workingMemory;
        _vectors       = vectors;
        _encryption    = encryption;
        _accessControl = accessControl;
        _auditLog      = auditLog;
        _logger        = logger;
    }

    public async Task<MemoryRetrievalResult> RetrieveAsync(
        MemoryRetrievalQuery query,
        CancellationToken ct = default)
    {
        if (!Enum.IsDefined(query.SensitivityCeiling))
            return new MemoryRetrievalResult { Candidates = [], CorrelationId = query.CorrelationId, IsPartialSource = false };

        var candidates      = new List<MemoryRecord>();
        bool hasExpiredMatch = false;
        bool isPartial      = false;

        // ── Tier 1: Working memory (instant) ─────────────────────────────────
        try
        {
            var working = query.MatchFactTopic || query.SessionNotesOnly ? Array.Empty<WorkingMemoryEntry>() : _workingMemory.GetRecent(
                count: query.MaxResults,
                maxSensitivity: query.SensitivityCeiling);

            foreach (var entry in working)
            {
                if (query.SourceFilter != null && query.SourceFilter.Any() &&
                    !query.SourceFilter.Contains(MemoryRecordType.WorkingMemory))
                    continue;
                if (!entry.Content.Contains(query.Query,
                        StringComparison.OrdinalIgnoreCase) &&
                    query.Query.Length > 0)
                    continue;

                candidates.Add(new MemoryRecord
                {
                    RecordId                  = entry.RecordId,
                    RecordType                = MemoryRecordType.WorkingMemory,
                    Content                   = entry.Content,
                    SensitivityClassification = entry.Sensitivity,
                    ProvenanceSource          = $"session:{entry.SessionId}",
                    Confidence                = 1.0,
                    CreatedAt                 = entry.CreatedAt,
                    LastConfirmedAt           = entry.CreatedAt
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Memory] Working memory retrieval failed — partial result");
            isPartial = true;
        }

        // ── Tier 2: SQLite FTS (persistent) ──────────────────────────────────
        // Only query SQLite if working memory didn't fill the quota
        int remaining = query.MaxResults - candidates.Count;
        if (remaining > 0)
        {
            try
            {
                var timeDeadline = DateTimeOffset.UtcNow + query.Deadline;
                using var cts    = new CancellationTokenSource(query.Deadline);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, cts.Token);

                if (query.MatchFactTopic || query.SessionNotesOnly)
                {
                    hasExpiredMatch = await ReadMatchingFactsAsync(query, candidates, linked.Token);
                }
                else
                {
                    var dbResults = await _repository.SearchAsync(
                        query with { MaxResults = remaining }, linked.Token);

                    // Filter by SourceFilter if set (tier 2 doesn't natively support it)
                    if (query.SourceFilter != null && query.SourceFilter.Any())
                    {
                        dbResults = dbResults.Where(r => query.SourceFilter.Contains(r.RecordType)).ToList();
                    }

                    // Second enforcement of sensitivity ceiling
                    // Phase 8.1: Decrypt records after retrieval
                    foreach (var r in dbResults)
                    {
                        if (r.SensitivityClassification <= query.SensitivityCeiling)
                        {
                            var decrypted = DecryptRecord(r);
                            candidates.Add(decrypted);
                        }
                    }

                    // Content is stored encrypted, so FTS over the stored column cannot match
                    // plaintext words. Scan recent records, decrypt, and match terms locally.
                    var terms = SignificantTerms(query.Query);
                    if (terms.Length > 0 && candidates.Count < query.MaxResults)
                    {
                        var recent = await _repository.SearchAsync(
                            query with { Query = string.Empty, MaxResults = DecryptScanLimit }, linked.Token);
                        foreach (var r in recent)
                        {
                            if (r.SensitivityClassification > query.SensitivityCeiling) continue;
                            if (query.SourceFilter != null && query.SourceFilter.Any() &&
                                !query.SourceFilter.Contains(r.RecordType)) continue;
                            if (candidates.Any(c => c.RecordId == r.RecordId)) continue;
                            var plain = DecryptRecord(r);
                            if (terms.Any(t => plain.Content.Contains(t, StringComparison.OrdinalIgnoreCase)))
                                candidates.Add(plain);
                        }
                    }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "[Memory] SQLite retrieval failed — partial result");
                isPartial = true;
            }
        }

        // ── Tier 3: hashed bag-of-words vector index (ADR-025 hybrid) ─────────
        if (!query.MatchFactTopic && !query.SessionNotesOnly && candidates.Count < query.MaxResults && _vectors.IsRegistered)
        {
            try
            {
                foreach (var (id, _) in _vectors.Search(query.Query, query.MaxResults))
                {
                    if (candidates.Any(c => c.RecordId == id)) continue;
                    var rec = await _repository.GetByIdAsync(id, ct, activeOnly: true);
                    if (rec is null) continue;
                    
                    // Filter by sensitivity
                    if (rec.SensitivityClassification > query.SensitivityCeiling)
                        continue;
                    
                    // Filter by source type (Phase 9: respect SourceFilter in vector search)
                    if (query.SourceFilter != null && query.SourceFilter.Any())
                    {
                        if (!query.SourceFilter.Contains(rec.RecordType))
                            continue;
                    }
                    
                    var decrypted = DecryptRecord(rec);  // Phase 8.1: Decrypt
                    candidates.Add(decrypted);
                    
                    if (candidates.Count >= query.MaxResults)
                        break;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Memory] Vector retrieval failed — partial result");
                isPartial = true;
            }
        }

        // Deduplicate by RecordId and rank by composite relevance score
        // Score = 0.35 * term_frequency + 0.25 * type_weight + 0.20 * recency + 0.20 * confidence
        // All computed locally — no AI or external calls needed
        var unique = candidates
            .GroupBy(r => r.RecordId)
            .Select(g => g.First())
            .OrderByDescending(r => ComputeRelevanceScore(r, query.Query))
            .Take(query.MaxResults)
            .ToList();

        // Phase 8.2: Filter by access control if enabled
        if (_accessControl != null)
        {
            unique = await FilterByAccessControlAsync(unique, query, ct);
        }

        return new MemoryRetrievalResult
        {
            Candidates    = unique,
            HasExpiredMatch = hasExpiredMatch,
            IsPartialSource = isPartial,
            CorrelationId = query.CorrelationId
        };
    }

    /// <summary>
    /// Phase 8.1: Decrypt a memory record if encryption is available.
    /// Gracefully handles missing encryption service or decryption failures.
    /// </summary>
    private const int DecryptScanLimit = 500;

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "you", "your", "my", "me", "what", "about", "did", "tell",
        "remember", "know", "is", "was", "that", "this", "with", "are", "have", "of", "to", "a", "an", "i"
    };

    /// <summary>Query words worth matching (3+ chars, not stop words).</summary>
    private static string[] SignificantTerms(string query) =>
        System.Text.RegularExpressions.Regex.Split(query ?? string.Empty, @"[^\p{L}\p{N}]+")
            .Where(w => w.Length >= 3 && !StopWords.Contains(w))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    // Explicit recall and governance need evidence for every topic word. The vector
    // index and FTS prefixes can suggest neighbours but cannot establish a fact.
    private async Task<bool> ReadMatchingFactsAsync(MemoryRetrievalQuery query, List<MemoryRecord> candidates, CancellationToken ct)
    {
        var terms = FactWords(query.Query).Where(word => !StopWords.Contains(word)).Distinct().ToArray();
        if (terms.Length == 0 && !string.IsNullOrWhiteSpace(query.Query)) return false;
        bool hasExpiredMatch = false;
        var recalling = query.RequestingCapabilityId == JARVIS.Contracts.Capabilities.CapabilityId.RecallMemory.Value;
        const int pageSize = 64;
        var pageQuery = query with { Query = string.Empty, MaxResults = pageSize };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool Matches(HashSet<string> words) => terms.All(t => words.Contains(t) ||
            (t == "number" && words.Any(w => w.All(char.IsDigit))));
        // Whatever recall can show, delete and correct must be able to reach.
        var governing = query.RequestingCapabilityId == JARVIS.Contracts.Capabilities.CapabilityId.DeleteMemory.Value ||
                        query.RequestingCapabilityId == JARVIS.Contracts.Capabilities.CapabilityId.CorrectMemory.Value;
        if ((recalling || governing) && query.SessionId is { } sessionId)
        {
            foreach (var entry in _workingMemory.GetRecent(int.MaxValue, sessionId, query.SensitivityCeiling))
            {
                if (!entry.IsSessionNote) continue;
                var match = query.SessionNotesOnly
                    ? WorkingMemory.MatchesTopic(entry.Content, query.Query)
                    : Matches(FactWords(entry.Content).ToHashSet());
                if (!match ||
                    (recalling && !seen.Add(entry.Content.Trim()))) continue;
                candidates.Add(new MemoryRecord
                {
                    RecordId = entry.RecordId,
                    RecordType = MemoryRecordType.WorkingMemory,
                    Content = entry.Content,
                    SensitivityClassification = entry.Sensitivity,
                    ProvenanceSource = $"session:{sessionId}:note",
                    Confidence = 1,
                    CreatedAt = entry.CreatedAt,
                    LastConfirmedAt = entry.CreatedAt
                });
            }
        }
        if (query.SessionNotesOnly) return false;

        for (int offset = 0; ; offset += pageSize)
        {
            var page = await _repository.SearchAsync(pageQuery, ct, offset, includeExpired: recalling && terms.Length > 0);
            foreach (var stored in page)
            {
                ct.ThrowIfCancellationRequested();
                if (stored.SensitivityClassification > query.SensitivityCeiling) continue;
                // Clipboard notes are explicitly saved. Drafts and session turns must never
                // be presented as the user's personal facts.
                if (stored.RecordType == MemoryRecordType.WorkingMemory && stored.ProvenanceSource != "user:clipboard")
                    continue;
                var record = DecryptRecord(stored);
                if (_encryption?.IsEncrypted(record.Content) == true)
                    throw new InvalidOperationException("A stored fact could not be decrypted.");
                var words = FactWords(record.Content).ToHashSet();
                var matches = Matches(words);
                _logger.LogDebug("[Memory] Fact {Id}: topic match={Match}, terms={Count}", record.RecordId, matches, terms.Length);
                if (!matches) continue;
                if (stored.ExpiresAt <= DateTimeOffset.UtcNow)
                {
                    if (recalling && !hasExpiredMatch)
                        hasExpiredMatch = _accessControl == null ||
                            (await FilterByAccessControlAsync([record], query, ct)).Count > 0;
                    continue;
                }
                // Governance operates on identities. Only presentation merges repeated facts.
                if (recalling && !seen.Add(record.Content.Trim())) continue;
                candidates.Add(record);
                if (candidates.Count >= query.MaxResults) return hasExpiredMatch;
            }
            if (page.Count < pageSize) return hasExpiredMatch;
        }
    }

    private static IEnumerable<string> FactWords(string text) =>
        System.Text.RegularExpressions.Regex.Matches(text.ToLowerInvariant(), @"[\p{L}\p{N}]+")
            .Select(m => m.Value switch { "colour" => "color", "favourite" => "favorite", _ => m.Value });

    private MemoryRecord DecryptRecord(MemoryRecord encrypted)
    {
        if (_encryption == null)
            return encrypted; // No encryption service, return as-is

        try
        {
            var decryptedContent = _encryption.DecryptIfNeeded(encrypted.Content);
            
            return encrypted with { Content = decryptedContent };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, 
                "[Memory] Failed to decrypt record {Id} — returning encrypted content",
                encrypted.RecordId);
            return encrypted; // Return encrypted on failure (graceful degradation)
        }
    }

    /// <summary>
    /// Phase 8.2: Filter memory records by access control policy.
    /// Only returns records the capability is authorized to access.
    /// Phase 8.3: Audits all access decisions (granted and denied).
    /// </summary>
    private async Task<List<MemoryRecord>> FilterByAccessControlAsync(
        List<MemoryRecord> candidates,
        MemoryRetrievalQuery query,
        CancellationToken ct)
    {
        // Extract capability ID from correlation or use default
        // In a real system, this would come from the authenticated context
        var capabilityId = ExtractCapabilityId(query);

        var filtered = new List<MemoryRecord>();
        foreach (var record in candidates)
        {
            // Check if capability can read this privacy tier
            var canRead = await _accessControl!.CanReadAsync(
                record.SensitivityClassification,
                capabilityId,
                ct);

            if (canRead)
            {
                filtered.Add(record);
                
                // Phase 8.3: Audit successful read
                if (_auditLog != null)
                {
                    await _auditLog.LogReadAsync(
                        capabilityId,
                        record.RecordId,
                        record.SensitivityClassification,
                        accessGranted: true,
                        denialReason: null,
                        ct: ct);
                }
            }
            else
            {
                _logger.LogDebug(
                    "[AccessControl] Filtered record {Id} tier={Tier} for capability={Cap}",
                    record.RecordId,
                    record.SensitivityClassification,
                    capabilityId);

                // Phase 8.3: Audit denied read
                if (_auditLog != null)
                {
                    await _auditLog.LogReadAsync(
                        capabilityId,
                        record.RecordId,
                        record.SensitivityClassification,
                        accessGranted: false,
                        denialReason: $"Capability does not have access to {record.SensitivityClassification} tier",
                        ct: ct);
                }
            }
        }

        if (filtered.Count < candidates.Count)
        {
            _logger.LogInformation(
                "[AccessControl] Filtered {Removed} of {Total} records for capability={Cap}",
                candidates.Count - filtered.Count,
                candidates.Count,
                capabilityId);
        }

        return filtered;
    }

    /// <summary>
    /// Compute a composite relevance score for a memory record.
    /// All signals are computed locally — no AI or external calls.
    /// Score = 0.35 * term_frequency + 0.25 * type_weight + 0.20 * recency + 0.20 * confidence
    /// </summary>
    private static double ComputeRelevanceScore(MemoryRecord record, string query)
    {
        // 1. Term frequency: how many query terms appear in the content
        double termFreq = 0;
        if (!string.IsNullOrWhiteSpace(query))
        {
            var queryTerms = query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var contentLower = record.Content.ToLowerInvariant();
            int matchCount = 0;
            foreach (var term in queryTerms)
            {
                if (contentLower.Contains(term))
                    matchCount++;
            }
            termFreq = queryTerms.Length > 0 ? (double)matchCount / queryTerms.Length : 0;
        }
        else
        {
            // Empty query = "get recent" — all records get full term frequency
            termFreq = 1.0;
        }

        // 2. Type weight: explicit memories are more valuable than conversation archives
        double typeWeight = record.RecordType switch
        {
            MemoryRecordType.ExplicitPreference => 1.0,
            MemoryRecordType.SemanticPersonalMemory => 0.8,
            MemoryRecordType.WorkingMemory => 0.7,
            MemoryRecordType.EpisodicMemory => 0.6,
            MemoryRecordType.ConversationArchive => 0.4,
            MemoryRecordType.KnowledgeGraphNode => 0.5,
            _ => 0.5
        };

        // 3. Recency: exponential decay over 30 days
        var age = DateTimeOffset.UtcNow - record.CreatedAt;
        double recency = Math.Exp(-age.TotalDays / 30.0);

        // 4. Confidence
        double confidence = record.Confidence;

        return 0.35 * termFreq + 0.25 * typeWeight + 0.20 * recency + 0.20 * confidence;
    }

    /// <summary>
    /// Extract capability ID from query context.
    /// For now, uses a default capability. In production, this would come from
    /// authenticated session context or capability invocation metadata.
    /// </summary>
    private static string ExtractCapabilityId(MemoryRetrievalQuery query)
    {
        // The invoking capability identifies itself on the query; otherwise system default.
        return string.IsNullOrWhiteSpace(query.RequestingCapabilityId)
            ? "CAP-SYSTEM-DEFAULT"
            : query.RequestingCapabilityId;
    }
}
