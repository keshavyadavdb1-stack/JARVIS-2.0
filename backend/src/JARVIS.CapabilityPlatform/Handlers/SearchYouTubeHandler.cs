using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-BROW-005 — SearchYouTube
/// Opens a YouTube search in the default or named browser, and with Play=true opens the first
/// video of that search so it starts playing ("open brave and play latest bollywood music on youtube").
///
/// The first video is read from the public results page (plain HTTPS GET, no API key, no AI);
/// adverts and playlists are skipped (only "videoRenderer" entries count). If the page cannot be
/// read, the results page itself is opened and the reply says no video was picked.
///
/// Risk: Low — opens a browser tab, like OpenUrl.
/// Argument contract:
///   { "query": string?, "play": bool, "browser": "brave"|"chrome"|"firefox"|"edge"|"opera"? }
///   query null = YouTube home page; browser null = default browser.
/// </summary>
public sealed class SearchYouTubeHandler : CapabilityHandlerBase<SearchYouTubeArgs>
{
    private static readonly HttpClient SharedHttp = CreateHttp();
    private readonly HttpClient _http;
    private readonly Action<string?, string> _open;

    public SearchYouTubeHandler(ILogger<SearchYouTubeHandler> logger)
        : this(logger, SharedHttp, OpenInBrowser) { }

    internal SearchYouTubeHandler(ILogger<SearchYouTubeHandler> logger, HttpClient http, Action<string?, string> open)
        : base(logger)
    {
        _http = http;
        _open = open;
    }

    private static readonly Dictionary<string, (string Exe, string Name)> Browsers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["brave"]   = ("brave.exe", "Brave"),
        ["chrome"]  = ("chrome.exe", "Chrome"),
        ["firefox"] = ("firefox.exe", "Firefox"),
        ["edge"]    = ("msedge.exe", "Edge"),
        ["opera"]   = ("opera.exe", "Opera"),
    };

    protected override async Task<CapabilityResult> ExecuteAsync(SearchYouTubeArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        string? browserKey = null;
        var browserName = "your browser";
        if (!string.IsNullOrWhiteSpace(args.Browser))
        {
            if (!Browsers.TryGetValue(args.Browser.Trim(), out var b))
                return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                    $"Unknown browser '{args.Browser}'. Supported: brave, chrome, firefox, edge, opera.", sw.Elapsed);
            browserKey = args.Browser.Trim().ToLowerInvariant();
            browserName = b.Name;
        }
        var where = browserKey is null ? "" : $" in {browserName}";

        var query = args.Query?.Trim();
        string url, message;
        string? videoTitle = null;
        if (string.IsNullOrEmpty(query))
        {
            url = "https://www.youtube.com/";
            message = $"Opened YouTube{where}.";
        }
        else
        {
            var resultsUrl = "https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(query);
            url = resultsUrl;
            message = $"Searched YouTube for \"{query}\"{where}.";
            if (args.Play)
            {
                var video = await FindFirstVideoAsync(resultsUrl, ct);
                if (video is { } v)
                {
                    url = "https://www.youtube.com/watch?v=" + v.Id;
                    videoTitle = v.Title;
                    message = v.Title is { Length: > 0 }
                        ? $"Opened \"{v.Title}\" on YouTube{where}."
                        : $"Opened the first video on YouTube for \"{query}\"{where}.";
                }
                else
                {
                    message = $"I opened the YouTube results for \"{query}\"{where}, but couldn't pick a video to play.";
                }
            }
        }

        try
        {
            _open(browserKey is null ? null : Browsers[browserKey].Exe, url);
        }
        catch (Win32Exception ex)
        {
            Logger.LogWarning(ex, "[CAP-BROW-005] Could not start {Browser}", browserName);
            return CapabilityResult.Failure(CapabilityFailureCause.NotFound,
                browserKey is null ? $"Could not open the browser: {ex.Message}"
                                   : $"{browserName} doesn't seem to be installed.", sw.Elapsed);
        }

        sw.Stop();
        Logger.LogInformation("[CAP-BROW-005] Opened {Url}{Where}", url, where);
        // F26d: asked to play, but only the results page could be opened.
        if (args.Play == true && videoTitle is null && !url.Contains("watch?v=", StringComparison.Ordinal))
            return CapabilityResult.PartialSuccess(message, sw.Elapsed);
        return CapabilityResult.Success(new
        {
            url,
            query,
            browser = browserKey ?? "default",
            playing = videoTitle is not null || url.Contains("watch?v=", StringComparison.Ordinal),
            title = videoTitle,
            message
        }, sw.Elapsed);
    }

    private async Task<(string Id, string? Title)?> FindFirstVideoAsync(string resultsUrl, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            var html = await _http.GetStringAsync(resultsUrl, timeout.Token);
            var video = ExtractFirstVideo(html);
            if (video is null) Logger.LogWarning("[CAP-BROW-005] No video found in the results page ({Length} chars)", html.Length);
            return video;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            Logger.LogWarning("[CAP-BROW-005] Could not read YouTube results: {Error}", ex.Message);
            return null;
        }
    }

    private static readonly Regex VideoRenderer = new(
        "\"videoRenderer\"\\s*:\\s*\\{\\s*\"videoId\"\\s*:\\s*\"(?<id>[A-Za-z0-9_-]{11})\"", RegexOptions.CultureInvariant);
    private static readonly Regex TitleRun = new(
        "\"title\"\\s*:\\s*\\{\\s*\"runs\"\\s*:\\s*\\[\\s*\\{\\s*\"text\"\\s*:\\s*\"(?<t>(?:[^\"\\\\]|\\\\.)*)\"", RegexOptions.CultureInvariant);

    /// <summary>The first ordinary video (not an advert, playlist or channel) in a YouTube results page.</summary>
    internal static (string Id, string? Title)? ExtractFirstVideo(string html)
    {
        var m = VideoRenderer.Match(html);
        if (!m.Success) return null;
        string? title = null;
        var window = html.Substring(m.Index, Math.Min(4000, html.Length - m.Index));
        var t = TitleRun.Match(window);
        if (t.Success)
        {
            try { title = JsonSerializer.Deserialize<string>("\"" + t.Groups["t"].Value + "\""); }
            catch (JsonException) { title = null; }
        }
        return (m.Groups["id"].Value, string.IsNullOrWhiteSpace(title) ? null : title.Trim());
    }

    private static void OpenInBrowser(string? exe, string url)
    {
        // ShellExecute resolves brave.exe / chrome.exe through the registry App Paths.
        var psi = exe is null
            ? new ProcessStartInfo(url) { UseShellExecute = true }
            : new ProcessStartInfo(exe, url) { UseShellExecute = true };
        Process.Start(psi);
    }

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
        return http;
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId        = CapabilityId.SearchYouTube,
        Version             = SemanticVersion.V1,
        DisplayName         = "Search YouTube",
        Description         = "Searches YouTube in the default or a named browser and, with play=true, opens and plays the first video " +
                              "(query: what to search; play: true to play; browser: brave|chrome|firefox|edge|opera, omit for default). " +
                              "Use for 'play X on youtube', 'open brave and search youtube for X'.",
        CategoryCode        = "BROW",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier            = RiskTier.Low,
        PermissionScope     = "NET.Browse",
        IdempotencyClass    = IdempotencyClass.NonIdempotent,
        DefaultTimeout      = TimeSpan.FromSeconds(15),
        MaxTimeout          = TimeSpan.FromSeconds(20),
        SupportsCancellation          = true,
        CancellationUnsupportedReason = null,
        SupportsCompensation          = false,
        FullOfflineSupport            = false,
        Visibility                    = CapabilityVisibility.UserInvocable,
        StabilityLevel                = CapabilityStabilityLevel.Stable
    };
}

public sealed record SearchYouTubeArgs
{
    /// <summary>What to search for; null opens the YouTube home page.</summary>
    public string? Query { get; init; }

    /// <summary>true = open the first video so it plays.</summary>
    public bool Play { get; init; }

    /// <summary>brave / chrome / firefox / edge / opera; null = default browser.</summary>
    public string? Browser { get; init; }
}
