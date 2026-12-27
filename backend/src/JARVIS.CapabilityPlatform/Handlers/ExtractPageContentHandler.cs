using JARVIS.CapabilityPlatform.Browser;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-BROW-002 — ExtractPageContent from the last navigated page. A page that its scripts build is
/// read from the paired browser, when that was authorized.
/// </summary>
public sealed class ExtractPageContentHandler : CapabilityHandlerBase<ExtractPageContentArgs>
{
    private readonly BrowserSessionStore _session;
    private readonly IBrowserFormBridge? _bridge;

    public ExtractPageContentHandler(BrowserSessionStore session, ILogger<ExtractPageContentHandler> logger,
        IBrowserFormBridge? bridge = null) : base(logger)
    {
        _session = session;
        _bridge = bridge;
    }

    protected override async Task<CapabilityResult> ExecuteAsync(ExtractPageContentArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var page = await _session.WaitForCurrentAsync(ct);
        if (page is null)
            return CapabilityResult.Failure(CapabilityFailureCause.SessionExpired,
                "No page content is available. Check navigation and try again.");

        var text = page.TextContent;
        var max = Math.Clamp(args.MaxChars ?? 4000, 200, 20_000);
        string? note = null;
        if (page.IsBuiltByScripts)
        {
            var shown = await ReadBrowserAsync(page.Url, max, ct);
            if (!string.IsNullOrWhiteSpace(shown.Text) && ReferenceEquals(page, _session.Current))
            {
                text = shown.Text;
                if (shown.Truncated) note = "This is only the first part of the page.";
            }
            else
                note = "This page is built by scripts, so that may be all I can see of it. "
                    + (shown.Error ?? "The page shows no text.");
        }
        if (text.Length > max) text = text[..max];
        sw.Stop();
        return CapabilityResult.Success(new
        {
            url = page.Url.ToString(),
            text,
            note,
            formFields = page.FormFields.Keys
        }, sw.Elapsed);
    }

    private async Task<BrowserPageText> ReadBrowserAsync(Uri page, int max, CancellationToken ct)
    {
        const string pairFirst = "Pair your browser with JARVIS to let me read it there.";
        if (_bridge is not { IsPaired: true }) return new(null, Error: pairFirst);
        if (!_session.BrowserReadAuthorized) return new(null, Error: "Ask me again to read it in your browser.");
        try
        {
            return await _bridge.ReadPageAsync(page, max, ct) ?? new(null, Error: pairFirst);
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or System.Net.WebSockets.WebSocketException)
        {
            return new(null, Error: "The browser didn't answer.");
        }
    }

    /// <summary>
    /// Reading a downloaded page stays low risk. Reading the person's own browser can show what only
    /// they can see, so that needs their approval and never happens unattended.
    /// </summary>
    public static CapabilityMetadata MetadataFor(BrowserSessionStore session, IBrowserFormBridge? bridge) => Metadata with
    {
        RiskAssessment = _ =>
        {
            var browser = bridge is { IsPaired: true } && session.MayNeedBrowserToRead;
            session.BrowserReadAuthorized = browser;
            return browser ? RiskTier.Medium : RiskTier.Low;
        }
    };

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.ExtractPageContent,
        Version = SemanticVersion.V1,
        DisplayName = "Extract Page Content",
        Description = "Extracts visible text from the last navigated page. Untrusted input.",
        CategoryCode = "BROW",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Low,
        PermissionScope = "BROW.Read",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout = TimeSpan.FromSeconds(5),
        MaxTimeout = TimeSpan.FromSeconds(10),
        SupportsCancellation = true,
        SupportsCompensation = false,
        FullOfflineSupport = false,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable,
        RuntimeDependencies = [CapabilityId.NavigateBrowser]
    };
}

public sealed record ExtractPageContentArgs
{
    public int? MaxChars { get; init; }
}
