using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace JARVIS.MemoryAndKnowledge.Security;

/// <summary>
/// Phase 8.3: Memory audit logging implementation.
/// Provides tamper-evident, append-only audit trail for all memory operations.
/// 
/// Design:
/// - All entries are append-only (no updates or deletes)
/// - Security-relevant events are flagged for priority review
/// - Structured additional data stored as JSON
/// - Indexed by timestamp, record_id, capability_id, and event type
/// </summary>
public sealed class MemoryAuditLogService : IMemoryAuditLog
{
    private readonly JarvisDatabase _db;
    private readonly ILogger<MemoryAuditLogService> _logger;

    public MemoryAuditLogService(
        JarvisDatabase db,
        ILogger<MemoryAuditLogService> logger)
    {
        _db = db;
        _logger = logger;
    }

    public async Task LogReadAsync(
        string capabilityId,
        Guid recordId,
        PrivacyTier tier,
        bool accessGranted,
        string? denialReason = null,
        CancellationToken ct = default)
    {
        var eventType = accessGranted ? AuditEventType.MemoryRead : AuditEventType.AccessDenied;
        var isSecurityRelevant = !accessGranted;

        await WriteAuditEntryAsync(
            eventType: eventType,
            capabilityId: capabilityId,
            recordId: recordId,
            privacyTier: tier,
            success: accessGranted,
            denialReason: denialReason,
            isSecurityRelevant: isSecurityRelevant,
            ct: ct);

        if (!accessGranted)
        {
            _logger.LogWarning(
                "[Audit] Access denied: capability={Cap} record={RecordId} tier={Tier} reason={Reason}",
                capabilityId, recordId, tier, denialReason ?? "unknown");
        }
    }

    public async Task LogWriteAsync(
        string capabilityId,
        Guid recordId,
        PrivacyTier tier,
        MemoryRecordType recordType,
        bool wasEncrypted,
        bool accessGranted,
        string? denialReason = null,
        CancellationToken ct = default)
    {
        var eventType = accessGranted ? AuditEventType.MemoryWrite : AuditEventType.AccessDenied;
        var isSecurityRelevant = !accessGranted || tier >= PrivacyTier.Sensitive;

        var additionalData = new
        {
            RecordType = recordType.ToString(),
            WasEncrypted = wasEncrypted
        };

        await WriteAuditEntryAsync(
            eventType: eventType,
            capabilityId: capabilityId,
            recordId: recordId,
            privacyTier: tier,
            success: accessGranted,
            denialReason: denialReason,
            additionalData: JsonSerializer.Serialize(additionalData),
            isSecurityRelevant: isSecurityRelevant,
            ct: ct);

        if (!accessGranted)
        {
            _logger.LogWarning(
                "[Audit] Write denied: capability={Cap} tier={Tier} reason={Reason}",
                capabilityId, tier, denialReason ?? "unknown");
        }
    }

    public async Task LogDeleteAsync(
        string capabilityId,
        Guid recordId,
        PrivacyTier tier,
        bool accessGranted,
        string? denialReason = null,
        CancellationToken ct = default)
    {
        var eventType = accessGranted ? AuditEventType.MemoryDelete : AuditEventType.AccessDenied;
        var isSecurityRelevant = true; // All deletions are security-relevant

        await WriteAuditEntryAsync(
            eventType: eventType,
            capabilityId: capabilityId,
            recordId: recordId,
            privacyTier: tier,
            success: accessGranted,
            denialReason: denialReason,
            isSecurityRelevant: isSecurityRelevant,
            ct: ct);

        _logger.LogInformation(
            "[Audit] Delete {Result}: capability={Cap} record={RecordId}",
            accessGranted ? "granted" : "denied",
            capabilityId, recordId);
    }

    public async Task LogAccessGrantChangeAsync(
        string capabilityId,
        PrivacyTier newMaxTier,
        AccessGrantType grantType,
        DateTimeOffset? expiresAt,
        string grantedBy,
        CancellationToken ct = default)
    {
        var additionalData = new
        {
            NewMaxTier = newMaxTier.ToString(),
            GrantType = grantType.ToString(),
            ExpiresAt = expiresAt?.ToString("O"),
            GrantedBy = grantedBy
        };

        await WriteAuditEntryAsync(
            eventType: AuditEventType.AccessGranted,
            capabilityId: capabilityId,
            recordId: null,
            privacyTier: newMaxTier,
            success: true,
            denialReason: null,
            additionalData: JsonSerializer.Serialize(additionalData),
            isSecurityRelevant: true,
            ct: ct);

        _logger.LogInformation(
            "[Audit] Access granted: capability={Cap} tier={Tier} by={GrantedBy}",
            capabilityId, newMaxTier, grantedBy);
    }

    public async Task LogAccessRevocationAsync(
        string capabilityId,
        string revokedBy,
        CancellationToken ct = default)
    {
        var additionalData = new
        {
            RevokedBy = revokedBy
        };

        await WriteAuditEntryAsync(
            eventType: AuditEventType.AccessRevoked,
            capabilityId: capabilityId,
            recordId: null,
            privacyTier: null,
            success: true,
            denialReason: null,
            additionalData: JsonSerializer.Serialize(additionalData),
            isSecurityRelevant: true,
            ct: ct);

        _logger.LogInformation(
            "[Audit] Access revoked: capability={Cap} by={RevokedBy}",
            capabilityId, revokedBy);
    }

    public async Task LogEncryptionEventAsync(
        Guid recordId,
        EncryptionEventType eventType,
        bool success,
        string? errorDetail = null,
        CancellationToken ct = default)
    {
        var auditEventType = (eventType, success) switch
        {
            (EncryptionEventType.Encrypt, true) => AuditEventType.EncryptionSuccess,
            (EncryptionEventType.Encrypt, false) => AuditEventType.EncryptionFailure,
            (EncryptionEventType.Decrypt, true) => AuditEventType.DecryptionSuccess,
            (EncryptionEventType.Decrypt, false) => AuditEventType.DecryptionFailure,
            _ => AuditEventType.EncryptionSuccess
        };

        var additionalData = new
        {
            EncryptionEventType = eventType.ToString(),
            ErrorDetail = errorDetail
        };

        await WriteAuditEntryAsync(
            eventType: auditEventType,
            capabilityId: "SYSTEM-ENCRYPTION",
            recordId: recordId,
            privacyTier: null,
            success: success,
            denialReason: errorDetail,
            additionalData: JsonSerializer.Serialize(additionalData),
            isSecurityRelevant: !success,
            ct: ct);

        if (!success)
        {
            _logger.LogError(
                "[Audit] Encryption event failed: record={RecordId} type={Type} error={Error}",
                recordId, eventType, errorDetail ?? "unknown");
        }
    }

    public async Task LogSecurityViolationAsync(
        string capabilityId,
        string violationType,
        string description,
        Guid? recordId = null,
        CancellationToken ct = default)
    {
        var additionalData = new
        {
            ViolationType = violationType,
            Description = description
        };

        await WriteAuditEntryAsync(
            eventType: AuditEventType.SecurityViolation,
            capabilityId: capabilityId,
            recordId: recordId,
            privacyTier: null,
            success: false,
            denialReason: description,
            additionalData: JsonSerializer.Serialize(additionalData),
            isSecurityRelevant: true,
            ct: ct);

        _logger.LogError(
            "[Audit] SECURITY VIOLATION: capability={Cap} type={Type} desc={Desc}",
            capabilityId, violationType, description);
    }

    public async Task<IReadOnlyList<AuditEntry>> GetAuditTrailAsync(
        Guid recordId,
        DateTimeOffset? since = null,
        CancellationToken ct = default)
    {
        var entries = new List<AuditEntry>();

        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT audit_id, timestamp, event_type, capability_id, record_id,
                       privacy_tier, success, denial_reason, additional_data, is_security_relevant
                FROM memory_audit_log
                WHERE record_id = @recordId
                  AND (@since IS NULL OR timestamp >= @since)
                ORDER BY timestamp DESC
                """;
            cmd.Parameters.AddWithValue("@recordId", recordId.ToString());
            cmd.Parameters.AddWithValue("@since", since.HasValue ? since.Value.ToString("O") : (object)DBNull.Value);

            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                entries.Add(MapAuditEntry(reader));
            }
        }, ct);

        return entries;
    }

    public async Task<IReadOnlyList<AuditEntry>> GetCapabilityAuditTrailAsync(
        string capabilityId,
        DateTimeOffset? since = null,
        CancellationToken ct = default)
    {
        var entries = new List<AuditEntry>();

        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT audit_id, timestamp, event_type, capability_id, record_id,
                       privacy_tier, success, denial_reason, additional_data, is_security_relevant
                FROM memory_audit_log
                WHERE capability_id = @capId
                  AND (@since IS NULL OR timestamp >= @since)
                ORDER BY timestamp DESC
                LIMIT 1000
                """;
            cmd.Parameters.AddWithValue("@capId", capabilityId);
            cmd.Parameters.AddWithValue("@since", since.HasValue ? since.Value.ToString("O") : (object)DBNull.Value);

            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                entries.Add(MapAuditEntry(reader));
            }
        }, ct);

        return entries;
    }

    public async Task<IReadOnlyList<AuditEntry>> GetSecurityViolationsAsync(
        DateTimeOffset? since = null,
        int maxResults = 100,
        CancellationToken ct = default)
    {
        var entries = new List<AuditEntry>();

        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT audit_id, timestamp, event_type, capability_id, record_id,
                       privacy_tier, success, denial_reason, additional_data, is_security_relevant
                FROM memory_audit_log
                WHERE is_security_relevant = 1
                  AND (@since IS NULL OR timestamp >= @since)
                ORDER BY timestamp DESC
                LIMIT @limit
                """;
            cmd.Parameters.AddWithValue("@since", since.HasValue ? since.Value.ToString("O") : (object)DBNull.Value);
            cmd.Parameters.AddWithValue("@limit", maxResults);

            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                entries.Add(MapAuditEntry(reader));
            }
        }, ct);

        return entries;
    }

    // ── Private helpers ──────────────────────────────────────────────────

    private async Task WriteAuditEntryAsync(
        AuditEventType eventType,
        string capabilityId,
        Guid? recordId,
        PrivacyTier? privacyTier,
        bool success,
        string? denialReason,
        string? additionalData = null,
        bool isSecurityRelevant = false,
        CancellationToken ct = default)
    {
        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO memory_audit_log
                    (audit_id, timestamp, event_type, capability_id, record_id,
                     privacy_tier, success, denial_reason, additional_data, is_security_relevant)
                VALUES
                    (@auditId, @timestamp, @eventType, @capId, @recordId,
                     @tier, @success, @denialReason, @additionalData, @isSecurityRelevant)
                """;

            cmd.Parameters.AddWithValue("@auditId", Guid.NewGuid().ToString());
            cmd.Parameters.AddWithValue("@timestamp", DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("@eventType", eventType.ToString());
            cmd.Parameters.AddWithValue("@capId", capabilityId);
            cmd.Parameters.AddWithValue("@recordId", recordId.HasValue ? recordId.Value.ToString() : (object)DBNull.Value);
            cmd.Parameters.AddWithValue("@tier", privacyTier?.ToString() ?? (object)DBNull.Value);
            cmd.Parameters.AddWithValue("@success", success ? 1 : 0);
            cmd.Parameters.AddWithValue("@denialReason", denialReason ?? (object)DBNull.Value);
            cmd.Parameters.AddWithValue("@additionalData", additionalData ?? (object)DBNull.Value);
            cmd.Parameters.AddWithValue("@isSecurityRelevant", isSecurityRelevant ? 1 : 0);

            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
    }

    private static AuditEntry MapAuditEntry(Microsoft.Data.Sqlite.SqliteDataReader reader)
    {
        var auditId = Guid.Parse(reader.GetString(0));
        var timestamp = DateTimeOffset.Parse(reader.GetString(1));
        var eventTypeString = reader.GetString(2);
        var capabilityId = reader.GetString(3);
        var recordIdString = reader.IsDBNull(4) ? null : reader.GetString(4);
        var privacyTierString = reader.IsDBNull(5) ? null : reader.GetString(5);
        var success = reader.GetInt32(6) == 1;
        var denialReason = reader.IsDBNull(7) ? null : reader.GetString(7);
        var additionalData = reader.IsDBNull(8) ? null : reader.GetString(8);
        var isSecurityRelevant = reader.GetInt32(9) == 1;

        Enum.TryParse<AuditEventType>(eventTypeString, out var eventType);
        Guid? recordId = recordIdString != null ? Guid.Parse(recordIdString) : null;
        PrivacyTier? privacyTier = privacyTierString != null && Enum.TryParse<PrivacyTier>(privacyTierString, out var pt) ? pt : null;

        return new AuditEntry
        {
            AuditId = auditId,
            Timestamp = timestamp,
            EventType = eventType,
            CapabilityId = capabilityId,
            RecordId = recordId,
            PrivacyTier = privacyTier,
            Success = success,
            DenialReason = denialReason,
            AdditionalData = additionalData,
            IsSecurityRelevant = isSecurityRelevant
        };
    }
}
