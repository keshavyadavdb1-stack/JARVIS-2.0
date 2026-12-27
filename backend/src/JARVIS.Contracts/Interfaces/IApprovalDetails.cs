using JARVIS.Contracts.Capabilities;

namespace JARVIS.Contracts.Interfaces;

/// <summary>Adds what an action will really do to its approval prompt.</summary>
public interface IApprovalDetails
{
    /// <summary>Null when there is nothing to add for this capability.</summary>
    string? Describe(CapabilityId capability, object? arguments);
}
