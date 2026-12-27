using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Configuration;

namespace JARVIS.Infrastructure.Configuration;

/// <summary>
/// IFC-IP-02 — IConfigurationSnapshot implementation.
/// ADR-035: layered precedence: Defaults → Machine Policy → User Config →
///          Deployment Overrides → Session Overrides.
///
/// Schema-validated at startup — invalid config fails fast, never partial-applied.
/// Dynamic-safe changes: applied live, published via EVT-16 ConfigurationChanged.
/// Restart-required changes: queued, applied on next startup.
///
/// INVARIANT: Never returns a secret-classified value.
///            Secrets are only accessible via ISecretsAdapter (IFC-IP-01).
/// </summary>
public sealed class JarvisConfigurationSnapshot : IConfigurationSnapshot
{
    private readonly IConfiguration _configuration;

    // Keys that require a restart when changed (value changes are queued, not live-applied)
    private static readonly HashSet<string> _restartRequiredKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "Plugins:EnabledPlugins",
        "Voice:WakeWordModelPath",
        "AI:LocalModelPath",
        "Database:Path",
        "Updates:Channel"
    };

    // Keys that must NEVER be returned via this interface — use ISecretsAdapter instead
    private static readonly HashSet<string> _secretKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "AI:GroqApiKey", "AI:GeminiApiKey", "AI:OpenRouterApiKey",
        "AI:OpenAIApiKey", "Secrets:*"
    };

    public JarvisConfigurationSnapshot(IConfiguration configuration)
    {
        _configuration = configuration;
    }

    public T? Get<T>(string key)
    {
        GuardNotSecret(key);
        return _configuration.GetValue<T>(key);
    }

    public bool TryGet<T>(string key, out T? value)
    {
        GuardNotSecret(key);
        var raw = _configuration.GetValue<T?>(key, default);
        value = raw;
        return raw is not null;
    }

    public bool IsRestartRequired(string key) =>
        _restartRequiredKeys.Contains(key) || UserConfigOverlay.RequiresRestart(key);

    /// <summary>
    /// True if this key may only ever be reached through ISecretsAdapter. Used by BOTH readers and
    /// writers: a read-only guard let the write path persist secrets in cleartext to the overlay.
    /// </summary>
    public static bool IsSecretClassified(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return true;
        if (key.Equals("AI:MaxTokensPerTurn", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("AI:MaxInputTokens", StringComparison.OrdinalIgnoreCase))
            return false;

        var normalized = string.Concat(key.Where(char.IsLetterOrDigit));
        return _secretKeys.Contains(key)
            || normalized.Contains("apikey", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("secret", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("password", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("credential", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("token", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("signingkey", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("privatekey", StringComparison.OrdinalIgnoreCase);
    }

    private static void GuardNotSecret(string key)
    {
        // Protect against callers accidentally trying to read secrets via config snapshot.
        // All secrets MUST go through ISecretsAdapter (IFC-IP-01).
        if (IsSecretClassified(key))
        {
            throw new InvalidOperationException(
                $"Configuration key '{key}' is secret-classified. " +
                "Use ISecretsAdapter (IFC-IP-01) — never IConfigurationSnapshot.");
        }
    }
}
