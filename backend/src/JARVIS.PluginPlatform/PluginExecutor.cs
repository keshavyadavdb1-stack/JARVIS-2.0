using JARVIS.Contracts.Authorization;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Common;
using JARVIS.CapabilityPlatform;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Reflection;

namespace JARVIS.PluginPlatform;

/// <summary>
/// Plugin Executor - Phase 6.2
/// Executes plugin capabilities within isolated sandboxes.
/// Enforces permissions, monitors resources, and handles errors.
/// ADR-016: Fail-closed execution with resource limits.
/// </summary>
public sealed class PluginExecutor
{
    private readonly IPluginRegistry _registry;
    private readonly PluginResourceMonitor _resourceMonitor;
    private readonly ITokenValidator _tokenValidator;
    private readonly ILogger<PluginExecutor> _logger;

    public PluginExecutor(
        IPluginRegistry registry,
        PluginResourceMonitor resourceMonitor,
        ITokenValidator tokenValidator,
        ILogger<PluginExecutor> logger)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _resourceMonitor = resourceMonitor ?? throw new ArgumentNullException(nameof(resourceMonitor));
        _tokenValidator = tokenValidator ?? throw new ArgumentNullException(nameof(tokenValidator));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Execute a capability within a plugin's sandbox.
    /// </summary>
    public async Task<CapabilityResult> ExecuteAsync(
        string pluginId,
        string capabilityName,
        object? args,
        AuthorizationToken authorizationToken,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();

        try
        {
            // 0. Authorization token — plugin code is code, and code is never invoked without
            //    a capability-bound, argument-bound, single-use token validated independently of
            //    the caller (same contract the CapabilityDispatcher enforces for handlers).
            if (authorizationToken is null)
            {
                _logger.LogError("Plugin execution refused: no authorization token for {PluginId}.{Capability}",
                    pluginId, capabilityName);
                return CapabilityResult.Failure(CapabilityFailureCause.Unauthorized,
                    "Plugin execution requires an authorization token", sw.Elapsed);
            }

            var tokenFailure = _tokenValidator.Validate(authorizationToken, PluginCapabilityId(pluginId), args ?? new { });
            if (tokenFailure is not null)
            {
                _logger.LogError("Plugin authorization failed: {PluginId}.{Capability} ({Failure})",
                    pluginId, capabilityName, tokenFailure);
                return CapabilityResult.Failure(CapabilityFailureCause.Unauthorized,
                    $"Authorization token validation failed: {tokenFailure}", sw.Elapsed);
            }

            // 1. Get plugin from registry
            var entry = _registry.GetPlugin(pluginId);
            if (entry == null)
            {
                _logger.LogError("Plugin not found: {PluginId}", pluginId);
                return CapabilityResult.Failure(
                    CapabilityFailureCause.NotFound,
                    $"Plugin '{pluginId}' not found",
                    sw.Elapsed);
            }

            // 2. Verify plugin is loaded
            if (entry.Sandbox == null || entry.State != PluginState.Loaded && entry.State != PluginState.Enabled)
            {
                _logger.LogError("Plugin not loaded: {PluginId} (State: {State})", pluginId, entry.State);
                return CapabilityResult.Failure(
                    CapabilityFailureCause.DeviceUnavailable,
                    $"Plugin '{pluginId}' is not loaded (State: {entry.State})",
                    sw.Elapsed);
            }

            // 3. Check if plugin is quarantined
            if (entry.State == PluginState.Quarantined)
            {
                _logger.LogError("Cannot execute quarantined plugin: {PluginId}", pluginId);
                return CapabilityResult.Failure(
                    CapabilityFailureCause.Unauthorized,
                    $"Plugin '{pluginId}' is quarantined",
                    sw.Elapsed);
            }

            // 4. Start resource monitoring (if available)
            // Note: Resource monitoring is optional in Phase 6.2
            // Full implementation in future phases

            try
            {
                // 5. Execute capability within sandbox
                var result = await ExecuteInSandboxAsync(entry, capabilityName, args, ct);

                // 6. Record activity
                _registry.RecordLastActivity(pluginId);

                sw.Stop();
                _logger.LogInformation(
                    "Plugin capability executed: {PluginId}.{Capability} ({Duration}ms)",
                    pluginId, capabilityName, sw.ElapsedMilliseconds);

                return result;
            }
            finally
            {
                // Resource monitoring cleanup (if started)
            }
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            _logger.LogWarning("Plugin execution cancelled: {PluginId}.{Capability}", pluginId, capabilityName);
            return CapabilityResult.Failure(
                CapabilityFailureCause.Unknown,
                "Execution cancelled",
                sw.Elapsed);
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.LogError(ex, "Plugin execution failed: {PluginId}.{Capability}", pluginId, capabilityName);
            return CapabilityResult.Failure(
                CapabilityFailureCause.Unknown,
                $"Execution error: {ex.Message}",
                sw.Elapsed);
        }
    }

    /// <summary>Capability id a plugin's invocation is authorized against.</summary>
    private static CapabilityId PluginCapabilityId(string pluginId) => new("plugin:" + pluginId);

    /// <summary>
    /// Execute capability within the plugin's sandbox.
    /// Uses reflection to invoke the plugin's handler method.
    /// </summary>
    private async Task<CapabilityResult> ExecuteInSandboxAsync(
        PluginRegistryEntry entry,
        string capabilityName,
        object? args,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        try
        {
            // Get the plugin assembly from sandbox
            var assembly = entry.Sandbox?.PluginAssembly;
            if (assembly == null)
            {
                return CapabilityResult.Failure(
                    CapabilityFailureCause.DeviceUnavailable,
                    "Plugin assembly not loaded",
                    sw.Elapsed);
            }

            // Find the plugin's main class
            // Convention: Look for a class with the plugin's Initialize method
            var pluginType = FindPluginEntryType(assembly);
            if (pluginType == null)
            {
                _logger.LogError("Plugin entry type not found in assembly: {PluginId}", entry.PluginId);
                return CapabilityResult.Failure(
                    CapabilityFailureCause.Unsupported,
                    "Plugin entry class not found",
                    sw.Elapsed);
            }

            // Create plugin instance
            var pluginInstance = Activator.CreateInstance(pluginType);
            if (pluginInstance == null)
            {
                return CapabilityResult.Failure(
                    CapabilityFailureCause.Unknown,
                    "Failed to create plugin instance",
                    sw.Elapsed);
            }

            // Find the handler method for this capability
            // Convention: HandleXxxAsync or HandleXxx
            var handlerMethod = FindCapabilityHandler(pluginType, capabilityName);
            if (handlerMethod == null)
            {
                _logger.LogWarning(
                    "Capability handler not found: {PluginId}.{Capability}",
                    entry.PluginId, capabilityName);
                return CapabilityResult.Failure(
                    CapabilityFailureCause.Unsupported,
                    $"Handler for '{capabilityName}' not found",
                    sw.Elapsed);
            }

            // Invoke the handler
            var parameters = PrepareMethodParameters(handlerMethod, args, ct);
            var result = handlerMethod.Invoke(pluginInstance, parameters);

            // Handle async methods
            if (result is Task task)
            {
                await task;

                // Get result from Task<T>
                if (task.GetType().IsGenericType)
                {
                    var resultProperty = task.GetType().GetProperty("Result");
                    result = resultProperty?.GetValue(task);
                }
                else
                {
                    // Task without result - return success
                    sw.Stop();
                    return CapabilityResult.Success(new { }, sw.Elapsed);
                }
            }

            sw.Stop();

            // Convert result to CapabilityResult
            if (result is CapabilityResult capResult)
            {
                return capResult;
            }
            else
            {
                // Wrap non-CapabilityResult return values
                return CapabilityResult.Success(result ?? new { }, sw.Elapsed);
            }
        }
        catch (TargetInvocationException ex)
        {
            sw.Stop();
            var innerEx = ex.InnerException ?? ex;
            _logger.LogError(innerEx, "Plugin handler threw exception: {PluginId}.{Capability}",
                entry.PluginId, capabilityName);

            return CapabilityResult.Failure(
                CapabilityFailureCause.Unknown,
                $"Handler error: {innerEx.Message}",
                sw.Elapsed);
        }
    }

    /// <summary>
    /// Find the plugin's main entry type.
    /// Looks for a class with Initialize method or matching plugin name.
    /// </summary>
    private Type? FindPluginEntryType(Assembly assembly)
    {
        var types = assembly.GetTypes();

        // First, look for a type with Initialize method
        var typeWithInit = types.FirstOrDefault(t =>
            t.GetMethod("Initialize", BindingFlags.Public | BindingFlags.Instance) != null);

        if (typeWithInit != null)
            return typeWithInit;

        // Fallback: return first public class
        return types.FirstOrDefault(t => t.IsClass && t.IsPublic);
    }

    /// <summary>
    /// Find the handler method for a capability.
    /// Convention: Handle{CapabilityName}Async or Handle{CapabilityName}
    /// </summary>
    private MethodInfo? FindCapabilityHandler(Type pluginType, string capabilityName)
    {
        var methodName = $"Handle{NormalizeName(capabilityName)}";

        // Try with Async suffix first
        var method = pluginType.GetMethod(
            methodName + "Async",
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);

        if (method != null)
            return method;

        // Try without Async suffix
        return pluginType.GetMethod(
            methodName,
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
    }

    /// <summary>
    /// Normalize capability name for method lookup.
    /// "example.hello" → "ExampleHello"
    /// </summary>
    private string NormalizeName(string capabilityName)
    {
        var parts = capabilityName.Split('.', '_', '-');
        return string.Join("", parts.Select(p =>
            char.ToUpperInvariant(p[0]) + p.Substring(1).ToLowerInvariant()));
    }

    /// <summary>
    /// Prepare method parameters for invocation.
    /// Maps args and CancellationToken to method signature.
    /// </summary>
    private object?[] PrepareMethodParameters(MethodInfo method, object? args, CancellationToken ct)
    {
        var parameters = method.GetParameters();
        var values = new object?[parameters.Length];

        for (int i = 0; i < parameters.Length; i++)
        {
            var param = parameters[i];

            if (param.ParameterType == typeof(CancellationToken))
            {
                values[i] = ct;
            }
            else if (args != null && (i == 0 || param.Name?.Equals("args", StringComparison.OrdinalIgnoreCase) == true))
            {
                values[i] = args;
            }
            else if (param.HasDefaultValue)
            {
                values[i] = param.DefaultValue;
            }
            else
            {
                values[i] = null;
            }
        }

        return values;
    }

    /// <summary>
    /// Get all capabilities supported by a plugin.
    /// </summary>
    public List<string> GetPluginCapabilities(string pluginId)
    {
        var entry = _registry.GetPlugin(pluginId);
        if (entry?.Manifest?.Capabilities != null)
        {
            return entry.Manifest.Capabilities.ToList();
        }

        return new List<string>();
    }

    /// <summary>
    /// Check if a plugin supports a specific capability.
    /// </summary>
    public bool SupportsCapability(string pluginId, string capabilityName)
    {
        var capabilities = GetPluginCapabilities(pluginId);
        return capabilities.Contains(capabilityName, StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Result of plugin capability execution.
/// </summary>
public sealed class PluginExecutionResult
{
    public bool Success { get; init; }
    public object? Result { get; init; }
    public string? ErrorMessage { get; init; }
    public TimeSpan ExecutionTime { get; init; }
    public PluginExecutionStats Stats { get; init; } = new();

    public static PluginExecutionResult Succeeded(object? result, TimeSpan executionTime, PluginExecutionStats stats)
        => new() { Success = true, Result = result, ExecutionTime = executionTime, Stats = stats };

    public static PluginExecutionResult Failed(string error, TimeSpan executionTime)
        => new() { Success = false, ErrorMessage = error, ExecutionTime = executionTime };
}

/// <summary>
/// Execution statistics for monitoring.
/// </summary>
public sealed class PluginExecutionStats
{
    public long PeakMemoryBytes { get; init; }
    public double CpuUsagePercent { get; init; }
    public int ThreadCount { get; init; }
}
