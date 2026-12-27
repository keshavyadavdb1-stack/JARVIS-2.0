using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.MemoryAndKnowledge.Security;

/// <summary>
/// Phase 8.5: Pattern-based PII detection implementation.
/// Uses regex patterns and heuristics to identify sensitive personal information.
/// 
/// Design:
/// - Pattern-based detection (email, phone, SSN, credit card, etc.)
/// - Configurable confidence thresholds
/// - Privacy tier recommendations based on detected PII types
/// - Multiple redaction modes
/// - Extensible pattern registry
/// 
/// Limitations:
/// - Cannot detect contextual PII (e.g., "my name is John")
/// - Pattern-based approach has false positives/negatives
/// - Does not use ML models for entity recognition
/// </summary>
public sealed class MemoryPIIDetectorService : IMemoryPIIDetector
{
    private readonly ILogger<MemoryPIIDetectorService> _logger;
    private readonly Dictionary<PIIType, Regex> _patterns;

    public MemoryPIIDetectorService(ILogger<MemoryPIIDetectorService> logger)
    {
        _logger = logger;
        _patterns = InitializePatterns();
    }

    public async Task<PIIDetectionResult> DetectAsync(
        string content,
        PrivacyTier currentTier,
        CancellationToken ct = default)
    {
        var matches = await FindPIIAsync(content, ct);
        
        var detectedTypes = matches.Select(m => m.Type).Distinct().ToList();
        var containsPII = matches.Any();

        // Determine recommended tier based on PII types
        var recommendedTier = DetermineRecommendedTier(detectedTypes);
        var shouldUpgrade = recommendedTier > currentTier;

        // Calculate overall confidence (average of all matches)
        var confidence = matches.Any() 
            ? matches.Average(m => m.Confidence) 
            : 0.0;

        var explanation = BuildExplanation(detectedTypes, currentTier, recommendedTier);

        return new PIIDetectionResult
        {
            ContainsPII = containsPII,
            RecommendedTier = recommendedTier,
            OriginalTier = currentTier,
            ShouldUpgradeTier = shouldUpgrade,
            DetectedTypes = detectedTypes,
            Matches = matches,
            Confidence = confidence,
            Explanation = explanation
        };
    }

    public Task<IReadOnlyList<PIIMatch>> FindPIIAsync(
        string content,
        CancellationToken ct = default)
    {
        var matches = new List<PIIMatch>();
        var matchedRanges = new List<(int start, int end)>();

        // Check patterns in priority order (specific before generic)
        var orderedPatterns = new[]
        {
            (PIIType.MedicalRecordNumber, _patterns[PIIType.MedicalRecordNumber]),
            (PIIType.SSN, _patterns[PIIType.SSN]),
            (PIIType.CreditCardNumber, _patterns[PIIType.CreditCardNumber]),
            (PIIType.EmailAddress, _patterns[PIIType.EmailAddress]),
            (PIIType.PhoneNumber, _patterns[PIIType.PhoneNumber]),
            (PIIType.IPAddress, _patterns[PIIType.IPAddress]),
            (PIIType.GeoLocation, _patterns[PIIType.GeoLocation]),
            (PIIType.StreetAddress, _patterns[PIIType.StreetAddress]),
            (PIIType.DateOfBirth, _patterns[PIIType.DateOfBirth]),
            (PIIType.BankAccountNumber, _patterns[PIIType.BankAccountNumber]) // Generic, checked last
        };

        foreach (var (type, pattern) in orderedPatterns)
        {
            var regexMatches = pattern.Matches(content);
            foreach (Match match in regexMatches)
            {
                if (match.Success)
                {
                    var matchStart = match.Index;
                    var matchEnd = match.Index + match.Length;

                    // Skip if this range overlaps with a higher-priority match
                    if (matchedRanges.Any(r => matchStart < r.end && matchEnd > r.start))
                    {
                        continue;
                    }

                    matches.Add(new PIIMatch
                    {
                        Type = type,
                        MatchedText = TruncateForPrivacy(match.Value, type),
                        StartIndex = match.Index,
                        Length = match.Length,
                        Confidence = CalculateConfidence(type, match.Value),
                        DetectionPattern = pattern.ToString()
                    });

                    matchedRanges.Add((matchStart, matchEnd));
                }
            }
        }

        return Task.FromResult<IReadOnlyList<PIIMatch>>(matches);
    }

    public async Task<string> RedactPIIAsync(
        string content,
        RedactionMode mode = RedactionMode.Placeholder,
        CancellationToken ct = default)
    {
        var matches = await FindPIIAsync(content, ct);
        
        // Sort matches by start index descending to replace from end to start
        var sortedMatches = matches.OrderByDescending(m => m.StartIndex).ToList();

        var result = new StringBuilder(content);

        foreach (var match in sortedMatches)
        {
            var replacement = GenerateRedaction(match, mode);
            result.Remove(match.StartIndex, match.Length);
            result.Insert(match.StartIndex, replacement);
        }

        return result.ToString();
    }

    public async Task<bool> ContainsPIITypeAsync(
        string content,
        PIIType type,
        CancellationToken ct = default)
    {
        if (!_patterns.TryGetValue(type, out var pattern))
        {
            return false;
        }

        return await Task.FromResult(pattern.IsMatch(content));
    }

    private Dictionary<PIIType, Regex> InitializePatterns()
    {
        return new Dictionary<PIIType, Regex>
        {
            // Email: standard email format
            [PIIType.EmailAddress] = new Regex(
                @"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b",
                RegexOptions.Compiled | RegexOptions.IgnoreCase),

            // Phone: US/International formats
            [PIIType.PhoneNumber] = new Regex(
                @"\b(?:\+?1[-.\s]?)?\(?([0-9]{3})\)?[-.\s]?([0-9]{3})[-.\s]?([0-9]{4})\b",
                RegexOptions.Compiled),

            // SSN: XXX-XX-XXXX or XXXXXXXXX
            [PIIType.SSN] = new Regex(
                @"\b(?!000|666|9\d{2})\d{3}-(?!00)\d{2}-(?!0000)\d{4}\b|\b(?!000|666|9\d{2})\d{3}(?!00)\d{2}(?!0000)\d{4}\b",
                RegexOptions.Compiled),

            // Credit Card: major card patterns (Visa, MC, Amex, Discover)
            [PIIType.CreditCardNumber] = new Regex(
                @"\b(?:4[0-9]{12}(?:[0-9]{3})?|5[1-5][0-9]{14}|3[47][0-9]{13}|6(?:011|5[0-9]{2})[0-9]{12})\b",
                RegexOptions.Compiled),

            // IP Address: IPv4 and simple IPv6
            [PIIType.IPAddress] = new Regex(
                @"\b(?:[0-9]{1,3}\.){3}[0-9]{1,3}\b|(?:[0-9a-fA-F]{1,4}:){7}[0-9a-fA-F]{1,4}",
                RegexOptions.Compiled),

            // Street Address: simplified pattern (number + street name)
            [PIIType.StreetAddress] = new Regex(
                @"\b\d{1,5}\s+[\w\s]{1,30}(?:street|st|avenue|ave|road|rd|highway|hwy|square|sq|trail|trl|drive|dr|court|ct|parkway|pkwy|circle|cir|boulevard|blvd)\b",
                RegexOptions.Compiled | RegexOptions.IgnoreCase),

            // Date of Birth: MM/DD/YYYY, MM-DD-YYYY, YYYY-MM-DD patterns
            [PIIType.DateOfBirth] = new Regex(
                @"\b(?:0?[1-9]|1[0-2])[/-](?:0?[1-9]|[12][0-9]|3[01])[/-](?:19|20)\d{2}\b|\b(?:19|20)\d{2}[/-](?:0?[1-9]|1[0-2])[/-](?:0?[1-9]|[12][0-9]|3[01])\b",
                RegexOptions.Compiled),

            // Medical Record Number: MRN followed by digits (check before bank account)
            [PIIType.MedicalRecordNumber] = new Regex(
                @"\bMRN[:\s]?\d{6,10}\b",
                RegexOptions.Compiled | RegexOptions.IgnoreCase),

            // Bank Account: 8-17 digit sequences (simplified - checked after MRN)
            [PIIType.BankAccountNumber] = new Regex(
                @"\b\d{8,17}\b",
                RegexOptions.Compiled),

            // Geo coordinates: latitude/longitude pairs
            [PIIType.GeoLocation] = new Regex(
                @"[-+]?([1-8]?\d(\.\d+)?|90(\.0+)?),\s*[-+]?(180(\.0+)?|((1[0-7]\d)|([1-9]?\d))(\.\d+)?)",
                RegexOptions.Compiled)
        };
    }

    private PrivacyTier DetermineRecommendedTier(List<PIIType> detectedTypes)
    {
        if (!detectedTypes.Any())
        {
            return PrivacyTier.Internal;
        }

        // Privacy-critical PII types
        var criticalTypes = new[]
        {
            PIIType.SSN,
            PIIType.CreditCardNumber,
            PIIType.PassportNumber,
            PIIType.DriversLicense,
            PIIType.BiometricData,
            PIIType.HealthInformation,
            PIIType.MedicalRecordNumber
        };

        if (detectedTypes.Any(t => criticalTypes.Contains(t)))
        {
            return PrivacyTier.PrivacyCritical;
        }

        // Cloud-excluded PII types
        var cloudExcludedTypes = new[]
        {
            PIIType.BankAccountNumber,
            PIIType.FinancialAccount,
            PIIType.GovernmentID,
            PIIType.GeoLocation
        };

        if (detectedTypes.Any(t => cloudExcludedTypes.Contains(t)))
        {
            return PrivacyTier.CloudExcluded;
        }

        // Sensitive PII (everything else)
        return PrivacyTier.Sensitive;
    }

    private double CalculateConfidence(PIIType type, string matchedValue)
    {
        // Base confidence on pattern type
        return type switch
        {
            PIIType.EmailAddress => 0.95,        // Email patterns are highly reliable
            PIIType.PhoneNumber => 0.85,         // Phone can have false positives
            PIIType.SSN => 0.95,                 // SSN pattern is specific
            PIIType.CreditCardNumber => 0.90,    // Luhn check would improve this
            PIIType.IPAddress => 0.98,           // IP format is unambiguous
            PIIType.StreetAddress => 0.70,       // Address detection is heuristic
            PIIType.DateOfBirth => 0.75,         // Could be any date
            PIIType.BankAccountNumber => 0.60,   // Many digit sequences aren't accounts
            PIIType.MedicalRecordNumber => 0.85, // MRN prefix is distinctive
            PIIType.GeoLocation => 0.90,         // Coordinate format is specific
            _ => 0.70
        };
    }

    private string TruncateForPrivacy(string value, PIIType type)
    {
        // Don't expose full PII values in detection results
        if (value.Length <= 8)
        {
            return new string('*', value.Length);
        }

        return $"{value[..3]}...{value[^3..]}";
    }

    private string GenerateRedaction(PIIMatch match, RedactionMode mode)
    {
        return mode switch
        {
            RedactionMode.Placeholder => $"[REDACTED_{match.Type.ToString().ToUpper()}]",
            RedactionMode.Asterisks => new string('*', match.Length),
            RedactionMode.Remove => string.Empty,
            RedactionMode.Hash => HashValue(match.MatchedText),
            RedactionMode.Partial => PartialRedact(match.MatchedText),
            _ => $"[REDACTED]"
        };
    }

    private string HashValue(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes)[..16]; // First 16 hex chars
    }

    private string PartialRedact(string value)
    {
        if (value.Length <= 4)
        {
            return new string('*', value.Length);
        }

        var visibleChars = Math.Min(2, value.Length / 4);
        var prefix = value[..visibleChars];
        var suffix = value[^visibleChars..];
        var middle = new string('*', value.Length - (2 * visibleChars));

        return $"{prefix}{middle}{suffix}";
    }

    private string BuildExplanation(
        List<PIIType> detectedTypes,
        PrivacyTier originalTier,
        PrivacyTier recommendedTier)
    {
        if (!detectedTypes.Any())
        {
            return "No PII detected in content.";
        }

        var typeList = string.Join(", ", detectedTypes.Select(t => t.ToString()));
        
        if (recommendedTier > originalTier)
        {
            return $"Detected PII: {typeList}. Recommend upgrading from {originalTier} to {recommendedTier}.";
        }

        return $"Detected PII: {typeList}. Current tier {originalTier} is appropriate.";
    }
}
