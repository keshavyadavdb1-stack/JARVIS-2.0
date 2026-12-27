namespace JARVIS.Contracts.Common;

/// <summary>
/// Four-tier risk classification used by every capability contract.
/// Capability Contract Specification §8 Risk Matrix.
/// </summary>
public enum RiskTier
{
    /// <summary>No consequential real-world side effect or trivially reversible one.</summary>
    Low = 0,

    /// <summary>Real side effect exists but is reversible or compensable.</summary>
    Medium = 1,

    /// <summary>Not directly reversible, or broad/data-exposing side effect.</summary>
    High = 2,

    /// <summary>
    /// Irreversible, system-wide, or Privacy-Critical.
    /// Always confirmed every single invocation — never session-persistent.
    /// </summary>
    Critical = 3
}
