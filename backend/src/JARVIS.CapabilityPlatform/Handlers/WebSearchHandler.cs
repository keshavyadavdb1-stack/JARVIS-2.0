using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>CAP-SRCH-002 — WebSearch via DuckDuckGo HTML (no JS, no pixel).</summary>
public sealed class WebSearchHandler : CapabilityHandlerBase<WebSearchArgs>
{
    // Single shared HttpClient — reused across calls (socket pool)
    private static readonly HttpClient Http;

    static WebSearchHandler()
    {
        Http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        // DuckDuckGo blocks requests without a real browser User-Agent
        Http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
            "(KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
        Http.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml");
        Http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
    }

    // Instance HttpClient — injected for testing; production uses the static Http default.
    private readonly HttpClient _http;

    internal WebSearchHandler(ILogger<WebSearchHandler> logger, HttpClient http) : base(logger)
    {
        _http = http;
    }

    public WebSearchHandler(ILogger<WebSearchHandler> logger) : this(logger, Http) { }

    protected override async Task<CapabilityResult> ExecuteAsync(WebSearchArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(args.Query))
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, "Query cannot be empty.");

        // DuckDuckGo HTML endpoint — no JS, no tracking, works without cookies
        var url = "https://html.duckduckgo.com/html/?q=" + Uri.EscapeDataString(args.Query);

        try
        {
            using var resp = await _http.GetAsync(url, ct);
            var html = await resp.Content.ReadAsStringAsync(ct);
            sw.Stop();

            Logger.LogInformation("[WebSearch] Got {Chars} chars, status {Status}", html.Length, (int)resp.StatusCode);

            if (!resp.IsSuccessStatusCode)
                return CapabilityResult.Failure(CapabilityFailureCause.ClientUnavailable,
                    $"DuckDuckGo returned HTTP {(int)resp.StatusCode}.", sw.Elapsed);

            var results = ParseResults(html);
            Logger.LogInformation("[WebSearch] Parsed {N} results for '{Q}'", results.Count, args.Query);

            var message = BuildMessage(args.Query, results);
            return CapabilityResult.Success(new { query = args.Query, resultCount = results.Count, results, message }, sw.Elapsed);
        }
        catch (HttpRequestException ex)
        {
            sw.Stop();
            return CapabilityResult.Failure(CapabilityFailureCause.ClientUnavailable,
                $"Network error: {ex.Message}", sw.Elapsed);
        }
        catch (TaskCanceledException)
        {
            sw.Stop();
            return CapabilityResult.Failure(CapabilityFailureCause.ClientUnavailable,
                "Search timed out after 20 seconds.", sw.Elapsed);
        }
    }

    // ── Verified against live DuckDuckGo HTML (2026-10-18) ───────────────────
    // Structure:
    //   <a rel="nofollow" class="result__a" href="//duckduckgo.com/l/?uddg=<encoded>&amp;rut=...">Title</a>
    //   <a class="result__snippet" href="...">Snippet text</a>
    // Key points:
    //   - href uses // (protocol-relative), NOT https://
    //   - uddg= value is URL-encoded destination
    //   - &amp; separates url params (must HTML-decode before extracting uddg)
    // ─────────────────────────────────────────────────────────────────────────

    // Matches <a ... class="result__a" ... href="URL" ...>Title</a>
    // Uses [^>]* to skip any attributes before class or between class and href
    private static readonly Regex _linkRx = new(
        @"class=""result__a""[^>]*href=""([^""]+)""[^>]*>(.*?)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    // Matches <a class="result__snippet" ...>Snippet</a>
    private static readonly Regex _snippetRx = new(
        @"class=""result__snippet""[^>]*>(.*?)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex _tagRx = new(@"<[^>]+>", RegexOptions.Compiled);

    internal List<WebResult> ParseResults(string html)
    {
        var results  = new List<WebResult>();

        var links    = _linkRx.Matches(html);
        var snippets = _snippetRx.Matches(html);

        Logger.LogDebug("[WebSearch] Raw links={L} snippets={S}", links.Count, snippets.Count);

        for (int i = 0; i < Math.Min(links.Count, 10); i++)
        {
            // ── Title ────────────────────────────────────────────────────────
            var rawTitle = _tagRx.Replace(links[i].Groups[2].Value, "").Trim();
            var title    = System.Net.WebUtility.HtmlDecode(rawTitle);
            if (string.IsNullOrWhiteSpace(title)) continue;

            // ── URL ──────────────────────────────────────────────────────────
            // Raw: //duckduckgo.com/l/?uddg=<encoded_url>&amp;rut=<hash>
            // Step 1 — HTML-decode to convert &amp; → &
            var rawHref   = System.Net.WebUtility.HtmlDecode(links[i].Groups[1].Value);
            // Step 2 — extract uddg= parameter (everything before the next &)
            var uddgMatch = Regex.Match(rawHref, @"[?&]uddg=([^&]+)");
            string cleanUrl;
            if (uddgMatch.Success)
            {
                cleanUrl = Uri.UnescapeDataString(uddgMatch.Groups[1].Value);
            }
            else
            {
                // No uddg= — use the href directly, normalising // to https://
                cleanUrl = rawHref.StartsWith("//") ? "https:" + rawHref : rawHref;
            }

            // Skip ad-redirect URLs (y.js tracker, bing redirects, etc.)
            if (cleanUrl.Contains("y.js") || cleanUrl.Contains("bing.com/aclick") ||
                cleanUrl.Contains("duckduckgo.com/y.js"))
                continue;

            // Ensure absolute URL
            if (cleanUrl.StartsWith("//"))  cleanUrl = "https:" + cleanUrl;
            if (!cleanUrl.StartsWith("http")) continue;   // skip anything that's not http(s)

            // ── Snippet ──────────────────────────────────────────────────────
            var snippet = "";
            if (i < snippets.Count)
            {
                var rawSnippet = _tagRx.Replace(snippets[i].Groups[1].Value, "").Trim();
                snippet = System.Net.WebUtility.HtmlDecode(rawSnippet);
                if (snippet.Length > 180) snippet = snippet[..180] + "…";
            }

            results.Add(new WebResult { Title = title, Url = cleanUrl, Snippet = snippet });
        }

        return results;
    }

    private static string BuildMessage(string query, List<WebResult> results)
    {
        if (results.Count == 0)
            return $"Web search for \"{query}\" completed — no results could be parsed. " +
                   "Try: \"open website google.com\" to search manually.";

        var sb = new StringBuilder();
        sb.AppendLine($"Top results for \"{query}\":");
        sb.AppendLine();
        for (int i = 0; i < results.Count; i++)
        {
            var r = results[i];
            sb.AppendLine($"{i + 1}. {r.Title}");
            if (!string.IsNullOrWhiteSpace(r.Snippet))
                sb.AppendLine($"   {r.Snippet}");
            sb.AppendLine($"   {r.Url}");
            sb.AppendLine();
        }
        return sb.ToString().TrimEnd();
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId        = CapabilityId.WebSearch,
        Version             = SemanticVersion.V1,
        DisplayName         = "Web Search",
        Description         = "Searches the public web via DuckDuckGo HTML endpoint.",
        CategoryCode        = "SRCH",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier            = RiskTier.Low,
        PermissionScope     = "SRCH.Web",
        IdempotencyClass    = IdempotencyClass.Idempotent,
        DefaultTimeout      = TimeSpan.FromSeconds(20),
        MaxTimeout          = TimeSpan.FromSeconds(40),
        SupportsCancellation         = true,
        SupportsCompensation         = false,
        FullOfflineSupport           = false,
        Visibility                   = CapabilityVisibility.UserInvocable,
        StabilityLevel               = CapabilityStabilityLevel.Stable
    };
}

public sealed record WebSearchArgs { public required string Query { get; init; } }
public sealed record WebResult     { public required string Title   { get; init; }
                                     public required string Url     { get; init; }
                                     public required string Snippet { get; init; } }
