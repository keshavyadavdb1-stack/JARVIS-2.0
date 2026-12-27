using JARVIS.Contracts.Common;
using JARVIS.Contracts.Capabilities;

namespace ExamplePlugin;

/// <summary>
/// Example plugin demonstrating JARVIS plugin capabilities.
/// Phase 6.1: Basic discovery and loading validation.
/// Phase 6.2: Capability execution.
/// </summary>
public sealed class HelloWorldPlugin
{
    public string PluginId => "jarvis.example.hello";
    public string Version => "1.0.0";

    /// <summary>
    /// Plugin entry point (called during activation).
    /// </summary>
    public void Initialize()
    {
        Console.WriteLine($"[ExamplePlugin] {PluginId} v{Version} initialized");
    }

    /// <summary>
    /// Simple method to verify plugin loaded correctly.
    /// </summary>
    public string GetGreeting(string name = "World")
    {
        return $"Hello, {name}! (from {PluginId} v{Version})";
    }

    /// <summary>
    /// Handler for "example.hello" capability.
    /// Phase 6.2: Demonstrates capability execution within sandbox.
    /// </summary>
    public async Task<CapabilityResult> HandleExampleHelloAsync(
        Dictionary<string, object>? args,
        CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            // Extract arguments
            var name = args?.ContainsKey("name") == true
                ? args["name"]?.ToString() ?? "World"
                : "World";

            // Simulate some work
            await Task.Delay(10, ct);

            // Build result
            var message = $"Hello, {name}! Welcome to JARVIS plugins!";
            var result = new
            {
                message,
                pluginId = PluginId,
                version = Version,
                timestamp = DateTime.UtcNow
            };

            sw.Stop();
            return CapabilityResult.Success(result, sw.Elapsed);
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            return CapabilityResult.Failure(
                CapabilityFailureCause.Unknown,
                "Operation cancelled",
                sw.Elapsed);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return CapabilityResult.Failure(
                CapabilityFailureCause.Unknown,
                $"Error: {ex.Message}",
                sw.Elapsed);
        }
    }
}
