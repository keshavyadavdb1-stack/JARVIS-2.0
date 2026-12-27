using System.Text.RegularExpressions;

namespace JARVIS.Understanding;

/// <summary>
/// Whole-sentence parser for YouTube requests, including the multi-step forms people say in one
/// breath: "open brave and then search for youtube and play latest bollywood music",
/// "open youtube and play arijit singh songs", "search youtube for lofi beats",
/// "play shape of you on youtube in chrome", "open youtube in brave".
///
/// Splitting such a sentence into steps lost the meaning: "search for youtube" became a local
/// file search, "play latest bollywood music" a bare media-key press, and the browser named in
/// the first step was forgotten. The whole sentence is one action — open a YouTube search (and
/// play its first video) in the named browser — so it is parsed here as one.
///
/// Returns null unless the WHOLE input is such a request, or when the query itself holds another
/// command ("open youtube and search for cats and then open notepad" stays a compound command).
/// Arguments: Query (null = YouTube home page), Play (bool), Browser (null = default browser).
/// </summary>
public static class YouTubeCommandParser
{
    private const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private const string Browser = @"(?:brave|(?:google\s+)?c[h]?rome|(?:mozilla\s+)?firefox|(?:microsoft\s+)?edge|opera)";
    private const string YouTube = @"(?:the\s+)?you\s?tube(?:\.com)?(?:\s+(?:website|site|app))?";
    // ", ", " and ", " then ", ", and then " …
    private const string Join = @"(?:\s*,\s*(?:and\s+)?(?:then\s+)?|\s+and\s+(?:then\s+)?|\s+then\s+)";
    private const string Lead = @"^(?:(?:hey\s+)?jarvis[\s,]+)?(?:please\s+|(?:can|could|would)\s+you\s+(?:please\s+)?)?";
    private const string OpenBrowser =
        @"(?:(?:open|launch|start|use)\s+(?:the\s+)?(?<b1>" + Browser + @")(?:\s+browser)?" + "(?:" + Join + @"|\s+))?";
    private const string GoToYouTube =
        @"(?:go\s+to|open(?:\s+up)?|launch|visit|navigate\s+to|search(?:\s+on|\s+for)?|look\s+up|find)\s+" + YouTube;
    private const string Action =
        @"(?<v>play|put\s+on|search(?:\s+for)?|look\s+up|find|show(?:\s+me)?)\s+(?:(?:me|some|for)\s+)?";
    // "… and play it", "… and play the first video"
    private const string PlayIt =
        @"(?<playit>" + Join + @"(?:play|start|open)\s+(?:it|that|the\s+first\s+(?:one|result|video|song)))?";
    private const string InBrowser =
        @"(?:\s+(?:on|in|using|with)\s+(?:the\s+)?(?<b2>" + Browser + @")(?:\s+browser)?)?";
    private const string Tail = @"(?:\s+(?:now|please|for\s+me))?$";

    private static readonly Regex[] Forms =
    [
        // [open brave and] go to youtube [and] [play|search for] X [in brave]
        new(Lead + OpenBrowser + GoToYouTube
            + @"(?:\s+(?:in|on|using|with)\s+(?:the\s+)?(?<b3>" + Browser + @")(?:\s+browser)?)?"
            + "(?:" + Join + Action + @"(?<q>.+?)|\s+(?:and\s+)?" + Action + @"(?<q>.+?))?"
            + PlayIt + InBrowser + Tail, Opt),
        // [open brave and] search youtube for X
        new(Lead + OpenBrowser + @"(?<v>search|look\s+up|find)\s+(?:on\s+|in\s+)?" + YouTube + @"\s+for\s+(?<q>.+?)"
            + PlayIt + InBrowser + Tail, Opt),
        // [open brave and] play X on youtube [in brave]
        new(Lead + OpenBrowser + Action + @"(?<q>.+?)\s+(?:on|in|from|using)\s+" + YouTube
            + PlayIt + InBrowser + Tail, Opt),
        // An explicit media query following a browser launch can use the usual YouTube route.
        new(Lead + @"(?:open|launch|start|use)\s+(?:the\s+)?(?<b1>" + Browser + @")(?:\s+browser)?"
            + Join + @"(?<v>play|put\s+on)\s+(?<implicit>)(?<q>.+?)" + Tail, Opt),
    ];

    // Generic words that are not a search ("play music on youtube" still needs a query, so it is
    // kept; only these empty fillers are dropped).
    private static readonly Regex FillerQuery = new(@"^(?:it|that|something|anything|videos?|a\s+video)$", Opt);

    public static Dictionary<string, object>? TryParse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var clean = Regex.Replace(text.Trim().TrimEnd('.', '!', '?'), @"\s+", " ");

        foreach (var form in Forms)
        {
            var m = form.Match(clean);
            if (!m.Success) continue;

            var query = m.Groups["q"].Success ? m.Groups["q"].Value.Trim() : null;
            if (query is not null && (FillerQuery.IsMatch(query) || ContainsAnotherCommand(query)
                || (m.Groups["implicit"].Success && Regex.IsMatch(query, @"^(?:music|the\s+(?:music|video|song|track))$", Opt))))
                return null;
            if (query is not null && Regex.IsMatch(query, @"you\s?tube", Opt))
                return null;   // ambiguous ("play youtube on youtube")

            var browser = m.Groups["b2"].Success ? m.Groups["b2"].Value
                        : m.Groups["b3"].Success ? m.Groups["b3"].Value
                        : m.Groups["b1"].Success ? m.Groups["b1"].Value : null;
            // Plain "open youtube" keeps its existing route (it opens the YouTube app/site).
            if (query is null && browser is null) return null;

            var verb = m.Groups["v"].Success ? m.Groups["v"].Value.ToLowerInvariant() : "";
            var play = verb is "play" || verb.StartsWith("put", StringComparison.Ordinal) || m.Groups["playit"].Length > 0;

            var args = new Dictionary<string, object> { ["Play"] = play && query is not null };
            if (query is not null) args["Query"] = query;
            if (browser is not null) args["Browser"] = NormalizeBrowser(browser);
            return args;
        }
        return null;
    }

    /// <summary>True when the text is a whole YouTube request (one action, not a compound command).</summary>
    public static bool IsMatch(string text) => TryParse(text) is not null;

    private static string NormalizeBrowser(string browser)
    {
        var b = browser.ToLowerInvariant();
        return (b.Contains("chrome") || b.Contains("crome")) ? "chrome"
             : b.Contains("firefox") ? "firefox"
             : b.Contains("edge") ? "edge"
             : b;
    }

    /// <summary>"cats and then open notepad" — a later clause that starts with a command verb.</summary>
    internal static bool ContainsAnotherCommand(string query)
    {
        var parts = Regex.Split(query, @"\s*,\s*|\s+(?:and|then)\s+", Opt);
        return parts.Skip(1).Any(p =>
        {
            var part = Regex.Replace(p, @"^then\s+", "", Opt);
            return CompoundCommandParser.StartsWithActionVerb(part.ToLowerInvariant() + " ");
        });
    }
}
