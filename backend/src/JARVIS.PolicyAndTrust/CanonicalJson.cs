using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace JARVIS.PolicyAndTrust;

/// <summary>
/// Deterministic JSON serialisation used wherever a hash must match between two separate
/// computations (token argument binding, plan fingerprint binding).
///
/// Canonical form: object keys sorted ordinally at EVERY nesting level, no whitespace,
/// numbers and booleans written invariant, nulls preserved. Two objects that are semantically
/// equal therefore produce byte-identical output regardless of property order or runtime type.
/// </summary>
public static class CanonicalJson
{
    public static string Serialize(object? value, JsonSerializerOptions? options = null)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
        {
            Write(writer, value, options ?? DefaultOptions);
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static readonly JsonSerializerOptions DefaultOptions = new() { WriteIndented = false };

    private static void Write(Utf8JsonWriter writer, object? value, JsonSerializerOptions options)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                return;
            case JsonElement element:
                WriteElement(writer, element);
                return;
            case string s:
                writer.WriteStringValue(s);
                return;
            case bool b:
                writer.WriteBooleanValue(b);
                return;
            case Enum e:
                writer.WriteStringValue(e.ToString());
                return;
            case DateTime dt:
                writer.WriteStringValue(dt.ToString("O", CultureInfo.InvariantCulture));
                return;
            case DateTimeOffset dto:
                writer.WriteStringValue(dto.ToString("O", CultureInfo.InvariantCulture));
                return;
            case Guid g:
                writer.WriteStringValue(g);
                return;
            case IDictionary dictionary:
            {
                var entries = new SortedDictionary<string, object?>(StringComparer.Ordinal);
                foreach (DictionaryEntry entry in dictionary)
                    entries[Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty] = entry.Value;

                writer.WriteStartObject();
                foreach (var (key, item) in entries)
                {
                    writer.WritePropertyName(key);
                    Write(writer, item, options);
                }
                writer.WriteEndObject();
                return;
            }
            case IEnumerable sequence:
                writer.WriteStartArray();
                foreach (var item in sequence)
                    Write(writer, item, options);
                writer.WriteEndArray();
                return;
            default:
                var type = value.GetType();
                if (type.IsPrimitive)
                {
                    switch (value)
                    {
                        case double d: writer.WriteNumberValue(d); return;
                        case float f: writer.WriteNumberValue(f); return;
                        case decimal m: writer.WriteNumberValue(m); return;
                        default: writer.WriteNumberValue(Convert.ToInt64(value, CultureInfo.InvariantCulture)); return;
                    }
                }
                // Complex types: project to a JsonElement (preserves the type's own converter)
                // and canonicalise that, rather than round-tripping property order.
                WriteElement(writer, JsonSerializer.SerializeToElement(value, type, options));
                return;
        }
    }

    private static void WriteElement(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var properties = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                    properties[property.Name] = property.Value;

                writer.WriteStartObject();
                foreach (var (name, child) in properties)
                {
                    writer.WritePropertyName(name);
                    WriteElement(writer, child);
                }
                writer.WriteEndObject();
                return;
            }
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var child in element.EnumerateArray())
                    WriteElement(writer, child);
                writer.WriteEndArray();
                return;
            default:
                element.WriteTo(writer);
                return;
        }
    }
}
