using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using JARVIS.MemoryAndKnowledge.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JARVIS.MemoryAndKnowledge.Tests;

/// <summary>
/// Phase 8.2: Tests for memory access control functionality.
/// Validates fine-grained authorization, grant management, and access enforcement.
/// </summary>
public class Phase8_AccessControlTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"jarvis-access-{Guid.NewGuid():N}.db");
    private JarvisDatabase _db = null!;
    private MemoryAccessControlService _accessControl = null!;

    public async Task InitializeAsync()
    {
        _db = new JarvisDatabase(_dbPath, NullLogger<JarvisDatabase>.Instance);
        await _db.InitializeAsync();

        _accessControl = new MemoryAccessControlService(
            _db,
            NullLogger<MemoryAccessControlService>.Instance);
    }

    public Task DisposeAsync()
    {
        _db?.Dispose();
        try { File.Delete(_dbPath); } catch { /* ignore */ }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task CanRead_InternalTier_AlwaysAllowed()
    {
        // Arrange
        const string capabilityId = "CAP-TEST-001";

        // Act
        var canRead = await _accessControl.CanReadAsync(PrivacyTier.Internal, capabilityId);

        // Assert
        Assert.True(canRead);
    }

    [Fact]
    public async Task CanRead_SensitiveTier_DeniedWithoutGrant()
    {
        // Arrange
        const string capabilityId = "CAP-TEST-002";

        // Act
        var canRead = await _accessControl.CanReadAsync(PrivacyTier.Sensitive, capabilityId);

        // Assert
        Assert.False(canRead);
    }

    [Fact]
    public async Task CanRead_SensitiveTier_AllowedWithGrant()
    {
        // Arrange
        const string capabilityId = "CAP-TEST-003";
        await _accessControl.GrantAccessAsync(capabilityId, PrivacyTier.Sensitive);

        // Act
        var canRead = await _accessControl.CanReadAsync(PrivacyTier.Sensitive, capabilityId);

        // Assert
        Assert.True(canRead);
    }

    [Fact]
    public async Task CanRead_PrivacyCriticalTier_DeniedWithoutGrant()
    {
        // Arrange
        const string capabilityId = "CAP-TEST-004";

        // Act
        var canRead = await _accessControl.CanReadAsync(PrivacyTier.PrivacyCritical, capabilityId);

        // Assert
        Assert.False(canRead);
    }

    [Fact]
    public async Task CanRead_PrivacyCriticalTier_AllowedWithGrant()
    {
        // Arrange
        const string capabilityId = "CAP-TEST-005";
        await _accessControl.GrantAccessAsync(capabilityId, PrivacyTier.PrivacyCritical);

        // Act
        var canRead = await _accessControl.CanReadAsync(PrivacyTier.PrivacyCritical, capabilityId);

        // Assert
        Assert.True(canRead);
    }

    [Fact]
    public async Task CanWrite_FollowsSamePolicyAsRead()
    {
        // Arrange
        const string capabilityId = "CAP-TEST-006";

        // Act - Without grant
        var canWriteWithoutGrant = await _accessControl.CanWriteAsync(PrivacyTier.Sensitive, capabilityId);

        // Grant access
        await _accessControl.GrantAccessAsync(capabilityId, PrivacyTier.Sensitive);

        // Act - With grant
        var canWriteWithGrant = await _accessControl.CanWriteAsync(PrivacyTier.Sensitive, capabilityId);

        // Assert
        Assert.False(canWriteWithoutGrant);
        Assert.True(canWriteWithGrant);
    }

    [Fact]
    public async Task GetMaxAccessTier_ReturnsInternal_WhenNoGrantExists()
    {
        // Arrange
        const string capabilityId = "CAP-TEST-007";

        // Act
        var maxTier = await _accessControl.GetMaxAccessTierAsync(capabilityId);

        // Assert
        Assert.Equal(PrivacyTier.Internal, maxTier);
    }

    [Fact]
    public async Task GetMaxAccessTier_ReturnsGrantedTier()
    {
        // Arrange
        const string capabilityId = "CAP-TEST-008";
        await _accessControl.GrantAccessAsync(capabilityId, PrivacyTier.CloudExcluded);

        // Act
        var maxTier = await _accessControl.GetMaxAccessTierAsync(capabilityId);

        // Assert
        Assert.Equal(PrivacyTier.CloudExcluded, maxTier);
    }

    [Fact]
    public async Task GrantAccess_SessionScope_StoresCorrectly()
    {
        // Arrange
        const string capabilityId = "CAP-TEST-009";

        // Act
        await _accessControl.GrantAccessAsync(
            capabilityId,
            PrivacyTier.Sensitive,
            grantType: AccessGrantType.Session);

        var grants = await _accessControl.GetActiveGrantsAsync();

        // Assert
        var grant = grants.Single(g => g.CapabilityId == capabilityId);
        Assert.Equal(PrivacyTier.Sensitive, grant.MaxTier);
        Assert.Equal(AccessGrantType.Session, grant.GrantType);
        Assert.Null(grant.ExpiresAt);
    }

    [Fact]
    public async Task GrantAccess_TemporaryWithDuration_SetsExpiry()
    {
        // Arrange
        const string capabilityId = "CAP-TEST-010";
        var duration = TimeSpan.FromMinutes(30);

        // Act
        await _accessControl.GrantAccessAsync(
            capabilityId,
            PrivacyTier.Sensitive,
            duration: duration,
            grantType: AccessGrantType.Temporary);

        var grants = await _accessControl.GetActiveGrantsAsync();

        // Assert
        var grant = grants.Single(g => g.CapabilityId == capabilityId);
        Assert.NotNull(grant.ExpiresAt);
        Assert.True(grant.ExpiresAt > DateTimeOffset.UtcNow);
        Assert.True(grant.ExpiresAt <= DateTimeOffset.UtcNow.Add(duration).AddSeconds(5)); // 5s tolerance
    }

    [Fact]
    public async Task GrantAccess_Persistent_NoExpiry()
    {
        // Arrange
        const string capabilityId = "CAP-TEST-011";

        // Act
        await _accessControl.GrantAccessAsync(
            capabilityId,
            PrivacyTier.PrivacyCritical,
            grantType: AccessGrantType.Persistent);

        var grants = await _accessControl.GetActiveGrantsAsync();

        // Assert
        var grant = grants.Single(g => g.CapabilityId == capabilityId);
        Assert.Equal(AccessGrantType.Persistent, grant.GrantType);
        Assert.Null(grant.ExpiresAt);
    }

    [Fact]
    public async Task GrantAccess_UpdatesExistingGrant()
    {
        // Arrange
        const string capabilityId = "CAP-TEST-012";
        
        // First grant: Sensitive
        await _accessControl.GrantAccessAsync(capabilityId, PrivacyTier.Sensitive);
        
        // Act - Upgrade to PrivacyCritical
        await _accessControl.GrantAccessAsync(capabilityId, PrivacyTier.PrivacyCritical);

        // Assert
        var maxTier = await _accessControl.GetMaxAccessTierAsync(capabilityId);
        Assert.Equal(PrivacyTier.PrivacyCritical, maxTier);

        var grants = await _accessControl.GetActiveGrantsAsync();
        var grantCount = grants.Count(g => g.CapabilityId == capabilityId);
        Assert.Equal(1, grantCount); // Only one grant should exist (upsert)
    }

    [Fact]
    public async Task RevokeAccess_RemovesGrant()
    {
        // Arrange
        const string capabilityId = "CAP-TEST-013";
        await _accessControl.GrantAccessAsync(capabilityId, PrivacyTier.Sensitive);

        // Verify grant exists
        var canReadBefore = await _accessControl.CanReadAsync(PrivacyTier.Sensitive, capabilityId);
        Assert.True(canReadBefore);

        // Act
        await _accessControl.RevokeAccessAsync(capabilityId);

        // Assert
        var canReadAfter = await _accessControl.CanReadAsync(PrivacyTier.Sensitive, capabilityId);
        Assert.False(canReadAfter);

        var maxTier = await _accessControl.GetMaxAccessTierAsync(capabilityId);
        Assert.Equal(PrivacyTier.Internal, maxTier);
    }

    [Fact]
    public async Task GetActiveGrants_ReturnsAllNonExpiredGrants()
    {
        // Arrange
        await _accessControl.GrantAccessAsync("CAP-001", PrivacyTier.Sensitive);
        await _accessControl.GrantAccessAsync("CAP-002", PrivacyTier.CloudExcluded);
        await _accessControl.GrantAccessAsync("CAP-003", PrivacyTier.PrivacyCritical);

        // Act
        var grants = await _accessControl.GetActiveGrantsAsync();

        // Assert
        Assert.True(grants.Count >= 3);
        Assert.Contains(grants, g => g.CapabilityId == "CAP-001" && g.MaxTier == PrivacyTier.Sensitive);
        Assert.Contains(grants, g => g.CapabilityId == "CAP-002" && g.MaxTier == PrivacyTier.CloudExcluded);
        Assert.Contains(grants, g => g.CapabilityId == "CAP-003" && g.MaxTier == PrivacyTier.PrivacyCritical);
    }

    [Fact]
    public async Task ExpiredGrants_AreNotReturnedAsActive()
    {
        // Arrange
        const string capabilityId = "CAP-TEST-014";
        
        // Create an expired grant (duration of -1 second means it expires immediately)
        await _accessControl.GrantAccessAsync(
            capabilityId,
            PrivacyTier.Sensitive,
            duration: TimeSpan.FromSeconds(-1),
            grantType: AccessGrantType.Temporary);

        // Act
        var grants = await _accessControl.GetActiveGrantsAsync();

        // Assert
        Assert.DoesNotContain(grants, g => g.CapabilityId == capabilityId);
    }

    [Fact]
    public async Task ExpiredGrants_DenyAccess()
    {
        // Arrange
        const string capabilityId = "CAP-TEST-015";
        
        // Create an expired grant
        await _accessControl.GrantAccessAsync(
            capabilityId,
            PrivacyTier.Sensitive,
            duration: TimeSpan.FromMilliseconds(-100),
            grantType: AccessGrantType.Temporary);

        // Act
        var canRead = await _accessControl.CanReadAsync(PrivacyTier.Sensitive, capabilityId);

        // Assert
        Assert.False(canRead); // Expired grant should not allow access
    }

    [Fact]
    public async Task GrantAccess_AllowsAccessToLowerTiers()
    {
        // Arrange
        const string capabilityId = "CAP-TEST-016";
        
        // Grant access to PrivacyCritical (highest tier)
        await _accessControl.GrantAccessAsync(capabilityId, PrivacyTier.PrivacyCritical);

        // Act & Assert - Should be able to read all lower tiers
        Assert.True(await _accessControl.CanReadAsync(PrivacyTier.Internal, capabilityId));
        Assert.True(await _accessControl.CanReadAsync(PrivacyTier.Sensitive, capabilityId));
        Assert.True(await _accessControl.CanReadAsync(PrivacyTier.CloudExcluded, capabilityId));
        Assert.True(await _accessControl.CanReadAsync(PrivacyTier.PrivacyCritical, capabilityId));
    }

    [Fact]
    public async Task GrantAccess_DoesNotAllowAccessToHigherTiers()
    {
        // Arrange
        const string capabilityId = "CAP-TEST-017";
        
        // Grant access only to Sensitive tier
        await _accessControl.GrantAccessAsync(capabilityId, PrivacyTier.Sensitive);

        // Act & Assert
        Assert.True(await _accessControl.CanReadAsync(PrivacyTier.Internal, capabilityId));
        Assert.True(await _accessControl.CanReadAsync(PrivacyTier.Sensitive, capabilityId));
        Assert.False(await _accessControl.CanReadAsync(PrivacyTier.CloudExcluded, capabilityId));
        Assert.False(await _accessControl.CanReadAsync(PrivacyTier.PrivacyCritical, capabilityId));
    }
}
