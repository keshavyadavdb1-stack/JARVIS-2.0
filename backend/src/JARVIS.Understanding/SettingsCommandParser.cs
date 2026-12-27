using System.Text.RegularExpressions;

namespace JARVIS.Understanding;

/// <summary>
/// Whole-command parsers for Wi-Fi/Bluetooth and the extra Windows settings (microphone,
/// transparency, screen/sleep timeout, power mode). Each returns null unless the WHOLE input is
/// that command, so other sentences mentioning these words keep their routing.
/// </summary>
internal static class SettingsCommandParser
{
    private const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string Lead = @"^(?:please\s+|(?:can|could)\s+you\s+)?";
    private const string Tail = @"(?:\s+(?:now|please|for\s+me))?$";
    private const string Det = @"(?:(?:the|my)\s+)?";

    private static string Clean(string text) =>
        Regex.Replace(text.Trim().TrimEnd('.', '!', '?'), @"\s+", " ");

    /// <summary>
    /// "on" / "off" / "toggle" for "turn on X", "turn X off", "enable X", "X on", "disconnect X"…
    /// <paramref name="thing"/> is a regex for the setting's name.
    /// </summary>
    private static string? OnOff(string text, string thing, bool allowMuteVerbs = false, bool allowDisconnect = false)
    {
        var verbs = @"(?<s>enable|disable|toggle|activate|deactivate"
                    + (allowMuteVerbs ? "|mute|unmute" : "")
                    + (allowDisconnect ? "|disconnect|reconnect" : "") + ")";
        var m = Regex.Match(Clean(text),
            Lead + "(?:"
            + @"(?:turn|switch)\s+(?<s>on|off)\s+" + Det + thing
            + @"|(?:turn|switch)\s+" + Det + thing + @"\s+(?<s>on|off)"
            + "|" + verbs + @"\s+" + Det + thing
            + "|" + thing + @"\s+(?<s>on|off)"
            + ")" + Tail, Opt);
        if (!m.Success) return null;
        return m.Groups["s"].Value.ToLowerInvariant() switch
        {
            "on" or "enable" or "activate" or "unmute" or "reconnect" => "on",
            "toggle" => "toggle",
            _ => "off"
        };
    }

    private static Dictionary<string, object> WithEnable(Dictionary<string, object> args, string state)
    {
        if (state != "toggle") args["enable"] = state == "on";
        return args;
    }

    /// <summary>"turn off wifi", "turn bluetooth on", "enable wi-fi", "disconnect wifi", "toggle bluetooth".</summary>
    public static Dictionary<string, object>? Radio(string text)
    {
        const string radio = @"(?<r>wi-?fi|wi\s+fi|wireless|bluetooth)(?:\s+(?:radio|adapter|connection))?";
        var state = OnOff(text, radio, allowDisconnect: true);
        if (state is null) return null;
        var name = Regex.Match(Clean(text), @"wi-?fi|wi\s+fi|wireless|bluetooth", Opt).Value.ToLowerInvariant();
        // "disconnect bluetooth" means a device, not the radio: leave it to the AI.
        if (name == "bluetooth" && Regex.IsMatch(text, @"\b(?:dis|re)connect\b", Opt)) return null;
        return WithEnable(new Dictionary<string, object> { ["radio"] = name == "bluetooth" ? "bluetooth" : "wifi" }, state);
    }

    /// <summary>"mute the microphone", "unmute my mic", "turn off the mic", "mic on".</summary>
    public static Dictionary<string, object>? Microphone(string text)
    {
        var state = OnOff(text, @"(?:mic|microphone)", allowMuteVerbs: true);
        return state is null ? null : WithEnable(new Dictionary<string, object> { ["setting"] = "microphone" }, state);
    }

    /// <summary>"turn off transparency", "enable transparency effects".</summary>
    public static Dictionary<string, object>? Transparency(string text)
    {
        var state = OnOff(text, @"transparency(?:\s+effects?)?");
        return state is null ? null : WithEnable(new Dictionary<string, object> { ["setting"] = "transparency" }, state);
    }

    /// <summary>
    /// "set the screen timeout to 10 minutes", "turn off the screen after 5 minutes",
    /// "set sleep timeout to 1 hour", "never turn off the screen", "sleep timeout never".
    /// </summary>
    public static Dictionary<string, object>? Timeout(string text)
    {
        var t = Clean(text);
        const string amount = @"(?<n>\d{1,3}|never)(?:\s*(?<u>minutes?|mins?|m|hours?|hrs?|h))?";
        var m = Regex.Match(t, Lead + @"(?:(?:set|change|make)\s+)?" + Det
                               + @"(?<w>screen|display|monitor|sleep|computer\s+sleep|pc\s+sleep)\s+(?:time\s*out|timeout|off\s+time)\s+(?:to\s+|at\s+)?" + amount + Tail, Opt);
        if (!m.Success)
            m = Regex.Match(t, Lead + @"(?:turn\s+off\s+" + Det + @"(?<w>screen|display|monitor)|(?<w>sleep)|put\s+" + Det
                               + @"(?:computer|pc|laptop)\s+to\s+(?<w>sleep))\s+after\s+" + amount + Tail, Opt);
        if (m.Success)
        {
            var minutes = 0;
            if (!m.Groups["n"].Value.Equals("never", StringComparison.OrdinalIgnoreCase))
            {
                minutes = int.Parse(m.Groups["n"].Value);
                if (m.Groups["u"].Value.StartsWith("h", StringComparison.OrdinalIgnoreCase)) minutes *= 60;
            }
            return new Dictionary<string, object>
            {
                ["setting"] = m.Groups["w"].Value.Contains("sleep", StringComparison.OrdinalIgnoreCase) ? "sleeptimeout" : "screentimeout",
                ["minutes"] = minutes
            };
        }

        var never = Regex.Match(t, Lead + @"never\s+(?:turn\s+off\s+" + Det + @"(?<w>screen|display|monitor)|let\s+" + Det
                                   + @"(?:computer|pc|laptop)\s+(?<w>sleep))" + Tail, Opt);
        return never.Success
            ? new Dictionary<string, object>
            {
                ["setting"] = never.Groups["w"].Value.Equals("sleep", StringComparison.OrdinalIgnoreCase) ? "sleeptimeout" : "screentimeout",
                ["minutes"] = 0
            }
            : null;
    }

    /// <summary>
    /// "set power mode to best performance", "switch to balanced mode", "enable battery saver mode",
    /// "use best power efficiency".
    /// </summary>
    public static Dictionary<string, object>? PowerMode(string text)
    {
        var t = Clean(text);
        const string mode = @"(?<m>best\s+performance|high\s+performance|performance|balanced|best\s+power\s+efficiency|power\s+efficiency|efficiency|power\s+saving|power\s+saver|battery\s+saver|eco)";
        var m = Regex.Match(t, Lead + @"(?:(?:set|change|switch|put)\s+" + Det + @"(?:power\s+mode|power\s+plan|power)\s+(?:to|on)\s+" + mode + @"(?:\s+mode)?"
                               + @"|(?:switch\s+to|use|enable|turn\s+on|activate)\s+" + mode + @"(?:\s+(?:power\s+)?mode)?)" + Tail, Opt);
        if (!m.Success) return null;
        // "switch to performance" alone is too vague (a game? an app?): require "mode" or "power".
        if (!Regex.IsMatch(t, @"\b(?:mode|power|plan|best|saver|saving|efficiency)\b", Opt)) return null;
        return new Dictionary<string, object> { ["setting"] = "powermode", ["mode"] = Regex.Replace(m.Groups["m"].Value.ToLowerInvariant(), @"\s+", " ") };
    }
}
