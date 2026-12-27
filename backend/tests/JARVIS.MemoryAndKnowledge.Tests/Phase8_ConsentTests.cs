using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using JARVIS.MemoryAndKnowledge.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JARVIS.MemoryAndKnowledge.Tests;

/// <summary>
/// Phase 8.4: Tests for memory consent management functionality.
/// Validates consent grants, withdrawals, versioning, and privacy compliance.
/// </summary>
public class Phase8_ConsentTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"jarvis-consent-{Guid.NewGuid():N}.db");
    private JarvisDatabase _db = null!;
    private MemoryConsentService _consentService = null!;

    public async Task InitializeAsync()
    {
        _db = new JarvisDatabase(_dbPath, NullLogger<JarvisDatabase>.Instance);
        await _db.InitializeAsync();

        _consentService = new MemoryConsentService(
            _db,
            NullLogger<MemoryConsentService>.Instance,
            null); // No audit log for these tests
    }

    public Task DisposeAsync()
    {
        _db?.Dispose();
        
        // Give the DB time to release the file handle
        System.GC.Collect();
        System.GC.WaitForPendingFinalizers();
        
        try
        {
            if (File.Exists(_dbPath))
            {
                File.Delete(_dbPath);
            }
        }
        catch (IOException)
        {
            // Ignore file locking errors during cleanup
        }

        return Task.CompletedTask;
    }

    [Fact]
    public async Task GrantConsent_CreatesNewConsent()
    {
        // Arrange
        var userId = "user-001";
        var purpose = ConsentPurpose.StoreConversationHistory;
        var scope = ConsentScope.Session;

        // Act
        await _consentService.GrantConsentAsync(userId, purpose, scope, null);

        // Assert
        var hasConsent = await _consentService.HasConsentAsync(userId, purpose);
        Assert.True(hasConsent);
    }

    [Fact]
    public async Task GrantConsent_WithExpiration_SetsExpiry()
    {
        // Arrange
        var userId = "user-002";
        var purpose = ConsentPurpose.StorePreferences;
        var scope = ConsentScope.Temporary;
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(30);

        // Act
        await _consentService.GrantConsentAsync(userId, purpose, scope, expiresAt);

        // Assert
        var hasConsent = await _consentService.HasConsentAsync(userId, purpose);
        Assert.True(hasConsent);
    }

    [Fact]
    public async Task HasConsent_ReturnsFalse_WhenNoConsent()
    {
        // Arrange
        var userId = "user-003";
        var purpose = ConsentPurpose.StorePersonalMemory;

        // Act
        var hasConsent = await _consentService.HasConsentAsync(userId, purpose);

        // Assert
        Assert.False(hasConsent);
    }

    [Fact]
    public async Task WithdrawConsent_MarksConsentInactive()
    {
        // Arrange
        var userId = "user-004";
        var purpose = ConsentPurpose.StoreEpisodicMemory;
        var scope = ConsentScope.Ongoing;

        await _consentService.GrantConsentAsync(userId, purpose, scope, null);

        // Act
        await _consentService.WithdrawConsentAsync(userId, purpose, "User requested withdrawal");

        // Assert
        var hasConsent = await _consentService.HasConsentAsync(userId, purpose);
        Assert.False(hasConsent);
    }

    [Fact]
    public async Task WithdrawAllConsents_MarksAllInactive()
    {
        // Arrange
        var userId = "user-006";
        await _consentService.GrantConsentAsync(userId, ConsentPurpose.StoreConversationHistory, ConsentScope.Ongoing, null);
        await _consentService.GrantConsentAsync(userId, ConsentPurpose.StorePreferences, ConsentScope.Ongoing, null);
        await _consentService.GrantConsentAsync(userId, ConsentPurpose.StorePersonalMemory, ConsentScope.Ongoing, null);

        // Act
        await _consentService.WithdrawAllConsentsAsync(userId, "Right to be forgotten");

        // Assert
        var historyGranted = await _consentService.HasConsentAsync(userId, ConsentPurpose.StoreConversationHistory);
        var prefsGranted = await _consentService.HasConsentAsync(userId, ConsentPurpose.StorePreferences);
        var memoryGranted = await _consentService.HasConsentAsync(userId, ConsentPurpose.StorePersonalMemory);

        Assert.False(historyGranted);
        Assert.False(prefsGranted);
        Assert.False(memoryGranted);
    }

    [Fact]
    public async Task GetUserConsents_ReturnsOnlyActiveConsents()
    {
        // Arrange
        var userId = "user-007";
        await _consentService.GrantConsentAsync(userId, ConsentPurpose.StoreConversationHistory, ConsentScope.Ongoing, null);
        await _consentService.GrantConsentAsync(userId, ConsentPurpose.StorePreferences, ConsentScope.Ongoing, null);
        
        await _consentService.WithdrawConsentAsync(userId, ConsentPurpose.StorePreferences, "Test");

        // Act
        var activeConsents = await _consentService.GetUserConsentsAsync(userId);

        // Assert
        Assert.Single(activeConsents);
        Assert.Equal(ConsentPurpose.StoreConversationHistory, activeConsents[0].Purpose);
    }

    [Fact]
    public async Task GetConsentHistory_ReturnsAllVersions()
    {
        // Arrange
        var userId = "user-008";
        var purpose = ConsentPurpose.Analytics;

        // Grant twice (creates 2 versions)
        await _consentService.GrantConsentAsync(userId, purpose, ConsentScope.Session, null);
        await _consentService.GrantConsentAsync(userId, purpose, ConsentScope.Ongoing, null);

        // Act
        var history = await _consentService.GetConsentHistoryAsync(userId);

        // Assert - Both grant records should be present
        var purposeHistory = history.Where(h => h.Purpose == purpose).OrderBy(h => h.Version).ToList();
        Assert.Equal(2, purposeHistory.Count);
        Assert.Equal(1, purposeHistory[0].Version);
        Assert.Equal(2, purposeHistory[1].Version);
    }

    [Fact]
    public async Task VerifyConsent_ReturnsFalse_WhenNoConsent()
    {
        // Arrange
        var userId = "user-009";
        var purpose = ConsentPurpose.CloudProcessing;
        var tier = PrivacyTier.Sensitive;

        // Act
        var verification = await _consentService.VerifyConsentAsync(userId, purpose, tier);

        // Assert
        Assert.False(verification.IsValid);
        Assert.False(verification.ConsentExists);
    }

    [Fact]
    public async Task VerifyConsent_ReturnsTrue_WhenConsentGranted()
    {
        // Arrange
        var userId = "user-010";
        var purpose = ConsentPurpose.StorePersonalMemory;
        var tier = PrivacyTier.Sensitive;

        await _consentService.GrantConsentAsync(userId, purpose, ConsentScope.Ongoing, null);

        // Act
        var verification = await _consentService.VerifyConsentAsync(userId, purpose, tier);

        // Assert
        Assert.True(verification.IsValid);
        Assert.True(verification.ConsentExists);
        Assert.False(verification.IsExpired);
        Assert.False(verification.IsWithdrawn);
    }

    [Fact]
    public async Task HasConsent_ReturnsFalse_WhenExpired()
    {
        // Arrange
        var userId = "user-011";
        var purpose = ConsentPurpose.ShareWithThirdParty;
        var scope = ConsentScope.Temporary;
        var expiresAt = DateTimeOffset.UtcNow.AddMilliseconds(1);

        await _consentService.GrantConsentAsync(userId, purpose, scope, expiresAt);
        
        // Wait for expiration
        await Task.Delay(100);

        // Act
        var hasConsent = await _consentService.HasConsentAsync(userId, purpose);

        // Assert
        Assert.False(hasConsent);
    }

    [Fact]
    public async Task GrantConsent_Ongoing_NoExpiration()
    {
        // Arrange
        var userId = "user-012";
        var purpose = ConsentPurpose.ProcessForImprovements;
        var scope = ConsentScope.Ongoing;

        // Act
        await _consentService.GrantConsentAsync(userId, purpose, scope, null);

        // Assert
        var hasConsent = await _consentService.HasConsentAsync(userId, purpose);
        Assert.True(hasConsent);

        // Verify no expiration by checking after delay
        await Task.Delay(50);
        var stillHasConsent = await _consentService.HasConsentAsync(userId, purpose);
        Assert.True(stillHasConsent);
    }

    [Fact]
    public async Task GrantConsent_OneTime_Active()
    {
        // Arrange
        var userId = "user-013";
        var purpose = ConsentPurpose.Analytics;
        var scope = ConsentScope.OneTime;

        // Act
        await _consentService.GrantConsentAsync(userId, purpose, scope, null);

        // Assert
        var hasConsent = await _consentService.HasConsentAsync(userId, purpose);
        Assert.True(hasConsent);
    }

    [Fact]
    public async Task GetUserConsents_ExcludesExpired()
    {
        // Arrange
        var userId = "user-014";
        
        // Grant one ongoing consent
        await _consentService.GrantConsentAsync(userId, ConsentPurpose.StoreConversationHistory, ConsentScope.Ongoing, null);
        
        // Grant one expired consent
        var expiresAt = DateTimeOffset.UtcNow.AddMilliseconds(1);
        await _consentService.GrantConsentAsync(userId, ConsentPurpose.Analytics, ConsentScope.Temporary, expiresAt);
        
        await Task.Delay(100);

        // Act
        var activeConsents = await _consentService.GetUserConsentsAsync(userId);

        // Assert
        Assert.Single(activeConsents);
        Assert.Equal(ConsentPurpose.StoreConversationHistory, activeConsents[0].Purpose);
    }

    [Fact]
    public async Task WithdrawConsent_DoesNotAffectOtherPurposes()
    {
        // Arrange
        var userId = "user-015";
        await _consentService.GrantConsentAsync(userId, ConsentPurpose.StoreConversationHistory, ConsentScope.Ongoing, null);
        await _consentService.GrantConsentAsync(userId, ConsentPurpose.StorePreferences, ConsentScope.Ongoing, null);

        // Act
        await _consentService.WithdrawConsentAsync(userId, ConsentPurpose.StoreConversationHistory, "Test");

        // Assert
        var historyGranted = await _consentService.HasConsentAsync(userId, ConsentPurpose.StoreConversationHistory);
        var prefsGranted = await _consentService.HasConsentAsync(userId, ConsentPurpose.StorePreferences);

        Assert.False(historyGranted);
        Assert.True(prefsGranted);
    }

    [Fact]
    public async Task GetConsentHistory_ReturnsEmptyForNewUser()
    {
        // Arrange
        var userId = "user-016";

        // Act
        var history = await _consentService.GetConsentHistoryAsync(userId);

        // Assert
        Assert.Empty(history);
    }

    [Fact]
    public async Task VerifyConsent_WorksForAllPrivacyTiers()
    {
        // Arrange
        var userId = "user-017";
        var purpose = ConsentPurpose.StorePersonalMemory;

        await _consentService.GrantConsentAsync(userId, purpose, ConsentScope.Ongoing, null);

        // Act & Assert
        var verificationInternal = await _consentService.VerifyConsentAsync(userId, purpose, PrivacyTier.Internal);
        var verificationSensitive = await _consentService.VerifyConsentAsync(userId, purpose, PrivacyTier.Sensitive);
        var verificationCloud = await _consentService.VerifyConsentAsync(userId, purpose, PrivacyTier.CloudExcluded);
        var verificationCritical = await _consentService.VerifyConsentAsync(userId, purpose, PrivacyTier.PrivacyCritical);

        Assert.True(verificationInternal.IsValid);
        Assert.True(verificationSensitive.IsValid);
        Assert.True(verificationCloud.IsValid);
        Assert.True(verificationCritical.IsValid);
    }

    [Fact]
    public async Task MultipleUsers_ConsentsIsolated()
    {
        // Arrange
        var user1 = "user-018";
        var user2 = "user-019";
        var purpose = ConsentPurpose.StoreConversationHistory;

        await _consentService.GrantConsentAsync(user1, purpose, ConsentScope.Ongoing, null);

        // Act
        var user1Granted = await _consentService.HasConsentAsync(user1, purpose);
        var user2Granted = await _consentService.HasConsentAsync(user2, purpose);

        // Assert
        Assert.True(user1Granted);
        Assert.False(user2Granted);
    }

    [Fact]
    public async Task VerifyConsent_DetectsWithdrawn()
    {
        // Arrange
        var userId = "user-020";
        var purpose = ConsentPurpose.StoreConversationHistory;

        await _consentService.GrantConsentAsync(userId, purpose, ConsentScope.Ongoing, null);
        await _consentService.WithdrawConsentAsync(userId, purpose, "User withdrawal");

        // Act
        var verification = await _consentService.VerifyConsentAsync(userId, purpose, PrivacyTier.Sensitive);

        // Assert
        Assert.False(verification.IsValid);
        Assert.True(verification.ConsentExists);
        Assert.True(verification.IsWithdrawn);
        Assert.False(verification.IsExpired);
    }
}
