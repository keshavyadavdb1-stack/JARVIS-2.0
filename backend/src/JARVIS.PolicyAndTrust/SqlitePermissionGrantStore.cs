using System.Collections.Concurrent;
using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace JARVIS.PolicyAndTrust;

/// <summary>
/// IFC-PT-02 — IPermissionGrantStore (SQLite-backed)
/// Records and queries persistent user permission grants.
/// Interface Spec §2.6.
///
/// INVARIANT: Grants NEVER silently expand scope on their own.
/// INVARIANT: A "once" grant NEVER auto-upgrades to "persistent".
/// INVARIANT: Store unavailable → fail-closed (treated as no-grants-exist).
///
/// Every grant write is published as EVT-19 PermissionGrantChanged (exactly-once-effect).
/// </summary>
internal sealed class SqlitePermissionGrantStore : IPermissionGrantStore
{
    private readonly ConcurrentDictionary<(CapabilityId Capability, string Scope, Guid Session), PermissionGrant> _sessionGrants = new();
    private readonly JarvisDatabase _db;
    private readonly IEventBus _eventBus;
    private readonly ILogger<SqlitePermissionGrantStore> _logger;

    public SqlitePermissionGrantStore(
        JarvisDatabase db,
        IEventBus eventBus,
        ILogger<SqlitePermissionGrantStore> logger)
    {
        _db = db;
        _eventBus = eventBus;
        _logger = logger;
    }

    public PermissionGrant? GetCurrentGrant(CapabilityId capabilityId, string permissionScope, Guid sessionId = default)
    {
        try
        {
            PermissionGrant? result = null;
            _db.ExecuteWriteAsync(async conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT capability_id, permission_scope, grant_scope, granted_at, expires_at, prompt_id
                    FROM permission_grants
                    WHERE capability_id = @cap AND permission_scope = @scope
                    LIMIT 1
                    """;
                cmd.Parameters.AddWithValue("@cap", capabilityId.Value);
                cmd.Parameters.AddWithValue("@scope", permissionScope);

                using var reader = await cmd.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    var grant = MapGrant(reader);
                    // Fail-closed: expired grants are treated as non-existent
                    // Legacy session grants have no session identity. They cannot authorize a turn.
                    result = grant.IsExpired() || IsForSession(grant.Scope) ? null : grant;
                }
            }).GetAwaiter().GetResult();
            // A stored denial wins over everything; otherwise the conversation's own answer comes first.
            if (result?.Scope == PermissionGrantScope.Deny || sessionId == Guid.Empty) return result;
            return _sessionGrants.TryGetValue((capabilityId, permissionScope, sessionId), out var sessionGrant)
                && !sessionGrant.IsExpired() ? sessionGrant : result;
        }
        catch (Exception ex)
        {
            // Fail-closed: store unavailable = no grant exists (Interface Spec §2.6)
            _logger.LogError(ex, "PermissionGrantStore unavailable — treating as no-grant (fail-closed)");
            return null;
        }
    }

    public void RecordGrant(PermissionGrant grant)
    {
        var priorGrant = GetCurrentGrant(grant.CapabilityId, grant.PermissionScope, grant.SessionId);
        if (grant.Scope is PermissionGrantScope.AllowOnce or PermissionGrantScope.DenyOnce)
            throw new ArgumentException("A one-time answer is never stored.", nameof(grant));
        if (IsForSession(grant.Scope))
        {
            if (grant.SessionId == Guid.Empty || grant.ExpiresAt is null)
                throw new ArgumentException("A session grant requires a session and expiration.", nameof(grant));

            foreach (var entry in _sessionGrants)
                if (entry.Value.IsExpired())
                    _sessionGrants.TryRemove(entry.Key, out _);

            _sessionGrants[(grant.CapabilityId, grant.PermissionScope, grant.SessionId)] = grant;
        }
        else
        {
            if (grant.Scope == PermissionGrantScope.Deny)
                RemoveSessionGrants(grant.CapabilityId, grant.PermissionScope);
            WritePersistentGrant(grant);
        }

        _eventBus.Publish(new PermissionGrantChanged
        {
            CorrelationId   = Contracts.Common.CorrelationId.Empty,
            CapabilityId    = grant.CapabilityId.Value,
            PermissionScope = grant.PermissionScope,
            PriorDecision   = priorGrant?.Scope.ToString() ?? "none",
            NewDecision     = grant.Scope.ToString()
        });
    }

    private void WritePersistentGrant(PermissionGrant grant)
    {
        _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO permission_grants
                    (capability_id, permission_scope, grant_scope, granted_at, expires_at, prompt_id)
                VALUES (@cap, @scope, @gs, @at, @exp, @pid)
                ON CONFLICT(capability_id, permission_scope) DO UPDATE SET
                    grant_scope = excluded.grant_scope,
                    granted_at  = excluded.granted_at,
                    expires_at  = excluded.expires_at,
                    prompt_id   = excluded.prompt_id
                """;
            cmd.Parameters.AddWithValue("@cap",  grant.CapabilityId.Value);
            cmd.Parameters.AddWithValue("@scope", grant.PermissionScope);
            cmd.Parameters.AddWithValue("@gs",   grant.Scope.ToString());
            cmd.Parameters.AddWithValue("@at",   grant.GrantedAt.ToString("O"));
            cmd.Parameters.AddWithValue("@exp",  grant.ExpiresAt.HasValue ? grant.ExpiresAt.Value.ToString("O") : DBNull.Value);
            cmd.Parameters.AddWithValue("@pid",  grant.GrantedViaPromptId);
            await cmd.ExecuteNonQueryAsync();
        }).GetAwaiter().GetResult();

    }

    private void RemoveSessionGrants(CapabilityId capabilityId, string permissionScope)
    {
        foreach (var key in _sessionGrants.Keys)
            if (key.Capability == capabilityId && key.Scope == permissionScope)
                _sessionGrants.TryRemove(key, out _);
    }

    public void RevokeGrant(CapabilityId capabilityId, string permissionScope)
    {
        var prior = GetCurrentGrant(capabilityId, permissionScope);
        RemoveSessionGrants(capabilityId, permissionScope);

        _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM permission_grants WHERE capability_id=@cap AND permission_scope=@scope";
            cmd.Parameters.AddWithValue("@cap",   capabilityId.Value);
            cmd.Parameters.AddWithValue("@scope", permissionScope);
            await cmd.ExecuteNonQueryAsync();
        }).GetAwaiter().GetResult();

        if (prior is not null)
        {
            _eventBus.Publish(new PermissionGrantChanged
            {
                CorrelationId  = Contracts.Common.CorrelationId.Empty,
                CapabilityId   = capabilityId.Value,
                PermissionScope= permissionScope,
                PriorDecision  = prior.Scope.ToString(),
                NewDecision    = "revoked"
            });
        }
    }

    public IReadOnlyList<PermissionGrant> GetAllGrants()
    {
        var result = new List<PermissionGrant>();
        try
        {
            _db.ExecuteWriteAsync(async conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT capability_id, permission_scope, grant_scope, granted_at, expires_at, prompt_id FROM permission_grants";
                using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var g = MapGrant(reader);
                    if (!g.IsExpired() && !IsForSession(g.Scope)) result.Add(g);
                }
            }).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to read all permission grants");
        }
        return result;
    }

    private static bool IsForSession(PermissionGrantScope scope) =>
        scope is PermissionGrantScope.AllowForSession or PermissionGrantScope.DenyForSession;

    private static PermissionGrant MapGrant(SqliteDataReader r) => new()
    {
        CapabilityId     = new CapabilityId(r.GetString(0)),
        PermissionScope  = r.GetString(1),
        Scope            = Enum.Parse<PermissionGrantScope>(r.GetString(2)),
        GrantedAt        = DateTimeOffset.Parse(r.GetString(3)),
        ExpiresAt        = r.IsDBNull(4) ? null : DateTimeOffset.Parse(r.GetString(4)),
        GrantedViaPromptId = r.GetString(5)
    };
}
