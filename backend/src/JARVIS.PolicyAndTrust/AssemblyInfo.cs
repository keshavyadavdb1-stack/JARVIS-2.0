using System.Runtime.CompilerServices;

// The composition root (JARVIS.Host) is the ONLY external assembly permitted to
// see PolicyAndTrust internals. It needs ITokenIssuer to wire the TokenValidatorBridge.
// ADR-012: composition root is the one place allowed to know about all assemblies.
[assembly: InternalsVisibleTo("JARVIS.Host")]
[assembly: InternalsVisibleTo("JARVIS.PolicyAndTrust.Tests")]
[assembly: InternalsVisibleTo("JARVIS.CapabilityPlatform.Tests")]
