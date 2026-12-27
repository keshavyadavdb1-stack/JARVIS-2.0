using JARVIS.Contracts.Capabilities;

namespace JARVIS.Contracts.Interfaces;

/// <summary>
/// The dispatcher's argument check, offered separately so a step can be refused before the user is
/// asked to approve it. Grants nothing: the dispatcher repeats the check itself, after the token check.
/// </summary>
public interface ICapabilityArgumentValidation
{
    /// <summary>The failure to report, or null when the arguments satisfy the capability's contract.</summary>
    CapabilityResult? ValidateArguments(CapabilityId capabilityId, object arguments);
}
