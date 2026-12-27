namespace JARVIS.Contracts.Capabilities;

/// <summary>
/// Canonical drive-label helpers shared by request understanding, capability handlers and
/// local result filtering. A drive label is one ASCII letter followed by a colon ("D:");
/// accepted input forms include "d", "D:", "D:\" and "D drive".
/// </summary>
public static class DriveLabel
{
    /// <summary>Normalizes a drive label to "X:"; null when the value is not a drive label.</summary>
    public static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim().Trim('"', '\'', '“', '”', '‘', '’').Trim();
        if (text.EndsWith(" drive", StringComparison.OrdinalIgnoreCase) && text.Length > 6)
            text = text[..^6].Trim();
        else if (text.StartsWith("drive ", StringComparison.OrdinalIgnoreCase) && text.Length > 6)
            text = text[6..].Trim();
        if (text.StartsWith("letter ", StringComparison.OrdinalIgnoreCase) && text.Length > 7)
            text = text[7..].Trim();
        while (text.Length >= 2 && (text[0] == '\\' || text[0] == '/'))
            text = text[1..].TrimStart();
        if (text.Length == 0 || !char.IsAsciiLetter(text[0])) return null;
        if (text.Length == 1) return char.ToUpperInvariant(text[0]) + ":";
        if (text[1] is not (':' or '\\' or '/')) return null;
        var rest = text[2..].Trim('\\', '/');
        return rest.Length == 0 ? char.ToUpperInvariant(text[0]) + ":" : null;
    }

    /// <summary>Normalizes to a single upper-case letter; null when the value is not a drive label.</summary>
    public static char? Letter(string? value) => Normalize(value) is { } label ? label[0] : null;

    /// <summary>True when both values name the same drive label.</summary>
    public static bool Same(string? left, string? right) =>
        Normalize(left) is { } l && Normalize(right) is { } r && string.Equals(l, r, StringComparison.Ordinal);

    /// <summary>Display form used in replies ("D:\").</summary>
    public static string Display(string? value) =>
        Normalize(value) is { } label ? label + "\\" : value ?? "?";
}
