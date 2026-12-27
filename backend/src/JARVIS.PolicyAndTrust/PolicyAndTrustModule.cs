using System.Security.Cryptography;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JARVIS.PolicyAndTrust;

/// <summary>
/// Public registration entry point for the Policy and Trust module.
/// ADR-012: composition root registers all concrete implementations.
/// No other module may instantiate PolicyEvaluator or TokenIssuer directly —
/// they are internal to this assembly.
///
/// Usage in composition root:
///   services.AddPolicyAndTrust(signingKey);
/// </summary>
public static class PolicyAndTrustModule
{
    /// <summary>
    /// Register all Policy and Trust services.
    /// signingKey: HMAC-SHA256 key managed by ISecretsAdapter (fetched at startup before DI is built).
    /// </summary>
    public static IServiceCollection AddPolicyAndTrust(
        this IServiceCollection services,
        byte[] signingKey,
        TimeSpan? tokenTtl = null)
    {
        // TokenIssuer — internal, singleton (holds replay ledger)
        services.AddSingleton<ITokenIssuer>(_ => new TokenIssuer(signingKey, tokenTtl));

        // Permission grant store — singleton backed by SQLite
        services.AddSingleton<IPermissionGrantStore>(sp => new SqlitePermissionGrantStore(
            sp.GetRequiredService<JarvisDatabase>(),
            sp.GetRequiredService<IEventBus>(),
            sp.GetRequiredService<ILogger<SqlitePermissionGrantStore>>()));

        // The one IAuthorizeExecution implementation — singleton, fail-closed
        services.AddSingleton<IAuthorizeExecution>(sp => new PolicyEvaluator(
            sp.GetRequiredService<IPermissionGrantStore>(),
            sp.GetRequiredService<ICapabilityRegistry>(),
            sp.GetRequiredService<ITokenIssuer>(),
            sp.GetRequiredService<IJarvisLogger>(),
            sp.GetRequiredService<ILogger<PolicyEvaluator>>()));

        return services;
    }

    /// <summary>
    /// Generate a new cryptographically random signing key.
    /// Used during first-run setup — stored via ISecretsAdapter afterward.
    /// </summary>
    public static byte[] GenerateSigningKey() => RandomNumberGenerator.GetBytes(32);
}
