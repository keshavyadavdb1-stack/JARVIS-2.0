using System.Text.RegularExpressions;

namespace JARVIS.PluginPlatform;

/// <summary>
/// Validates a parsed PluginManifest against schema requirements.
/// </summary>
public static class PluginManifestValidator
{
    private static readonly Regex SemverPattern = new(@"^\d+\.\d+\.\d+$", RegexOptions.Compiled);

    /// <summary>
    /// Validate a parsed PluginManifest. Returns a ValidationResult with any errors found.
    /// </summary>
    public static ValidationResult Validate(PluginManifest manifest)
    {
        var errors = new List<string>();

        // Required fields non-null/non-empty
        var pluginId = manifest.EffectivePluginId;
        if (string.IsNullOrWhiteSpace(pluginId))
            errors.Add("PluginId is required.");

        if (string.IsNullOrWhiteSpace(manifest.Version))
            errors.Add("Version is required.");
        else if (!SemverPattern.IsMatch(manifest.Version))
            errors.Add("Version must match semver pattern (Major.Minor.Patch).");

        if (string.IsNullOrWhiteSpace(manifest.TrustTier))
            errors.Add("TrustTier is required.");
        else if (!IsValidTrustTier(manifest.TrustTier))
            errors.Add($"TrustTier '{manifest.TrustTier}' is not a known trust tier.");

        if (string.IsNullOrWhiteSpace(manifest.Description))
            errors.Add("Description is required.");

        if (string.IsNullOrWhiteSpace(manifest.Author))
            errors.Add("Author is required.");

        // Permissions must be an array (may be empty, must not be null)
        if (manifest.Permissions is null)
            errors.Add("Permissions array is required (may be empty).");

        // Capabilities must be an array (may be empty, must not be null)
        if (manifest.Capabilities is null)
            errors.Add("Capabilities array is required (may be empty).");

        return new ValidationResult(errors.Count == 0, errors);
    }

    private static bool IsValidTrustTier(string trustTier)
    {
        return trustTier switch
        {
            "BuiltInTrusted" => true,
            "SignedFirstParty" => true,
            "VerifiedPartner" => true,
            "Community" => true,
            "DeveloperMode" => true,
            _ => false
        };
    }
}

/// <summary>
/// Result of manifest validation.
/// </summary>
public sealed record ValidationResult(bool IsValid, IReadOnlyList<string> Errors);
