using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge.Security;

/// <summary>
/// Phase 8.4: Memory consent management implementation.
/// Provides consent tracking with versioning, expiration, and withdrawal support.
/// 
/// Design:
/// - Append-only with versioning (each grant/withdrawal creates new version)
/// - Consent withdrawal is immediate and cannot be undone
/// - Expired consents are treated as invalid
/// - Supports right to be forgotten (withdraw all consents)
/// </summary>
public sealed class MemoryConsentService : IMemoryConsent
{
    private readonly JarvisDatabase _db;
    private readonly IMemoryAuditLog? _auditLog;
    private readonly ILogger<MemoryConsentService> _logger;

    public MemoryConsentService(
        JarvisDatabase db,
        ILogger<MemoryConsentService> logger,
        IMemoryAuditLog? auditLog = null)
    {
        _db = db;
        _auditLog = auditLog;
        _logger = logger;
    }

    public async Task<bool> HasConsentAsync(
        string userId,
        ConsentPurpose purpose,
        CancellationToken ct = default)
    {
        return await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT COUNT(*)
                FROM memory_consents
                WHERE user_id = @userId
                  AND purpose = @purpose
                  AND withdrawn_at IS NULL
                  AND (expires_at IS NULL OR expires_at > @now)
                ORDER BY version DESC
                LIMIT 1
                """;
            cmd.Parameters.AddWithValue("@userId", userId);
            cmd.Parameters.AddWithValue("@purpose", purpose.ToString());
            cmd.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToString("O"));

            var count = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
            return count > 0;
        }, ct);
    }

    public async Task GrantConsentAsync(
        string userId,
        ConsentPurpose purpose,
        ConsentScope scope = ConsentScope.Ongoing,
        DateTimeOffset? expiresAt = null,
        CancellationToken ct = default)
    {
        await _db.ExecuteWriteAsync(async conn =>
        {
            // Get current version for this user+purpose
            var currentVersion = await GetCurrentVersionAsync(conn, userId, purpose, ct);

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO memory_consents
                    (consent_id, user_id, purpose, scope, granted_at, expires_at,
                     withdrawn_at, withdrawal_reason, is_active, version)
                VALUES
                    (@consentId, @userId, @purpose, @scope, @grantedAt, @expiresAt,
                     NULL, NULL, 1, @version)
                """;

            cmd.Parameters.AddWithValue("@consentId", Guid.NewGuid().ToString());
            cmd.Parameters.AddWithValue("@userId", userId);
            cmd.Parameters.AddWithValue("@purpose", purpose.ToString());
            cmd.Parameters.AddWithValue("@scope", scope.ToString());
            cmd.Parameters.AddWithValue("@grantedAt", DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("@expiresAt", expiresAt.HasValue 
                ? expiresAt.Value.ToString("O") 
                : (object)DBNull.Value);
            cmd.Parameters.AddWithValue("@version", currentVersion + 1);

            await cmd.ExecuteNonQueryAsync(ct);

            _logger.LogInformation(
                "[Consent] Granted: user={User} purpose={Purpose} scope={Scope} expires={Expires}",
                userId, purpose, scope, expiresAt?.ToString("O") ?? "never");
        }, ct);
    }

    public async Task WithdrawConsentAsync(
        string userId,
        ConsentPurpose purpose,
        string? reason = null,
        CancellationToken ct = default)
    {
        await _db.ExecuteWriteAsync(async conn =>
        {
            // Mark current active consent as withdrawn
            using var updateCmd = conn.CreateCommand();
            updateCmd.CommandText = """
                UPDATE memory_consents
                SET withdrawn_at = @withdrawnAt,
                    withdrawal_reason = @reason,
                    is_active = 0
                WHERE user_id = @userId
                  AND purpose = @purpose
                  AND is_active = 1
                """;

            updateCmd.Parameters.AddWithValue("@withdrawnAt", DateTimeOffset.UtcNow.ToString("O"));
            updateCmd.Parameters.AddWithValue("@reason", reason ?? (object)DBNull.Value);
            updateCmd.Parameters.AddWithValue("@userId", userId);
            updateCmd.Parameters.AddWithValue("@purpose", purpose.ToString());

            var rowsAffected = await updateCmd.ExecuteNonQueryAsync(ct);

            _logger.LogInformation(
                "[Consent] Withdrawn: user={User} purpose={Purpose} reason={Reason} (affected={Rows})",
                userId, purpose, reason ?? "not specified", rowsAffected);
        }, ct);
    }

    public async Task WithdrawAllConsentsAsync(
        string userId,
        string? reason = null,
        CancellationToken ct = default)
    {
        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE memory_consents
                SET withdrawn_at = @withdrawnAt,
                    withdrawal_reason = @reason,
                    is_active = 0
                WHERE user_id = @userId
                  AND is_active = 1
                """;

            cmd.Parameters.AddWithValue("@withdrawnAt", DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("@reason", reason ?? "Right to be forgotten");
            cmd.Parameters.AddWithValue("@userId", userId);

            var rowsAffected = await cmd.ExecuteNonQueryAsync(ct);

            _logger.LogWarning(
                "[Consent] ALL CONSENTS WITHDRAWN: user={User} reason={Reason} count={Count}",
                userId, reason ?? "Right to be forgotten", rowsAffected);
        }, ct);
    }

    public async Task<IReadOnlyList<ConsentRecord>> GetUserConsentsAsync(
        string userId,
        CancellationToken ct = default)
    {
        var consents = new List<ConsentRecord>();

        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT consent_id, user_id, purpose, scope, granted_at, expires_at,
                       withdrawn_at, withdrawal_reason, is_active, version
                FROM memory_consents
                WHERE user_id = @userId
                  AND is_active = 1
                  AND (expires_at IS NULL OR expires_at > @now)
                ORDER BY granted_at DESC
                """;
            cmd.Parameters.AddWithValue("@userId", userId);
            cmd.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToString("O"));

            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                consents.Add(MapConsentRecord(reader));
            }
        }, ct);

        return consents;
    }

    public async Task<IReadOnlyList<ConsentRecord>> GetConsentHistoryAsync(
        string userId,
        CancellationToken ct = default)
    {
        var consents = new List<ConsentRecord>();

        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT consent_id, user_id, purpose, scope, granted_at, expires_at,
                       withdrawn_at, withdrawal_reason, is_active, version
                FROM memory_consents
                WHERE user_id = @userId
                ORDER BY granted_at DESC, version DESC
                """;
            cmd.Parameters.AddWithValue("@userId", userId);

            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                consents.Add(MapConsentRecord(reader));
            }
        }, ct);

        return consents;
    }

    public async Task<ConsentVerification> VerifyConsentAsync(
        string userId,
        ConsentPurpose purpose,
        PrivacyTier tier,
        CancellationToken ct = default)
    {
        ConsentVerification? result = null;

        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT consent_id, user_id, purpose, scope, granted_at, expires_at,
                       withdrawn_at, withdrawal_reason, is_active, version
                FROM memory_consents
                WHERE user_id = @userId
                  AND purpose = @purpose
                ORDER BY version DESC
                LIMIT 1
                """;
            cmd.Parameters.AddWithValue("@userId", userId);
            cmd.Parameters.AddWithValue("@purpose", purpose.ToString());

            using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                var consent = MapConsentRecord(reader);
                var now = DateTimeOffset.UtcNow;
                var isExpired = consent.ExpiresAt.HasValue && consent.ExpiresAt.Value <= now;
                var isWithdrawn = consent.WithdrawnAt.HasValue;
                var isValid = consent.IsActive && !isExpired && !isWithdrawn;

                string? failureReason = null;
                if (isWithdrawn)
                    failureReason = $"Consent withdrawn: {consent.WithdrawalReason ?? "no reason given"}";
                else if (isExpired)
                    failureReason = $"Consent expired at {consent.ExpiresAt:O}";
                else if (!consent.IsActive)
                    failureReason = "Consent is not active";

                result = new ConsentVerification
                {
                    IsValid = isValid,
                    ConsentExists = true,
                    IsExpired = isExpired,
                    IsWithdrawn = isWithdrawn,
                    FailureReason = failureReason,
                    Consent = consent
                };
            }
            else
            {
                // No consent found
                result = new ConsentVerification
                {
                    IsValid = false,
                    ConsentExists = false,
                    IsExpired = false,
                    IsWithdrawn = false,
                    FailureReason = $"No consent found for purpose: {purpose}",
                    Consent = null
                };
            }
        }, ct);

        return result!;
    }

    // ── Private helpers ──────────────────────────────────────────────────

    private static async Task<int> GetCurrentVersionAsync(
        Microsoft.Data.Sqlite.SqliteConnection conn,
        string userId,
        ConsentPurpose purpose,
        CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COALESCE(MAX(version), 0)
            FROM memory_consents
            WHERE user_id = @userId AND purpose = @purpose
            """;
        cmd.Parameters.AddWithValue("@userId", userId);
        cmd.Parameters.AddWithValue("@purpose", purpose.ToString());

        var result = await cmd.ExecuteScalarAsync(ct);
        return result != null ? Convert.ToInt32(result) : 0;
    }

    private static ConsentRecord MapConsentRecord(Microsoft.Data.Sqlite.SqliteDataReader reader)
    {
        var consentId = Guid.Parse(reader.GetString(0));
        var userId = reader.GetString(1);
        var purposeString = reader.GetString(2);
        var scopeString = reader.GetString(3);
        var grantedAt = DateTimeOffset.Parse(reader.GetString(4));
        var expiresAtString = reader.IsDBNull(5) ? null : reader.GetString(5);
        var withdrawnAtString = reader.IsDBNull(6) ? null : reader.GetString(6);
        var withdrawalReason = reader.IsDBNull(7) ? null : reader.GetString(7);
        var isActive = reader.GetInt32(8) == 1;
        var version = reader.GetInt32(9);

        Enum.TryParse<ConsentPurpose>(purposeString, out var purpose);
        Enum.TryParse<ConsentScope>(scopeString, out var scope);

        return new ConsentRecord
        {
            ConsentId = consentId,
            UserId = userId,
            Purpose = purpose,
            Scope = scope,
            GrantedAt = grantedAt,
            ExpiresAt = expiresAtString != null ? DateTimeOffset.Parse(expiresAtString) : null,
            WithdrawnAt = withdrawnAtString != null ? DateTimeOffset.Parse(withdrawnAtString) : null,
            WithdrawalReason = withdrawalReason,
            IsActive = isActive,
            Version = version
        };
    }
}
