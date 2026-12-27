using JARVIS.Contracts.Interfaces;
using JARVIS.MemoryAndKnowledge.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JARVIS.MemoryAndKnowledge.Tests;

/// <summary>
/// Phase 8.5: Tests for PII (Personally Identifiable Information) detection.
/// Validates pattern-based detection, redaction, and privacy tier recommendations.
/// </summary>
public class Phase8_PIIDetectionTests
{
    private readonly MemoryPIIDetectorService _detector;

    public Phase8_PIIDetectionTests()
    {
        _detector = new MemoryPIIDetectorService(NullLogger<MemoryPIIDetectorService>.Instance);
    }

    [Fact]
    public async Task DetectAsync_NoPublicAPI_ReturnsNoPII()
    {
        // Arrange
        var content = "This is a simple message with no PII";

        // Act
        var result = await _detector.DetectAsync(content, PrivacyTier.Internal);

        // Assert
        Assert.False(result.ContainsPII);
        Assert.Equal(PrivacyTier.Internal, result.RecommendedTier);
        Assert.False(result.ShouldUpgradeTier);
        Assert.Empty(result.DetectedTypes);
        Assert.Empty(result.Matches);
    }

    [Fact]
    public async Task DetectAsync_EmailAddress_DetectsSensitivePII()
    {
        // Arrange
        var content = "Contact me at john.doe@example.com for more info";

        // Act
        var result = await _detector.DetectAsync(content, PrivacyTier.Internal);

        // Assert
        Assert.True(result.ContainsPII);
        Assert.Equal(PrivacyTier.Sensitive, result.RecommendedTier);
        Assert.True(result.ShouldUpgradeTier);
        Assert.Contains(PIIType.EmailAddress, result.DetectedTypes);
        Assert.Single(result.Matches);
        Assert.Equal(PIIType.EmailAddress, result.Matches[0].Type);
    }

    [Fact]
    public async Task DetectAsync_PhoneNumber_DetectsSensitivePII()
    {
        // Arrange
        var content = "Call me at 555-123-4567 tomorrow";

        // Act
        var result = await _detector.DetectAsync(content, PrivacyTier.Internal);

        // Assert
        Assert.True(result.ContainsPII);
        Assert.Equal(PrivacyTier.Sensitive, result.RecommendedTier);
        Assert.Contains(PIIType.PhoneNumber, result.DetectedTypes);
        Assert.Single(result.Matches);
    }

    [Fact]
    public async Task DetectAsync_SSN_RecommendsPrivacyCritical()
    {
        // Arrange
        var content = "My SSN is 123-45-6789";

        // Act
        var result = await _detector.DetectAsync(content, PrivacyTier.Internal);

        // Assert
        Assert.True(result.ContainsPII);
        Assert.Equal(PrivacyTier.PrivacyCritical, result.RecommendedTier);
        Assert.True(result.ShouldUpgradeTier);
        Assert.Contains(PIIType.SSN, result.DetectedTypes);
    }

    [Fact]
    public async Task DetectAsync_CreditCard_RecommendsPrivacyCritical()
    {
        // Arrange
        var content = "Card number: 4532015112830366";

        // Act
        var result = await _detector.DetectAsync(content, PrivacyTier.Internal);

        // Assert
        Assert.True(result.ContainsPII);
        Assert.Equal(PrivacyTier.PrivacyCritical, result.RecommendedTier);
        Assert.Contains(PIIType.CreditCardNumber, result.DetectedTypes);
    }

    [Fact]
    public async Task DetectAsync_IPAddress_DetectsSensitivePII()
    {
        // Arrange
        var content = "Server IP: 192.168.1.100";

        // Act
        var result = await _detector.DetectAsync(content, PrivacyTier.Internal);

        // Assert
        Assert.True(result.ContainsPII);
        Assert.Contains(PIIType.IPAddress, result.DetectedTypes);
    }

    [Fact]
    public async Task DetectAsync_StreetAddress_DetectsSensitivePII()
    {
        // Arrange
        var content = "I live at 123 Main Street";

        // Act
        var result = await _detector.DetectAsync(content, PrivacyTier.Internal);

        // Assert
        Assert.True(result.ContainsPII);
        Assert.Contains(PIIType.StreetAddress, result.DetectedTypes);
    }

    [Fact]
    public async Task DetectAsync_DateOfBirth_DetectsSensitivePII()
    {
        // Arrange
        var content = "Born on 03/15/1990";

        // Act
        var result = await _detector.DetectAsync(content, PrivacyTier.Internal);

        // Assert
        Assert.True(result.ContainsPII);
        Assert.Contains(PIIType.DateOfBirth, result.DetectedTypes);
    }

    [Fact]
    public async Task DetectAsync_GeoLocation_RecommendsCloudExcluded()
    {
        // Arrange
        var content = "Coordinates: 40.7128,-74.0060";

        // Act
        var result = await _detector.DetectAsync(content, PrivacyTier.Internal);

        // Assert
        Assert.True(result.ContainsPII);
        Assert.Equal(PrivacyTier.CloudExcluded, result.RecommendedTier);
        Assert.Contains(PIIType.GeoLocation, result.DetectedTypes);
    }

    [Fact]
    public async Task DetectAsync_MultiplePIITypes_ReturnsHighestTier()
    {
        // Arrange
        var content = "Contact john@example.com at 555-1234. SSN: 123-45-6789";

        // Act
        var result = await _detector.DetectAsync(content, PrivacyTier.Internal);

        // Assert
        Assert.True(result.ContainsPII);
        Assert.Equal(PrivacyTier.PrivacyCritical, result.RecommendedTier); // SSN is critical
        Assert.True(result.DetectedTypes.Count >= 2);
        Assert.Contains(PIIType.EmailAddress, result.DetectedTypes);
        Assert.Contains(PIIType.SSN, result.DetectedTypes);
    }

    [Fact]
    public async Task DetectAsync_AlreadyHighTier_NoUpgrade()
    {
        // Arrange
        var content = "Email: test@example.com";

        // Act
        var result = await _detector.DetectAsync(content, PrivacyTier.PrivacyCritical);

        // Assert
        Assert.True(result.ContainsPII);
        Assert.Equal(PrivacyTier.Sensitive, result.RecommendedTier); // Email is only Sensitive
        Assert.False(result.ShouldUpgradeTier); // Already at PrivacyCritical
    }

    [Fact]
    public async Task FindPIIAsync_MultipleMatches_ReturnsAllMatches()
    {
        // Arrange
        var content = "Email1: alice@example.com and Email2: bob@test.org";

        // Act
        var matches = await _detector.FindPIIAsync(content);

        // Assert
        Assert.Equal(2, matches.Count);
        Assert.All(matches, m => Assert.Equal(PIIType.EmailAddress, m.Type));
        Assert.All(matches, m => Assert.True(m.Confidence > 0.9));
    }

    [Fact]
    public async Task FindPIIAsync_IncludesPositionInfo()
    {
        // Arrange
        var content = "My email is test@example.com here";

        // Act
        var matches = await _detector.FindPIIAsync(content);

        // Assert
        Assert.Single(matches);
        var match = matches[0];
        Assert.True(match.StartIndex >= 0);
        Assert.True(match.Length > 0);
        Assert.Equal("test@example.com", content.Substring(match.StartIndex, match.Length));
    }

    [Fact]
    public async Task RedactPIIAsync_Placeholder_ReplacesWithType()
    {
        // Arrange
        var content = "Contact: john@example.com";

        // Act
        var redacted = await _detector.RedactPIIAsync(content, RedactionMode.Placeholder);

        // Assert
        Assert.DoesNotContain("john@example.com", redacted);
        Assert.Contains("[REDACTED_EMAILADDRESS]", redacted);
    }

    [Fact]
    public async Task RedactPIIAsync_Asterisks_MasksWithStars()
    {
        // Arrange
        var content = "Phone: 555-123-4567";

        // Act
        var redacted = await _detector.RedactPIIAsync(content, RedactionMode.Asterisks);

        // Assert
        Assert.DoesNotContain("555-123-4567", redacted);
        Assert.Contains("***", redacted);
        Assert.Matches(@"Phone: \*+", redacted);
    }

    [Fact]
    public async Task RedactPIIAsync_Remove_DeletesPII()
    {
        // Arrange
        var content = "Email: test@example.com, thanks!";

        // Act
        var redacted = await _detector.RedactPIIAsync(content, RedactionMode.Remove);

        // Assert
        Assert.DoesNotContain("test@example.com", redacted);
        Assert.Equal("Email: , thanks!", redacted);
    }

    [Fact]
    public async Task RedactPIIAsync_Hash_ReplacesWithHash()
    {
        // Arrange
        var content = "SSN: 123-45-6789";

        // Act
        var redacted = await _detector.RedactPIIAsync(content, RedactionMode.Hash);

        // Assert
        Assert.DoesNotContain("123-45-6789", redacted);
        Assert.Matches(@"SSN: [0-9A-F]+", redacted);
    }

    [Fact]
    public async Task RedactPIIAsync_Partial_ShowsFirstAndLast()
    {
        // Arrange
        var content = "Email: john.doe@example.com";

        // Act
        var redacted = await _detector.RedactPIIAsync(content, RedactionMode.Partial);

        // Assert
        Assert.DoesNotContain("john.doe@example.com", redacted);
        Assert.Matches(@"Email: jo\*+om", redacted); // Shows jo...om
    }

    [Fact]
    public async Task RedactPIIAsync_MultiplePII_RedactsAll()
    {
        // Arrange
        var content = "Contact alice@test.com or bob@example.org";

        // Act
        var redacted = await _detector.RedactPIIAsync(content, RedactionMode.Placeholder);

        // Assert
        Assert.DoesNotContain("alice@test.com", redacted);
        Assert.DoesNotContain("bob@example.org", redacted);
        var placeholderCount = System.Text.RegularExpressions.Regex.Matches(redacted, @"\[REDACTED_EMAILADDRESS\]").Count;
        Assert.Equal(2, placeholderCount);
    }

    [Fact]
    public async Task ContainsPIITypeAsync_EmailPresent_ReturnsTrue()
    {
        // Arrange
        var content = "Send to: user@domain.com";

        // Act
        var contains = await _detector.ContainsPIITypeAsync(content, PIIType.EmailAddress);

        // Assert
        Assert.True(contains);
    }

    [Fact]
    public async Task ContainsPIITypeAsync_EmailAbsent_ReturnsFalse()
    {
        // Arrange
        var content = "No email here";

        // Act
        var contains = await _detector.ContainsPIITypeAsync(content, PIIType.EmailAddress);

        // Assert
        Assert.False(contains);
    }

    [Fact]
    public async Task ContainsPIITypeAsync_PhonePresent_ReturnsTrue()
    {
        // Arrange
        var content = "Call 555-867-5309";

        // Act
        var contains = await _detector.ContainsPIITypeAsync(content, PIIType.PhoneNumber);

        // Assert
        Assert.True(contains);
    }

    [Fact]
    public async Task DetectAsync_ConfidenceScores_ReflectAccuracy()
    {
        // Arrange
        var content = "Email: test@example.com and Address: 456 Oak Street";

        // Act
        var result = await _detector.DetectAsync(content, PrivacyTier.Internal);

        // Assert
        Assert.True(result.Confidence > 0.7); // Average confidence should be reasonable
        Assert.All(result.Matches, m => Assert.InRange(m.Confidence, 0.0, 1.0));
    }

    [Fact]
    public async Task DetectAsync_MedicalRecordNumber_DetectsWhenPresent()
    {
        // Arrange
        var content = "Patient MRN:12345678";

        // Act
        var result = await _detector.DetectAsync(content, PrivacyTier.Internal);

        // Assert
        Assert.True(result.ContainsPII);
        Assert.Contains(PIIType.MedicalRecordNumber, result.DetectedTypes);
        Assert.Equal(PrivacyTier.PrivacyCritical, result.RecommendedTier);
    }

    [Fact]
    public async Task DetectAsync_IPv6Address_DetectedCorrectly()
    {
        // Arrange
        var content = "IPv6: 2001:0db8:85a3:0000:0000:8a2e:0370:7334";

        // Act
        var result = await _detector.DetectAsync(content, PrivacyTier.Internal);

        // Assert
        Assert.True(result.ContainsPII);
        Assert.Contains(PIIType.IPAddress, result.DetectedTypes);
    }

    [Fact]
    public async Task FindPIIAsync_TruncatesMatchedText_ForPrivacy()
    {
        // Arrange
        var content = "SSN is 123-45-6789";

        // Act
        var matches = await _detector.FindPIIAsync(content);

        // Assert
        Assert.Single(matches);
        // Matched text should be truncated/masked, not the full value
        Assert.DoesNotContain("123-45-6789", matches[0].MatchedText);
    }

    [Fact]
    public async Task DetectAsync_EmptyContent_ReturnsNoPII()
    {
        // Arrange
        var content = "";

        // Act
        var result = await _detector.DetectAsync(content, PrivacyTier.Internal);

        // Assert
        Assert.False(result.ContainsPII);
        Assert.Empty(result.Matches);
    }
}
