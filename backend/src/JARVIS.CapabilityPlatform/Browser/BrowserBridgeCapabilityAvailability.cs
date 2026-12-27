using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.CapabilityPlatform.Browser;

/// <summary>
/// Marks browser-integration capabilities unavailable while the Browser Bridge is disabled by configuration.
/// </summary>
public sealed class BrowserBridgeCapabilityAvailability(bool enabled) : ICapabilityAvailability
{
    public const string DisabledReason =
        "Advanced browser integration is disabled (BrowserBridge:Enabled is false). " +
        "Enable it in appsettings.json or %APPDATA%\\JARVIS\\userconfig.json and restart JARVIS.";

    private static readonly HashSet<string> BridgeDependent = new(StringComparer.Ordinal)
    {
        CapabilityId.ExtractPageContent.Value,
        CapabilityId.FillWebForm.Value,
        CapabilityId.SubmitWebForm.Value
    };

    public bool IsAvailable(CapabilityId capabilityId) =>
        enabled || !BridgeDependent.Contains(capabilityId.Value);

    public string? UnavailableReason(CapabilityId capabilityId) =>
        IsAvailable(capabilityId) ? null : DisabledReason;
}
