using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.CapabilityPlatform;
using JARVIS.PolicyAndTrust;

namespace JARVIS.Host;

/// <summary>
/// Bridges the ITokenValidator interface (owned by CapabilityPlatform)
/// to the internal TokenIssuer.Validate method (owned by PolicyAndTrust).
///
/// This adapter lives in the composition root (JARVIS.Host) — the only project
/// that legitimately references both modules at the same time.
/// ADR-012: composition root is the ONE place allowed to know about all assemblies.
///
/// The bridge is registered as ITokenValidator in the DI container so
/// CapabilityDispatcher gets it injected without knowing about PolicyAndTrust.
/// </summary>
internal sealed class TokenValidatorBridge : ITokenValidator
{
    private readonly ITokenIssuer _tokenIssuer;

    public TokenValidatorBridge(ITokenIssuer tokenIssuer)
    {
        _tokenIssuer = tokenIssuer;
    }

    public string? Validate(
        AuthorizationToken token,
        CapabilityId expectedCapabilityId,
        object arguments)
    {
        return _tokenIssuer.Validate(token, expectedCapabilityId, arguments);
    }
}
