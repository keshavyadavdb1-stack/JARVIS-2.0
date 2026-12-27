using System.Globalization;

namespace JARVIS.Host;

/// <summary>
/// Replaces what the user said, typed or had on screen by its length before a line reaches the
/// log file. It goes by the placeholder name in the log message: "{Text}", "{Title}" and so on.
/// File paths and app names stay, because without them a log is no use for finding a fault.
/// </summary>
internal static class PrivateLogText
{
    private static readonly HashSet<string> PrivateNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Text", "Input", "Query", "Q", "Title", "Content", "Preview", "Msg", "Transcript", "Response",
        "Command", "Pattern", "Identifier", "Keys", "Url", "Window", "Expected", "Active", "Json"
    };

    public static string Remove(string line, object? state)
    {
        if (state is not IEnumerable<KeyValuePair<string, object?>> values) return line;
        // Longest first: a short value can be part of a longer one.
        foreach (var (name, text) in values
                     .Where(v => PrivateNames.Contains(v.Key))
                     .Select(v => (v.Key, Text: Convert.ToString(v.Value, CultureInfo.InvariantCulture) ?? ""))
                     .Where(v => v.Text.Length > 0)
                     .OrderByDescending(v => v.Text.Length))
            line = line.Replace(text, $"<{name.ToLowerInvariant()}, {text.Length} characters>", StringComparison.Ordinal);
        return line;
    }
}
