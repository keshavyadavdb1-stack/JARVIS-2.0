using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace JARVIS.Contracts.Capabilities;

/// <summary>One argument that does not satisfy its capability's contract.</summary>
public sealed record ArgumentProblem(string Argument, string Message, bool IsMissing = false);

/// <summary>
/// Checks arguments against the type a capability's handler accepts (its names, types, required
/// members and validation attributes). The handler's own arguments record is the only contract:
/// the planner's plan check and the dispatcher's check before a side effect both use this.
/// </summary>
public static class CapabilityArgumentCheck
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    /// <summary>The arguments a capability accepts, by their JSON name.</summary>
    public static IReadOnlyDictionary<string, PropertyInfo> Fields(Type argumentType) =>
        argumentType.GetProperties()
            .Where(p => p.CanWrite && p.GetCustomAttribute<JsonIgnoreAttribute>() is null)
            .ToDictionary(JsonName, StringComparer.OrdinalIgnoreCase);

    public static string JsonName(PropertyInfo property) =>
        property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? property.Name;

    /// <param name="suppliedLater">Arguments an output binding fills before execution.</param>
    public static IReadOnlyList<ArgumentProblem> Check(Type argumentType, object? arguments,
        IReadOnlySet<string>? suppliedLater = null)
    {
        JsonElement json;
        try
        {
            json = arguments is JsonElement element ? element
                : JsonSerializer.SerializeToElement(arguments, arguments?.GetType() ?? typeof(object));
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
        {
            return [new("arguments", $"Arguments not serializable: {ex.Message}")];
        }
        if (json.ValueKind != JsonValueKind.Object)
            return [new("arguments", "Arguments must be a JSON object.")];

        var problems = new List<ArgumentProblem>();
        var fields = Fields(argumentType);
        var assigned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var argument in json.EnumerateObject())
        {
            if (!assigned.Add(argument.Name) || !fields.TryGetValue(argument.Name, out var field))
            {
                problems.Add(new(argument.Name, $"Unknown or duplicate argument '{argument.Name}'."));
                continue;
            }
            if (CheckValue(field, argument.Name, argument.Value) is { } problem)
                problems.Add(problem);
        }

        foreach (var (name, field) in fields)
            if (IsRequired(field) && !assigned.Contains(name) && suppliedLater?.Contains(name) != true)
                problems.Add(new(name, $"Required argument '{name}' is missing.", IsMissing: true));
        return problems;
    }

    private static ArgumentProblem? CheckValue(PropertyInfo field, string name, JsonElement json)
    {
        object? value;
        try
        {
            // A property with its own converter accepts more shapes than its type: let the whole record decide.
            var converter = field.GetCustomAttribute<JsonConverterAttribute>()?.ConverterType;
            var options = converter is null ? Json
                : new JsonSerializerOptions(Json) { Converters = { (JsonConverter)Activator.CreateInstance(converter)! } };
            value = json.Deserialize(field.PropertyType, options);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or FormatException or InvalidOperationException)
        {
            return new(name, $"Invalid type for literal argument '{name}'.");
        }

        if (value is null)
            return IsRequired(field) ? new(name, $"'{name}' requires a value.", IsMissing: true) : null;

        var type = Nullable.GetUnderlyingType(field.PropertyType) ?? field.PropertyType;
        if (type.IsEnum && !Enum.IsDefined(type, value))
            return new(name, $"'{name}' must be one of: {string.Join(", ", Enum.GetNames(type))}.");
        if (value is double.NaN or double.PositiveInfinity or double.NegativeInfinity)
            return new(name, $"'{name}' must be a finite number.");

        if (value is string text && IsRequired(field) && string.IsNullOrWhiteSpace(text) &&
            field.GetCustomAttribute<RequiredAttribute>()?.AllowEmptyStrings != true)
            return new(name, $"'{name}' requires a value.", IsMissing: true);

        foreach (var rule in field.GetCustomAttributes<ValidationAttribute>())
            if (rule is not RequiredAttribute && !rule.IsValid(value))
                return new(name, rule.FormatErrorMessage(name));
        return null;
    }

    private static bool IsRequired(PropertyInfo field) => field.GetCustomAttribute<RequiredMemberAttribute>() is not null;
}

/// <summary>A text argument that must be one of a fixed set of words (case and surrounding spaces ignored).</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class AllowedTextAttribute(params string[] values) : ValidationAttribute
{
    public IReadOnlyList<string> Values { get; } = values;

    public override bool IsValid(object? value) =>
        value is null || value is string text &&
        (string.IsNullOrWhiteSpace(text) || Values.Contains(text.Trim(), StringComparer.OrdinalIgnoreCase));

    public override string FormatErrorMessage(string name) => $"'{name}' must be one of: {string.Join(", ", Values)}.";
}
