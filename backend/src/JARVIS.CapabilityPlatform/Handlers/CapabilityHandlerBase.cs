using System.Text.Json;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// Convenience base that handles argument deserialization from the untyped object
/// the dispatcher receives.
///
/// Convention: arguments arrive as either:
///   - a strongly-typed TArgs instance (direct invocation from Orchestration Kernel)
///   - a Dictionary&lt;string, object&gt; (from the deterministic command matcher)
///   - a JsonElement (round-tripped through JSON serialization)
///
/// Subclasses call GetArgs&lt;TArgs&gt;(arguments) which handles all three forms.
/// </summary>
public abstract class CapabilityHandlerBase<TArgs> : ICapabilityHandler
    where TArgs : class
{
    protected readonly ILogger Logger;

    protected CapabilityHandlerBase(ILogger logger)
    {
        Logger = logger;
    }

    public Task<CapabilityResult> ExecuteAsync(object arguments, CancellationToken ct)
    {
        TArgs? args;
        try
        {
            args = Coerce(arguments);
        }
        catch (Exception ex)
        {
            return Task.FromResult(
                CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                    $"Argument deserialization failed: {ex.Message}"));
        }

        if (args is null)
            return Task.FromResult(
                CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                    "Arguments could not be resolved to expected type."));

        return ExecuteAsync(args, ct);
    }

    protected abstract Task<CapabilityResult> ExecuteAsync(TArgs args, CancellationToken ct);

    private static TArgs? Coerce(object raw)
    {
        // Case 1: already the right type
        if (raw is TArgs typed) return typed;

        // Case 2: Dictionary<string,object> from deterministic command matcher
        if (raw is IReadOnlyDictionary<string, object> dict ||
            raw is Dictionary<string, object>)
        {
            var json = JsonSerializer.Serialize(raw);
            return JsonSerializer.Deserialize<TArgs>(json,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }

        // Case 3: JsonElement
        if (raw is JsonElement elem)
        {
            return elem.Deserialize<TArgs>(
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }

        // Case 4: try JSON round-trip as last resort
        var fallback = JsonSerializer.Serialize(raw);
        return JsonSerializer.Deserialize<TArgs>(fallback,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
    }
}
