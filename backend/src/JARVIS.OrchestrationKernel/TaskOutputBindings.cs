using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using JARVIS.Contracts.Tasks;

namespace JARVIS.OrchestrationKernel;

internal static class TaskOutputBindings
{
    public static string Id(ExecutionStep step) => step.StepId ?? $"step-{step.StepIndex}";

    public static bool TrySelect(IReadOnlyDictionary<string, object> outputs, StepInputBinding binding, out JsonElement value)
        => TrySelect(outputs, binding.SourceStepId, binding.OutputPath, out value);

    private static bool TrySelect(IReadOnlyDictionary<string, object> outputs, string source, string path, out JsonElement value)
    {
        value = default;
        if (!outputs.TryGetValue(source, out var payload))
            return false;

        if (payload is not JsonElement element)
            return false;
        value = element;
        if (path.Length == 0)
            return value.ValueKind != JsonValueKind.Null;

        foreach (var segment in path.Split('.'))
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(segment, out value))
                return false;
        }
        return value.ValueKind != JsonValueKind.Null;
    }

    public static bool TryBind(ExecutionStep step, IReadOnlyDictionary<string, object> outputs,
        out Dictionary<string, object> arguments, out string? error)
    {
        arguments = step.Arguments is IDictionary<string, object> dictionary
            ? new Dictionary<string, object>(dictionary, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, object>(
                JsonSerializer.Deserialize<Dictionary<string, object>>(JsonSerializer.Serialize(step.Arguments)) ?? [],
                StringComparer.OrdinalIgnoreCase);

        foreach (var binding in step.InputBindings.Where(binding => !binding.UseCurrentItem))
        {
            if (!TrySelect(outputs, binding, out var value))
            {
                error = $"Step '{binding.SourceStepId}' did not produce '{binding.OutputPath}' for '{binding.Argument}'.";
                return false;
            }
            if (!TryAssign(binding, value, outputs, arguments, out error))
                return false;
        }
        error = null;
        return true;
    }

    public static object ArgumentValue(JsonElement value) => value.ValueKind == JsonValueKind.String
        ? value.GetString()! : value;

    public static IEnumerable<string> Dependencies(ExecutionStep step) =>
        step.DependsOnOutputsFrom
            .Concat(step.InputBindings.Select(binding => binding.SourceStepId))
            .Concat(step.InputBindings.Select(binding => binding.Transform?.DirectoryFrom?.SourceStepId).OfType<string>())
            .Concat(step.ForEach is { } each ? [each.SourceStepId] : []);

    public static bool TryAssign(StepInputBinding binding, JsonElement value, IReadOnlyDictionary<string, object> outputs,
        Dictionary<string, object> arguments, out string? error)
    {
        error = null;
        if (binding.Transform is null)
        {
            arguments[binding.Argument] = ArgumentValue(value);
            return true;
        }

        var transform = binding.Transform;
        string? transformed = transform.Kind switch
        {
            StepBindingTransformKind.ReadableText => FormatReadableText(value),
            StepBindingTransformKind.ComposeFilePath => ComposeFilePath(value, transform, outputs),
            _ => null
        };
        if (transformed is null)
        {
            error = $"Could not apply {transform.Kind} to '{binding.Argument}'. Check the output type and transformation inputs.";
            return false;
        }

        arguments[binding.Argument] = transformed;
        return true;
    }

    private static string? ComposeFilePath(JsonElement input, StepBindingTransform transform,
        IReadOnlyDictionary<string, object> outputs)
    {
        if (input.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(input.GetString()))
            return null;

        var directory = transform.Directory;
        if (transform.DirectoryFrom is { } selector)
            directory = TrySelect(outputs, selector.SourceStepId, selector.OutputPath, out var result) &&
                result.ValueKind == JsonValueKind.String ? result.GetString() : null;

        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
            return null;

        var sourceName = Path.GetFileName(input.GetString());
        if (string.IsNullOrEmpty(sourceName) || !ValidFileName(sourceName))
            return null;

        var name = (transform.Prefix ?? "") + Path.GetFileNameWithoutExtension(sourceName) +
            (transform.Suffix ?? "") + (transform.Extension ?? Path.GetExtension(sourceName));
        if (!ValidFileName(name))
            return null;

        try
        {
            if (IsDevicePath(directory.Replace('/', '\\')))
                return null;
            var fullDirectory = Path.GetFullPath(directory);
            return IsDevicePath(fullDirectory) ? null : Path.Combine(fullDirectory, name);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool IsDevicePath(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal);

    internal static bool ValidFileNameFragment(string? value) =>
        value is null || value.Length <= 255 && value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    private static bool ValidFileName(string name) =>
        name.Length is > 0 and <= 255 && ValidFileNameFragment(name) &&
        !name.EndsWith('.') && !name.EndsWith(' ') &&
        !Regex.IsMatch(name.Split('.', 2)[0].TrimEnd(), @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string? FormatReadableText(JsonElement value)
    {
        const int characterLimit = 16_384;
        var text = new StringBuilder();
        return Append(value, 0, null) ? text.ToString().TrimEnd('\r', '\n') : null;

        bool Append(JsonElement element, int depth, string? label)
        {
            if (text.Length > characterLimit || depth > 24) return false;
            text.Append(' ', depth * 2).Append(label);
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    if (label is not null) text.AppendLine();
                    var empty = true;
                    foreach (var property in element.EnumerateObject())
                    {
                        empty = false;
                        var name = property.Name.Any(char.IsControl) ? JsonSerializer.Serialize(property.Name) :
                            Regex.Replace(property.Name, @"(?<=[a-z0-9])(?=[A-Z])", " ");
                        if (!Append(property.Value, label is null ? depth : depth + 1, name + ": "))
                            return false;
                    }
                    if (empty)
                        text.Append(' ', (depth + (label is null ? 0 : 1)) * 2).AppendLine("None");
                    break;
                case JsonValueKind.Array:
                    if (label is not null) text.AppendLine();
                    foreach (var item in element.EnumerateArray())
                        if (!Append(item, label is null ? depth : depth + 1, "- ")) return false;
                    if (element.GetArrayLength() == 0)
                        text.Append(' ', (depth + (label is null ? 0 : 1)) * 2).AppendLine("None");
                    break;
                case JsonValueKind.String:
                    var value = element.GetString()!;
                    text.AppendLine(value.Any(char.IsControl) ? element.GetRawText() : value);
                    break;
                case JsonValueKind.Null:
                    text.AppendLine("Unavailable");
                    break;
                default:
                    text.AppendLine(element.GetRawText());
                    break;
            }
            return text.Length <= characterLimit;
        }
    }
}
