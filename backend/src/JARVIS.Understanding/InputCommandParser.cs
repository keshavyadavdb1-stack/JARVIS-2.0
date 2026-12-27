using System.Text.RegularExpressions;

namespace JARVIS.Understanding;

/// <summary>
/// Entity extraction for keyboard and mouse commands in <see cref="DeterministicCommandMatcher"/>.
/// Each method accepts only the complete command shape ("press ctrl c", "scroll down 3",
/// "type hello") and returns null otherwise, so the matcher moves on to the next pattern
/// (and, if nothing matches, to the AI) exactly as before.
/// </summary>
internal static class InputCommandParser
{
    private static readonly HashSet<string> Modifiers = ["ctrl", "shift", "alt", "win"];

    private static readonly HashSet<string> NamedKeys =
    [
        "enter", "esc", "space", "backspace", "tab", "delete", "insert", "home", "end",
        "pageup", "pagedown", "left", "up", "right", "down",
        "f1", "f2", "f3", "f4", "f5", "f6", "f7", "f8", "f9", "f10", "f11", "f12"
    ];

    private static readonly Dictionary<string, string> KeyAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["control"] = "ctrl", ["windows"] = "win", ["window"] = "win", ["return"] = "enter",
        ["escape"] = "esc", ["spacebar"] = "space", ["del"] = "delete",
        ["left arrow"] = "left", ["right arrow"] = "right", ["up arrow"] = "up", ["down arrow"] = "down",
        ["page up"] = "pageup", ["page down"] = "pagedown",
    };

    /// <summary>Whole-command shortcut names ("copy", "undo", "new tab") → handler alias.</summary>
    private static readonly Dictionary<string, string> ShortcutNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["copy"] = "copy", ["copy that"] = "copy", ["copy this"] = "copy", ["copy it"] = "copy",
        ["paste"] = "paste", ["paste it"] = "paste", ["paste that"] = "paste", ["paste here"] = "paste",
        ["cut"] = "cut", ["cut that"] = "cut", ["cut it"] = "cut",
        ["undo"] = "undo", ["undo that"] = "undo", ["redo"] = "redo",
        ["select all"] = "select all", ["select everything"] = "select all",
        ["new tab"] = "new tab", ["open a new tab"] = "new tab", ["open new tab"] = "new tab",
        ["close tab"] = "close tab", ["close this tab"] = "close tab", ["close the tab"] = "close tab",
        ["reopen tab"] = "reopen tab", ["reopen closed tab"] = "reopen tab", ["reopen the closed tab"] = "reopen tab",
        ["refresh"] = "refresh", ["reload"] = "refresh", ["refresh the page"] = "refresh", ["reload the page"] = "refresh",
        ["task view"] = "task view", ["show task view"] = "task view",
        ["snap window left"] = "win+left", ["snap this window left"] = "win+left",
        ["snap window to the left"] = "win+left", ["snap this window to the left"] = "win+left",
        ["snap window right"] = "win+right", ["snap this window right"] = "win+right",
        ["snap window to the right"] = "win+right", ["snap this window to the right"] = "win+right",
        ["next tab"] = "ctrl+tab", ["previous tab"] = "ctrl+shift+tab",
        ["save"] = "save", ["save it"] = "save", ["save this"] = "save", ["save that"] = "save",
        ["save the file"] = "save", ["save file"] = "save", ["save the document"] = "save", ["save changes"] = "save",
    };

    private static string Clean(string text) => text.Trim().TrimEnd('.', '!').Trim();

    /// <summary>"next window" cycles through all windows; "previous window" / "switch back" = last used.</summary>
    public static Dictionary<string, object>? WindowCycle(string text)
    {
        var m = Regex.Match(Clean(text),
            @"^(?:please\s+)?(?:(?:go\s+to|switch\s+to|show)\s+(?:the\s+)?)?(?:(?<n>next)\s+(?:window|app)|switch\s+(?:windows|window|apps)"
            + @"|(?<p>previous|last|other)\s+(?:window|app)|switch\s+back|go\s+back\s+to\s+(?:the\s+)?(?:previous|last)\s+(?:window|app))$",
            RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        return new Dictionary<string, object> { ["cycle"] = m.Groups["p"].Success || Clean(text).Contains("back", StringComparison.OrdinalIgnoreCase) ? "previous" : "next" };
    }

    public static Dictionary<string, object>? NamedShortcut(string text)
    {
        var command = Clean(text);
        if (!ShortcutNames.ContainsKey(command) &&
            !command.Contains("tab", StringComparison.OrdinalIgnoreCase) &&
            !command.Contains("page", StringComparison.OrdinalIgnoreCase))
            return null;

        command = Regex.Replace(command, @"^(?:go|switch|move)\s+to\s+(?:the\s+)?(?=(?:next|previous) tab$)", "", RegexOptions.IgnoreCase);
        if (Regex.IsMatch(command, @"^close (?:the )?(?:current|active) tab$|^(?:yeh?|current) tab band karo$", RegexOptions.IgnoreCase))
            command = "close tab";
        if (Regex.IsMatch(command, @"^(?:refresh|reload) (?:this|(?:the )?current) page$|^(?:yeh?|current) page (?:refresh|reload) karo$", RegexOptions.IgnoreCase))
            command = "refresh the page";
        if (!ShortcutNames.TryGetValue(command, out var alias)) return null;

        var arguments = new Dictionary<string, object> { ["shortcut"] = alias };
        if (command.EndsWith(" tab", StringComparison.OrdinalIgnoreCase) || command.EndsWith(" page", StringComparison.OrdinalIgnoreCase))
            arguments["browserForeground"] = true;
        return arguments;
    }

    /// <summary>"press enter", "press ctrl c", "hit alt+tab", "press the escape key".</summary>
    public static Dictionary<string, object>? PressedKeys(string text)
    {
        var m = Regex.Match(Clean(text), @"^(?:press|hit)\s+(?:the\s+)?(?<keys>.+?)(?:\s+keys?)?$", RegexOptions.IgnoreCase);
        if (!m.Success) return null;

        var keys = m.Groups["keys"].Value.ToLowerInvariant();
        foreach (var (alias, canonical) in KeyAliases.Where(a => a.Key.Contains(' ')))
            keys = keys.Replace(alias, canonical);

        var tokens = Regex.Split(keys, @"\s*\+\s*|\s+(?:and\s+|plus\s+)?|\s*-\s*")
            .Where(t => t.Length > 0)
            .Select(t => KeyAliases.TryGetValue(t, out var a) ? a : t)
            .ToList();
        if (tokens.Count == 0) return null;

        var key = tokens[^1];
        var mods = tokens.Take(tokens.Count - 1).ToList();
        bool keyValid = NamedKeys.Contains(key) || Regex.IsMatch(key, "^[a-z0-9]$");
        if (!keyValid || !mods.All(Modifiers.Contains) || mods.Distinct().Count() != mods.Count)
            return null;

        if (mods.Count == 0)
            return new Dictionary<string, object> { ["modifiers"] = Array.Empty<string>(), ["key"] = key };

        return new Dictionary<string, object> { ["shortcut"] = string.Join("+", mods.Append(key)) };
    }

    /// <summary>
    /// "type hello world" → types the text as written. Commands that name a target
    /// ("type hi in notepad") are left to the AI, which can focus the window first.
    /// </summary>
    private static readonly Regex LiteralTextMarker = new(@"^(?:exactly\s*)?:[ \t]*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool HasLiteralTextMarker(string text) => LiteralTextMarker.IsMatch(text);

    public static Dictionary<string, object>? TypedText(string text)
    {
        var m = Regex.Match(text.Trim(), @"^type(?:\s+(?:out\s+)?|(?=:))(?<t>.+)$", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (!m.Success) return null;

        var typed = m.Groups["t"].Value.Trim();
        var marker = LiteralTextMarker.Match(typed);
        if (marker.Success)
        {
            typed = typed[marker.Length..];
            return typed.Length == 0 ? null : new Dictionary<string, object> { ["text"] = typed };
        }
        if (typed.Length >= 2 && ((typed[0] == '‘' && typed[^1] == '’') || (typed[0] == '“' && typed[^1] == '”')))
            typed = ((char)34).ToString() + typed[1..^1] + (char)34;
        if (Regex.IsMatch(typed, @"^(?:of|in|into)\b", RegexOptions.IgnoreCase) ||
            Regex.IsMatch(typed, @"\s(?:in|into)\s+(?:the\s+)?\w+(?:\s+(?:window|app|file|box|field))?$", RegexOptions.IgnoreCase))
            return null;

        if (typed.Length >= 2 && (typed[0] == '"' && typed[^1] == '"' || typed[0] == '\'' && typed[^1] == '\''))
            typed = typed[1..^1];
        return typed.Length == 0 ? null : new Dictionary<string, object> { ["text"] = typed };
    }

    /// <summary>"scroll down", "scroll up 5", "scroll down by 3 lines".</summary>
    public static Dictionary<string, object>? Scroll(string text)
    {
        var m = Regex.Match(Clean(text),
            @"^scroll\s+(?<dir>up|down)(?:\s+(?:by\s+)?(?<n>\d{1,2})(?:\s+(?:times|lines|notches|steps))?)?(?:\s+a\s+(?:bit|little))?$",
            RegexOptions.IgnoreCase);
        if (!m.Success) return null;

        var n = m.Groups["n"].Success ? int.Parse(m.Groups["n"].Value) : 1;
        if (n == 0) return null;
        var sign = m.Groups["dir"].Value.Equals("down", StringComparison.OrdinalIgnoreCase) ? -1 : 1;
        return new Dictionary<string, object> { ["lines"] = sign * n, ["direction"] = "vertical" };
    }

    /// <summary>"click", "right click", "double click" (optionally "here" / "the mouse").</summary>
    public static Dictionary<string, object>? Click(string text)
    {
        var m = Regex.Match(Clean(text),
            @"^(?:(?<b>left|right|middle)\s+|(?<d>double)[\s-])?click(?:\s+(?:here|the\s+mouse|mouse))?$",
            RegexOptions.IgnoreCase);
        if (!m.Success) return null;

        return new Dictionary<string, object>
        {
            ["button"] = m.Groups["b"].Success ? m.Groups["b"].Value.ToLowerInvariant() : "left",
            ["doubleClick"] = m.Groups["d"].Success
        };
    }

    /// <summary>"move the mouse to 500 300", "move the cursor to 500, 300", "move mouse to the center".</summary>
    public static Dictionary<string, object>? MoveMouse(string text)
    {
        var m = Regex.Match(Clean(text),
            @"^move\s+(?:the\s+)?(?:mouse|cursor|pointer)\s+to\s+(?:the\s+)?(?:(?<x>\d{1,5})\s*(?:,|x|by|and)?\s*(?<y>\d{1,5})|(?<c>center|centre|middle)(?:\s+of\s+the\s+screen)?)$",
            RegexOptions.IgnoreCase);
        if (!m.Success) return null;

        return m.Groups["c"].Success
            ? new Dictionary<string, object> { ["xPercent"] = 50.0, ["yPercent"] = 50.0 }
            : new Dictionary<string, object> { ["x"] = int.Parse(m.Groups["x"].Value), ["y"] = int.Parse(m.Groups["y"].Value) };
    }
}
