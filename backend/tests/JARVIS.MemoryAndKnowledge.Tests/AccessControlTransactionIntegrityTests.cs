using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using JARVIS.MemoryAndKnowledge.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JARVIS.MemoryAndKnowledge.Tests;

/// <summary>
/// A9 (Phase 7B-1): GrantAccessAsync replaces a grant with a DELETE + INSERT pair. The two
/// statements form one atomic upsert: a failure between them (or the SQLITE_BUSY retry
/// re-running the delegate) must roll the whole replacement back, leaving the previous
/// grant intact — never a deleted grant with no replacement. All fixtures are disposable
/// temp-file databases; personal JARVIS memory databases are never touched.
/// </summary>
public class AccessControlTransactionIntegrityTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"jarvis-acl-tx-{Guid.NewGuid():N}.db");
    private JarvisDatabase _db = null!;
    private MemoryAccessControlService _accessControl = null!;

    public async Task InitializeAsync()
    {
        _db = new JarvisDatabase(_dbPath, NullLogger<JarvisDatabase>.Instance);
        await _db.InitializeAsync();
        _accessControl = new MemoryAccessControlService(_db, NullLogger<MemoryAccessControlService>.Instance);
    }

    public async Task DisposeAsync()
    {
        _db?.Dispose();
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch { /* best effort */ }
        try { File.Delete(_dbPath + "-wal"); } catch { /* best effort */ }
        try { File.Delete(_dbPath + "-shm"); } catch { /* best effort */ }
        await Task.CompletedTask;
    }

    [Fact]
    public async Task GrantAccess_CreatesGrant_AuthorizationReflectsTier()
    {
        const string capabilityId = "CAP-TX-001";

        Assert.False(await _accessControl.CanReadAsync(PrivacyTier.Sensitive, capabilityId));

        await _accessControl.GrantAccessAsync(capabilityId, PrivacyTier.Sensitive);

        Assert.True(await _accessControl.CanReadAsync(PrivacyTier.Sensitive, capabilityId));
        Assert.False(await _accessControl.CanReadAsync(PrivacyTier.PrivacyCritical, capabilityId));
    }

    [Fact]
    public async Task GrantAccess_ReplacesExistingGrant_LeavesSingleActiveGrant()
    {
        const string capabilityId = "CAP-TX-002";

        await _accessControl.GrantAccessAsync(capabilityId, PrivacyTier.Sensitive);
        await _accessControl.GrantAccessAsync(capabilityId, PrivacyTier.PrivacyCritical);

        Assert.Equal(PrivacyTier.PrivacyCritical, await _accessControl.GetMaxAccessTierAsync(capabilityId));
        var grants = await _accessControl.GetActiveGrantsAsync();
        var grant = Assert.Single(grants, g => g.CapabilityId == capabilityId);
        Assert.Equal(PrivacyTier.PrivacyCritical, grant.MaxTier);
    }

    [Fact]
    public async Task GrantAccess_InsertFailure_RollsBackAndPreservesPreviousGrant()
    {
        const string capabilityId = "CAP-TX-003";
        await _accessControl.GrantAccessAsync(capabilityId, PrivacyTier.Sensitive);

        // Inject an INSERT failure while the DELETE still succeeds.
        await _db.ExecuteWriteAsync(conn =>
        {
            using var trigger = conn.CreateCommand();
            trigger.CommandText = """
                CREATE TRIGGER fail_grant_insert BEFORE INSERT ON memory_access_grants
                BEGIN SELECT RAISE(ABORT, 'injected insert failure'); END;
                """;
            return trigger.ExecuteNonQueryAsync();
        });

        await Assert.ThrowsAsync<SqliteException>(
            () => _accessControl.GrantAccessAsync(capabilityId, PrivacyTier.PrivacyCritical));

        await _db.ExecuteWriteAsync(conn =>
        {
            using var drop = conn.CreateCommand();
            drop.CommandText = "DROP TRIGGER fail_grant_insert";
            return drop.ExecuteNonQueryAsync();
        });

        // The replacement must be atomic: the failed INSERT rolls the DELETE back.
        var grants = await _accessControl.GetActiveGrantsAsync();
        var grant = Assert.Single(grants, g => g.CapabilityId == capabilityId);
        Assert.Equal(PrivacyTier.Sensitive, grant.MaxTier);
        Assert.True(await _accessControl.CanReadAsync(PrivacyTier.Sensitive, capabilityId));
        Assert.False(await _accessControl.CanReadAsync(PrivacyTier.PrivacyCritical, capabilityId));
    }

    [Fact]
    public async Task ConcurrentGrants_SameCapability_LeaveExactlyOneActiveGrant()
    {
        const string capabilityId = "CAP-TX-004";
        var tiers = new[]
        {
            PrivacyTier.Sensitive, PrivacyTier.PrivacyCritical,
            PrivacyTier.Sensitive, PrivacyTier.PrivacyCritical,
            PrivacyTier.Sensitive, PrivacyTier.PrivacyCritical,
            PrivacyTier.Sensitive, PrivacyTier.PrivacyCritical,
        };

        await Task.WhenAll(Enumerable.Range(0, tiers.Length).Select(i =>
            _accessControl.GrantAccessAsync(capabilityId, tiers[i])));

        var grants = await _accessControl.GetActiveGrantsAsync();
        var grant = Assert.Single(grants, g => g.CapabilityId == capabilityId);
        Assert.True(await _accessControl.CanReadAsync(grant.MaxTier, capabilityId));
    }

    [Fact]
    public async Task ConcurrentGrants_DifferentCapabilities_AllPersist()
    {
        var capabilityIds = Enumerable.Range(0, 6).Select(i => $"CAP-TX-50{i}").ToArray();

        await Task.WhenAll(capabilityIds.Select(id =>
            _accessControl.GrantAccessAsync(id, PrivacyTier.Sensitive)));

        var active = await _accessControl.GetActiveGrantsAsync();
        Assert.Equal(capabilityIds, capabilityIds.Where(id => active.Any(g => g.CapabilityId == id)).ToArray());
    }

    [Fact]
    public async Task Grants_PersistAfterDatabaseRestart()
    {
        const string capabilityId = "CAP-TX-006";
        await _accessControl.GrantAccessAsync(capabilityId, PrivacyTier.Sensitive);

        using (var reopened = new JarvisDatabase(_dbPath, NullLogger<JarvisDatabase>.Instance))
        {
            await reopened.InitializeAsync();
            var service = new MemoryAccessControlService(reopened, NullLogger<MemoryAccessControlService>.Instance);

            Assert.Equal(PrivacyTier.Sensitive, await service.GetMaxAccessTierAsync(capabilityId));
            var grants = await service.GetActiveGrantsAsync();
            Assert.Single(grants, g => g.CapabilityId == capabilityId);
        }
    }
}
