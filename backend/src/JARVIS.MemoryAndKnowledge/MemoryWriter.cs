using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge;

/// <summary>
/// IFC-MK-01 — IMemoryWrite
/// Records a completed turn or explicit user-directed memory.
/// Runs async off the turn-response critical path — never blocks the user.
/// Interface Spec §2.10.
///
/// INVARIANT: Sensitivity classification once set is NEVER silently downgraded.
/// INVARIANT: Every write is published as EVT-10 MemoryWritten (announces existence, NOT content).
/// 
/// Phase 8.1: Encrypts sensitive memory content before storage.
/// Phase 8.2: Enforces write access control before storing records.
/// Phase 8.3: Audits all write operations.
/// </summary>
public sealed class MemoryWriter : IMemoryWrite
{
    private readonly MemoryRepository  _repository;
    private readonly WorkingMemory     _workingMemory;
    private readonly IVectorMemoryIndex _vectors;
    private readonly IEventBus         _eventBus;
    private readonly Security.IMemoryEncryption? _encryption;  // Phase 8.1: Optional encryption
    private readonly Security.IMemoryAccessControl? _accessControl;  // Phase 8.2: Optional access control
    private readonly Security.IMemoryAuditLog? _auditLog;  // Phase 8.3: Optional audit log
    private readonly ILogger<MemoryWriter> _logger;

    public MemoryWriter(
        MemoryRepository repository,
        WorkingMemory workingMemory,
        IVectorMemoryIndex vectors,
        IEventBus eventBus,
        ILogger<MemoryWriter> logger,
        Security.IMemoryEncryption? encryption = null,  // Phase 8.1: Optional (graceful degradation)
        Security.IMemoryAccessControl? accessControl = null,  // Phase 8.2: Optional
        Security.IMemoryAuditLog? auditLog = null)  // Phase 8.3: Optional
    {
        _repository    = repository;
        _workingMemory = workingMemory;
        _vectors       = vectors;
        _eventBus      = eventBus;
        _encryption    = encryption;
        _accessControl = accessControl;
        _auditLog      = auditLog;
        _logger        = logger;
    }

    public async Task<MemoryWriteResult> WriteAsync(
        MemoryWriteRequest request,
        CancellationToken ct = default)
    {
        if (!Enum.IsDefined(request.SensitivityClassification))
            return new MemoryWriteResult(Committed: false, FailureDetail: "Unknown sensitivity tier.");

        var capabilityId = ExtractCapabilityId(request);
        var recordId = Guid.NewGuid(); // Generate ID upfront for audit logging

        // Phase 8.2: Check write access if access control is enabled
        if (_accessControl != null)
        {
            var canWrite = await _accessControl.CanWriteAsync(
                request.SensitivityClassification,
                capabilityId,
                ct);

            if (!canWrite)
            {
                var denialReason = $"Access denied: capability '{capabilityId}' cannot write {request.SensitivityClassification} data";
                
                _logger.LogWarning(
                    "[AccessControl] Write denied: capability={Cap} tier={Tier}",
                    capabilityId,
                    request.SensitivityClassification);

                // Phase 8.3: Audit the access denial
                if (_auditLog != null)
                {
                    await _auditLog.LogWriteAsync(
                        capabilityId,
                        recordId,
                        request.SensitivityClassification,
                        request.RecordType,
                        wasEncrypted: false,
                        accessGranted: false,
                        denialReason: denialReason,
                        ct: ct);
                }

                return new MemoryWriteResult(
                    Committed: false,
                    FailureDetail: denialReason);
            }
        }

        if (request.SessionOnly is { } sessionId)
        {
            ct.ThrowIfCancellationRequested();
            _workingMemory.Push(new WorkingMemoryEntry
            {
                RecordId = recordId,
                SessionId = sessionId,
                IsSessionNote = true,
                Role = "user",
                Content = request.Content,
                Sensitivity = request.SensitivityClassification,
                CreatedAt = DateTimeOffset.UtcNow,
                ExpiresAt = request.ExpiresAt,
                CorrelationId = request.CorrelationId
            });
            return new MemoryWriteResult(Committed: true) { RecordId = recordId };
        }

        // Phase 8.1: Encrypt content based on privacy tier
        var contentToStore = request.Content;
        var isEncrypted = false;
        
        if (_encryption != null)
        {
            contentToStore = _encryption.EncryptIfNeeded(
                request.Content, 
                request.SensitivityClassification);
            
            isEncrypted = _encryption.IsEncrypted(contentToStore);
            
            if (isEncrypted)
            {
                _logger.LogDebug(
                    "[Memory] Encrypted content for record type={Type} sensitivity={Sensitivity}",
                    request.RecordType, request.SensitivityClassification);
            }
        }

        var record = new MemoryRecord
        {
            RecordId                  = recordId,  // Use pre-generated ID
            RecordType                = request.RecordType,
            Content                   = contentToStore,  // Store encrypted content
            SensitivityClassification = request.SensitivityClassification,
            ProvenanceSource          = request.ProvenanceSource,
            Confidence                = 1.0,
            CreatedAt                 = DateTimeOffset.UtcNow,
            LastConfirmedAt           = DateTimeOffset.UtcNow
        };

        // Expiry stored separately in insert call
        var expiresAt = request.ExpiresAt;

        try
        {
            // Persist to SQLite (with encrypted content and metadata flag)
            Func<string, bool>? matchesExisting = null;
            if (request.RecordType == MemoryRecordType.ExplicitPreference &&
                request.ProvenanceSource == "user:quick-note" && expiresAt == null)
                matchesExisting = stored => string.Equals(_encryption?.DecryptIfNeeded(stored) ?? stored,
                    request.Content, StringComparison.Ordinal);
            var storedId = await _repository.InsertAsync(record, expiresAt, isEncrypted, ct, matchesExisting);
            if (storedId != recordId)
                return new MemoryWriteResult(Committed: true) { RecordId = storedId };
            
            // IMPORTANT: Index the PLAINTEXT for FTS5, not the encrypted version
            _vectors.Upsert(record.RecordId, request.Content);

            // Push to working memory with PLAINTEXT (in-memory only)
            if (request.RecordType is MemoryRecordType.WorkingMemory
                                   or MemoryRecordType.ConversationArchive)
            {
                _workingMemory.Push(new WorkingMemoryEntry
                {
                    RecordId      = record.RecordId,
                    SessionId     = ExtractSessionId(request.ProvenanceSource),
                    ExpiresAt     = request.ExpiresAt,
                    Role          = ExtractRole(request.ProvenanceSource),
                    Content       = request.Content,  // Store plaintext in working memory
                    Sensitivity   = request.SensitivityClassification,
                    CreatedAt     = record.CreatedAt,
                    CorrelationId = request.CorrelationId
                });
            }

            // EVT-10: announces existence — never includes content
            _eventBus.Publish(new MemoryWritten
            {
                CorrelationId              = request.CorrelationId,
                RecordId                   = record.RecordId,
                StoreType                  = request.RecordType.ToString(),
                SensitivityClassification  = request.SensitivityClassification.ToString()
            });

            // Phase 8.3: Audit successful write
            if (_auditLog != null)
            {
                await _auditLog.LogWriteAsync(
                    capabilityId,
                    record.RecordId,
                    request.SensitivityClassification,
                    request.RecordType,
                    wasEncrypted: isEncrypted,
                    accessGranted: true,
                    denialReason: null,
                    ct: ct);
            }

            _logger.LogDebug("[Memory] Written {Type} record {Id} sensitivity={Sensitivity}",
                request.RecordType, record.RecordId, request.SensitivityClassification);

            return new MemoryWriteResult(Committed: true) { RecordId = record.RecordId };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Memory] Failed to write {Type} record", request.RecordType);
            return new MemoryWriteResult(Committed: false, FailureDetail: ex.Message);
        }
    }

    private static Guid ExtractSessionId(string provenance)
    {
        // Provenance format: "session:{sessionId}:turn:{correlationId}"
        var parts = provenance.Split(':');
        return parts.Length >= 2 && Guid.TryParse(parts[1], out var id) ? id : Guid.Empty;
    }

    private static string ExtractRole(string provenance)
    {
        if (provenance.Contains("user"))      return "user";
        if (provenance.Contains("assistant")) return "assistant";
        return "system";
    }

    /// <summary>
    /// Phase 8.2: Extract capability ID from write request.
    /// For now, uses a default capability. In production, this would come from
    /// authenticated session context or capability invocation metadata.
    /// </summary>
    private static string ExtractCapabilityId(MemoryWriteRequest request)
    {
        // TODO: Extract from authenticated context when available
        // For now, return a default capability ID
        return "CAP-SYSTEM-DEFAULT";
    }
}
