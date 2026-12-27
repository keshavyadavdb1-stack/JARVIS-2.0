using System.Text.RegularExpressions;

namespace JARVIS.Understanding;

/// <summary>
/// "restart spotify" / "relaunch chrome" = close the app, then open it again. Expanded by
/// <see cref="CompoundCommandParser"/> into the two ordinary steps, so closing keeps its normal
/// permission and the app still gets the chance to ask about unsaved work.
/// Not an app: the computer (PowerCommandParser), JARVIS itself, media ("restart the song"),
/// vague targets ("restart it", "restart the app") — those keep their previous routing.
/// </summary>
internal static class RestartAppParser
{
    private static readonly Regex Pattern = new(
        @"^(?:please\s+)?(?:restart|relaunch)\s+(?:the\s+|my\s+)?(?<app>[a-z0-9][\w .+'-]{1,38}?)(?:\s+(?:app|application|program))?(?:\s+(?:now|please))?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex NotAnApp = new(
        @"\b(?:computer|pc|laptop|system|machine|device|windows|jarvis|yourself|you|song|music|track|video|playlist|movie|episode|playback|it|that|this|app|application|program|game|level|timer|alarm|reminders?|download|router|internet|wi-?fi|bluetooth|conversation|chat|workflows?|everything|all|and|then)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The app to restart, lowercase, or null when the input is not "restart &lt;app&gt;".</summary>
    public static string? TryGetApp(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = Pattern.Match(Regex.Replace(text.Trim().TrimEnd('.', '!'), @"\s+", " "));
        if (!m.Success) return null;
        var app = m.Groups["app"].Value.Trim().ToLowerInvariant();
        return NotAnApp.IsMatch(app) ? null : app;
    }
}
