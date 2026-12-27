using System.Runtime.CompilerServices;

// Test assemblies need access to internal types (CapabilityHealthTracker, CapabilityHandlerResolver)
// to construct the dispatcher and simulate quarantine scenarios.
[assembly: InternalsVisibleTo("JARVIS.CapabilityPlatform.Tests")]
[assembly: InternalsVisibleTo("JARVIS.PolicyAndTrust.Tests")]
