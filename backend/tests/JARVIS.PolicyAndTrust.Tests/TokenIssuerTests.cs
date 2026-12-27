using System.Security.Cryptography;
using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.PolicyAndTrust;
using Microsoft.Extensions.DependencyInjection;

namespace JARVIS.PolicyAndTrust.Tests;

/// <summary>
/// Unit tests for TokenIssuer — validates all 5 checks from Interface Spec §2.6.1:
///   1. Signature valid
///   2. Not expired
///   3. Not previously consumed (replay)
///   4. CapabilityId matches exactly
///   5. ArgumentHash matches exactly
/// </summary>
public sealed class TokenIssuerTests
{
    private readonly byte[]       _key    = RandomNumberGenerator.GetBytes(32);
    private readonly CapabilityId _capId  = CapabilityId.SetSystemVolume;
    private readonly object       _args   = new { level = 50 };
    private readonly string       _module = ModuleIdentity.OrchestrationKernel;

    private ITokenIssuer CreateIssuer(TimeSpan? ttl = null)
    {
        // Use InternalsVisibleTo — TokenIssuer is internal to PolicyAndTrust
        // Tests project references PolicyAndTrust which exposes via [assembly: InternalsVisibleTo("JARVIS.Host")]
        // For tests we create via the module factory which is public
        return CreateTokenIssuerDirect(_key, ttl);
    }

    // Helper: creates TokenIssuer using the public static factory on PolicyAndTrustModule
    private static ITokenIssuer CreateTokenIssuerDirect(byte[] key, TimeSpan? ttl = null)
    {
        // Build a minimal DI container to get a real ITokenIssuer
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddLogging();
        services.AddPolicyAndTrust(key, ttl);
        var sp = services.BuildServiceProvider();
        return sp.GetRequiredService<ITokenIssuer>();
    }

    // ── Check 1: Valid token passes all 5 checks ──────────────────────────────

    [Fact]
    public void Issue_Then_Validate_Succeeds()
    {
        var issuer = CreateIssuer();
        var token  = issuer.Issue(_capId, _args, _module, CorrelationId.New());

        var failure = issuer.Validate(token, _capId, _args);

        Assert.Null(failure); // all 5 checks pass
    }

    // ── Check 2: Expired token ────────────────────────────────────────────────

    [Fact]
    public void Validate_ExpiredToken_ReturnsExpiredFailure()
    {
        // Issue with 1ms TTL so it expires immediately
        var issuer = CreateIssuer(TimeSpan.FromMilliseconds(1));
        var token  = issuer.Issue(_capId, _args, _module, CorrelationId.New());

        Thread.Sleep(10); // ensure expiry

        var failure = issuer.Validate(token, _capId, _args);

        Assert.Equal("TokenExpired", failure);
    }

    // ── Check 3: Replay attack ────────────────────────────────────────────────

    [Fact]
    public void Validate_SameTokenTwice_SecondReturnsReplayed()
    {
        var issuer = CreateIssuer();
        var token  = issuer.Issue(_capId, _args, _module, CorrelationId.New());

        var first  = issuer.Validate(token, _capId, _args);   // consumes token
        var second = issuer.Validate(token, _capId, _args);   // replay attempt

        Assert.Null(first);                    // first succeeds
        Assert.Equal("TokenReplayed", second); // second fails
    }

    // ── Check 4: CapabilityId mismatch ───────────────────────────────────────

    [Fact]
    public void Validate_WrongCapabilityId_ReturnsMismatch()
    {
        var issuer = CreateIssuer();
        var token  = issuer.Issue(_capId, _args, _module, CorrelationId.New());

        // Present for a different capability
        var failure = issuer.Validate(token, CapabilityId.SetDisplayBrightness, _args);

        Assert.Equal("CapabilityIdMismatch", failure);
    }

    // ── Check 5: Argument hash mismatch ──────────────────────────────────────

    [Fact]
    public void Validate_DifferentArguments_ReturnsHashMismatch()
    {
        var issuer    = CreateIssuer();
        var token     = issuer.Issue(_capId, _args, _module, CorrelationId.New());
        var otherArgs = new { level = 99 }; // different args

        var failure = issuer.Validate(token, _capId, otherArgs);

        Assert.Equal("ArgumentHashMismatch", failure);
    }

    // ── Check 1: Signature tampering ─────────────────────────────────────────

    [Fact]
    public void Validate_TamperedSignature_ReturnsSignatureInvalid()
    {
        var issuer = CreateIssuer();
        var token  = issuer.Issue(_capId, _args, _module, CorrelationId.New());

        // Tamper with the signature
        var tampered = token with { Signature = Convert.ToBase64String(new byte[32]) };

        var failure = issuer.Validate(tampered, _capId, _args);

        Assert.Equal("SignatureInvalid", failure);
    }

    // ── Different key → signature invalid ────────────────────────────────────

    [Fact]
    public void Validate_TokenFromDifferentKey_ReturnsSignatureInvalid()
    {
        var issuerA = CreateIssuer();
        var issuerB = CreateTokenIssuerDirect(RandomNumberGenerator.GetBytes(32));

        var token = issuerA.Issue(_capId, _args, _module, CorrelationId.New());

        // Validate with issuer B (different key)
        var failure = issuerB.Validate(token, _capId, _args);

        Assert.Equal("SignatureInvalid", failure);
    }
}
