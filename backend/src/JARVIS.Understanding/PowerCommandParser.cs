using System.Text.RegularExpressions;

namespace JARVIS.Understanding;

/// <summary>
/// Power commands (shutdown / restart / sleep / hibernate / lock) are matched locally only when
/// the WHOLE input is that command, optionally naming the computer: "restart", "restart my pc",
/// "lock the screen", "put the computer to sleep". Previously any input starting with the verb
/// matched, so "restart spotify", "shut down chrome", "set a sleep timer" or "lock the door"
/// asked to restart / shut down / sleep / lock the computer. Anything else returns null and
/// keeps its normal routing (close an app, the AI, ...).
/// </summary>
internal static class PowerCommandParser
{
    private const string Device = @"(?:computer|pc|laptop|system|machine|device|windows)";
    private const string Target = @"(?:\s+(?:the\s+|my\s+|this\s+)?" + Device + ")?";

    private static readonly Dictionary<string, Regex> Patterns = new()
    {
        ["Shutdown"] = Build(@"(?:shut\s*down|power\s*off)" + Target + @"|turn\s+off\s+(?:the\s+|my\s+|this\s+)" + Device),
        ["Restart"] = Build(@"(?:restart|reboot)" + Target),
        ["Sleep"] = Build(@"(?:sleep|suspend)" + Target
                          + @"|(?:go\s+to|enter)\s+sleep(?:\s+mode)?|sleep\s+mode"
                          + @"|(?:put|send)\s+(?:the\s+|my\s+|this\s+)?" + Device + @"\s+(?:to\s+sleep|in(?:to)?\s+sleep(?:\s+mode)?)"),
        ["Hibernate"] = Build(@"hibernate" + Target),
        ["Lock"] = Build(@"lock(?:\s+(?:the\s+|my\s+|this\s+)?(?:screen|workstation|" + Device.Trim('(', ')').Replace("?:", "") + "))?"),
    };

    private static Regex Build(string body) => new(
        @"^(?:please\s+|(?:can|could)\s+you\s+)?(?:" + body + @")(?:\s+(?:now|right\s+now|please))?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static Dictionary<string, object>? Match(string text, string state)
    {
        var clean = Regex.Replace(text.Trim().TrimEnd('.', '!', '?'), @"\s+", " ");
        return Patterns[state].IsMatch(clean)
            ? new Dictionary<string, object> { ["state"] = state }
            : null;
    }
}
