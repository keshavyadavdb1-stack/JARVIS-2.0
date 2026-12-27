using System.Diagnostics;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-NET-001 — OpenUrl
/// Opens a URL in the default (or specified) browser using shell execute.
///
/// Risk: Low — launches a browser process; no data leaves JARVIS itself.
/// Idempotent: No — repeated calls open multiple tabs.
///
/// Security: Only http, https, and ftp schemes are permitted. Any other scheme
/// is rejected to prevent file:// traversal or javascript: injection.
///
/// Argument contract:
///   { "url": string }              — The URL to open (required)
///   { "browser": string? }         — Optional browser name hint (brave/chrome/firefox/edge/opera)
/// </summary>
public sealed class OpenUrlHandler : CapabilityHandlerBase<OpenUrlArgs>
{
    public OpenUrlHandler(ILogger<OpenUrlHandler> logger) : base(logger) { }

    private static readonly HashSet<string> _allowedSchemes =
        new(StringComparer.OrdinalIgnoreCase) { "http", "https", "ftp" };

    protected override Task<CapabilityResult> ExecuteAsync(OpenUrlArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        if (string.IsNullOrWhiteSpace(args.Url))
            return Task.FromResult(CapabilityResult.Failure(
                CapabilityFailureCause.InvalidValue, "OpenUrl requires a 'url' argument."));

        // Normalise: add https:// if no scheme present
        var url = args.Url.Trim();
        if (!url.Contains("://"))
            url = "https://" + url;

        // Validate scheme
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return Task.FromResult(CapabilityResult.Failure(
                CapabilityFailureCause.InvalidValue, $"Invalid URL: {url}"));

        if (!_allowedSchemes.Contains(uri.Scheme))
            return Task.FromResult(CapabilityResult.Failure(
                CapabilityFailureCause.InvalidValue,
                $"Scheme '{uri.Scheme}' is not permitted. Only http, https, and ftp are allowed."));

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName        = uri.AbsoluteUri,
                UseShellExecute = true   // Let Windows pick the default browser
            };

            // If a specific browser is requested, override FileName
            if (!string.IsNullOrWhiteSpace(args.Browser))
            {
                var browserExe = ResolveBrowserExe(args.Browser);
                if (browserExe is not null)
                {
                    psi.FileName  = browserExe;
                    psi.Arguments = uri.AbsoluteUri;
                }
            }

            Process.Start(psi);
            sw.Stop();

            Logger.LogInformation("[CAP-NET-001] Opened URL: {Url}", uri.AbsoluteUri);
            return Task.FromResult(CapabilityResult.Success(
                new { url = uri.AbsoluteUri, browser = args.Browser ?? "default", message = Describe(uri, args.Browser) }, sw.Elapsed));
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-NET-001] Failed to open URL: {Url}", url);
            return Task.FromResult(CapabilityResult.Failure(
                CapabilityFailureCause.Unknown, ex.Message, sw.Elapsed));
        }
    }

    /// <summary>"Searched Google for "best laptops" in Brave." / "Opened github.com in Chrome."</summary>
    internal static string Describe(Uri uri, string? browser)
    {
        var where = string.IsNullOrWhiteSpace(browser) ? "" : " in " + browser.Trim() switch
        {
            var b when b.Equals("edge", StringComparison.OrdinalIgnoreCase) => "Edge",
            var b => char.ToUpperInvariant(b[0]) + b[1..].ToLowerInvariant()
        };
        var host = uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
        if (host.Equals("google.com", StringComparison.OrdinalIgnoreCase) && uri.AbsolutePath == "/search")
        {
            var q = System.Web.HttpUtility.ParseQueryString(uri.Query)["q"];
            if (!string.IsNullOrWhiteSpace(q)) return $"Searched Google for \"{q}\"{where}.";
        }
        return $"Opened {host}{where}.";
    }

    private static string? ResolveBrowserExe(string browserHint) =>
        browserHint.ToLowerInvariant() switch
        {
            "brave"   => "brave.exe",
            "opera"   => "opera.exe",
            "chrome"  => "chrome.exe",
            "firefox" => "firefox.exe",
            "edge"    => "msedge.exe",
            "ie"      => "iexplore.exe",
            _         => null
        };

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId        = CapabilityId.OpenUrl,
        Version             = SemanticVersion.V1,
        DisplayName         = "Open URL",
        Description         = "Opens a URL in the default or specified browser.",
        CategoryCode        = "NET",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier            = RiskTier.Low,
        PermissionScope     = "NET.Browse",
        IdempotencyClass    = IdempotencyClass.NonIdempotent,
        DefaultTimeout      = TimeSpan.FromSeconds(10),
        MaxTimeout          = TimeSpan.FromSeconds(30),
        SupportsCancellation          = false,
        CancellationUnsupportedReason = "Process.Start is synchronous and non-cancellable.",
        SupportsCompensation          = false,
        FullOfflineSupport            = false,
        Visibility                    = CapabilityVisibility.UserInvocable,
        StabilityLevel                = CapabilityStabilityLevel.Stable
    };
}

public sealed record OpenUrlArgs
{
    public required string Url     { get; init; }
    public string?         Browser { get; init; }
}
