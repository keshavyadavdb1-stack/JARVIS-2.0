using System.Text.RegularExpressions;

namespace JARVIS.Understanding;

/// <summary>
/// Whole-sentence parser for "open a browser and search / go to a site" — one action in the named
/// browser: "open brave and search for best laptops", "open chrome and go to github.com",
/// "search for cats in firefox", "open github.com in edge".
///
/// Split into steps, "search for X" became a search for files on the PC and "go to github.com"
/// opened the site in the default browser instead of the one just named.
/// Returns OpenUrl arguments { url, browser }, or null unless the WHOLE input is such a request.
/// YouTube requests are handled by <see cref="YouTubeCommandParser"/> (checked first).
/// </summary>
public static class BrowserCommandParser
{
    private const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private const string Browser = @"(?:brave|(?:google\s+)?chrome|(?:mozilla\s+)?firefox|(?:microsoft\s+)?edge|opera)";
    private const string Join = @"(?:\s*,\s*(?:and\s+)?(?:then\s+)?|\s+and\s+(?:then\s+)?|\s+then\s+)";
    private const string Lead = @"^(?:(?:hey\s+)?jarvis[\s,]+)?(?:please\s+|(?:can|could|would)\s+you\s+(?:please\s+)?)?";
    private const string OpenBrowser = @"(?:open|launch|start|use)\s+(?:the\s+)?(?<b1>" + Browser + @")(?:\s+browser)?";
    private const string Search = @"(?:search(?:\s+(?:google|the\s+web|online))?(?:\s+for)?|google|look\s+up)\s+";
    private const string GoTo = @"(?:go\s+to|open|visit|navigate\s+to|browse\s+to)\s+(?:the\s+)?";
    private const string InBrowser = @"\s+(?:on|in|using|with)\s+(?:the\s+)?(?<b2>" + Browser + @")(?:\s+browser)?";
    private const string OnGoogle = @"(?:\s+(?:on|in|using)\s+google)?";
    private const string Tail = @"(?:\s+(?:now|please|for\s+me))?$";
    // A site: "github.com", "www.bbc.co.uk/news", or a single word ("github") — not a sentence.
    private const string Site = @"(?<site>(?:https?://)?[\w-]+(?:\.[\w-]+)+(?:/\S*)?|[\w-]+)";

    private static readonly Regex[] Forms =
    [
        // open brave and search for X [on google]
        new(Lead + OpenBrowser + Join + Search + @"(?<q>.+?)" + OnGoogle + Tail, Opt),
        // open brave and go to github.com
        new(Lead + OpenBrowser + Join + GoTo + Site + @"(?:\s+(?:website|site))?" + Tail, Opt),
        // search for X in brave / google X in chrome
        new(Lead + Search + @"(?<q>.+?)" + OnGoogle + InBrowser + Tail, Opt),
        // open github.com in brave / go to github.com using chrome
        new(Lead + GoTo + Site + @"(?:\s+(?:website|site))?" + InBrowser + Tail, Opt),
    ];

    // "go to downloads" means the folder, not downloads.com.
    private static readonly HashSet<string> NotSites = new(StringComparer.OrdinalIgnoreCase)
    {
        "downloads", "documents", "desktop", "pictures", "music", "videos", "settings", "home", "it", "that", "this",
        "sleep", "bed", "back", "the", "next", "previous", "top", "bottom",
    };

    public static Dictionary<string, object>? TryParse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var clean = Regex.Replace(text.Trim().TrimEnd('.', '!', '?'), @"\s+", " ");
        if (!Regex.IsMatch(clean, Browser, Opt)) return null;
        if (Regex.IsMatch(clean, @"you\s?tube", Opt)) return null;   // YouTubeCommandParser's

        foreach (var form in Forms)
        {
            var m = form.Match(clean);
            if (!m.Success) continue;

            var browser = NormalizeBrowser(m.Groups["b2"].Success ? m.Groups["b2"].Value : m.Groups["b1"].Value);
            string url;
            if (m.Groups["q"].Success)
            {
                var query = m.Groups["q"].Value.Trim();
                if (query.Length == 0 || YouTubeCommandParser.ContainsAnotherCommand(query)) return null;
                url = "https://www.google.com/search?q=" + Uri.EscapeDataString(query);
            }
            else
            {
                var site = m.Groups["site"].Value.Trim();
                if (NotSites.Contains(site) || Regex.IsMatch(site, "^" + Browser + "$", Opt)) return null;
                if (!site.Contains('.') && !site.Contains("://")) site += ".com";
                url = site.Contains("://") ? site : "https://" + site;
            }
            return new Dictionary<string, object> { ["url"] = url, ["browser"] = browser };
        }
        return null;
    }

    /// <summary>True when the text is a whole browser search / site request (one action, not a compound command).</summary>
    public static bool IsMatch(string text) => TryParse(text) is not null;

    private static string NormalizeBrowser(string browser)
    {
        var b = browser.ToLowerInvariant();
        return b.Contains("chrome") ? "chrome"
             : b.Contains("firefox") ? "firefox"
             : b.Contains("edge") ? "edge"
             : b;
    }
}
