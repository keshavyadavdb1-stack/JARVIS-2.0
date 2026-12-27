using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge.Security;

/// <summary>
/// Phase 8.2: Memory access control enforcement.
/// Implements fine-grained authorization for memory records based on privacy tier.
/// 
/// Policy:
/// - Internal: Accessible to all authenticated components (default)
/// - Sensitive+: Requires explicit grant
/// - Grants can be session-scoped, temporary, or persistent
/// - All access decisions are audited
/// </summary>
public sealed class MemoryAccessControlService : IMemoryAccessControl
{
    private static readonly HashSet<string> OwnerMemoryCapabilities = new(StringComparer.OrdinalIgnoreCase)
    {
        JARVIS.Contracts.Capabilities.CapabilityId.RecallMemory.Value,
        JARVIS.Contracts.Capabilities.CapabilityId.CorrectMemory.Value,
        JARVIS.Contracts.Capabilities.CapabilityId.DeleteMemory.Value,
        JARVIS.Contracts.Capabilities.CapabilityId.ExportMemory.Value,
    };

    private readonly JarvisDatabase _db;
    private readonly IMemoryAuditLog? _auditLog;
    private readonly ILogger<MemoryAccessControlService> _logger;

    public MemoryAccessControlService(
        JarvisDatabase db,
        ILogger<MemoryAccessControlService> logger,
        IMemoryAuditLog? auditLog = null)
    {
        _db = db;
        _auditLog = auditLog;
        _logger = logger;
    }

    public async Task<bool> CanReadAsync(PrivacyTier tier, string capabilityId, CancellationToken ct = default)
    {
        // Internal tier is accessible to all
        if (tier == PrivacyTier.Internal)
        {
            _logger.LogDebug("[AccessControl] Allow read: {Capability} → {Tier} (default policy)", capabilityId, tier);
            return true;
        }

        // Check for explicit grant
        var maxTier = await GetMaxAccessTierAsync(capabilityId, ct);
        var canAccess = maxTier >= tier;

        _logger.LogDebug(
            "[AccessControl] {Decision} read: {Capability} → {Tier} (max: {MaxTier})",
            canAccess ? "Allow" : "Deny",
            capabilityId,
            tier,
            maxTier);

        return canAccess;
    }

    public async Task<bool> CanWriteAsync(PrivacyTier tier, string capabilityId, CancellationToken ct = default)
    {
        // Same policy as read for now (could be more restrictive in future)
        return await CanReadAsync(tier, capabilityId, ct);
    }

    public async Task<PrivacyTier> GetMaxAccessTierAsync(string capabilityId, CancellationToken ct = default)
    {
        return await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT max_tier
                FROM memory_access_grants
                WHERE capability_id = @capId
                  AND (expires_at IS NULL OR expires_at > @now)
                ORDER BY max_tier DESC
                LIMIT 1
                """;
            cmd.Parameters.AddWithValue("@capId", capabilityId);
            cmd.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToString("O"));

            var result = await cmd.ExecuteScalarAsync(ct);
            if (result == null || result == DBNull.Value)
            {
                // No grant found. The user's own memory capabilities (recall / correct /
                // delete / export, invoked by the user and shown locally) own the user's
                // memories; everything else defaults to Internal.
                return OwnerMemoryCapabilities.Contains(capabilityId)
                    ? PrivacyTier.PrivacyCritical
                    : PrivacyTier.Internal;
            }

            var tierString = result.ToString();
            if (Enum.TryParse<PrivacyTier>(tierString, out var tier))
            {
                return tier;
            }

            _logger.LogWarning("[AccessControl] Invalid tier in grant: {Tier} for {Capability}", tierString, capabilityId);
            return PrivacyTier.Internal;
        }, ct);
    }

    public async Task GrantAccessAsync(
        string capabilityId,
        PrivacyTier maxTier,
        TimeSpan? duration = null,
        AccessGrantType grantType = AccessGrantType.Session,
        CancellationToken ct = default)
    {
        DateTimeOffset? expiresAt = null;
        await _db.ExecuteWriteAsync(async conn =>
        {
            // A9: the DELETE and INSERT are one atomic grant replacement. Without an
            // explicit transaction a failure between them (or the SQLITE_BUSY retry
            // re-running this delegate) deletes the previous grant and writes nothing.
            using var tx = conn.BeginTransaction();

            // Remove any existing grants for this capability (upsert pattern)
            using var deleteCmd = conn.CreateCommand();
            deleteCmd.Transaction = tx;
            deleteCmd.CommandText = "DELETE FROM memory_access_grants WHERE capability_id = @capId";
            deleteCmd.Parameters.AddWithValue("@capId", capabilityId);
            await deleteCmd.ExecuteNonQueryAsync(ct);

            // Insert new grant
            using var insertCmd = conn.CreateCommand();
            insertCmd.Transaction = tx;
            insertCmd.CommandText = """
                INSERT INTO memory_access_grants
                    (capability_id, max_tier, granted_at, expires_at, grant_type, granted_by)
                VALUES
                    (@capId, @tier, @granted, @expires, @type, @grantedBy)
                """;

            var grantedAt = DateTimeOffset.UtcNow;
            expiresAt = duration.HasValue ? grantedAt.Add(duration.Value) : (DateTimeOffset?)null;

            insertCmd.Parameters.AddWithValue("@capId", capabilityId);
            insertCmd.Parameters.AddWithValue("@tier", maxTier.ToString());
            insertCmd.Parameters.AddWithValue("@granted", grantedAt.ToString("O"));
            insertCmd.Parameters.AddWithValue("@expires", expiresAt.HasValue 
                ? expiresAt.Value.ToString("O") 
                : (object)DBNull.Value);
            insertCmd.Parameters.AddWithValue("@type", grantType.ToString());
            insertCmd.Parameters.AddWithValue("@grantedBy", "system");  // Could be user ID in future

            await insertCmd.ExecuteNonQueryAsync(ct);

            tx.Commit();

            _logger.LogInformation(
                "[AccessControl] Granted access: {Capability} → {Tier} ({Type}, expires: {Expires})",
                capabilityId,
                maxTier,
                grantType,
                expiresAt?.ToString("O") ?? "never");
        }, ct);

        // F40: audit AFTER releasing the write lock. The audit log writes through the same
        // non-reentrant lock, so auditing inside the callback deadlocked every grant.
        if (_auditLog != null)
        {
            await _auditLog.LogAccessGrantChangeAsync(
                capabilityId,
                maxTier,
                grantType,
                expiresAt,
                "system",
                ct);
        }
    }

    public async Task RevokeAccessAsync(string capabilityId, CancellationToken ct = default)
    {
        var rowsAffected = 0;
        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM memory_access_grants WHERE capability_id = @capId";
            cmd.Parameters.AddWithValue("@capId", capabilityId);
            
            rowsAffected = await cmd.ExecuteNonQueryAsync(ct);

            _logger.LogInformation(
                "[AccessControl] Revoked access: {Capability} ({Rows} grants removed)",
                capabilityId,
                rowsAffected);
        }, ct);

        // F40: audit after the write lock is released (see GrantAccessAsync).
        if (_auditLog != null && rowsAffected > 0)
        {
            await _auditLog.LogAccessRevocationAsync(
                capabilityId,
                "system",
                ct);
        }
    }

    public async Task<IReadOnlyList<AccessGrant>> GetActiveGrantsAsync(CancellationToken ct = default)
    {
        var grants = new List<AccessGrant>();

        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT capability_id, max_tier, granted_at, expires_at, grant_type, granted_by
                FROM memory_access_grants
                WHERE expires_at IS NULL OR expires_at > @now
                ORDER BY granted_at DESC
                """;
            cmd.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToString("O"));

            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var capabilityId = reader.GetString(0);
                var tierString = reader.GetString(1);
                var grantedAt = DateTimeOffset.Parse(reader.GetString(2));
                var expiresAtString = reader.IsDBNull(3) ? null : reader.GetString(3);
                var grantTypeString = reader.GetString(4);
                var grantedBy = reader.GetString(5);

                if (!Enum.TryParse<PrivacyTier>(tierString, out var tier))
                {
                    _logger.LogWarning("[AccessControl] Skipping invalid tier: {Tier}", tierString);
                    continue;
                }

                if (!Enum.TryParse<AccessGrantType>(grantTypeString, out var grantType))
                {
                    _logger.LogWarning("[AccessControl] Skipping invalid grant type: {Type}", grantTypeString);
                    continue;
                }

                grants.Add(new AccessGrant
                {
                    CapabilityId = capabilityId,
                    MaxTier = tier,
                    GrantedAt = grantedAt,
                    ExpiresAt = expiresAtString != null ? DateTimeOffset.Parse(expiresAtString) : null,
                    GrantType = grantType,
                    GrantedBy = grantedBy
                });
            }
        }, ct);

        return grants;
    }
}
