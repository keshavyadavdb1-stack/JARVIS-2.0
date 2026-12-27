using System.Collections.Concurrent;
using JARVIS.Contracts.Capabilities;

namespace JARVIS.CapabilityPlatform;

/// <summary>
/// Default ICapabilityHandlerResolver.
/// Handlers are registered at startup by the composition root (Task 9).
/// Thread-safe for concurrent reads after initial registration.
/// </summary>
public sealed class CapabilityHandlerResolver : ICapabilityHandlerResolver, ICapabilityArgumentSchemaProvider
{
    private readonly ConcurrentDictionary<string, ICapabilityHandler> _handlers = new();
    private readonly ConcurrentDictionary<string, string?> _schemas = new();

    public void Register(CapabilityId id, ICapabilityHandler handler)
    {
        _handlers[id.Value] = handler;
    }

    public ICapabilityHandler Resolve(CapabilityId capabilityId)
    {
        if (_handlers.TryGetValue(capabilityId.Value, out var handler))
            return handler;

        throw new InvalidOperationException(
            $"No handler registered for capability '{capabilityId.Value}'. " +
            "Register it in the composition root before any invocations.");
    }

    /// <summary>
    /// Reflects the TArgs of the handler's <see cref="Handlers.CapabilityHandlerBase{TArgs}"/>
    /// into a compact schema; the names are the JSON names the handler deserializes.
    /// </summary>
    public string? DescribeArguments(CapabilityId capabilityId)
    {
        if (_schemas.TryGetValue(capabilityId.Value, out var cached)) return cached;
        if (!_handlers.TryGetValue(capabilityId.Value, out var handler)) return null; // not cached: may register later
        return _schemas.GetOrAdd(capabilityId.Value, _ => BuildSchema(FindArgumentType(handler.GetType())));
    }

    public Type? GetArgumentType(CapabilityId capabilityId) =>
        _handlers.TryGetValue(capabilityId.Value, out var handler) ? FindArgumentType(handler.GetType()) : null;

    public string? DescribeOutput(Type? outputType) => outputType is null ? null : DescribeType(outputType, depth: 2);

    private static Type? FindArgumentType(Type handlerType)
    {
        for (var t = handlerType; t != null; t = t.BaseType)
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Handlers.CapabilityHandlerBase<>))
                return t.GetGenericArguments()[0];
        return null;
    }

    private static string? BuildSchema(Type? argsType)
    {
        if (argsType == null) return null;

        var nullability = new System.Reflection.NullabilityInfoContext();
        var fields = new List<string>();
        foreach (var p in argsType.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
        {
            if (!p.CanWrite || p.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonIgnoreAttribute), true).Length > 0)
                continue;
            var jsonName = (p.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonPropertyNameAttribute), true)
                                .FirstOrDefault() as System.Text.Json.Serialization.JsonPropertyNameAttribute)?.Name
                           ?? char.ToLowerInvariant(p.Name[0]) + p.Name[1..];
            var required = p.GetCustomAttributes(typeof(System.Runtime.CompilerServices.RequiredMemberAttribute), true).Length > 0;
            var nullable = Nullable.GetUnderlyingType(p.PropertyType) != null
                           || (!p.PropertyType.IsValueType && nullability.Create(p).WriteState == System.Reflection.NullabilityState.Nullable);
            var hint = (p.GetCustomAttributes(typeof(System.ComponentModel.DescriptionAttribute), true)
                            .FirstOrDefault() as System.ComponentModel.DescriptionAttribute)?.Description;
            fields.Add($"{jsonName}{(required ? "*" : "")}: {DescribeType(Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType)}{(nullable && !required ? "?" : "")}"
                       + (string.IsNullOrWhiteSpace(hint) ? "" : $" ({hint})"));
        }
        return fields.Count == 0 ? "{}" : "{" + string.Join(", ", fields) + "}";
    }

    private static string DescribeType(Type t, int depth = 0)
    {
        t = Nullable.GetUnderlyingType(t) ?? t;
        if (t == typeof(string)) return "string";
        if (t == typeof(bool)) return "bool";
        if (t.IsEnum) return string.Join("|", Enum.GetNames(t));
        if (t == typeof(int) || t == typeof(long) || t == typeof(short)) return "int";
        if (t == typeof(double) || t == typeof(float) || t == typeof(decimal)) return "number";
        if (t == typeof(TimeSpan)) return "timespan \"hh:mm:ss\"";
        if (t == typeof(DateTime) || t == typeof(DateTimeOffset)) return "ISO-8601 datetime";
        if (t == typeof(Guid)) return "guid";
        if (t.IsArray) return DescribeType(t.GetElementType()!, depth) + "[]";
        if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Dictionary<,>))
            return $"object mapping {DescribeType(t.GetGenericArguments()[0])} to {DescribeType(t.GetGenericArguments()[1])}";
        if (t.IsGenericType && t.GetInterfaces().Prepend(t).FirstOrDefault(i =>
                i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>)) is { } list)
            return DescribeType(list.GetGenericArguments()[0], depth) + "[]";
        if (depth > 0 && t.GetProperties() is { Length: > 0 } fields)
            return "{" + string.Join(", ", fields.Select(field =>
                $"{field.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonPropertyNameAttribute), true)
                    .OfType<System.Text.Json.Serialization.JsonPropertyNameAttribute>().FirstOrDefault()?.Name ?? field.Name}: " +
                DescribeType(field.PropertyType, depth - 1))) + "}";
        return "object";
    }
}
