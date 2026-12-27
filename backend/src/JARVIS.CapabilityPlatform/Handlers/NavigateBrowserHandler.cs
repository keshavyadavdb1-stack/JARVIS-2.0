using System.Diagnostics;
using JARVIS.CapabilityPlatform.Browser;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-BROW-001 — NavigateBrowser.
/// Opens a URL in the default system browser (visible to user)
/// AND fetches HTML for follow-up ExtractPageContent commands.
/// </summary>
public sealed class NavigateBrowserHandler : CapabilityHandlerBase<NavigateBrowserArgs>
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    static NavigateBrowserHandler()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/124 Safari/537.36");
    }

    private readonly BrowserSessionStore _session;
    private readonly HttpClient _http;
    private readonly Func<Uri, bool> _launch;

    public NavigateBrowserHandler(BrowserSessionStore session, ILogger<NavigateBrowserHandler> logger)
        : this(session, logger, Http, DefaultLaunch) { }

    internal NavigateBrowserHandler(BrowserSessionStore session, ILogger<NavigateBrowserHandler> logger,
        HttpClient http, Func<Uri, bool> launchBrowser) : base(logger)
    {
        _session = session;
        _http = http;
        _launch = launchBrowser;
    }

    // Production browser launcher: opens the URL via the OS shell in the default
    // browser. Wrapped in try/catch so a launch failure is surfaced as false
    // rather than throwing into the handler.
    private static readonly Func<Uri, bool> DefaultLaunch = uri =>
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName        = uri.ToString(),
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    };

    /// <summary>
    /// Normalizes a raw user-supplied URL. Bare domains ("google.com") are
    /// promoted to https://. Only http/https absolute URIs are accepted; any
    /// other scheme (ftp://, mailto:, …) returns null.
    /// </summary>
    internal static Uri? NormalizeUrl(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            // No scheme (bare domain) — promote to https:// and retry.
            if (!Uri.TryCreate("https://" + trimmed, UriKind.Absolute, out uri))
                return null;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return null;

        return uri;
    }

    protected override Task<CapabilityResult> ExecuteAsync(NavigateBrowserArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        ct.ThrowIfCancellationRequested();
        var uri = NormalizeUrl(args.Url);
        if (uri is null)
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                $"Invalid URL '{args.Url}'. Must start with http:// or https://"));

        if (!_session.TryStartNavigation(() => _launch(uri), () => FetchPageAsync(uri, ct)))
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.Unknown,
                $"Could not open browser: {args.Url}", sw.Elapsed));

        return Task.FromResult(CapabilityResult.Success(new
        {
            url = uri.ToString(),
            host = uri.Host,
            opened = true,
            chars = 0,
            message = $"Asked your default browser to open {uri.Host}"
        }, sw.Elapsed));
    }

    private async Task<BrowserPage?> FetchPageAsync(Uri uri, CancellationToken ct)
    {
        try
        {
            using var resp = await _http.GetAsync(uri, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var html = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return new BrowserPage(resp.RequestMessage?.RequestUri ?? uri, html, DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "[CAP-BROW-001] Could not fetch page HTML for '{Url}'", uri);
            return null;
        }
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId        = CapabilityId.NavigateBrowser,
        Version             = SemanticVersion.V1,
        DisplayName         = "Navigate Browser",
        Description         = "Opens a URL in the default browser and fetches page HTML for follow-up commands.",
        CategoryCode        = "BROW",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier            = RiskTier.Medium,
        PermissionScope     = "BROW.Navigate",
        IdempotencyClass    = IdempotencyClass.Idempotent,
        DefaultTimeout      = TimeSpan.FromSeconds(20),
        MaxTimeout          = TimeSpan.FromSeconds(40),
        SupportsCancellation         = true,
        SupportsCompensation         = false,
        FullOfflineSupport           = false,
        Visibility                   = CapabilityVisibility.UserInvocable,
        StabilityLevel               = CapabilityStabilityLevel.Stable,
        RuntimeDependencies          = []
    };
}

public sealed record NavigateBrowserArgs { public required string Url { get; init; } }
