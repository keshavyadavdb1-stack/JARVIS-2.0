using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;

namespace JARVIS.PolicyAndTrust;

/// <summary>
/// Issues and validates AuthorizationTokens.
/// Interface Spec §2.6.1 — Authorization Token Contract.
///
/// Issued exclusively by Policy and Trust. No other module may mint a token
/// that Capability Platform accepts.
///
/// Token structure: capability-bound, argument-hash-bound, short-lived (30s default),
/// single-use via replay ledger, HMAC-SHA256 signed.
///
/// Signing key managed by Infrastructure (ISecretsAdapter). Key rotation supported:
/// brief overlap window (old key validates still-unexpired tokens) given 30s TTL.
/// </summary>
internal interface ITokenIssuer
{
    AuthorizationToken Issue(CapabilityId capabilityId, object arguments,
        string requestingModuleIdentity, CorrelationId correlationId, TimeSpan? customTtl = null);

    /// <summary>Returns null on success, or the name of the failing check.</summary>
    string? Validate(AuthorizationToken token, CapabilityId expectedCapabilityId, object arguments);
}

internal sealed class TokenIssuer : ITokenIssuer
{
    private readonly byte[] _signingKey;
    private readonly TimeSpan _defaultTtl;

    // Single-use replay ledger — pruned by token expiry window
    private readonly Dictionary<Guid, DateTimeOffset> _consumedTokens = new();
    private readonly Lock _ledgerLock = new();

    public TokenIssuer(byte[] signingKey, TimeSpan? defaultTtl = null)
    {
        _signingKey = signingKey;
        _defaultTtl = defaultTtl ?? TimeSpan.FromSeconds(30);
    }

    /// <summary>
    /// Issue a new signed AuthorizationToken for the given request.
    /// Called by PolicyEvaluator only after a successful authorization decision.
    /// </summary>
    public AuthorizationToken Issue(
        CapabilityId capabilityId,
        object arguments,
        string requestingModuleIdentity,
        CorrelationId correlationId,
        TimeSpan? customTtl = null)
    {
        var issuedAt  = DateTimeOffset.UtcNow;
        var expiresAt = issuedAt + (customTtl ?? _defaultTtl);
        var tokenId   = Guid.NewGuid();
        var argHash   = ComputeArgumentHash(arguments);

        var signature = Sign(tokenId, capabilityId.Value, argHash,
            requestingModuleIdentity, issuedAt, expiresAt);

        return new AuthorizationToken
        {
            TokenId                  = tokenId,
            CapabilityId             = capabilityId.Value,
            ArgumentHash             = argHash,
            RequestingModuleIdentity = requestingModuleIdentity,
            IssuedAt                 = issuedAt,
            ExpiresAt                = expiresAt,
            CorrelationId            = correlationId,
            Signature                = signature
        };
    }

    /// <summary>
    /// Validate all five checks from Interface Spec §2.6.1.
    /// Returns the failing check name or null if all pass.
    /// </summary>
    public string? Validate(
        AuthorizationToken token,
        CapabilityId expectedCapabilityId,
        object arguments)
    {
        // Check 1: Signature. A malformed/absent signature is a normal rejection, not an
        // unhandled FormatException on an attacker-controlled string.
        var expectedSig = Sign(
            token.TokenId, token.CapabilityId, token.ArgumentHash,
            token.RequestingModuleIdentity, token.IssuedAt, token.ExpiresAt);
        byte[] suppliedSig, computedSig;
        try
        {
            suppliedSig = Convert.FromBase64String(token.Signature ?? string.Empty);
            computedSig = Convert.FromBase64String(expectedSig);
        }
        catch (FormatException)
        {
            return "SignatureInvalid";
        }
        if (!CryptographicOperations.FixedTimeEquals(suppliedSig, computedSig))
            return "SignatureInvalid";

        // Check 2: Expiry
        if (token.IsExpired()) return "TokenExpired";

        // Check 4: Capability ID matches exactly
        if (token.CapabilityId != expectedCapabilityId.Value) return "CapabilityIdMismatch";

        // Check 5: Argument hash matches
        var actualHash = ComputeArgumentHash(arguments);
        if (!string.Equals(token.ArgumentHash, actualHash, StringComparison.Ordinal))
            return "ArgumentHashMismatch";

        // Check 3: Replay — checked and consumed in ONE critical section. Splitting them let two
        // concurrent invocations both pass the check and both spend the same token.
        return TryConsume(token.TokenId, token.ExpiresAt) ? null : "TokenReplayed";
    }

    /// <summary>
    /// HMAC-SHA256 over the token's bound fields.
    /// Covers: tokenId + capabilityId + argHash + moduleIdentity + issuedAt + expiresAt
    /// </summary>
    private string Sign(
        Guid tokenId, string capabilityId, string argHash,
        string moduleIdentity, DateTimeOffset issuedAt, DateTimeOffset expiresAt)
    {
        // Fields are length-prefixed so no field value containing '|' can shift a boundary.
        var payload = $"{tokenId:D}|{capabilityId?.Length}:{capabilityId}|{argHash?.Length}:{argHash}" +
                      $"|{moduleIdentity?.Length}:{moduleIdentity}|{issuedAt:O}|{expiresAt:O}";
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        var mac = HMACSHA256.HashData(_signingKey, payloadBytes);
        return Convert.ToBase64String(mac);
    }

    /// <summary>
    /// SHA-256 of the canonical JSON of the arguments object.
    /// Canonical: sorted keys, no whitespace.
    /// </summary>
    internal static string ComputeArgumentHash(object arguments)
    {
        // Keys are sorted at every level so issue-time and validate-time produce the same bytes
        // for the same semantic arguments (the comment above was not matched by the code).
        var opts = new JsonSerializerOptions { WriteIndented = false };
        var json = CanonicalJson.Serialize(arguments, opts);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return Convert.ToBase64String(hash);
    }

    /// <summary>Atomically checks for replay and consumes the token.</summary>
    private bool TryConsume(Guid tokenId, DateTimeOffset expiresAt)
    {
        lock (_ledgerLock)
        {
            PruneLedger();
            if (_consumedTokens.ContainsKey(tokenId)) return false;
            _consumedTokens[tokenId] = expiresAt;
            return true;
        }
    }

    private void PruneLedger()
    {
        // Prune on the earliest expiry we have seen, so a long-TTL token is never dropped early.
        var now    = DateTimeOffset.UtcNow;
        var stale  = _consumedTokens.Where(kv => kv.Value < now).Select(kv => kv.Key).ToList();
        foreach (var id in stale) _consumedTokens.Remove(id);
    }
}
