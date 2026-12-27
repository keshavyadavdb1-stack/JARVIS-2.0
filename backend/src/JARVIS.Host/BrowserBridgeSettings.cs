using Microsoft.Extensions.Configuration;

namespace JARVIS.Host;

/// <summary>Reads and validates the Browser Bridge restart-required configuration switch.</summary>
internal static class BrowserBridgeSettings
{
    internal const string EnabledKey = "BrowserBridge:Enabled";

    internal static bool IsEnabled(IConfiguration configuration)
    {
        var raw = configuration[EnabledKey];
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (bool.TryParse(raw.Trim(), out var enabled)) return enabled;
        throw new InvalidOperationException(
            $"Configuration value '{EnabledKey}' must be true or false (got '{raw}').");
    }
}
